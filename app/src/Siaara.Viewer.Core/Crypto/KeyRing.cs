// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// The install's key ring (M3 Step 1, section 3): the key-encryption key (KEK) wrapped by the root provider (OS key
/// store, passphrase or Pezh-Vault) and by the recovery key, and the write-only key pair (K4, ECDH P-256) whose
/// private half is wrapped by the KEK. The ring file holds only wrapped keys and the public key; nothing in it opens
/// data without the root provider or the recovery key. As an <see cref="IKeyProvider"/> the ring wraps files' data
/// keys under the KEK; while the KEK is locked it can still wrap new data keys to the public key (write-only).
/// The ring is kept twice (decided 14 Dec): the ring file and its mirror (<see cref="MirrorPath"/>), each carrying a write
/// count. Opening uses the newest copy that reads; a copy that does not read is kept aside unchanged
/// (&lt;name&gt;.damaged-&lt;UTC time&gt;), written again from the good copy, and reported (<see cref="CopyProblem"/>). When
/// neither copy reads the data cannot be opened: the recovery key opens the KEK wrapped inside a ring copy, so a backup
/// of the ring file (it holds only wrapped keys) is what brings it back.
/// </summary>
public sealed class KeyRing : IKeyProvider, IDisposable
{
    /// <summary>Format version of the ring file.</summary>
    public const int FormatVersion = 1;

    private readonly Lock _gate = new();
    private readonly string _path;
    private IKeyProvider _root;
    private RingFile _file;
    private byte[]? _kek;
    private ECDiffieHellman? _writeOnlyPrivate;

    private KeyRing(string path, IKeyProvider root, RingFile file)
    {
        _path = path;
        _root = root;
        _file = file;
    }

    /// <summary>The mirror copy of a ring file.</summary>
    /// <param name="path">The ring file.</param>
    /// <returns>Its mirror.</returns>
    public static string MirrorPath(string path) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".",
        Path.GetFileNameWithoutExtension(path) + ".mirror" + Path.GetExtension(path));

    /// <summary>What was wrong with one of the two copies when the ring was opened (in plain words), or null. The agent writes it to the audit log as <c>key.ring-copy-damaged</c> and shows a banner.</summary>
    public string? CopyProblem { get; private set; }

    /// <summary>Why the ring is locked (null when it is open).</summary>
    public string? LockedReason { get; private set; }

    /// <summary>The root provider's key id recorded in the ring.</summary>
    public string RootKeyId => _file.RootKeyId;

    /// <summary>The ring's current KEK version.</summary>
    public int KekVersion => _file.KekVersion;

    /// <inheritdoc/>
    public string KeyId => "kek:" + _file.KekId + ":" + _file.KekVersion.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public bool IsAvailable
    {
        get
        {
            lock (_gate)
            {
                return _kek is not null;
            }
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => _file.WriteOnlyPublic.ToArray();

    /// <summary>True when a ring file exists at the path.</summary>
    /// <param name="path">The ring file.</param>
    /// <returns>True when it exists.</returns>
    public static bool Exists(string path) => File.Exists(path) || File.Exists(MirrorPath(path));

    /// <summary>Creates a new ring (install): a new KEK, wrapped by the root provider and the recovery key, and a new write-only key pair.</summary>
    /// <param name="path">The ring file to create (must not exist).</param>
    /// <param name="root">The root provider (must be available).</param>
    /// <param name="recovery">The recovery key to wrap the KEK with as well.</param>
    /// <returns>The open ring.</returns>
    public static KeyRing Create(string path, IKeyProvider root, RecoveryKey recovery)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(recovery);
        if (Exists(path))
        {
            throw new IOException("A key ring already exists; it is never overwritten.");
        }
        if (!root.IsAvailable)
        {
            throw new KeyLockedException("The key store chosen for the key-encryption key is not available.");
        }
        string kekId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        byte[] kek = KeyWrap.NewKey();
        using var pair = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] pub = pair.ExportSubjectPublicKeyInfo();
        byte[] priv = pair.ExportPkcs8PrivateKey();
        try
        {
            var file = new RingFile
            {
                KekId = kekId,
                KekVersion = 1,
                RootKeyId = root.KeyId,
                RootWrapped = root.Wrap(kek, RootContext(kekId, 1)),
                RecoveryWrapped = SealWithRecovery(recovery, kek, kekId, 1),
                WriteOnlyPublic = pub,
                WriteOnlyPrivateWrapped = KeyWrap.Seal(kek, priv, PrivateContext(kekId, 1, pub)),
            };
            Save(path, file);
            var ring = new KeyRing(path, root, file);
            ring.Unlock(kek);
            return ring;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>
    /// Opens an existing ring with the root provider. When the root provider is unavailable or cannot unwrap the KEK,
    /// the ring opens locked (<see cref="LockedReason"/>): reading waits, writing continues to the public key (K4).
    /// </summary>
    /// <param name="path">The ring file.</param>
    /// <param name="root">The root provider.</param>
    /// <returns>The ring, open or locked.</returns>
    /// <exception cref="CryptographicException">The ring file is damaged.</exception>
    public static KeyRing Open(string path, IKeyProvider root)
    {
        ArgumentNullException.ThrowIfNull(root);
        RingFile file = Load(path, out string? problem);
        var ring = new KeyRing(path, root, file) { CopyProblem = problem };
        ring.TryUnlock();
        return ring;
    }

    /// <summary>Tries to unwrap the KEK with the root provider again (for example when the vault comes back).</summary>
    /// <returns>True when the ring is now open.</returns>
    public bool TryUnlock()
    {
        lock (_gate)
        {
            if (_kek is not null)
            {
                return true;
            }
            if (!string.Equals(_root.KeyId, _file.RootKeyId, StringComparison.Ordinal))
            {
                LockedReason = "the key ring was wrapped by another key store (" + _file.RootKeyId + "); restore it with the recovery key";
                return false;
            }
            if (!_root.IsAvailable)
            {
                LockedReason = "the key store is not available";
                return false;
            }
            byte[] kek;
            try
            {
                kek = _root.Unwrap(_file.RootWrapped, RootContext(_file.KekId, _file.KekVersion));
            }
            catch (KeyLockedException e)
            {
                LockedReason = e.Message;
                return false;
            }
            catch (CryptographicException)
            {
                LockedReason = "the key store could not unwrap the key-encryption key (another machine, or the key store was reset); restore it with the recovery key";
                return false;
            }
            try
            {
                Unlock(kek);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
            return true;
        }
    }

    /// <summary>
    /// Restores a ring with the recovery key and puts its KEK under a new root provider (new machine, TPM reset,
    /// another key store). The KEK itself does not change, so every file opens as before.
    /// </summary>
    /// <param name="path">The ring file.</param>
    /// <param name="recovery">The recovery key.</param>
    /// <param name="newRoot">The root provider to wrap the KEK with from now on (must be available).</param>
    /// <returns>The open ring.</returns>
    /// <exception cref="CryptographicException">The recovery key does not open this ring.</exception>
    public static KeyRing Restore(string path, RecoveryKey recovery, IKeyProvider newRoot)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(newRoot);
        if (!newRoot.IsAvailable)
        {
            throw new KeyLockedException("The key store chosen for the key-encryption key is not available.");
        }
        RingFile file = Load(path, out _);
        byte[] kek = OpenWithRecovery(recovery, file);
        try
        {
            file.RootKeyId = newRoot.KeyId;
            file.RootWrapped = newRoot.Wrap(kek, RootContext(file.KekId, file.KekVersion));
            Save(path, file);
            var ring = new KeyRing(path, newRoot, file);
            ring.Unlock(kek);
            return ring;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>True when the recovery key opens this ring (the <c>recovery-key verify</c> command).</summary>
    /// <param name="path">The ring file.</param>
    /// <param name="recovery">The recovery key.</param>
    /// <returns>True when it opens the ring.</returns>
    public static bool VerifyRecovery(string path, RecoveryKey recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        try
        {
            byte[] kek = OpenWithRecovery(recovery, Load(path, out _));
            CryptographicOperations.ZeroMemory(kek);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts a key rotation (B24): a new KEK version, wrapped by the root provider and the recovery key; the previous
    /// KEK is kept, wrapped by the new one, until <see cref="FinishRotation"/> after every data key was re-wrapped.
    /// </summary>
    /// <param name="recovery">The recovery key (the new KEK is wrapped by it too).</param>
    public void BeginRotation(RecoveryKey recovery)
    {
        ArgumentNullException.ThrowIfNull(recovery);
        lock (_gate)
        {
            byte[] oldKek = _kek ?? throw new KeyLockedException();
            byte[] newKek = KeyWrap.NewKey();
            int v = _file.KekVersion + 1;
            byte[] priv = _writeOnlyPrivate!.ExportPkcs8PrivateKey();
            try
            {
                var next = _file.Copy();
                next.Previous[_file.KekVersion] = KeyWrap.Seal(newKek, oldKek, PreviousContext(_file.KekId, _file.KekVersion, v));
                foreach ((int pv, byte[] w) in _file.Previous)
                {
                    byte[] k = KeyWrap.Open(oldKek, w, PreviousContext(_file.KekId, pv, _file.KekVersion));
                    next.Previous[pv] = KeyWrap.Seal(newKek, k, PreviousContext(_file.KekId, pv, v));
                    CryptographicOperations.ZeroMemory(k);
                }
                next.KekVersion = v;
                next.RootWrapped = _root.Wrap(newKek, RootContext(_file.KekId, v));
                next.RecoveryWrapped = SealWithRecovery(recovery, newKek, _file.KekId, v);
                next.WriteOnlyPrivateWrapped = KeyWrap.Seal(newKek, priv, PrivateContext(_file.KekId, v, _file.WriteOnlyPublic));
                Save(_path, next);
                _file = next;
                CryptographicOperations.ZeroMemory(_kek);
                _kek = (byte[])newKek.Clone();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(newKek);
                CryptographicOperations.ZeroMemory(priv);
            }
        }
    }

    /// <summary>Versions of earlier KEKs still kept in the ring (a rotation not finished yet).</summary>
    public IReadOnlyCollection<int> PreviousVersions => [.. _file.Previous.Keys];

    /// <summary>
    /// Moves the KEK to another root provider (the <c>key-store</c> command, Q59): the KEK is wrapped by the new
    /// provider and the ring records it. The KEK itself, the recovery key and every file stay as they are.
    /// </summary>
    /// <param name="newRoot">The provider to wrap the KEK with from now on (must be available).</param>
    /// <exception cref="KeyLockedException">The ring is locked or the new provider is not available.</exception>
    public void ChangeRoot(IKeyProvider newRoot)
    {
        ArgumentNullException.ThrowIfNull(newRoot);
        lock (_gate)
        {
            if (_kek is null)
            {
                throw new KeyLockedException("The data is locked: " + LockedReason + ".");
            }
            if (!newRoot.IsAvailable)
            {
                throw new KeyLockedException("The key store chosen for the key-encryption key is not available.");
            }
            var next = _file.Copy();
            next.RootKeyId = newRoot.KeyId;
            next.RootWrapped = newRoot.Wrap(_kek, RootContext(_file.KekId, _file.KekVersion));
            // Checked before it is written: the new provider must give the KEK back.
            byte[] back = newRoot.Unwrap(next.RootWrapped, RootContext(_file.KekId, _file.KekVersion));
            try
            {
                if (!back.AsSpan().SequenceEqual(_kek))
                {
                    throw new CryptographicException("The new key store did not give the key back unchanged.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(back);
            }
            Save(_path, next);
            _file = next;
            _root = newRoot;
        }
    }

    /// <summary>Destroys the earlier KEK versions (call only after every data key was re-wrapped and verified).</summary>
    public void FinishRotation()
    {
        lock (_gate)
        {
            if (_file.Previous.Count == 0)
            {
                return;
            }
            var next = _file.Copy();
            next.Previous.Clear();
            Save(_path, next);
            _file = next;
        }
    }

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        lock (_gate)
        {
            byte[] kek = _kek ?? throw new KeyLockedException();
            return WithVersion(_file.KekVersion, KeyWrap.Seal(kek, key, context));
        }
    }

    /// <summary>Wraps a key to the write-only public key (works while the ring is locked).</summary>
    /// <param name="key">The key.</param>
    /// <param name="context">Associated data.</param>
    /// <returns>The wrapped key.</returns>
    public byte[] WrapWriteOnly(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => KeyWrap.SealToPublic(_file.WriteOnlyPublic, key, context);

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        lock (_gate)
        {
            if (_kek is null)
            {
                throw new KeyLockedException();
            }
            if (KeyWrap.IsPublicForm(wrapped))
            {
                return KeyWrap.OpenFromPublic(_writeOnlyPrivate!, wrapped, context);
            }
            if (wrapped.Length < 4)
            {
                throw new CryptographicException("A wrapped data key is damaged.");
            }
            int v = BinaryPrimitives.ReadInt32BigEndian(wrapped);
            byte[] kek = KekOfVersion(v);
            try
            {
                return KeyWrap.Open(kek, wrapped[4..], context);
            }
            finally
            {
                if (!ReferenceEquals(kek, _kek))
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
            }
        }
    }

    /// <inheritdoc/>
    public byte[] Rewrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        byte[] key = Unwrap(wrapped, context);
        try
        {
            return Wrap(key, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>True when a data key wrapped by this ring is under the current KEK version (no re-wrap needed).</summary>
    /// <param name="wrapped">A wrapped data key.</param>
    /// <returns>True when current.</returns>
    public bool IsCurrent(ReadOnlySpan<byte> wrapped) =>
        !KeyWrap.IsPublicForm(wrapped) && wrapped.Length >= 4 && BinaryPrimitives.ReadInt32BigEndian(wrapped) == _file.KekVersion;

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_kek is not null)
            {
                CryptographicOperations.ZeroMemory(_kek);
                _kek = null;
            }
            _writeOnlyPrivate?.Dispose();
            _writeOnlyPrivate = null;
        }
    }

    private void Unlock(byte[] kek)
    {
        byte[] priv = KeyWrap.Open(kek, _file.WriteOnlyPrivateWrapped, PrivateContext(_file.KekId, _file.KekVersion, _file.WriteOnlyPublic));
        try
        {
            var pair = ECDiffieHellman.Create();
            pair.ImportPkcs8PrivateKey(priv, out _);
            if (!pair.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(_file.WriteOnlyPublic))
            {
                pair.Dispose();
                throw new CryptographicException("The key ring's write-only public key does not belong to its private key; the ring file was changed.");
            }
            _writeOnlyPrivate = pair;
            _kek = (byte[])kek.Clone();
            LockedReason = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    private byte[] KekOfVersion(int v)
    {
        if (v == _file.KekVersion)
        {
            return _kek!;
        }
        if (_file.Previous.TryGetValue(v, out byte[]? w))
        {
            return KeyWrap.Open(_kek!, w, PreviousContext(_file.KekId, v, _file.KekVersion));
        }
        throw new CryptographicException("A data key was wrapped by a key-encryption key version this ring no longer has.");
    }

    private static byte[] WithVersion(int version, byte[] sealedKey)
    {
        byte[] r = new byte[4 + sealedKey.Length];
        BinaryPrimitives.WriteInt32BigEndian(r, version);
        sealedKey.CopyTo(r, 4);
        return r;
    }

    private static byte[] OpenWithRecovery(RecoveryKey recovery, RingFile file)
    {
        byte[] wk = recovery.WrappingKey();
        try
        {
            return KeyWrap.Open(wk, file.RecoveryWrapped, RecoveryContext(file.KekId, file.KekVersion));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wk);
        }
    }

    private static byte[] SealWithRecovery(RecoveryKey recovery, byte[] kek, string kekId, int version)
    {
        byte[] wk = recovery.WrappingKey();
        try
        {
            return KeyWrap.Seal(wk, kek, RecoveryContext(kekId, version));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wk);
        }
    }

    private static byte[] RootContext(string kekId, int v) => Encoding.UTF8.GetBytes("SIAARA KEK root v1|" + kekId + "|" + v.ToString(CultureInfo.InvariantCulture));

    private static byte[] RecoveryContext(string kekId, int v) => Encoding.UTF8.GetBytes("SIAARA KEK recovery v1|" + kekId + "|" + v.ToString(CultureInfo.InvariantCulture));

    private static byte[] PreviousContext(string kekId, int oldV, int newV) =>
        Encoding.UTF8.GetBytes("SIAARA KEK previous v1|" + kekId + "|" + oldV.ToString(CultureInfo.InvariantCulture) + "|" + newV.ToString(CultureInfo.InvariantCulture));

    private static byte[] PrivateContext(string kekId, int v, byte[] pub) =>
        Encoding.UTF8.GetBytes("SIAARA K4 private v1|" + kekId + "|" + v.ToString(CultureInfo.InvariantCulture) + "|" + Convert.ToHexStringLower(SHA256.HashData(pub)));

    private static void Save(string path, RingFile file)
    {
        file.Generation++;
        byte[] bytes = Serialize(file);
        AtomicFile.WriteAllBytes(path, bytes);
        AtomicFile.WriteAllBytes(MirrorPath(path), bytes);
    }

    private static byte[] Serialize(RingFile file)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("format", FormatVersion);
            w.WriteNumber("generation", file.Generation);
            w.WriteString("kekId", file.KekId);
            w.WriteNumber("kekVersion", file.KekVersion);
            w.WriteString("rootKeyId", file.RootKeyId);
            w.WriteBase64String("rootWrapped", file.RootWrapped);
            w.WriteBase64String("recoveryWrapped", file.RecoveryWrapped);
            w.WriteBase64String("writeOnlyPublic", file.WriteOnlyPublic);
            w.WriteBase64String("writeOnlyPrivateWrapped", file.WriteOnlyPrivateWrapped);
            w.WriteStartArray("previous");
            foreach ((int v, byte[] wrapped) in file.Previous)
            {
                w.WriteStartObject();
                w.WriteNumber("kekVersion", v);
                w.WriteBase64String("wrapped", wrapped);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    // Reads both copies, uses the newest that reads, and puts the other copy right (keeping a damaged one aside).
    private static RingFile Load(string path, out string? problem)
    {
        problem = null;
        string mirror = MirrorPath(path);
        (RingFile? a, string? ea) = TryLoad(path);
        (RingFile? b, string? eb) = TryLoad(mirror);
        if (a is null && b is null)
        {
            throw new CryptographicException("Both copies of the key ring are damaged or missing (" + ea + "; " + eb + "). The data cannot be opened without a copy of the key ring: restore one from a backup (the recovery key opens a ring copy; it does not replace it).");
        }
        RingFile best = a is null ? b! : b is null ? a : (b.Generation > a.Generation ? b : a);
        foreach ((string p, RingFile? f, string? e) in new[] { (path, a, ea), (mirror, b, eb) })
        {
            if (f is not null && f.Generation == best.Generation)
            {
                continue;
            }
            if (f is null && File.Exists(p))
            {
                string kept = ProtectedFiles.KeepAside(p);
                problem = (problem is null ? "" : problem + "; ") + "a copy of the key ring did not read (" + e + "); it was kept as " + Path.GetFileName(kept) + " and written again from the other copy";
            }
            else if (f is null)
            {
                problem = (problem is null ? "" : problem + "; ") + "a copy of the key ring was missing; it was written again from the other copy";
            }
            else
            {
                // An older but sound copy: a stop between the two writes. Not damage; brought up to date.
                Logging.AppLog.Info("keys", "the key ring's two copies were one write apart; the older copy was brought up to date");
            }
            AtomicFile.WriteAllBytes(p, Serialize(best));
        }
        if (problem is not null)
        {
            Logging.AppLog.Warn("keys", problem);
        }
        return best;
    }

    /// <summary>The root provider's key id recorded in a ring (newest copy that reads; nothing is changed).</summary>
    /// <param name="path">The ring file.</param>
    /// <returns>The key id.</returns>
    /// <exception cref="CryptographicException">Neither copy reads.</exception>
    public static string RecordedRootKeyId(string path)
    {
        RingFile? a = TryLoad(path).File, b = TryLoad(MirrorPath(path)).File;
        RingFile best = a is null ? b ?? throw new CryptographicException("Both copies of the key ring are damaged or missing; restore one from a backup.")
            : b is null ? a : (b.Generation > a.Generation ? b : a);
        return best.RootKeyId;
    }

    private static (RingFile? File, string? Error) TryLoad(string path)
    {
        if (!File.Exists(path))
        {
            return (null, "missing");
        }
        try
        {
            return (Load(path), null);
        }
        catch (CryptographicException e)
        {
            return (null, e.InnerException?.Message ?? e.Message);
        }
    }

    private static RingFile Load(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement r = doc.RootElement;
            int format = r.GetProperty("format").GetInt32();
            if (format > FormatVersion)
            {
                throw new NotSupportedException("The key ring was written by a newer SIAARA version (format " + format.ToString(CultureInfo.InvariantCulture) + "); nothing was changed.");
            }
            var file = new RingFile
            {
                Generation = r.TryGetProperty("generation", out JsonElement g) ? g.GetInt64() : 0,
                KekId = r.GetProperty("kekId").GetString() ?? throw new CryptographicException("The key ring file is damaged."),
                KekVersion = r.GetProperty("kekVersion").GetInt32(),
                RootKeyId = r.GetProperty("rootKeyId").GetString() ?? "",
                RootWrapped = r.GetProperty("rootWrapped").GetBytesFromBase64(),
                RecoveryWrapped = r.GetProperty("recoveryWrapped").GetBytesFromBase64(),
                WriteOnlyPublic = r.GetProperty("writeOnlyPublic").GetBytesFromBase64(),
                WriteOnlyPrivateWrapped = r.GetProperty("writeOnlyPrivateWrapped").GetBytesFromBase64(),
            };
            foreach (JsonElement p in r.GetProperty("previous").EnumerateArray())
            {
                file.Previous[p.GetProperty("kekVersion").GetInt32()] = p.GetProperty("wrapped").GetBytesFromBase64();
            }
            return file;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new CryptographicException("The key ring file is damaged.", e);
        }
    }

    private sealed class RingFile
    {
        public long Generation { get; set; }

        public string KekId { get; set; } = "";

        public int KekVersion { get; set; }

        public string RootKeyId { get; set; } = "";

        public byte[] RootWrapped { get; set; } = [];

        public byte[] RecoveryWrapped { get; set; } = [];

        public byte[] WriteOnlyPublic { get; set; } = [];

        public byte[] WriteOnlyPrivateWrapped { get; set; } = [];

        public SortedDictionary<int, byte[]> Previous { get; } = [];

        public RingFile Copy()
        {
            var c = new RingFile
            {
                Generation = Generation,
                KekId = KekId,
                KekVersion = KekVersion,
                RootKeyId = RootKeyId,
                RootWrapped = RootWrapped,
                RecoveryWrapped = RecoveryWrapped,
                WriteOnlyPublic = WriteOnlyPublic,
                WriteOnlyPrivateWrapped = WriteOnlyPrivateWrapped,
            };
            foreach ((int v, byte[] w) in Previous)
            {
                c.Previous[v] = w;
            }
            return c;
        }
    }
}
