// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Samples;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Core.Store;
using Siaara.Viewer.Core.Viewing;
using Siaara.Viewer.Host;
using Siaara.Viewer.Host.Os;

// The test runner has no synchronization context; await-using declarations here need no ConfigureAwait.
#pragma warning disable CA2007

namespace Siaara.Viewer.Tests;

/// <summary>M3 Step 1, sections 1 and 2: roles from the OS groups, the local socket and IPC protocol v1 (Rule-5 list section 6, "IPC").</summary>
internal static class AgentTests
{
    private sealed class EchoHandler : IAgentRequestHandler
    {
        public List<AgentRequest> Seen { get; } = [];

        public Task<JsonObject> HandleAsync(AgentRequest request, CancellationToken cancellationToken)
        {
            lock (Seen)
            {
                Seen.Add(request);
            }
            JsonObject r = AgentProtocol.Ok(request.Type);
            r["user"] = request.Caller.UserName;
            r["role"] = RoleGroups.Name(request.Role);
            return Task.FromResult(r);
        }
    }

    private static string Endpoint() => OperatingSystem.IsWindows()
        ? "SiaaraAgentTest-" + Guid.NewGuid().ToString("N")[..8]
        : "/tmp/siaara-test-" + Guid.NewGuid().ToString("N")[..12] + ".sock"; // short: macOS allows 104 bytes

    private static AgentIpcServer Start(string endpoint, AgentAccess access, IAgentRequestHandler handler) =>
        OperatingSystem.IsWindows() ? AgentIpcServer.StartPipe(endpoint, access, handler) : AgentIpcServer.StartUnix(endpoint, access, handler);

    private static readonly string[] AgentEvents = ["agent.start", "launch.issued", "receiver.on", "receiver.set-address", "receiver.off", "agent.stop"];

    private static JsonObject Msg(string type) => new() { ["type"] = type };

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public static void Register()
    {
        T.Case("agent: a user's role is the highest of their SIAARA groups; single workstation Users act as Radiologist; others are refused", () =>
        {
            T.Eq(RoleGroups.Resolve(["users", "siaara-viewers", "siaara-technicians"], InstallType.Standard, windows: false), ViewerRole.Technician);
            T.Eq(RoleGroups.Resolve(["siaara-viewers", "siaara-admins"], InstallType.Standard, windows: false), ViewerRole.Admin);
            T.Eq(RoleGroups.Resolve(["SIAARA-ADMINS"], InstallType.Standard, windows: false), ViewerRole.None); // names are exact on Unix
            T.Eq(RoleGroups.Resolve(["PC1\\siaara radiologists", "Users"], InstallType.Standard, windows: true), ViewerRole.Radiologist);
            T.Eq(RoleGroups.Resolve(["siaara-users"], InstallType.SingleWorkstation, windows: false), ViewerRole.Radiologist);
            T.Eq(RoleGroups.Resolve(["siaara-users", "siaara-admins"], InstallType.SingleWorkstation, windows: false), ViewerRole.Admin);
            T.Eq(RoleGroups.Resolve(["siaara-radiologists"], InstallType.SingleWorkstation, windows: false), ViewerRole.None); // not a group of that install
            T.Eq(RoleGroups.Resolve(["wheel", "staff"], InstallType.Standard, windows: false), ViewerRole.None);
            T.Eq(RoleGroups.For(InstallType.Standard, windows: true).Count, 4);
            T.Eq(RoleGroups.For(InstallType.SingleWorkstation, windows: false).Count, 2);
            CallerIdentity me = LocalAccounts.Current();
            T.Check(me.UserName.Length > 0 && me.UserId.Length > 0);
            T.Note("this account: " + me.UserName + " in " + me.Groups.Count + " groups");
            var access = new AgentAccess(AgentMode.Service, InstallType.Standard, me);
            T.Eq(access.RoleOf(me with { Groups = ["siaara-technicians", "SIAARA Technicians"] }), ViewerRole.Technician);
            var user = new AgentAccess(AgentMode.User, InstallType.Standard, me);
            T.Eq(user.RoleOf(me), ViewerRole.Admin);
            T.Eq(user.RoleOf(me with { UserId = "someone-else" }), ViewerRole.None);
        });

        T.Case("agent: the local socket names the caller as the OS does; per-user mode serves its owner only; protocol v1 answers in turn", async () =>
        {
            string endpoint = Endpoint();
            var handler = new EchoHandler();
            CallerIdentity me = LocalAccounts.Current();
            await using AgentIpcServer server = Start(endpoint, new AgentAccess(AgentMode.User, InstallType.Standard, me), handler);
            if (!OperatingSystem.IsWindows())
            {
                T.Eq(File.GetUnixFileMode(endpoint), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            await using AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            JsonObject? hello = await c.SendAsync(Msg("hello")).ConfigureAwait(false);
            T.Require(hello is not null);
            T.Eq(hello!["ok"]!.GetValue<bool>(), true);
            T.Eq(hello["user"]!.GetValue<string>(), me.UserName);
            T.Eq(hello["role"]!.GetValue<string>(), "admin");
            JsonObject? status = await c.SendAsync(Msg("status")).ConfigureAwait(false);
            T.Eq(status!["type"]!.GetValue<string>(), "status");
            JsonObject? recv = await c.SendAsync(Msg("receiver.on")).ConfigureAwait(false);
            T.Eq(recv!["ok"]!.GetValue<bool>(), true); // the owner of a per-user agent is its admin
            T.Eq(handler.Seen.Count, 3);
            T.Check(handler.Seen.All(r => r.Caller.UserId == me.UserId));
            // A second agent on the same endpoint does not start.
            bool refused = false;
            try
            {
                await using AgentIpcServer second = Start(endpoint, new AgentAccess(AgentMode.User, InstallType.Standard, me), handler);
            }
            catch (IOException)
            {
                refused = true;
            }
            catch (UnauthorizedAccessException)
            {
                refused = true;
            }
            T.Check(refused);
        });

        T.Case("agent: refused: a caller in no SIAARA group, admin messages from a non-admin, unknown, malformed, oversized and other-version messages", async () =>
        {
            string endpoint = Endpoint();
            var handler = new EchoHandler();
            CallerIdentity me = LocalAccounts.Current();
            var refusals = new List<AgentRefusal>();

            // Service mode, and this account is in no SIAARA group: refused at connect, with the reason in plain words.
            await using (AgentIpcServer server = Start(endpoint, new AgentAccess(AgentMode.Service, InstallType.Standard, me), handler))
            {
                server.Refused += (_, e) => { lock (refusals) { refusals.Add(e.Refusal); } };
                await using AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                JsonObject? r = await c.SendAsync(Msg("hello")).ConfigureAwait(false);
                T.Eq(r!["error"]!.GetValue<string>(), "forbidden");
                T.Check(r["message"]!.GetValue<string>().Contains("not in a SIAARA group", StringComparison.Ordinal));
                T.Check(await c.SendAsync(Msg("hello")).ConfigureAwait(false) is null); // and the connection is closed
            }
            T.Eq(handler.Seen.Count, 0);
            T.Check(refusals.Any(x => x.Kind == "not-a-siaara-user" && x.Caller?.UserId == me.UserId));

            // A Technician (roles given by the test): user messages pass, admin messages do not.
            endpoint = Endpoint();
            await using (AgentIpcServer server = Start(endpoint, new AgentAccess(AgentMode.Service, InstallType.Standard, me) { RolesForTests = _ => ViewerRole.Technician }, handler))
            {
                server.Refused += (_, e) => { lock (refusals) { refusals.Add(e.Refusal); } };
                await using AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                T.Eq((await c.SendAsync(Msg("launch")).ConfigureAwait(false))!["role"]!.GetValue<string>(), "technician");
                foreach (string admin in AgentProtocol.AdminMessages)
                {
                    T.Eq((await c.SendAsync(Msg(admin)).ConfigureAwait(false))!["error"]!.GetValue<string>(), "forbidden");
                }
                T.Eq((await c.SendAsync(Msg("shutdown")).ConfigureAwait(false))!["error"]!.GetValue<string>(), "unknown-message");
                T.Eq((await c.SendRawAsync(Encoding.UTF8.GetBytes("not json\n")).ConfigureAwait(false))!["error"]!.GetValue<string>(), "bad-request");
                T.Eq((await c.SendRawAsync(Encoding.UTF8.GetBytes("[1,2]\n")).ConfigureAwait(false))!["error"]!.GetValue<string>(), "bad-request");
                T.Eq((await c.SendRawAsync(Encoding.UTF8.GetBytes("{\"v\":2,\"type\":\"hello\"}\n")).ConfigureAwait(false))!["error"]!.GetValue<string>(), "unsupported-version");
                T.Eq((await c.SendAsync(Msg("status")).ConfigureAwait(false))!["ok"]!.GetValue<bool>(), true); // still served after refusals
                // More than 64 KiB without a line break: refused and closed.
                byte[] big = Encoding.UTF8.GetBytes("{\"v\":1,\"type\":\"hello\",\"pad\":\"" + new string('x', AgentProtocol.MaxMessageBytes) + "\"}\n");
                JsonObject? tooBig = await c.SendRawAsync(big).ConfigureAwait(false);
                T.Eq(tooBig!["error"]!.GetValue<string>(), "too-large");
                T.Check(await c.SendAsync(Msg("status")).ConfigureAwait(false) is null);
            }
            T.Check(handler.Seen.All(r => r.Type is "launch" or "status"));
            T.Check(refusals.Any(x => x.Kind == "forbidden") && refusals.Any(x => x.Kind == "unknown-message") && refusals.Any(x => x.Kind == "too-large"));

            // Service mode socket file: 0660 (the group is set at install).
            if (!OperatingSystem.IsWindows())
            {
                endpoint = Endpoint();
                await using AgentIpcServer server = Start(endpoint, new AgentAccess(AgentMode.Service, InstallType.Standard, me), handler);
                T.Eq(File.GetUnixFileMode(endpoint), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
            }
        });

        T.Case("agent: a running agent answers over its socket: single-use launch tokens (60 s), status, admin receiver and address changes, all audited", async () =>
        {
            string data = T.NewTempDir("agent-run");
            string endpoint = Endpoint();
            var o = new AgentOptions { Mode = AgentMode.Foreground, DataDir = data, Endpoint = endpoint, Ring = TestKeys.Ring, MapStaticAssets = false };
            var state = new AgentState { Mode = o.Mode };
            using var stop = new CancellationTokenSource();
            Task<int> run = AgentRunner.RunAsync(o, new NoLifecycle(), stop.Token, state);
            await state.Serving.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            RunningViewer v = state.Viewer!;
            await using (AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                JsonObject? st = await c.SendAsync(Msg("status")).ConfigureAwait(false);
                T.Eq(st!["state"]!.GetValue<string>(), "running");
                T.Eq(st["receiver"]!["enabled"]!.GetValue<bool>(), false);
                T.Eq(st["web"]!["port"]!.GetValue<int>(), v.Port);
                JsonObject? launch = await c.SendAsync(Msg("launch")).ConfigureAwait(false);
                T.Eq(launch!["expiresInSeconds"]!.GetValue<int>(), 60);
                string secret = launch["secret"]!.GetValue<string>();
                using HttpClient anon = TestHost.Client(v, cookie: false);
                using (HttpResponseMessage ok = await TestHost.PostLaunchAsync(anon, secret).ConfigureAwait(false))
                {
                    T.Eq(ok.StatusCode, HttpStatusCode.OK);
                }
                using (HttpResponseMessage again = await TestHost.PostLaunchAsync(anon, secret).ConfigureAwait(false))
                {
                    T.Eq(again.StatusCode, HttpStatusCode.Forbidden); // single use
                }
                // The owner of a foreground agent is its admin: the receiver on (with a sender allowed), off; a wrong address refused.
                v.Runtime.Network.Scp.Apply(new ScpSetting { Enabled = false, Port = FreePort(), AllowedCallingAes = { "MODALITY" } });
                JsonObject? on = await c.SendAsync(Msg("receiver.on")).ConfigureAwait(false);
                T.Check(on!["ok"]!.GetValue<bool>(), on.ToJsonString());
                T.Check(v.Runtime.Network.Scp.BoundAddress is not null);
                T.Eq((await c.SendAsync(new JsonObject { ["type"] = "set-address", ["address"] = "203.0.113.77" }).ConfigureAwait(false))!["error"]!.GetValue<string>(), "bad-request");
                T.Eq((await c.SendAsync(new JsonObject { ["type"] = "set-address", ["address"] = "every" }).ConfigureAwait(false))!["ok"]!.GetValue<bool>(), true);
                T.Eq(v.Runtime.Network.Nodes.Current.Scp.BindAddress, "");
                T.Eq((await c.SendAsync(Msg("receiver.off")).ConfigureAwait(false))!["ok"]!.GetValue<bool>(), true);
                T.Check(v.Runtime.Network.Scp.BoundAddress is null);
                T.Eq((await c.SendAsync(new JsonObject { ["type"] = "jobs.cancel", ["id"] = "nope" }).ConfigureAwait(false))!["error"]!.GetValue<string>(), "bad-request");
                JsonObject? health = await c.SendAsync(Msg("health")).ConfigureAwait(false);
                T.Eq(health!["healthy"]!.GetValue<bool>(), true);
            }
            await stop.CancelAsync().ConfigureAwait(false);
            T.Eq(await run.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false), 0);
            T.Check(!File.Exists(endpoint) || OperatingSystem.IsWindows()); // the socket goes with the agent
            IReadOnlyList<string> events = AuditLog.ReadEvents(Path.Combine(data, "audit", "audit.rec"), TestKeys.Files);
            foreach (string e in AgentEvents)
            {
                T.Check(events.Contains(e), e);
            }
            T.Check(events.ToList().IndexOf("agent.stop") > events.ToList().IndexOf("receiver.off"));
            AuditEntry launchLine = AuditLog.ReadEntries(Path.Combine(data, "audit", "audit.rec"), TestKeys.Files).First(x => x.Event == "launch.issued");
            T.Check(launchLine.Data["user"].StartsWith("os:", StringComparison.Ordinal) && launchLine.Data["role"] == "admin");
            T.Check(TestKeys.Verify(Path.Combine(data, "audit", "audit.rec")).IsIntact);
        });

        T.Case("agent: with the key locked at start it serves \"data locked\", writes its audit write-only, and starts fully when the key is back (B22)", async () =>
        {
            string dir = T.NewTempDir("agent-locked");
            var paths = new AppPaths(Path.Combine(dir, "data"));
            paths.EnsureCreated();
            using RecoveryKey rk = RecoveryKey.Create();
            var root = new SwitchableRoot(KeyFileProvider.Create(Path.Combine(dir, "root.key")));
            KeyRing.Create(paths.KeyRingFile, root, rk).Dispose();
            root.On = false;
            using KeyRing ring = KeyRing.Open(paths.KeyRingFile, root);
            T.Check(!ring.IsAvailable);
            string endpoint = Endpoint();
            var o = new AgentOptions { Mode = AgentMode.Foreground, DataDir = paths.BaseFolder, Endpoint = endpoint, Ring = ring, MapStaticAssets = false, UnlockRetry = TimeSpan.FromMilliseconds(200) };
            var state = new AgentState { Mode = o.Mode };
            using var stop = new CancellationTokenSource();
            Task<int> run = AgentRunner.RunAsync(o, new NoLifecycle(), stop.Token, state);
            await state.Serving.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            T.Check(state.Viewer is null);
            await using (AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                JsonObject? st = await c.SendAsync(Msg("status")).ConfigureAwait(false);
                T.Eq(st!["state"]!.GetValue<string>(), "locked");
                T.Eq((await c.SendAsync(Msg("launch")).ConfigureAwait(false))!["error"]!.GetValue<string>(), "data-locked");
            }
            T.Eq(Directory.GetFiles(Path.Combine(paths.BaseFolder, "audit"), "audit.locked-*.rec").Length, 1);
            root.On = true;
            for (int i = 0; i < 100 && state.Viewer is null; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            T.Require(state.Viewer is not null);
            await using (AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                T.Eq((await c.SendAsync(Msg("status")).ConfigureAwait(false))!["state"]!.GetValue<string>(), "running");
            }
            await stop.CancelAsync().ConfigureAwait(false);
            T.Eq(await run.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false), 0);
            var files = new ProtectedFiles(ring);
            IReadOnlyList<AuditEntry> chain = AuditLog.ReadEntries(paths.AuditFile, files);
            T.Check(chain.Any(e => e.Event == "audit.locked-segment") && chain.Any(e => e.Event == "key.unlocked") && chain.Any(e => e.Event == "agent.start"));
            T.Check(AuditLog.ReadLockedEntries(paths.AuditFile, files).Any(e => e.Event == "key.locked"));
            T.Check(AuditLog.Verify(paths.AuditFile, AuditKeys.UnderKeyRing(files), files).IsIntact);
        });

        T.Case("agent: settings written by a newer version stop the start, nothing changed (B11); not set up is said plainly", async () =>
        {
            string data = T.NewTempDir("agent-newer");
            var paths = new AppPaths(data);
            paths.EnsureCreated();
            TestKeys.Files.Write(paths.SettingsFile, SettingsStore.Kind, "settings", "{\"version\":2}"u8);
            byte[] before = File.ReadAllBytes(paths.SettingsFile);
            var o = new AgentOptions { Mode = AgentMode.Foreground, DataDir = data, Endpoint = Endpoint(), Ring = TestKeys.Ring, MapStaticAssets = false };
            T.Eq(await AgentRunner.RunAsync(o, new NoLifecycle(), CancellationToken.None).ConfigureAwait(false), 4);
            T.Check(File.ReadAllBytes(paths.SettingsFile).AsSpan().SequenceEqual(before));
            var none = new AgentOptions { Mode = AgentMode.Foreground, DataDir = T.NewTempDir("agent-none"), Endpoint = Endpoint(), MapStaticAssets = false };
            T.Eq(await AgentRunner.RunAsync(none, new NoLifecycle(), CancellationToken.None).ConfigureAwait(false), 3);
        });

        T.Case("agent: shutdown stops new transfers, gives running ones the drain time and marks the rest \"interrupted by agent stop\" (B10)", async () =>
        {
            using var jobs = new NetworkJobs();
            using var release = new SemaphoreSlim(0);
            NetworkJob quick = jobs.Start(NetworkJobKind.Retrieve, "PACS", "quick", null, 1, (j, ct) =>
            {
                release.Wait(ct);
                return NetworkJobState.Completed;
            }, null);
            NetworkJob slow = jobs.Start(NetworkJobKind.Send, "PACS", "slow", null, 1, (j, ct) =>
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
                return NetworkJobState.Cancelled;
            }, null);
            jobs.StopAccepting();
            bool refused = false;
            try
            {
                jobs.Start(NetworkJobKind.Retrieve, "PACS", "late", null, 1, (j, ct) => NetworkJobState.Completed, null);
            }
            catch (NetworkException)
            {
                refused = true;
            }
            T.Check(refused);
            release.Release();
            int interrupted = await jobs.DrainAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            T.Eq(interrupted, 1);
            T.Eq(quick.State, NetworkJobState.Completed);
            T.Eq(slow.State, NetworkJobState.Cancelled);
            T.Check(slow.Notes.Contains("interrupted by agent stop"));
        });

        T.Case("agent: the receiver's saved address is used while this computer has it; else the main LAN card's, never every interface (Q2, B4)", () =>
        {
            ListenCandidate[] here = [new(IPAddress.Parse("10.0.0.5"), "eth0", true), new(IPAddress.Parse("192.168.1.9"), "wlan0", false)];
            T.Eq(ListenAddresses.Resolve("192.168.1.9", here), ("192.168.1.9", (string?)null));
            T.Eq(ListenAddresses.Resolve("", here), ("", (string?)null)); // "every interface", chosen at install
            (string bind, string? why) = ListenAddresses.Resolve("172.16.0.3", here);
            T.Eq(bind, "10.0.0.5");
            T.Check(why is not null);
            (bind, why) = ListenAddresses.Resolve("172.16.0.3", []);
            T.Eq(bind, "127.0.0.1");
            T.Check(why is not null && bind.Length > 0);
            T.Eq(ListenAddresses.Resolve("127.0.0.1", []).Bind, "127.0.0.1");
            T.Note("this computer's main address: " + (ListenAddresses.MainLanAddress()?.ToString() ?? "none"));
        });

        T.Case("agent: key rotation re-wraps every app file under a new key, checks each, then destroys the earlier key (B24)", () =>
        {
            string dir = T.NewTempDir("agent-rotate");
            var paths = new AppPaths(Path.Combine(dir, "data"));
            paths.EnsureCreated();
            using RecoveryKey rk = RecoveryKey.Create();
            using KeyRing ring = KeyRing.Create(paths.KeyRingFile, KeyFileProvider.Create(Path.Combine(dir, "root.key")), rk);
            var files = new ProtectedFiles(ring);
            var settings = new SettingsStore(paths.SettingsFile, files);
            settings.Update(p => p.Theme = "light");
            settings.Update(p => p.Theme = "dark");
            Core.Platform.SecretStores.Protected(paths.SecretsFolder, files).Write("node1.password", "pw");
            new Core.Measure.AnnotationStore(paths.AnnotationFolder, "alice", files).SaveCalibration("1.2.3", 0.5);
            using (var a = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files, maxFileBytes: 2048))
            {
                for (int i = 0; i < 20; i++)
                {
                    a.Append("study.open", AuditOutcome.Success, new Dictionary<string, string> { ["n"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture) });
                }
            }
            IReadOnlyList<AppFile> all = AppFileCatalog.Enumerate(paths);
            T.Check(all.Count >= 8);
            T.Check(all.Any(f => f.Kind == "secret") && all.Any(f => f.Kind == "annotation") && all.Any(f => f.Kind == "audit") && all.Any(f => f.Kind == "audit-key"));
            using (RecoveryKey wrong = RecoveryKey.Create())
            {
                bool refused = false;
                try
                {
                    KeyRotation.Run(paths, ring, wrong);
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    refused = true;
                }
                T.Check(refused);
            }
            RotationResult r = KeyRotation.Run(paths, ring, rk);
            T.Check(r.Finished, string.Join("; ", r.Failed.Select(x => x.Path + ": " + x.Problem)));
            T.Eq(r.Files, all.Count);
            T.Eq(ring.KekVersion, 2);
            T.Eq(ring.PreviousVersions.Count, 0);
            T.Eq(new SettingsStore(paths.SettingsFile, files).Current.Theme, "dark");
            T.Eq(Core.Platform.SecretStores.Protected(paths.SecretsFolder, files).Read("node1.password"), "pw");
            T.Check(AuditLog.Verify(paths.AuditFile, AuditKeys.UnderKeyRing(files), files).IsIntact);
            T.Check(all.All(f => ring.IsCurrent(EnvelopeHeader.Parse(File.ReadAllBytes(f.Path)).KekWrapped.Span)));
            T.Check(KeyRing.VerifyRecovery(paths.KeyRingFile, rk)); // the printed recovery key still works
        });

        T.Case("agent: until the user-side import exists, only an admin may browse folders or import from the viewer; a refusal imports nothing and is audited (Q60)", async () =>
        {
            string data = T.NewTempDir("agent-import-admin");
            string dir = Path.Combine(data, "in");
            SampleData.WriteCtSeries(dir, SampleData.Patient("IMPORT^ADMIN", "IA1"), 2, 32);
            RunningViewer v = await ViewerHost.StartAsync(new HostOptions
            {
                DataDir = data,
                MapStaticAssets = false,
                Ring = TestKeys.Ring,
                PeerCheck = false,
                PerUserSettings = true,
            }).ConfigureAwait(false);
            await using (v.ConfigureAwait(false))
            {
                foreach (ViewerRole role in new[] { ViewerRole.Radiologist, ViewerRole.Technician, ViewerRole.Viewer })
                {
                    using (CurrentUser.Use(new SessionUser("u-" + role, "id-" + role, role)))
                    {
                        T.Check(!Siaara.Viewer.Web.ViewerRuntime.MayImport, role.ToString());
                        T.Eq(Siaara.Viewer.Web.ViewerRuntime.ImportRoots().Count, 0);
                        T.Eq(Siaara.Viewer.Web.ViewerRuntime.ImportSubFolders(data).Count, 0);
                        bool refused = false;
                        try
                        {
                            _ = v.Runtime.StartImport(new Core.Import.ImportRequest(dir));
                        }
                        catch (UnauthorizedAccessException)
                        {
                            refused = true;
                        }
                        T.Check(refused, role.ToString());
                        T.Check(v.Runtime.Import.Current is null);
                    }
                }
                T.Eq((await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "IA1" }).ConfigureAwait(false)).Rows.Count, 0);
                using (CurrentUser.Use(new SessionUser("carol", "u-carol", ViewerRole.Admin)))
                {
                    T.Check(Siaara.Viewer.Web.ViewerRuntime.MayImport);
                    T.Check(Siaara.Viewer.Web.ViewerRuntime.ImportRoots().Count > 0);
                    T.Check(Siaara.Viewer.Web.ViewerRuntime.ImportSubFolders(data).Count > 0);
                    await v.Runtime.StartImport(new Core.Import.ImportRequest(dir)).Completion.ConfigureAwait(false);
                }
                T.Eq((await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "IA1" }).ConfigureAwait(false)).Rows.Count, 1);
            }
            IReadOnlyList<AuditEntry> chain = AuditLog.ReadEntries(TestHost.AuditFile(data), TestKeys.Files);
            T.Eq(chain.Count(e => e.Event == "import.start" && e.Outcome == AuditOutcome.Failure), 3);
        });

        T.Case("agent: several users in one agent: own sessions, settings, annotations and jobs; machine settings and deletes for admins; sign-out ends only that user's sessions (B15-B19)", async () =>
        {
            string data = T.NewTempDir("agent-users");
            string dir = Path.Combine(data, "in");
            SampleData.WriteCtSeries(dir, SampleData.Patient("MULTI^USER", "MU1"), 2, 32);
            RunningViewer v = await ViewerHost.StartAsync(new HostOptions
            {
                DataDir = data,
                MapStaticAssets = false,
                Ring = TestKeys.Ring,
                PeerCheck = false,
                PerUserSettings = true,
            }).ConfigureAwait(false);
            await using (v.ConfigureAwait(false))
            {
                var alice = new SessionUser("alice", "u-alice", ViewerRole.Radiologist);
                var bob = new SessionUser("bob", "u-bob", ViewerRole.Viewer);
                var carol = new SessionUser("carol", "u-carol", ViewerRole.Admin);
                T.Check(!v.Security.PeerCheckOn);
                using HttpClient anon = TestHost.Client(v, cookie: false);
                async Task<string> LaunchAs(SessionUser u)
                {
                    using HttpResponseMessage r = await TestHost.PostLaunchAsync(anon, v.Security.IssueLaunch(TimeSpan.FromSeconds(60), u).Secret).ConfigureAwait(false);
                    T.Eq(r.StatusCode, HttpStatusCode.OK);
                    return TestHost.CookieFrom(r, v)!;
                }
                async Task<HttpStatusCode> GetWith(string cookie)
                {
                    using var get = new HttpRequestMessage(HttpMethod.Get, "/api/health");
                    get.Headers.Add("Cookie", v.Security.CookieName + "=" + cookie);
                    using HttpResponseMessage r = await anon.SendAsync(get).ConfigureAwait(false);
                    return r.StatusCode;
                }
                string aliceCookie = await LaunchAs(alice).ConfigureAwait(false);
                string aliceCookie2 = await LaunchAs(alice).ConfigureAwait(false);
                string bobCookie = await LaunchAs(bob).ConfigureAwait(false);
                T.Check(aliceCookie != aliceCookie2 && aliceCookie != bobCookie);

                // B17: personal settings per user; machine settings for admins only.
                using (CurrentUser.Use(alice))
                {
                    v.Runtime.UpdateSettings(p => p.Theme = "light");
                }
                T.Eq(v.Runtime.SettingsFor(alice).Current.Theme, "light");
                T.Eq(v.Runtime.SettingsFor(bob).Current.Theme, "dark");
                T.Eq(v.Runtime.Settings.Current.Theme, "dark");
                T.Check(File.Exists(Path.Combine(data, "users", "alice", "settings.enc")));
                using (CurrentUser.Use(bob))
                {
                    bool refused = false;
                    try
                    {
                        v.Runtime.UpdateSettings(p => p.StoreRoot = Path.Combine(data, "elsewhere"));
                    }
                    catch (UnauthorizedAccessException)
                    {
                        refused = true;
                    }
                    T.Check(refused);
                    refused = false;
                    try
                    {
                        v.Runtime.Network.Nodes.Save(new DimseNodeSetting { Name = "PACS", Host = "pacs.example.org", Port = 104, CalledAe = "PACS", CallingAe = "VIEWER" });
                    }
                    catch (UnauthorizedAccessException)
                    {
                        refused = true;
                    }
                    T.Check(refused);
                }
                T.Eq(v.Runtime.Settings.Current.StoreRoot, null);
                using (CurrentUser.Use(carol))
                {
                    v.Runtime.UpdateSettings(p => p.DecodedCacheMegabytes = 512);
                }
                T.Eq(v.Runtime.SettingsFor(bob).Current.DecodedCacheMegabytes, 512); // machine settings are shared

                // B17: annotations under the user's own folder.
                using (CurrentUser.Use(alice))
                {
                    v.Runtime.AnnotationsFor(alice).SaveCalibration("1.2.3", 0.5);
                }
                T.Check(Directory.Exists(Path.Combine(data, "annotations", "alice")) && !Directory.Exists(Path.Combine(data, "annotations", "bob")));
                T.Eq(v.Runtime.AnnotationsFor(bob).Load("1.2.3", 0).CalibrationMmPerPixel, null);

                // Q17: deleting is for admins; a refusal deletes nothing and is audited.
                await v.Runtime.Import.Start(new Core.Import.ImportRequest(dir)).Completion.ConfigureAwait(false);
                StudyRow row = (await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "MU1" }).ConfigureAwait(false)).Rows.Single();
                using (CurrentUser.Use(alice))
                {
                    bool refused = false;
                    try
                    {
                        await v.Runtime.DeleteStudyAsync(row).ConfigureAwait(false);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        refused = true;
                    }
                    T.Check(refused);
                }
                T.Eq((await v.Runtime.Store.QueryStudiesAsync(new StudyQuery { Text = "MU1" }).ConfigureAwait(false)).Rows.Count, 1);

                // B19: a job belongs to who started it; others do not see or cancel it; an admin does both.
                using var hold = new SemaphoreSlim(0);
                NetworkJob job;
                using (CurrentUser.Use(alice))
                {
                    job = v.Runtime.Network.Jobs.Start(NetworkJobKind.Retrieve, "PACS", "alice's retrieve", null, 1, (j, ct) =>
                    {
                        hold.Wait(ct);
                        return NetworkJobState.Completed;
                    }, null);
                }
                T.Eq(job.Owner?.UserId, "u-alice");
                T.Check(v.Runtime.Network.Jobs.SnapshotFor(alice).Contains(job) && !v.Runtime.Network.Jobs.SnapshotFor(bob).Contains(job));
                T.Check(v.Runtime.Network.Jobs.SnapshotFor(carol).Contains(job));
                T.Check(job.CanBeCancelledBy(alice) && !job.CanBeCancelledBy(bob) && job.CanBeCancelledBy(carol));
                hold.Release();
                await job.Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                // B17: a viewer session is its user's; another user's socket does not attach to it.
                ViewerSession mine;
                using (CurrentUser.Use(alice))
                {
                    mine = await v.Runtime.OpenStudyAsync(row.StudyInstanceUid).ConfigureAwait(false);
                }
                T.Eq(mine.User?.UserId, "u-alice");
                (System.Net.WebSockets.ClientWebSocket? theirs, HttpStatusCode refusedCode) = await TestHost.ConnectAsync(v, mine.Id, cookie: true, v.Security.Origin, cookieValue: bobCookie).ConfigureAwait(false);
                T.Check(theirs is null);
                T.Eq(refusedCode, HttpStatusCode.NotFound);
                (System.Net.WebSockets.ClientWebSocket? own, HttpStatusCode _) = await TestHost.ConnectAsync(v, mine.Id, cookie: true, v.Security.Origin, cookieValue: aliceCookie).ConfigureAwait(false);
                T.Check(own is not null);
                own?.Dispose();

                // B18: signing out ends every session of that user and nobody else's.
                using (CurrentUser.Use(alice))
                {
                    v.Runtime.SignOut(v.Security);
                }
                T.Eq(await GetWith(aliceCookie).ConfigureAwait(false), HttpStatusCode.Forbidden);
                T.Eq(await GetWith(aliceCookie2).ConfigureAwait(false), HttpStatusCode.Forbidden);
                T.Eq(await GetWith(bobCookie).ConfigureAwait(false), HttpStatusCode.OK);
                T.Check(v.Runtime.Sessions.Get(mine.Id) is null);
            }
            // B17: audit lines name the OS user and the role used.
            IReadOnlyList<AuditEntry> lines = AuditLog.ReadEntries(TestHost.AuditFile(data), TestKeys.Files);
            AuditEntry themed = lines.Single(e => e.Event == "settings.change" && e.Outcome == AuditOutcome.Success && e.User == "os:alice");
            T.Eq(themed.Role, "radiologist");
            T.Check(lines.Any(e => e.Event == "settings.change" && e.Outcome == AuditOutcome.Failure && e.User == "os:bob" && e.Role == "viewer"));
            T.Check(lines.Any(e => e.Event == "study.delete" && e.Outcome == AuditOutcome.Failure && e.User == "os:alice"));
            T.Check(lines.Any(e => e.Event == "session.launch" && e.User == "os:bob" && e.Role == "viewer"));
            T.Check(lines.Any(e => e.Event == "session.signout" && e.User == "os:alice"));
            T.Check(lines.Any(e => e.Event == "study.open" && e.User == "os:alice"));
        });

        T.Case("launcher: asks the first agent that answers for a token and opens a session with it; says plainly when the agent is not running, refuses or is locked (B13)", async () =>
        {
            var mine = new AppPaths(T.NewTempDir("launcher-user"));
            string gone = Endpoint(); // nothing listens here
            Launcher.Program.LaunchResult none = await Launcher.Program.LaunchAsync(mine, [gone], TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            T.Eq(none.Code, 5);
            T.Check(none.Message.Contains("not running", StringComparison.Ordinal) && none.Message.Contains("siaara", StringComparison.OrdinalIgnoreCase));

            string data = T.NewTempDir("launcher-agent");
            string endpoint = Endpoint();
            var o = new AgentOptions { Mode = AgentMode.Foreground, DataDir = data, Endpoint = endpoint, Ring = TestKeys.Ring, MapStaticAssets = false };
            var state = new AgentState { Mode = o.Mode };
            using var stop = new CancellationTokenSource();
            Task<int> run = AgentRunner.RunAsync(o, new NoLifecycle(), stop.Token, state);
            await state.Serving.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Launcher.Program.LaunchResult ok = await Launcher.Program.LaunchAsync(mine, [gone, endpoint], TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            T.Eq(ok.Code, 0);
            using (HttpClient anon = TestHost.Client(state.Viewer!, cookie: false))
            using (HttpResponseMessage r = await TestHost.PostLaunchAsync(anon, ok.Secret!).ConfigureAwait(false))
            {
                T.Eq(r.StatusCode, HttpStatusCode.OK);
            }
            // The launch page is owner-only, in the user's own folder, and holds no address with the secret in it.
            using (var pages = new Launcher.LaunchPages(mine.LaunchFolder))
            {
                string page = pages.Write(ok.Endpoint!, ok.Secret!);
                T.Check(page.StartsWith(mine.LaunchFolder, StringComparison.Ordinal));
                if (!OperatingSystem.IsWindows())
                {
                    T.Eq(File.GetUnixFileMode(page), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                T.Eq(Launcher.LaunchPages.Lifetime, TimeSpan.FromSeconds(60));
            }
            await stop.CancelAsync().ConfigureAwait(false);
            T.Eq(await run.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false), 0);

            // Service mode, and this account is in no SIAARA group: refused with the reason.
            string svcEndpoint = Endpoint();
            var svc = new AgentOptions { Mode = AgentMode.Foreground, DataDir = T.NewTempDir("launcher-svc"), Endpoint = svcEndpoint, Ring = TestKeys.Ring, MapStaticAssets = false,
                RolesForTests = _ => ViewerRole.None };
            var svcState = new AgentState { Mode = svc.Mode };
            using var stop2 = new CancellationTokenSource();
            Task<int> run2 = AgentRunner.RunAsync(svc, new NoLifecycle(), stop2.Token, svcState);
            await svcState.Serving.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Launcher.Program.LaunchResult refused = await Launcher.Program.LaunchAsync(mine, [svcEndpoint], TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            T.Eq(refused.Code, 6);
            await stop2.CancelAsync().ConfigureAwait(false);
            await run2.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        });
    }
}
