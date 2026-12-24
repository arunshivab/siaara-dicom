// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Core.Store;
using Siaara.Viewer.Web;

namespace Siaara.Viewer.Host;

/// <summary>
/// The agent's side of importing an earlier per-user data folder (B27-B29, D10). The folder's owner runs
/// <c>siaara-agent import</c>: only that account can open the folder's earlier keys (DPAPI, keychain), so it reads the
/// folder, checks it and sends each item here over the local socket. Only a SIAARA admin may import (D10). Nothing in
/// the earlier folder is changed. Instances go into the store byte for byte and are checked by hash; annotations are
/// written as they are (encrypted) and read back; settings give the user's own settings and add nodes the agent does
/// not have (never replacing one); the earlier audit trail is kept as an encrypted archive and linked into the chain
/// by its last hash. Instance bytes stay in memory only (no temp copies) and are cleared after use.
/// </summary>
internal sealed class AgentImport
{
    /// <summary>The largest instance sent over the socket (in memory while it is checked and stored).</summary>
    public const long MaxInstanceBytes = 1536L * 1024 * 1024;

    /// <summary>Data per chunk message (base64 of it stays under the 64 KiB message limit).</summary>
    public const int ChunkBytes = 45 * 1024;

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    private sealed class Session(SessionUser user, string folderRef)
    {
        public SessionUser User { get; } = user;
        public string FolderRef { get; } = folderRef;
        public string Stamp { get; } = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        public DateTime LastUse { get; set; } = DateTime.UtcNow;
        public byte[]? Buffer { get; set; }
        public long Filled { get; set; }
        public string ExpectedSha { get; set; } = "";
        public int Added { get; set; }
        public int SameDuplicates { get; set; }
        public int Problems { get; set; }
        public int Annotations { get; set; }
        public int Nodes { get; set; }
        public bool Settings { get; set; }
        public List<string> ArchiveFiles { get; } = [];
        public Lock Gate { get; } = new();
    }

    /// <summary>The import messages (all admin-only except import.status).</summary>
    public static bool Handles(string type) => type.StartsWith("import.", StringComparison.Ordinal);

    public static string FolderRef(string folder) => Core.Migration.LegacyData.FolderRef(folder);

    public async Task<JsonObject> HandleAsync(RunningViewer v, AgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(request);
        Sweep();
        ViewerRuntime rt = v.Runtime;
        JsonObject b = request.Body;
        if (request.Type == "import.status")
        {
            string folderRef = b["folderRef"]?.GetValue<string>() ?? "";
            bool done = rt.Settings.Current.Agent.Imports.Any(i => i.FolderRef == folderRef && i.UserId == request.Caller.UserId && i.Complete);
            JsonObject r = AgentProtocol.Ok("import.status");
            r["imported"] = done;
            return r;
        }
        if (request.Type == "import.begin")
        {
            string folderRef = b["folderRef"]?.GetValue<string>() ?? "";
            if (!folderRef.StartsWith("f:", StringComparison.Ordinal))
            {
                return AgentProtocol.Error("bad-request", "import.begin needs the folder reference.");
            }
            string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            _sessions[id] = new Session(SessionUser.From(request.Caller, request.Role), folderRef);
            rt.Audit.Append("migration.begin", AuditOutcome.Success, new Dictionary<string, string>
            {
                ["user"] = "os:" + request.Caller.UserName, ["folder"] = folderRef,
            });
            JsonObject r = AgentProtocol.Ok("import.begin");
            r["session"] = id;
            r["chunkBytes"] = ChunkBytes;
            r["maxInstanceBytes"] = MaxInstanceBytes;
            return r;
        }
        string sid = b["session"]?.GetValue<string>() ?? "";
        if (!_sessions.TryGetValue(sid, out Session? s) || s.User.UserId != request.Caller.UserId)
        {
            return AgentProtocol.Error("bad-request", "No such import (it may have been idle for more than 10 minutes).");
        }
        s.LastUse = DateTime.UtcNow;
        if (request.Type == "import.end")
        {
            using (CurrentUser.Use(s.User))
            {
                return End(rt, s, sid, b);
            }
        }
        JsonObject answer;
        using (CurrentUser.Use(s.User))
        {
            answer = request.Type switch
            {
                "import.settings" => ImportSettings(rt, s, b),
                "import.annotation" => ImportAnnotation(rt, s, b),
                "import.file.begin" => FileBegin(s, b),
                "import.file.chunk" => FileChunk(s, b),
                "import.file.end" => await FileEndAsync(rt, s, cancellationToken).ConfigureAwait(false),
                "import.archive" => Archive(rt, s, b),
                _ => AgentProtocol.Error("unknown-message", "Unknown message."),
            };
        }
        if (answer["ok"]?.GetValue<bool>() != true)
        {
            s.Problems++; // every refused item counts once, here (the sender counts only what never reached the agent)
        }
        return answer;
    }

    private void Sweep()
    {
        foreach ((string id, Session s) in _sessions)
        {
            if (DateTime.UtcNow - s.LastUse > Idle && _sessions.TryRemove(id, out Session? gone))
            {
                Clear(gone);
            }
        }
    }

    private static void Clear(Session s)
    {
        lock (s.Gate)
        {
            if (s.Buffer is not null)
            {
                CryptographicOperations.ZeroMemory(s.Buffer);
                s.Buffer = null;
            }
        }
    }

    private static byte[] Bytes(JsonObject b, string name) => Convert.FromBase64String(b[name]?.GetValue<string>() ?? "");

    private static JsonObject ImportSettings(ViewerRuntime rt, Session s, JsonObject b)
    {
        UserPrefs? old;
        try
        {
            old = JsonSerializer.Deserialize(Bytes(b, "settings"), SettingsJsonContext.Default.UserPrefs);
        }
        catch (JsonException e)
        {
            return AgentProtocol.Error("failed", "The earlier settings file cannot be read: " + e.Message);
        }
        if (old is null)
        {
            return AgentProtocol.Error("failed", "The earlier settings file is empty.");
        }
        // The user's own settings (theme, cine rates, presets, overlay templates...): this user's file only.
        SettingsStore mine = rt.SettingsFor(s.User);
        mine.Replace(PersonalSettings.Merge(mine.Machine?.Current ?? mine.Current, old));
        s.Settings = true;
        // Nodes the agent does not have yet are added; one with the same id is never replaced.
        NodeRegistry nodes = rt.Network.Nodes;
        JsonObject secrets = b["secrets"] as JsonObject ?? [];
        var added = new JsonArray();
        var skipped = new JsonArray();
        foreach (Core.Network.DimseNodeSetting n in old.Network.DimseNodes)
        {
            if (nodes.FindDimse(n.Id) is not null || nodes.FindWeb(n.Id) is not null)
            {
                skipped.Add(n.Id);
                continue;
            }
            nodes.Save(n, secrets[NodeRegistry.TlsSecret(n.Id)]?.GetValue<string>());
            added.Add(n.Id);
        }
        foreach (Core.Network.WebNodeSetting n in old.Network.WebNodes)
        {
            if (nodes.FindDimse(n.Id) is not null || nodes.FindWeb(n.Id) is not null)
            {
                skipped.Add(n.Id);
                continue;
            }
            nodes.Save(n, secrets[NodeRegistry.PasswordSecret(n.Id)]?.GetValue<string>(), secrets[NodeRegistry.TlsSecret(n.Id)]?.GetValue<string>());
            added.Add(n.Id);
        }
        s.Nodes += added.Count;
        JsonObject r = AgentProtocol.Ok("import.settings");
        r["nodesAdded"] = added;
        r["nodesKept"] = skipped;
        return r;
    }

    private static JsonObject ImportAnnotation(ViewerRuntime rt, Session s, JsonObject b)
    {
        string key = b["key"]?.GetValue<string>() ?? "";
        string leaf = b["leaf"]?.GetValue<string>() ?? "";
        bool ok;
        try
        {
            ok = rt.AnnotationsFor(s.User).ImportFile(key, leaf, Bytes(b, "data"));
        }
        catch (ArgumentException e)
        {
            return AgentProtocol.Error("bad-request", e.Message);
        }
        if (ok)
        {
            s.Annotations++;
        }
        else
        {
            s.Problems++;
        }
        JsonObject r = AgentProtocol.Ok("import.annotation");
        r["verified"] = ok;
        return r;
    }

    private static JsonObject FileBegin(Session s, JsonObject b)
    {
        long size = b["size"]?.GetValue<long>() ?? -1;
        if (size <= 0 || size > MaxInstanceBytes)
        {
            return AgentProtocol.Error("too-large", string.Create(CultureInfo.InvariantCulture,
                $"An instance of {size} bytes cannot be imported this way (at most {MaxInstanceBytes / (1024 * 1024)} MiB)."));
        }
        lock (s.Gate)
        {
            if (s.Buffer is not null)
            {
                CryptographicOperations.ZeroMemory(s.Buffer);
            }
            s.Buffer = GC.AllocateUninitializedArray<byte>((int)size);
            s.Filled = 0;
            s.ExpectedSha = b["sha256"]?.GetValue<string>() ?? "";
        }
        return AgentProtocol.Ok("import.file.begin");
    }

    private static JsonObject FileChunk(Session s, JsonObject b)
    {
        byte[] data = Bytes(b, "data");
        long offset = b["offset"]?.GetValue<long>() ?? -1;
        lock (s.Gate)
        {
            if (s.Buffer is null || offset != s.Filled || offset + data.Length > s.Buffer.Length)
            {
                CryptographicOperations.ZeroMemory(data);
                return AgentProtocol.Error("bad-request", "A chunk out of order.");
            }
            data.CopyTo(s.Buffer.AsSpan((int)offset));
            s.Filled += data.Length;
        }
        CryptographicOperations.ZeroMemory(data);
        return AgentProtocol.Ok("import.file.chunk");
    }

    private static async Task<JsonObject> FileEndAsync(ViewerRuntime rt, Session s, CancellationToken cancellationToken)
    {
        byte[] data;
        lock (s.Gate)
        {
            if (s.Buffer is null || s.Filled != s.Buffer.Length)
            {
                return AgentProtocol.Error("bad-request", "The instance did not arrive whole.");
            }
            data = s.Buffer;
            s.Buffer = null;
        }
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(data)) != s.ExpectedSha)
            {
                return AgentProtocol.Error("failed", "The instance arrived changed (its hash differs from the sender's).");
            }
            InstanceImport r;
            try
            {
                r = await rt.Store.ImportInstanceAsync(data, cancellationToken).ConfigureAwait(false);
            }
            catch (Core.Toolkit.TkException e)
            {
                return AgentProtocol.Error("failed", "Not imported (not a DICOM instance, or damaged): " + e.Message);
            }
            if (r.Verified)
            {
                if (r.Outcome == Core.Toolkit.TkAddOutcome.KeptExisting)
                {
                    s.SameDuplicates++;
                }
                else
                {
                    s.Added++;
                }
            }
            else
            {
                s.Problems++;
            }
            JsonObject o = AgentProtocol.Ok("import.file.end");
            o["verified"] = r.Verified;
            o["duplicate"] = r.Outcome == Core.Toolkit.TkAddOutcome.KeptExisting;
            if (r.Problem is not null)
            {
                o["problem"] = r.Problem;
            }
            return o;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    // B29: each file of the earlier trail is kept as it is, encrypted, under audit/archive/<user>-<stamp>/.
    private static JsonObject Archive(ViewerRuntime rt, Session s, JsonObject b)
    {
        string name = b["name"]?.GetValue<string>() ?? "";
        if (name.Length == 0 || name.Length > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') || name.StartsWith('.'))
        {
            return AgentProtocol.Error("bad-request", "Not an audit file name.");
        }
        byte[] data = Bytes(b, "data");
        string folder = s.User.FolderName + "-" + s.Stamp;
        string path = Path.Combine(Path.GetDirectoryName(rt.Paths.AuditFile)!, "archive", folder, name + ".enc");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string logical = folder + "/" + name;
        rt.Files.Write(path, "audit-archive", logical, data);
        byte[]? back = rt.Files.Read(path, "audit-archive", logical);
        bool ok = back is not null && back.AsSpan().SequenceEqual(data);
        if (ok)
        {
            s.ArchiveFiles.Add(logical);
        }
        else
        {
            s.Problems++;
        }
        JsonObject r = AgentProtocol.Ok("import.archive");
        r["verified"] = ok;
        r["sha256"] = Convert.ToHexStringLower(SHA256.HashData(data));
        return r;
    }

    private JsonObject End(ViewerRuntime rt, Session s, string sid, JsonObject b)
    {
        _sessions.TryRemove(sid, out _);
        Clear(s);
        JsonObject audit = b["audit"] as JsonObject ?? [];
        int problemsSent = b["problems"]?.GetValue<int>() ?? 0;
        if (s.ArchiveFiles.Count > 0)
        {
            // B29: the earlier chain's head, so the history reads as one checkable chain.
            rt.Audit.Append("migration.link", AuditOutcome.Success, new Dictionary<string, string>
            {
                ["archive"] = s.User.FolderName + "-" + s.Stamp,
                ["files"] = string.Join(',', s.ArchiveFiles.Select(f => f[(f.IndexOf('/', StringComparison.Ordinal) + 1)..])),
                ["entries"] = audit["entries"]?.ToString() ?? "0",
                ["lastSeq"] = audit["lastSeq"]?.ToString() ?? "0",
                ["lastMac"] = audit["lastMac"]?.GetValue<string>() ?? "",
                ["chainChecked"] = audit["ok"]?.GetValue<bool>() == true ? "yes" : "no",
                ["chainProblem"] = audit["problem"]?.GetValue<string>() ?? "",
            });
        }
        bool complete = s.Problems == 0 && problemsSent == 0;
        rt.Audit.Append("migration.import", complete ? AuditOutcome.Success : AuditOutcome.Failure, new Dictionary<string, string>
        {
            ["user"] = s.User.AuditName,
            ["folder"] = s.FolderRef,
            ["instancesAdded"] = s.Added.ToString(CultureInfo.InvariantCulture),
            ["instancesAlreadyThere"] = s.SameDuplicates.ToString(CultureInfo.InvariantCulture),
            ["annotations"] = s.Annotations.ToString(CultureInfo.InvariantCulture),
            ["nodesAdded"] = s.Nodes.ToString(CultureInfo.InvariantCulture),
            ["settings"] = s.Settings ? "yes" : "no",
            ["problems"] = (s.Problems + problemsSent).ToString(CultureInfo.InvariantCulture),
        });
        rt.Settings.Update(p =>
        {
            ImportRecord? r = p.Agent.Imports.FirstOrDefault(i => i.UserId == s.User.UserId && i.FolderRef == s.FolderRef);
            if (r is null)
            {
                r = new ImportRecord { UserId = s.User.UserId, FolderRef = s.FolderRef };
                p.Agent.Imports.Add(r);
            }
            r.At = DateTime.UtcNow;
            r.Complete = r.Complete || complete;
        });
        JsonObject o = AgentProtocol.Ok("import.end");
        o["complete"] = complete;
        o["instancesAdded"] = s.Added;
        o["instancesAlreadyThere"] = s.SameDuplicates;
        o["annotations"] = s.Annotations;
        o["nodesAdded"] = s.Nodes;
        o["problems"] = s.Problems + problemsSent;
        return o;
    }
}
