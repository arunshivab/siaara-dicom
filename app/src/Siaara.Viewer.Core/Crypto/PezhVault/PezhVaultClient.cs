// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Siaara.Viewer.Core.Crypto.PezhVault;

/// <summary>Where a vault is and how to trust it (non-secret; the app's signing key is kept apart, Q57).</summary>
public sealed record PezhVaultSettings
{
    /// <summary>The vault's address, for example https://127.0.0.1:8443.</summary>
    public required Uri Url { get; init; }

    /// <summary>The vault's instance id (the assertion's aud; checked in every answer).</summary>
    public required string Instance { get; init; }

    /// <summary>The app id registered in the vault (the assertion's iss).</summary>
    public required string App { get; init; }

    /// <summary>The app key's id (the JWS kid).</summary>
    public required string Kid { get; init; }

    /// <summary>The vault key the root key is made under, for example siaara/store-kek.</summary>
    public required string KeyName { get; init; }

    /// <summary>The vault's CA certificate (PEM): the only trust anchor for its TLS certificate.</summary>
    public required string CaPem { get; init; }

    /// <summary>The answer key's id: the kid= in Pezhai-Signature must equal it (for example answer-v1).</summary>
    public required string AnswerKeyId { get; init; }

    /// <summary>The vault's answer-signing public key (P-256 SubjectPublicKeyInfo).</summary>
    public required ReadOnlyMemory<byte> AnswerKey { get; init; }

    /// <summary>
    /// Reads the onboarding file the test vault writes (state/siaara-test-vault.env): Key=Value lines named Instance,
    /// Address, AppId, Kid, PrivateKeyFile, CaCertificateFile, AnswerKey (answer-v1=&lt;base64url SPKI&gt;), KeyName; each line
    /// split after its first '='. Relative file names are taken from the env file's folder.
    /// </summary>
    /// <param name="envFile">The env file.</param>
    /// <param name="appKeyPem">The app's private key (PKCS#8 PEM) the file points at.</param>
    /// <returns>The settings.</returns>
    public static PezhVaultSettings FromEnvFile(string envFile, out string appKeyPem)
    {
        var v = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in File.ReadAllLines(envFile))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                v[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }
        string dir = Path.GetDirectoryName(Path.GetFullPath(envFile))!;
        string Need(string name) => v.TryGetValue(name, out string? x) && x.Length > 0 ? x
            : throw new InvalidDataException("The vault file " + envFile + " has no " + name + ".");
        string FileOf(string name) => File.ReadAllText(Path.IsPathRooted(Need(name)) ? Need(name) : Path.Combine(dir, Need(name)));
        appKeyPem = FileOf(PezhVaultWire.EnvPrivateKeyFile);
        string answer = Need(PezhVaultWire.EnvAnswerKey);
        int at = answer.IndexOf('=', StringComparison.Ordinal);
        if (at <= 0)
        {
            throw new InvalidDataException("The vault file's AnswerKey is not <id>=<key>.");
        }
        using var k = ECDsa.Create();
        k.ImportSubjectPublicKeyInfo(PezhVaultWire.FromB64Url(answer[(at + 1)..]), out _);
        return new PezhVaultSettings
        {
            Url = new Uri(Need(PezhVaultWire.EnvAddress)),
            Instance = Need(PezhVaultWire.EnvInstance),
            App = Need(PezhVaultWire.EnvAppId),
            Kid = Need(PezhVaultWire.EnvKid),
            KeyName = Need(PezhVaultWire.EnvKeyName),
            CaPem = FileOf(PezhVaultWire.EnvCaCertificateFile),
            AnswerKeyId = answer[..at],
            AnswerKey = k.ExportSubjectPublicKeyInfo(),
        };
    }
}

/// <summary>The vault cannot answer now (sealed, unavailable, upgrading, unreachable, or an answer that failed its check).</summary>
public sealed class PezhVaultUnavailableException : Exception
{
    public PezhVaultUnavailableException() { }

    public PezhVaultUnavailableException(string message) : base(message) { }

    public PezhVaultUnavailableException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The vault refused the request for good (BAD_REQUEST, forbidden, unknown key): retrying will not help.</summary>
public sealed class PezhVaultRefusedException : Exception
{
    public PezhVaultRefusedException() { }

    public PezhVaultRefusedException(string message) : base(message) { }

    public PezhVaultRefusedException(string message, Exception inner) : base(message, inner) { }

    /// <summary>The vault's error code, when it gave one.</summary>
    public string? Code { get; init; }
}

/// <summary>A new data key from the vault.</summary>
/// <param name="Plaintext">The key (the caller zeroes it).</param>
/// <param name="Wrapped">The wrapped text to keep.</param>
/// <param name="KeyVersion">The vault key's version.</param>
/// <param name="Fingerprint">The vault key's fingerprint.</param>
internal sealed record PezhVaultDataKey(byte[] Plaintext, string Wrapped, string KeyVersion, string Fingerprint);

/// <summary>
/// The viewer's own Pezh-Vault client (V3: own code against the design documents, no package, in-box .NET only).
/// HTTPS with the vault's CA as the only trust anchor and no proxy; sign-in with an ES256 assertion carrying a fresh
/// channel key (epk); every later request and answer sealed in the protected channel; every answer's signature, kid,
/// instance, nonce and time checked before anything in it is used. Wire details: <see cref="PezhVaultWire"/>.
/// </summary>
internal sealed class PezhVaultClient : IDisposable
{
    private readonly PezhVaultSettings _s;
    private readonly ECDsa _appKey;
    private readonly ECDsa _answerKey;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;

    private sealed class Session(string token, DateTimeOffset renewAt, PezhVaultWire.ChannelKeys keys) : IDisposable
    {
        public string Token { get; } = token;

        public DateTimeOffset RenewAt { get; } = renewAt;

        public PezhVaultWire.ChannelKeys Keys { get; } = keys;

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Keys.Request);
            CryptographicOperations.ZeroMemory(Keys.Response);
            CryptographicOperations.ZeroMemory(Keys.Proof);
        }
    }

    /// <summary>A client.</summary>
    /// <param name="settings">Where the vault is.</param>
    /// <param name="appKey">The app's ES256 private key (kept by the caller; not disposed here).</param>
    /// <param name="clock">The clock (tests).</param>
    /// <param name="timeout">Per-request timeout (default 10 s).</param>
    public PezhVaultClient(PezhVaultSettings settings, ECDsa appKey, Func<DateTimeOffset>? clock = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(appKey);
        if (settings.Url.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The vault's address must be https.", nameof(settings));
        }
        _s = settings;
        _appKey = appKey;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _answerKey = ECDsa.Create();
        _answerKey.ImportSubjectPublicKeyInfo(settings.AnswerKey.Span, out _);
#pragma warning disable CA2000 // The CA lives as long as the handler's callback; the handler is owned by the HttpClient.
        X509Certificate2 ca = X509Certificate2.CreateFromPem(settings.CaPem);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // no proxy in front of the vault
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) => Trusted(ca, cert as X509Certificate2, errors),
            },
        };
        _http = new HttpClient(handler, disposeHandler: true) { BaseAddress = settings.Url, Timeout = timeout ?? TimeSpan.FromSeconds(10) };
#pragma warning restore CA2000
    }

    // The vault's CA is the only anchor; the host name must match; nothing from the OS trust store counts.
    private static bool Trusted(X509Certificate2 ca, X509Certificate2? cert, SslPolicyErrors errors)
    {
        if (cert is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
        {
            return false;
        }
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(cert);
    }

    /// <summary>A new 256-bit data key under the settings' vault key, bound to a context.</summary>
    public async Task<PezhVaultDataKey> DataKeyAsync(ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        JsonObject a = await CallAsync(PezhVaultWire.DataKeyPath(_s.KeyName), new JsonObject
        {
            [PezhVaultWire.BitsField] = 256,
            [PezhVaultWire.IncludePlaintextField] = true,
            [PezhVaultWire.ContextField] = PezhVaultWire.B64Url(context.Span),
        }, cancellationToken).ConfigureAwait(false);
        byte[] key = PezhVaultWire.FromB64Url(Str(a, PezhVaultWire.PlaintextKeyField));
        if (key.Length != 32)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new PezhVaultUnavailableException("The vault gave a data key of the wrong length.");
        }
        JsonObject info = a[PezhVaultWire.KeyInfoField] as JsonObject ?? [];
        return new PezhVaultDataKey(key, Str(a, PezhVaultWire.WrappedKeyField), info["version"]?.ToString() ?? "", info["fingerprint"]?.ToString() ?? "");
    }

    /// <summary>The key inside a wrapped text (the caller zeroes it).</summary>
    public async Task<byte[]> UnwrapAsync(string wrapped, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        JsonObject a = await CallAsync(PezhVaultWire.UnwrapPath(_s.KeyName), new JsonObject
        {
            [PezhVaultWire.WrappedKeyField] = wrapped,
            [PezhVaultWire.ContextField] = PezhVaultWire.B64Url(context.Span),
        }, cancellationToken).ConfigureAwait(false);
        return PezhVaultWire.FromB64Url(Str(a, PezhVaultWire.PlaintextKeyField));
    }

    /// <summary>The same key wrapped under the vault key's newest version (the key itself is not revealed).</summary>
    public async Task<string> RewrapAsync(string wrapped, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        JsonObject a = await CallAsync(PezhVaultWire.RewrapPath(_s.KeyName), new JsonObject
        {
            [PezhVaultWire.WrappedKeyField] = wrapped,
            [PezhVaultWire.ContextField] = PezhVaultWire.B64Url(context.Span),
        }, cancellationToken).ConfigureAwait(false);
        return Str(a, PezhVaultWire.WrappedKeyField);
    }

    private static string Str(JsonObject o, string field) =>
        o[field] is JsonValue v && v.TryGetValue(out string? s) && s is not null ? s
            : throw new PezhVaultUnavailableException("The vault's answer has no " + field + ".");

    // One call: retry the retryable errors (1 s, 2 s, 4 s), sign in again once when the token was refused.
    private async Task<JsonObject> CallAsync(string target, JsonObject body, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PezhVaultUnavailableException? last = null;
            bool signedInAgain = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), cancellationToken).ConfigureAwait(false);
                }
                try
                {
                    Session s = await SessionAsync(cancellationToken).ConfigureAwait(false);
                    Answer a = await PostAsync(target, body, s, cancellationToken).ConfigureAwait(false);
                    if (a.Status == 401)
                    {
                        DropSession();
                        if (signedInAgain)
                        {
                            throw new PezhVaultRefusedException("The vault refused the app's sign-in token twice.");
                        }
                        signedInAgain = true;
                        attempt--;
                        continue;
                    }
                    if (a.Status != 200 || a.Result is null)
                    {
                        throw Failure(a, target);
                    }
                    return a.Result;
                }
                catch (PezhVaultUnavailableException e)
                {
                    last = e;
                    DropSession();
                }
            }
            throw last ?? new PezhVaultUnavailableException("The vault did not answer.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DropSession()
    {
        _session?.Dispose();
        _session = null;
    }

    private async Task<Session> SessionAsync(CancellationToken cancellationToken)
    {
        if (_session is { } s && _clock() < s.RenewAt)
        {
            return s;
        }
        DropSession();
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] ec = PezhVaultWire.RawPoint(eph.ExportParameters(false));
        string jti = PezhVaultWire.B64Url(RandomNumberGenerator.GetBytes(PezhVaultWire.JtiBytes));
        string assertion = Assertion(jti, ec);
        Answer a = await PostAsync(PezhVaultWire.SignInPath, new JsonObject { [PezhVaultWire.AssertionField] = assertion }, null, cancellationToken)
            .ConfigureAwait(false);
        if (a.Status != 200 || a.Result is null)
        {
            throw Failure(a, "sign-in");
        }
        string token = Str(a.Result, PezhVaultWire.TokenField);
        int life = a.Result[PezhVaultWire.ExpiresInField]?.GetValue<int>() ?? 900;
        if (a.Result[PezhVaultWire.ChannelField] is not JsonObject ch)
        {
            throw new PezhVaultUnavailableException("The vault did not open a protected channel (no channel in its sign-in answer).");
        }
        if (ch["v"]?.GetValue<int>() != 1)
        {
            throw new PezhVaultRefusedException("The vault offered a protected channel of another version.");
        }
        byte[] es = PezhVaultWire.FromB64Url(Str(ch, "spk"));
        if (!string.Equals(Str(ch, "bind"), PezhVaultWire.ChannelBind(ec, es), StringComparison.Ordinal))
        {
            throw new PezhVaultUnavailableException("The vault's channel key is not bound to this sign-in; nothing in it was used.");
        }
        using var peer = ECDiffieHellman.Create(PezhVaultWire.FromRawPoint(es));
        byte[] shared = eph.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            _session = new Session(token, _clock().AddSeconds(life * PezhVaultWire.RenewAtShare),
                PezhVaultWire.DeriveChannelKeys(shared, jti, _s.Instance, a.Node, _s.App, ec, es, assertion));
            return _session;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private string Assertion(string jti, byte[] epk)
    {
        long now = _clock().ToUnixTimeSeconds();
        var header = new JsonObject { ["alg"] = "ES256", ["kid"] = _s.Kid, ["typ"] = "JWT" };
        var claims = new JsonObject
        {
            ["iss"] = _s.App,
            ["aud"] = _s.Instance,
            ["iat"] = now,
            ["exp"] = now + PezhVaultWire.AssertionLifetimeSeconds,
            ["jti"] = jti,
            ["epk"] = PezhVaultWire.B64Url(epk),
        };
        string signingInput = PezhVaultWire.B64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + PezhVaultWire.B64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        byte[] sig = _appKey.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + PezhVaultWire.B64Url(sig);
    }

    private sealed record Answer(int Status, string Node, JsonObject? Result, JsonObject? Error);

    private static Exception Failure(Answer a, string what)
    {
        string? code = a.Error?[PezhVaultWire.ErrorCodeField]?.GetValue<string>();
        string message = a.Error?[PezhVaultWire.ErrorMessageField]?.GetValue<string>() ?? "";
        bool retryable = a.Error?[PezhVaultWire.ErrorRetryableField]?.GetValue<bool>() == true;
        string text = "The vault refused " + what + " (" + a.Status.ToString(CultureInfo.InvariantCulture)
            + (code is null ? "" : ", " + code) + (message.Length == 0 ? "" : ": " + message) + ").";
        if (retryable || (code is not null && PezhVaultWire.RetryableCodes.Contains(code)) || (code is null && a.Status is 429 or >= 500))
        {
            return new PezhVaultUnavailableException(text);
        }
        return new PezhVaultRefusedException(text) { Code = code };
    }

    // Sends one request and checks the answer before anything in it is used: the signature over the ten lines (with
    // the kid the onboarding file names), the instance, the nonce, the time. On a channel session the request goes as
    // {"enc"} with the proof, and the result comes back as {"enc"}. Unsigned answers (a sealed vault) are "unavailable".
    private async Task<Answer> PostAsync(string target, JsonObject body, Session? s, CancellationToken cancellationToken)
    {
        string nonce = PezhVaultWire.B64Url(RandomNumberGenerator.GetBytes(PezhVaultWire.NonceBytes));
        byte[] sent;
        if (s is null)
        {
            sent = Encoding.UTF8.GetBytes(body.ToJsonString());
        }
        else
        {
            byte[] plain = Encoding.UTF8.GetBytes(body.ToJsonString());
            try
            {
                string record = PezhVaultWire.SealRecord(s.Keys.Request, plain, PezhVaultWire.RequestAad("POST", target, nonce));
                sent = Encoding.UTF8.GetBytes(new JsonObject { [PezhVaultWire.EncField] = record }.ToJsonString());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        using var req = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(sent) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TryAddWithoutValidation(PezhVaultWire.NonceHeader, nonce);
        req.Headers.TryAddWithoutValidation(PezhVaultWire.ClientHeader, PezhVaultWire.ClientName);
        if (s is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.Token);
            req.Headers.TryAddWithoutValidation(PezhVaultWire.ProofHeader,
                PezhVaultWire.Proof(s.Keys.Proof, "POST", target, nonce, _clock().ToUnixTimeSeconds(), sent));
        }
        HttpResponseMessage resp;
        byte[] raw;
        try
        {
            resp = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            raw = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or System.Security.Authentication.AuthenticationException)
        {
            throw new PezhVaultUnavailableException("The vault cannot be reached: " + e.Message, e);
        }
        using (resp)
        {
            int status = (int)resp.StatusCode;
            JsonObject env;
            try
            {
                env = JsonNode.Parse(raw) as JsonObject ?? throw new PezhVaultUnavailableException("The vault's answer is not an envelope.");
            }
            catch (JsonException e)
            {
                throw new PezhVaultUnavailableException("The vault's answer could not be read; nothing in it was used.", e);
            }
            string F(string name) => env[name] is JsonValue v && v.TryGetValue(out string? x) && x is not null ? x : "";
            string requestId = F(PezhVaultWire.RequestIdField), node = F(PezhVaultWire.NodeField), serverTime = F(PezhVaultWire.ServerTimeField);
            string? why = Unverified(resp, raw, env, F(PezhVaultWire.InstanceField), node, requestId, F(PezhVaultWire.NonceField), nonce, target, status, serverTime);
            if (why is not null)
            {
                // Unsigned answers come only while the vault is sealed: never take data from them.
                throw new PezhVaultUnavailableException("The vault's answer could not be checked (" + why + "); nothing in it was used.");
            }
            JsonObject? error = env[PezhVaultWire.ErrorField] as JsonObject;
            JsonObject? result = env[PezhVaultWire.ResultField] as JsonObject;
            if (s is not null && result is not null)
            {
                string? enc = result[PezhVaultWire.EncField] is JsonValue ev && ev.TryGetValue(out string? e2) ? e2 : null;
                if (enc is null)
                {
                    throw new PezhVaultUnavailableException("The vault answered outside the protected channel; nothing in it was used.");
                }
                byte[] plain;
                try
                {
                    plain = PezhVaultWire.OpenRecord(s.Keys.Response, enc, PezhVaultWire.ResponseAad(requestId, nonce, status, target));
                }
                catch (Exception e) when (e is CryptographicException or FormatException)
                {
                    throw new PezhVaultUnavailableException("The vault's protected answer did not open; nothing in it was used.", e);
                }
                try
                {
                    result = JsonNode.Parse(plain) as JsonObject;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            return new Answer(status, node, result, error);
        }
    }

    private string? Unverified(HttpResponseMessage resp, byte[] raw, JsonObject env, string instance, string node, string requestId,
        string echoedNonce, string nonce, string target, int status, string serverTime)
    {
        _ = env;
        string? header = resp.Headers.TryGetValues(PezhVaultWire.SignatureHeader, out IEnumerable<string>? v) ? v.FirstOrDefault() : null;
        if (PezhVaultWire.ParseSignatureHeader(header) is not { } sig)
        {
            return "not signed";
        }
        if (!string.Equals(sig.Kid, _s.AnswerKeyId, StringComparison.Ordinal))
        {
            return "signed with answer key " + sig.Kid + ", not " + _s.AnswerKeyId;
        }
        if (!string.Equals(instance, _s.Instance, StringComparison.Ordinal))
        {
            return "another instance";
        }
        if (!string.Equals(echoedNonce, nonce, StringComparison.Ordinal))
        {
            return "another request's nonce";
        }
        if (!PezhVaultWire.TryParseServerTime(serverTime, out DateTimeOffset at) || (at - _clock()).Duration() > PezhVaultWire.MaxClockSkew)
        {
            return "its time is more than 2 minutes from ours";
        }
        byte[] text = PezhVaultWire.AnswerSignedText(instance, node, requestId, nonce, "POST", target, status, serverTime, raw);
        return _answerKey.VerifyData(text, sig.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            ? null : "the signature does not match the vault's answer key";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        DropSession();
        _http.Dispose();
        _answerKey.Dispose();
        _gate.Dispose();
    }
}
