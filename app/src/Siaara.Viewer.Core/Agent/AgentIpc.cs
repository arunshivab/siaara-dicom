// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Logging;

namespace Siaara.Viewer.Core.Agent;

/// <summary>How the agent runs (Q31; M3 Step 1, B1, D1).</summary>
public enum AgentMode
{
    /// <summary>System service (default): users are identified by the OS and their SIAARA groups.</summary>
    Service = 0,

    /// <summary>Per-user agent: only the user it runs as may connect; that user is its admin.</summary>
    User = 1,

    /// <summary>Foreground (<c>run</c>, tests and containers): as per-user.</summary>
    Foreground = 2,
}

/// <summary>The local IPC protocol v1 (M3 Step 1, A2): one JSON object per line (UTF-8, '\n'), at most 64 KiB.</summary>
public static class AgentProtocol
{
    /// <summary>Protocol version.</summary>
    public const int Version = 1;

    /// <summary>Largest message in bytes, line break included.</summary>
    public const int MaxMessageBytes = 64 * 1024;

    /// <summary>Windows pipe name (\\.\pipe\SiaaraAgent).</summary>
    public const string PipeName = "SiaaraAgent";

    /// <summary>Messages every connected user may send.</summary>
    public static IReadOnlySet<string> UserMessages { get; } = new HashSet<string>(StringComparer.Ordinal) { "hello", "launch", "status", "health" };

    /// <summary>Messages only an Admin may send.</summary>
    public static IReadOnlySet<string> AdminMessages { get; } = new HashSet<string>(StringComparer.Ordinal) { "receiver.on", "receiver.off", "jobs.cancel", "set-address" };

    /// <summary>True for a message only a SIAARA admin may send: <see cref="AdminMessages"/> and every import message but
    /// "import.status" (D10: nothing is imported without an admin).</summary>
    /// <param name="type">Message type.</param>
    /// <returns>Admin only.</returns>
    public static bool IsAdminMessage(string type) =>
        AdminMessages.Contains(type ?? "") || (type is not null && type.StartsWith("import.", StringComparison.Ordinal) && type != "import.status");

    /// <summary>The service-mode socket path (Linux /run/siaara/agent.sock, macOS /var/run/siaara/agent.sock).</summary>
    /// <returns>The path.</returns>
    public static string ServiceSocketPath() => OperatingSystem.IsMacOS() ? LaunchdSockets.Path : "/run/siaara/agent.sock";

    /// <summary>
    /// The endpoint of an agent: the service's socket or pipe, or the per-user agent's (the user's runtime folder, or the
    /// data folder, for the socket; "SiaaraAgent-" and a hash of the user's SID for the pipe).
    /// </summary>
    /// <param name="mode">Run mode.</param>
    /// <param name="paths">The data folders (per-user and foreground modes).</param>
    /// <returns>The socket path or pipe name.</returns>
    public static string EndpointFor(AgentMode mode, Settings.AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (mode == AgentMode.Service)
        {
            return OperatingSystem.IsWindows() ? PipeName : ServiceSocketPath();
        }
        if (OperatingSystem.IsWindows())
        {
            string sid = LocalAccounts.Current().UserId;
            return PipeName + "-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..16];
        }
        string? runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string path = !string.IsNullOrEmpty(runtime) && Path.IsPathRooted(runtime) && paths.BaseFolder == Settings.AppPaths.ForCurrentUser().BaseFolder
            ? Path.Combine(runtime, "siaara", "agent.sock")
            : Path.Combine(paths.BaseFolder, "agent.sock");
        // A unix socket path is at most 104 bytes on macOS (108 on Linux): a long data folder gets a private folder in /tmp.
        return Encoding.UTF8.GetByteCount(path) <= MaxSocketPathBytes ? path
            : Path.Combine("/tmp", "siaara-" + LocalAccounts.CurrentUid().ToString(System.Globalization.CultureInfo.InvariantCulture), "agent.sock");
    }

    /// <summary>The longest unix socket path used (macOS allows 104 bytes).</summary>
    public const int MaxSocketPathBytes = 100;

    /// <summary>A success response.</summary>
    /// <param name="type">The request type it answers.</param>
    /// <returns>The object to fill.</returns>
    public static JsonObject Ok(string type) => new() { ["v"] = Version, ["ok"] = true, ["type"] = type };

    /// <summary>An error response.</summary>
    /// <param name="code">"bad-request", "too-large", "unknown-message", "unsupported-version", "forbidden", "unavailable", "failed".</param>
    /// <param name="message">Plain words.</param>
    /// <returns>The object.</returns>
    public static JsonObject Error(string code, string message) => new() { ["v"] = Version, ["ok"] = false, ["error"] = code, ["message"] = message };
}

/// <summary>A request from a connected caller.</summary>
/// <param name="Type">Message type.</param>
/// <param name="Body">The whole message.</param>
/// <param name="Caller">Who sent it, as the OS says.</param>
/// <param name="Role">The caller's role, worked out at this connection.</param>
public sealed record AgentRequest(string Type, JsonObject Body, CallerIdentity Caller, ViewerRole Role);

/// <summary>Answers requests (the agent).</summary>
public interface IAgentRequestHandler
{
    /// <summary>Answers a request that passed the protocol and role checks.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The response (<see cref="AgentProtocol.Ok"/> or <see cref="AgentProtocol.Error"/>).</returns>
    Task<JsonObject> HandleAsync(AgentRequest request, CancellationToken cancellationToken);
}

/// <summary>A refused connection or message, for the audit log.</summary>
/// <param name="Caller">The caller, when it could be identified.</param>
/// <param name="Kind">"not-a-siaara-user", "other-user", "unidentified", "too-large", "unknown-message", "forbidden", "bad-request".</param>
public sealed record AgentRefusal(CallerIdentity? Caller, string Kind);

/// <summary>Who may connect and with which role.</summary>
/// <param name="Mode">Run mode.</param>
/// <param name="InstallType">Install type (service mode).</param>
/// <param name="Owner">The account the agent runs as (per-user and foreground modes: the only one allowed, as Admin).</param>
public sealed record AgentAccess(AgentMode Mode, InstallType InstallType, CallerIdentity Owner)
{
    /// <summary>Tests only: roles for callers without creating OS groups.</summary>
    internal Func<CallerIdentity, ViewerRole>? RolesForTests { get; init; }

    /// <summary>The caller's role: service mode from the SIAARA groups (B2a, B14), otherwise Admin for the owner and None for anyone else.</summary>
    /// <param name="caller">The caller.</param>
    /// <returns>The role.</returns>
    public ViewerRole RoleOf(CallerIdentity caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (RolesForTests is not null)
        {
            return RolesForTests(caller);
        }
        if (Mode == AgentMode.Service)
        {
            return RoleGroups.Resolve(caller.Groups, InstallType, OperatingSystem.IsWindows());
        }
        return string.Equals(caller.UserId, Owner.UserId, StringComparison.Ordinal) ? ViewerRole.Admin : ViewerRole.None;
    }
}

/// <summary>
/// The agent's local socket (M3 Step 1, B14, A2): a unix socket (Linux, macOS) or a named pipe (Windows) that tells the
/// agent who the caller is. Each connection is identified once, its role worked out from the OS groups at that moment,
/// and then any number of messages are answered in turn. Anything that does not follow the protocol is refused and
/// reported (<see cref="Refused"/>).
/// </summary>
public sealed class AgentIpcServer : IAsyncDisposable
{
    /// <summary>Connections served at once; more wait in the OS's queue.</summary>
    public const int MaxConnections = 16;

    /// <summary>A connection with no complete message for this long is closed.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    private readonly AgentAccess _access;
    private readonly IAgentRequestHandler _handler;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    private readonly Socket? _listener;
    private readonly string? _socketPath;
    private readonly string? _pipeName;
    private Task _loop = Task.CompletedTask;

    private AgentIpcServer(AgentAccess access, IAgentRequestHandler handler, Socket? listener, string? socketPath, string? pipeName)
    {
        _access = access;
        _handler = handler;
        _listener = listener;
        _socketPath = socketPath;
        _pipeName = pipeName;
    }

    /// <summary>Raised for each refused connection or message.</summary>
    public event EventHandler<AgentRefusalEventArgs>? Refused;

    /// <summary>Where it listens (socket path or pipe name).</summary>
    public string Endpoint => _socketPath ?? _launchdPath ?? @"\\.\pipe\" + _pipeName;

    /// <summary>
    /// Listens on a unix socket. A stale socket file (no agent behind it) is replaced; a live one means another agent
    /// runs and start fails. Mode 0660 with the <see cref="RoleGroups.UnixSocketGroup"/> group in service mode (when the
    /// group exists), 0600 otherwise.
    /// </summary>
    /// <param name="path">Socket path.</param>
    /// <param name="access">Who may connect.</param>
    /// <param name="handler">The agent.</param>
    /// <returns>The running server.</returns>
    [UnsupportedOSPlatform("windows")]
    public static AgentIpcServer StartUnix(string path, AgentAccess access, IAgentRequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(handler);
        string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        if (!Directory.Exists(dir))
        {
            // Service: others pass through to the socket (its own mode and group decide); per-user: the owner only.
            Directory.CreateDirectory(dir, access.Mode == AgentMode.Service
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (File.Exists(path))
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                probe.Connect(new UnixDomainSocketEndPoint(path));
                throw new IOException("Another SIAARA agent is already running (" + path + ").");
            }
            catch (SocketException)
            {
                File.Delete(path); // stale: nobody answers
            }
        }
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            s.Bind(new UnixDomainSocketEndPoint(path));
            bool shared = access.Mode == AgentMode.Service;
            File.SetUnixFileMode(path, shared ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (shared && LocalAccounts.GroupId(RoleGroups.UnixSocketGroup) is uint gid)
            {
                LocalAccounts.SetGroup(path, gid);
            }
            s.Listen(MaxConnections);
        }
        catch
        {
            s.Dispose();
            throw;
        }
        var server = new AgentIpcServer(access, handler, s, path, null);
        server._loop = server.AcceptUnixAsync();
        return server;
    }

    /// <summary>
    /// Serves a unix socket that is already listening (macOS: the one launchd created for the daemon, see
    /// <see cref="LaunchdSockets"/>). The socket's path, mode and group were set by launchd.
    /// </summary>
    /// <param name="listening">The listening socket.</param>
    /// <param name="path">Its path (for <see cref="Endpoint"/>).</param>
    /// <param name="access">Who may connect.</param>
    /// <param name="handler">The agent.</param>
    /// <returns>The running server.</returns>
    [UnsupportedOSPlatform("windows")]
    public static AgentIpcServer ServeUnix(Socket listening, string path, AgentAccess access, IAgentRequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(listening);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(handler);
        var server = new AgentIpcServer(access, handler, listening, null, null) { _launchdPath = path };
        server._loop = server.AcceptUnixAsync();
        return server;
    }

    private string? _launchdPath;

    /// <summary>
    /// Listens on a named pipe. Service mode: the pipe's access list names the SIAARA role groups (those that exist), the
    /// agent's own account and SYSTEM; per-user mode: the owner only. The first instance is created with
    /// <see cref="PipeOptions.FirstPipeInstance"/>, so start fails when another process already holds the name.
    /// </summary>
    /// <param name="name">Pipe name.</param>
    /// <param name="access">Who may connect.</param>
    /// <param name="handler">The agent.</param>
    /// <returns>The running server.</returns>
    [SupportedOSPlatform("windows")]
    public static AgentIpcServer StartPipe(string name, AgentAccess access, IAgentRequestHandler handler)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(handler);
        var server = new AgentIpcServer(access, handler, null, null, name);
        NamedPipeServerStream first = server.NewPipe(first: true);
        server._loop = server.AcceptPipeAsync(first);
        return server;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        if (_socketPath is not null)
        {
            File.Delete(_socketPath);
        }
        _stop.Dispose();
        _slots.Dispose();
    }

    [SupportedOSPlatform("windows")]
    private NamedPipeServerStream NewPipe(bool first)
    {
        var security = new PipeSecurity();
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (_access.Mode == AgentMode.Service)
        {
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            foreach ((string group, _) in RoleGroups.ForThisOs(_access.InstallType))
            {
                try
                {
                    var sid = (SecurityIdentifier)new NTAccount(group).Translate(typeof(SecurityIdentifier));
                    security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                }
                catch (IdentityNotMappedException)
                {
                    // The group does not exist (not installed yet): nobody is let in through it.
                }
            }
        }
        PipeOptions options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(_pipeName!, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, AgentProtocol.MaxMessageBytes, AgentProtocol.MaxMessageBytes, security);
    }

    [UnsupportedOSPlatform("windows")]
    private async Task AcceptUnixAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener!.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            await _slots.WaitAsync(_stop.Token).ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    CallerIdentity? who = null;
                    try
                    {
                        who = LocalAccounts.UnixAccount(LocalAccounts.PeerUid(client));
                    }
                    catch (IOException)
                    {
                        // Reported below as unidentified.
                    }
                    var stream = new NetworkStream(client, ownsSocket: true);
                    await using (stream.ConfigureAwait(false))
                    {
                        await ServeAsync(stream, () => who).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _slots.Release();
                }
            });
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task AcceptPipeAsync(NamedPipeServerStream next)
    {
        while (true)
        {
            try
            {
                await next.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException)
            {
                await next.DisposeAsync().ConfigureAwait(false);
                return;
            }
            NamedPipeServerStream connected = next;
            next = NewPipe(first: false);
            await _slots.WaitAsync(_stop.Token).ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    CallerIdentity? Identify()
                    {
                        try
                        {
                            return LocalAccounts.PipeClient(connected);
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException
                            or System.ComponentModel.Win32Exception or SystemException)
                        {
                            AppLog.Warn("agent", "the caller of the pipe could not be identified (" + e.GetType().Name + ": " + e.Message + ")");
                            return null; // refused as unidentified
                        }
                    }
                    await using (connected.ConfigureAwait(false))
                    {
                        await ServeAsync(connected, Identify).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _slots.Release();
                }
            });
        }
    }

    private void Refuse(CallerIdentity? who, string kind)
    {
        AppLog.Warn("agent", "a local connection was refused: " + kind);
        Refused?.Invoke(this, new AgentRefusalEventArgs(new AgentRefusal(who, kind)));
    }

    // The caller is identified once its first bytes are in: Windows lets a pipe server read the client's token only
    // after it has read from the pipe (ImpersonateNamedPipeClient).
    private async Task ServeAsync(Stream stream, Func<CallerIdentity?> identify)
    {
        CallerIdentity? who = null;
        ViewerRole role = ViewerRole.None;
        bool identified = false;
        byte[] buffer = new byte[AgentProtocol.MaxMessageBytes + 1];
        int filled = 0;
        while (!_stop.IsCancellationRequested)
        {
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, filled);
            if (newline < 0)
            {
                if (filled >= AgentProtocol.MaxMessageBytes)
                {
                    Refuse(who, "too-large");
                    await WriteAsync(stream, AgentProtocol.Error("too-large", "A message is at most 64 KiB.")).ConfigureAwait(false);
                    return;
                }
                int read;
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    idle.CancelAfter(IdleTimeout);
                    try
                    {
                        read = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), idle.Token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is OperationCanceledException or IOException)
                    {
                        return;
                    }
                }
                if (read == 0)
                {
                    return;
                }
                filled += read;
                if (!identified)
                {
                    identified = true;
                    who = identify();
                    if (who is null)
                    {
                        Refuse(null, "unidentified");
                        await WriteAsync(stream, AgentProtocol.Error("forbidden", "The caller could not be identified.")).ConfigureAwait(false);
                        return;
                    }
                    role = _access.RoleOf(who);
                    if (role == ViewerRole.None)
                    {
                        Refuse(who, _access.Mode == AgentMode.Service ? "not-a-siaara-user" : "other-user");
                        await WriteAsync(stream, AgentProtocol.Error("forbidden", _access.Mode == AgentMode.Service
                            ? "You are not in a SIAARA group on this computer. Ask an administrator to add you."
                            : "This SIAARA agent belongs to another user.")).ConfigureAwait(false);
                        return;
                    }
                }
                continue;
            }
            JsonObject response = await AnswerAsync(buffer.AsSpan(0, newline).ToArray(), who!, role).ConfigureAwait(false);
            Array.Copy(buffer, newline + 1, buffer, 0, filled - newline - 1);
            filled -= newline + 1;
            await WriteAsync(stream, response).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> AnswerAsync(byte[] line, CallerIdentity who, ViewerRole role)
    {
        JsonObject? body;
        try
        {
            body = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            body = null;
        }
        if (body is null || body["type"] is not JsonValue tv || !tv.TryGetValue(out string? type) || string.IsNullOrEmpty(type))
        {
            Refuse(who, "bad-request");
            return AgentProtocol.Error("bad-request", "A message is one JSON object with a \"type\".");
        }
        if (body["v"] is not JsonValue vv || !vv.TryGetValue(out int v) || v != AgentProtocol.Version)
        {
            return AgentProtocol.Error("unsupported-version", "This agent speaks protocol version " + AgentProtocol.Version + ".");
        }
        bool admin = AgentProtocol.IsAdminMessage(type);
        if (!admin && !AgentProtocol.UserMessages.Contains(type))
        {
            Refuse(who, "unknown-message");
            return AgentProtocol.Error("unknown-message", "Unknown message.");
        }
        if (admin && role != ViewerRole.Admin)
        {
            Refuse(who, "forbidden");
            return AgentProtocol.Error("forbidden", "Only a SIAARA admin may do this.");
        }
        try
        {
            return await _handler.HandleAsync(new AgentRequest(type, body, who, role), _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return AgentProtocol.Error("unavailable", "The agent is stopping.");
        }
#pragma warning disable CA1031 // A failing handler answers with an error instead of dropping the connection.
        catch (Exception e)
#pragma warning restore CA1031
        {
            AppLog.Error("agent", "a local request failed (" + type + ")", e);
            return AgentProtocol.Error("failed", "The request failed; see the agent's log.");
        }
    }

    private static async Task WriteAsync(Stream stream, JsonObject response)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(response.ToJsonString() + "\n");
        try
        {
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The caller went away.
        }
    }
}

/// <summary>Event data of <see cref="AgentIpcServer.Refused"/>.</summary>
/// <param name="refusal">What was refused.</param>
public sealed class AgentRefusalEventArgs(AgentRefusal refusal) : EventArgs
{
    /// <summary>What was refused.</summary>
    public AgentRefusal Refusal { get; } = refusal;
}

/// <summary>The client side of the agent's socket (the launcher; <c>siaara-agent status</c>; tests).</summary>
public sealed class AgentIpcClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[AgentProtocol.MaxMessageBytes + 1];
    private int _filled;

    private AgentIpcClient(Stream stream)
    {
        _stream = stream;
    }

    /// <summary>Connects to the agent.</summary>
    /// <param name="endpoint">The socket path (Linux, macOS) or pipe name (Windows).</param>
    /// <param name="timeout">How long to wait.</param>
    /// <returns>The client.</returns>
    /// <exception cref="IOException">No agent answers (it is not running).</exception>
    /// <summary>What a user who may not reach the agent is told (Linux, macOS: the socket group; Windows: the pipe's access list).</summary>
    public static string NotAllowedMessage => "You may not use the SIAARA agent: you are not in "
        + (OperatingSystem.IsWindows() ? "a SIAARA group" : "the \"" + RoleGroups.UnixSocketGroup + "\" group")
        + ". Ask an administrator to add you, then sign out and in again.";

    public static async Task<AgentIpcClient> ConnectAsync(string endpoint, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using var cts = new CancellationTokenSource(timeout);
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw new IOException("The SIAARA agent is not running.", e);
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            return new AgentIpcClient(pipe);
        }
        // Owned by the NetworkStream of the returned client (disposed with it), or disposed here on failure.
#pragma warning disable CA2000
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
#pragma warning restore CA2000
        try
        {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), cts.Token).ConfigureAwait(false);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
        {
            s.Dispose();
            throw new UnauthorizedAccessException(NotAllowedMessage, e);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            s.Dispose();
            throw new IOException("The SIAARA agent is not running.", e);
        }
        return new AgentIpcClient(new NetworkStream(s, ownsSocket: true));
    }

    /// <summary>Sends a message and waits for its answer.</summary>
    /// <param name="message">The message (its "v" is set here).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The response, or null when the agent closed the connection.</returns>
    public async Task<JsonObject?> SendAsync(JsonObject message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        message["v"] = AgentProtocol.Version;
        return await SendRawAsync(Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends raw bytes (tests of the server's checks) and reads one response line.</summary>
    /// <param name="bytes">What to send.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The response, or null when the agent closed the connection.</returns>
    public async Task<JsonObject?> SendRawAsync(byte[] bytes, CancellationToken cancellationToken = default)
    {
        try
        {
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The agent may have answered and closed already (a refusal); read what it said.
        }
        while (true)
        {
            int newline = Array.IndexOf(_buffer, (byte)'\n', 0, _filled);
            if (newline >= 0)
            {
                JsonObject? r = JsonNode.Parse(_buffer.AsSpan(0, newline)) as JsonObject;
                Array.Copy(_buffer, newline + 1, _buffer, 0, _filled - newline - 1);
                _filled -= newline + 1;
                return r;
            }
            if (_filled >= _buffer.Length)
            {
                throw new InvalidDataException("The agent's answer is too long.");
            }
            int read;
            try
            {
                read = await _stream.ReadAsync(_buffer.AsMemory(_filled), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return null;
            }
            if (read == 0)
            {
                return null;
            }
            _filled += read;
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}

/// <summary>
/// The sockets launchd creates for a daemon (macOS): the plist's <c>Sockets</c> entry makes the socket at boot, with its
/// path, mode and group, so it survives reboots (macOS clears <c>/var/run</c>) and needs no root after start.
/// <c>launch_activate_socket</c> (libSystem) hands the descriptors over.
/// </summary>
public static unsafe partial class LaunchdSockets
{
    /// <summary>The name of the agent's socket entry in the plist.</summary>
    public const string Name = "Agent";

    /// <summary>The path launchd creates the agent's socket at.</summary>
    public const string Path = "/var/run/siaara-agent.sock";

    [LibraryImport("/usr/lib/libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.SafeDirectories)]
    private static partial int launch_activate_socket(string name, int** fds, nuint* count);

    [LibraryImport("/usr/lib/libSystem.dylib")]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.SafeDirectories)]
    private static partial void free(void* p);

    /// <summary>The listening socket launchd made for this daemon, or null when it was not started by launchd with one.</summary>
    /// <returns>The socket.</returns>
    [SupportedOSPlatform("macos")]
    public static Socket? Activate()
    {
        int** fds = stackalloc int*[1];
        nuint* count = stackalloc nuint[1];
        fds[0] = null;
        count[0] = 0;
        if (launch_activate_socket(Name, fds, count) != 0 || count[0] == 0 || fds[0] == null)
        {
            return null;
        }
        int fd = fds[0][0];
        free(fds[0]);
        // The handle is owned by the returned socket.
#pragma warning disable CA2000
        return new Socket(new SafeSocketHandle(fd, ownsHandle: true));
#pragma warning restore CA2000
    }
}
