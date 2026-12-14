// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Siaara.Viewer.Core.Crypto.PezhVault;

#pragma warning disable CA2007, CA2000

namespace Siaara.Viewer.Tests;

/// <summary>
/// A small stand-in for a Pezh-Vault, written from the same contract (<see cref="PezhVaultWire"/>) as the client. It
/// shows the provider and the contract agree with each other; it does not show they agree with the real vault (that
/// needs a run against the rc3 / rc4 test instance).
/// </summary>
internal sealed class TestVault : IAsyncDisposable
{
    public const string Instance = "pzh-test", App = "siaara", Kid = "k1", KeyName = "siaara/store-kek";

    private readonly WebApplication _web;
    private readonly ECDsa _answerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _appPublic;
    private readonly List<byte[]> _versions = [RandomNumberGenerator.GetBytes(32)];
    private readonly ConcurrentDictionary<string, bool> _jtis = new();
    private readonly ConcurrentDictionary<string, (PezhVaultWire.ChannelKeys Keys, DateTimeOffset Until)> _tokens = new();

    public X509Certificate2 Ca { get; }

    public string AppKeyPem { get; }

    public Uri Url { get; private set; } = null!;

    /// <summary>Answers SEALED (unsigned), as a sealed vault does.</summary>
    public bool Sealed { get; set; }

    /// <summary>Signs answers with a key the client does not know.</summary>
    public bool WrongAnswerKey { get; set; }

    /// <summary>Puts another instance in the signed text.</summary>
    public bool WrongInstance { get; set; }

    /// <summary>Shifts the server time.</summary>
    public TimeSpan ClockShift { get; set; }

    /// <summary>Token lifetime in seconds.</summary>
    public int TokenSeconds { get; set; } = 900;

    public int SignIns, Unwraps, DataKeys, Rewraps;

    private TestVault(X509Certificate2 ca, X509Certificate2 server, string appKeyPem)
    {
        Ca = ca;
        AppKeyPem = appKeyPem;
        _appPublic = ECDsa.Create();
        _appPublic.ImportFromPem(appKeyPem);
        WebApplicationBuilder b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = server })));
        _web = b.Build();
        _web.MapPost("/v1/auth/sign-in", SignInAsync);
        _web.MapPost("/v1/keys/{a}/{b}/{op}", KeyOpAsync);
    }

    /// <summary>Starts a vault with its own CA (or a server certificate from another CA, to test pinning).</summary>
    public static async Task<TestVault> StartAsync(bool serverFromOtherCa = false)
    {
        (X509Certificate2 ca, ECDsa caKey) = MakeCa("SIAARA test vault CA");
        (X509Certificate2 issuer, ECDsa issuerKey) = serverFromOtherCa ? MakeCa("Someone else's CA") : (ca, caKey);
        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using X509Certificate2 leaf = req.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
        X509Certificate2 server = X509CertificateLoader.LoadPkcs12(leaf.CopyWithPrivateKey(serverKey).Export(X509ContentType.Pkcs12), null);
        using var app = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var v = new TestVault(ca, server, app.ExportPkcs8PrivateKeyPem());
        await v._web.StartAsync();
        string address = v._web.Urls.First();
        v.Url = new Uri(address.Replace("http://", "https://", StringComparison.Ordinal));
        return v;
    }

    private static (X509Certificate2, ECDsa) MakeCa(string name)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return (req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2)), key);
    }

    public PezhVaultSettings Settings => new()
    {
        Url = Url,
        Instance = Instance,
        App = App,
        Kid = Kid,
        KeyName = KeyName,
        CaPem = Ca.ExportCertificatePem(),
        AnswerKeyId = AnswerKeyId,
        AnswerKey = _answerKey.ExportSubjectPublicKeyInfo(),
    };

    /// <summary>Adds a new version of the vault key (rotation in the vault).</summary>
    public void RotateKey() => _versions.Add(RandomNumberGenerator.GetBytes(32));

    // Wrapped text: "PZC1." + base64url(version byte, nonce, ciphertext, tag), the context as associated data.
    private string WrapText(byte[] key, byte[] context)
    {
        int v = _versions.Count - 1;
        byte[] nonce = RandomNumberGenerator.GetBytes(12), ct = new byte[key.Length], tag = new byte[16];
        using (var g = new AesGcm(_versions[v], 16))
        {
            g.Encrypt(nonce, key, ct, tag, context);
        }
        return "PZC1." + PezhVaultWire.B64Url([(byte)v, .. nonce, .. ct, .. tag]);
    }

    private byte[]? UnwrapText(string wrapped, byte[] context)
    {
        if (!wrapped.StartsWith("PZC1.", StringComparison.Ordinal))
        {
            return null;
        }
        byte[] b = PezhVaultWire.FromB64Url(wrapped[5..]);
        if (b.Length != 1 + 12 + 32 + 16 || b[0] >= _versions.Count)
        {
            return null;
        }
        byte[] key = new byte[32];
        try
        {
            using var g = new AesGcm(_versions[b[0]], 16);
            g.Decrypt(b.AsSpan(1, 12), b.AsSpan(13, 32), b.AsSpan(45, 16), key, context);
            return key;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private async Task SignInAsync(HttpContext c)
    {
        Interlocked.Increment(ref SignIns);
        if (Sealed)
        {
            await EnvelopeAsync(c, 503, null, Error("SEALED", true), sign: false);
            return;
        }
        JsonObject body = JsonNode.Parse(await ReadAsync(c)) as JsonObject ?? [];
        string assertion = body["assertion"]?.GetValue<string>() ?? "";
        string[] parts = assertion.Split('.');
        JsonObject? header = parts.Length == 3 ? JsonNode.Parse(PezhVaultWire.FromB64Url(parts[0])) as JsonObject : null;
        JsonObject? claims = parts.Length == 3 ? JsonNode.Parse(PezhVaultWire.FromB64Url(parts[1])) as JsonObject : null;
        bool ok = header is not null && claims is not null
            && header["alg"]?.GetValue<string>() == "ES256" && header["kid"]?.GetValue<string>() == Kid
            && _appPublic.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), PezhVaultWire.FromB64Url(parts[2]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            && claims["iss"]?.GetValue<string>() == App && claims["aud"]?.GetValue<string>() == Instance
            && claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>() == 30
            && Math.Abs(claims["iat"]!.GetValue<long>() - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) < 120
            && PezhVaultWire.FromB64Url(claims["jti"]!.GetValue<string>()).Length == 18
            && _jtis.TryAdd(claims["jti"]!.GetValue<string>(), true);
        // "required": a sign-in without epk is refused.
        if (!ok || claims!["epk"]?.GetValue<string>() is not string epkText)
        {
            await EnvelopeAsync(c, 401, null, Error("UNAUTHORIZED", false), sign: true);
            return;
        }
        byte[] ec = PezhVaultWire.FromB64Url(epkText);
        using var mine = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var theirs = ECDiffieHellman.Create(PezhVaultWire.FromRawPoint(ec));
        byte[] es = PezhVaultWire.RawPoint(mine.ExportParameters(false));
        byte[] shared = mine.DeriveRawSecretAgreement(theirs.PublicKey);
        string token = PezhVaultWire.B64Url(RandomNumberGenerator.GetBytes(24));
        _tokens[token] = (PezhVaultWire.DeriveChannelKeys(shared, claims["jti"]!.GetValue<string>(), Instance, Node, App, ec, es, assertion),
            DateTimeOffset.UtcNow.AddSeconds(TokenSeconds));
        await EnvelopeAsync(c, 200, new JsonObject
        {
            ["token"] = token,
            ["expiresInSeconds"] = TokenSeconds,
            ["appId"] = App,
            ["channel"] = new JsonObject { ["v"] = 1, ["spk"] = PezhVaultWire.B64Url(es), ["bind"] = PezhVaultWire.ChannelBind(ec, es) },
        }, null, sign: true);
    }

    private async Task KeyOpAsync(HttpContext c, string a, string b, string op)
    {
        string name = a + "/" + b;
        string target = c.Request.Path + c.Request.QueryString;
        string nonce = c.Request.Headers[PezhVaultWire.NonceHeader].ToString();
        if (Sealed)
        {
            await EnvelopeAsync(c, 503, null, Error("SEALED", true), sign: false);
            return;
        }
        string auth = c.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !_tokens.TryGetValue(auth[7..], out var t) || t.Until < DateTimeOffset.UtcNow)
        {
            await EnvelopeAsync(c, 401, null, Error("UNAUTHORIZED", false), sign: true);
            return;
        }
        byte[] raw = await ReadAsync(c);
        string proof = c.Request.Headers[PezhVaultWire.ProofHeader].ToString();
        string tPart = proof.Split(';')[0].Trim();
        long ts = tPart.StartsWith("t=", StringComparison.Ordinal) && long.TryParse(tPart[2..], System.Globalization.CultureInfo.InvariantCulture, out long x) ? x : -1;
        if (proof != PezhVaultWire.Proof(t.Keys.Proof, "POST", target, nonce, ts, raw) || Math.Abs(ts - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) > 120)
        {
            await EnvelopeAsync(c, 400, null, Error("BAD_REQUEST", false), sign: true);
            return;
        }
        string enc = (JsonNode.Parse(raw) as JsonObject)?["enc"]?.GetValue<string>() ?? "";
        JsonObject req = JsonNode.Parse(PezhVaultWire.OpenRecord(t.Keys.Request, enc, PezhVaultWire.RequestAad("POST", target, nonce))) as JsonObject ?? [];
        byte[] context = PezhVaultWire.FromB64Url(req["context"]?.GetValue<string>() ?? "");
        JsonObject? answer = null;
        JsonObject? error = null;
        int status = 200;
        if (name != KeyName)
        {
            (status, error) = (403, Error("FORBIDDEN", false));
        }
        else if (op == "data-key")
        {
            Interlocked.Increment(ref DataKeys);
            byte[] k = RandomNumberGenerator.GetBytes(32);
            answer = new JsonObject
            {
                ["wrappedKey"] = WrapText(k, context),
                ["plaintextKey"] = PezhVaultWire.B64Url(k),
                ["key"] = new JsonObject { ["name"] = name, ["version"] = _versions.Count, ["algorithm"] = "AES-256-GCM", ["fingerprint"] = "fp" + _versions.Count },
            };
        }
        else if (op is "unwrap" or "rewrap")
        {
            byte[]? k = UnwrapText(req["wrappedKey"]?.GetValue<string>() ?? "", context);
            if (k is null)
            {
                (status, error) = (400, Error("BAD_REQUEST", false));
            }
            else if (op == "unwrap")
            {
                Interlocked.Increment(ref Unwraps);
                answer = new JsonObject { ["plaintextKey"] = PezhVaultWire.B64Url(k) };
            }
            else
            {
                Interlocked.Increment(ref Rewraps);
                answer = new JsonObject { ["wrappedKey"] = WrapText(k, context) };
            }
        }
        else
        {
            (status, error) = (404, Error("NOT_FOUND", false));
        }
        string requestId = Guid.NewGuid().ToString("N");
        JsonObject? sealedResult = answer is null ? null : new JsonObject
        {
            ["enc"] = PezhVaultWire.SealRecord(t.Keys.Response, Encoding.UTF8.GetBytes(answer.ToJsonString()), PezhVaultWire.ResponseAad(requestId, nonce, status, target)),
        };
        await EnvelopeAsync(c, status, sealedResult, error, sign: true, requestId);
    }

    private static JsonObject Error(string code, bool retryable) =>
        new() { ["code"] = code, ["message"] = code.ToLowerInvariant(), ["retryable"] = retryable };

    private static async Task<byte[]> ReadAsync(HttpContext c)
    {
        using var ms = new MemoryStream();
        await c.Request.Body.CopyToAsync(ms);
        return ms.ToArray();
    }

    public const string Node = "node-1", AnswerKeyId = "answer-v1";

    private async Task EnvelopeAsync(HttpContext c, int status, JsonObject? result, JsonObject? error, bool sign, string? requestId = null)
    {
        requestId ??= Guid.NewGuid().ToString("N");
        string time = (DateTimeOffset.UtcNow + ClockShift).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        string nonce = c.Request.Headers[PezhVaultWire.NonceHeader].ToString();
        string instance = WrongInstance ? "other" : Instance;
        byte[] body = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["requestId"] = requestId, ["node"] = Node, ["nonce"] = nonce, ["serverTime"] = time, ["instance"] = instance, ["auditRef"] = "a1",
            ["result"] = result, ["error"] = error,
        }.ToJsonString());
        c.Response.StatusCode = status;
        c.Response.ContentType = "application/json";
        if (sign)
        {
            string target = c.Request.Path + c.Request.QueryString;
            byte[] text = PezhVaultWire.AnswerSignedText(instance, Node, requestId, nonce, "POST", target, status, time, body);
            using ECDsa? other = WrongAnswerKey ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : null;
            byte[] sig = (other ?? _answerKey).SignData(text, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            c.Response.Headers[PezhVaultWire.SignatureHeader] = "kid=" + AnswerKeyId + "; sig=" + PezhVaultWire.B64Url(sig);
        }
        await c.Response.Body.WriteAsync(body);
    }

    public async ValueTask DisposeAsync()
    {
        await _web.StopAsync();
        await _web.DisposeAsync();
        _answerKey.Dispose();
        _appPublic.Dispose();
    }
}
