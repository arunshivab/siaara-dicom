// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Siaara.Viewer.Core.Crypto.PezhVault;

/// <summary>
/// Every wire detail of the Pezh-Vault API the viewer depends on, in one place (coordinator, 14 Dec 2026: "the
/// unchecked names isolated in one place"). Source: claude/app/pezh-vault-reply-2026-12-14.md (Pezhai design documents
/// PZH-DES-002, 004, 009, 010 as relayed by the Vault chat).
/// <para>
/// <b>CHECKED</b> marks what that reply states, including the field names and the signed-answer text the Vault chat
/// confirmed at 01:10 IST from the rc4 client (relayed 14 Dec, 09:50 IST). <b>UNCHECKED</b> marks what it still does
/// not state (header names other than the signature's, the time format, the error body, the sign-in answer's token
/// field, the protected channel's record format, the onboarding file): those are the App chat's reading, asked of the
/// Vault chat on 14 Dec, and must be confirmed before use with a real vault. Nothing outside this file names a header,
/// field, label or format.
/// </para>
/// </summary>
internal static class PezhVaultWire
{
    // ---- Paths (CHECKED) -----------------------------------------------------------------------------------------

    /// <summary>Sign-in. CHECKED.</summary>
    public const string SignInPath = "/v1/auth/sign-in";

    /// <summary>A new data key under a vault key. CHECKED.</summary>
    public static string DataKeyPath(string keyName) => "/v1/keys/" + EscapeKeyName(keyName) + "/data-key";

    /// <summary>Unwrap. CHECKED.</summary>
    public static string UnwrapPath(string keyName) => "/v1/keys/" + EscapeKeyName(keyName) + "/unwrap";

    /// <summary>Rewrap. CHECKED.</summary>
    public static string RewrapPath(string keyName) => "/v1/keys/" + EscapeKeyName(keyName) + "/rewrap";

    // A key name such as "siaara/store-kek" keeps its slash in the path. UNCHECKED: whether the slash is sent as is or
    // escaped; the reply writes {name} with the name "siaara/store-kek".
    private static string EscapeKeyName(string keyName) =>
        string.Join('/', keyName.Split('/').Select(Uri.EscapeDataString));

    // ---- Request and answer fields -------------------------------------------------------------------------------

    /// <summary>Sign-in request: the compact JWS. CHECKED.</summary>
    public const string AssertionField = "assertion";

    /// <summary>Sign-in answer: the bearer token. UNCHECKED (reply says "an opaque token").</summary>
    public const string TokenField = "token";

    /// <summary>Sign-in answer: lifetime in seconds. CHECKED.</summary>
    public const string ExpiresInField = "expiresInSeconds";

    /// <summary>Sign-in answer: the vault's channel public key (JWK). UNCHECKED (reply: "ECDH ..." without the field).</summary>
    public const string ServerEpkField = "epk";

    /// <summary>Data-key request fields. CHECKED.</summary>
    public const string BitsField = "bits", IncludePlaintextField = "includePlaintext", ContextField = "context";

    /// <summary>Data-key answer fields. CHECKED.</summary>
    public const string WrappedKeyField = "wrappedKey", PlaintextKeyField = "plaintextKey", KeyInfoField = "key";

    /// <summary>Unwrap / rewrap request: the wrapped text (context optional, AES-GCM associated data). CHECKED.</summary>
    public const string UnwrapRequestWrappedField = "wrappedKey";

    /// <summary>Unwrap answer: the key, base64url. CHECKED. (The "key" member is not relied on in unwrap / rewrap answers.)</summary>
    public const string UnwrapResultKeyField = "plaintextKey";

    /// <summary>Rewrap answer: the new wrapped text under the newest key version. CHECKED.</summary>
    public const string RewrapResultWrappedField = "wrappedKey";

    /// <summary>Error answer: {"error":{"code":"SEALED","message":"..."}}. UNCHECKED.</summary>
    public const string ErrorField = "error", ErrorCodeField = "code", ErrorMessageField = "message";

    /// <summary>Retryable error codes. CHECKED.</summary>
    public static readonly IReadOnlySet<string> RetryableCodes = new HashSet<string>(StringComparer.Ordinal) { "SEALED", "UNAVAILABLE", "UPGRADE_PENDING" };

    /// <summary>The permanent "bad request" code (wrong context among others). CHECKED.</summary>
    public const string BadRequestCode = "BAD_REQUEST";

    // ---- Sign-in assertion (CHECKED except epk's form) --------------------------------------------------------------

    /// <summary>Longest assertion lifetime (exp - iat). CHECKED: at most 60 s.</summary>
    public const int AssertionLifetimeSeconds = 60;

    /// <summary>Sign in again at this share of the token's lifetime. CHECKED: about two-thirds.</summary>
    public const double RenewAtShare = 2.0 / 3.0;

    /// <summary>The epk claim is a public JWK {kty, crv, x, y}. UNCHECKED (JWK is JOSE's form; the reply only says "a fresh P-256 public key").</summary>
    public const string ClientEpkClaim = "epk";

    // ---- Signed answers --------------------------------------------------------------------------------------------

    /// <summary>Header the client sends its random nonce in. UNCHECKED (named after the confirmed Pezhai-Signature).</summary>
    public const string NonceHeader = "Pezhai-Nonce";

    /// <summary>Header carrying the request id (the client's, echoed). UNCHECKED.</summary>
    public const string RequestIdHeader = "Pezhai-Request-Id";

    /// <summary>The signature header. CHECKED.</summary>
    public const string SignatureHeader = "Pezhai-Signature";

    /// <summary>Answer headers for the node and the server time. UNCHECKED.</summary>
    public const string NodeHeader = "Pezhai-Node", TimeHeader = "Pezhai-Server-Time";

    /// <summary>The label line that starts the signed text. CHECKED (DES-004 §6.1).</summary>
    public const string AnswerLabel = "pezhai-answer-v1";

    /// <summary>Largest gap between the vault's clock and ours. CHECKED: 2 minutes.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The signed text of an answer. CHECKED (DES-004 §6.1): label, instance, node, request id, the nonce sent, HTTP
    /// method, the request target exactly as sent (path and query, not decoded), HTTP status, server time, and the
    /// base64url SHA-256 of the body, joined by "\n". (The reply calls this "nine lines" but lists ten items; the ten
    /// listed are used.) UNCHECKED: no trailing newline; the status as a decimal number.
    /// </summary>
    public static byte[] AnswerSignedText(string instance, string node, string requestId, string nonce, string method,
        string target, int status, string serverTime, ReadOnlySpan<byte> body) =>
        Encoding.UTF8.GetBytes(string.Join('\n', AnswerLabel, instance, node, requestId, nonce, method, target,
            status.ToString(CultureInfo.InvariantCulture), serverTime, B64Url(SHA256.HashData(body))));

    /// <summary>The server time header's form: RFC 3339 UTC. UNCHECKED.</summary>
    public static bool TryParseServerTime(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);

    /// <summary>The signature: ECDSA P-256 over SHA-256, IEEE P1363 (r||s). CHECKED; its text encoding in the header (base64url) UNCHECKED.</summary>
    public const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    // ---- Protected channel (PZH-DES-010). All UNCHECKED beyond "epk, ECDH, HKDF-SHA-256, AES-256-GCM records, a
    // per-request proof". ------------------------------------------------------------------------------------------

    /// <summary>Content type of a protected body. UNCHECKED.</summary>
    public const string SealedContentType = "application/pzh-sealed+json";

    /// <summary>Protected body fields: {"seq": n, "ct": base64url(ciphertext || tag)}. UNCHECKED.</summary>
    public const string SealedSeqField = "seq", SealedCiphertextField = "ct";

    /// <summary>Header carrying the per-request proof. UNCHECKED.</summary>
    public const string ProofHeader = "Pzh-Proof";

    /// <summary>HKDF salt: SHA-256 of the sign-in assertion's jti. UNCHECKED.</summary>
    public static byte[] ChannelSalt(string jti) => SHA256.HashData(Encoding.UTF8.GetBytes(jti));

    /// <summary>HKDF info strings for the three channel keys. UNCHECKED.</summary>
    public static readonly byte[] InfoClientToVault = "PZH-DES-010 c2v"u8.ToArray(),
        InfoVaultToClient = "PZH-DES-010 v2c"u8.ToArray(), InfoProof = "PZH-DES-010 proof"u8.ToArray();

    /// <summary>GCM nonce: 4 bytes of direction (0 client to vault, 1 vault to client) then the 8-byte sequence, big-endian. UNCHECKED.</summary>
    public static byte[] RecordNonce(bool fromVault, long seq)
    {
        byte[] n = new byte[12];
        n[3] = fromVault ? (byte)1 : (byte)0;
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), seq);
        return n;
    }

    /// <summary>Associated data of a record: method, target and sequence, joined by newlines. UNCHECKED.</summary>
    public static byte[] RecordAssociatedData(string method, string target, long seq) =>
        Encoding.UTF8.GetBytes(method.ToUpperInvariant() + "\n" + target + "\n" + seq.ToString(CultureInfo.InvariantCulture));

    /// <summary>The proof: HMAC-SHA256 with the proof key over method, target, request id, nonce and sequence. UNCHECKED.</summary>
    public static byte[] Proof(ReadOnlySpan<byte> proofKey, string method, string target, string requestId, string nonce, long seq) =>
        HMACSHA256.HashData(proofKey, Encoding.UTF8.GetBytes(string.Join('\n', method.ToUpperInvariant(), target, requestId, nonce,
            seq.ToString(CultureInfo.InvariantCulture))));

    // ---- Onboarding (state/siaara-test-vault.env). All UNCHECKED beyond "address, CA file, app key file, public answer key". ----

    /// <summary>KEY=VALUE names in the onboarding env file. UNCHECKED.</summary>
    public const string EnvUrl = "PEZHAI_URL", EnvCaFile = "PEZHAI_CA_FILE", EnvAppKeyFile = "PEZHAI_APP_KEY_FILE",
        EnvAnswerKey = "PEZHAI_ANSWER_KEY", EnvAnswerKeyFile = "PEZHAI_ANSWER_KEY_FILE", EnvInstance = "PEZHAI_INSTANCE",
        EnvApp = "PEZHAI_APP", EnvKid = "PEZHAI_KID", EnvKey = "PEZHAI_KEY";

    /// <summary>Base64url without padding (JOSE). CHECKED for JWS and the data-key fields.</summary>
    public static string B64Url(ReadOnlySpan<byte> data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Decodes base64url, with or without padding.</summary>
    public static byte[] FromB64Url(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }
}
