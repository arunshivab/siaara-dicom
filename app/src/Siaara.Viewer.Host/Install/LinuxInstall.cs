// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host.Install;

/// <summary>
/// Linux install (B2, B7, B8): system user <c>siaara</c> (no shell, no home), groups with groupadd, a systemd unit
/// <c>siaara-agent.service</c> with Type=notify and the B8 hardening, the root key as a systemd encrypted credential
/// (TPM2 where present, else the host key; systemd does the crypto) or, without systemd-creds, an owner-only key file.
/// </summary>
internal sealed class LinuxInstall : IOsInstall
{
    public const string Account = "siaara";
    public const string UnitName = "siaara-agent.service";
    public const string UnitPath = "/etc/systemd/system/" + UnitName;
    public const string CredentialName = "siaara-kek";

    private byte[]? _credentialKey;

    public bool IsElevated => Environment.IsPrivilegedProcess;

    public string InstallingUser
    {
        get
        {
            string? sudo = Environment.GetEnvironmentVariable("SUDO_USER");
            return string.IsNullOrEmpty(sudo) ? Environment.UserName : sudo;
        }
    }

    public string ProgramDir => "/opt/siaara";

    public string Endpoint => AgentProtocol.ServiceSocketPath();

    public string AgentPath(string programDir) => Path.Combine(programDir, "siaara-agent");

    public bool IsRegistered => File.Exists(UnitPath);

    /// <summary>The credential file the unit loads.</summary>
    public static string CredentialFile(AppPaths paths) => Path.Combine(paths.KeyFolder, CredentialName + ".cred");

    public void CreateServiceAccount(Undo undo)
    {
        if (OsTool.Run("id", ["-u", Account]).Code == 0)
        {
            return;
        }
        OsTool.Must("Creating the service user " + Account, "useradd",
            ["--system", "--no-create-home", "--home-dir", "/nonexistent", "--shell", "/usr/sbin/nologin", "--user-group", Account]);
        undo.Add("the user " + Account, () =>
        {
            // A service that failed to start may still be on its way down.
            for (int i = 0; i < 60 && OsTool.Run("pgrep", ["-u", Account]).Code == 0; i++)
            {
                Thread.Sleep(500);
            }
            OsTool.Must("Removing the user " + Account, "userdel", [Account]);
        });
    }

    public void CreateGroups(InstallType type, Undo undo)
    {
        IEnumerable<string> groups = RoleGroups.ForThisOs(type).Select(g => g.Group).Append(RoleGroups.UnixSocketGroup);
        foreach (string g in groups)
        {
            if (LocalAccounts.GroupId(g) is not null)
            {
                continue;
            }
            OsTool.Must("Creating the group " + g, "groupadd", ["--system", g]);
            undo.Add("the group " + g, () => OsTool.Must("Removing the group " + g, "groupdel", [g]));
        }
        // The service puts its socket in the socket group, so it is a member.
        AddToGroup(Account, RoleGroups.UnixSocketGroup);
    }

    public void AddToGroup(string user, string group) =>
        OsTool.Must("Adding " + user + " to " + group, "usermod", ["--append", "--groups", group, user]);

    public bool RemoveGroupIfEmpty(string group)
    {
        (int code, string line) = OsTool.Run("getent", ["group", group]);
        if (code != 0)
        {
            return true; // not there
        }
        // name:x:gid:member,member — the service account in the socket group does not count once the service is gone.
        string[] parts = line.Split(':');
        string[] members = parts.Length > 3 ? parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        if (members.Any(m => m != Account) || HasPrimaryMembers(parts.Length > 2 ? parts[2] : ""))
        {
            return false;
        }
        return OsTool.Run("groupdel", [group]).Code == 0;
    }

    private static bool HasPrimaryMembers(string gid)
    {
        (int code, string all) = OsTool.Run("getent", ["passwd"]);
        return code == 0 && all.Split('\n').Any(l => l.Split(':') is { Length: > 3 } f && f[3] == gid && f[0] != Account);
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
        if (SystemdCredentialsWork())
        {
            _credentialKey = KeyWrap.NewKey();
            return new MemoryKeyProvider("systemd-credential:" + CredentialName, _credentialKey);
        }
        string file = Path.Combine(paths.KeyFolder, "kek-root.key");
        undo.Add(file, () => File.Delete(file));
        return KeyFileProvider.Create(file);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void FinishRootKey(AppPaths paths, IKeyProvider root, Undo undo)
    {
        if (_credentialKey is null)
        {
            return;
        }
        string cred = CredentialFile(paths);
        try
        {
            OsTool.Must("Sealing the root key with systemd-creds", "systemd-creds",
                ["encrypt", "--name=" + CredentialName, "-", cred], _credentialKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(_credentialKey);
            _credentialKey = null;
        }
        undo.Add(cred, () => File.Delete(cred));
        File.SetUnixFileMode(cred, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>systemd-creds can seal a credential here (systemd 250 or later).</summary>
    private static bool SystemdCredentialsWork() =>
        OsTool.Exists("systemd-creds") && OsTool.Run("systemd-creds", ["encrypt", "--name=probe", "-", "-"], [1, 2, 3]).Code == 0;

    public void GiveDataToService(AppPaths paths) =>
        OsTool.Must("Giving " + paths.BaseFolder + " to " + Account, "chown", ["-R", Account + ":" + Account, paths.BaseFolder]);

    /// <summary>The unit file (B7, B8, D4).</summary>
    public static string Unit(string agentPath, string? dotnetRoot, AppPaths paths, bool credential)
    {
        var u = new StringBuilder();
        u.Append("# Written by siaara-agent install. Changes are lost at the next install.\n");
        u.Append("[Unit]\nDescription=SIAARA agent (DICOM receiver and viewer)\nAfter=network-online.target\nWants=network-online.target\n\n");
        u.Append("[Service]\nType=notify\nNotifyAccess=main\n");
        u.Append("ExecStart=").Append(agentPath).Append(" run --mode service\n");
        u.Append("User=").Append(Account).Append("\nGroup=").Append(Account).Append('\n');
        u.Append("SupplementaryGroups=").Append(RoleGroups.UnixSocketGroup).Append('\n');
        if (dotnetRoot is not null)
        {
            u.Append("Environment=DOTNET_ROOT=").Append(dotnetRoot).Append('\n');
        }
        u.Append("Environment=DOTNET_CLI_TELEMETRY_OPTOUT=1\n");
        u.Append("StateDirectory=siaara\nStateDirectoryMode=0700\nRuntimeDirectory=siaara\nRuntimeDirectoryMode=0755\n");
        if (credential)
        {
            u.Append("LoadCredentialEncrypted=").Append(CredentialName).Append(':').Append(CredentialFile(paths)).Append('\n');
        }
        u.Append("WatchdogSec=30\nRestart=on-failure\nRestartSec=5\nTimeoutStopSec=60\n");
        u.Append("UMask=0077\nNoNewPrivileges=yes\nProtectSystem=strict\nProtectHome=yes\nPrivateTmp=yes\n");
        u.Append("ReadWritePaths=").Append(paths.BaseFolder).Append('\n');
        u.Append("CapabilityBoundingSet=\nAmbientCapabilities=\n");
        // AF_NETLINK: listing the machine's addresses for the receiver (B3, B4) needs it (Q51).
        u.Append("RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK\n");
        u.Append("\n[Install]\nWantedBy=multi-user.target\n");
        return u.ToString();
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void RegisterService(string agentPath, string? dotnetRoot, Undo undo)
    {
        AppPaths paths = AppPaths.ForMachine();
        File.WriteAllText(UnitPath, Unit(agentPath, dotnetRoot, paths, File.Exists(CredentialFile(paths))));
        File.SetUnixFileMode(UnitPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        undo.Add(UnitPath, () =>
        {
            OsTool.Run("systemctl", ["disable", "--now", UnitName]);
            OsTool.Run("systemctl", ["reset-failed", UnitName]);
            File.Delete(UnitPath);
            OsTool.Run("systemctl", ["daemon-reload"]);
        });
        OsTool.Must("Reloading systemd", "systemctl", ["daemon-reload"]);
        OsTool.Must("Enabling the service", "systemctl", ["enable", UnitName]);
    }

    public void RemoveServiceAccount()
    {
        // The data folder stays owned by the uid; a later install creates "siaara" again and chowns it.
        if (OsTool.Run("id", ["-u", Account]).Code == 0)
        {
            OsTool.Run("userdel", [Account]);
        }
    }

    public void UnregisterService()
    {
        OsTool.Run("systemctl", ["disable", UnitName]);
        File.Delete(UnitPath);
        OsTool.Run("systemctl", ["daemon-reload"]);
    }

    public void Start() => OsTool.Must("Starting the service", "systemctl", ["start", UnitName]);

    public void Stop() => OsTool.Run("systemctl", ["stop", UnitName]);

    public string? AddFirewallRule(int port, string agentPath)
    {
        string p = port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        if (OsTool.Exists("firewall-cmd") && OsTool.Run("firewall-cmd", ["--state"]).Code == 0)
        {
            OsTool.Must("Adding the firewalld rule", "firewall-cmd", ["--permanent", "--add-port=" + p]);
            OsTool.Run("firewall-cmd", ["--reload"]);
            return "firewalld: port " + p + " open";
        }
        if (OsTool.Exists("ufw") && OsTool.Run("ufw", ["status"]).Output.Contains("Status: active", StringComparison.Ordinal))
        {
            OsTool.Must("Adding the ufw rule", "ufw", ["allow", p, "comment", "SIAARA receiver"]);
            return "ufw: port " + p + " allowed";
        }
        return null;
    }

    public void RemoveFirewallRule(int port, string agentPath)
    {
        string p = port.ToString(CultureInfo.InvariantCulture) + "/tcp";
        if (OsTool.Exists("firewall-cmd") && OsTool.Run("firewall-cmd", ["--state"]).Code == 0)
        {
            OsTool.Run("firewall-cmd", ["--permanent", "--remove-port=" + p]);
            OsTool.Run("firewall-cmd", ["--reload"]);
        }
        if (OsTool.Exists("ufw"))
        {
            OsTool.Run("ufw", ["delete", "allow", p]);
        }
    }
}
