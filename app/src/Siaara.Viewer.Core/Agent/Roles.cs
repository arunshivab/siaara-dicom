// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

namespace Siaara.Viewer.Core.Agent;

/// <summary>The viewer roles (Q17), the same in local and LAN mode (Q38). Ordered: a higher value outranks a lower one.</summary>
public enum ViewerRole
{
    /// <summary>Not a SIAARA user: refused.</summary>
    None = 0,

    /// <summary>Viewer.</summary>
    Viewer = 1,

    /// <summary>Technician.</summary>
    Technician = 2,

    /// <summary>Radiologist.</summary>
    Radiologist = 3,

    /// <summary>Admin.</summary>
    Admin = 4,
}

/// <summary>The install type (D2a).</summary>
public enum InstallType
{
    /// <summary>Four role groups mirroring Sangam's roles (default).</summary>
    Standard = 0,

    /// <summary>Only Admins and Users; every User acts as Radiologist (Q38).</summary>
    SingleWorkstation = 1,
}

/// <summary>
/// The local role groups (M3 Step 1, B2a, B14; Q38 C) and how a user's role is worked out from them: the highest of the
/// groups the user is in (Admin &gt; Radiologist &gt; Technician &gt; Viewer), read again at each launch, so a group change
/// takes effect at the next launch.
/// </summary>
public static class RoleGroups
{
    /// <summary>The socket group on Linux and macOS that the members of every role group are added to (a unix socket has one group).</summary>
    public const string UnixSocketGroup = "siaara-agent";

    /// <summary>The groups an install of this type has on this OS, with the role each gives.</summary>
    /// <param name="type">Install type.</param>
    /// <param name="windows">True for the Windows names.</param>
    /// <returns>Group name and role, highest role first.</returns>
    public static IReadOnlyList<(string Group, ViewerRole Role)> For(InstallType type, bool windows) => (type, windows) switch
    {
        (InstallType.SingleWorkstation, true) => [("SIAARA Admins", ViewerRole.Admin), ("SIAARA Users", ViewerRole.Radiologist)],
        (InstallType.SingleWorkstation, false) => [("siaara-admins", ViewerRole.Admin), ("siaara-users", ViewerRole.Radiologist)],
        (_, true) =>
        [
            ("SIAARA Admins", ViewerRole.Admin), ("SIAARA Radiologists", ViewerRole.Radiologist),
            ("SIAARA Technicians", ViewerRole.Technician), ("SIAARA Viewers", ViewerRole.Viewer),
        ],
        _ =>
        [
            ("siaara-admins", ViewerRole.Admin), ("siaara-radiologists", ViewerRole.Radiologist),
            ("siaara-technicians", ViewerRole.Technician), ("siaara-viewers", ViewerRole.Viewer),
        ],
    };

    /// <summary>The groups of this OS.</summary>
    /// <param name="type">Install type.</param>
    /// <returns>Group name and role.</returns>
    public static IReadOnlyList<(string Group, ViewerRole Role)> ForThisOs(InstallType type) => For(type, OperatingSystem.IsWindows());

    /// <summary>The role of a user in these groups: the highest one, or <see cref="ViewerRole.None"/>.</summary>
    /// <param name="userGroups">The names of the user's groups (Windows: the account name, with or without the computer name).</param>
    /// <param name="type">Install type.</param>
    /// <param name="windows">True for the Windows names (compared without case).</param>
    /// <returns>The role.</returns>
    public static ViewerRole Resolve(IEnumerable<string> userGroups, InstallType type, bool windows)
    {
        ArgumentNullException.ThrowIfNull(userGroups);
        StringComparer cmp = windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var names = new HashSet<string>(userGroups.Select(g => windows && g.Contains('\\', StringComparison.Ordinal) ? g[(g.LastIndexOf('\\') + 1)..] : g), cmp);
        ViewerRole best = ViewerRole.None;
        foreach ((string group, ViewerRole role) in For(type, windows))
        {
            if (names.Contains(group) && role > best)
            {
                best = role;
            }
        }
        return best;
    }

    /// <summary>The name used in audit lines and the IPC protocol.</summary>
    /// <param name="role">Role.</param>
    /// <returns>"admin", "radiologist", "technician", "viewer" or "none".</returns>
    public static string Name(ViewerRole role) => role switch
    {
        ViewerRole.Admin => "admin",
        ViewerRole.Radiologist => "radiologist",
        ViewerRole.Technician => "technician",
        ViewerRole.Viewer => "viewer",
        _ => "none",
    };
}

/// <summary>Who is on the other end of the agent's local socket, as the OS says (M3 Step 1, B14, Q33 L1).</summary>
/// <param name="UserName">The OS user name.</param>
/// <param name="UserId">The uid (Linux, macOS) or user SID (Windows).</param>
/// <param name="Groups">The names of the user's groups.</param>
public sealed record CallerIdentity(string UserName, string UserId, IReadOnlyList<string> Groups)
{
    /// <summary>How audit lines name the user (B17).</summary>
    public string AuditName => "os:" + UserName;
}
