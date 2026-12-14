// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

namespace Siaara.Viewer.Core.Agent;

/// <summary>The user of a viewer session: the OS user the launch token was issued to, and the role worked out at that launch (B14, B15).</summary>
/// <param name="UserName">OS user name.</param>
/// <param name="UserId">uid or SID.</param>
/// <param name="Role">Role at launch.</param>
public sealed record SessionUser(string UserName, string UserId, ViewerRole Role)
{
    /// <summary>How audit lines name the user (B17): "os:" + the OS user name.</summary>
    public string AuditName => "os:" + UserName;

    /// <summary>A folder-safe form of the user name (per-user data, B17).</summary>
    public string FolderName => new([.. UserName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')]);

    /// <summary>The user an agent runs as, as its admin (per-user and foreground modes).</summary>
    /// <returns>The owner.</returns>
    public static SessionUser Owner()
    {
        CallerIdentity me = LocalAccounts.Current();
        return new SessionUser(me.UserName, me.UserId, ViewerRole.Admin);
    }

    /// <summary>From a caller of the agent's socket.</summary>
    /// <param name="caller">Caller.</param>
    /// <param name="role">Its role.</param>
    /// <returns>The session user.</returns>
    public static SessionUser From(CallerIdentity caller, ViewerRole role)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return new SessionUser(caller.UserName, caller.UserId, role);
    }
}

/// <summary>
/// The user on whose behalf the current code runs (a request, a Blazor event, a job they started). Set by the web layer
/// for each request and circuit activity; read by the audit log (user and role on every line, B17) and the jobs list
/// (who started a job, B19). Null for the agent's own work (the receiver, start and stop).
/// </summary>
public static class CurrentUser
{
    private static readonly AsyncLocal<SessionUser?> s_user = new();

    /// <summary>The current user, or null.</summary>
    public static SessionUser? Value => s_user.Value;

    /// <summary>Runs the following code (until disposed) as this user.</summary>
    /// <param name="user">The user.</param>
    /// <returns>Restores the previous user when disposed.</returns>
    public static IDisposable Use(SessionUser? user)
    {
        SessionUser? before = s_user.Value;
        s_user.Value = user;
        return new Restore(before);
    }

    private sealed class Restore(SessionUser? before) : IDisposable
    {
        public void Dispose() => s_user.Value = before;
    }
}
