// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;

namespace Siaara.Viewer.Tests;

/// <summary>A root provider that can be switched off, to stand in for a TPM or vault that is not reachable.</summary>
internal sealed class SwitchableRoot(IKeyProvider inner) : IKeyProvider
{
    public bool On { get; set; } = true;

    public string KeyId => inner.KeyId;

    public bool IsAvailable => On && inner.IsAvailable;

    public ReadOnlyMemory<byte> PublicWrapKey => ReadOnlyMemory<byte>.Empty;

    public byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context) => On ? inner.Wrap(key, context) : throw new KeyLockedException();

    public byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => On ? inner.Unwrap(wrapped, context) : throw new KeyLockedException();

    public byte[] Rewrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context) => On ? inner.Rewrap(wrapped, context) : throw new KeyLockedException();
}

/// <summary>
/// One key ring for the whole test run (an owner-only key file as its root, so no test touches the keychain, DPAPI or a
/// TPM except the cases that are about them). Every app file the tests write is encrypted under it, as in the app.
/// </summary>
internal static class TestKeys
{
    private static readonly Lazy<(KeyRing Ring, ProtectedFiles Files)> s_ring = new(() =>
    {
        string dir = T.NewTempDir("test-keys");
        using RecoveryKey rk = RecoveryKey.Create();
        KeyRing ring = KeyRing.Create(Path.Combine(dir, "keyring.json"), KeyFileProvider.Create(Path.Combine(dir, "root.key")), rk);
        return (ring, new ProtectedFiles(ring));
    });

    /// <summary>The shared ring.</summary>
    public static KeyRing Ring => s_ring.Value.Ring;

    /// <summary>Encrypted file access over the shared ring.</summary>
    public static ProtectedFiles Files => s_ring.Value.Files;

    /// <summary>The audit key source of the app (the key under the ring).</summary>
    public static IAuditKeySource AuditKeys => Core.Audit.AuditKeys.UnderKeyRing(Files);

    /// <summary>A new audit log at a path.</summary>
    public static AuditLog NewAudit(string path, long maxFileBytes = 16L * 1024 * 1024) => new(path, AuditKeys, Files, maxFileBytes);

    /// <summary>The plain lines of an audit record file (decrypted with the test ring).</summary>
    public static string[] AuditLines(string path) => [.. RecordReader.Read(Ring, path, "audit", "audit").Lines];

    /// <summary>
    /// Rewrites an audit record file with these lines, as someone who can open the files but does not have the audit key
    /// would: the records are valid, the signatures are whatever the lines carry.
    /// </summary>
    public static void RewriteAudit(string path, IEnumerable<string> lines, string? closing = null)
    {
        File.Delete(path);
        using RecordWriter w = RecordWriter.Create(Ring, path, "audit", "audit");
        foreach (string l in lines)
        {
            w.WriteLine(l);
        }
        if (closing is not null)
        {
            w.Close(closing);
        }
    }

    /// <summary>Closes an audit record file the way rotation does (closing record = last sequence number and mac).</summary>
    public static void CloseAudit(string path)
    {
        string last = AuditLines(path)[^1];
        using var doc = System.Text.Json.JsonDocument.Parse(last);
        string summary = "seq=" + doc.RootElement.GetProperty("seq").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
            + " mac=" + doc.RootElement.GetProperty("mac").GetString();
        RecordWriter.Append(Ring, path, "audit", "audit").Close(summary);
    }

    /// <summary>The closing summary of a record file, or null.</summary>
    public static string? Closing(string path) => RecordReader.Read(Ring, path, "audit", "audit").Summary;

    /// <summary>The plain content of an encrypted whole file.</summary>
    public static byte[] OpenWhole(string path, string kind, string name) => Envelope.OpenWhole(Ring, kind, name, File.ReadAllBytes(path));

    /// <summary>The decrypted settings JSON.</summary>
    public static string SettingsText(string path) => System.Text.Encoding.UTF8.GetString(OpenWhole(path, "settings", "settings"));

    /// <summary>The decrypted lines of the whole audit trail (rotated files and the current one).</summary>
    public static string AuditText(string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        IEnumerable<string> files = AuditLog.RotatedFiles(folder).Concat(File.Exists(path) ? [path] : []);
        return string.Join("\n", files.SelectMany(AuditLines));
    }

    /// <summary>The decrypted lines of every app log file in a folder.</summary>
    public static string LogText(string folder) =>
        string.Join("\n", Core.Logging.AppLog.Files(folder).SelectMany(f => RecordReader.Read(Ring, f, "applog", "applog").Lines));

    /// <summary>The full check of a trail.</summary>
    public static AuditVerification Verify(string path) => AuditLog.Verify(path, AuditKeys, Files);
}
