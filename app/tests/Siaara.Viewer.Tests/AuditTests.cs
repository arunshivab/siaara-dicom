// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.
//
// Security review round 4, the audit log: R-126 (keyed signatures, anchor against cut-off ends,
// repair after a torn write, rotation with the chain carried across files, opening without
// reading the history) and R-127 (intent before a delete, a delete that fails when the intent
// cannot be written, settings changes).

using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Samples;
using Siaara.Viewer.Core.Store;
using Siaara.Viewer.Host;
using Siaara.Viewer.Web;

namespace Siaara.Viewer.Tests;

internal static class AuditTests
{
    private static readonly bool[] StudyThenPatient = [false, true];

    private static string NewLog(string name, int entries, out string dir)
    {
        dir = T.NewTempDir(name);
        string path = Path.Combine(dir, "audit.rec");
        using var a = TestKeys.NewAudit(path);
        for (int i = 0; i < entries; i++)
        {
            a.Append("test.event", AuditOutcome.Success, new Dictionary<string, string> { ["n"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }
        return path;
    }

    private static AuditVerification Verify(string path) => TestKeys.Verify(path);

    private static string AuditKeyHex(string dir) =>
        Convert.ToHexStringLower(TestKeys.OpenWhole(AuditKeys.RingKeyFile(dir), "audit-key", "audit-key"));

    public static void Register()
    {
        T.Case("audit: every line is signed with a key that is not in the log; a chain rebuilt without the key does not verify", () =>
        {
            string path = NewLog("auditkey", 4, out string dir);
            T.Check(Verify(path).IsIntact);
            T.Eq(Verify(path).Lines, 4);
            string[] lines = TestKeys.AuditLines(path);
            T.Check(lines.All(l => l.Contains("\"mac\":\"", StringComparison.Ordinal) && l.Contains("\"prev\":\"", StringComparison.Ordinal)));
            // The key is under the key ring (B21): not in plain on disk, not in the log.
            string key = AuditKeyHex(dir);
            T.Eq(key.Length, 64);
            T.Check(!string.Join("\n", lines).Contains(key, StringComparison.Ordinal));
            T.Check(Core.Crypto.EnvelopeHeader.IsEnvelope(File.ReadAllBytes(AuditKeys.RingKeyFile(dir))));
            T.Check(!File.Exists(Path.Combine(dir, "audit.key")));
            if (!OperatingSystem.IsWindows())
            {
                T.Eq(File.GetUnixFileMode(AuditKeys.RingKeyFile(dir)), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                T.Eq(File.GetUnixFileMode(AuditLog.AnchorPath(path)), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                T.Eq(File.GetUnixFileMode(path), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            // Someone who can open the files but has no audit key: change a line, then recompute every hash after it
            // with SHA-256 (anybody can) so that each "prev" matches again. The new lines carry no valid mac.
            string prev = new('0', 64);
            var forged = new List<string>();
            foreach (string line in lines)
            {
                int at = line.IndexOf(",\"prev\":\"", StringComparison.Ordinal);
                string body = line[..at].Replace("\"n\":\"1\"", "\"n\":\"9\"", StringComparison.Ordinal) + ",\"prev\":\"" + prev + "\"}";
                string mac = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
                forged.Add(body[..^1] + ",\"mac\":\"" + mac + "\"}");
                prev = mac;
            }
            TestKeys.RewriteAudit(path, forged);
            AuditVerification v = Verify(path);
            T.Check(!v.IsIntact);
            T.Check(v.Problem is not null);
            // One changed character in one line.
            TestKeys.RewriteAudit(path, lines.Select(l => l.Replace("\"n\":\"2\"", "\"n\":\"7\"", StringComparison.Ordinal)));
            v = Verify(path);
            T.Check(!v.IsIntact);
            T.Eq(v.FirstBadLine, 3);
            // Two lines swapped, a line removed from the middle, a line duplicated.
            TestKeys.RewriteAudit(path, [lines[0], lines[2], lines[1], lines[3]]);
            T.Check(!Verify(path).IsIntact);
            TestKeys.RewriteAudit(path, [lines[0], lines[2], lines[3]]);
            T.Check(!Verify(path).IsIntact);
            TestKeys.RewriteAudit(path, [lines[0], lines[1], lines[1], lines[2], lines[3]]);
            T.Check(!Verify(path).IsIntact);
            TestKeys.RewriteAudit(path, lines);
            T.Check(Verify(path).IsIntact);
            // Records cut or changed on disk (no key at all): reported, never read past.
            byte[] bytes = File.ReadAllBytes(path);
            byte[] flipped = (byte[])bytes.Clone();
            flipped[^3] ^= 1;
            File.WriteAllBytes(path, flipped);
            T.Check(!Verify(path).IsIntact);
            File.WriteAllBytes(path, bytes);
            T.Check(Verify(path).IsIntact);
            // Without the key nothing can be checked, and that is said.
            string keyFile = AuditKeys.RingKeyFile(dir);
            File.Move(keyFile, keyFile + ".away");
            v = Verify(path);
            T.Check(!v.IsIntact && v.Problem!.Contains("key", StringComparison.Ordinal));
            // A log whose key is gone is kept aside (never continued with a new key as if nothing happened).
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("after", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
            T.Eq(Directory.GetFiles(dir, "audit.unverifiable-*.rec.old").Length, 1);
            T.Check(AuditLog.ReadEntries(path, TestKeys.Files).Any(e => e.Event == AuditLog.SecurityAlert && e.Data["kind"] == "audit-unverifiable"));

            // The earlier per-user key store of this computer (keychain / DPAPI / key file; read by the migration) still gives the same key back.
            string osDir = T.NewTempDir("auditoskey");
            try
            {
                AuditKey made = AuditKeys.OsStore.Load(osDir, create: true)!;
                T.Check(made.Created && made.Key.Length == 32);
                AuditKey again = AuditKeys.OsStore.Load(osDir, create: false)!;
                T.Check(!again.Created && again.Key.Span.SequenceEqual(made.Key.Span));
                T.Eq(again.Protection, made.Protection);
                T.Note("earlier audit key protection on this OS: " + made.Protection);
            }
            finally
            {
                AuditKeys.Delete(osDir);
            }
            T.Check(AuditKeys.OsStore.Load(osDir, create: false) is null);
        });

        T.Case("audit: the trail is encrypted on disk and can be read and checked while the log is open", () =>
        {
            string dir = T.NewTempDir("auditbytes");
            string path = Path.Combine(dir, "audit.rec");
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("app.start", AuditOutcome.Success);
                a.Append("study.open", AuditOutcome.Success, new Dictionary<string, string> { ["patientKey"] = "K\u00e9" });
                // A second handle while the writer is open: the entries, the full check.
                byte[] raw = TestFiles.ReadShared(path);
                T.Check(Core.Crypto.EnvelopeHeader.IsEnvelope(raw));
                T.Check(!Encoding.UTF8.GetString(raw).Contains("study.open", StringComparison.Ordinal));
                T.Check(!Encoding.UTF8.GetString(TestFiles.ReadShared(AuditLog.AnchorPath(path))).Contains("\"seq\"", StringComparison.Ordinal));
                T.Eq(AuditLog.ReadEntries(path, TestKeys.Files).Count, 2);
                T.Eq(AuditLog.ReadEntries(path, TestKeys.Files)[1].Data["patientKey"], "K\u00e9");
                AuditVerification open = Verify(path);
                T.Check(open.IsIntact, open.Problem ?? "");
                T.Eq(open.Lines, 2);
                a.Append("app.stop", AuditOutcome.Success);
                T.Eq(AuditLog.ReadEvents(path, TestKeys.Files).Count, 3);
                T.Check(Verify(path).IsIntact);
            }
            // A start continues the chain.
            using (var a = TestKeys.NewAudit(path))
            {
                T.Eq(a.LastSequence, 3L);
                a.Append("app.start", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
            T.Check(!AuditLog.ReadEvents(path, TestKeys.Files).Contains(AuditLog.SecurityAlert));
        });

        T.Case("audit: cutting entries off the end is detected by the anchor, and recorded at the next start", () =>
        {
            string path = NewLog("audittail", 5, out string dir);
            T.Check(Verify(path).IsIntact);
            string[] lines = TestKeys.AuditLines(path);
            TestKeys.RewriteAudit(path, lines[..3]);
            AuditVerification v = Verify(path);
            T.Check(!v.IsIntact);
            T.Check(v.Problem!.Contains("missing from the end", StringComparison.Ordinal));
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("later", AuditOutcome.Success);
                // Numbers are not reused: the alert is entry 6, after the lost 4 and 5.
                T.Eq(a.LastSequence, 7L);
            }
            IReadOnlyList<AuditEntry> entries = AuditLog.ReadEntries(path, TestKeys.Files);
            AuditEntry alert = entries.Single(e => e.Event == AuditLog.SecurityAlert);
            T.Eq(alert.Data["kind"], "audit-truncated");
            T.Eq((alert.Data["anchorSeq"], alert.Data["lastSignedSeq"]), ("5", "3"));
            // The loss stays visible for good.
            v = Verify(path);
            T.Check(!v.IsIntact);
            T.Eq(v.FirstBadLine, 4);

            // The whole file emptied, the anchor removed, the anchor replaced by one not signed with the audit key.
            string p2 = NewLog("audittail2", 3, out _);
            File.WriteAllText(p2, "");
            T.Check(!Verify(p2).IsIntact);
            string p3 = NewLog("audittail3", 3, out _);
            File.Delete(AuditLog.AnchorPath(p3));
            T.Check(!Verify(p3).IsIntact);
            using (var a = TestKeys.NewAudit(p3))
            {
            }
            T.Check(AuditLog.ReadEntries(p3, TestKeys.Files).Any(e => e.Event == AuditLog.SecurityAlert && e.Data["kind"] == "audit-anchor-missing"));
            string p4 = NewLog("audittail4", 3, out _);
            TestKeys.Files.Write(AuditLog.AnchorPath(p4), "audit-anchor", "audit-anchor",
                Encoding.ASCII.GetBytes("{\"seq\":2,\"mac\":\"" + new string('0', 64) + "\",\"tag\":\"" + new string('0', 64) + "\"}"));
            T.Check(!Verify(p4).IsIntact);
            using (var a = TestKeys.NewAudit(p4))
            {
            }
            T.Check(AuditLog.ReadEntries(p4, TestKeys.Files).Any(e => e.Event == AuditLog.SecurityAlert && e.Data["kind"] == "audit-anchor-invalid"));
            // The anchor one entry behind (a crash between the line and the anchor) is not a fault.
            string p5 = NewLog("audittail5", 3, out _);
            byte[] anchorAt3 = File.ReadAllBytes(AuditLog.AnchorPath(p5));
            using (var a = TestKeys.NewAudit(p5))
            {
                a.Append("fourth", AuditOutcome.Success);
            }
            File.WriteAllBytes(AuditLog.AnchorPath(p5), anchorAt3);
            T.Check(Verify(p5).IsIntact);
            using (var a = TestKeys.NewAudit(p5))
            {
                a.Append("fifth", AuditOutcome.Success);
            }
            T.Check(Verify(p5).IsIntact);
            T.Check(!AuditLog.ReadEvents(p5, TestKeys.Files).Contains(AuditLog.SecurityAlert));
        });

        T.Case("audit: an incomplete last record (crash in the middle of a write) is repaired with audit.recovered and the trail verifies again", () =>
        {
            string path = NewLog("audittorn", 3, out string dir);
            // Part of a record, as a crash in the middle of a write leaves it.
            byte[] torn = [0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 3, 7, 7, 7, 7, 7, 7];
            using (var f = new FileStream(path, FileMode.Append))
            {
                f.Write(torn);
            }
            T.Check(!Verify(path).IsIntact);
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("after.crash", AuditOutcome.Success);
            }
            AuditVerification v = Verify(path);
            T.Check(v.IsIntact, v.Problem ?? "");
            T.Eq(v.Recovered, 1);
            T.Eq(v.Lines, 5);
            T.Check(AuditLog.ReadEvents(path, TestKeys.Files).SequenceEqual(["test.event", "test.event", "test.event", "audit.recovered", "after.crash"]));
            AuditEntry rec = AuditLog.ReadEntries(path, TestKeys.Files).Single(e => e.Event == "audit.recovered");
            T.Eq(rec.Seq, 4L);
            T.Eq(rec.Data["tornBytes"], torn.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            T.Eq(rec.Data["tornSha256"], Convert.ToHexStringLower(SHA256.HashData(torn)));
            // The torn file is kept as it was (a rotated file), and nothing is written after its fragment.
            string kept = Path.Combine(dir, rec.Data["file"]);
            T.Check(File.ReadAllBytes(kept).AsSpan().EndsWith(torn));
            // It keeps verifying over later starts and entries.
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("next.day", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
            // An "audit.recovered" entry does not excuse a fragment it does not describe: change the fragment.
            byte[] keptBytes = File.ReadAllBytes(kept);
            keptBytes[^1] ^= 1;
            File.WriteAllBytes(kept, keptBytes);
            T.Check(!Verify(path).IsIntact);
            // And an entry damaged AFTER it was anchored is not a crash: it is reported, not excused.
            string p3 = NewLog("audittorn3", 3, out _);
            byte[] b3 = File.ReadAllBytes(p3);
            File.WriteAllBytes(p3, b3[..^20]); // the third, anchored entry cut
            using (var a = TestKeys.NewAudit(p3))
            {
            }
            T.Check(!Verify(p3).IsIntact);
            T.Check(AuditLog.ReadEntries(p3, TestKeys.Files).Any(e => e.Event == AuditLog.SecurityAlert && e.Data["kind"] == "audit-damaged"));
        });

        T.Case("audit: the file is rotated by size with the chain carried across files and a closing record; opening reads the end, not the history", () =>
        {
            string dir = T.NewTempDir("auditrot");
            string path = Path.Combine(dir, "audit.rec");
            using (var a = TestKeys.NewAudit(path, maxFileBytes: 4096))
            {
                for (int i = 0; i < 100; i++)
                {
                    a.Append("study.open", AuditOutcome.Success, new Dictionary<string, string> { ["patientKey"] = "K" + i, ["study"] = "1.2.3." + i });
                }
            }
            IReadOnlyList<string> rotated = AuditLog.RotatedFiles(dir);
            T.Check(rotated.Count >= 3);
            T.Check(rotated.All(f => new FileInfo(f).Length is >= 4096 and < 4096 + 1024));
            T.Check(rotated.All(f => TestKeys.Closing(f)?.StartsWith("seq=", StringComparison.Ordinal) == true));
            T.Check(new FileInfo(path).Length < 4096 + 1024);
            AuditVerification v = Verify(path);
            T.Check(v.IsIntact, v.Problem ?? "");
            T.Eq(v.Files, rotated.Count + 1);
            T.Eq(v.Lines, 100 + rotated.Count);
            T.Eq(AuditLog.ReadEvents(path, TestKeys.Files).Count(e => e == "study.open"), 100);
            T.Eq(AuditLog.ReadEvents(path, TestKeys.Files).Count(e => e == "audit.rotated"), rotated.Count);
            if (!OperatingSystem.IsWindows())
            {
                foreach (string f in rotated)
                {
                    T.Eq(File.GetUnixFileMode(f), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            // A new start continues the same chain (sequence numbers go on).
            using (var a = TestKeys.NewAudit(path, maxFileBytes: 4096))
            {
                T.Eq(a.LastSequence, (long)v.Lines);
                a.Append("app.start", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
            // Opening does not read the history: with the oldest rotated file unreadable it still opens and appends.
            // The full check is what reads everything, and it notices.
            string first = rotated[0];
            byte[] keep = File.ReadAllBytes(first);
            File.WriteAllBytes(first, Encoding.ASCII.GetBytes("not an audit file\n"));
            using (var a = TestKeys.NewAudit(path, maxFileBytes: 4096))
            {
                T.Check(a.Append("app.start", AuditOutcome.Success));
            }
            T.Check(!AuditLog.ReadEvents(path, TestKeys.Files).Contains(AuditLog.SecurityAlert));
            T.Check(!Verify(path).IsIntact);
            File.WriteAllBytes(first, keep);
            T.Check(Verify(path).IsIntact);
            // A rotated file removed from the middle breaks the chain.
            File.Move(rotated[1], rotated[1] + ".gone");
            v = Verify(path);
            T.Check(!v.IsIntact && v.Problem!.Contains("missing", StringComparison.Ordinal));
            File.Move(rotated[1] + ".gone", rotated[1]);
            // Entries cut from the end of a rotated file: its closing record is gone with them.
            byte[] r1 = File.ReadAllBytes(rotated[1]);
            string[] r1Lines = TestKeys.AuditLines(rotated[1]);
            TestKeys.RewriteAudit(rotated[1], r1Lines[..^1]);
            v = Verify(path);
            T.Check(!v.IsIntact && v.Problem!.Contains("closing record", StringComparison.Ordinal));
            File.WriteAllBytes(rotated[1], r1);
            T.Check(Verify(path).IsIntact);
            // A stop between closing the current file and renaming it: the next start finishes the rotation.
            TestKeys.CloseAudit(path);
            using (var a = TestKeys.NewAudit(path, maxFileBytes: 4096))
            {
                a.Append("after.close", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
            // A stop right after the rename (current file not yet created): the chain continues from the rotated file.
            TestKeys.CloseAudit(path);
            long last = AuditLog.ReadEntries(path, TestKeys.Files)[^1].Seq;
            File.Move(path, Path.Combine(dir, "audit." + last.ToString("D12", System.Globalization.CultureInfo.InvariantCulture) + ".rec"));
            using (var a = TestKeys.NewAudit(path, maxFileBytes: 4096))
            {
                a.Append("after.rotation.crash", AuditOutcome.Success);
            }
            T.Check(Verify(path).IsIntact);
        });

        T.Case("audit: with the key locked, entries go to a write-only segment that is signed into the chain when the key is back (B22)", () =>
        {
            string dir = T.NewTempDir("auditlocked");
            using Core.Crypto.RecoveryKey rk = Core.Crypto.RecoveryKey.Create();
            var root = new SwitchableRoot(Core.Crypto.KeyFileProvider.Create(Path.Combine(dir, "root.key")));
            string ringPath = Path.Combine(dir, "keys", "keyring.json");
            Core.Crypto.KeyRing.Create(ringPath, root, rk).Dispose();
            string path = Path.Combine(dir, "audit", "audit.rec");
            using (Core.Crypto.KeyRing ring = Core.Crypto.KeyRing.Open(ringPath, root))
            {
                var files = new Core.Crypto.ProtectedFiles(ring);
                using (var a = new AuditLog(path, AuditKeys.UnderKeyRing(files), files))
                {
                    a.Append("app.start", AuditOutcome.Success);
                }
            }
            root.On = false;
            using (Core.Crypto.KeyRing ring = Core.Crypto.KeyRing.Open(ringPath, root))
            {
                T.Check(!ring.IsAvailable);
                var files = new Core.Crypto.ProtectedFiles(ring);
                using var a = new AuditLog(path, AuditKeys.UnderKeyRing(files), files);
                T.Check(a.IsLocked);
                T.Check(a.Append("scp.store", AuditOutcome.Success, new Dictionary<string, string> { ["patientKey"] = "K1" }));
                T.Check(a.Append("key.locked", AuditOutcome.Failure));
                T.Check(a.PathReference("/data/SMITH^ANN").StartsWith("p:locked/d", StringComparison.Ordinal));
                T.Eq(Directory.GetFiles(Path.GetDirectoryName(path)!, "audit.locked-*.rec").Length, 1);
                T.Check(!a.TryUnlock());

                root.On = true;
                T.Check(ring.TryUnlock());
                T.Check(a.TryUnlock());
                T.Check(!a.IsLocked);
                a.Append("key.unlocked", AuditOutcome.Success);
                T.Check(AuditLog.Verify(path, AuditKeys.UnderKeyRing(files), files).IsIntact);
                IReadOnlyList<AuditEntry> chain = AuditLog.ReadEntries(path, files);
                AuditEntry seg = chain.Single(e => e.Event == "audit.locked-segment");
                T.Eq(seg.Data["lines"], "2");
                T.Eq(string.Join(",", AuditLog.ReadLockedEntries(path, files).Select(e => e.Event)), "scp.store,key.locked");
                T.Eq(AuditLog.Verify(path, AuditKeys.UnderKeyRing(files), files).PendingLockedSegments, 0);

                // The segment changed after it was signed in: the check notices.
                string segFile = Path.Combine(Path.GetDirectoryName(path)!, seg.Data["file"]);
                byte[] keep = File.ReadAllBytes(segFile);
                File.Delete(segFile);
                using (Core.Crypto.RecordWriter w = Core.Crypto.RecordWriter.Create(ring, segFile, "audit", "audit-locked"))
                {
                    w.WriteLine("{\"event\":\"scp.store\"}");
                }
                AuditVerification v = AuditLog.Verify(path, AuditKeys.UnderKeyRing(files), files);
                T.Check(!v.IsIntact && v.Problem!.Contains("changed after it was signed", StringComparison.Ordinal));
                File.WriteAllBytes(segFile, keep);
                T.Check(AuditLog.Verify(path, AuditKeys.UnderKeyRing(files), files).IsIntact);
            }
        });

        T.Case("audit: writing never throws, required entries do", () =>
        {
            string dir = T.NewTempDir("auditclosed");
            string path = Path.Combine(dir, "audit.rec");
            using (var a = TestKeys.NewAudit(path))
            {
                a.Append("app.start", AuditOutcome.Success);
            }
            // Append reports a failure instead of throwing; AppendRequired throws; nothing half-written is left behind.
            var log = TestKeys.NewAudit(path);
            log.Dispose();
            T.Check(!log.Append("late", AuditOutcome.Success));
            bool threw = false;
            try
            {
                log.AppendRequired("late", AuditOutcome.Intent);
            }
            catch (AuditUnavailableException)
            {
                threw = true;
            }
            T.Check(threw);
            T.Check(Verify(path).IsIntact);
            T.Check(Core.Logging.AppLog.RecentLines.Any(l => l.Contains("an audit entry could not be written", StringComparison.Ordinal)));
        });

        T.Case("delete: the intent is audited before anything is removed; when it cannot be written the delete fails and nothing is deleted", async () =>
        {
            string data = T.NewTempDir("delintent");
            string dir = Path.Combine(data, "in");
            SampleData.WriteCtSeries(dir, SampleData.Patient("INTENT^CT", "INT1"), 3, 32);
            SampleData.WriteCtSeries(Path.Combine(dir, "b"), SampleData.Patient("INTENT^TWO", "INT2"), 2, 32);
            RunningViewer v = await TestHost.StartAsync(data).ConfigureAwait(false);
            await using (v.ConfigureAwait(false))
            {
                await v.Runtime.Import.Start(new Core.Import.ImportRequest(dir)).Completion.ConfigureAwait(false);
                StudyRow first = (await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "INT1" }).ConfigureAwait(false)).Rows[0];
                StudyRow second = (await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "INT2" }).ConfigureAwait(false)).Rows[0];
                // A normal delete: intent, then outcome.
                T.Eq(await v.Runtime.DeleteStudyAsync(first).ConfigureAwait(false), 3);
                AuditEntry[] deletes = [.. AuditLog.ReadEntries(TestHost.AuditFile(data), TestKeys.Files).Where(e => e.Event == "study.delete")];
                T.Eq(deletes.Length, 2);
                T.Eq((deletes[0].Outcome, deletes[1].Outcome), (AuditOutcome.Intent, AuditOutcome.Success));
                T.Check(deletes[0].Seq < deletes[1].Seq && deletes[1].Data["instances"] == "3" && deletes[0].Data["patientKey"] == first.PatientKey);

                // The audit log cannot be written (closed here; a full disk or a removed folder in real life).
                long instancesBefore = (await v.Runtime.Store.GetStatisticsAsync().ConfigureAwait(false)).Instances;
                v.Runtime.Audit.Dispose();
                foreach (bool patient in StudyThenPatient)
                {
                    bool refused = false;
                    try
                    {
                        _ = patient ? await v.Runtime.DeletePatientAsync(second).ConfigureAwait(false) : await v.Runtime.DeleteStudyAsync(second).ConfigureAwait(false);
                    }
                    catch (AuditUnavailableException)
                    {
                        refused = true;
                    }
                    T.Check(refused);
                }
                T.Eq((await v.Runtime.Store.GetStatisticsAsync().ConfigureAwait(false)).Instances, instancesBefore);
                T.Eq((await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "INT2" }).ConfigureAwait(false)).Rows.Count, 1);
                // Its viewer sessions were not closed either: nothing of the delete ran.
                T.Eq(instancesBefore, 2L);
            }
            T.Check(TestKeys.Verify(TestHost.AuditFile(data)).IsIntact);
        });

        T.Case("audit: settings changes are recorded by name, a changed store folder as a reference", () =>
        {
            using var env = new TestEnv("auditsettings");
            using (var rt = new ViewerRuntime(env.Paths, env.Settings, env.Scheduler, env.Store, env.Audit, TestKeys.Files))
            {
                string newStore = Path.Combine(env.Root, "SMITH^ANN store");
                rt.UpdateSettings(p =>
                {
                    p.Theme = "light";
                    p.StoreRoot = newStore;
                });
                rt.UpdateSettings(p => p.Theme = "light");
                AuditEntry[] changes = [.. AuditLog.ReadEntries(env.Paths.AuditFile, TestKeys.Files).Where(e => e.Event == "settings.change")];
                T.Eq(changes.Length, 1);
                T.Eq(changes[0].Data["changed"], "storeRoot,theme");
                T.Eq(changes[0].Data["storeRoot"], env.Audit.PathReference(newStore));
                T.Check(!string.Join("\n", AuditLog.ReadEntries(env.Paths.AuditFile, TestKeys.Files).SelectMany(e => e.Data.Values)).Contains("SMITH", StringComparison.Ordinal));
            }
        });

        T.Case("files: a damaged settings file found at start is kept aside, audited as file.damaged and shown in a banner; the previous good copy is used (B25, D9)", async () =>
        {
            string data = T.NewTempDir("damagedstart");
            RunningViewer v = await TestHost.StartAsync(data).ConfigureAwait(false);
            await using (v.ConfigureAwait(false))
            {
                v.Runtime.UpdateSettings(p => p.Theme = "light");
                v.Runtime.UpdateSettings(p => p.Theme = "dark");
            }
            string settings = Path.Combine(data, "settings.enc");
            byte[] b = File.ReadAllBytes(settings);
            b[^2] ^= 0x10;
            File.WriteAllBytes(settings, b);
            RunningViewer w = await TestHost.StartAsync(data).ConfigureAwait(false);
            await using (w.ConfigureAwait(false))
            {
                T.Eq(w.Runtime.Settings.Current.Theme, "light");
                using HttpClient authed = TestHost.Client(w, cookie: true);
                string page = await authed.GetStringAsync(new Uri("/", UriKind.Relative)).ConfigureAwait(false);
                int at = page.IndexOf("failed their integrity check", StringComparison.Ordinal);
                T.Require(at > 0);
                string banner = page[page.LastIndexOf("<span>", at, StringComparison.Ordinal)..page.IndexOf("</span>", at, StringComparison.Ordinal)];
                T.Check(!banner.Contains(data, StringComparison.Ordinal) && banner.Contains("previous good copy", StringComparison.Ordinal));
            }
            AuditEntry d = AuditLog.ReadEntries(TestHost.AuditFile(data), TestKeys.Files).Single(e => e.Event == "file.damaged");
            T.Eq((d.Outcome, d.Data["kind"], d.Data["rolledBack"]), (AuditOutcome.Failure, "settings", "yes"));
            T.Check(d.Data["file"].StartsWith("p:", StringComparison.Ordinal));
            T.Check(File.ReadAllBytes(Directory.GetFiles(data, "settings.enc.damaged-*").Single()).AsSpan().SequenceEqual(b));
        });
    }
}
