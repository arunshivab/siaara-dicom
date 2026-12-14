// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Siaara.Viewer.Core.Crypto.PezhVault;

/// <summary>
/// The Pezh-Vault root provider (decision of 12 Nov: LAN server mode, one store key, the key never leaves the vault in
/// wrapped form; claude/app/pezh-vault-reply-2026-12-14.md). The vault makes data keys; it does not wrap keys it is
/// given. So at set-up the provider asks for one data key (the vault root key) and keeps only its wrapped text, next to
/// the ring in <c>keys/vault-root.json</c>; the KEK is wrapped locally with AES-256-GCM under the root key. At start
/// the root key is unwrapped once and held in memory ("never call the vault per request"); rotation rewraps the one
/// wrapped text under the vault key's newest version. The app's ES256 signing key is kept wrapped by an OS key store
/// (Q57 lean a), in <c>keys/vault-app-key.enc</c>. When the vault cannot be reached the provider is unavailable and the
/// agent runs "data locked" with the write-only fall-back (Q58).
/// </summary>
public sealed class PezhVaultProvider : IKeyProvider, IDisposable
{
    /// <summary>The non-secret file describing the vault and holding the root key's wrapped text.</summary>
    public const string RootFileName = "vault-root.json";

    /// <summary>The app's signing key, wrapped by the OS key store.</summary>
    public const string AppKeyFileName = "vault-app-key.enc";

    private static readonly byte[] s_appKeyContext = "siaara pezh-vault app key v1"u8.ToArray();
    private readonly string _keyFolder;
    private readonly IKeyProvider _appKeyStore;
    private readonly Lock _gate = new();
    private RootFile _root;
    private byte[]? _rootKey;
    private DateTime _lastTry = DateTime.MinValue;

    /// <summary>How long to wait before trying the vault again after a failed try (IsAvailable is called often).</summary>
    public static TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(15);

    private sealed record RootFile(PezhVaultSettings Settings, string Wrapped, string KeyVersion, string Fingerprint, byte[] Context)
    {
        public JsonObject ToJson() => new()
        {
            ["format"] = 1,
            ["url"] = Settings.Url.ToString(),
            ["instance"] = Settings.Instance,
            ["app"] = Settings.App,
            ["kid"] = Settings.Kid,
            ["keyName"] = Settings.KeyName,
            ["caPem"] = Settings.CaPem,
            ["answerKeyId"] = Settings.AnswerKeyId,
            ["answerKey"] = Convert.ToBase64String(Settings.AnswerKey.Span),
            ["wrappedKey"] = Wrapped,
            ["keyVersion"] = KeyVersion,
            ["fingerprint"] = Fingerprint,
            ["context"] = PezhVaultWire.B64Url(Context),
        };

        public static RootFile FromJson(JsonObject o)
        {
            if (o["format"]?.GetValue<int>() != 1)
            {
                throw new NotSupportedException("The vault root file is of a newer format than this version knows.");
            }
            string S(string n) => o[n]?.GetValue<string>() ?? throw new InvalidDataException("The vault root file has no " + n + ".");
            return new RootFile(new PezhVaultSettings
            {
                Url = new Uri(S("url")),
                Instance = S("instance"),
                App = S("app"),
                Kid = S("kid"),
                KeyName = S("keyName"),
                CaPem = S("caPem"),
                AnswerKeyId = S("answerKeyId"),
                AnswerKey = Convert.FromBase64String(S("answerKey")),
            }, S("wrappedKey"), S("keyVersion"), S("fingerprint"), PezhVaultWire.FromB64Url(S("context")));
        }
    }

    private PezhVaultProvider(string keyFolder, IKeyProvider appKeyStore, RootFile root)
    {
        _keyFolder = keyFolder;
        _appKeyStore = appKeyStore;
        _root = root;
    }

    /// <summary>The prefix of this provider's key id; the rest is the id of the OS store that keeps the app key.</summary>
    public const string KeyIdPrefix = "pezh-vault:";

    /// <inheritdoc/>
    public string KeyId => KeyIdPrefix + _appKeyStore.KeyId;

    /// <summary>The vault and key in use (for status and audit; no secrets).</summary>
    public string Describe => _root.Settings.Instance + " / " + _root.Settings.KeyName + " (version " + _root.KeyVersion + ")";

    /// <summary>True when a root file is in this key folder.</summary>
    public static bool Exists(string keyFolder) => File.Exists(Path.Combine(keyFolder, RootFileName));

    /// <summary>Opens the provider of a key folder (no vault call until the root key is needed).</summary>
    /// <param name="keyFolder">The key folder.</param>
    /// <param name="appKeyStore">The OS key store holding the app's signing key.</param>
    /// <returns>The provider.</returns>
    public static PezhVaultProvider Open(string keyFolder, IKeyProvider appKeyStore)
    {
        ArgumentNullException.ThrowIfNull(appKeyStore);
        var o = JsonNode.Parse(File.ReadAllBytes(Path.Combine(keyFolder, RootFileName))) as JsonObject
            ?? throw new InvalidDataException("The vault root file cannot be read.");
        return new PezhVaultProvider(keyFolder, appKeyStore, RootFile.FromJson(o));
    }

    /// <summary>
    /// Sets the provider up in a key folder: keeps the app's signing key wrapped by the OS store, asks the vault for the
    /// root key and writes its wrapped text. The provider is ready (the root key is held).
    /// </summary>
    /// <param name="keyFolder">The key folder.</param>
    /// <param name="settings">The vault.</param>
    /// <param name="appKeyPem">The app's ES256 private key (PEM).</param>
    /// <param name="appKeyStore">The OS key store to keep it under.</param>
    /// <returns>The provider.</returns>
    public static PezhVaultProvider Create(string keyFolder, PezhVaultSettings settings, string appKeyPem, IKeyProvider appKeyStore)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(appKeyStore);
        Directory.CreateDirectory(keyFolder);
        using var app = ECDsa.Create();
        app.ImportFromPem(appKeyPem);
        if (app.KeySize != 256)
        {
            throw new ArgumentException("The app key must be a P-256 (ES256) key.", nameof(appKeyPem));
        }
        byte[] pkcs8 = app.ExportPkcs8PrivateKey();
        try
        {
            WriteOwnerOnly(Path.Combine(keyFolder, AppKeyFileName), appKeyStore.Wrap(pkcs8, s_appKeyContext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
        // The context binds the wrapped text to this install and purpose; the same bytes are needed to unwrap it.
        byte[] context = Encoding.UTF8.GetBytes("siaara/root/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        PezhVaultDataKey dk;
        using (var client = new PezhVaultClient(settings, app))
        {
            dk = Run(() => client.DataKeyAsync(context));
        }
        var root = new RootFile(settings, dk.Wrapped, dk.KeyVersion, dk.Fingerprint, context);
        WriteOwnerOnly(Path.Combine(keyFolder, RootFileName), Encoding.UTF8.GetBytes(root.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
        return new PezhVaultProvider(keyFolder, appKeyStore, root) { _rootKey = dk.Plaintext };
    }

    private static void WriteOwnerOnly(string path, byte[] bytes)
    {
        string tmp = path + ".new";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(tmp, bytes);
        }
        else
        {
            using var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            fs.Write(bytes);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    // The interface is synchronous (it is called from file code); vault calls run on the thread pool.
    private static T Run<T>(Func<Task<T>> call)
    {
        try
        {
            return Task.Run(call).GetAwaiter().GetResult();
        }
        catch (PezhVaultUnavailableException e)
        {
            throw new KeyLockedException("The Pezh-Vault cannot be reached: " + e.Message, e);
        }
    }

    private ECDsa AppKey()
    {
        byte[] pkcs8 = _appKeyStore.Unwrap(File.ReadAllBytes(Path.Combine(_keyFolder, AppKeyFileName)), s_appKeyContext);
        try
        {
            var k = ECDsa.Create();
            k.ImportPkcs8PrivateKey(pkcs8, out _);
            return k;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    private byte[] RootKey()
    {
        lock (_gate)
        {
            if (_rootKey is not null)
            {
                return _rootKey;
            }
            _lastTry = DateTime.UtcNow;
            using ECDsa app = AppKey();
            using var client = new PezhVaultClient(_root.Settings, app);
            byte[] k;
            try
            {
                k = Run(() => client.UnwrapAsync(_root.Wrapped, _root.Context));
            }
            catch (PezhVaultRefusedException e)
            {
                throw new KeyLockedException("The Pezh-Vault refused to unwrap the root key: " + e.Message, e);
            }
            if (k.Length != KeyWrap.KeyBytes)
            {
                CryptographicOperations.ZeroMemory(k);
                throw new KeyLockedException("The Pezh-Vault gave a root key of the wrong length.");
            }
            _rootKey = k;
            return k;
        }
    }

    /// <inheritdoc/>
    public bool IsAvailable
    {
        get
        {
            if (_rootKey is not null)
            {
                return true;
            }
            if (DateTime.UtcNow - _lastTry < RetryAfter)
            {
                return false;
            }
            try
            {
                RootKey();
                return true;
            }
            catch (KeyLockedException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => KeyWrap.Seal(RootKey(), key, context);

    /// <inheritdoc/>
    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => KeyWrap.Open(RootKey(), wrapped, context);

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

    /// <summary>
    /// Rewraps the root key's wrapped text under the vault key's newest version (after the vault key is rotated). The
    /// root key itself does not change, so nothing wrapped under it changes.
    /// </summary>
    /// <returns>The new wrapped text's vault key version (as the vault reports it on the next data key; empty here).</returns>
    public void RewrapRootInVault()
    {
        lock (_gate)
        {
            using ECDsa app = AppKey();
            using var client = new PezhVaultClient(_root.Settings, app);
            string fresh = Run(() => client.RewrapAsync(_root.Wrapped, _root.Context));
            _root = _root with { Wrapped = fresh };
            WriteOwnerOnly(Path.Combine(_keyFolder, RootFileName), Encoding.UTF8.GetBytes(_root.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_rootKey is not null)
            {
                CryptographicOperations.ZeroMemory(_rootKey);
                _rootKey = null;
            }
        }
        (_appKeyStore as IDisposable)?.Dispose();
    }
}
