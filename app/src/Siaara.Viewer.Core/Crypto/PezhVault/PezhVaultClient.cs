// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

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

    /// <summary>The vault's answer-signing public key (P-256 SubjectPublicKeyInfo).</summary>
    public required ReadOnlyMemory<byte> AnswerKey { get; init; }

    /// <summary>
    /// Reads the onboarding file the test vault writes (state/siaara-test-vault.env; KEY=VALUE lines, names in
    /// <see cref="PezhVaultWire"/>). Relative file names are taken from the env file's folder.
    /// </summary>
    /// <param name="envFile">The env file.</param>
    /// <param name="appKeyPem">The app's private key (PKCS#8 or SEC1 PEM) the file points at.</param>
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
            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line[7..];
            }
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                v[line[..eq].Trim()] = line[(eq + 1)..].Trim().Trim('"', '\'');
            }
        }
        string dir = Path.GetDirectoryName(Path.GetFullPath(envFile))!;
        string Need(string name) => v.TryGetValue(name, out string? x) && x.Length > 0 ? x
            : throw new InvalidDataException("The vault file " + envFile + " has no " + name + ".");
        string FileOf(string name) => File.ReadAllText(Path.IsPathRooted(Need(name)) ? Need(name) : Path.Combine(dir, Need(name)));
        appKeyPem = FileOf(PezhVaultWire.EnvAppKeyFile);
        string answer = v.ContainsKey(PezhVaultWire.EnvAnswerKeyFile) ? FileOf(PezhVaultWire.EnvAnswerKeyFile) : Need(PezhVaultWire.EnvAnswerKey);
        return new PezhVaultSettings
        {
            Url = new Uri(Need(PezhVaultWire.EnvUrl)),
            Instance = Need(PezhVaultWire.EnvInstance),
            App = Need(PezhVaultWire.EnvApp),
            Kid = v.TryGetValue(PezhVaultWire.EnvKid, out string? kid) && kid.Length > 0 ? kid : Need(PezhVaultWire.EnvApp),
            KeyName = Need(PezhVaultWire.EnvKey),
            CaPem = FileOf(PezhVaultWire.EnvCaFile),
            AnswerKey = PublicKeyBytes(answer),
        };
    }

    /// <summary>A P-256 public key from PEM or bare base64 SubjectPublicKeyInfo.</summary>
    public static byte[] PublicKeyBytes(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var k = ECDsa.Create();
        if (text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            k.ImportFromPem(text);
        }
        else
        {
            k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text.Trim()), out _);
        }
        return k.ExportSubjectPublicKeyInfo();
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
/// HTTPS with the vault's CA pinned and no proxy; sign-in with an ES256 assertion carrying a fresh channel key;
/// every request and answer sealed in the protected channel (PZH-DES-010); every answer's signature, instance, nonce
/// and time checked before anything in it is used. Wire details: <see cref="PezhVaultWire"/>.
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

    private sealed class Session : IDisposable
    {
        public required string Token { get; init; }
        public required DateTimeOffset RenewAt { get; init; }
        public required byte[] ToVault { get; init; }
        public required byte[] FromVault { get; init; }
        public required byte[] ProofKey { get; init; }
        public long Seq { get; set; }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(ToVault);
            CryptographicOperations.ZeroMemory(FromVault);
            CryptographicOperations.ZeroMemory(ProofKey);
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
            UseProxy = false, // no proxy in front of the vault (CHECKED)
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
            [PezhVaultWire.UnwrapRequestWrappedField] = wrapped,
            [PezhVaultWire.ContextField] = PezhVaultWire.B64Url(context.Span),
        }, cancellationToken).ConfigureAwait(false);
        return PezhVaultWire.FromB64Url(Str(a, PezhVaultWire.UnwrapResultKeyField));
    }

    /// <summary>The same key wrapped under the vault key's newest version (the key itself is not revealed).</summary>
    public async Task<string> RewrapAsync(string wrapped, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
    {
        JsonObject a = await CallAsync(PezhVaultWire.RewrapPath(_s.KeyName), new JsonObject
        {
            [PezhVaultWire.UnwrapRequestWrappedField] = wrapped,
            [PezhVaultWire.ContextField] = PezhVaultWire.B64Url(context.Span),
        }, cancellationToken).ConfigureAwait(false);
        return Str(a, PezhVaultWire.RewrapResultWrappedField);
    }

    private static string Str(JsonObject o, string field) =>
        o[field] is JsonValue v && v.TryGetValue(out string? s) && s is not null ? s
            : throw new PezhVaultUnavailableException("The vault's answer has no " + field + ".");

    // One call: retry the retryable codes (1 s, 2 s, 4 s), sign in again once on 401.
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
                    JsonObject? answer = await SendSealedAsync(s, target, body, cancellationToken).ConfigureAwait(false);
                    if (answer is not null)
                    {
                        return answer;
                    }
                    // 401: the token ended early; sign in again once.
                    DropSession();
                    if (signedInAgain)
                    {
                        throw new PezhVaultRefusedException("The vault refused the app's sign-in token twice.");
                    }
                    signedInAgain = true;
                    attempt--;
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
        string jti = PezhVaultWire.B64Url(RandomNumberGenerator.GetBytes(16));
        string assertion = Assertion(jti, eph.ExportParameters(false));
        (int status, JsonObject? answer) = await PostAsync(PezhVaultWire.SignInPath,
            Encoding.UTF8.GetBytes(new JsonObject { [PezhVaultWire.AssertionField] = assertion }.ToJsonString()), "application/json", null, null, cancellationToken)
            .ConfigureAwait(false);
        if (status != 200 || answer is null)
        {
            throw Failure(status, answer, "sign-in");
        }
        string token = Str(answer, PezhVaultWire.TokenField);
        int life = answer[PezhVaultWire.ExpiresInField]?.GetValue<int>() ?? 900;
        if (answer[PezhVaultWire.ServerEpkField] is not JsonObject jwk)
        {
            throw new PezhVaultUnavailableException("The vault did not open a protected channel (no epk in its sign-in answer).");
        }
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = PezhVaultWire.FromB64Url(jwk["x"]!.GetValue<string>()), Y = PezhVaultWire.FromB64Url(jwk["y"]!.GetValue<string>()) },
        });
        byte[] shared = eph.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            byte[] salt = PezhVaultWire.ChannelSalt(jti);
            _session = new Session
            {
                Token = token,
                RenewAt = _clock().AddSeconds(life * PezhVaultWire.RenewAtShare),
                ToVault = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, PezhVaultWire.InfoClientToVault),
                FromVault = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, PezhVaultWire.InfoVaultToClient),
                ProofKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, PezhVaultWire.InfoProof),
            };
            return _session;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private string Assertion(string jti, ECParameters epk)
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
            [PezhVaultWire.ClientEpkClaim] = new JsonObject
            {
                ["kty"] = "EC", ["crv"] = "P-256", ["x"] = PezhVaultWire.B64Url(epk.Q.X), ["y"] = PezhVaultWire.B64Url(epk.Q.Y),
            },
        };
        string signingInput = PezhVaultWire.B64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + PezhVaultWire.B64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        byte[] sig = _appKey.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + PezhVaultWire.B64Url(sig);
    }

    private async Task<JsonObject?> SendSealedAsync(Session s, string target, JsonObject body, CancellationToken cancellationToken)
    {
        long seq = ++s.Seq;
        byte[] plain = Encoding.UTF8.GetBytes(body.ToJsonString());
        byte[] sealedBody;
        try
        {
            sealedBody = Seal(s.ToVault, false, "POST", target, seq, plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
        (int status, JsonObject? answer) = await PostAsync(target, sealedBody, PezhVaultWire.SealedContentType, s, seq, cancellationToken).ConfigureAwait(false);
        if (status == 401)
        {
            return null;
        }
        if (status != 200 || answer is null)
        {
            throw Failure(status, answer, target);
        }
        return answer;
    }

    private static byte[] Seal(byte[] key, bool fromVault, string method, string target, long seq, ReadOnlySpan<byte> plain)
    {
        byte[] ct = new byte[plain.Length + 16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(PezhVaultWire.RecordNonce(fromVault, seq), plain, ct.AsSpan(0, plain.Length), ct.AsSpan(plain.Length),
                PezhVaultWire.RecordAssociatedData(method, target, seq));
        }
        return Encoding.UTF8.GetBytes(new JsonObject { [PezhVaultWire.SealedSeqField] = seq, [PezhVaultWire.SealedCiphertextField] = PezhVaultWire.B64Url(ct) }.ToJsonString());
    }

    /// <summary>Opens a sealed record (also used by the test vault).</summary>
    internal static byte[] Open(byte[] key, bool fromVault, string method, string target, long expectedSeq, ReadOnlySpan<byte> sealedJson)
    {
        JsonObject o = JsonNode.Parse(sealedJson) as JsonObject ?? throw new CryptographicException("Not a sealed record.");
        long seq = o[PezhVaultWire.SealedSeqField]?.GetValue<long>() ?? -1;
        if (seq != expectedSeq)
        {
            throw new CryptographicException("A sealed record out of order.");
        }
        byte[] ct = PezhVaultWire.FromB64Url(o[PezhVaultWire.SealedCiphertextField]?.GetValue<string>() ?? "");
        if (ct.Length < 16)
        {
            throw new CryptographicException("A sealed record too short.");
        }
        byte[] plain = new byte[ct.Length - 16];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(PezhVaultWire.RecordNonce(fromVault, seq), ct.AsSpan(0, plain.Length), ct.AsSpan(plain.Length), plain,
            PezhVaultWire.RecordAssociatedData(method, target, seq));
        return plain;
    }

    /// <summary>Seals a record (also used by the test vault).</summary>
    internal static byte[] SealRecord(byte[] key, bool fromVault, string method, string target, long seq, ReadOnlySpan<byte> plain) =>
        Seal(key, fromVault, method, target, seq, plain);

    private static Exception Failure(int status, JsonObject? answer, string what)
    {
        string? code = (answer?[PezhVaultWire.ErrorField] as JsonObject)?[PezhVaultWire.ErrorCodeField]?.GetValue<string>();
        string message = (answer?[PezhVaultWire.ErrorField] as JsonObject)?[PezhVaultWire.ErrorMessageField]?.GetValue<string>() ?? "";
        string text = "The vault refused " + what + " (" + status.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (code is null ? "" : ", " + code) + (message.Length == 0 ? "" : ": " + message) + ").";
        if ((code is not null && PezhVaultWire.RetryableCodes.Contains(code)) || status is 0 or 429 or >= 500 && code is null)
        {
            return new PezhVaultUnavailableException(text);
        }
        return new PezhVaultRefusedException(text) { Code = code };
    }

    // Sends one request and checks the answer's signature, instance, nonce and time; unsealed answers on the channel are
    // taken only as errors. Anything that fails a check is "unavailable" and nothing in it is used.
    private async Task<(int Status, JsonObject? Answer)> PostAsync(string target, byte[] body, string contentType, Session? s, long? seq,
        CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");
        string nonce = PezhVaultWire.B64Url(RandomNumberGenerator.GetBytes(16));
        using var req = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        req.Headers.TryAddWithoutValidation(PezhVaultWire.RequestIdHeader, requestId);
        req.Headers.TryAddWithoutValidation(PezhVaultWire.NonceHeader, nonce);
        if (s is not null && seq is long n)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", s.Token);
            req.Headers.TryAddWithoutValidation(PezhVaultWire.ProofHeader,
                PezhVaultWire.B64Url(PezhVaultWire.Proof(s.ProofKey, "POST", target, requestId, nonce, n)));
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
            if (!Verified(resp, raw, requestId, nonce, target, status, out string why))
            {
                // Unsigned answers come only while the vault is sealed: never take data from them (CHECKED).
                throw new PezhVaultUnavailableException("The vault's answer could not be checked (" + why + "); nothing in it was used.");
            }
            bool sealedAnswer = resp.Content.Headers.ContentType?.MediaType == PezhVaultWire.SealedContentType;
            if (s is not null && seq is long sq && sealedAnswer)
            {
                byte[] plain;
                try
                {
                    plain = Open(s.FromVault, true, "POST", target, sq, raw);
                }
                catch (Exception e) when (e is CryptographicException or JsonException or InvalidOperationException or FormatException)
                {
                    throw new PezhVaultUnavailableException("The vault's sealed answer did not open; nothing in it was used.", e);
                }
                try
                {
                    return (status, JsonNode.Parse(plain) as JsonObject);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                }
            }
            if (s is not null && status == 200)
            {
                throw new PezhVaultUnavailableException("The vault answered outside the protected channel; nothing in it was used.");
            }
            try
            {
                return (status, raw.Length == 0 ? null : JsonNode.Parse(raw) as JsonObject);
            }
            catch (JsonException)
            {
                return (status, null);
            }
        }
    }

    private bool Verified(HttpResponseMessage resp, byte[] raw, string requestId, string nonce, string target, int status, out string why)
    {
        string? H(string name) => resp.Headers.TryGetValues(name, out IEnumerable<string>? v) ? v.FirstOrDefault() : null;
        string? sig = H(PezhVaultWire.SignatureHeader), node = H(PezhVaultWire.NodeHeader), time = H(PezhVaultWire.TimeHeader);
        if (sig is null || node is null || time is null)
        {
            why = "not signed";
            return false;
        }
        if (H(PezhVaultWire.RequestIdHeader) is { } rid && rid != requestId)
        {
            why = "another request's answer";
            return false;
        }
        if (!PezhVaultWire.TryParseServerTime(time, out DateTimeOffset at) || (at - _clock()).Duration() > PezhVaultWire.MaxClockSkew)
        {
            why = "its time is more than 2 minutes from ours";
            return false;
        }
        byte[] text = PezhVaultWire.AnswerSignedText(_s.Instance, node, requestId, nonce, "POST", target, status, time, raw);
        byte[] signature;
        try
        {
            signature = PezhVaultWire.FromB64Url(sig);
        }
        catch (FormatException)
        {
            why = "bad signature encoding";
            return false;
        }
        // The instance and nonce are inside the signed text, so a signature for another instance or request fails here.
        if (!_answerKey.VerifyData(text, signature, HashAlgorithmName.SHA256, PezhVaultWire.SignatureFormat))
        {
            why = "the signature does not match the vault's answer key";
            return false;
        }
        why = "";
        return true;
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
