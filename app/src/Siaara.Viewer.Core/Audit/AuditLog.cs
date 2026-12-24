// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Platform;

namespace Siaara.Viewer.Core.Audit;

/// <summary>Values of the audit "outcome" field.</summary>
public static class AuditOutcome
{
    /// <summary>The action completed.</summary>
    public const string Success = "success";

    /// <summary>The action failed (the entry's "reason" field says why, in plain words).</summary>
    public const string Failure = "failure";

    /// <summary>The user stopped the action before it completed.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The action is about to start (written before a destructive action; its outcome follows).</summary>
    public const string Intent = "intent";
}

/// <summary>An entry that had to be written could not be: the action it belongs to must not run.</summary>
public sealed class AuditUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    public AuditUnavailableException()
        : base("The audit log could not be written.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Message.</param>
    public AuditUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Message.</param>
    /// <param name="inner">Cause.</param>
    public AuditUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Result of checking the audit trail.</summary>
/// <param name="IsIntact">Every line is signed with the audit key, links to the line before it, the numbers have no gap, every rotated file is closed and the anchor agrees with the end.</param>
/// <param name="Lines">Signed lines read (all files).</param>
/// <param name="FirstBadLine">1-based number of the first line that fails (counted over all files in order), or 0.</param>
/// <param name="Problem">What is wrong, in plain words, or null.</param>
/// <param name="Recovered">Torn records (a crash in the middle of a write) that a later "audit.recovered" entry accounts for.</param>
/// <param name="Files">Files read (rotated ones and the current one).</param>
/// <param name="PendingLockedSegments">Segments written while the key was locked and not yet signed into the chain (they are, once the key is back).</param>
public sealed record AuditVerification(bool IsIntact, int Lines, int FirstBadLine, string? Problem = null, int Recovered = 0, int Files = 0, int PendingLockedSegments = 0);

/// <summary>An entry as read back.</summary>
/// <param name="Seq">Sequence number.</param>
/// <param name="Event">Event name.</param>
/// <param name="Outcome">Outcome.</param>
/// <param name="Reason">Reason or empty.</param>
/// <param name="Data">Data fields.</param>
public sealed record AuditEntry(long Seq, string Event, string Outcome, string Reason, IReadOnlyDictionary<string, string> Data)
{
    /// <summary>Who: "os:&lt;user&gt;" for a session's line (B17), else the agent's account name.</summary>
    public string User { get; init; } = "";

    /// <summary>The role used, or empty for the agent's own lines.</summary>
    public string Role { get; init; } = "";
}

/// <summary>
/// Append-only audit trail. Each entry is a JSON line carrying "seq" (1, 2, 3, ...), "prev" (the "mac" of the entry
/// before it; 64 zeros for the first) and "mac": HMAC-SHA256, with the audit key, of the line without its "mac"
/// member, so without the key nobody can change, add or reorder an entry unnoticed. The key is kept under the install's
/// key-encryption key (<see cref="AuditKeys.UnderKeyRing"/>, M3 Step 1 B21) and the lines are stored as records of the
/// envelope format (B20, A3): one AES-256-GCM record per line, a closing record when a file is rotated. The newest
/// sequence number and mac are also kept in an encrypted, signed anchor file (audit.anchor), so cutting entries off the
/// end is detected. A crash in the middle of a write leaves an incomplete record; the next start keeps that file as a
/// rotated file and writes "audit.recovered" with the SHA-256 of the incomplete bytes, which the check accepts. Files
/// are rotated by size (audit.NNNNNNNNNNNN.rec, named after their last sequence number) and the chain continues across
/// files. Opening reads only the anchor and the current file (or the newest rotated one).
/// While the key ring is locked the audit key cannot be read: entries then go, unsigned, to a write-only segment
/// (audit.locked-*.rec, B22); when the key is back each segment's line count and SHA-256 are written into the chain as
/// "audit.locked-segment" and the segment is kept as *.joined.rec, which the check compares. Entries name the patient
/// by the store's patient key; no other dataset values are written, and folders are written as a keyed hash plus their
/// depth (<see cref="PathReference"/>). Logs of earlier versions (plain JSON lines) are handled by the migration.
/// </summary>
public sealed class AuditLog : IDisposable
{
    /// <summary>Event name of a security alert.</summary>
    public const string SecurityAlert = "security.alert";

    private const string RecoveredEvent = "audit.recovered";
    private const string LockedSegmentEvent = "audit.locked-segment";
    private const string Kind = "audit";
    private const string ChainName = "audit";
    private const string LockedName = "audit-locked";
    private const string AnchorKind = "audit-anchor";
    private const int MacSuffixLength = 8 + 64 + 2; // ,"mac":"<64 hex>"}
    private static readonly string s_genesis = new('0', 64);
    private static readonly byte[] s_macPrefix = Encoding.ASCII.GetBytes(",\"mac\":\"");
    private readonly Lock _gate = new();
    private readonly ProtectedFiles _files;
    private readonly IAuditKeySource _keys;
    private readonly string _folder;
    private byte[]? _key;
    private RecordWriter? _writer;
    private RecordWriter? _lockedWriter;
    private string _prevMac = s_genesis;
    private long _seq;
    private long _lockedSeq;
    private bool _disposed;
    private bool _unsettled;

    /// <summary>Opens (or creates) the log and continues its chain; with the key ring locked, starts a write-only segment.</summary>
    /// <param name="path">audit.rec (the current file).</param>
    /// <param name="keys">Key source (the agent uses <see cref="AuditKeys.UnderKeyRing"/>).</param>
    /// <param name="files">Encrypted file access.</param>
    /// <param name="maxFileBytes">Rotate when the file reaches this size (default 16 MB).</param>
    public AuditLog(string path, IAuditKeySource keys, ProtectedFiles files, long maxFileBytes = 16L * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(keys);
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _keys = keys;
        FilePath = Path.GetFullPath(path);
        MaxFileBytes = Math.Max(1024, maxFileBytes);
        _folder = Path.GetDirectoryName(FilePath) ?? ".";
        OwnerOnly.CreateDirectory(_folder);
        KeyProtection = AuditKeyProtection.KeyEncryptionKey;
        if (!TryLoadKey(out List<Note> notes))
        {
            OpenLockedSegment();
            return;
        }
        try
        {
            StartChain(notes);
        }
        catch
        {
            _writer?.Dispose();
            throw;
        }
    }

    /// <summary>The current log file.</summary>
    public string FilePath { get; }

    /// <summary>Size at which the file is rotated.</summary>
    public long MaxFileBytes { get; }

    /// <summary>How the key is protected on this computer.</summary>
    public AuditKeyProtection KeyProtection { get; private set; }

    /// <summary>User name recorded with each entry.</summary>
    public string User { get; init; } = Environment.UserName;

    /// <summary>True while entries go to a write-only segment because the key ring is locked.</summary>
    public bool IsLocked
    {
        get
        {
            lock (_gate)
            {
                return _key is null;
            }
        }
    }

    /// <summary>Sequence number of the newest entry of the chain (of the segment while locked).</summary>
    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _key is null ? _lockedSeq : _seq;
            }
        }
    }

    /// <summary>The anchor file next to a log file.</summary>
    /// <param name="logPath">audit.rec.</param>
    /// <returns>audit.anchor.</returns>
    public static string AnchorPath(string logPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(logPath)) ?? ".", "audit.anchor");

    /// <summary>
    /// Appends an entry. A failure to write (disk full, file gone) is logged in the app log and
    /// reported by the return value; it never throws, so an audit problem cannot take down an action
    /// that already happened. Use <see cref="AppendRequired"/> before an action that must not run unaudited.
    /// </summary>
    /// <param name="eventName">Event, e.g. "study.open".</param>
    /// <param name="outcome">An <see cref="AuditOutcome"/> value.</param>
    /// <param name="fields">Event data (no dataset values other than the patient key and UIDs).</param>
    /// <param name="reason">Why it failed (plain words, never dataset values), or null.</param>
    /// <returns>True when the entry is on disk.</returns>
    public bool Append(string eventName, string outcome, IReadOnlyDictionary<string, string>? fields = null, string? reason = null)
    {
        try
        {
            AppendRequired(eventName, outcome, fields, reason);
            return true;
        }
        catch (AuditUnavailableException e)
        {
            AppLog.Error("audit", "an audit entry could not be written (" + eventName + ")", e.InnerException ?? e);
            return false;
        }
    }

    /// <summary>Appends an entry or throws <see cref="AuditUnavailableException"/>: for the intent of a destructive action.</summary>
    /// <param name="eventName">Event.</param>
    /// <param name="outcome">An <see cref="AuditOutcome"/> value.</param>
    /// <param name="fields">Event data.</param>
    /// <param name="reason">Reason or null.</param>
    public void AppendRequired(string eventName, string outcome, IReadOnlyDictionary<string, string>? fields = null, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventName);
        ArgumentException.ThrowIfNullOrEmpty(outcome);
        lock (_gate)
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_key is null)
                {
                    WriteLocked(eventName, outcome, fields, reason);
                    return;
                }
                if (_unsettled)
                {
                    // An earlier write failed part-way: read the end of the file again first.
                    Reopen();
                }
                _unsettled = true;
                WriteEntry(eventName, outcome, fields, reason);
                if (_writer!.Length >= MaxFileBytes)
                {
                    Rotate();
                }
                _unsettled = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException
                or CryptographicException or InvalidDataException)
            {
                throw new AuditUnavailableException("The audit log could not be written.", e);
            }
        }
    }

    /// <summary>
    /// Called when the key ring was unlocked (vault or TPM back): loads the audit key, continues the chain and signs
    /// every write-only segment into it. False while the key is still locked.
    /// </summary>
    /// <returns>True when the log now writes to the signed chain.</returns>
    public bool TryUnlock()
    {
        lock (_gate)
        {
            if (_key is not null)
            {
                return true;
            }
            if (!TryLoadKey(out List<Note> notes))
            {
                return false;
            }
            _lockedWriter?.Close("lines=" + _lockedSeq.ToString(CultureInfo.InvariantCulture));
            _lockedWriter = null;
            StartChain(notes);
            return true;
        }
    }

    /// <summary>Writes a security alert ("security.alert", outcome failure) and a warning in the app log.</summary>
    /// <param name="kind">What happened, e.g. "launch-reused", "peer-refused".</param>
    /// <param name="fields">More data (never secrets or dataset values).</param>
    /// <returns>True when the entry is on disk.</returns>
    public bool Alert(string kind, IReadOnlyDictionary<string, string>? fields = null)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = kind };
        if (fields is not null)
        {
            foreach (KeyValuePair<string, string> kv in fields)
            {
                data[kv.Key] = kv.Value;
            }
        }
        AppLog.Warn("security", "security alert: " + kind);
        return Append(SecurityAlert, AuditOutcome.Failure, data, kind);
    }

    /// <summary>
    /// How a folder is written to the audit log (R-142): never the path itself, because folder names
    /// often hold patient names. The value is "p:" + the first 32 hex digits of HMAC-SHA256(audit
    /// key, "path:" + full path) + "/d" + the number of path components. With the key (the owner of
    /// the log) a suspected folder can be tested against an entry; without it nothing can be guessed.
    /// While the key is locked the hash cannot be made and only "p:locked/d" + depth is written.
    /// </summary>
    /// <param name="path">Folder or file.</param>
    /// <returns>The reference.</returns>
    public string PathReference(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = path;
        }
        int depth = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
        byte[]? key;
        lock (_gate)
        {
            key = _key;
        }
        if (key is null)
        {
            return "p:locked/d" + depth.ToString(CultureInfo.InvariantCulture);
        }
        string mac = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("path:" + full)));
        return "p:" + mac[..32] + "/d" + depth.ToString(CultureInfo.InvariantCulture);
    }

    // ---- writing --------------------------------------------------------------------------------

    private readonly record struct Note(string Event, string Outcome, Dictionary<string, string> Data, string? Reason);

    private static byte[] Body(long seq, string user, string eventName, string outcome, IReadOnlyDictionary<string, string>? fields, string? reason, string? prev, bool locked)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", seq);
            w.WriteString("ts", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("event", eventName);
            // B17: a session's lines name its OS user ("os:<name>") and the role used; the agent's own work keeps the account name.
            Agent.SessionUser? who = Agent.CurrentUser.Value;
            w.WriteString("user", who?.AuditName ?? user);
            if (who is not null)
            {
                w.WriteString("role", Agent.RoleGroups.Name(who.Role));
            }
            w.WriteString("outcome", outcome);
            if (!string.IsNullOrEmpty(reason))
            {
                w.WriteString("reason", reason);
            }
            w.WriteStartObject("data");
            if (fields is not null)
            {
                foreach (KeyValuePair<string, string> kv in fields.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    w.WriteString(kv.Key, kv.Value);
                }
            }
            w.WriteEndObject();
            if (prev is not null)
            {
                w.WriteString("prev", prev);
            }
            if (locked)
            {
                w.WriteBoolean("locked", true);
            }
            w.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private void WriteEntry(string eventName, string outcome, IReadOnlyDictionary<string, string>? fields, string? reason)
    {
        byte[] body = Body(_seq + 1, User, eventName, outcome, fields, reason, _prevMac, locked: false);
        string mac = Convert.ToHexStringLower(HMACSHA256.HashData(_key!, body));
        // body is {...}: the line is the same object with "mac" as its last member.
        string line = Encoding.UTF8.GetString(body, 0, body.Length - 1) + ",\"mac\":\"" + mac + "\"}";
        _writer!.WriteLine(line);
        _prevMac = mac;
        _seq++;
        WriteAnchor();
    }

    private void WriteLocked(string eventName, string outcome, IReadOnlyDictionary<string, string>? fields, string? reason)
    {
        byte[] body = Body(_lockedSeq + 1, User, eventName, outcome, fields, reason, null, locked: true);
        _lockedWriter!.WriteLine(Encoding.UTF8.GetString(body));
        _lockedSeq++;
    }

    private void WriteAnchor()
    {
        string seq = _seq.ToString(CultureInfo.InvariantCulture);
        string tag = AnchorTag(_key!, seq, _prevMac);
        _files.Write(AnchorPath(FilePath), AnchorKind, AnchorKind, Encoding.ASCII.GetBytes("{\"seq\":" + seq + ",\"mac\":\"" + _prevMac + "\",\"tag\":\"" + tag + "\"}"));
    }

    private static string AnchorTag(byte[] key, string seq, string mac) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("anchor:" + seq + ":" + mac)));

    private void Reopen()
    {
        _writer?.Dispose();
        _writer = null;
        _seq = 0;
        _prevMac = s_genesis;
        StartChain([]);
    }

    private string RotatedName(long seq)
    {
        string name = "audit." + seq.ToString("D12", CultureInfo.InvariantCulture) + ".rec";
        for (int n = 1; File.Exists(Path.Combine(_folder, name)); n++)
        {
            name = "audit." + seq.ToString("D12", CultureInfo.InvariantCulture) + ".t" + n.ToString(CultureInfo.InvariantCulture) + ".rec";
        }
        return name;
    }

    private void Rotate()
    {
        string name = RotatedName(_seq);
        _writer!.Close(ClosingSummary(_seq, _prevMac));
        File.Move(FilePath, Path.Combine(_folder, name), overwrite: false);
        _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
        WriteEntry("audit.rotated", AuditOutcome.Success, new Dictionary<string, string> { ["previous"] = name }, null);
    }

    private static string ClosingSummary(long seq, string mac) => "seq=" + seq.ToString(CultureInfo.InvariantCulture) + " mac=" + mac;

    // ---- opening --------------------------------------------------------------------------------

    private bool TryLoadKey(out List<Note> notes)
    {
        notes = [];
        AuditKey? key;
        try
        {
            key = _keys.Load(_folder, create: true);
        }
        catch (KeyLockedException)
        {
            return false;
        }
        _key = key!.Key.ToArray();
        KeyProtection = key.Protection;
        if (key.Created && (File.Exists(FilePath) || RotatedFiles(_folder).Count > 0))
        {
            // Entries exist but their key is gone: they cannot be checked any more. Keep them aside.
            SetAside("unverifiable", notes, "the audit key was missing; a new key was made");
        }
        return true;
    }

    private void OpenLockedSegment()
    {
        string name = "audit.locked-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-"
            + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".rec";
        _lockedWriter = RecordWriter.Create(_files.Ring, Path.Combine(_folder, name), Kind, LockedName);
        _lockedSeq = 0;
        AppLog.Warn("audit", "the key-encryption key is locked: audit entries go to a write-only segment until it is back");
    }

    private void StartChain(List<Note> notes)
    {
        Resume(notes);
        foreach (Note n in notes)
        {
            WriteEntry(n.Event, n.Outcome, n.Data, n.Reason);
        }
        JoinLockedSegments();
    }

    private void JoinLockedSegments()
    {
        foreach (string f in Directory.GetFiles(_folder, "audit.locked-*.rec").Where(f => !f.EndsWith(".joined.rec", StringComparison.Ordinal)
            && !f.EndsWith(".unjoinable.rec", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal))
        {
            if (_lockedWriter is not null && string.Equals(f, _lockedWriter.FilePath, StringComparison.Ordinal))
            {
                continue;
            }
            string file = Path.GetFileName(f);
            RecordFileContent c;
            try
            {
                c = RecordReader.Read(_files.Ring, f, Kind, LockedName);
            }
            catch (CryptographicException e)
            {
                string unjoinable = f[..^4] + ".unjoinable.rec";
                File.Move(f, unjoinable);
                WriteEntry(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string> { ["kind"] = "audit-locked-segment-damaged", ["file"] = Path.GetFileName(unjoinable) },
                    "a segment written while the key was locked cannot be opened (" + e.Message + ")");
                continue;
            }
            string joined = f[..^4] + ".joined.rec";
            WriteEntry(LockedSegmentEvent, c.End is RecordFileEnd.Damaged ? AuditOutcome.Failure : AuditOutcome.Success, new Dictionary<string, string>
            {
                ["file"] = Path.GetFileName(joined),
                ["lines"] = c.Lines.Count.ToString(CultureInfo.InvariantCulture),
                ["sha256"] = SegmentSha(c.Lines),
                ["end"] = c.End.ToString(),
            }, c.Problem);
            File.Move(f, joined);
            AppLog.Info("audit", "a segment written while the key was locked was signed into the audit chain (" + file + ")");
        }
    }

    private static string SegmentSha(IReadOnlyList<string> lines) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));

    private void SetAside(string what, List<Note> notes, string? reason)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var files = new List<string>(RotatedFiles(_folder));
        if (File.Exists(FilePath))
        {
            files.Add(FilePath);
        }
        foreach (string f in files)
        {
            string aside = Path.Combine(_folder, "audit." + what + "-" + stamp + "-" + Path.GetFileNameWithoutExtension(f) + ".rec.old");
            string sha;
            using (FileStream fs = File.OpenRead(f))
            {
                sha = Convert.ToHexStringLower(SHA256.HashData(fs));
            }
            File.Move(f, aside);
            notes.Add(new Note(SecurityAlert, AuditOutcome.Failure,
                new Dictionary<string, string> { ["kind"] = "audit-" + what, ["file"] = Path.GetFileName(aside), ["sha256"] = sha }, reason));
        }
        File.Delete(AnchorPath(FilePath));
    }

    // Reads the anchor and the end of the trail; keeps a torn or damaged current file as a rotated one; records what does not add up.
    private void Resume(List<Note> notes)
    {
        (long anchorSeq, string anchorMac, bool anchorOk, bool anchorPresent) = ReadAnchor(_files.Ring, FilePath, _key!);
        _ = anchorMac;
        if (File.Exists(FilePath) && new FileInfo(FilePath).Length == 0)
        {
            File.Delete(FilePath); // a crash while the file was being created: nothing was in it
        }
        if (File.Exists(FilePath))
        {
            RecordFileContent? c;
            string? unreadable = null;
            try
            {
                c = RecordReader.Read(_files.Ring, FilePath, Kind, ChainName);
            }
            catch (CryptographicException e)
            {
                c = null;
                unreadable = e.Message;
            }
            if (c is null)
            {
                string aside = Path.Combine(_folder, "audit.damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + ".rec.old");
                File.Move(FilePath, aside);
                notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string> { ["kind"] = "audit-damaged", ["file"] = Path.GetFileName(aside) },
                    "the current audit file cannot be opened (" + unreadable + ")"));
                ContinueAfterLoss(anchorSeq, anchorOk);
                return;
            }
            (long seq, string mac, int unsigned) = LastSigned(c.Lines, _key!);
            _seq = seq;
            _prevMac = mac;
            if (unsigned > 0 || c.End == RecordFileEnd.Damaged)
            {
                string name = RotatedName(seq);
                File.Move(FilePath, Path.Combine(_folder, name));
                _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
                if (anchorOk && anchorSeq > _seq)
                {
                    _seq = anchorSeq;
                }
                notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string>
                {
                    ["kind"] = "audit-damaged",
                    ["file"] = name,
                    ["anchorSeq"] = anchorSeq.ToString(CultureInfo.InvariantCulture),
                    ["lastSignedSeq"] = seq.ToString(CultureInfo.InvariantCulture),
                }, "audit entries were damaged after they were written (" + (c.Problem ?? "an entry is not signed with the audit key") + ")"));
                return;
            }
            if (c.End == RecordFileEnd.IncompleteLastRecord)
            {
                byte[] all = File.ReadAllBytes(FilePath);
                byte[] torn = all.AsSpan((int)c.GoodBytes).ToArray();
                string name = RotatedName(seq);
                File.Move(FilePath, Path.Combine(_folder, name));
                _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
                bool afterAnchor = !(anchorOk && anchorSeq > seq);
                if (!afterAnchor)
                {
                    // The anchor knows a newer entry than the last complete one: entries were lost or damaged.
                    _seq = anchorSeq;
                }
                notes.Add(new Note(afterAnchor ? RecoveredEvent : SecurityAlert, afterAnchor ? AuditOutcome.Success : AuditOutcome.Failure,
                    new Dictionary<string, string>
                    {
                        ["kind"] = afterAnchor ? "torn-write" : "audit-damaged",
                        ["file"] = name,
                        ["tornBytes"] = torn.Length.ToString(CultureInfo.InvariantCulture),
                        ["tornSha256"] = Convert.ToHexStringLower(SHA256.HashData(torn)),
                        ["anchorSeq"] = anchorSeq.ToString(CultureInfo.InvariantCulture),
                        ["lastSignedSeq"] = seq.ToString(CultureInfo.InvariantCulture),
                    }, afterAnchor ? null : "signed audit entries were damaged after they were written"));
                return;
            }
            if (c.End == RecordFileEnd.Closed)
            {
                // A crash between closing and renaming at rotation: finish the rotation.
                File.Move(FilePath, Path.Combine(_folder, RotatedName(seq)));
                _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
            }
            else
            {
                _writer = RecordWriter.Append(_files.Ring, FilePath, Kind, ChainName);
            }
        }
        else
        {
            IReadOnlyList<string> rotated = RotatedFiles(_folder);
            if (rotated.Count == 0)
            {
                _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
                if (anchorPresent && anchorOk && anchorSeq > 0)
                {
                    _seq = anchorSeq;
                    _prevMac = s_genesis;
                    notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, Gap("audit-truncated", anchorSeq, 0), "audit entries are missing from the end of the log"));
                }
                else if (anchorPresent && !anchorOk)
                {
                    notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string> { ["kind"] = "audit-anchor-invalid" }, "the audit anchor is not signed with the audit key"));
                }
                return;
            }
            // Nothing current: the chain continues from the newest rotated file (a crash right after a rename).
            try
            {
                RecordFileContent last = RecordReader.Read(_files.Ring, rotated[^1], Kind, ChainName);
                (_seq, _prevMac, _) = LastSigned(last.Lines, _key!);
            }
            catch (CryptographicException)
            {
                // Reported by the full check; the anchor below still catches a gap.
            }
            _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
        }
        if (!anchorPresent)
        {
            if (_seq > 0)
            {
                notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string> { ["kind"] = "audit-anchor-missing" }, "the audit anchor file is missing"));
            }
        }
        else if (!anchorOk)
        {
            notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, new Dictionary<string, string> { ["kind"] = "audit-anchor-invalid" }, "the audit anchor is not signed with the audit key"));
        }
        else if (anchorSeq > _seq)
        {
            notes.Add(new Note(SecurityAlert, AuditOutcome.Failure, Gap("audit-truncated", anchorSeq, _seq), "audit entries are missing from the end of the log"));
            _seq = anchorSeq;
        }
    }

    private void ContinueAfterLoss(long anchorSeq, bool anchorOk)
    {
        IReadOnlyList<string> rotated = RotatedFiles(_folder);
        if (rotated.Count > 0)
        {
            try
            {
                (_seq, _prevMac, _) = LastSigned(RecordReader.Read(_files.Ring, rotated[^1], Kind, ChainName).Lines, _key!);
            }
            catch (CryptographicException)
            {
                // The full check reports it.
            }
        }
        if (anchorOk && anchorSeq > _seq)
        {
            _seq = anchorSeq;
        }
        _writer = RecordWriter.Create(_files.Ring, FilePath, Kind, ChainName);
    }

    private static Dictionary<string, string> Gap(string kind, long anchorSeq, long fileSeq) => new()
    {
        ["kind"] = kind,
        ["anchorSeq"] = anchorSeq.ToString(CultureInfo.InvariantCulture),
        ["lastSignedSeq"] = fileSeq.ToString(CultureInfo.InvariantCulture),
    };

    // The last signed line's sequence number and mac, and how many lines are not signed with the key.
    private static (long Seq, string Mac, int Unsigned) LastSigned(IReadOnlyList<string> lines, byte[] key)
    {
        long seq = 0;
        string mac = s_genesis;
        int unsigned = 0;
        foreach (string l in lines)
        {
            if (TryReadSigned(Encoding.UTF8.GetBytes(l), key, out long s, out _, out string m, out _, out _, out _))
            {
                seq = s;
                mac = m;
            }
            else
            {
                unsigned++;
            }
        }
        return (seq, mac, unsigned);
    }

    private static (long Seq, string Mac, bool Ok, bool Present) ReadAnchor(KeyRing ring, string logPath, byte[] key)
    {
        string path = AnchorPath(logPath);
        if (!File.Exists(path))
        {
            return (0, s_genesis, false, false);
        }
        try
        {
            byte[] content = Envelope.OpenWhole(ring, AnchorKind, AnchorKind, File.ReadAllBytes(path));
            using var doc = JsonDocument.Parse(content);
            JsonElement r = doc.RootElement;
            if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long seq)
                && r.TryGetProperty("mac", out JsonElement m) && m.ValueKind == JsonValueKind.String
                && r.TryGetProperty("tag", out JsonElement t) && t.ValueKind == JsonValueKind.String)
            {
                string mac = m.GetString() ?? "";
                bool ok = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(AnchorTag(key, seq.ToString(CultureInfo.InvariantCulture), mac)),
                    Encoding.ASCII.GetBytes(t.GetString() ?? ""));
                return (seq, mac, ok, true);
            }
        }
        catch (Exception e) when (e is JsonException or IOException or CryptographicException)
        {
            // Reported as an invalid anchor.
        }
        return (0, s_genesis, false, true);
    }

    // ---- checking -------------------------------------------------------------------------------

    private static bool SplitMac(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> bodyWithoutBrace, out ReadOnlySpan<byte> mac)
    {
        bodyWithoutBrace = default;
        mac = default;
        if (line.Length <= MacSuffixLength + 1 || line[0] != (byte)'{' || line[^1] != (byte)'}' || line[^2] != (byte)'"')
        {
            return false;
        }
        ReadOnlySpan<byte> suffix = line[^MacSuffixLength..];
        if (!suffix.StartsWith(s_macPrefix))
        {
            return false;
        }
        mac = suffix.Slice(s_macPrefix.Length, 64);
        bodyWithoutBrace = line[..^MacSuffixLength];
        return true;
    }

    // A line signed with the key: its numbers and names. False for anything else.
    private static bool TryReadSigned(ReadOnlySpan<byte> line, byte[] key, out long seq, out string prev, out string mac, out string eventName, out string tornSha, out string tornFile)
    {
        seq = 0;
        prev = mac = eventName = tornSha = tornFile = "";
        if (!SplitMac(line, out ReadOnlySpan<byte> head, out ReadOnlySpan<byte> macHex))
        {
            return false;
        }
        var body = new byte[head.Length + 1];
        head.CopyTo(body);
        body[^1] = (byte)'}';
        Span<byte> expected = stackalloc byte[64];
        Encoding.ASCII.GetBytes(Convert.ToHexStringLower(HMACSHA256.HashData(key, body)), expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, macHex))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            JsonElement r = doc.RootElement;
            if (!r.TryGetProperty("seq", out JsonElement s) || !s.TryGetInt64(out seq)
                || !r.TryGetProperty("prev", out JsonElement p) || p.ValueKind != JsonValueKind.String
                || !r.TryGetProperty("event", out JsonElement e) || e.ValueKind != JsonValueKind.String)
            {
                return false;
            }
            prev = p.GetString() ?? "";
            eventName = e.GetString() ?? "";
            if (r.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.Object)
            {
                if (d.TryGetProperty("tornSha256", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                {
                    tornSha = t.GetString() ?? "";
                }
                if (d.TryGetProperty("file", out JsonElement f) && f.ValueKind == JsonValueKind.String)
                {
                    tornFile = f.GetString() ?? "";
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        mac = Encoding.ASCII.GetString(macHex);
        return true;
    }

    /// <summary>Rotated files of a log folder, oldest first.</summary>
    /// <param name="folder">Folder.</param>
    /// <returns>Paths.</returns>
    public static IReadOnlyList<string> RotatedFiles(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }
        return [.. Directory.GetFiles(folder, "audit.*.rec")
            .Where(f => Path.GetFileName(f) is string n && n.Length >= 22 && n.AsSpan(6, 12).IndexOfAnyExceptInRange('0', '9') < 0
                && (n.Length == 22 || (n[18..].StartsWith(".t", StringComparison.Ordinal) && n.EndsWith(".rec", StringComparison.Ordinal))))
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)];
    }

    /// <summary>
    /// Checks the whole trail of a log: rotated files (each closed, its closing record matching its last entry), the
    /// current file, the anchor, and the segments written while the key was locked. Reads only; changes nothing.
    /// </summary>
    /// <param name="path">audit.rec.</param>
    /// <param name="keys">Key source.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <returns>The result.</returns>
    public static AuditVerification Verify(string path, IAuditKeySource keys, ProtectedFiles files)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(files);
        string full = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(full) ?? ".";
        var trail = new List<string>(RotatedFiles(folder));
        if (File.Exists(full))
        {
            trail.Add(full);
        }
        int pending = Directory.Exists(folder) ? Directory.GetFiles(folder, "audit.locked-*.rec")
            .Count(f => !f.EndsWith(".joined.rec", StringComparison.Ordinal) && !f.EndsWith(".unjoinable.rec", StringComparison.Ordinal)) : 0;
        if (trail.Count == 0 && !File.Exists(AnchorPath(full)))
        {
            return new AuditVerification(true, 0, 0, null, 0, 0, pending);
        }
        AuditKey? key;
        try
        {
            key = keys.Load(folder, create: false);
        }
        catch (Exception e) when (e is CryptographicException or KeyLockedException)
        {
            key = null;
        }
        if (key is null)
        {
            return new AuditVerification(false, 0, 1, "the audit key is missing or unreadable", 0, trail.Count, pending);
        }
        byte[] keyBytes = key.Key.ToArray();
        string prev = s_genesis;
        long seq = 0;
        int n = 0, recovered = 0;
        string? tornName = null, tornHash = null;
        var segments = new List<(string File, string Lines, string Sha)>();
        AuditVerification Fail(int bad, string problem) => new(false, n, bad, problem, recovered, trail.Count, pending);
        for (int i = 0; i < trail.Count; i++)
        {
            string file = trail[i];
            bool current = i == trail.Count - 1 && string.Equals(file, full, StringComparison.Ordinal);
            RecordFileContent c;
            try
            {
                c = RecordReader.Read(files.Ring, file, Kind, ChainName);
            }
            catch (Exception e) when (e is CryptographicException or KeyLockedException)
            {
                return Fail(n + 1, "an audit file cannot be opened (" + e.Message + ")");
            }
            foreach (string line in c.Lines)
            {
                if (!TryReadSigned(Encoding.UTF8.GetBytes(line), keyBytes, out long s, out string p, out string mac, out string ev, out string tornSha, out string tornFile))
                {
                    return Fail(n + 1, "a line is not signed with the audit key (changed, or written by something else)");
                }
                n++;
                if (tornName is not null)
                {
                    if (ev != RecoveredEvent || !string.Equals(tornSha, tornHash, StringComparison.Ordinal) || !string.Equals(tornFile, tornName, StringComparison.Ordinal))
                    {
                        return Fail(n, "an audit file ends with an incomplete record that no \"audit.recovered\" entry accounts for");
                    }
                    recovered++;
                    tornName = null;
                }
                if (s != seq + 1)
                {
                    return Fail(n, s > seq + 1 ? "entries are missing before this line" : "the sequence numbers go backwards");
                }
                if (!string.Equals(p, prev, StringComparison.Ordinal))
                {
                    return Fail(n, "this line does not follow the line before it");
                }
                if (ev == LockedSegmentEvent)
                {
                    using var doc = JsonDocument.Parse(line);
                    JsonElement d = doc.RootElement.GetProperty("data");
                    segments.Add((d.GetProperty("file").GetString() ?? "", d.GetProperty("lines").GetString() ?? "", d.GetProperty("sha256").GetString() ?? ""));
                }
                seq = s;
                prev = mac;
            }
            switch (c.End)
            {
                case RecordFileEnd.Damaged:
                    return Fail(n + 1, "audit entries were damaged (" + c.Problem + ")");
                case RecordFileEnd.Closed when !string.Equals(c.Summary, ClosingSummary(seq, prev), StringComparison.Ordinal):
                    return Fail(n + 1, "a rotated audit file's closing record does not match its last entry");
                case RecordFileEnd.Open when !current:
                    return Fail(n + 1, "entries are missing from the end of a rotated audit file (its closing record is missing)");
                case RecordFileEnd.IncompleteLastRecord when current:
                    return Fail(n + 1, "the log ends with an incomplete record");
                case RecordFileEnd.IncompleteLastRecord:
                    byte[] all = File.ReadAllBytes(file);
                    tornName = Path.GetFileName(file);
                    tornHash = Convert.ToHexStringLower(SHA256.HashData(all.AsSpan((int)c.GoodBytes)));
                    break;
                default:
                    break;
            }
        }
        if (tornName is not null)
        {
            return Fail(n + 1, "an audit file ends with an incomplete record that no \"audit.recovered\" entry accounts for");
        }
        (long anchorSeq, string anchorMac, bool anchorOk, bool anchorPresent) = ReadAnchor(files.Ring, full, keyBytes);
        if (!anchorPresent)
        {
            return Fail(n + 1, "the anchor file is missing, so missing entries at the end cannot be ruled out");
        }
        if (!anchorOk)
        {
            return Fail(n + 1, "the anchor file is not signed with the audit key");
        }
        if (anchorSeq > seq)
        {
            return Fail(n + 1, "entries are missing from the end of the log (the anchor is ahead of the last line)");
        }
        if (anchorSeq == seq && !string.Equals(anchorMac, prev, StringComparison.Ordinal))
        {
            return Fail(n, "the last line is not the one the anchor recorded");
        }
        foreach ((string segFile, string lines, string sha) in segments)
        {
            string segPath = Path.Combine(folder, segFile);
            if (!File.Exists(segPath))
            {
                return Fail(n, "a segment written while the key was locked is missing (" + segFile + ")");
            }
            try
            {
                RecordFileContent sc = RecordReader.Read(files.Ring, segPath, Kind, LockedName);
                if (sc.Lines.Count.ToString(CultureInfo.InvariantCulture) != lines || SegmentSha(sc.Lines) != sha)
                {
                    return Fail(n, "a segment written while the key was locked was changed after it was signed into the chain (" + segFile + ")");
                }
            }
            catch (Exception e) when (e is CryptographicException or KeyLockedException)
            {
                return Fail(n, "a segment written while the key was locked cannot be opened (" + segFile + ")");
            }
        }
        return new AuditVerification(true, n, 0, null, recovered, trail.Count, pending);
    }

    /// <summary>Event names of the trail in order, over rotated files and the current file (tests and the about page).</summary>
    /// <param name="path">audit.rec.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <returns>Event names.</returns>
    public static IReadOnlyList<string> ReadEvents(string path, ProtectedFiles files) => [.. ReadEntries(path, files).Select(e => e.Event)];

    /// <summary>The entries of the signed trail in order (no signature check; see <see cref="Verify"/>). Files that cannot be opened are skipped.</summary>
    /// <param name="path">audit.rec.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <returns>Entries.</returns>
    public static IReadOnlyList<AuditEntry> ReadEntries(string path, ProtectedFiles files) => ReadFiles(path, files, ChainName, locked: false);

    /// <summary>The entries written while the key was locked (write-only segments, signed into the chain later), in order.</summary>
    /// <param name="path">audit.rec.</param>
    /// <param name="files">Encrypted file access.</param>
    /// <returns>Entries.</returns>
    public static IReadOnlyList<AuditEntry> ReadLockedEntries(string path, ProtectedFiles files) => ReadFiles(path, files, LockedName, locked: true);

    private static List<AuditEntry> ReadFiles(string path, ProtectedFiles files, string name, bool locked)
    {
        ArgumentNullException.ThrowIfNull(files);
        string full = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(full) ?? ".";
        var list = new List<string>();
        if (locked)
        {
            if (Directory.Exists(folder))
            {
                list.AddRange(Directory.GetFiles(folder, "audit.locked-*.rec").OrderBy(f => f, StringComparer.Ordinal));
            }
        }
        else
        {
            list.AddRange(RotatedFiles(folder));
            if (File.Exists(full))
            {
                list.Add(full);
            }
        }
        var entries = new List<AuditEntry>();
        foreach (string file in list)
        {
            RecordFileContent c;
            try
            {
                c = RecordReader.Read(files.Ring, file, Kind, name);
            }
            catch (Exception e) when (e is CryptographicException or KeyLockedException)
            {
                continue;
            }
            foreach (string line in c.Lines)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    JsonElement r = doc.RootElement;
                    var data = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (r.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty p in d.EnumerateObject())
                        {
                            data[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
                        }
                    }
                    entries.Add(new AuditEntry(r.TryGetProperty("seq", out JsonElement s) && s.TryGetInt64(out long seq) ? seq : 0,
                        Text(r, "event"), Text(r, "outcome"), Text(r, "reason"), data) { User = Text(r, "user"), Role = Text(r, "role") });
                }
                catch (JsonException)
                {
                    // Not an entry.
                }
            }
        }
        return entries;
    }

    private static string Text(JsonElement r, string name) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _writer?.Dispose();
            _lockedWriter?.Dispose();
            if (_key is not null)
            {
                CryptographicOperations.ZeroMemory(_key);
            }
        }
    }
}
