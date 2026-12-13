// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// Root provider: a 32-byte key in an owner-only (0600) file owned by the agent's service account (Linux without
/// systemd encrypted credentials, Q4 A; also the key systemd hands over through <c>LoadCredentialEncrypted=</c>, see
/// <see cref="CreateFromCredential"/>). The weakest provider: anyone who can read the file as root or as the service
/// account can unwrap the KEK.
/// </summary>
public sealed class KeyFileProvider : IKeyProvider
{
    private readonly string _path;
    private readonly string _keyId;

    private KeyFileProvider(string path, string keyId)
    {
        _path = path;
        _keyId = keyId;
    }

    /// <summary>A provider over a key file; the file is created (owner-only) on first <see cref="Wrap"/> when missing.</summary>
    /// <param name="path">The key file.</param>
    /// <returns>The provider.</returns>
    public static KeyFileProvider Create(string path) => new(Path.GetFullPath(path), "keyfile:" + Path.GetFileName(path));

    /// <summary>
    /// A provider over the key that systemd decrypted for this service (<c>LoadCredentialEncrypted=siaara-kek:…</c>):
    /// the file <c>$CREDENTIALS_DIRECTORY/siaara-kek</c>, readable only by the service while it runs. systemd does the
    /// crypto (TPM2 or the host key); no code of ours does.
    /// </summary>
    /// <param name="credentialName">The credential name (default "siaara-kek").</param>
    /// <returns>The provider, or null when the service was not started with the credential.</returns>
    public static KeyFileProvider? CreateFromCredential(string credentialName = "siaara-kek")
    {
        string? dir = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, credentialName)))
        {
            return null;
        }
        return new KeyFileProvider(Path.Combine(dir, credentialName), "systemd-credential:" + credentialName);
    }

    /// <inheritdoc/>
    public string KeyId => _keyId;

    /// <inheritdoc/>
    public bool IsAvailable => File.Exists(_path) || !_keyId.StartsWith("systemd-credential:", StringComparison.Ordinal);

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        byte[] k = ReadKey(create: true);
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
        byte[] k = ReadKey(create: false);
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

    /// <summary>Writes a new random key file (install), owner-only. Fails when it exists.</summary>
    /// <param name="path">The key file.</param>
    public static void CreateKeyFile(string path)
    {
        if (File.Exists(path))
        {
            throw new IOException("The key file already exists; it is never overwritten.");
        }
        byte[] k = KeyWrap.NewKey();
        try
        {
            AtomicFile.WriteAllBytes(path, k);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k);
        }
    }

    private byte[] ReadKey(bool create)
    {
        if (!File.Exists(_path))
        {
            if (!create || _keyId.StartsWith("systemd-credential:", StringComparison.Ordinal))
            {
                throw new KeyLockedException("The key file " + _path + " is missing.");
            }
            CreateKeyFile(_path);
        }
        // A systemd credential is systemd's (a read-only folder only this service can open, its mode set by systemd).
        if (!OperatingSystem.IsWindows() && !_keyId.StartsWith("systemd-credential:", StringComparison.Ordinal)
            && !Platform.OwnerOnly.IsOwnerOnly(File.GetUnixFileMode(_path)))
        {
            AppLog.Warn("keys", "the key file was readable by others; its mode was set to owner-only. Rotate the key (siaara-agent rotate-key).");
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        byte[] k = File.ReadAllBytes(_path);
        if (k.Length != KeyWrap.KeyBytes)
        {
            CryptographicOperations.ZeroMemory(k);
            throw new CryptographicException("The key file is damaged.");
        }
        return k;
    }
}

/// <summary>
/// Root provider: a passphrase typed by an admin (K3; attended set-ups only, never the unattended service, Q4 / Q28).
/// The wrapping key is PBKDF2-HMAC-SHA-256 of the passphrase with a random salt kept beside the ring (.NET in-box).
/// </summary>
public sealed class PassphraseProvider : IKeyProvider, IDisposable
{
    /// <summary>PBKDF2 iterations.</summary>
    public const int Iterations = 600_000;

    private readonly byte[] _salt;
    private byte[]? _key;

    private PassphraseProvider(byte[] salt, byte[]? key)
    {
        _salt = salt;
        _key = key;
    }

    /// <summary>A provider with a passphrase and its salt file (created with a new salt when missing).</summary>
    /// <param name="saltFile">The salt file beside the ring.</param>
    /// <param name="passphrase">The passphrase, or null for a locked provider (the passphrase not typed yet).</param>
    /// <returns>The provider.</returns>
    public static PassphraseProvider Create(string saltFile, string? passphrase)
    {
        byte[] salt;
        if (File.Exists(saltFile))
        {
            salt = File.ReadAllBytes(saltFile);
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
            AtomicFile.WriteAllBytes(saltFile, salt);
        }
        if (passphrase is null)
        {
            return new PassphraseProvider(salt, null);
        }
        if (passphrase.Length < 12)
        {
            throw new ArgumentException("A passphrase has at least 12 characters.", nameof(passphrase));
        }
        byte[] pw = Encoding.UTF8.GetBytes(passphrase);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(pw, salt, Iterations, HashAlgorithmName.SHA256, KeyWrap.KeyBytes);
        CryptographicOperations.ZeroMemory(pw);
        return new PassphraseProvider(salt, key);
    }

    /// <inheritdoc/>
    public string KeyId => "passphrase:" + Convert.ToHexStringLower(_salt)[..8];

    /// <inheritdoc/>
    public bool IsAvailable => _key is not null;

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => KeyWrap.Seal(_key ?? throw new KeyLockedException("The passphrase has not been given."), key, context);

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) =>
        KeyWrap.Open(_key ?? throw new KeyLockedException("The passphrase has not been given."), wrapped, context);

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

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_key is not null)
        {
            CryptographicOperations.ZeroMemory(_key);
            _key = null;
        }
    }
}

/// <summary>
/// A root provider over a key held in memory (the installer: the key systemd will hand to the service as an encrypted
/// credential is made here, wraps the KEK, and is then given to <c>systemd-creds encrypt</c>; it is never written in plain).
/// </summary>
public sealed class MemoryKeyProvider : IKeyProvider, IDisposable
{
    private readonly byte[] _key;

    /// <summary>A provider over a key.</summary>
    /// <param name="keyId">The key id recorded in the ring (the provider that will hold the key later).</param>
    /// <param name="key">The 32-byte key (copied).</param>
    public MemoryKeyProvider(string keyId, ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyWrap.KeyBytes)
        {
            throw new ArgumentException("Root keys are 32 bytes.", nameof(key));
        }
        KeyId = keyId;
        _key = key.ToArray();
    }

    /// <inheritdoc/>
    public string KeyId { get; }

    /// <inheritdoc/>
    public bool IsAvailable => true;

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => KeyWrap.Seal(_key, key, context);

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => KeyWrap.Open(_key, wrapped, context);

    /// <inheritdoc/>
    public byte[] Rewrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        byte[] k = Unwrap(wrapped, context);
        try
        {
            return Wrap(k, context);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(k);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => CryptographicOperations.ZeroMemory(_key);
}
