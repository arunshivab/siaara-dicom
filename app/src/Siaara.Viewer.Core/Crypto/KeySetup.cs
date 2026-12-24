// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>Opening and creating the install's key ring (M3 Step 1, sections 3 and D7, D8).</summary>
public static class KeySetup
{
    /// <summary>
    /// Opens the key ring of a data folder with the root provider recorded in it (or the one given). The ring may come
    /// back locked (<see cref="KeyRing.LockedReason"/>): writing continues write-only, reading waits.
    /// </summary>
    /// <param name="paths">The data folders.</param>
    /// <param name="root">The root provider, or null to use the one the ring records (OS key store or key file).</param>
    /// <returns>The ring.</returns>
    /// <exception cref="FileNotFoundException">No key ring: SIAARA is not set up in this data folder.</exception>
    public static KeyRing Open(AppPaths paths, IKeyProvider? root = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!KeyRing.Exists(paths.KeyRingFile))
        {
            throw new FileNotFoundException("SIAARA is not set up in this data folder (no key ring).", paths.KeyRingFile);
        }
        if (root is null)
        {
            string recorded = KeyRing.RecordedRootKeyId(paths.KeyRingFile);
            root = RootKeyProviders.FromKeyId(recorded, paths.KeyFolder) ?? new UnavailableProvider(recorded);
        }
        return KeyRing.Open(paths.KeyRingFile, root);
    }

    /// <summary>
    /// Creates the key ring of a new install with a new recovery key (D8: the caller shows the key once and does not
    /// finish until the check group is typed back; on refusal it calls <see cref="Abandon"/>).
    /// </summary>
    /// <param name="paths">The data folders (created owner-only).</param>
    /// <param name="root">The root provider (D7: <see cref="RootKeyProviders.DefaultOsStore"/>).</param>
    /// <param name="recovery">The new recovery key (the caller disposes it after showing it).</param>
    /// <returns>The open ring.</returns>
    public static KeyRing Create(AppPaths paths, IKeyProvider root, out RecoveryKey recovery)
    {
        ArgumentNullException.ThrowIfNull(paths);
        paths.EnsureCreated();
        recovery = RecoveryKey.Create();
        try
        {
            return KeyRing.Create(paths.KeyRingFile, root, recovery);
        }
        catch
        {
            recovery.Dispose();
            throw;
        }
    }

    /// <summary>Removes a key ring that was just created and never used (the admin did not confirm the recovery key).</summary>
    /// <param name="paths">The data folders.</param>
    /// <param name="ring">The ring (disposed here).</param>
    public static void Abandon(AppPaths paths, KeyRing ring)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(ring);
        ring.Dispose();
        File.Delete(paths.KeyRingFile);
        File.Delete(KeyRing.MirrorPath(paths.KeyRingFile));
    }

    // A recorded provider this computer cannot build (passphrase not given, vault not configured, another OS): the ring opens locked.
    private sealed class UnavailableProvider(string keyId) : IKeyProvider
    {
        public string KeyId => keyId;

        public bool IsAvailable => false;

        public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

        public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => throw new KeyLockedException("The key store " + keyId + " is not available here.");

        public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => throw new KeyLockedException("The key store " + keyId + " is not available here.");

        public byte[] Rewrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => throw new KeyLockedException("The key store " + keyId + " is not available here.");
    }
}
