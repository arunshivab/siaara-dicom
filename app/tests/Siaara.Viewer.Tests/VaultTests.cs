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
            "# test vault", "PEZHAI_URL=" + v.Url, "PEZHAI_INSTANCE=" + TestVault.Instance, "PEZHAI_APP=" + TestVault.App,
            "PEZHAI_KID=" + TestVault.Kid, "PEZHAI_KEY=" + TestVault.KeyName, "PEZHAI_CA_FILE=ca.pem", "PEZHAI_APP_KEY_FILE=app.key",
            "PEZHAI_ANSWER_KEY=" + Convert.ToBase64String(v.Settings.AnswerKey.Span),
        ]);
        return env;
    }

    public static void Register()
    {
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

        T.Case("vault: the assertion is ES256 with iss, aud, a lifetime of 60 s at most and a one-time jti; an expired token signs in again", async () =>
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
