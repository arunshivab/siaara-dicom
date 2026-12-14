// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siaara.Viewer.Core.Crypto.PezhVault;

/// <summary>
/// Every wire detail of the Pezh-Vault API the viewer depends on, in one place. Source:
/// claude/app/pezh-vault-wire-answers-2026-12-14.md (the Vault chat, from the rc4 Pezhai.Client source; the channel
/// crypto from the rc3 bundle's compiled client), which supersedes the matching parts of
/// claude/app/pezh-vault-reply-2026-12-14.md. Everything here is CONFIRMED by that answer except the two items marked
/// UNCONFIRMED (the Pezhai-Client header's value and the nonce's length).
/// </summary>
internal static class PezhVaultWire
{
    // ---- Paths ----------------------------------------------------------------------------------------------------

    public const string SignInPath = "/v1/auth/sign-in";

    public static string DataKeyPath(string keyName) => "/v1/keys/" + Escape(keyName) + "/data-key";

    public static string UnwrapPath(string keyName) => "/v1/keys/" + Escape(keyName) + "/unwrap";

    public static string RewrapPath(string keyName) => "/v1/keys/" + Escape(keyName) + "/rewrap";

    // The key name's slash stays a path separator ("siaara/store-kek"); the target is signed exactly as sent.
    private static string Escape(string keyName)
    {
        ArgumentNullException.ThrowIfNull(keyName);
        return string.Join('/', keyName.Split('/').Select(Uri.EscapeDataString));
    }

    // ---- Request headers ----------------------------------------------------------------------------------------

    /// <summary>The client's fresh nonce for each request.</summary>
    public const string NonceHeader = "Pezhai-Nonce";

    /// <summary>The client's name. UNCONFIRMED: its value (the answer names the header only).</summary>
    public const string ClientHeader = "Pezhai-Client";

    /// <summary>The value sent in <see cref="ClientHeader"/>. UNCONFIRMED.</summary>
    public const string ClientName = "siaara-viewer/1";

    /// <summary>Bytes of randomness in a nonce (sent base64url). UNCONFIRMED: the length.</summary>
    public const int NonceBytes = 16;

    /// <summary>The per-request proof on a channel session: "t=&lt;unix seconds&gt;; mac=&lt;base64url&gt;".</summary>
    public const string ProofHeader = "Pezhai-Proof";

    // ---- The answer envelope ---------------------------------------------------------------------------------------

    /// <summary>Envelope members of every answer body.</summary>
    public const string RequestIdField = "requestId", NodeField = "node", NonceField = "nonce", ServerTimeField = "serverTime",
        InstanceField = "instance", ResultField = "result", ErrorField = "error";

    /// <summary>Error members: {code, message, retryable, retryAfterSeconds?}; result is null.</summary>
    public const string ErrorCodeField = "code", ErrorMessageField = "message", ErrorRetryableField = "retryable", ErrorRetryAfterField = "retryAfterSeconds";

    /// <summary>Retryable error codes (the error's own "retryable" also counts).</summary>
    public static readonly IReadOnlySet<string> RetryableCodes = new HashSet<string>(StringComparer.Ordinal) { "SEALED", "UNAVAILABLE", "UPGRADE_PENDING" };

    public const string BadRequestCode = "BAD_REQUEST";

    /// <summary>The only answer header: "kid=&lt;answer key id&gt;; sig=&lt;base64url P1363&gt;".</summary>
    public const string SignatureHeader = "Pezhai-Signature";

    public const string AnswerLabel = "pezhai-answer-v1";

    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The signed text: ten lines joined by "\n", no trailing newline - the label, instance, node, requestId, the nonce
    /// sent, the method upper-case, the request target exactly as sent, the status as a decimal number, the serverTime
    /// string exactly as in the body, and base64url(SHA-256(raw response bytes)).
    /// </summary>
    public static byte[] AnswerSignedText(string instance, string node, string requestId, string nonce, string method,
        string target, int status, string serverTime, ReadOnlySpan<byte> rawBody)
    {
        ArgumentNullException.ThrowIfNull(method);
        return Encoding.UTF8.GetBytes(string.Join('\n', AnswerLabel, instance, node, requestId, nonce, method.ToUpperInvariant(), target,
            status.ToString(CultureInfo.InvariantCulture), serverTime, B64Url(SHA256.HashData(rawBody))));
    }

    /// <summary>True when <paramref name="signature"/> (P1363, SHA-256) over the answer's signed text verifies with the answer key.</summary>
    public static bool AnswerSignatureValid(ECDsa answerKey, ReadOnlySpan<byte> signature, string instance, string node, string requestId,
        string nonce, string method, string target, int status, string serverTime, ReadOnlySpan<byte> rawBody)
    {
        ArgumentNullException.ThrowIfNull(answerKey);
        byte[] text = AnswerSignedText(instance, node, requestId, nonce, method, target, status, serverTime, rawBody);
        return answerKey.VerifyData(text, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>Parses "kid=...; sig=..." into its two parts, or null.</summary>
    public static (string Kid, byte[] Signature)? ParseSignatureHeader(string? value)
    {
        if (value is null)
        {
            return null;
        }
        string? kid = null, sig = null;
        foreach (string part in value.Split(';'))
        {
            string p = part.Trim();
            int eq = p.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }
            string name = p[..eq].Trim(), v = p[(eq + 1)..].Trim();
            if (name == "kid")
            {
                kid = v;
            }
            else if (name == "sig")
            {
                sig = v;
            }
        }
        try
        {
            return kid is null || sig is null ? null : (kid, FromB64Url(sig));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The server time string read as UTC (it is signed as the string).</summary>
    public static bool TryParseServerTime(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);

    // ---- Sign-in -------------------------------------------------------------------------------------------------

    public const string AssertionField = "assertion", TokenField = "token", ExpiresInField = "expiresInSeconds", ChannelField = "channel";

    /// <summary>Assertion lifetime: exp = iat + 30.</summary>
    public const int AssertionLifetimeSeconds = 30;

    /// <summary>Bytes of randomness in jti (sent base64url).</summary>
    public const int JtiBytes = 18;

    public const double RenewAtShare = 2.0 / 3.0;

    /// <summary>
    /// The assertion's signing input: base64url(header) "." base64url(claims), header {"alg":"ES256","kid","typ":"JWT"},
    /// claims {"iss","aud","iat","exp"=iat+30,"jti","epk"} in that order, compact JSON.
    /// </summary>
    public static string AssertionSigningInput(string kid, string appId, string instance, long issuedAt, string jti, ReadOnlySpan<byte> clientPoint)
    {
        var header = new JsonObject { ["alg"] = "ES256", ["kid"] = kid, ["typ"] = "JWT" };
        var claims = new JsonObject
        {
            ["iss"] = appId,
            ["aud"] = instance,
            ["iat"] = issuedAt,
            ["exp"] = issuedAt + AssertionLifetimeSeconds,
            ["jti"] = jti,
            ["epk"] = B64Url(clientPoint),
        };
        return B64Url(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + B64Url(Encoding.UTF8.GetBytes(claims.ToJsonString()));
    }

    /// <summary>A P-256 public point as sent: the 65-byte uncompressed point 04 | X | Y.</summary>
    public static byte[] RawPoint(ECParameters p)
    {
        byte[] b = new byte[65];
        b[0] = 4;
        p.Q.X.AsSpan().CopyTo(b.AsSpan(1, 32));
        p.Q.Y.AsSpan().CopyTo(b.AsSpan(33, 32));
        return b;
    }

    /// <summary>The ECParameters of a 65-byte uncompressed point.</summary>
    public static ECParameters FromRawPoint(ReadOnlySpan<byte> point)
    {
        if (point.Length != 65 || point[0] != 4)
        {
            throw new CryptographicException("Not an uncompressed P-256 point.");
        }
        return new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = point.Slice(1, 32).ToArray(), Y = point.Slice(33, 32).ToArray() } };
    }

    /// <summary>The channel's binding: base64url(SHA-256(EC | ES)), checked before anything else in result.channel.</summary>
    public static string ChannelBind(ReadOnlySpan<byte> clientPoint, ReadOnlySpan<byte> vaultPoint) =>
        B64Url(SHA256.HashData([.. clientPoint, .. vaultPoint]));

    // ---- Protected channel ----------------------------------------------------------------------------------------

    /// <summary>The channel's three keys.</summary>
    internal sealed record ChannelKeys(byte[] Request, byte[] Response, byte[] Proof);

    /// <summary>
    /// salt = SHA-256(ASCII(jti)); prk = HMAC-SHA256(salt, shared secret); each key = HKDF-Expand(SHA-256, prk, 32, info)
    /// with info = "pezhai-channel-v1" 00 label 00 instance 00 node 00 appId 00 EC ES SHA-256(assertion as sent).
    /// </summary>
    public static ChannelKeys DeriveChannelKeys(ReadOnlySpan<byte> shared, string jti, string instance, string node, string appId,
        ReadOnlySpan<byte> clientPoint, ReadOnlySpan<byte> vaultPoint, string assertion)
    {
        ArgumentNullException.ThrowIfNull(jti);
        ArgumentNullException.ThrowIfNull(assertion);
        byte[] salt = SHA256.HashData(Encoding.ASCII.GetBytes(jti));
        byte[] prk = HMACSHA256.HashData(salt, shared);
        byte[] assertionHash = SHA256.HashData(Encoding.ASCII.GetBytes(assertion));
        byte[] tail = [.. clientPoint, .. vaultPoint, .. assertionHash];
        byte[] Key(string label)
        {
            byte[] info = [.. Encoding.UTF8.GetBytes("pezhai-channel-v1\0" + label + "\0" + instance + "\0" + node + "\0" + appId + "\0"), .. tail];
            return HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, info);
        }
        try
        {
            return new ChannelKeys(Key("req"), Key("res"), Key("proof"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
        }
    }

    /// <summary>A protected body: {"enc": base64url(nonce12 | ciphertext | tag16)}, a fresh random nonce per record.</summary>
    public const string EncField = "enc";

    /// <summary>Request AAD: "pezhai-req-v1" 00 METHOD 00 rawTarget 00 Pezhai-Nonce.</summary>
    public static byte[] RequestAad(string method, string target, string nonce)
    {
        ArgumentNullException.ThrowIfNull(method);
        return Encoding.UTF8.GetBytes("pezhai-req-v1\0" + method.ToUpperInvariant() + "\0" + target + "\0" + nonce);
    }

    /// <summary>Answer AAD: "pezhai-res-v1" 00 requestId 00 Pezhai-Nonce 00 status 00 rawTarget.</summary>
    public static byte[] ResponseAad(string requestId, string nonce, int status, string target) =>
        Encoding.UTF8.GetBytes("pezhai-res-v1\0" + requestId + "\0" + nonce + "\0" + status.ToString(CultureInfo.InvariantCulture) + "\0" + target);

    /// <summary>Seals one record: base64url(nonce12 | ciphertext | tag16).</summary>
    public static string SealRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad)
    {
        Span<byte> nonce = stackalloc byte[12];
        RandomNumberGenerator.Fill(nonce);
        return SealRecord(key, plain, aad, nonce);
    }

    /// <summary>Seals one record with the given 12-byte nonce (tests use this; the client always takes a fresh random one).</summary>
    internal static string SealRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> nonce12)
    {
        if (nonce12.Length != 12)
        {
            throw new ArgumentException("A record nonce is 12 bytes.", nameof(nonce12));
        }
        byte[] rec = new byte[12 + plain.Length + 16];
        nonce12.CopyTo(rec);
        using (var g = new AesGcm(key, 16))
        {
            g.Encrypt(rec.AsSpan(0, 12), plain, rec.AsSpan(12, plain.Length), rec.AsSpan(12 + plain.Length), aad);
        }
        return B64Url(rec);
    }

    /// <summary>Opens one record; throws <see cref="CryptographicException"/> when it fails its check.</summary>
    public static byte[] OpenRecord(ReadOnlySpan<byte> key, string record, ReadOnlySpan<byte> aad)
    {
        byte[] rec = FromB64Url(record);
        if (rec.Length < 28)
        {
            throw new CryptographicException("A protected record too short.");
        }
        byte[] plain = new byte[rec.Length - 28];
        using var g = new AesGcm(key, 16);
        g.Decrypt(rec.AsSpan(0, 12), rec.AsSpan(12, plain.Length), rec.AsSpan(12 + plain.Length), plain, aad);
        return plain;
    }

    /// <summary>
    /// The proof header's value: "t=&lt;t&gt;; mac=&lt;base64url&gt;", mac = HMAC-SHA256(kProof, UTF-8 of
    /// "pezhai-proof-v1\nMETHOD\nrawTarget\nPezhai-Nonce\nt\n" + base64url(SHA-256(body bytes as sent))).
    /// </summary>
    public static string Proof(ReadOnlySpan<byte> proofKey, string method, string target, string nonce, long unixSeconds, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(method);
        string t = unixSeconds.ToString(CultureInfo.InvariantCulture);
        string text = "pezhai-proof-v1\n" + method.ToUpperInvariant() + "\n" + target + "\n" + nonce + "\n" + t + "\n" + B64Url(SHA256.HashData(body));
        return "t=" + t + "; mac=" + B64Url(HMACSHA256.HashData(proofKey, Encoding.UTF8.GetBytes(text)));
    }

    // ---- Request and answer fields of the key operations ------------------------------------------------------------

    public const string BitsField = "bits", IncludePlaintextField = "includePlaintext", ContextField = "context",
        WrappedKeyField = "wrappedKey", PlaintextKeyField = "plaintextKey", KeyInfoField = "key";

    // ---- Onboarding file -------------------------------------------------------------------------------------------

    /// <summary>Key=Value names (split after the first '=').</summary>
    public const string EnvInstance = "Instance", EnvAddress = "Address", EnvAppId = "AppId", EnvKid = "Kid",
        EnvPrivateKeyFile = "PrivateKeyFile", EnvCaCertificateFile = "CaCertificateFile", EnvAnswerKey = "AnswerKey", EnvKeyName = "KeyName";

    // ---- base64url ------------------------------------------------------------------------------------------------

    public static string B64Url(ReadOnlySpan<byte> data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64Url(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }
}
