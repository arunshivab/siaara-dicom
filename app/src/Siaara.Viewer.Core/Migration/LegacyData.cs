// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Migration;

/// <summary>
/// A per-user data folder of an earlier version (before M3 Step 1): plain settings.json, annotations as JSON, the
/// secret store, the image store (data/xx/yy/*.dcm) and the HMAC-chained audit.jsonl (B27-B29). Everything here only
/// reads: nothing in the folder is changed, moved, re-moded or deleted (B28, "never alter data").
/// </summary>
public sealed class LegacyData
{
    private LegacyData(AppPaths paths)
    {
        Paths = paths;
    }

    /// <summary>The folder.</summary>
    public AppPaths Paths { get; }

    /// <summary>A folder as a reference ("f:" and 32 hex digits of the SHA-256 of its full path; paths can hold names).</summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The reference.</returns>
    public static string FolderRef(string folder) =>
        "f:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..32];

    /// <summary>The earlier settings file (plain JSON), or null.</summary>
    public string? SettingsFile => File.Exists(Paths.LegacySettingsFile) ? Paths.LegacySettingsFile : null;

    /// <summary>Annotation files: (user folder, SOP folder, leaf without ".json", path).</summary>
    public IReadOnlyList<LegacyAnnotation> Annotations { get; private set; } = [];

    /// <summary>Instance files of the earlier image store (its data folder; files referenced in place are not in it).</summary>
    public IReadOnlyList<string> InstanceFiles { get; private set; } = [];

    /// <summary>Bytes of the instance files.</summary>
    public long InstanceBytes { get; private set; }

    /// <summary>The earlier audit trail's files, oldest first (rotated files, the current file, the anchor, older-format files kept aside).</summary>
    public IReadOnlyList<string> AuditFiles { get; private set; } = [];

    /// <summary>True when there is anything to import.</summary>
    public bool Any => SettingsFile is not null || Annotations.Count > 0 || InstanceFiles.Count > 0 || AuditFiles.Count > 0;

    /// <summary>Looks at a folder (reading names and sizes only).</summary>
    /// <param name="folder">The earlier data folder (default: this user's).</param>
    /// <returns>What is there.</returns>
    public static LegacyData Find(string? folder = null)
    {
        var paths = folder is null ? AppPaths.ForCurrentUser() : new AppPaths(folder);
        var d = new LegacyData(paths);
        if (!Directory.Exists(paths.BaseFolder))
        {
            return d;
        }
        var notes = new List<LegacyAnnotation>();
        if (Directory.Exists(paths.AnnotationFolder))
        {
            foreach (string f in Directory.EnumerateFiles(paths.AnnotationFolder, "*.json", SearchOption.AllDirectories))
            {
                string[] parts = Path.GetRelativePath(paths.AnnotationFolder, f).Split(Path.DirectorySeparatorChar);
                if (parts.Length == 3)
                {
                    notes.Add(new LegacyAnnotation(parts[0], parts[1], Path.GetFileNameWithoutExtension(parts[2]), f));
                }
            }
        }
        d.Annotations = [.. notes.OrderBy(n => n.Path, StringComparer.Ordinal)];
        string data = Path.Combine(paths.DefaultStoreRoot, "data");
        if (Directory.Exists(data))
        {
            var files = Directory.EnumerateFiles(data, "*.dcm", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
            d.InstanceFiles = files;
            d.InstanceBytes = files.Sum(f => new FileInfo(f).Length);
        }
        string audit = Path.GetDirectoryName(paths.LegacyAuditFile)!;
        if (Directory.Exists(audit))
        {
            d.AuditFiles = [.. Directory.GetFiles(audit, "audit*.jsonl").Append(Path.Combine(audit, "audit.anchor")).Where(File.Exists)
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)];
        }
        return d;
    }

    /// <summary>The value of an earlier secret (node passwords, tokens), or null; read with this account's own key store.</summary>
    /// <param name="id">Secret id.</param>
    /// <returns>The value or null.</returns>
    public string? Secret(string id)
    {
        try
        {
            return Platform.SecretStores.ForCurrentOs(Paths.SecretsFolder).Read(id);
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Checks the earlier audit trail with its key (this account's key store), reading only.</summary>
    /// <returns>The result.</returns>
    public LegacyAuditCheck CheckAudit() => LegacyAudit.Check(Path.GetDirectoryName(Paths.LegacyAuditFile)!);
}

/// <summary>An earlier annotation file.</summary>
/// <param name="User">Its user folder.</param>
/// <param name="Sop">Its SOP folder: the SHA-256 of the UID, or (oldest versions) the UID made file-name safe.</param>
/// <param name="Leaf">The frame number or "calibration".</param>
/// <param name="Path">The file.</param>
public sealed record LegacyAnnotation(string User, string Sop, string Leaf, string Path)
{
    /// <summary>The SOP folder key the current store uses.</summary>
    public string Key => Sop.Length == 64 && Sop.All(char.IsAsciiHexDigitLower) ? Sop : Measure.AnnotationStore.FolderKey(Sop);
}

/// <summary>The earlier audit trail checked.</summary>
/// <param name="Ok">Every line is signed with the key, in order, and the anchor matches the end.</param>
/// <param name="Entries">Signed lines.</param>
/// <param name="LastSeq">The last line's number.</param>
/// <param name="LastMac">The last line's MAC (the chain's head), or 64 zeros.</param>
/// <param name="Problem">What is wrong, in plain words.</param>
/// <param name="KeyFound">The key could be read.</param>
public sealed record LegacyAuditCheck(bool Ok, long Entries, long LastSeq, string LastMac, string? Problem, bool KeyFound);

/// <summary>
/// Reads and checks the audit trail of earlier versions: JSON lines with "seq", "prev" and "mac" (HMAC-SHA256 with the
/// audit key of the line without its "mac"), rotated files audit.NNNNNNNNNNNN.jsonl, and audit.anchor holding the
/// last seq and mac with a tag. The key is read where those versions kept it (Windows DPAPI file, macOS keychain or
/// key file, Linux key file) and nothing is written.
/// </summary>
public static class LegacyAudit
{
    private const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";
    private const string RecoveredEvent = "audit.recovered";

    /// <summary>The earlier key of an audit folder, read only; null when there is none or it cannot be opened.</summary>
    /// <param name="auditFolder">The folder.</param>
    /// <returns>The key or null.</returns>
    public static byte[]? Key(string auditFolder)
    {
        try
        {
            string file = Path.Combine(auditFolder, "audit.key");
            if (File.Exists(file))
            {
                byte[] k = Convert.FromHexString(File.ReadAllText(file).Trim());
                return k.Length == 32 ? k : null;
            }
            string dpapi = Path.Combine(auditFolder, "audit.key.dpapi");
            if (OperatingSystem.IsWindows() && File.Exists(dpapi))
            {
                byte[] k = WindowsDataProtection.Unprotect(File.ReadAllBytes(dpapi));
                return k.Length == 32 ? k : null;
            }
            if (OperatingSystem.IsMacOS())
            {
                string account = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(auditFolder))));
                byte[]? k = MacKeychain.Find(account);
                return k is { Length: 32 } ? k : null;
            }
        }
        catch (Exception e) when (e is FormatException or CryptographicException or IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            // Reported as no key.
        }
        return null;
    }

    /// <summary>Checks the trail of an earlier audit folder.</summary>
    /// <param name="auditFolder">The folder.</param>
    /// <returns>The result.</returns>
    public static LegacyAuditCheck Check(string auditFolder)
    {
        string current = Path.Combine(auditFolder, "audit.jsonl");
        var files = Directory.Exists(auditFolder)
            ? Directory.GetFiles(auditFolder, "audit.*.jsonl")
                .Where(f => Path.GetFileName(f) is { Length: 24 } n && n.AsSpan(6, 12).IndexOfAnyExceptInRange('0', '9') < 0)
                .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList()
            : [];
        if (File.Exists(current))
        {
            files.Add(current);
        }
        if (files.Count == 0 || files.All(f => new FileInfo(f).Length == 0))
        {
            return new LegacyAuditCheck(true, 0, 0, Genesis, null, true);
        }
        byte[]? key = Key(auditFolder);
        if (key is null)
        {
            return new LegacyAuditCheck(false, 0, 0, Genesis, "the earlier audit key could not be read with this account", false);
        }
        try
        {
            return Walk(files, key, Path.Combine(auditFolder, "audit.anchor"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static LegacyAuditCheck Walk(List<string> files, byte[] key, string anchorPath)
    {
        string prev = Genesis;
        long seq = 0, n = 0;
        using var junk = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool inJunk = false;
        foreach (string file in files)
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (byte[] line in Lines(fs))
            {
                if (!Signed(line, key, out long s, out string p, out string mac, out string ev, out string tornSha))
                {
                    if (inJunk)
                    {
                        junk.AppendData("\n"u8);
                    }
                    inJunk = true;
                    junk.AppendData(line);
                    continue;
                }
                n++;
                if (inJunk)
                {
                    inJunk = false;
                    if (ev != RecoveredEvent || tornSha != Convert.ToHexStringLower(junk.GetHashAndReset()))
                    {
                        return new LegacyAuditCheck(false, n, seq, prev, "a line before entry " + n.ToString(CultureInfo.InvariantCulture) + " is not signed with the audit key", true);
                    }
                }
                if (s != seq + 1 || p != prev)
                {
                    return new LegacyAuditCheck(false, n, seq, prev, "entry " + n.ToString(CultureInfo.InvariantCulture) + " does not follow the one before it", true);
                }
                seq = s;
                prev = mac;
            }
        }
        if (inJunk)
        {
            return new LegacyAuditCheck(false, n, seq, prev, "the trail ends with an unsigned or torn line", true);
        }
        if (!File.Exists(anchorPath))
        {
            return new LegacyAuditCheck(false, n, seq, prev, "the anchor file is missing, so missing entries at the end cannot be ruled out", true);
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(anchorPath));
            JsonElement r = doc.RootElement;
            long aSeq = r.GetProperty("seq").GetInt64();
            string aMac = r.GetProperty("mac").GetString() ?? "";
            string tag = r.GetProperty("tag").GetString() ?? "";
            string expected = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("anchor:" + aSeq.ToString(CultureInfo.InvariantCulture) + ":" + aMac)));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(tag)))
            {
                return new LegacyAuditCheck(false, n, seq, prev, "the anchor file is not signed with the audit key", true);
            }
            if (aSeq > seq || (aSeq == seq && aMac != prev))
            {
                return new LegacyAuditCheck(false, n, seq, prev, "entries are missing from the end of the trail", true);
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return new LegacyAuditCheck(false, n, seq, prev, "the anchor file cannot be read", true);
        }
        return new LegacyAuditCheck(true, n, seq, prev, null, true);
    }

    private static bool Signed(byte[] line, byte[] key, out long seq, out string prev, out string mac, out string ev, out string tornSha)
    {
        seq = 0;
        prev = mac = ev = tornSha = "";
        const int suffix = 8 + 64 + 2; // ,"mac":"<64 hex>"}
        ReadOnlySpan<byte> l = line;
        if (l.Length <= suffix || !l[^suffix..].StartsWith(",\"mac\":\""u8) || l[^1] != (byte)'}' || l[^2] != (byte)'"')
        {
            return false;
        }
        ReadOnlySpan<byte> macHex = l.Slice(l.Length - suffix + 8, 64);
        byte[] body = [.. l[..^suffix], (byte)'}'];
        byte[] expected = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(HMACSHA256.HashData(key, body)));
        if (!CryptographicOperations.FixedTimeEquals(expected, macHex))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            JsonElement r = doc.RootElement;
            seq = r.GetProperty("seq").GetInt64();
            prev = r.GetProperty("prev").GetString() ?? "";
            ev = r.GetProperty("event").GetString() ?? "";
            if (r.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("tornSha256", out JsonElement t) && t.ValueKind == JsonValueKind.String)
            {
                tornSha = t.GetString() ?? "";
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
        mac = Encoding.ASCII.GetString(macHex);
        return true;
    }

    private static IEnumerable<byte[]> Lines(Stream s)
    {
        var line = new MemoryStream();
        var buf = new byte[64 * 1024];
        int read;
        while ((read = s.Read(buf, 0, buf.Length)) > 0)
        {
            int start = 0;
            for (int i = 0; i < read; i++)
            {
                if (buf[i] == (byte)'\n')
                {
                    line.Write(buf, start, i - start);
                    yield return line.ToArray();
                    line.SetLength(0);
                    start = i + 1;
                }
            }
            line.Write(buf, start, read - start);
        }
        if (line.Length > 0)
        {
            yield return line.ToArray();
        }
    }
}
