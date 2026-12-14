// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Crypto.PezhVault;

namespace Siaara.Viewer.Tests;

/// <summary>
/// The Vault chat's known-answer vectors (Vectors/siaara-wire-test-vectors.json, kept byte for byte as received on
/// 14 Dec 2026; every key in it is fake). The deterministic values are reproduced with the client's own wire code; the
/// three ECDSA signatures are randomised, so they are verified, not reproduced.
/// </summary>
internal static class VaultVectorTests
{
    private static JsonObject s_v = null!;

    private static JsonObject V(string name) => s_v[name]!.AsObject();

    private static string S(JsonObject o, string name) => o[name]!.GetValue<string>();

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private static string ToHex(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(b);

    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

    // A P-256 key from its private scalar alone (the public point is computed, never taken from the file).
    private static ECParameters FromD(string dHex)
    {
        using var k = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = Hex(dHex) });
        return k.ExportParameters(true);
    }

    private static void Refused(Action open)
    {
        try
        {
            open();
        }
        catch (CryptographicException)
        {
            return;
        }
        T.Check(false, "the record opened");
    }

    public static void Register()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Vectors", "siaara-wire-test-vectors.json");
        s_v = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        JsonObject inp = V("inputs");
        string instance = S(inp, "instance"), node = S(inp, "node"), app = S(inp, "appId");

        T.Case("vault vectors: the fake keys in the file match their private scalars (app signing key, answer key)", () =>
        {
            using var appKey = ECDsa.Create(FromD(S(inp, "appSigningPrivateKeyD_hex")));
            T.Eq(PezhVaultWire.B64Url(appKey.ExportSubjectPublicKeyInfo()), S(inp, "appSigningPublicSpki_b64url"));
            using var answerKey = ECDsa.Create(FromD(S(inp, "answerSigningPrivateKeyD_hex")));
            T.Eq(PezhVaultWire.B64Url(answerKey.ExportSubjectPublicKeyInfo()), S(inp, "answerPublicSpki_b64url"));
        });

        T.Case("vault vectors: the onboarding AnswerKey line reads as answer key id answer-v1 with the vector's key", () =>
        {
            string dir = T.NewTempDir("vault-vectors-env");
            using var appKey = ECDsa.Create(FromD(S(inp, "appSigningPrivateKeyD_hex")));
            File.WriteAllText(Path.Combine(dir, "app.key"), appKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(Path.Combine(dir, "ca.pem"), "not read by this test");
            string env = Path.Combine(dir, "kat.env");
            File.WriteAllLines(env,
            [
                "Instance=" + instance, "Address=https://127.0.0.1:8443", "AppId=" + app, "Kid=" + S(inp, "kid"),
                "KeyName=siaara/store-kek", "CaCertificateFile=ca.pem", "PrivateKeyFile=app.key", "AnswerKey=" + S(inp, "AnswerKey_envLine"),
            ]);
            PezhVaultSettings st = PezhVaultSettings.FromEnvFile(env, out string pem);
            T.Eq(st.AnswerKeyId, S(inp, "answerKeyId"));
            T.Eq(PezhVaultWire.B64Url(st.AnswerKey.Span), S(inp, "answerPublicSpki_b64url"));
            T.Eq(st.Instance, instance);
            T.Check(pem.Contains("PRIVATE KEY", StringComparison.Ordinal));
        });

        T.Case("vault vectors 1: the signed sign-in answer - body hash, signed text, signature header, signature verifies", () =>
        {
            JsonObject v1 = V("vector1_signed_answer_signin");
            JsonObject req = v1["request"]!.AsObject();
            byte[] raw = U(S(v1, "responseBodyUtf8"));
            JsonObject env = JsonNode.Parse(raw)!.AsObject();
            T.Eq(PezhVaultWire.B64Url(SHA256.HashData(raw)), S(v1, "bodySha256_b64url"));
            T.Eq(req["target"]!.GetValue<string>(), PezhVaultWire.SignInPath);
            string nonce = S(req, "Pezhai-Nonce");
            int status = v1["responseStatus"]!.GetValue<int>();
            byte[] text = PezhVaultWire.AnswerSignedText(S(env, "instance"), S(env, "node"), S(env, "requestId"), nonce,
                S(req, "method"), S(req, "target"), status, S(env, "serverTime"), raw);
            T.Eq(Encoding.UTF8.GetString(text), S(v1, "signedTextUtf8"));
            T.Eq(ToHex(text), S(v1, "signedTextHex"));
            (string Kid, byte[] Signature) sig = PezhVaultWire.ParseSignatureHeader(S(v1, "Pezhai-Signature"))!.Value;
            T.Eq(sig.Kid, S(inp, "answerKeyId"));
            T.Eq(ToHex(sig.Signature), S(v1, "sig_hex"));
            using var answerKey = ECDsa.Create();
            answerKey.ImportSubjectPublicKeyInfo(PezhVaultWire.FromB64Url(S(inp, "answerPublicSpki_b64url")), out _);
            T.Check(PezhVaultWire.AnswerSignatureValid(answerKey, sig.Signature, S(env, "instance"), S(env, "node"), S(env, "requestId"),
                nonce, "POST", S(req, "target"), status, S(env, "serverTime"), raw));
            // One byte changed in the body, or another nonce: the same signature no longer verifies.
            byte[] bent = (byte[])raw.Clone();
            bent[^3] ^= 1;
            T.Check(!PezhVaultWire.AnswerSignatureValid(answerKey, sig.Signature, S(env, "instance"), S(env, "node"), S(env, "requestId"),
                nonce, "POST", S(req, "target"), status, S(env, "serverTime"), bent));
            T.Check(!PezhVaultWire.AnswerSignatureValid(answerKey, sig.Signature, S(env, "instance"), S(env, "node"), S(env, "requestId"),
                "AAAAAAAAAAAAAAAAAAAAAA", "POST", S(req, "target"), status, S(env, "serverTime"), raw));
            // The channel in the answer binds the vector's two points.
            JsonObject ch = env["result"]!["channel"]!.AsObject();
            T.Eq(ch["v"]!.GetValue<int>(), 1);
            JsonObject v2 = V("vector2_channel_setup");
            T.Eq(S(ch, "spk"), S(v2, "vaultPoint_ES_b64url(spk)"));
            T.Eq(S(ch, "bind"), PezhVaultWire.ChannelBind(Hex(S(v2, "clientPoint_EC_hex")), Hex(S(v2, "vaultPoint_ES_hex"))));
        });

        T.Case("vault vectors 2: channel set-up - points, assertion signing input, assertion signature, bind, Z, salt, prk, info and the three keys", () =>
        {
            JsonObject v2 = V("vector2_channel_setup");
            ECParameters client = FromD(S(inp, "clientEphemeralPrivateD_hex"));
            ECParameters vault = FromD(S(inp, "vaultEphemeralPrivateD_hex"));
            byte[] ec = PezhVaultWire.RawPoint(client), es = PezhVaultWire.RawPoint(vault);
            T.Eq(ToHex(ec), S(v2, "clientPoint_EC_hex"));
            T.Eq(PezhVaultWire.B64Url(ec), S(v2, "clientPoint_EC_b64url(epk)"));
            T.Eq(ToHex(es), S(v2, "vaultPoint_ES_hex"));
            T.Eq(PezhVaultWire.B64Url(es), S(v2, "vaultPoint_ES_b64url(spk)"));
            T.Eq(ToHex(PezhVaultWire.RawPoint(PezhVaultWire.FromRawPoint(es))), S(v2, "vaultPoint_ES_hex"));

            // The client builds exactly the same header and claims bytes.
            string jti = S(v2, "jti");
            T.Eq(PezhVaultWire.FromB64Url(jti).Length, PezhVaultWire.JtiBytes);
            JsonObject claims = JsonNode.Parse(S(v2, "assertionPayloadJson"))!.AsObject();
            long iat = claims["iat"]!.GetValue<long>();
            string assertion = S(v2, "assertion");
            string signingInput = PezhVaultWire.AssertionSigningInput(S(inp, "kid"), app, instance, iat, jti, ec);
            T.Eq(signingInput, assertion[..assertion.LastIndexOf('.')]);
            T.Eq(Encoding.UTF8.GetString(PezhVaultWire.FromB64Url(signingInput.Split('.')[0])), S(v2, "assertionHeaderJson"));
            T.Eq(Encoding.UTF8.GetString(PezhVaultWire.FromB64Url(signingInput.Split('.')[1])), S(v2, "assertionPayloadJson"));
            using var appPub = ECDsa.Create();
            appPub.ImportSubjectPublicKeyInfo(PezhVaultWire.FromB64Url(S(inp, "appSigningPublicSpki_b64url")), out _);
            T.Check(appPub.VerifyData(Encoding.ASCII.GetBytes(signingInput), PezhVaultWire.FromB64Url(assertion[(assertion.LastIndexOf('.') + 1)..]),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            T.Eq(ToHex(SHA256.HashData(Encoding.ASCII.GetBytes(assertion))), S(v2, "assertionSha256_hex"));
            T.Eq(PezhVaultWire.ChannelBind(ec, es), S(v2, "bind_b64url"));

            // Z, as the client computes it (its ephemeral private key, the vault's raw point).
            using var eph = ECDiffieHellman.Create(client);
            using var peer = ECDiffieHellman.Create(PezhVaultWire.FromRawPoint(es));
            byte[] z = eph.DeriveRawSecretAgreement(peer.PublicKey);
            T.Eq(ToHex(z), S(v2, "sharedSecretZ_hex"));

            // The intermediate values, from the formula the wire code uses.
            byte[] salt = SHA256.HashData(Encoding.ASCII.GetBytes(jti));
            T.Eq(ToHex(salt), S(v2, "salt_hex"));
            T.Eq(ToHex(HMACSHA256.HashData(salt, z)), S(v2, "prk_hex"));
            byte[] Info(string label) => [.. U("pezhai-channel-v1\0" + label + "\0" + instance + "\0" + node + "\0" + app + "\0"), .. ec, .. es,
                .. SHA256.HashData(Encoding.ASCII.GetBytes(assertion))];
            T.Eq(ToHex(Info("req")), S(v2, "info_req_hex"));
            T.Eq(ToHex(Info("res")), S(v2, "info_res_hex"));
            T.Eq(ToHex(Info("proof")), S(v2, "info_proof_hex"));

            PezhVaultWire.ChannelKeys k = PezhVaultWire.DeriveChannelKeys(z, jti, instance, node, app, ec, es, assertion);
            T.Eq(ToHex(k.Request), S(v2, "kReq_hex"));
            T.Eq(ToHex(k.Response), S(v2, "kRes_hex"));
            T.Eq(ToHex(k.Proof), S(v2, "kProof_hex"));
        });

        T.Case("vault vectors 3a: the request record - target, AAD, sealed record and body; the given record opens", () =>
        {
            JsonObject v3 = V("vector3a_request_record");
            byte[] kReq = Hex(S(V("vector2_channel_setup"), "kReq_hex"));
            T.Eq(PezhVaultWire.UnwrapPath("siaara/store-kek"), S(v3, "rawTarget"));
            byte[] aad = PezhVaultWire.RequestAad(S(v3, "method"), S(v3, "rawTarget"), S(v3, "Pezhai-Nonce"));
            T.Eq(ToHex(aad), S(v3, "aad_hex"));
            byte[] plain = U(S(v3, "plaintextUtf8"));
            string rec = PezhVaultWire.SealRecord(kReq, plain, aad, Hex(S(v3, "nonce12_hex")));
            T.Eq(rec, S(v3, "record_b64url"));
            T.Eq(new JsonObject { [PezhVaultWire.EncField] = rec }.ToJsonString(), S(v3, "requestBodyUtf8"));
            T.Check(PezhVaultWire.OpenRecord(kReq, S(v3, "record_b64url"), aad).AsSpan().SequenceEqual(plain));
            // Under the answer key, or another AAD, it does not open.
            byte[] kRes = Hex(S(V("vector2_channel_setup"), "kRes_hex"));
            Refused(() => PezhVaultWire.OpenRecord(kRes, rec, aad));
            Refused(() => PezhVaultWire.OpenRecord(kReq, rec, PezhVaultWire.RequestAad("POST", "/v1/keys/siaara/store-kek/rewrap", S(v3, "Pezhai-Nonce"))));
        });

        T.Case("vault vectors 3b: the answer record - AAD, sealed record, envelope signature; the given record opens", () =>
        {
            JsonObject v3 = V("vector3b_answer_record");
            byte[] kRes = Hex(S(V("vector2_channel_setup"), "kRes_hex"));
            int status = v3["status"]!.GetValue<int>();
            byte[] aad = PezhVaultWire.ResponseAad(S(v3, "requestId"), S(v3, "Pezhai-Nonce"), status, S(v3, "rawTarget"));
            T.Eq(ToHex(aad), S(v3, "aad_hex"));
            byte[] plain = U(S(v3, "plaintextUtf8"));
            T.Eq(PezhVaultWire.SealRecord(kRes, plain, aad, Hex(S(v3, "nonce12_hex"))), S(v3, "record_b64url"));
            byte[] raw = U(S(v3, "responseBodyUtf8"));
            JsonObject env = JsonNode.Parse(raw)!.AsObject();
            string enc = env["result"]![PezhVaultWire.EncField]!.GetValue<string>();
            T.Eq(enc, S(v3, "record_b64url"));
            T.Check(PezhVaultWire.OpenRecord(kRes, enc, aad).AsSpan().SequenceEqual(plain));
            byte[] text = PezhVaultWire.AnswerSignedText(S(env, "instance"), S(env, "node"), S(env, "requestId"), S(v3, "Pezhai-Nonce"),
                "POST", S(v3, "rawTarget"), status, S(env, "serverTime"), raw);
            T.Eq(Encoding.UTF8.GetString(text), S(v3, "signedTextUtf8"));
            (string Kid, byte[] Signature) sig = PezhVaultWire.ParseSignatureHeader(S(v3, "Pezhai-Signature"))!.Value;
            T.Eq(sig.Kid, S(inp, "answerKeyId"));
            using var answerKey = ECDsa.Create();
            answerKey.ImportSubjectPublicKeyInfo(PezhVaultWire.FromB64Url(S(inp, "answerPublicSpki_b64url")), out _);
            T.Check(PezhVaultWire.AnswerSignatureValid(answerKey, sig.Signature, S(env, "instance"), S(env, "node"), S(env, "requestId"),
                S(v3, "Pezhai-Nonce"), "POST", S(v3, "rawTarget"), status, S(env, "serverTime"), raw));
            // The decrypted answer carries the fields the client reads.
            JsonObject result = JsonNode.Parse(plain)!.AsObject();
            T.Eq(PezhVaultWire.FromB64Url(S(result, PezhVaultWire.PlaintextKeyField)).Length, 32);
            T.Check(result[PezhVaultWire.KeyInfoField] is JsonObject);
        });

        T.Case("vault vectors 4: the proof - body hash and Pezhai-Proof header value", () =>
        {
            JsonObject v4 = V("vector4_proof");
            byte[] kProof = Hex(S(V("vector2_channel_setup"), "kProof_hex"));
            byte[] body = U(S(v4, "bodyUtf8"));
            T.Eq(S(v4, "bodyUtf8"), S(V("vector3a_request_record"), "requestBodyUtf8"));
            T.Eq(PezhVaultWire.B64Url(SHA256.HashData(body)), S(v4, "bodySha256_b64url"));
            T.Eq(ToHex(U(S(v4, "macInputUtf8"))), ToHex(U("pezhai-proof-v1\nPOST\n" + S(v4, "rawTarget") + "\n" + S(v4, "Pezhai-Nonce") + "\n"
                + v4["t"]!.GetValue<long>().ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + S(v4, "bodySha256_b64url"))));
            string proof = PezhVaultWire.Proof(kProof, S(v4, "method"), S(v4, "rawTarget"), S(v4, "Pezhai-Nonce"), v4["t"]!.GetValue<long>(), body);
            T.Eq(PezhVaultWire.ProofHeader + ": " + proof, S(v4, "header"));
            T.Check(proof.EndsWith("mac=" + S(v4, "mac_b64url"), StringComparison.Ordinal));
        });
    }
}
