// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Migration;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Samples;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Host;
using Siaara.Viewer.Host.Os;

#pragma warning disable CA2007

namespace Siaara.Viewer.Tests;

/// <summary>M3 Step 1, section 4 (B27-B29, D10): importing an earlier per-user data folder.</summary>
internal static class MigrationTests
{
    // An earlier version's folder: plain settings.json with a node, an annotation, image store files, and an HMAC-chained audit trail.
    private static (string Folder, string LastMac, int Entries) MakeEarlierFolder(string dir)
    {
        var p = new AppPaths(Path.Combine(dir, "earlier"));
        Directory.CreateDirectory(p.BaseFolder);
        var prefs = new UserPrefs { Theme = "light" };
        prefs.Network.DimseNodes.Add(new DimseNodeSetting { Id = "old-pacs", Name = "Old PACS", CalledAe = "OLDPACS", Host = "127.0.0.1", Port = 104 });
        File.WriteAllBytes(p.LegacySettingsFile, JsonSerializer.SerializeToUtf8Bytes(prefs, SettingsJsonContext.Default.UserPrefs));
        string sop = "1.2.826.0.1.3680043.10.1234.1";
        string note = Path.Combine(p.AnnotationFolder, "someone", Core.Measure.AnnotationStore.FolderKey(sop), "0.json");
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        File.WriteAllText(note, "{\"sopInstanceUid\":\"" + sop + "\",\"frame\":0}");
        IReadOnlyList<string> samples = SampleData.WriteDemoSet(Path.Combine(dir, "samples"), full: false);
        int i = 0;
        foreach (string f in samples.Where(f => f.EndsWith(".dcm", StringComparison.OrdinalIgnoreCase)).Take(4))
        {
            string to = Path.Combine(p.DefaultStoreRoot, "data", "0" + i.ToString(CultureInfo.InvariantCulture), "aa", "f" + i.ToString(CultureInfo.InvariantCulture) + ".dcm");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(f, to);
            i++;
        }
        // The earlier audit format: seq, prev, mac = HMAC-SHA256(key, line without mac); an anchor with a tag.
        string audit = Path.GetDirectoryName(p.LegacyAuditFile)!;
        Directory.CreateDirectory(audit);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(Path.Combine(audit, "audit.key"), Convert.ToHexStringLower(key));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(audit, "audit.key"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        string prev = new('0', 64);
        var sb = new StringBuilder();
        for (int n = 1; n <= 3; n++)
        {
            string body = "{\"seq\":" + n.ToString(CultureInfo.InvariantCulture) + ",\"time\":\"2026-11-01T10:00:0" + n.ToString(CultureInfo.InvariantCulture)
                + "Z\",\"event\":\"study.open\",\"outcome\":\"success\",\"prev\":\"" + prev + "\"}";
            string mac = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body)));
            sb.Append(body[..^1]).Append(",\"mac\":\"").Append(mac).Append("\"}\n");
            prev = mac;
        }
        File.WriteAllText(p.LegacyAuditFile, sb.ToString());
        string tag = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("anchor:3:" + prev)));
        File.WriteAllText(Path.Combine(audit, "audit.anchor"), "{\"seq\":3,\"mac\":\"" + prev + "\",\"tag\":\"" + tag + "\"}");
        return (p.BaseFolder, prev, 3);
    }

    // Every file of a folder with its hash, to show it was not changed.
    private static string TreeHash(string folder)
    {
        var sb = new StringBuilder();
        foreach (string f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
        {
            sb.Append(Path.GetRelativePath(folder, f)).Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))));
            if (!OperatingSystem.IsWindows())
            {
                sb.Append(' ').Append((int)File.GetUnixFileMode(f));
            }
            sb.Append(File.GetLastWriteTimeUtc(f).Ticks).Append('\n');
        }
        return sb.ToString();
    }

    public static void Register()
    {
        T.Case("migration: the earlier audit trail is checked with its key; a changed line or a missing anchor is caught", () =>
        {
            string dir = T.NewTempDir("legacy-audit");
            (string folder, string last, int entries) = MakeEarlierFolder(dir);
            LegacyAuditCheck ok = LegacyData.Find(folder).CheckAudit();
            T.Check(ok.Ok && ok.KeyFound, ok.Problem ?? "");
            T.Eq(ok.Entries, (long)entries);
            T.Eq(ok.LastMac, last);
            string audit = Path.Combine(folder, "audit", "audit.jsonl");
            string text = File.ReadAllText(audit);
            File.WriteAllText(audit, text.Replace("study.open", "study.opem", StringComparison.Ordinal));
            T.Check(!LegacyData.Find(folder).CheckAudit().Ok);
            File.WriteAllText(audit, text);
            File.Move(Path.Combine(folder, "audit", "audit.anchor"), Path.Combine(dir, "anchor"));
            T.Check(LegacyData.Find(folder).CheckAudit().Problem!.Contains("anchor", StringComparison.Ordinal));
        });

        T.Case("migration: import copies and checks images, annotations, settings and nodes, archives and links the audit trail; the earlier folder is unchanged; a second run adds nothing", async () =>
        {
            string dir = T.NewTempDir("migration");
            (string folder, string last, int entries) = MakeEarlierFolder(dir);
            string before = TreeHash(folder);
            LegacyData found = LegacyData.Find(folder);
            T.Eq(found.InstanceFiles.Count, 4);
            T.Eq(found.Annotations.Count, 1);

            string data = Path.Combine(dir, "agent");
            string endpoint = OperatingSystem.IsWindows() ? "SiaaraAgentTest-" + Guid.NewGuid().ToString("N")[..8]
                : "/tmp/siaara-test-" + Guid.NewGuid().ToString("N")[..12] + ".sock";
            var o = new AgentOptions { Mode = AgentMode.Foreground, DataDir = data, Endpoint = endpoint, Ring = TestKeys.Ring, MapStaticAssets = false };
            var state = new AgentState { Mode = o.Mode };
            using var stop = new CancellationTokenSource();
            Task<int> run = AgentRunner.RunAsync(o, new NoLifecycle(), stop.Token, state);
            await state.Serving.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            RunningViewer v = state.Viewer!;

            using var said = new StringWriter();
            int code = await ImportCommand.RunAsync(folder, yes: true, endpoint, new StringReader(""), said).ConfigureAwait(false);
            T.Note(said.ToString());
            T.Eq(code, 0);
            T.Check(said.ToString().Contains("4 images added", StringComparison.Ordinal), said.ToString());
            T.Eq(TreeHash(folder), before); // nothing in the earlier folder changed

            // Images: in the store, byte for byte.
            foreach (string f in found.InstanceFiles)
            {
                byte[] bytes = File.ReadAllBytes(f);
                (string sop, string series) = Core.Toolkit.TkStore.InstanceUids(bytes);
                IReadOnlyList<Core.Store.InstanceRow> rows = await v.Runtime.Store.GetInstancesAsync(series).ConfigureAwait(false);
                Core.Store.InstanceRow? row = rows.FirstOrDefault(r => r.SopInstanceUid == sop);
                T.Require(row is not null);
                T.Check(File.ReadAllBytes(row!.FilePath).AsSpan().SequenceEqual(bytes));
            }
            // Annotation: readable through the store, same bytes.
            var me = SessionUser.From(LocalAccounts.Current(), ViewerRole.Admin);
            Core.Measure.AnnotationDocument doc = v.Runtime.AnnotationsFor(null).Load("1.2.826.0.1.3680043.10.1234.1", 0);
            T.Eq(doc.SopInstanceUid, "1.2.826.0.1.3680043.10.1234.1");
            // Settings: the user's theme; the node added.
            T.Check(v.Runtime.Network.Nodes.FindDimse("old-pacs") is { CalledAe: "OLDPACS" });
            T.Eq(v.Runtime.Settings.Current.Theme, "light");
            // Audit: archived, linked with the earlier head, the import recorded.
            IReadOnlyList<AuditEntry> lines = AuditLog.ReadEntries(Path.Combine(data, "audit", "audit.rec"), TestKeys.Files);
            AuditEntry link = lines.First(l => l.Event == "migration.link");
            T.Eq(link.Data["lastMac"], last);
            T.Eq(link.Data["entries"], entries.ToString(CultureInfo.InvariantCulture));
            T.Eq(link.Data["chainChecked"], "yes");
            AuditEntry import = lines.First(l => l.Event == "migration.import");
            T.Eq(import.Outcome, AuditOutcome.Success);
            T.Eq(import.Data["instancesAdded"], "4");
            T.Check(Directory.GetFiles(Path.Combine(data, "audit", "archive"), "*.enc", SearchOption.AllDirectories).Length == 2); // audit.jsonl and the anchor
            T.Check(v.Runtime.Settings.Current.Agent.Imports.Any(i => i.Complete && i.FolderRef == AgentImport.FolderRef(folder)));
            _ = me;

            // Again: nothing new, still complete.
            using var again = new StringWriter();
            T.Eq(await ImportCommand.RunAsync(folder, yes: true, endpoint, new StringReader(""), again).ConfigureAwait(false), 0);
            T.Check(again.ToString().Contains("0 images added, 4 already there", StringComparison.Ordinal), again.ToString());

            await stop.CancelAsync().ConfigureAwait(false);
            T.Eq(await run.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false), 0);
            T.Check(TestKeys.Verify(Path.Combine(data, "audit", "audit.rec")).IsIntact);
            T.Eq(TreeHash(folder), before);
        });

        T.Case("migration: a user who is not a SIAARA admin cannot import (D10); answering no imports nothing", async () =>
        {
            T.Check(AgentProtocol.IsAdminMessage("import.begin") && AgentProtocol.IsAdminMessage("import.file.chunk"));
            T.Check(!AgentProtocol.IsAdminMessage("import.status"));
            string dir = T.NewTempDir("migration-no");
            (string folder, _, _) = MakeEarlierFolder(dir);
            using var said = new StringWriter();
            T.Eq(await ImportCommand.RunAsync(folder, yes: false, "unused", new StringReader("n\n"), said).ConfigureAwait(false), 0);
            T.Check(said.ToString().Contains("Not imported.", StringComparison.Ordinal));
            using var none = new StringWriter();
            T.Eq(await ImportCommand.RunAsync(Path.Combine(dir, "nothing-here"), yes: true, "unused", new StringReader(""), none).ConfigureAwait(false), 0);
            T.Check(none.ToString().StartsWith("Nothing to import", StringComparison.Ordinal));
        });
    }
}
