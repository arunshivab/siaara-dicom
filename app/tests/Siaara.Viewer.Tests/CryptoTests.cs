// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Crypto;

namespace Siaara.Viewer.Tests;

/// <summary>M3 Step 1, section 3: envelope format, key ring, write-only fall-back, recovery key, rotation (Rule-5 list section 6).</summary>
internal static class CryptoTests
{
    private static T2 Throws<T2>(Action a) where T2 : Exception
    {
        try
        {
            a();
        }
        catch (T2 e)
        {
            return e;
        }
#pragma warning disable CA1031 // The test reports the wrong exception type.
        catch (Exception e)
#pragma warning restore CA1031
        {
            T.Check(false, "expected " + typeof(T2).Name + ", got " + e.GetType().Name + ": " + e.Message);
            return null!;
        }
        T.Check(false, "expected " + typeof(T2).Name + ", nothing thrown");
        return null!;
    }

    public static void Register()
    {
        T.Case("crypto: key wraps round-trip; another key, another context or a changed byte is refused", () =>
        {
            byte[] k = KeyWrap.NewKey(), dek = KeyWrap.NewKey(), ctx = Encoding.UTF8.GetBytes("a"), other = Encoding.UTF8.GetBytes("b");
            byte[] w = KeyWrap.Seal(k, dek, ctx);
            T.Check(KeyWrap.Open(k, w, ctx).AsSpan().SequenceEqual(dek));
            Throws<CryptographicException>(() => KeyWrap.Open(KeyWrap.NewKey(), w, ctx));
            Throws<CryptographicException>(() => KeyWrap.Open(k, w, other));
            w[^1] ^= 1;
            Throws<CryptographicException>(() => KeyWrap.Open(k, w, ctx));
            T.Check(!KeyWrap.Seal(k, dek, ctx).AsSpan().SequenceEqual(KeyWrap.Seal(k, dek, ctx))); // fresh nonce each time

            using var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            byte[] pw = KeyWrap.SealToPublic(pair.ExportSubjectPublicKeyInfo(), dek, ctx);
            T.Check(KeyWrap.IsPublicForm(pw));
            T.Check(KeyWrap.OpenFromPublic(pair, pw, ctx).AsSpan().SequenceEqual(dek));
            using var stranger = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            Throws<CryptographicException>(() => KeyWrap.OpenFromPublic(stranger, pw, ctx));
            Throws<CryptographicException>(() => KeyWrap.OpenFromPublic(pair, pw, other));
        });

        T.Case("crypto: recovery key is 8 groups of 7 plus a 5-character check group; typing errors and a wrong check group are caught", () =>
        {
            using RecoveryKey rk = RecoveryKey.Create();
            string shown = rk.ToDisplayString();
            string[] groups = shown.Split('-');
            T.Eq(groups.Length, 9);
            T.Check(groups.Take(8).All(g => g.Length == 7) && groups[8].Length == 5);
            T.Check(shown.All(c => c == '-' || (c >= 'A' && c <= 'Z') || (c >= '2' && c <= '7')));
            T.Eq(groups[8], rk.CheckGroup());
            T.Check(rk.CheckGroupMatches(groups[8].ToLowerInvariant()));
            T.Check(!rk.CheckGroupMatches("AAAAA") || groups[8] == "AAAAA");

            using (RecoveryKey back = RecoveryKey.Parse(shown.ToLowerInvariant().Replace('-', ' ')))
            {
                T.Check(back.WrappingKey().AsSpan().SequenceEqual(rk.WrappingKey()));
            }
            using (RecoveryKey noCheck = RecoveryKey.Parse(string.Join("-", groups.Take(8))))
            {
                T.Eq(noCheck.CheckGroup(), groups[8]);
            }
            char[] typo = shown.ToCharArray();
            typo[3] = typo[3] == 'A' ? 'B' : 'A';
            Throws<FormatException>(() => RecoveryKey.Parse(new string(typo)));
            string wrongCheck = string.Join("-", groups.Take(8)) + "-" + (groups[8] == "AAAAA" ? "BBBBB" : "AAAAA");
            Throws<FormatException>(() => RecoveryKey.Parse(wrongCheck));
            Throws<FormatException>(() => RecoveryKey.Parse("ABCDEFG-1234567"));
        });

        T.Case("crypto: whole file round trip; wrong install, swapped name or kind, changed byte and truncation are refused, never repaired", () =>
        {
            string dir = T.NewTempDir("env-whole");
            using RecoveryKey rk = RecoveryKey.Create();
            using KeyRing ring = KeyRing.Create(Path.Combine(dir, "keyring.json"), KeyFileProvider.Create(Path.Combine(dir, "root.key")), rk);
            using RecoveryKey rk2 = RecoveryKey.Create();
            using KeyRing otherInstall = KeyRing.Create(Path.Combine(dir, "other.json"), KeyFileProvider.Create(Path.Combine(dir, "other.key")), rk2);
            byte[] plain = Encoding.UTF8.GetBytes("{\"patient\":\"Müller^Zoë  \"}"); // values carried exactly, double space included
            byte[] file = Envelope.SealWhole(ring, "settings", "user:os:alice", plain);
            T.Check(EnvelopeHeader.IsEnvelope(file));
            T.Check(file.AsSpan().IndexOf(plain.AsSpan(2, 10)) < 0); // no plain text in the file
            T.Check(Envelope.OpenWhole(ring, "settings", "user:os:alice", file).AsSpan().SequenceEqual(plain));
            Throws<CryptographicException>(() => Envelope.OpenWhole(otherInstall, "settings", "user:os:alice", file));
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "user:os:bob", file));
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "nodes", "user:os:alice", file));
            byte[] changed = (byte[])file.Clone();
            changed[^3] ^= 0x40;
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "user:os:alice", changed));
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "user:os:alice", file.AsSpan(0, file.Length - 1)));
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "user:os:alice", file.AsSpan(0, 20)));
            byte[] newer = (byte[])file.Clone();
            newer[8] = 2;
            Throws<NotSupportedException>(() => Envelope.OpenWhole(ring, "settings", "user:os:alice", newer));
            // A body moved under another file's header does not open.
            byte[] other = Envelope.SealWhole(ring, "settings", "user:os:alice", plain);
            EnvelopeHeader h1 = EnvelopeHeader.Parse(file), h2 = EnvelopeHeader.Parse(other);
            byte[] mixed = [.. other.AsSpan(0, h2.Length), .. file.AsSpan(h1.Length)];
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "user:os:alice", mixed));
        });

        T.Case("crypto: record file: lines round trip; reorder, change, drop from the middle, append after close and an incomplete last record are reported", () =>
        {
            string dir = T.NewTempDir("env-rec");
            using RecoveryKey rk = RecoveryKey.Create();
            using KeyRing ring = KeyRing.Create(Path.Combine(dir, "keyring.json"), KeyFileProvider.Create(Path.Combine(dir, "root.key")), rk);
            string path = Path.Combine(dir, "audit-1.rec");
            using (RecordWriter w = RecordWriter.Create(ring, path, "audit", "audit"))
            {
                w.WriteLine("one");
                w.WriteLine("two");
            }
            using (RecordWriter w = RecordWriter.Append(ring, path, "audit", "audit"))
            {
                T.Eq(w.Count, 2UL);
                w.WriteLine("three");
                w.Close("last-hash=abc");
            }
            RecordFileContent c = RecordReader.Read(ring, path, "audit", "audit");
            T.Eq(c.End, RecordFileEnd.Closed);
            T.Eq(string.Join(",", c.Lines), "one,two,three");
            T.Eq(RecordReader.ClosingSummary(ring, path, "audit", "audit"), "last-hash=abc");
            Throws<InvalidDataException>(() => RecordWriter.Append(ring, path, "audit", "audit").Dispose());
            Throws<CryptographicException>(() => RecordReader.Read(ring, path, "audit", "applog"));

            byte[] data = File.ReadAllBytes(path);
            int head = EnvelopeHeader.Parse(data).Length;
            var recs = new List<byte[]>();
            for (int at = head; at < data.Length;)
            {
                int n = 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at, 4));
                recs.Add(data.AsSpan(at, n).ToArray());
                at += n;
            }
            T.Eq(recs.Count, 4);
            byte[] Build(params byte[][] r) => [.. data.AsSpan(0, head), .. r.SelectMany(x => x)];
            string Write(string n, byte[] b)
            {
                string p = Path.Combine(dir, n);
                File.WriteAllBytes(p, b);
                return p;
            }
            RecordFileContent swapped = RecordReader.Read(ring, Write("swap", Build(recs[1], recs[0], recs[2], recs[3])), "audit", "audit");
            T.Eq(swapped.End, RecordFileEnd.Damaged);
            T.Eq(swapped.Lines.Count, 0);
            RecordFileContent dropped = RecordReader.Read(ring, Write("drop", Build(recs[0], recs[2], recs[3])), "audit", "audit");
            T.Eq(dropped.End, RecordFileEnd.Damaged);
            T.Eq(string.Join(",", dropped.Lines), "one");
            byte[] flipped = (byte[])recs[1].Clone();
            flipped[^1] ^= 1;
            RecordFileContent bad = RecordReader.Read(ring, Write("flip", Build(recs[0], flipped, recs[2], recs[3])), "audit", "audit");
            T.Eq(bad.End, RecordFileEnd.Damaged);
            T.Check(bad.Problem!.Contains("authentication", StringComparison.Ordinal));
            RecordFileContent cut = RecordReader.Read(ring, Write("cut", Build(recs[0], recs[1], recs[2].AsSpan(0, 10).ToArray())), "audit", "audit");
            T.Eq(cut.End, RecordFileEnd.IncompleteLastRecord);
            T.Eq(string.Join(",", cut.Lines), "one,two");
            Throws<InvalidDataException>(() => RecordWriter.Append(ring, Path.Combine(dir, "cut"), "audit", "audit").Dispose());
            RecordFileContent open = RecordReader.Read(ring, Write("open", Build(recs[0], recs[1])), "audit", "audit");
            T.Eq(open.End, RecordFileEnd.Open);
            RecordFileContent after = RecordReader.Read(ring, Write("after", Build(recs[0], recs[1], recs[2], recs[3], recs[0])), "audit", "audit");
            T.Eq(after.End, RecordFileEnd.Damaged);
            T.Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(data)); // reading never changes the file
        });

        T.Case("crypto: write-only fall-back: with the key store locked, files and records are still written; read and re-wrapped once it is back", () =>
        {
            string dir = T.NewTempDir("env-k4");
            using RecoveryKey rk = RecoveryKey.Create();
            var root = new SwitchableRoot(KeyFileProvider.Create(Path.Combine(dir, "root.key")));
            string ringPath = Path.Combine(dir, "keyring.json");
            KeyRing.Create(ringPath, root, rk).Dispose();

            root.On = false;
            using (KeyRing locked = KeyRing.Open(ringPath, root))
            {
                T.Check(!locked.IsAvailable);
                T.Check(locked.LockedReason is not null);
                T.Check(!locked.PublicWrapKey.IsEmpty);
                byte[] f = Envelope.SealWhole(locked, "log", "applog", Encoding.UTF8.GetBytes("written while locked"));
                T.Check(EnvelopeHeader.Parse(f).WriteOnlyOnly);
                File.WriteAllBytes(Path.Combine(dir, "w.env"), f);
                using (RecordWriter w = RecordWriter.Create(locked, Path.Combine(dir, "a.rec"), "audit", "audit"))
                {
                    T.Check(w.WriteOnly);
                    w.WriteLine("key.locked");
                }
                Throws<KeyLockedException>(() => Envelope.OpenWhole(locked, "log", "applog", f));
                Throws<KeyLockedException>(() => RecordReader.Read(locked, Path.Combine(dir, "a.rec"), "audit", "audit"));
                Throws<KeyLockedException>(() => locked.Wrap(KeyWrap.NewKey(), []));

                root.On = true;
                T.Check(locked.TryUnlock());
                byte[] stored = File.ReadAllBytes(Path.Combine(dir, "w.env"));
                T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(locked, "log", "applog", stored)), "written while locked");
                byte[]? caught = Envelope.Rewrap(locked, "log", "applog", stored);
                T.Require(caught is not null);
                T.Check(!EnvelopeHeader.Parse(caught!).WriteOnlyOnly);
                T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(locked, "log", "applog", caught!)), "written while locked");
                T.Check(Envelope.Rewrap(locked, "log", "applog", caught!) is null);
                T.Eq(RecordReader.Read(locked, Path.Combine(dir, "a.rec"), "audit", "audit").Lines.Single(), "key.locked");
            }
        });

        T.Case("crypto: recovery key restores the ring under a new key store (TPM reset); a wrong recovery key does not", () =>
        {
            string dir = T.NewTempDir("env-recovery");
            using RecoveryKey rk = RecoveryKey.Create();
            string ringPath = Path.Combine(dir, "keyring.json");
            byte[] file;
            using (KeyRing ring = KeyRing.Create(ringPath, KeyFileProvider.Create(Path.Combine(dir, "tpm-before.key")), rk))
            {
                file = Envelope.SealWhole(ring, "nodes", "nodes", Encoding.UTF8.GetBytes("pacs-1"));
            }
            File.Delete(Path.Combine(dir, "tpm-before.key")); // the key store is gone (TPM reset, new board)
            using (KeyRing lost = KeyRing.Open(ringPath, KeyFileProvider.Create(Path.Combine(dir, "tpm-before.key"))))
            {
                T.Check(!lost.IsAvailable);
            }
            using (RecoveryKey wrong = RecoveryKey.Create())
            {
                T.Check(!KeyRing.VerifyRecovery(ringPath, wrong));
                Throws<CryptographicException>(() => KeyRing.Restore(ringPath, wrong, KeyFileProvider.Create(Path.Combine(dir, "tpm-after.key"))).Dispose());
            }
            using RecoveryKey typed = RecoveryKey.Parse(rk.ToDisplayString());
            T.Check(KeyRing.VerifyRecovery(ringPath, typed));
            KeyFileProvider newRoot = KeyFileProvider.Create(Path.Combine(dir, "tpm-after.key"));
            using (KeyRing restored = KeyRing.Restore(ringPath, typed, newRoot))
            {
                T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(restored, "nodes", "nodes", file)), "pacs-1");
            }
            using (KeyRing again = KeyRing.Open(ringPath, newRoot))
            {
                T.Check(again.IsAvailable);
                T.Eq(again.RootKeyId, newRoot.KeyId);
            }
        });

        T.Case("crypto: rotation re-wraps data keys under a new KEK version without re-encrypting; old KEK destroyed after the pass", () =>
        {
            string dir = T.NewTempDir("env-rotate");
            using RecoveryKey rk = RecoveryKey.Create();
            KeyFileProvider root = KeyFileProvider.Create(Path.Combine(dir, "root.key"));
            string ringPath = Path.Combine(dir, "keyring.json");
            using KeyRing ring = KeyRing.Create(ringPath, root, rk);
            byte[] file = Envelope.SealWhole(ring, "settings", "machine", Encoding.UTF8.GetBytes("x"));
            string firstId = ring.KeyId;
            ring.BeginRotation(rk);
            T.Eq(ring.KekVersion, 2);
            T.Check(ring.KeyId != firstId);
            T.Eq(ring.PreviousVersions.Single(), 1);
            T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(ring, "settings", "machine", file)), "x"); // old version still opens
            byte[] rewrapped = Envelope.Rewrap(ring, "settings", "machine", file)!;
            EnvelopeHeader h0 = EnvelopeHeader.Parse(file), h1 = EnvelopeHeader.Parse(rewrapped);
            T.Check(file.AsSpan(h0.Length).SequenceEqual(rewrapped.AsSpan(h1.Length))); // content bytes unchanged
            T.Eq(h1.KekId, ring.KeyId);
            ring.FinishRotation();
            T.Eq(ring.PreviousVersions.Count, 0);
            T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(ring, "settings", "machine", rewrapped)), "x");
            Throws<CryptographicException>(() => Envelope.OpenWhole(ring, "settings", "machine", file)); // the old KEK is gone
            using (KeyRing reopened = KeyRing.Open(ringPath, root))
            {
                T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(reopened, "settings", "machine", rewrapped)), "x");
            }
            using RecoveryKey typed = RecoveryKey.Parse(rk.ToDisplayString());
            T.Check(KeyRing.VerifyRecovery(ringPath, typed)); // the recovery key wraps the new version too
        });

        T.Case("crypto: the key ring holds no plain key; a changed public key or a damaged ring is refused; an existing ring is never overwritten", () =>
        {
            string dir = T.NewTempDir("env-ring");
            using RecoveryKey rk = RecoveryKey.Create();
            string ringPath = Path.Combine(dir, "keyring.json");
            KeyFileProvider root = KeyFileProvider.Create(Path.Combine(dir, "root.key"));
            KeyRing.Create(ringPath, root, rk).Dispose();
            Throws<IOException>(() => KeyRing.Create(ringPath, root, rk).Dispose());
            if (!OperatingSystem.IsWindows())
            {
                T.Check(Core.Platform.OwnerOnly.IsOwnerOnly(File.GetUnixFileMode(ringPath)));
                T.Check(Core.Platform.OwnerOnly.IsOwnerOnly(File.GetUnixFileMode(Path.Combine(dir, "root.key"))));
            }
            string text = File.ReadAllText(ringPath);
            using (var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256))
            {
                string otherPub = Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());
                string pub = System.Text.Json.JsonDocument.Parse(text).RootElement.GetProperty("writeOnlyPublic").GetString()!;
                File.WriteAllText(ringPath, text.Replace(pub, otherPub, StringComparison.Ordinal));
                Throws<CryptographicException>(() => KeyRing.Open(ringPath, root).Dispose());
            }
            File.WriteAllText(ringPath, "{ not json");
            File.WriteAllText(KeyRing.MirrorPath(ringPath), "{ not json");
            Throws<CryptographicException>(() => KeyRing.Open(ringPath, root).Dispose());
        });

        T.Case("crypto: this OS's key store (Windows TPM or data protection, macOS keychain, Linux key file) wraps the KEK; the ring reopens from its recorded key id", () =>
        {
            string dir = T.NewTempDir("env-os");
            string name = "SiaaraTestKek" + Guid.NewGuid().ToString("N")[..8];
            IKeyProvider root;
            Action cleanup = () => { };
            if (OperatingSystem.IsWindows())
            {
                WindowsKeyStoreProvider? tpm = WindowsKeyStoreProvider.TryTpm(name, machineKey: false);
                root = (IKeyProvider?)tpm ?? WindowsKeyStoreProvider.Dpapi();
                if (tpm is not null)
                {
                    cleanup = tpm.DeleteKey;
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                MacKeychainProvider mac = MacKeychainProvider.Create(name);
                root = mac;
                cleanup = mac.DeleteKey;
            }
            else
            {
                root = RootKeyProviders.DefaultOsStore(dir, machineKey: false);
            }
            T.Note("root key store: " + root.KeyId);
            try
            {
                byte[] kek = KeyWrap.NewKey(), ctx = Encoding.UTF8.GetBytes("ctx");
                byte[] w = root.Wrap(kek, ctx);
                T.Check(root.IsAvailable);
                T.Check(root.Unwrap(w, ctx).AsSpan().SequenceEqual(kek));
                T.Check(root.Unwrap(root.Rewrap(w, ctx), ctx).AsSpan().SequenceEqual(kek));
                Throws<CryptographicException>(() => root.Unwrap(w, Encoding.UTF8.GetBytes("other")));
                T.Check(w.AsSpan().IndexOf(kek) < 0);

                using RecoveryKey rk = RecoveryKey.Create();
                string ringPath = Path.Combine(dir, "keyring.json");
                byte[] file;
                using (KeyRing ring = KeyRing.Create(ringPath, root, rk))
                {
                    file = Envelope.SealWhole(ring, "settings", "machine", Encoding.UTF8.GetBytes("os store"));
                }
                IKeyProvider? again = RootKeyProviders.FromKeyId(root.KeyId, dir);
                T.Require(again is not null);
                T.Eq(again!.KeyId, root.KeyId);
                using (KeyRing reopened = KeyRing.Open(ringPath, again))
                {
                    T.Check(reopened.IsAvailable);
                    T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(reopened, "settings", "machine", file)), "os store");
                }
                T.Check(RootKeyProviders.FromKeyId("macos-keychain:x", dir) is null || OperatingSystem.IsMacOS());
                T.Check(RootKeyProviders.FromKeyId("windows-dpapi:x", dir) is null || OperatingSystem.IsWindows());
            }
            finally
            {
                cleanup();
            }
        });

        T.Case("crypto: the key ring is kept twice; a damaged or missing copy is kept aside, written again from the other and reported; both copies gone, the ring cannot be opened", () =>
        {
            string dir = T.NewTempDir("env-mirror");
            using RecoveryKey rk = RecoveryKey.Create();
            string ringPath = Path.Combine(dir, "keyring.json"), mirror = KeyRing.MirrorPath(ringPath);
            KeyFileProvider root = KeyFileProvider.Create(Path.Combine(dir, "root.key"));
            byte[] file;
            using (KeyRing ring = KeyRing.Create(ringPath, root, rk))
            {
                file = Envelope.SealWhole(ring, "nodes", "nodes", Encoding.UTF8.GetBytes("pacs-1"));
            }
            T.Eq(Path.GetFileName(mirror), "keyring.mirror.json");
            T.Check(File.ReadAllBytes(ringPath).AsSpan().SequenceEqual(File.ReadAllBytes(mirror)));
            using (KeyRing clean = KeyRing.Open(ringPath, root))
            {
                T.Check(clean.CopyProblem is null);
            }

            // One copy damaged: the other opens the data; the damaged one is kept as it was and written again.
            byte[] damaged = Encoding.UTF8.GetBytes("{ damaged");
            File.WriteAllBytes(ringPath, damaged);
            using (KeyRing r = KeyRing.Open(ringPath, root))
            {
                T.Check(r.IsAvailable);
                T.Check(r.CopyProblem is not null && r.CopyProblem.Contains("did not read", StringComparison.Ordinal));
                T.Eq(Encoding.UTF8.GetString(Envelope.OpenWhole(r, "nodes", "nodes", file)), "pacs-1");
            }
            string kept = Directory.GetFiles(dir, "keyring.json.damaged-*").Single();
            T.Check(File.ReadAllBytes(kept).AsSpan().SequenceEqual(damaged));
            T.Check(File.ReadAllBytes(ringPath).AsSpan().SequenceEqual(File.ReadAllBytes(mirror)));

            // The mirror missing: written again, reported.
            File.Delete(mirror);
            T.Check(KeyRing.Exists(ringPath));
            using (KeyRing r = KeyRing.Open(ringPath, root))
            {
                T.Check(r.CopyProblem is not null && r.CopyProblem.Contains("missing", StringComparison.Ordinal));
            }
            T.Check(File.Exists(mirror));

            // A stop between the two writes (the copies one write apart): the newer is used, no alarm.
            string older = File.ReadAllText(mirror);
            using (KeyRing r = KeyRing.Open(ringPath, root))
            {
                r.BeginRotation(rk);
                r.FinishRotation();
            }
            File.WriteAllText(mirror, older);
            using (KeyRing r = KeyRing.Open(ringPath, root))
            {
                T.Check(r.CopyProblem is null);
                T.Eq(r.KekVersion, 2);
            }
            T.Check(File.ReadAllBytes(ringPath).AsSpan().SequenceEqual(File.ReadAllBytes(mirror)));

            // Both copies gone: the ring cannot be opened; the recovery key opens a ring copy, so a backup of one is needed.
            File.WriteAllText(ringPath, "x");
            File.WriteAllText(mirror, "y");
            Throws<CryptographicException>(() => KeyRing.Open(ringPath, root).Dispose());
            Throws<IOException>(() => KeyRing.Create(ringPath, root, rk).Dispose()); // never overwritten
        });

        T.Case("crypto: passphrase provider (attended set-ups): locked until given; a wrong passphrase does not open the ring", () =>
        {
            string dir = T.NewTempDir("env-pass");
            using RecoveryKey rk = RecoveryKey.Create();
            string salt = Path.Combine(dir, "passphrase.salt"), ringPath = Path.Combine(dir, "keyring.json");
            using (PassphraseProvider p = PassphraseProvider.Create(salt, "correct horse battery"))
            {
                KeyRing.Create(ringPath, p, rk).Dispose();
            }
            using (PassphraseProvider none = PassphraseProvider.Create(salt, null))
            using (KeyRing r = KeyRing.Open(ringPath, none))
            {
                T.Check(!r.IsAvailable);
            }
            using (PassphraseProvider wrong = PassphraseProvider.Create(salt, "wrong horse battery"))
            using (KeyRing r = KeyRing.Open(ringPath, wrong))
            {
                T.Check(!r.IsAvailable);
            }
            using (PassphraseProvider right = PassphraseProvider.Create(salt, "correct horse battery"))
            using (KeyRing r = KeyRing.Open(ringPath, right))
            {
                T.Check(r.IsAvailable);
            }
            Throws<ArgumentException>(() => PassphraseProvider.Create(salt, "short").Dispose());
        });
    }
}
