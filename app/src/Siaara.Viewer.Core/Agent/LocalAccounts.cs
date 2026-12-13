// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Siaara.Viewer.Core.Agent;

/// <summary>
/// The caller of a local socket, as the OS reports it (M3 Step 1, B14): Linux <c>SO_PEERCRED</c>, macOS
/// <c>getpeereid</c>, Windows the named-pipe client's token. User and group names come from the OS account database
/// (<c>getpwuid_r</c>, <c>getgrouplist</c>, <c>getgrgid_r</c>; on Windows the token's group SIDs). Our own LibraryImport code
/// and .NET's in-box classes only.
/// </summary>
public static unsafe partial class LocalAccounts
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getsockopt(nint socket, int level, int optionName, void* optionValue, uint* optionLength);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getpeereid(nint socket, uint* uid, uint* gid);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getpwuid_r(uint uid, void* pwd, byte* buffer, nuint bufferSize, void** result);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getpwnam_r(byte* name, void* pwd, byte* buffer, nuint bufferSize, void** result);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getgrgid_r(uint gid, void* grp, byte* buffer, nuint bufferSize, void** result);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getgrnam_r(byte* name, void* grp, byte* buffer, nuint bufferSize, void** result);

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int getgrouplist(byte* user, uint group, uint* groups, int* ngroups);

    [LibraryImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial uint geteuid();

    [LibraryImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int chown(byte* path, uint owner, uint group);

    /// <summary>The uid of this process (Linux, macOS).</summary>
    /// <returns>The effective uid.</returns>
    public static uint CurrentUid() => geteuid();

    /// <summary>The uid of the process on the other end of a connected unix socket.</summary>
    /// <param name="socket">The accepted socket.</param>
    /// <returns>The peer's uid.</returns>
    public static uint PeerUid(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        nint fd = socket.Handle;
        uint uid;
        if (OperatingSystem.IsMacOS())
        {
            uint gid;
            if (getpeereid(fd, &uid, &gid) != 0)
            {
                throw new IOException("The caller of the agent's socket could not be identified (error " + Marshal.GetLastPInvokeError() + ").");
            }
            return uid;
        }
        // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
        int* cred = stackalloc int[3];
        uint len = 12;
        if (getsockopt(fd, SolSocket, SoPeerCred, cred, &len) != 0 || len < 12)
        {
            throw new IOException("The caller of the agent's socket could not be identified (error " + Marshal.GetLastPInvokeError() + ").");
        }
        return (uint)cred[1];
    }

    /// <summary>The account of a uid: its name and the names of its groups.</summary>
    /// <param name="uid">The uid.</param>
    /// <returns>The identity, or null when the uid has no account.</returns>
    public static CallerIdentity? UnixAccount(uint uid)
    {
        (string Name, uint Gid)? user = UserOf(uid);
        if (user is null)
        {
            return null;
        }
        var groups = new List<string>();
        byte[] name = System.Text.Encoding.UTF8.GetBytes(user.Value.Name + "\0");
        int n = 64;
        while (true)
        {
            uint[] ids = new uint[n];
            int count = n;
            int r;
            fixed (byte* pn = name)
            fixed (uint* pg = ids)
            {
                r = getgrouplist(pn, user.Value.Gid, pg, &count);
            }
            if (r >= 0)
            {
                foreach (uint gid in ids.AsSpan(0, count))
                {
                    if (GroupName(gid) is string g && !groups.Contains(g, StringComparer.Ordinal))
                    {
                        groups.Add(g);
                    }
                }
                break;
            }
            if (n >= 65536)
            {
                break;
            }
            n = Math.Max(count, n * 2);
        }
        return new CallerIdentity(user.Value.Name, uid.ToString(System.Globalization.CultureInfo.InvariantCulture), groups);
    }

    /// <summary>The gid of a group by name, or null when there is no such group.</summary>
    /// <param name="name">Group name.</param>
    /// <returns>The gid or null.</returns>
    public static uint? GroupId(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        byte[] n = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        byte* grp = stackalloc byte[64];
        byte[] buf = new byte[16384];
        void** result = stackalloc void*[1];
        result[0] = null;
        fixed (byte* pn = n)
        fixed (byte* pb = buf)
        {
            if (getgrnam_r(pn, grp, pb, (nuint)buf.Length, result) != 0 || result[0] == null)
            {
                return null;
            }
        }
        // struct group { char* gr_name; char* gr_passwd; gid_t gr_gid; ... }
        return *(uint*)(grp + 2 * sizeof(nint));
    }

    /// <summary>Sets the group of a file (the agent's socket: <see cref="RoleGroups.UnixSocketGroup"/>), keeping its owner.</summary>
    /// <param name="path">The file.</param>
    /// <param name="gid">The group.</param>
    public static void SetGroup(string path, uint gid)
    {
        ArgumentNullException.ThrowIfNull(path);
        byte[] p = System.Text.Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* pp = p)
        {
            if (chown(pp, uint.MaxValue, gid) != 0)
            {
                throw new IOException("The group of " + path + " could not be set (error " + Marshal.GetLastPInvokeError() + ").");
            }
        }
    }

    /// <summary>The caller of a Windows named pipe: the client's token, read while impersonating it at identification level.</summary>
    /// <param name="pipe">The connected server end.</param>
    /// <returns>The identity.</returns>
    [SupportedOSPlatform("windows")]
    public static CallerIdentity PipeClient(NamedPipeServerStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        // Only the token is taken while impersonating: the client allows identification only, and looking up account
        // names under an identification-level token fails, so the names are read after reverting.
        WindowsIdentity? id = null;
        pipe.RunAsClient(() => id = WindowsIdentity.GetCurrent(TokenAccessLevels.Query));
        if (id is null)
        {
            throw new IOException("The caller of the agent's pipe could not be identified.");
        }
        using (id)
        {
            return FromWindowsIdentity(id);
        }
    }

    /// <summary>The identity of a Windows token: the account name and the names of its groups.</summary>
    /// <param name="id">The token.</param>
    /// <returns>The identity.</returns>
    [SupportedOSPlatform("windows")]
    public static CallerIdentity FromWindowsIdentity(WindowsIdentity id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var groups = new List<string>();
        foreach (IdentityReference g in id.Groups ?? [])
        {
            try
            {
                groups.Add(((NTAccount)g.Translate(typeof(NTAccount))).Value);
            }
            catch (IdentityNotMappedException)
            {
                // A SID with no name (a removed account): not a SIAARA group.
            }
        }
        string name = id.Name.Contains('\\', StringComparison.Ordinal) ? id.Name[(id.Name.LastIndexOf('\\') + 1)..] : id.Name;
        return new CallerIdentity(name, id.User?.Value ?? "", groups);
    }

    /// <summary>The identity of this process's own account (per-user mode; tests).</summary>
    /// <returns>The identity.</returns>
    public static CallerIdentity Current()
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            return FromWindowsIdentity(id);
        }
        return UnixAccount(geteuid()) ?? new CallerIdentity(Environment.UserName, geteuid().ToString(System.Globalization.CultureInfo.InvariantCulture), []);
    }

    private static (string Name, uint Gid)? UserOf(uint uid)
    {
        byte* pwd = stackalloc byte[128];
        byte[] buf = new byte[16384];
        void** result = stackalloc void*[1];
        result[0] = null;
        fixed (byte* pb = buf)
        {
            if (getpwuid_r(uid, pwd, pb, (nuint)buf.Length, result) != 0 || result[0] == null)
            {
                return null;
            }
            // struct passwd { char* pw_name; char* pw_passwd; uid_t pw_uid; gid_t pw_gid; ... } (Linux and macOS)
            string? name = Marshal.PtrToStringUTF8(*(nint*)pwd);
            uint gid = *(uint*)(pwd + 2 * sizeof(nint) + sizeof(uint));
            return name is null ? null : (name, gid);
        }
    }

    private static string? GroupName(uint gid)
    {
        byte* grp = stackalloc byte[64];
        byte[] buf = new byte[16384];
        void** result = stackalloc void*[1];
        result[0] = null;
        fixed (byte* pb = buf)
        {
            if (getgrgid_r(gid, grp, pb, (nuint)buf.Length, result) != 0 || result[0] == null)
            {
                return null;
            }
            return Marshal.PtrToStringUTF8(*(nint*)grp);
        }
    }

    // Kept for install (stage 5): the uid of a user name.
    internal static uint? UserId(string name)
    {
        byte[] n = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        byte* pwd = stackalloc byte[128];
        byte[] buf = new byte[16384];
        void** result = stackalloc void*[1];
        result[0] = null;
        fixed (byte* pn = n)
        fixed (byte* pb = buf)
        {
            if (getpwnam_r(pn, pwd, pb, (nuint)buf.Length, result) != 0 || result[0] == null)
            {
                return null;
            }
            return *(uint*)(pwd + 2 * sizeof(nint));
        }
    }
}
