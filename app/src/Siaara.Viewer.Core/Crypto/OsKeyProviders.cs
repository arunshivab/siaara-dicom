// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Logging;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// Root provider for Windows (K1, M3 Step 1 item A4). TPM form: an RSA-2048 key that never leaves the TPM, created in the
/// Microsoft Platform Crypto Provider through .NET's in-box <see cref="CngKey"/>; the KEK is sealed with a random
/// intermediate key, and the intermediate key is RSA-OAEP-encrypted by the TPM key. DPAPI form (no TPM): the KEK is
/// protected with <c>CryptProtectData</c> for the account the agent runs as (the service account in service mode),
/// with the wrap context as entropy.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsKeyStoreProvider : IKeyProvider
{
    /// <summary>The CNG provider name of the TPM.</summary>
    public const string PlatformProvider = "Microsoft Platform Crypto Provider";

    private const byte TpmForm = 3;
    private const byte DpapiForm = 4;
    private const byte OaepSha256 = 1;
    private const byte OaepSha1 = 2;

    /// <summary>The CNG provider name of Windows' software key store (machine keys protected by the OS, used without a TPM).</summary>
    public const string SoftwareProvider = "Microsoft Software Key Storage Provider";

    private readonly string _keyName;
    private readonly bool _tpm;
    private readonly bool _machineKey;
    private readonly string _provider;

    private WindowsKeyStoreProvider(string keyName, bool tpm, bool machineKey, string provider = PlatformProvider)
    {
        _keyName = keyName;
        _tpm = tpm;
        _machineKey = machineKey;
        _provider = provider;
    }

    /// <summary>
    /// A machine key in Windows' software key store (no TPM), for the service: created by the installer with an access
    /// list for the service account (see <see cref="GrantTo"/>). It is used like the TPM key.
    /// </summary>
    /// <param name="keyName">The CNG key name.</param>
    /// <returns>The provider (the key is created on first use).</returns>
    public static WindowsKeyStoreProvider SoftwareMachineKey(string keyName) => new(keyName, tpm: true, machineKey: true, SoftwareProvider);

    /// <summary>Creates the key now when it does not exist yet (install: before the key ring is made).</summary>
    public void EnsureCreated()
    {
        if (_tpm)
        {
            using CngKey k = OpenOrCreate();
        }
    }

    /// <summary>
    /// Gives the service account (and SYSTEM and Administrators) use of the machine key, and nobody else (install: the
    /// installer creates the key, the service uses it).
    /// </summary>
    /// <param name="sddl">The access list in SDDL, for example "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;S-1-5-80-...)".</param>
    public void GrantTo(string sddl)
    {
        ArgumentNullException.ThrowIfNull(sddl);
        var sd = new System.Security.AccessControl.RawSecurityDescriptor(sddl);
        byte[] bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        using CngKey k = OpenOrCreate();
        // NCRYPT_SECURITY_DESCR_PROPERTY with DACL_SECURITY_INFORMATION (4).
        k.SetProperty(new CngProperty("Security Descr", bytes, (CngPropertyOptions)4));
    }

    /// <summary>The TPM form, or null when this machine has no usable TPM (the key is created on first use).</summary>
    /// <param name="keyName">The CNG key name (for example "SiaaraAgentKek").</param>
    /// <param name="machineKey">True for a machine key (created by an administrator at install), false for a key of the running account.</param>
    /// <returns>The provider or null.</returns>
    public static WindowsKeyStoreProvider? TryTpm(string keyName, bool machineKey)
    {
        var p = new WindowsKeyStoreProvider(keyName, tpm: true, machineKey);
        try
        {
            using CngKey k = p.OpenOrCreate();
            return p;
        }
        catch (CryptographicException e)
        {
            AppLog.Info("keys", "no usable TPM for the key-encryption key (" + e.Message + "); Windows data protection is used instead");
            return null;
        }
    }

    /// <summary>The TPM form over an existing key, without creating one (reopening a ring: after a TPM reset the key is gone and the ring stays locked until restored with the recovery key).</summary>
    /// <param name="keyName">The CNG key name.</param>
    /// <param name="machineKey">True for a machine key.</param>
    /// <returns>The provider.</returns>
    public static WindowsKeyStoreProvider ExistingTpm(string keyName, bool machineKey) => new(keyName, tpm: true, machineKey);

    /// <summary>The DPAPI form for the running account.</summary>
    /// <returns>The provider.</returns>
    public static WindowsKeyStoreProvider Dpapi() => new("", tpm: false, machineKey: false);

    /// <inheritdoc/>
    public string KeyId => !_tpm ? "windows-dpapi:" + Environment.UserName
        : (_provider == SoftwareProvider ? "windows-cng:" : "windows-tpm:") + (_machineKey ? "machine:" : "account:") + _keyName;

    /// <inheritdoc/>
    public bool IsAvailable
    {
        get
        {
            if (!_tpm)
            {
                return true;
            }
            try
            {
                return CngKey.Exists(_keyName, new CngProvider(_provider), Options());
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        if (!_tpm)
        {
            byte[] p = WindowsDataProtection.Protect(key.ToArray(), Entropy(context));
            return [DpapiForm, .. p];
        }
        byte[] inter = KeyWrap.NewKey();
        try
        {
            using CngKey k = OpenOrCreate();
            using var rsa = new RSACng(k);
            byte pad = OaepSha256;
            byte[] ct;
            try
            {
                ct = rsa.Encrypt(inter, RSAEncryptionPadding.OaepSHA256);
            }
            catch (CryptographicException)
            {
                pad = OaepSha1; // some TPM firmware offers OAEP with SHA-1 only; still sound for key transport
                ct = rsa.Encrypt(inter, RSAEncryptionPadding.OaepSHA1);
            }
            byte[] sealedKey = KeyWrap.Seal(inter, key, context);
            byte[] blob = new byte[4 + ct.Length + sealedKey.Length];
            blob[0] = TpmForm;
            blob[1] = pad;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(blob.AsSpan(2, 2), checked((ushort)ct.Length));
            ct.CopyTo(blob, 4);
            sealedKey.CopyTo(blob, 4 + ct.Length);
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inter);
        }
    }

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        if (wrapped.Length < 2)
        {
            throw new CryptographicException("A wrapped key-encryption key is damaged.");
        }
        if (wrapped[0] == DpapiForm && !_tpm)
        {
            return WindowsDataProtection.Unprotect(wrapped[1..].ToArray(), Entropy(context));
        }
        if (wrapped[0] != TpmForm || !_tpm || wrapped.Length < 4)
        {
            throw new CryptographicException("The key-encryption key was wrapped by another key store.");
        }
        int n = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(wrapped.Slice(2, 2));
        if (!IsAvailable)
        {
            throw new KeyLockedException("The key " + _keyName + " is not available in " + _provider + ".");
        }
        using CngKey k = CngKey.Open(_keyName, new CngProvider(_provider), Options());
        using var rsa = new RSACng(k);
        byte[] inter = rsa.Decrypt(wrapped.Slice(4, n).ToArray(), wrapped[1] == OaepSha1 ? RSAEncryptionPadding.OaepSHA1 : RSAEncryptionPadding.OaepSHA256);
        try
        {
            return KeyWrap.Open(inter, wrapped[(4 + n)..], context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inter);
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

    /// <summary>Deletes the TPM key (uninstall after the data was removed; the recovery key is then the only way back).</summary>
    public void DeleteKey()
    {
        if (_tpm && IsAvailable)
        {
            using CngKey k = CngKey.Open(_keyName, new CngProvider(_provider), Options());
            k.Delete();
        }
    }

    private CngKeyOpenOptions Options() => _machineKey ? CngKeyOpenOptions.MachineKey | CngKeyOpenOptions.Silent : CngKeyOpenOptions.Silent;

    private CngKey OpenOrCreate()
    {
        var provider = new CngProvider(_provider);
        if (CngKey.Exists(_keyName, provider, Options()))
        {
            return CngKey.Open(_keyName, provider, Options());
        }
        var p = new CngKeyCreationParameters
        {
            Provider = provider,
            ExportPolicy = CngExportPolicies.None,
            KeyCreationOptions = _machineKey ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None,
            KeyUsage = CngKeyUsages.Decryption,
            UIPolicy = new CngUIPolicy(CngUIProtectionLevels.None),
        };
        p.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
        return CngKey.Create(CngAlgorithm.Rsa, _keyName, p);
    }

    private static byte[] Entropy(ReadOnlySpan<byte> context)
    {
        byte[] prefix = Encoding.ASCII.GetBytes("SIAARA KEK dpapi v1|");
        return SHA256.HashData([.. prefix, .. context]);
    }
}

/// <summary>
/// Root provider for macOS: a random 32-byte wrapping key kept as a generic-password item in the keychain the running
/// account uses (service "in.sthraas.siaara.agent.kek"), through Security.framework (our own LibraryImport code,
/// already used for the audit key). Used in per-user mode; the macOS service uses a key file until the app is signed
/// (decided 14 Dec).
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacKeychainProvider : IKeyProvider
{
    /// <summary>The keychain service name of the item.</summary>
    public const string Service = "in.sthraas.siaara.agent.kek";

    private readonly string _account;

    private MacKeychainProvider(string account)
    {
        _account = account;
    }

    /// <summary>A provider over the item with this account name (created on first wrap).</summary>
    /// <param name="account">Item account name (for example "kek").</param>
    /// <returns>The provider.</returns>
    public static MacKeychainProvider Create(string account) => new(account);

    /// <inheritdoc/>
    public string KeyId => "macos-keychain:" + _account;

    /// <inheritdoc/>
    public bool IsAvailable
    {
        get
        {
            try
            {
                return MacKeychain.Find(_account, Service) is { Length: KeyWrap.KeyBytes };
            }
            catch (Exception e) when (e is CryptographicException or DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <summary>Creates the keychain item when it does not exist yet (install).</summary>
    public void EnsureCreated()
    {
        if (MacKeychain.Find(_account, Service) is null)
        {
            byte[] k = KeyWrap.NewKey();
            try
            {
                MacKeychain.Add(_account, k, Service);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(k);
            }
        }
    }

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        EnsureCreated();
        byte[] k = Key();
        try
        {
            return KeyWrap.Seal(k, key, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k);
        }
    }

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        byte[] k = Key();
        try
        {
            return KeyWrap.Open(k, wrapped, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k);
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

    /// <summary>Deletes the keychain item.</summary>
    public void DeleteKey() => MacKeychain.Delete(_account, Service);

    private byte[] Key()
    {
        byte[]? k;
        try
        {
            k = MacKeychain.Find(_account, Service);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new KeyLockedException("The keychain cannot be used here.", e);
        }
        if (k is null)
        {
            throw new KeyLockedException("The keychain item " + Service + " is missing.");
        }
        if (k.Length != KeyWrap.KeyBytes)
        {
            CryptographicOperations.ZeroMemory(k);
            throw new CryptographicException("The keychain item " + Service + " is damaged.");
        }
        return k;
    }
}

/// <summary>Chooses the root provider (D7) and finds it again from the key id recorded in the key ring.</summary>
public static class RootKeyProviders
{
    /// <summary>The CNG key name and keychain account of the agent's KEK wrapping key.</summary>
    public const string KeyName = "SiaaraAgentKek";

    /// <summary>
    /// The OS key store default for a new install (D7, K1): Windows TPM, else Windows data protection; macOS: the
    /// user's keychain in per-user mode, and in service mode an owner-only key file owned by <c>_siaara</c> (decided
    /// 14 Dec: a non-root daemon cannot write the System keychain, and an unsigned program loses its keychain access at
    /// each update; the keychain comes back for the service once the Apple signing certificate is bought); Linux the
    /// systemd encrypted credential when the service was started with one, else an owner-only key file in the agent's
    /// key folder.
    /// </summary>
    /// <param name="keyFolder">The agent's owner-only key folder (for the key-file form).</param>
    /// <param name="machineKey">Windows: create the TPM key as a machine key (install as administrator).</param>
    /// <param name="serviceMode">True for the system service (macOS then uses the key file).</param>
    /// <returns>The provider.</returns>
    public static IKeyProvider DefaultOsStore(string keyFolder, bool machineKey, bool serviceMode = false)
    {
        if (OperatingSystem.IsWindows())
        {
            return (IKeyProvider?)WindowsKeyStoreProvider.TryTpm(KeyName, machineKey) ?? WindowsKeyStoreProvider.Dpapi();
        }
        if (OperatingSystem.IsMacOS() && !serviceMode)
        {
            return MacKeychainProvider.Create(KeyName);
        }
        return KeyFileProvider.CreateFromCredential() ?? KeyFileProvider.Create(Path.Combine(keyFolder, "kek-root.key"));
    }

    /// <summary>
    /// The provider a ring was wrapped with, from its recorded key id, or null when that kind of provider cannot be
    /// built here (another OS, passphrase or vault, which the caller supplies itself).
    /// </summary>
    /// <param name="keyId">The ring's <see cref="KeyRing.RootKeyId"/>.</param>
    /// <param name="keyFolder">The agent's key folder.</param>
    /// <returns>The provider or null.</returns>
    public static IKeyProvider? FromKeyId(string keyId, string keyFolder)
    {
        ArgumentNullException.ThrowIfNull(keyId);
        int colon = keyId.IndexOf(':', StringComparison.Ordinal);
        string kind = colon < 0 ? keyId : keyId[..colon];
        string rest = colon < 0 ? "" : keyId[(colon + 1)..];
        switch (kind)
        {
            case "pezh-vault":
                // The vault root (Q57): the rest is the OS store that keeps the app's signing key.
                return PezhVault.PezhVaultProvider.Exists(keyFolder) && FromKeyId(rest, keyFolder) is { } appKeyStore
                    ? PezhVault.PezhVaultProvider.Open(keyFolder, appKeyStore) : null;
            case "keyfile":
                return KeyFileProvider.Create(Path.Combine(keyFolder, rest));
            case "systemd-credential":
                return KeyFileProvider.CreateFromCredential(rest);
            case "windows-tpm" when OperatingSystem.IsWindows():
                bool machine = rest.StartsWith("machine:", StringComparison.Ordinal);
                string name = rest[(rest.IndexOf(':', StringComparison.Ordinal) + 1)..];
                return WindowsKeyStoreProvider.ExistingTpm(name, machine);
            case "windows-cng" when OperatingSystem.IsWindows():
                return WindowsKeyStoreProvider.SoftwareMachineKey(rest[(rest.IndexOf(':', StringComparison.Ordinal) + 1)..]);
            case "windows-dpapi" when OperatingSystem.IsWindows():
                return WindowsKeyStoreProvider.Dpapi();
            case "macos-keychain" when OperatingSystem.IsMacOS():
                return MacKeychainProvider.Create(rest);
            default:
                return null;
        }
    }
}
