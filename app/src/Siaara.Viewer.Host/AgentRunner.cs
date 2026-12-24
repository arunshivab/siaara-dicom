// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Core.Toolkit;
using Siaara.Viewer.Host.Os;

namespace Siaara.Viewer.Host;

/// <summary>How to run the agent.</summary>
internal sealed record AgentOptions
{
    /// <summary>Run mode (Q31; D1 service).</summary>
    public AgentMode Mode { get; init; } = AgentMode.Foreground;

    /// <summary>Data folder override (per-user and foreground; tests); null = the mode's default.</summary>
    public string? DataDir { get; init; }

    /// <summary>Store folder override.</summary>
    public string? StoreRoot { get; init; }

    /// <summary>IPC endpoint override (tests).</summary>
    public string? Endpoint { get; init; }

    /// <summary>The key ring, already open (tests); null = opened from the data folder.</summary>
    public KeyRing? Ring { get; init; }

    /// <summary>Map static web assets (false in tests).</summary>
    public bool MapStaticAssets { get; init; } = true;

    /// <summary>Echo the app log to standard error.</summary>
    public bool Verbose { get; init; }

    /// <summary>How often a locked key ring is tried again.</summary>
    public TimeSpan UnlockRetry { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Tests: roles without OS groups.</summary>
    public Func<CallerIdentity, ViewerRole>? RolesForTests { get; init; }

    /// <summary>The data folders of this run.</summary>
    public AppPaths Paths => Mode == AgentMode.Service && DataDir is null ? AppPaths.ForMachine()
        : DataDir is null ? AppPaths.ForCurrentUser() : new AppPaths(DataDir);
}

/// <summary>A running agent's state for the IPC handler and tests.</summary>
internal sealed class AgentState
{
    /// <summary>The web side, once the key ring is open.</summary>
    public RunningViewer? Viewer { get; set; }

    /// <summary>Why the data is locked, or null.</summary>
    public string? LockedReason { get; set; }

    /// <summary>Run mode.</summary>
    public AgentMode Mode { get; init; }

    /// <summary>Install type.</summary>
    public InstallType InstallType { get; set; }

    /// <summary>When the agent started.</summary>
    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    /// <summary>Set once the agent serves (tests wait on it).</summary>
    public TaskCompletionSource Serving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The IPC endpoint.</summary>
    public string Endpoint { get; set; } = "";
}

/// <summary>
/// The background agent (M3 Step 1, sections 1 and 2): opens the key ring (or waits for it, writing write-only, B22),
/// starts the store, receiver, jobs and the local web page (B1, B12), serves the local socket (B14, A2), tells the service
/// manager how it is doing (B7), keeps the watchdog fed while it is healthy (D4), and stops in the order of B10.
/// </summary>
internal static class AgentRunner
{
    /// <summary>Runs until <paramref name="stop"/> is cancelled.</summary>
    /// <param name="o">Options.</param>
    /// <param name="life">The service manager.</param>
    /// <param name="stop">Stop request.</param>
    /// <param name="state">State shared with the caller (tests), or null.</param>
    /// <returns>Exit code (0 clean, 3 not set up, 4 a newer format, 1 failure).</returns>
    public static async Task<int> RunAsync(AgentOptions o, IAgentLifecycle life, CancellationToken stop, AgentState? state = null)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(life);
        AppPaths paths = o.Paths;
        state ??= new AgentState { Mode = o.Mode };
        KeyRing ring;
        try
        {
            // Disposed in the finally below (when opened here).
#pragma warning disable CA2000
            ring = o.Ring ?? KeySetup.Open(paths);
#pragma warning restore CA2000
        }
        catch (FileNotFoundException)
        {
            OsLog.Write(OsLogLevel.Error, "SIAARA is not set up in " + paths.BaseFolder + " (no key ring); run the install first");
            return 3;
        }
        catch (NotSupportedException e)
        {
            OsLog.Write(OsLogLevel.Error, "not started: " + e.Message);
            return 4;
        }
        try
        {
            paths.EnsureCreated();
            AppLog.Open(paths.LogFolder, ring);
            AppLog.EchoToConsole = o.Verbose;
            AppLog.AttachToolkit();
            string endpoint = o.Endpoint ?? AgentProtocol.EndpointFor(o.Mode, paths);
            state.Endpoint = endpoint;
            var access = new AgentAccess(o.Mode, InstallType.Standard, LocalAccounts.Current()) { RolesForTests = o.RolesForTests };
            var handler = new AgentHandler(state, o);

            if (!ring.IsAvailable && !await WaitForKeyAsync(o, paths, ring, state, access, handler, endpoint, life, stop).ConfigureAwait(false))
            {
                return 0; // stopped while locked
            }

            RunningViewer viewer;
            try
            {
                // Disposed by the await using below.
#pragma warning disable CA2000
                viewer = await ViewerHost.StartAsync(new HostOptions
                {
                    DataDir = paths.BaseFolder,
                    StoreRoot = o.StoreRoot,
                    MapStaticAssets = o.MapStaticAssets,
                    Verbose = o.Verbose,
                    Ring = ring,
                    // B15: in service mode the user comes from the agent's socket, not from the TCP peer; B17 per-user settings.
                    PeerCheck = o.Mode != AgentMode.Service,
                    PerUserSettings = o.Mode == AgentMode.Service,
                }).ConfigureAwait(false);
#pragma warning restore CA2000
            }
            catch (NotSupportedException e)
            {
                // B11: a newer store, settings or file format: nothing is changed and the agent does not start.
                OsLog.Write(OsLogLevel.Error, "not started: " + e.Message);
                return 4;
            }
            await using (viewer.ConfigureAwait(false))
            {
                state.Viewer = viewer;
                state.LockedReason = null;
                AgentSetting agent = viewer.Runtime.Settings.Current.Agent;
                state.InstallType = agent.InstallType;
                access = access with { InstallType = agent.InstallType };
                viewer.Runtime.Network.Scp.AddressFellBack += (_, e) => OsLog.Write(OsLogLevel.Warning, "receiver address fall-back: " + e.Reason);
                AgentIpcServer ipc = StartIpc(endpoint, access, handler, viewer.Runtime.Audit);
                await using (ipc.ConfigureAwait(false))
                {
                    viewer.Runtime.Audit.Append("agent.start", AuditOutcome.Success, new Dictionary<string, string>
                    {
                        ["mode"] = o.Mode.ToString().ToLowerInvariant(),
                        ["installType"] = agent.InstallType.ToString(),
                        ["keyStore"] = ring.RootKeyId,
                        ["version"] = typeof(AgentRunner).Assembly.GetName().Version?.ToString() ?? "",
                    });
                    OsLog.Write(OsLogLevel.Info, "started (" + o.Mode.ToString().ToLowerInvariant() + " mode)");
                    life.Ready();
                    state.Serving.TrySetResult();
                    await WatchAsync(viewer, life, stop).ConfigureAwait(false);

                    // B10: no new launches or jobs; the receiver stops; running jobs get the drain time; the rest are
                    // cancelled; then the store closes (when the viewer is disposed below).
                    life.Stopping();
                    OsLog.Write(OsLogLevel.Info, "stopping");
                }
                int interrupted = await viewer.Runtime.Network.ShutdownAsync(TimeSpan.FromSeconds(Math.Max(0, agent.DrainSeconds))).ConfigureAwait(false);
                viewer.Runtime.Audit.Append("agent.stop", AuditOutcome.Success, new Dictionary<string, string>
                {
                    ["interrupted"] = interrupted.ToString(CultureInfo.InvariantCulture),
                    ["drainSeconds"] = agent.DrainSeconds.ToString(CultureInfo.InvariantCulture),
                });
            }
            OsLog.Write(OsLogLevel.Info, "stopped");
            return 0;
        }
        finally
        {
            AppLog.Close();
            if (o.Ring is null)
            {
                ring.Dispose();
            }
        }
    }

    private static AgentIpcServer StartIpc(string endpoint, AgentAccess access, IAgentRequestHandler handler, AuditLog audit)
    {
        AgentIpcServer ipc;
        if (OperatingSystem.IsWindows())
        {
            ipc = AgentIpcServer.StartPipe(endpoint, access, handler);
        }
        else if (OperatingSystem.IsMacOS() && access.Mode == AgentMode.Service && LaunchdSockets.Activate() is { } launchd)
        {
            // Q47: launchd made the socket (path, mode 0660, group siaara-agent) from the daemon's plist.
            ipc = AgentIpcServer.ServeUnix(launchd, LaunchdSockets.Path, access, handler);
        }
        else
        {
            ipc = AgentIpcServer.StartUnix(endpoint, access, handler);
        }
        ipc.Refused += (_, e) => audit.Alert("ipc-" + e.Refusal.Kind, e.Refusal.Caller is null ? null
            : new Dictionary<string, string> { ["user"] = e.Refusal.Caller.AuditName });
        return ipc;
    }

    // The key ring is locked at start (vault or TPM unavailable, passphrase not given): the agent runs, writes its log
    // and audit write-only (B22), answers "data locked", and tries again until the key is back or it is stopped.
    private static async Task<bool> WaitForKeyAsync(AgentOptions o, AppPaths paths, KeyRing ring, AgentState state, AgentAccess access,
        IAgentRequestHandler handler, string endpoint, IAgentLifecycle life, CancellationToken stop)
    {
        state.LockedReason = ring.LockedReason ?? "the key store is not available";
        OsLog.Write(OsLogLevel.Warning, "the data is locked: " + state.LockedReason);
        var files = new ProtectedFiles(ring);
        using var audit = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files);
        audit.Append("key.locked", AuditOutcome.Failure, null, state.LockedReason);
        AgentIpcServer ipc = StartIpc(endpoint, access, handler, audit);
        await using (ipc.ConfigureAwait(false))
        {
            life.Ready();
            state.Serving.TrySetResult();
            TimeSpan? beat = SystemdNotify.WatchdogInterval;
            DateTime nextTry = DateTime.UtcNow + o.UnlockRetry;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(beat is TimeSpan b && b < o.UnlockRetry ? b : o.UnlockRetry, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                life.Alive();
                if (DateTime.UtcNow < nextTry)
                {
                    continue;
                }
                nextTry = DateTime.UtcNow + o.UnlockRetry;
                if (ring.TryUnlock())
                {
                    OsLog.Write(OsLogLevel.Info, "the key is available again; starting");
                    break;
                }
            }
        }
        if (stop.IsCancellationRequested)
        {
            return false;
        }
        audit.TryUnlock();
        audit.Append("key.unlocked", AuditOutcome.Success);
        return true;
    }

    // Until stop: feed the watchdog while the agent is healthy (the toolkit answers within 5 s), D4.
    private static async Task WatchAsync(RunningViewer viewer, IAgentLifecycle life, CancellationToken stop)
    {
        TimeSpan beat = SystemdNotify.WatchdogInterval ?? TimeSpan.FromSeconds(15);
        while (true)
        {
            try
            {
                await Task.Delay(beat, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (await HealthyAsync(viewer).ConfigureAwait(false))
            {
                life.Alive();
            }
            else
            {
                AppLog.Warn("agent", "health check failed; the watchdog is not fed");
            }
        }
    }

    /// <summary>The agent's health: the toolkit's worker answers within 5 seconds.</summary>
    /// <param name="viewer">The running viewer.</param>
    /// <returns>True when healthy.</returns>
    public static async Task<bool> HealthyAsync(RunningViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(viewer);
        try
        {
            Task<bool> probe = viewer.Runtime.Scheduler.RunAsync(WorkPool.Interactive, _ => Tk.AbiMatches);
            return await probe.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Answers the local socket's messages (M3 Step 1, A2).</summary>
internal sealed class AgentHandler(AgentState state, AgentOptions options) : IAgentRequestHandler
{
    /// <summary>A launch token from the socket is single use and expires after 60 s (B15, B16).</summary>
    public static readonly TimeSpan LaunchLifetime = TimeSpan.FromSeconds(60);

    private readonly AgentImport _import = new();

    public async Task<JsonObject> HandleAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RunningViewer? v = state.Viewer;
        switch (request.Type)
        {
            case "hello":
            {
                JsonObject r = AgentProtocol.Ok("hello");
                r["agent"] = typeof(AgentHandler).Assembly.GetName().Version?.ToString() ?? "";
                r["protocol"] = new JsonArray(AgentProtocol.Version);
                r["mode"] = options.Mode.ToString().ToLowerInvariant();
                r["user"] = request.Caller.UserName;
                r["role"] = RoleGroups.Name(request.Role);
                return r;
            }
            case "health":
            {
                JsonObject r = AgentProtocol.Ok("health");
                r["healthy"] = v is not null && await AgentRunner.HealthyAsync(v).ConfigureAwait(false);
                r["locked"] = state.LockedReason is not null;
                return r;
            }
            case "status":
                return Status(v);
            case "launch":
                if (v is null)
                {
                    return AgentProtocol.Error("data-locked", "The SIAARA data is locked: " + state.LockedReason + ". Ask an administrator.");
                }
                return Launch(v, request);
            case "receiver.on":
            case "receiver.off":
            case "set-address":
            case "jobs.cancel":
                return v is null ? AgentProtocol.Error("data-locked", "The SIAARA data is locked: " + state.LockedReason + ".") : Admin(v, request);
            case { } t when AgentImport.Handles(t):
                return v is null ? AgentProtocol.Error("data-locked", "The SIAARA data is locked: " + state.LockedReason + ".")
                    : await _import.HandleAsync(v, request, cancellationToken).ConfigureAwait(false);
            default:
                return AgentProtocol.Error("unknown-message", "Unknown message.");
        }
    }

    private JsonObject Status(RunningViewer? v)
    {
        JsonObject r = AgentProtocol.Ok("status");
        r["state"] = v is null ? "locked" : "running";
        r["mode"] = options.Mode.ToString().ToLowerInvariant();
        r["since"] = state.StartedUtc.ToString("O", CultureInfo.InvariantCulture);
        if (state.LockedReason is not null)
        {
            r["locked"] = state.LockedReason;
        }
        if (v is not null)
        {
            ScpSetting scp = v.Runtime.Network.Nodes.Current.Scp;
            ScpService rs = v.Runtime.Network.Scp;
            r["receiver"] = new JsonObject
            {
                ["enabled"] = scp.Enabled,
                ["running"] = rs.BoundAddress is not null,
                ["ae"] = scp.AeTitle,
                ["port"] = scp.Port,
                ["savedAddress"] = scp.BindAddress.Length == 0 ? "every interface" : scp.BindAddress,
                ["address"] = rs.BoundAddress is null ? null : rs.BoundAddress.Length == 0 ? "every interface" : rs.BoundAddress,
                ["lastError"] = rs.LastError,
            };
            r["jobs"] = v.Runtime.Network.Jobs.ActiveCount;
            r["web"] = new JsonObject { ["port"] = v.Port };
        }
        return r;
    }

    private static JsonObject Launch(RunningViewer v, AgentRequest request)
    {
        // B15: the token opens a session of this OS user, with the role worked out from their groups now.
        Web.Security.LaunchTicket t = v.Security.IssueLaunch(LaunchLifetime, SessionUser.From(request.Caller, request.Role));
        v.Runtime.Audit.Append("launch.issued", AuditOutcome.Success, new Dictionary<string, string>
        {
            ["user"] = request.Caller.AuditName,
            ["role"] = RoleGroups.Name(request.Role),
        });
        JsonObject r = AgentProtocol.Ok("launch");
        r["endpoint"] = t.Endpoint.AbsoluteUri;
        r["secret"] = t.Secret;
        r["expiresInSeconds"] = (int)LaunchLifetime.TotalSeconds;
        return r;
    }

    private static JsonObject Admin(RunningViewer v, AgentRequest request)
    {
        var fields = new Dictionary<string, string> { ["user"] = request.Caller.AuditName, ["role"] = RoleGroups.Name(request.Role) };
        ScpService scp = v.Runtime.Network.Scp;
        try
        {
            switch (request.Type)
            {
                case "receiver.on":
                case "receiver.off":
                {
                    ScpSetting s = v.Runtime.Network.Nodes.Current.Scp;
                    s.Enabled = request.Type == "receiver.on";
                    scp.Apply(s);
                    v.Runtime.Audit.Append(request.Type, AuditOutcome.Success, fields);
                    return AgentProtocol.Ok(request.Type);
                }
                case "set-address":
                {
                    string address = request.Body["address"]?.GetValue<string>() ?? "";
                    address = address == "every" ? "" : address.Trim();
                    if (address.Length > 0 && !ListenAddresses.Candidates().Any(c => c.Address.ToString() == address) && address != "127.0.0.1")
                    {
                        return AgentProtocol.Error("bad-request", "That address is not on this computer. Use one of: "
                            + string.Join(", ", ListenAddresses.Candidates().Select(c => c.Address.ToString() + (c.IsMain ? " (main)" : ""))) + ", or \"every\".");
                    }
                    ScpSetting s = v.Runtime.Network.Nodes.Current.Scp;
                    s.BindAddress = address;
                    scp.Apply(s);
                    fields["address"] = address.Length == 0 ? "every interface" : address;
                    v.Runtime.Audit.Append("receiver.set-address", AuditOutcome.Success, fields);
                    return AgentProtocol.Ok(request.Type);
                }
                case "jobs.cancel":
                {
                    string id = request.Body["id"]?.GetValue<string>() ?? "";
                    NetworkJob? job = v.Runtime.Network.Jobs.Snapshot().FirstOrDefault(j => j.Id == id);
                    if (job is null || job.IsFinished)
                    {
                        return AgentProtocol.Error("bad-request", "No running job with that id.");
                    }
                    job.Cancel();
                    fields["job"] = id;
                    v.Runtime.Audit.Append("job.cancel_by_admin", AuditOutcome.Success, fields);
                    return AgentProtocol.Ok(request.Type);
                }
                default:
                    return AgentProtocol.Error("unknown-message", "Unknown message.");
            }
        }
        catch (Exception e) when (e is NetworkException or NodeValidationException or InvalidOperationException)
        {
            v.Runtime.Audit.Append(request.Type, AuditOutcome.Failure, fields, e.Message);
            return AgentProtocol.Error("failed", e.Message);
        }
    }
}
