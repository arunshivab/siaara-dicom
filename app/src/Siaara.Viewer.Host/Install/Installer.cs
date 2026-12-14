// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Network;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host.Install;

/// <summary>Steps to take back when an install does not finish (newest first).</summary>
internal sealed class Undo
{
    private readonly List<(string What, Action Step)> _steps = [];

    public void Add(string what, Action step) => _steps.Add((what, step));

    public void Clear() => _steps.Clear();

    /// <summary>Takes back every step, newest first; a step that fails is reported and the rest still run.</summary>
    /// <param name="output">Where to say what was taken back.</param>
    public void Run(TextWriter output)
    {
        for (int i = _steps.Count - 1; i >= 0; i--)
        {
            try
            {
                _steps[i].Step();
                output.WriteLine("  taken back: " + _steps[i].What);
            }
            catch (Exception e) when (e is InstallException or IOException or UnauthorizedAccessException)
            {
                output.WriteLine("  could not take back: " + _steps[i].What + " (" + e.Message + ")");
            }
        }
        _steps.Clear();
    }
}

/// <summary>What one OS does at install (M3 Step 1, B2, B2a, B5, B7, B8, D2, D3).</summary>
internal interface IOsInstall
{
    /// <summary>True when this process may install a service (administrator, root).</summary>
    bool IsElevated { get; }

    /// <summary>The user who runs the installer (under sudo: who called sudo), the first admin (D2).</summary>
    string InstallingUser { get; }

    /// <summary>Where the program is copied for the service (protected: only administrators may change it).</summary>
    string ProgramDir { get; }

    /// <summary>The service's local socket or pipe.</summary>
    string Endpoint { get; }

    /// <summary>The agent executable inside a program folder.</summary>
    string AgentPath(string programDir);

    /// <summary>The service account (B2).</summary>
    void CreateServiceAccount(Undo undo);

    /// <summary>The role groups of the install type (B2a) and, on Linux and macOS, the socket group (B14).</summary>
    void CreateGroups(InstallType type, Undo undo);

    /// <summary>Adds a user to a group.</summary>
    void AddToGroup(string user, string group);

    /// <summary>Removes a group when nobody is in it (uninstall, B2a); false when it stays.</summary>
    bool RemoveGroupIfEmpty(string group);

    /// <summary>The machine data folder, owner-only for the service account (B2).</summary>
    void PrepareDataFolder(AppPaths paths, Undo undo);

    /// <summary>A root key the service can use (D7): the KEK is wrapped by it.</summary>
    IKeyProvider CreateRootKey(AppPaths paths, Undo undo);

    /// <summary>After the ring was made: hand the root key to where the service gets it (systemd credential), if needed.</summary>
    void FinishRootKey(AppPaths paths, IKeyProvider root, Undo undo);

    /// <summary>Gives every file in the data folder to the service account.</summary>
    void GiveDataToService(AppPaths paths);

    /// <summary>Registers the service (B7, B8) and the OS log source (B9).</summary>
    void RegisterService(string agentPath, string? dotnetRoot, Undo undo);

    /// <summary>Removes the service account (uninstall; files it owned keep their numeric owner).</summary>
    void RemoveServiceAccount();

    /// <summary>Removes the service registration.</summary>
    void UnregisterService();

    /// <summary>True when the service is registered.</summary>
    bool IsRegistered { get; }

    void Start();

    void Stop();

    /// <summary>Adds the receiver's firewall rule (B5); null when there is no firewall to add it to, else what was added.</summary>
    string? AddFirewallRule(int port, string agentPath);

    /// <summary>Removes the receiver's firewall rule.</summary>
    void RemoveFirewallRule(int port, string agentPath);
}

/// <summary>How to install.</summary>
internal sealed record InstallOptions
{
    public AgentMode Mode { get; init; } = AgentMode.Service;

    /// <summary>Install type (D2a); null = ask (default standard).</summary>
    public InstallType? Type { get; init; }

    /// <summary>Receiver address (B3): an address, "every", or null = ask (main LAN card pre-selected).</summary>
    public string? Address { get; init; }

    /// <summary>Firewall rule (D3): null = ask (default yes).</summary>
    public bool? Firewall { get; init; }

    /// <summary>Take every default without asking (the recovery key's check group is still typed back, D8).</summary>
    public bool AssumeDefaults { get; init; }

    /// <summary>The Pezh-Vault onboarding file when the KEK goes under a vault root (Q59); null = the OS key store.</summary>
    public string? VaultEnvFile { get; init; }
}

/// <summary>
/// install / uninstall / start / stop / restart of the agent (M3 Step 1, A1). Install, in order: service account,
/// groups (B2a) with the installer as the first admin (D2), the data folder (B2), the key ring and the recovery key
/// (D7, D8: not finished until the check group is typed back), the machine settings (install type, receiver address),
/// the service (B7, B8), the firewall rule (B5, D3), start, and a check that the agent answers. A step that fails
/// takes back the ones before it. Running install again on an installed machine is an update (B11): stop, replace the
/// program, start.
/// </summary>
internal static class Installer
{
    /// <summary>The OS's installer.</summary>
    public static IOsInstall ForThisOs() => OperatingSystem.IsWindows() ? new WindowsInstall()
        : OperatingSystem.IsMacOS() ? new MacInstall() : new LinuxInstall();

    public static async Task<int> InstallAsync(InstallOptions o, IOsInstall os, TextReader input, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(os);
        if (!os.IsElevated)
        {
            await output.WriteLineAsync(OperatingSystem.IsWindows() ? "Run the install as an administrator (\"Run as administrator\")."
                : "Run the install with sudo: sudo " + Environment.ProcessPath + " install").ConfigureAwait(false);
            return 6;
        }
        AppPaths paths = AppPaths.ForMachine();
        string source = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(source, "siaara-agent.staticwebassets.runtime.json")))
        {
            // A build folder points at the source tree and the build machine's package cache; a service cannot run from it.
            await output.WriteLineAsync("This is a build folder, not a published copy of SIAARA. Install from the release package "
                + "(or from: dotnet publish app/src/Siaara.Viewer.Host -c Release -o <folder>).").ConfigureAwait(false);
            return 1;
        }
        if (RuntimeProblem(DotnetRoot()) is string problem)
        {
            await output.WriteLineAsync(problem).ConfigureAwait(false);
            return 1;
        }
        if (NotRootOnly(os.ProgramDir) is string openDir)
        {
            await output.WriteLineAsync("The program folder " + os.ProgramDir + " can be changed by users other than root (" + openDir
                + "); a service must not run from it. Fix the owner and mode of that folder and install again.").ConfigureAwait(false);
            return 1;
        }
        if (KeyRing.Exists(paths.KeyRingFile) && os.IsRegistered)
        {
            // B11: an update. The new program refuses a newer store or format itself and nothing is changed then.
            await output.WriteLineAsync("SIAARA is installed: updating the program (the receiver stops for a few seconds).").ConfigureAwait(false);
            DateTime t0 = DateTime.UtcNow;
            os.Stop();
            CopyProgram(source, os.ProgramDir);
            os.Start();
            bool up = await WaitForAgentAsync(os.Endpoint, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            await output.WriteLineAsync(up ? string.Create(CultureInfo.InvariantCulture, $"Updated; the agent answers again after {(DateTime.UtcNow - t0).TotalSeconds:F0} s.")
                : "Updated, but the agent does not answer: see siaara-agent logs and the OS log.").ConfigureAwait(false);
            return up ? 0 : 1;
        }

        InstallType type = o.Type ?? (o.AssumeDefaults ? InstallType.Standard : await AskTypeAsync(input, output).ConfigureAwait(false));
        string address = o.Address ?? (o.AssumeDefaults ? MainAddress() : await AskAddressAsync(input, output).ConfigureAwait(false));
        bool firewall = o.Firewall ?? (o.AssumeDefaults || await AskYesAsync(input, output, "Add a firewall rule for the receiver's port? [Y/n] ", true).ConfigureAwait(false));

        var undo = new Undo();
        try
        {
            await output.WriteLineAsync("Installing the SIAARA agent as a system service...").ConfigureAwait(false);
            if (!Directory.Exists(os.ProgramDir))
            {
                string dir = os.ProgramDir;
                undo.Add(dir, () => Directory.Delete(dir, recursive: true));
            }
            CopyProgram(source, os.ProgramDir);
            string agent = os.AgentPath(os.ProgramDir);
            os.CreateServiceAccount(undo);
            os.CreateGroups(type, undo);
            string admins = RoleGroups.ForThisOs(type)[0].Group;
            os.AddToGroup(os.InstallingUser, admins);
            if (!OperatingSystem.IsWindows())
            {
                os.AddToGroup(os.InstallingUser, RoleGroups.UnixSocketGroup);
            }
            await output.WriteLineAsync("  " + os.InstallingUser + " is the first member of \"" + admins + "\" (D2).").ConfigureAwait(false);
            os.PrepareDataFolder(paths, undo);
            int port = 11112;
            if (KeyRing.Exists(paths.KeyRingFile))
            {
                // Data kept from an earlier install (uninstall keeps it): its key ring, settings and recovery key stay as
                // they are; the service opens them with the root key kept beside them (Linux, macOS) or in the key store.
                await output.WriteLineAsync("  Using the data kept from an earlier install in " + paths.BaseFolder
                    + ": its key ring, settings and recovery key are unchanged (the receiver address can be changed with set-address).").ConfigureAwait(false);
            }
            else
            {
                port = await SetUpKeysAndSettingsAsync(os, paths, type, address, o.VaultEnvFile, input, output, undo).ConfigureAwait(false);
                if (port < 0)
                {
                    undo.Run(output);
                    return 1;
                }
            }
            os.GiveDataToService(paths);
            os.RegisterService(agent, DotnetRoot(), undo);
            if (firewall)
            {
                string? rule = os.AddFirewallRule(port, agent);
                await output.WriteLineAsync(rule is null ? "  No firewall was found to add a rule to." : "  Firewall: " + rule).ConfigureAwait(false);
            }
            os.Start();
            bool up = await WaitForAgentAsync(os.Endpoint, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            undo.Clear();
            await output.WriteLineAsync(up ? "The SIAARA agent is installed and running." : "Installed, but the agent does not answer yet: see the OS log.").ConfigureAwait(false);
            await output.WriteLineAsync(UsersHint(type, os)).ConfigureAwait(false);
            return up ? 0 : 1;
        }
        catch (Exception e) when (e is InstallException or IOException or UnauthorizedAccessException or KeyLockedException
            or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            await output.WriteLineAsync("Install failed: " + e.Message).ConfigureAwait(false);
            undo.Run(output);
            return 1;
        }
    }

    /// <summary>A new install's root key, key ring (recovery key typed back), settings and first audit line; the receiver port, or -1 when the recovery key was not confirmed.</summary>
    private static async Task<int> SetUpKeysAndSettingsAsync(IOsInstall os, AppPaths paths, InstallType type, string address, string? vaultEnv,
        TextReader input, TextWriter output, Undo undo)
    {
        IKeyProvider osRoot = os.CreateRootKey(paths, undo);
        IKeyProvider root = osRoot;
        if (vaultEnv is not null)
        {
            // Q57/Q59: the OS key store keeps the app's signing key; the vault's data key is the root.
            Core.Crypto.PezhVault.PezhVaultSettings vs = Core.Crypto.PezhVault.PezhVaultSettings.FromEnvFile(vaultEnv, out string pem);
            root = Core.Crypto.PezhVault.PezhVaultProvider.Create(paths.KeyFolder, vs, pem, osRoot);
            undo.Add("the Pezh-Vault files", () =>
            {
                File.Delete(Path.Combine(paths.KeyFolder, Core.Crypto.PezhVault.PezhVaultProvider.RootFileName));
                File.Delete(Path.Combine(paths.KeyFolder, Core.Crypto.PezhVault.PezhVaultProvider.AppKeyFileName));
            });
            await output.WriteLineAsync("  Key-encryption key under the Pezh-Vault " + ((Core.Crypto.PezhVault.PezhVaultProvider)root).Describe + ".").ConfigureAwait(false);
        }
        try
        {
            if (!await FirstRunSetup.EnsureKeyRingAsync(paths, root, input, output, interactive: true).ConfigureAwait(false))
            {
                return -1;
            }
            undo.Add("the key ring", () =>
            {
                File.Delete(paths.KeyRingFile);
                File.Delete(KeyRing.MirrorPath(paths.KeyRingFile));
            });
            os.FinishRootKey(paths, osRoot, undo);
            using KeyRing ring = KeyRing.Open(paths.KeyRingFile, root);
            var files = new ProtectedFiles(ring);
            var settings = new SettingsStore(paths.SettingsFile, files);
            settings.Update(p =>
            {
                p.Agent.InstallType = type;
                p.Network.Scp.BindAddress = address;
            });
            using (var audit = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files))
            {
                audit.Append("agent.install", AuditOutcome.Success, new Dictionary<string, string>
                {
                    ["installType"] = type.ToString(),
                    ["firstAdmin"] = "os:" + os.InstallingUser,
                    ["keyStore"] = ring.RootKeyId,
                    ["address"] = address.Length == 0 ? "every interface" : address,
                });
            }
            return settings.Current.Network.Scp.Port;
        }
        finally
        {
            (root as IDisposable)?.Dispose();
        }
    }

    public static async Task<int> UninstallAsync(IOsInstall os, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(os);
        if (!os.IsElevated)
        {
            await output.WriteLineAsync(OperatingSystem.IsWindows() ? "Run uninstall as an administrator." : "Run uninstall with sudo.").ConfigureAwait(false);
            return 6;
        }
        AppPaths paths = AppPaths.ForMachine();
        string agent = os.AgentPath(os.ProgramDir);
        if (os.IsRegistered)
        {
            os.Stop();
            os.UnregisterService();
        }
        os.RemoveFirewallRule(11112, agent);
        IEnumerable<string> groups = RoleGroups.ForThisOs(InstallType.Standard).Concat(RoleGroups.ForThisOs(InstallType.SingleWorkstation))
            .Select(g => g.Group);
        if (!OperatingSystem.IsWindows())
        {
            groups = groups.Append(RoleGroups.UnixSocketGroup);
        }
        foreach (string group in groups.Distinct(StringComparer.Ordinal))
        {
            if (!os.RemoveGroupIfEmpty(group))
            {
                await output.WriteLineAsync("  The group \"" + group + "\" still has members and stays (B2a).").ConfigureAwait(false);
            }
        }
        os.RemoveServiceAccount();
        if (Directory.Exists(os.ProgramDir) && !IsInside(AppContext.BaseDirectory, os.ProgramDir))
        {
            // The stopped agent's process can hold its files for a moment after the service reports it stopped.
            string? left = await DeleteFolderAsync(os.ProgramDir, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            await output.WriteLineAsync(left is null ? "  Removed the program from " + os.ProgramDir + "."
                : "  The program in " + os.ProgramDir + " could not be removed (" + left + "); delete that folder afterwards.").ConfigureAwait(false);
        }
        else if (Directory.Exists(os.ProgramDir))
        {
            await output.WriteLineAsync("  The program in " + os.ProgramDir + " is running this uninstall; delete that folder afterwards.").ConfigureAwait(false);
        }
        await output.WriteLineAsync("The SIAARA agent is uninstalled. The data, its key ring and the encrypted files stay in "
            + paths.BaseFolder + " (nothing is deleted); keep the recovery key.").ConfigureAwait(false);
        return 0;
    }

    /// <summary>Deletes a folder, trying again while its files are still in use; null when done, else why not.</summary>
    private static async Task<string?> DeleteFolderAsync(string folder, TimeSpan wait)
    {
        DateTime end = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow > end)
                {
                    return e.Message;
                }
                await Task.Delay(500).ConfigureAwait(false);
            }
        }
    }

    private static bool IsInside(string path, string folder) =>
        (Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(
            Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The .NET runtime folder this agent runs on (the service is told where it is).</summary>
    public static string? DotnetRoot()
    {
        string? core = Path.GetDirectoryName(typeof(object).Assembly.Location); // .../shared/Microsoft.NETCore.App/<version>
        return core is null ? null : Path.GetFullPath(Path.Combine(core, "..", "..", ".."));
    }

    /// <summary>
    /// Q50: the service runs the .NET runtime it is installed with, so that runtime must be one only administrators can
    /// change (else any user who can write it runs code as the service) and the service account must reach it. Null when
    /// it is fine, else why not in plain words. Windows: under Program Files. Linux, macOS: every folder up to / owned by
    /// root and not writable by group or others, and outside /root and /home (ProtectHome).
    /// </summary>
    public static string? RuntimeProblem(string? runtime)
    {
        if (runtime is null)
        {
            return "The .NET runtime's folder could not be found.";
        }
        string fix = " Install .NET for all users (" + (OperatingSystem.IsWindows() ? "the .NET installer puts it in Program Files"
            : OperatingSystem.IsMacOS() ? "the .NET .pkg puts it in /usr/local/share/dotnet" : "the distribution's dotnet-runtime-10.0 package, or a copy in /usr/lib/dotnet owned by root")
            + ") and run the install with it.";
        if (OperatingSystem.IsWindows())
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return runtime.StartsWith(pf + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? null
                : "The .NET runtime in " + runtime + " is not under " + pf + ": a service must not run a runtime that other users can change." + fix;
        }
        string full = Path.GetFullPath(runtime);
        if (full == "/root" || full.StartsWith("/root/", StringComparison.Ordinal) || full.StartsWith("/home/", StringComparison.Ordinal)
            || full.StartsWith("/Users/", StringComparison.Ordinal))
        {
            return "The .NET runtime in " + full + " is in a home folder, which the service cannot reach and which is not protected." + fix;
        }
        string? open = NotRootOnly(full);
        return open is null ? null : "The .NET runtime in " + full + " can be changed by users other than root (" + open + ")." + fix;
    }

    /// <summary>
    /// Q50, Unix: the first folder from this one up to / that is not owned by root or can be written by group or others
    /// (sticky folders such as /tmp count as written), or null when all are root-only. A folder that does not exist yet is skipped.
    /// </summary>
    public static string? NotRootOnly(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }
        for (string? d = Path.GetFullPath(folder); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
        {
            if (!Directory.Exists(d))
            {
                continue;
            }
            (int code, string owner) = OsTool.Run("stat", OperatingSystem.IsMacOS() ? ["-f", "%u", d] : ["-c", "%u", d]);
            UnixFileMode mode = File.GetUnixFileMode(d);
            if (code != 0 || owner.Trim() != "0" || (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                return d;
            }
        }
        return null;
    }

    /// <summary>
    /// Copies the program folder (overwriting older files). Unix: folders 0755 and files 0644 (0755 when executable),
    /// whatever the installer's umask, so only root can change the program (Q50).
    /// </summary>
    public static void CopyProgram(string from, string to)
    {
        string a = Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar), b = Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return;
        }
        const UnixFileMode R = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode X = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        void Folder(string dir)
        {
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir, R | X);
            }
        }
        Folder(b);
        foreach (string dir in Directory.GetDirectories(a, "*", SearchOption.AllDirectories))
        {
            Folder(Path.Combine(b, Path.GetRelativePath(a, dir)));
        }
        foreach (string f in Directory.GetFiles(a, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(b, Path.GetRelativePath(a, f));
            File.Copy(f, target, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target, (File.GetUnixFileMode(f) & UnixFileMode.UserExecute) != 0 ? R | X : R);
            }
        }
    }

    public static async Task<bool> WaitForAgentAsync(string endpoint, TimeSpan timeout)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            try
            {
                AgentIpcClient c = await AgentIpcClient.ConnectAsync(endpoint, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                await using (c.ConfigureAwait(false))
                {
                    JsonObject? r = await c.SendAsync(new JsonObject { ["type"] = "health" }).ConfigureAwait(false);
                    // An answer of any kind (even "not in a SIAARA group" for an installer whose new group is not in its token yet) means it runs.
                    if (r is not null)
                    {
                        return true;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Someone listens but this account may not use it yet (Windows: a new group counts after sign-in).
                return true;
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                // Not up yet.
            }
            await Task.Delay(500).ConfigureAwait(false);
        }
        return false;
    }

    private static string MainAddress() => ListenAddresses.MainLanAddress()?.ToString() ?? "";

    private static string UsersHint(InstallType type, IOsInstall os)
    {
        IReadOnlyList<(string Group, ViewerRole Role)> groups = RoleGroups.ForThisOs(type);
        string add = OperatingSystem.IsWindows() ? "net localgroup \"" + groups[^1].Group + "\" <user> /add"
            : OperatingSystem.IsMacOS() ? "sudo dseditgroup -o edit -a <user> -t user " + groups[^1].Group + " && sudo dseditgroup -o edit -a <user> -t user " + RoleGroups.UnixSocketGroup
            : "sudo usermod -aG " + groups[^1].Group + "," + RoleGroups.UnixSocketGroup + " <user>";
        return "Users open SIAARA with siaara-viewer. Give each user a role by adding them to one of: "
            + string.Join(", ", groups.Select(g => "\"" + g.Group + "\" (" + RoleGroups.Name(g.Role) + ")")) + ". For example: " + add + ". "
            + (OperatingSystem.IsWindows() ? "A user added to a group signs out and in again before it counts (Windows reads groups at sign-in)." : "")
            + " Keep the recovery key somewhere safe. Program: " + os.ProgramDir;
    }

    private static async Task<InstallType> AskTypeAsync(TextReader input, TextWriter output)
    {
        await output.WriteLineAsync("Install type: 1 = standard (Admins, Radiologists, Technicians, Viewers), 2 = single workstation (Admins and Users). [1] ").ConfigureAwait(false);
        string? a = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
        return a == "2" ? InstallType.SingleWorkstation : InstallType.Standard;
    }

    private static async Task<string> AskAddressAsync(TextReader input, TextWriter output)
    {
        IReadOnlyList<ListenCandidate> list = ListenAddresses.Candidates();
        await output.WriteLineAsync("The receiver listens on (B3):").ConfigureAwait(false);
        for (int i = 0; i < list.Count; i++)
        {
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  {i + 1} = {list[i].Address} ({list[i].Interface}){(list[i].IsMain ? " - main network card" : "")}")).ConfigureAwait(false);
        }
        await output.WriteLineAsync("  0 = every network interface").ConfigureAwait(false);
        int main = Math.Max(0, list.ToList().FindIndex(c => c.IsMain));
        await output.WriteAsync(string.Create(CultureInfo.InvariantCulture, $"Choose [{(list.Count == 0 ? 0 : main + 1)}]: ")).ConfigureAwait(false);
        string? a = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(a))
        {
            return list.Count == 0 ? "" : list[main].Address.ToString();
        }
        return int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= list.Count ? list[n - 1].Address.ToString() : "";
    }

    private static async Task<bool> AskYesAsync(TextReader input, TextWriter output, string question, bool deflt)
    {
        await output.WriteAsync(question).ConfigureAwait(false);
        string? a = (await input.ReadLineAsync().ConfigureAwait(false))?.Trim();
        return string.IsNullOrEmpty(a) ? deflt : a.StartsWith('y') || a.StartsWith('Y');
    }
}
