// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Migration;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host;

/// <summary>
/// <c>siaara-agent import [--from FOLDER] [--yes]</c> (B27-B29, D10): run by the owner of an earlier per-user data
/// folder, who is a SIAARA admin. Shows what is there, asks, then sends each item to the agent, which copies and checks
/// it. The earlier folder is only read; the user deletes it when satisfied.
/// </summary>
internal static class ImportCommand
{
    public static async Task<int> RunAsync(string? from, bool yes, string endpoint, TextReader input, TextWriter output)
    {
        LegacyData d = LegacyData.Find(from);
        if (!d.Any)
        {
            await output.WriteLineAsync("Nothing to import in " + d.Paths.BaseFolder + ".").ConfigureAwait(false);
            return 0;
        }
        LegacyAuditCheck audit = d.CheckAudit();
        await output.WriteLineAsync("Earlier SIAARA data in " + d.Paths.BaseFolder + ":").ConfigureAwait(false);
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"  images: {d.InstanceFiles.Count} files, {d.InstanceBytes / (1024.0 * 1024):F1} MiB")).ConfigureAwait(false);
        await output.WriteLineAsync("  annotations: " + d.Annotations.Count.ToString(CultureInfo.InvariantCulture) + " files").ConfigureAwait(false);
        await output.WriteLineAsync("  settings: " + (d.SettingsFile is null ? "none" : "yes (your own settings; nodes the agent does not have are added)")).ConfigureAwait(false);
        await output.WriteLineAsync("  audit trail: " + (d.AuditFiles.Count == 0 ? "none"
            : audit.Ok ? audit.Entries.ToString(CultureInfo.InvariantCulture) + " entries, checked: intact"
            : "NOT intact (" + audit.Problem + "); it is kept as it is and the link line says so")).ConfigureAwait(false);
        await output.WriteLineAsync("  (images the earlier version only referenced where they were, outside its folder, are not included: import those with the viewer's Import)").ConfigureAwait(false);
        await output.WriteLineAsync("Nothing in that folder is changed. Images are copied and checked byte for byte; delete the folder yourself when satisfied.").ConfigureAwait(false);
        if (!yes)
        {
            await output.WriteAsync("Import it into the SIAARA agent now? [y/N] ").ConfigureAwait(false);
            string? a = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
            if (a is not ("y" or "Y" or "yes"))
            {
                await output.WriteLineAsync("Not imported.").ConfigureAwait(false);
                return 0;
            }
        }
        AgentIpcClient c;
        try
        {
            c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            await output.WriteLineAsync(AgentIpcClient.NotAllowedMessage).ConfigureAwait(false);
            return 6;
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            await output.WriteLineAsync("The SIAARA agent is not running.").ConfigureAwait(false);
            return 5;
        }
        await using (c.ConfigureAwait(false))
        {
            return await SendAsync(c, d, audit, output).ConfigureAwait(false);
        }
    }

    private static async Task<int> SendAsync(AgentIpcClient c, LegacyData d, LegacyAuditCheck audit, TextWriter output)
    {
        JsonObject? begin = await c.SendAsync(new JsonObject { ["type"] = "import.begin", ["folderRef"] = AgentImport.FolderRef(d.Paths.BaseFolder) }).ConfigureAwait(false);
        if (begin?["ok"]?.GetValue<bool>() != true)
        {
            await output.WriteLineAsync(begin?["message"]?.GetValue<string>() ?? "The agent did not answer.").ConfigureAwait(false);
            return begin?["error"]?.GetValue<string>() switch { "forbidden" => 6, "data-locked" => 7, _ => 1 };
        }
        string session = begin["session"]!.GetValue<string>();
        int chunk = begin["chunkBytes"]!.GetValue<int>();
        long max = begin["maxInstanceBytes"]!.GetValue<long>();
        int problems = 0; // only what never reached the agent (it counts what it refused)
        string item = "";

        async Task<JsonObject?> Send(string type, JsonObject body)
        {
            body["type"] = type;
            body["session"] = session;
            JsonObject? r = await c.SendAsync(body).ConfigureAwait(false);
            if (r is null)
            {
                problems++;
            }
            if (r?["ok"]?.GetValue<bool>() != true)
            {
                await output.WriteLineAsync("  " + item + ": " + (r?["message"]?.GetValue<string>() ?? "no answer")).ConfigureAwait(false);
            }
            return r;
        }

        if (d.SettingsFile is not null)
        {
            item = d.SettingsFile;
            byte[] settings = await File.ReadAllBytesAsync(d.SettingsFile).ConfigureAwait(false);
            var secrets = new JsonObject();
            UserPrefs? old = null;
            try
            {
                old = System.Text.Json.JsonSerializer.Deserialize(settings, SettingsJsonContext.Default.UserPrefs);
            }
            catch (System.Text.Json.JsonException)
            {
                // The agent reports it.
            }
            foreach (string id in (old?.Network.DimseNodes.Select(n => n.Id) ?? []).Concat(old?.Network.WebNodes.Select(n => n.Id) ?? []))
            {
                foreach (string sid in new[] { NodeRegistry.PasswordSecret(id), NodeRegistry.TlsSecret(id) })
                {
                    if (d.Secret(sid) is string value)
                    {
                        secrets[sid] = value;
                    }
                }
            }
            JsonObject? r = await Send("import.settings", new JsonObject { ["settings"] = Convert.ToBase64String(settings), ["secrets"] = secrets }).ConfigureAwait(false);
            if (r?["ok"]?.GetValue<bool>() == true)
            {
                await output.WriteLineAsync("  settings imported; nodes added: " + r["nodesAdded"]!.AsArray().Count.ToString(CultureInfo.InvariantCulture)
                    + ", already there (kept as they are): " + r["nodesKept"]!.AsArray().Count.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
        }

        foreach (LegacyAnnotation a in d.Annotations)
        {
            item = a.Path;
            byte[] data = await File.ReadAllBytesAsync(a.Path).ConfigureAwait(false);
            JsonObject? r = await Send("import.annotation", new JsonObject { ["key"] = a.Key, ["leaf"] = a.Leaf, ["data"] = Convert.ToBase64String(data) }).ConfigureAwait(false);
            if (r?["ok"]?.GetValue<bool>() == true && r["verified"]?.GetValue<bool>() != true)
            {
                await output.WriteLineAsync("  an annotation did not read back the same: " + a.Path).ConfigureAwait(false);
            }
        }

        int done = 0;
        foreach (string file in d.InstanceFiles)
        {
            done++;
            item = file;
            long size = new FileInfo(file).Length;
            if (size > max)
            {
                problems++;
                await output.WriteLineAsync("  too large to import this way (" + (size / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MiB): " + file).ConfigureAwait(false);
                continue;
            }
            byte[] data = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            try
            {
                if ((await Send("import.file.begin", new JsonObject { ["size"] = data.LongLength, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(data)) }).ConfigureAwait(false))?["ok"]?.GetValue<bool>() != true)
                {
                    continue;
                }
                bool sent = true;
                for (int off = 0; off < data.Length && sent; off += chunk)
                {
                    int n = Math.Min(chunk, data.Length - off);
                    JsonObject? r = await Send("import.file.chunk", new JsonObject { ["offset"] = off, ["data"] = Convert.ToBase64String(data, off, n) }).ConfigureAwait(false);
                    sent = r?["ok"]?.GetValue<bool>() == true;
                }
                if (!sent)
                {
                    continue;
                }
                JsonObject? end = await Send("import.file.end", []).ConfigureAwait(false);
                if (end?["ok"]?.GetValue<bool>() == true && end["verified"]?.GetValue<bool>() != true)
                {
                    await output.WriteLineAsync("  " + file + ": " + end["problem"]?.GetValue<string>()).ConfigureAwait(false);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
            if (done % 100 == 0)
            {
                await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  images: {done} of {d.InstanceFiles.Count}")).ConfigureAwait(false);
            }
        }

        foreach (string file in d.AuditFiles)
        {
            item = file;
            byte[] data = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            if (data.Length > AgentProtocol.MaxMessageBytes / 2)
            {
                // Large trails go in parts: each part is its own archive file (name.partN), in order.
                int part = 0;
                for (int off = 0; off < data.Length; off += chunk, part++)
                {
                    int n = Math.Min(chunk, data.Length - off);
                    await Send("import.archive", new JsonObject
                    {
                        ["name"] = Path.GetFileName(file) + ".part" + part.ToString("D6", CultureInfo.InvariantCulture),
                        ["data"] = Convert.ToBase64String(data, off, n),
                    }).ConfigureAwait(false);
                }
            }
            else
            {
                await Send("import.archive", new JsonObject { ["name"] = Path.GetFileName(file), ["data"] = Convert.ToBase64String(data) }).ConfigureAwait(false);
            }
        }

        JsonObject? fin = await c.SendAsync(new JsonObject
        {
            ["type"] = "import.end",
            ["session"] = session,
            ["problems"] = problems,
            ["audit"] = new JsonObject
            {
                ["ok"] = audit.Ok, ["entries"] = audit.Entries, ["lastSeq"] = audit.LastSeq, ["lastMac"] = audit.LastMac,
                ["problem"] = audit.Problem ?? "",
            },
        }).ConfigureAwait(false);
        if (fin?["ok"]?.GetValue<bool>() != true)
        {
            await output.WriteLineAsync("The import did not finish: " + (fin?["message"]?.GetValue<string>() ?? "no answer")).ConfigureAwait(false);
            return 1;
        }
        bool complete = fin["complete"]!.GetValue<bool>();
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Imported: {fin["instancesAdded"]} images added, {fin["instancesAlreadyThere"]} already there, {fin["annotations"]} annotations, {fin["nodesAdded"]} nodes.")).ConfigureAwait(false);
        await output.WriteLineAsync(complete ? "Every item was copied and checked. The earlier folder is unchanged; delete it when you are satisfied."
            : fin["problems"] + " item(s) had problems (listed above); the import can be run again (items already there are kept).").ConfigureAwait(false);
        return complete ? 0 : 1;
    }
}
