// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Crypto.PezhVault;

#pragma warning disable CA2007

namespace Siaara.Viewer.Tests;

/// <summary>
/// The Pezh-Vault root provider against <see cref="TestVault"/>. These show the provider keeps the contract
/// (<see cref="PezhVaultWire"/>) and the rules around it; they are no proof of working with the real vault.
/// </summary>
internal static class VaultTests
{
    private static (string Folder, KeyFileProvider AppStore) Folder(string name)
    {
        string dir = Path.Combine(T.NewTempDir(name), "keys");
        Directory.CreateDirectory(dir);
        return (dir, KeyFileProvider.Create(Path.Combine(dir, "app-store.key")));
    }

    // The onboarding file the test vault script writes, in the format the client reads (PezhVaultWire's names).
    private static string EnvFile(TestVault v, string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "ca.pem"), v.Ca.ExportCertificatePem());
        File.WriteAllText(Path.Combine(dir, "app.key"), v.AppKeyPem);
        string env = Path.Combine(dir, "siaara-test-vault.env");
        File.WriteAllLines(env,
        [
            "# test vault", "Instance=" + TestVault.Instance, "Address=" + v.Url, "AppId=" + TestVault.App,
            "Kid=" + TestVault.Kid, "KeyName=" + TestVault.KeyName, "CaCertificateFile=ca.pem", "PrivateKeyFile=app.key",
            "AnswerKey=" + TestVault.AnswerKeyId + "=" + PezhVaultWire.B64Url(v.Settings.AnswerKey.Span),
        ]);
        return env;
    }

    public static void Register()
    {
        // Expected values below were computed with a separate Python (hashlib / hmac only) implementation of the contract
        // in claude/app/pezh-vault-wire-answers-2026-12-14.md, not with this code. The Vault chat's own vectors are to follow.
        T.Case("vault: known answers for the signed text, the channel keys, the proof, the binding and both AADs", () =>
        {
            static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));
            byte[] text = PezhVaultWire.AnswerSignedText("pzh-test", "node-1", "r1", "nonceX", "post", "/v1/keys/siaara/store-kek/unwrap", 200,
                "2026-10-11T14:30:00Z", "{\"requestId\":\"r1\"}"u8);
            T.Eq(Sha(text), "be5d70c420a9b08923f4c34327e6911b98ed7bfb141bd024753a1f2c5fa79747");
            T.Check(text[^1] != (byte)'\n' && text.Count(b => b == (byte)'\n') == 9, "ten lines, no trailing newline");
            byte[] shared = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
            byte[] ec = [4, .. Enumerable.Range(1, 64).Select(i => (byte)i)];
            byte[] es = [4, .. Enumerable.Range(65, 64).Select(i => (byte)i)];
            PezhVaultWire.ChannelKeys k = PezhVaultWire.DeriveChannelKeys(shared, "jti-test", "pzh-test", "node-1", "siaara", ec, es, "a.b.c");
            T.Eq(Convert.ToHexStringLower(k.Request), "d19669ae2e4396387ae95236487b677aed1910a3306e45ad58d5841fdd005f9a");
            T.Eq(Convert.ToHexStringLower(k.Response), "dedb4b69dce061f688d11cc4d0576dc4239a4cbc0589cfe4aeaa91a3bd7e69cd");
            T.Eq(Convert.ToHexStringLower(k.Proof), "56ba47b1e81092fc5b78193243b35e49b68c38e3629451631488f3b4f4a5eeef");
            T.Eq(PezhVaultWire.Proof(Enumerable.Repeat((byte)7, 32).ToArray(), "POST", "/v1/keys/siaara/store-kek/unwrap", "nonceX", 1760000000,
                "{\"enc\":\"x\"}"u8), "t=1760000000; mac=6HVZdlAkkA5WFCzIxFM6mc-QA47vLimDO1Js3_UmEzk");
            T.Eq(PezhVaultWire.ChannelBind(ec, es), "ZxcHrT233Gak3PXS7RpYXEEgsC56P0VAiOsdvelL3F8");
            T.Eq(Sha(PezhVaultWire.RequestAad("POST", "/v1/x", "n1")), "7f57e666bb9fc37188635bf3d5f28e6533463a555f248bb2b4cbe55dd3401a67");
            T.Eq(Sha(PezhVaultWire.ResponseAad("r1", "n1", 200, "/v1/x")), "f3b69f798bdfff2a8e86ecfdddd628e125eacc30173cd0d93f4bd25f8249e463");
            // Records: a fresh nonce each time; the AAD is bound.
            byte[] key = RandomNumberGenerator.GetBytes(32);
            string r1 = PezhVaultWire.SealRecord(key, "x"u8, "aad"u8), r2 = PezhVaultWire.SealRecord(key, "x"u8, "aad"u8);
            T.Check(r1 != r2 && PezhVaultWire.FromB64Url(r1).Length == 12 + 1 + 16);
            T.Check(PezhVaultWire.OpenRecord(key, r1, "aad"u8).AsSpan().SequenceEqual("x"u8));
            try
            {
                PezhVaultWire.OpenRecord(key, r1, "other"u8);
                T.Check(false, "a record opened under another AAD");
            }
            catch (CryptographicException)
            {
            }
            // The signature header and the raw point.
            T.Check(PezhVaultWire.ParseSignatureHeader("kid=answer-v1; sig=AQID") is { Kid: "answer-v1" } h && h.Signature.Length == 3);
            T.Check(PezhVaultWire.ParseSignatureHeader("sig=AQID") is null);
            using var e = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] pt = PezhVaultWire.RawPoint(e.ExportParameters(false));
            T.Check(pt.Length == 65 && pt[0] == 4 && PezhVaultWire.FromRawPoint(pt).Q.X!.AsSpan().SequenceEqual(e.ExportParameters(false).Q.X));
        });

        T.Case("vault: the onboarding file is read as the bundle writes it (Key=Value after the first '=', base64url answer key with its id)", () =>
        {
            string dir = T.NewTempDir("vault-env");
            using var app = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var answer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllText(Path.Combine(dir, "app.pem"), app.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(Path.Combine(dir, "ca.pem"), "-----BEGIN CERTIFICATE-----\nMA==\n-----END CERTIFICATE-----\n");
            string env = Path.Combine(dir, "siaara-test-vault.env");
            File.WriteAllLines(env,
            [
                "Instance=pzh-hubtest", "Address=https://127.0.0.1:8443", "AppId=siaara", "Kid=k1", "PrivateKeyFile=app.pem",
                "CaCertificateFile=ca.pem", "AnswerKey=answer-v1=" + PezhVaultWire.B64Url(answer.ExportSubjectPublicKeyInfo()), "KeyName=siaara/store-kek",
            ]);
            PezhVaultSettings s = PezhVaultSettings.FromEnvFile(env, out string pem);
            T.Eq(s.Instance, "pzh-hubtest");
            T.Eq(s.App, "siaara");
            T.Eq(s.Kid, "k1");
            T.Eq(s.AnswerKeyId, "answer-v1");
            T.Eq(s.KeyName, "siaara/store-kek");
            T.Check(s.AnswerKey.Span.SequenceEqual(answer.ExportSubjectPublicKeyInfo()));
            T.Check(pem.Contains("PRIVATE KEY", StringComparison.Ordinal));
        });

        T.Case("vault: vault-check passes against a working vault and fails when it is sealed; it writes nothing", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            string dir = T.NewTempDir("vault-check");
            string env = EnvFile(v, dir);
            int before = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length;
            using var said = new StringWriter();
            T.Eq(await Host.VaultCommands.CheckAsync(env, said), 0);
            T.Note(said.ToString());
            T.Check(said.ToString().Contains("a wrong context is refused (BAD_REQUEST)", StringComparison.Ordinal));
            T.Eq(Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length, before);
            v.Sealed = true;
            using var sealedOut = new StringWriter();
            T.Eq(await Host.VaultCommands.CheckAsync(env, sealedOut), 1);
        });

        T.Case("vault: key-store moves an install's KEK under the vault and back; files, recovery key and audit trail stay readable", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            string dir = T.NewTempDir("vault-switch");
            var paths = new Core.Settings.AppPaths(Path.Combine(dir, "data"));
            paths.EnsureCreated();
            IKeyProvider fileRoot = KeyFileProvider.Create(Path.Combine(paths.KeyFolder, "kek-root.key"));
            RecoveryKey recovery;
            byte[] dek = KeyWrap.NewKey();
            byte[] wrapped;
            using (KeyRing ring = KeySetup.Create(paths, fileRoot, out recovery))
            {
                wrapped = ring.Wrap(dek, "f"u8);
            }
            using var said = new StringWriter();
            T.Eq(await Host.VaultCommands.ToVaultAsync(paths, EnvFile(v, Path.Combine(dir, "onboarding")), said), 0);
            using (KeyRing ring = KeySetup.Open(paths))
            {
                T.Check(ring.RootKeyId.StartsWith("pezh-vault:keyfile:", StringComparison.Ordinal), ring.RootKeyId);
                T.Check(ring.IsAvailable);
                T.Check(ring.Unwrap(wrapped, "f"u8).AsSpan().SequenceEqual(dek));
            }
            T.Check(KeyRing.VerifyRecovery(paths.KeyRingFile, recovery));
            // Sealed vault: the install opens locked.
            v.Sealed = true;
            TimeSpan old = PezhVaultProvider.RetryAfter;
            PezhVaultProvider.RetryAfter = TimeSpan.Zero;
            try
            {
                using KeyRing locked = KeySetup.Open(paths);
                T.Check(!locked.IsAvailable);
                T.Eq(await Host.VaultCommands.ToOsAsync(paths, new StringWriter()), 7); // locked: cannot move
            }
            finally
            {
                PezhVaultProvider.RetryAfter = old;
            }
            v.Sealed = false;
            T.Eq(await Host.VaultCommands.ToOsAsync(paths, said), 0);
            using (KeyRing ring = KeySetup.Open(paths))
            {
                T.Check(ring.RootKeyId.StartsWith("keyfile:", StringComparison.Ordinal), ring.RootKeyId);
                T.Check(ring.Unwrap(wrapped, "f"u8).AsSpan().SequenceEqual(dek));
                var files = new Core.Crypto.ProtectedFiles(ring);
                var events = Core.Audit.AuditLog.ReadEntries(paths.AuditFile, files).Where(e => e.Event == "key.store-changed").ToList();
                T.Eq(events.Count, 2);
            }
            recovery.Dispose();
        });

        T.Case("vault: the root key is a vault data key; the KEK is wrapped under it; a reopened provider unwraps it once", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            (string keys, KeyFileProvider store) = Folder("vault-basic");
            using PezhVaultProvider p = PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store);
            T.Eq(v.DataKeys, 1);
            T.Check(p.KeyId == "pezh-vault:" + store.KeyId, p.KeyId);
            string ringPath = Path.Combine(keys, "keyring.json");
            var recovery = RecoveryKey.Create();
            byte[] dek = KeyWrap.NewKey();
            byte[] wrapped;
            using (KeyRing ring = KeyRing.Create(ringPath, p, recovery))
            {
                wrapped = ring.Wrap(dek, "file"u8);
            }
            // The files hold no secret in plain: the root file only wrapped text, the app key wrapped by the OS store.
            string rootText = File.ReadAllText(Path.Combine(keys, PezhVaultProvider.RootFileName));
            T.Check(rootText.Contains("PZC1.", StringComparison.Ordinal) && !rootText.Contains("PRIVATE", StringComparison.Ordinal));
            T.Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(keys, PezhVaultProvider.AppKeyFileName))).Contains("PRIVATE", StringComparison.Ordinal));

            // As the agent does at start: the provider from the ring's recorded key id.
            IKeyProvider? again = RootKeyProviders.FromKeyId(KeyRing.RecordedRootKeyId(ringPath), keys);
            T.Require(again is PezhVaultProvider);
            using (KeyRing ring = KeyRing.Open(ringPath, again!))
            {
                for (int i = 0; i < 20; i++)
                {
                    T.Check(ring.Unwrap(wrapped, "file"u8).AsSpan().SequenceEqual(dek));
                }
            }
            T.Eq(v.Unwraps, 1); // once at start, never per request
            T.Eq(v.SignIns, 2);
            ((IDisposable)again!).Dispose();
        });

        T.Case("vault: a sealed or unreachable vault locks the data (write-only goes on); it opens again when the vault is back", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            (string keys, KeyFileProvider store) = Folder("vault-sealed");
            string ringPath = Path.Combine(keys, "keyring.json");
            using (PezhVaultProvider p = PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store))
            using (KeyRing.Create(ringPath, p, RecoveryKey.Create()))
            {
            }
            v.Sealed = true;
            TimeSpan old = PezhVaultProvider.RetryAfter;
            PezhVaultProvider.RetryAfter = TimeSpan.Zero;
            try
            {
                using var p = (PezhVaultProvider)RootKeyProviders.FromKeyId(KeyRing.RecordedRootKeyId(ringPath), keys)!;
                T.Check(!p.IsAvailable);
                using KeyRing ring = KeyRing.Open(ringPath, p);
                T.Check(ring.LockedReason is not null, "locked");
                T.Check(ring.WrapWriteOnly(KeyWrap.NewKey(), "log"u8).Length > 0); // writing goes on
                v.Sealed = false;
                T.Check(ring.TryUnlock());
                T.Check(ring.LockedReason is null);
            }
            finally
            {
                PezhVaultProvider.RetryAfter = old;
            }
        });

        T.Case("vault: answers that fail their check are never used (wrong answer key, another instance, a clock 3 minutes off)", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            (string keys, KeyFileProvider store) = Folder("vault-signed");
            using (PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store))
            {
            }
            TimeSpan old = PezhVaultProvider.RetryAfter;
            PezhVaultProvider.RetryAfter = TimeSpan.Zero;
            try
            {
                foreach (Action<TestVault> bad in new Action<TestVault>[] { x => x.WrongAnswerKey = true, x => x.WrongInstance = true, x => x.ClockShift = TimeSpan.FromMinutes(3) })
                {
                    v.WrongAnswerKey = false;
                    v.WrongInstance = false;
                    v.ClockShift = TimeSpan.Zero;
                    bad(v);
                    using var p = PezhVaultProvider.Open(keys, store);
                    try
                    {
                        p.Wrap(KeyWrap.NewKey(), "x"u8);
                        T.Check(false, "a bad answer was used");
                    }
                    catch (KeyLockedException e)
                    {
                        T.Check(e.Message.Contains("nothing in it was used", StringComparison.Ordinal), e.Message);
                    }
                }
                v.ClockShift = TimeSpan.FromSeconds(90); // within 2 minutes: fine
                using var good = PezhVaultProvider.Open(keys, store);
                T.Check(good.IsAvailable);
            }
            finally
            {
                PezhVaultProvider.RetryAfter = old;
            }
        });

        T.Case("vault: only the vault's own CA is trusted (a server certificate from another CA is refused)", async () =>
        {
            await using TestVault v = await TestVault.StartAsync(serverFromOtherCa: true);
            (string keys, KeyFileProvider store) = Folder("vault-pin");
            try
            {
                using PezhVaultProvider p = PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store);
                T.Check(false, "an untrusted vault was used");
            }
            catch (KeyLockedException e)
            {
                T.Note(e.Message);
            }
            T.Eq(v.SignIns, 0);
            T.Check(!File.Exists(Path.Combine(keys, PezhVaultProvider.RootFileName)));
        });

        T.Case("vault: a different context is refused; rewrap after a vault key rotation keeps every wrapped key readable", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            (string keys, KeyFileProvider store) = Folder("vault-rotate");
            string ringPath = Path.Combine(keys, "keyring.json");
            byte[] dek = KeyWrap.NewKey();
            byte[] wrapped;
            using (PezhVaultProvider p = PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store))
            using (KeyRing ring = KeyRing.Create(ringPath, p, RecoveryKey.Create()))
            {
                wrapped = ring.Wrap(dek, "f"u8);
            }
            string before = File.ReadAllText(Path.Combine(keys, PezhVaultProvider.RootFileName));
            v.RotateKey();
            using (var p = PezhVaultProvider.Open(keys, store))
            {
                p.RewrapRootInVault();
            }
            T.Eq(v.Rewraps, 1);
            T.Check(File.ReadAllText(Path.Combine(keys, PezhVaultProvider.RootFileName)) != before);
            using (var p = PezhVaultProvider.Open(keys, store))
            using (KeyRing ring = KeyRing.Open(ringPath, p))
            {
                T.Check(ring.Unwrap(wrapped, "f"u8).AsSpan().SequenceEqual(dek));
            }
            // A root file whose context was changed is refused by the vault (BAD_REQUEST), so the data stays locked.
            string path = Path.Combine(keys, PezhVaultProvider.RootFileName);
            string text = File.ReadAllText(path);
            System.Text.Json.Nodes.JsonObject o = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
            o["context"] = PezhVaultWire.B64Url("siaara/root/other"u8);
            File.WriteAllText(path, o.ToJsonString());
            using (var p = PezhVaultProvider.Open(keys, store))
            {
                try
                {
                    p.Unwrap(new byte[60], "f"u8);
                    T.Check(false, "a wrong context was accepted");
                }
                catch (KeyLockedException e)
                {
                    T.Check(e.Message.Contains("BAD_REQUEST", StringComparison.Ordinal), e.Message);
                }
            }
        });

        T.Case("vault: the assertion is ES256 with iss, aud, a lifetime of 30 s, a one-time 18-byte jti and a raw-point epk; an expired token signs in again", async () =>
        {
            await using TestVault v = await TestVault.StartAsync();
            v.TokenSeconds = 3;
            (string keys, KeyFileProvider store) = Folder("vault-token");
            using PezhVaultProvider p = PezhVaultProvider.Create(keys, v.Settings, v.AppKeyPem, store);
            T.Eq(v.SignIns, 1);
            using var app = ECDsa.Create();
            app.ImportFromPem(v.AppKeyPem);
            using var client = new PezhVaultClient(v.Settings, app);
            _ = await client.DataKeyAsync("a"u8.ToArray());
            await Task.Delay(TimeSpan.FromSeconds(3.5));
            _ = await client.DataKeyAsync("b"u8.ToArray()); // the vault refuses the old token: the client signs in again
            T.Eq(v.SignIns, 3);
        });
    }
}
