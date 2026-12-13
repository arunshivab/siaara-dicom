// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Text;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;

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
        : Path.Combine(T.NewTempDir("ipc"), "agent.sock");

    private static AgentIpcServer Start(string endpoint, AgentAccess access, IAgentRequestHandler handler) =>
        OperatingSystem.IsWindows() ? AgentIpcServer.StartPipe(endpoint, access, handler) : AgentIpcServer.StartUnix(endpoint, access, handler);

    private static JsonObject Msg(string type) => new() { ["type"] = type };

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
    }
}
