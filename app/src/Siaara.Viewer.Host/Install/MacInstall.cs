// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security;
using System.Text;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host.Install;

/// <summary>
/// macOS install (B2, B7, B8): hidden system user <c>_siaara</c> (dscl), groups with dseditgroup, a LaunchDaemon with
/// RunAtLoad, KeepAlive, UserName, Umask 077 and a launchd-made socket (Q47); the root key an owner-only key file
/// owned by <c>_siaara</c> until the Apple signing certificate is bought (Arun, 14 Dec 2026).
/// </summary>
internal sealed class MacInstall : IOsInstall
{
    public const string Account = "_siaara";
    public const string Label = "in.sthraas.siaara.agent";
    public const string PlistPath = "/Library/LaunchDaemons/" + Label + ".plist";
    private const string Dscl = "/usr/bin/dscl";
    private const string DsEditGroup = "/usr/sbin/dseditgroup";
    private const string Launchctl = "/bin/launchctl";
    private const string Firewall = "/usr/libexec/ApplicationFirewall/socketfilterfw";

    public bool IsElevated => Environment.IsPrivilegedProcess;

    public string InstallingUser
    {
        get
        {
            string? sudo = Environment.GetEnvironmentVariable("SUDO_USER");
            return string.IsNullOrEmpty(sudo) ? Environment.UserName : sudo;
        }
    }

    public string ProgramDir => "/usr/local/siaara";

    public string Endpoint => AgentProtocol.ServiceSocketPath();

    public string AgentPath(string programDir) => Path.Combine(programDir, "siaara-agent");

    public bool IsRegistered => File.Exists(PlistPath);

    public void CreateServiceAccount(Undo undo)
    {
        if (OsTool.Run("/usr/bin/id", ["-u", Account]).Code == 0)
        {
            return;
        }
        int id = FreeId();
        string idText = id.ToString(CultureInfo.InvariantCulture);
        OsTool.Must("Creating the group " + Account, Dscl, [".", "-create", "/Groups/" + Account, "PrimaryGroupID", idText]);
        OsTool.Must("Creating the group " + Account, Dscl, [".", "-create", "/Groups/" + Account, "Password", "*"]);
        undo.Add("the group " + Account, () => OsTool.Run(Dscl, [".", "-delete", "/Groups/" + Account]));
        string u = "/Users/" + Account;
        foreach (string[] attr in new[]
        {
            new[] { "UniqueID", idText }, ["PrimaryGroupID", idText], ["UserShell", "/usr/bin/false"],
            ["NFSHomeDirectory", "/var/empty"], ["RealName", "SIAARA agent"], ["Password", "*"], ["IsHidden", "1"],
        })
        {
            OsTool.Must("Creating the user " + Account, Dscl, [".", "-create", u, attr[0], attr[1]]);
        }
        undo.Add("the user " + Account, () => OsTool.Run(Dscl, [".", "-delete", u]));
    }

    /// <summary>A user and group id below 500 that nobody has (system accounts on macOS are under 500).</summary>
    private static int FreeId()
    {
        var used = new HashSet<int>();
        foreach ((string path, string attr) in new[] { ("/Users", "UniqueID"), ("/Groups", "PrimaryGroupID") })
        {
            foreach (string line in OsTool.Must("Listing accounts", Dscl, [".", "-list", path, attr]).Split('\n'))
            {
                string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length == 2 && int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                {
                    used.Add(n);
                }
            }
        }
        for (int id = 480; id >= 300; id--)
        {
            if (!used.Contains(id))
            {
                return id;
            }
        }
        throw new InstallException("No free system user id between 300 and 480.");
    }

    public void CreateGroups(InstallType type, Undo undo)
    {
        foreach (string g in RoleGroups.ForThisOs(type).Select(x => x.Group).Append(RoleGroups.UnixSocketGroup))
        {
            if (LocalAccounts.GroupId(g) is not null)
            {
                continue;
            }
            OsTool.Must("Creating the group " + g, DsEditGroup, ["-o", "create", "-n", ".", g]);
            undo.Add("the group " + g, () => OsTool.Run(DsEditGroup, ["-o", "delete", "-n", ".", g]));
        }
    }

    public void AddToGroup(string user, string group) =>
        OsTool.Must("Adding " + user + " to " + group, DsEditGroup, ["-o", "edit", "-n", ".", "-a", user, "-t", "user", group]);

    public bool RemoveGroupIfEmpty(string group)
    {
        (int code, string output) = OsTool.Run(Dscl, [".", "-read", "/Groups/" + group, "GroupMembership"]);
        if (OsTool.Run(Dscl, [".", "-read", "/Groups/" + group, "PrimaryGroupID"]).Code != 0)
        {
            return true;
        }
        bool members = code == 0 && output.Replace("GroupMembership:", "", StringComparison.Ordinal).Trim().Length > 0;
        return !members && OsTool.Run(DsEditGroup, ["-o", "delete", "-n", ".", group]).Code == 0;
    }

    public void PrepareDataFolder(AppPaths paths, Undo undo)
    {
        bool existed = Directory.Exists(paths.BaseFolder);
        paths.EnsureCreated();
        if (!existed)
        {
            undo.Add(paths.BaseFolder, () => Directory.Delete(paths.BaseFolder, recursive: true));
        }
    }

    public IKeyProvider CreateRootKey(AppPaths paths, Undo undo)
    {
        string file = Path.Combine(paths.KeyFolder, "kek-root.key");
        undo.Add(file, () => File.Delete(file));
        return KeyFileProvider.Create(file);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FinishRootKey(AppPaths paths, IKeyProvider root, Undo undo)
    {
        // The key file is given to _siaara with the rest of the data folder.
    }

    public void GiveDataToService(AppPaths paths) =>
        OsTool.Must("Giving " + paths.BaseFolder + " to " + Account, "/usr/sbin/chown", ["-R", Account + ":" + Account, paths.BaseFolder]);

    /// <summary>The LaunchDaemon (B7, B8, Q47).</summary>
    public static string Plist(string agentPath, string? dotnetRoot, uint? socketGroup)
    {
        static string X(string s) => SecurityElement.Escape(s);
        var p = new StringBuilder();
        p.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        p.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        p.Append("<plist version=\"1.0\">\n<dict>\n");
        p.Append("  <key>Label</key><string>").Append(Label).Append("</string>\n");
        p.Append("  <key>ProgramArguments</key><array><string>").Append(X(agentPath)).Append("</string><string>run</string><string>--mode</string><string>service</string></array>\n");
        p.Append("  <key>UserName</key><string>").Append(Account).Append("</string>\n");
        p.Append("  <key>GroupName</key><string>").Append(Account).Append("</string>\n");
        p.Append("  <key>RunAtLoad</key><true/>\n  <key>KeepAlive</key><true/>\n");
        p.Append("  <key>ThrottleInterval</key><integer>5</integer>\n");
        p.Append("  <key>ExitTimeOut</key><integer>60</integer>\n");
        p.Append("  <key>Umask</key><integer>63</integer>\n"); // 077
        p.Append("  <key>EnvironmentVariables</key><dict>");
        if (dotnetRoot is not null)
        {
            p.Append("<key>DOTNET_ROOT</key><string>").Append(X(dotnetRoot)).Append("</string>");
        }
        p.Append("<key>DOTNET_CLI_TELEMETRY_OPTOUT</key><string>1</string></dict>\n");
        p.Append("  <key>Sockets</key><dict><key>").Append(LaunchdSockets.Name).Append("</key><dict>");
        p.Append("<key>SockPathName</key><string>").Append(LaunchdSockets.Path).Append("</string>");
        p.Append("<key>SockPathMode</key><integer>432</integer>"); // 0660
        if (socketGroup is uint gid)
        {
            p.Append("<key>SockPathGroup</key><integer>").Append(gid.ToString(CultureInfo.InvariantCulture)).Append("</integer>");
        }
        p.Append("</dict></dict>\n</dict>\n</plist>\n");
        return p.ToString();
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RegisterService(string agentPath, string? dotnetRoot, Undo undo)
    {
        File.WriteAllText(PlistPath, Plist(agentPath, dotnetRoot, LocalAccounts.GroupId(RoleGroups.UnixSocketGroup)));
        File.SetUnixFileMode(PlistPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        undo.Add(PlistPath, () =>
        {
            Stop();
            File.Delete(PlistPath);
        });
    }

    public void RemoveServiceAccount()
    {
        OsTool.Run(Dscl, [".", "-delete", "/Users/" + Account]);
        OsTool.Run(Dscl, [".", "-delete", "/Groups/" + Account]);
    }

    public void UnregisterService() => File.Delete(PlistPath);

    public void Start()
    {
        // Loaded: kickstart; not loaded: bootstrap (which starts it, RunAtLoad).
        if (OsTool.Run(Launchctl, ["print", "system/" + Label]).Code == 0)
        {
            OsTool.Must("Starting the service", Launchctl, ["kickstart", "system/" + Label]);
        }
        else
        {
            OsTool.Must("Starting the service", Launchctl, ["bootstrap", "system", PlistPath]);
        }
    }

    public void Stop()
    {
        // bootout returns before launchd has finished removing the job: wait until it is gone (the agent drains, B10).
        OsTool.Run(Launchctl, ["bootout", "system/" + Label]);
        DateTime end = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < end && OsTool.Run(Launchctl, ["print", "system/" + Label]).Code == 0)
        {
            Thread.Sleep(250);
        }
    }

    public string? AddFirewallRule(int port, string agentPath)
    {
        if (!File.Exists(Firewall) || !OsTool.Run(Firewall, ["--getglobalstate"]).Output.Contains("enabled", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        OsTool.Must("Adding the firewall rule", Firewall, ["--add", agentPath]);
        OsTool.Must("Allowing the receiver", Firewall, ["--unblockapp", agentPath]);
        return "macOS application firewall: " + agentPath + " may receive";
    }

    public void RemoveFirewallRule(int port, string agentPath)
    {
        if (File.Exists(Firewall))
        {
            OsTool.Run(Firewall, ["--remove", agentPath]);
        }
    }
}
