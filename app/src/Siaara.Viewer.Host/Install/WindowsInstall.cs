// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Runtime.Versioning;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host.Install;

/// <summary>
/// Windows install (B2, B7, B8): the service <c>SiaaraAgent</c> under its virtual account <c>NT SERVICE\SiaaraAgent</c>
/// (created with the service, so the service is registered first, stopped, and set up after), delayed automatic start,
/// restarts after 5 / 30 / 60 s, restricted service SID; local groups with <c>net localgroup</c>; the data folder for
/// SYSTEM, Administrators and the service; the root key a machine key in the TPM, or in Windows' software key store
/// without a TPM, usable by the service account only besides SYSTEM and Administrators (Q46).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsInstall : IOsInstall
{
    public const string ServiceName = "SiaaraAgent";
    public const string Account = @"NT SERVICE\" + ServiceName;
    public const string EventSource = Os.OsLog.Source;
    public const string FirewallRule = "SIAARA receiver";

    private static string Sc => Path.Combine(Environment.SystemDirectory, "sc.exe");

    private static string Net => Path.Combine(Environment.SystemDirectory, "net.exe");

    private static string Icacls => Path.Combine(Environment.SystemDirectory, "icacls.exe");

    private static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

    private static string Reg => Path.Combine(Environment.SystemDirectory, "reg.exe");

    private WindowsKeyStoreProvider? _root;

    public bool IsElevated => Environment.IsPrivilegedProcess;

    public string InstallingUser => Environment.UserDomainName + @"\" + Environment.UserName;

    public string ProgramDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SIAARA");

    public string Endpoint => AgentProtocol.PipeName;

    public string AgentPath(string programDir) => Path.Combine(programDir, "siaara-agent.exe");

    public bool IsRegistered => OsTool.Run(Sc, ["query", ServiceName]).Code == 0;

    public void CreateServiceAccount(Undo undo)
    {
        if (IsRegistered)
        {
            return;
        }
        // The virtual account exists once the service does.
        string bin = "\"" + AgentPath(ProgramDir) + "\" run --mode service";
        OsTool.Must("Registering the service", Sc, ["create", ServiceName, "binPath=", bin, "start=", "demand", "obj=", Account,
            "DisplayName=", "SIAARA agent"]);
        undo.Add("the service " + ServiceName, () => OsTool.Run(Sc, ["delete", ServiceName]));
    }

    public void CreateGroups(InstallType type, Undo undo)
    {
        foreach ((string group, ViewerRole role) in RoleGroups.ForThisOs(type))
        {
            if (OsTool.Run(Net, ["localgroup", group]).Code == 0)
            {
                continue;
            }
            OsTool.Must("Creating the group " + group, Net, ["localgroup", group, "/add", "/comment:SIAARA " + RoleGroups.Name(role)]);
            undo.Add("the group " + group, () => OsTool.Run(Net, ["localgroup", group, "/delete"]));
        }
    }

    public void AddToGroup(string user, string group)
    {
        (int code, string output) = OsTool.Run(Net, ["localgroup", group, user, "/add"]);
        if (code != 0 && !output.Contains("1378", StringComparison.Ordinal)) // 1378: already a member
        {
            throw new InstallException("Adding " + user + " to " + group + " failed: " + output);
        }
    }

    public bool RemoveGroupIfEmpty(string group)
    {
        (int code, string output) = OsTool.Run(Net, ["localgroup", group]);
        if (code != 0)
        {
            return true;
        }
        // Members are the lines between the dashes and "The command completed successfully."
        string[] lines = output.Split('\n', StringSplitOptions.TrimEntries);
        int dash = Array.FindIndex(lines, l => l.StartsWith("---", StringComparison.Ordinal));
        bool members = dash >= 0 && lines.Skip(dash + 1).Any(l => l.Length > 0 && !l.StartsWith("The command completed", StringComparison.Ordinal));
        return !members && OsTool.Run(Net, ["localgroup", group, "/delete"]).Code == 0;
    }

    public void PrepareDataFolder(AppPaths paths, Undo undo)
    {
        bool existed = Directory.Exists(paths.BaseFolder);
        paths.EnsureCreated();
        if (!existed)
        {
            undo.Add(paths.BaseFolder, () => Directory.Delete(paths.BaseFolder, recursive: true));
        }
        GiveDataToService(paths);
    }

    public IKeyProvider CreateRootKey(AppPaths paths, Undo undo)
    {
        _root = WindowsKeyStoreProvider.TryTpm(RootKeyProviders.KeyName, machineKey: true)
            ?? WindowsKeyStoreProvider.SoftwareMachineKey(RootKeyProviders.KeyName);
        WindowsKeyStoreProvider root = _root;
        root.EnsureCreated();
        undo.Add("the root key in the key store", root.DeleteKey);
        return root;
    }

    public void FinishRootKey(AppPaths paths, IKeyProvider root, Undo undo)
    {
        // SYSTEM and Administrators full; the service account use (generic read + execute is what decrypt needs).
        _root?.GrantTo("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;" + ServiceSid() + ")");
    }

    /// <summary>The service's SID (S-1-5-80-…), from sc showsid.</summary>
    private static string ServiceSid()
    {
        string output = OsTool.Must("Reading the service SID", Sc, ["showsid", ServiceName]);
        int at = output.IndexOf("S-1-5-80-", StringComparison.Ordinal);
        if (at < 0)
        {
            throw new InstallException("sc showsid did not give the service SID: " + output);
        }
        int end = at;
        while (end < output.Length && (char.IsAsciiDigit(output[end]) || output[end] is '-' or 'S'))
        {
            end++;
        }
        return output[at..end];
    }

    public void GiveDataToService(AppPaths paths)
    {
        // Only SYSTEM, Administrators and the service; the files below take it from the folder.
        OsTool.Must("Setting the data folder's access", Icacls, [paths.BaseFolder, "/inheritance:r", "/grant:r",
            "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", Account + ":(OI)(CI)M"]);
        OsTool.Run(Icacls, [Path.Combine(paths.BaseFolder, "*"), "/reset", "/T", "/C", "/Q"]);
    }

    public void RegisterService(string agentPath, string? dotnetRoot, Undo undo)
    {
        string bin = "\"" + agentPath + "\" run --mode service";
        OsTool.Must("Setting up the service", Sc, ["config", ServiceName, "binPath=", bin, "start=", "delayed-auto", "obj=", Account]);
        OsTool.Must("Setting the restart actions", Sc, ["failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/60000"]);
        OsTool.Run(Sc, ["failureflag", ServiceName, "1"]);
        OsTool.Must("Restricting the service SID", Sc, ["sidtype", ServiceName, "restricted"]);
        OsTool.Run(Sc, ["description", ServiceName, "Receives DICOM images and serves the SIAARA viewer to signed-in users."]);
        if (dotnetRoot is not null)
        {
            OsTool.Must("Telling the service where .NET is", Reg, ["add", @"HKLM\SYSTEM\CurrentControlSet\Services\" + ServiceName, "/v", "Environment",
                "/t", "REG_MULTI_SZ", "/d", "DOTNET_ROOT=" + dotnetRoot + @"\0DOTNET_CLI_TELEMETRY_OPTOUT=1", "/f"]);
        }
        // Event Log source (B9): messages show as plain text with the .NET message file.
        string key = @"HKLM\SYSTEM\CurrentControlSet\Services\EventLog\Application\" + EventSource;
        OsTool.Run(Reg, ["add", key, "/v", "TypesSupported", "/t", "REG_DWORD", "/d", "7", "/f"]);
        undo.Add("the Event Log source", () => OsTool.Run(Reg, ["delete", key, "/f"]));
    }

    public void RemoveServiceAccount()
    {
        // The virtual account goes with the service.
    }

    public void UnregisterService()
    {
        OsTool.Run(Sc, ["delete", ServiceName]);
        OsTool.Run(Reg, ["delete", @"HKLM\SYSTEM\CurrentControlSet\Services\EventLog\Application\" + EventSource, "/f"]);
    }

    public void Start()
    {
        OsTool.Must("Starting the service", Sc, ["start", ServiceName]);
    }

    public void Stop()
    {
        if (OsTool.Run(Sc, ["stop", ServiceName]).Code != 0)
        {
            return;
        }
        DateTime end = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < end && !OsTool.Run(Sc, ["query", ServiceName]).Output.Contains("STOPPED", StringComparison.Ordinal))
        {
            Thread.Sleep(500);
        }
    }

    public string? AddFirewallRule(int port, string agentPath)
    {
        // Program-scoped (Q49): the rule lets this program receive on its port only.
        OsTool.Run(Netsh, ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule]);
        OsTool.Must("Adding the firewall rule", Netsh, ["advfirewall", "firewall", "add", "rule", "name=" + FirewallRule, "dir=in", "action=allow",
            "program=" + agentPath, "protocol=TCP", "localport=" + port.ToString(System.Globalization.CultureInfo.InvariantCulture), "profile=domain,private"]);
        return "Windows firewall rule \"" + FirewallRule + "\" (domain and private networks)";
    }

    public void RemoveFirewallRule(int port, string agentPath) =>
        OsTool.Run(Netsh, ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule]);
}
