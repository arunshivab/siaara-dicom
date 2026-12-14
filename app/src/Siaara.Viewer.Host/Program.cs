// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Samples;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Core.Toolkit;
using Siaara.Viewer.Host.Os;

namespace Siaara.Viewer.Host;

/// <summary>
/// siaara-agent, the viewer's background agent (M3 Step 1, A1). Commands:
/// <code>
/// siaara-agent run [--mode service|user|foreground] [--data-dir DIR] [--store DIR] [--verbose]
/// siaara-agent status [--mode service|user] [--data-dir DIR]
/// siaara-agent logs [--audit] [--data-dir DIR] [--mode service|user]
/// siaara-agent set-address ADDRESS|every [--mode service|user]
/// siaara-agent rotate-key [--data-dir DIR] [--mode service|user]
/// siaara-agent recovery-key verify|restore [--data-dir DIR] [--mode service|user]
/// siaara-agent samples DIR [--full]
/// siaara-agent install [--type standard|single] [--address ADDRESS|every] [--firewall yes|no] [--yes]
/// siaara-agent import [--from FOLDER] [--yes]
/// siaara-agent uninstall | start | stop | restart
/// </code>
/// Exit codes: 0 done; 1 failed; 2 toolkit library missing or of another ABI; 3 not set up; 4 written by a newer
/// version (nothing changed); 5 the agent is not running; 6 refused (not allowed); 7 the data is locked; 64 usage;
/// 70 "run --mode service" not started by the service manager.
/// </summary>
internal static class Program
{
    private const int Usage = 64;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            await Console.Out.WriteLineAsync(HelpText).ConfigureAwait(false);
            return args.Length == 0 ? Usage : 0;
        }
        string command = args[0];
        string? sub = command is "recovery-key" or "key-store" && args.Length > 1 ? args[1] : null;
        var rest = new List<string>(args.Skip(sub is null ? 1 : 2));
        string? dataDir = null, store = null, modeText = null;
        bool verbose = false, full = false, audit = false, yes = false;
        string? typeText = null, addressText = null, firewallText = null, fromText = null, vaultEnv = null, keyStore = null;
        var positional = new List<string>();
        for (int i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--data-dir" when i + 1 < rest.Count: dataDir = rest[++i]; break;
                case "--store" when i + 1 < rest.Count: store = rest[++i]; break;
                case "--mode" when i + 1 < rest.Count && rest[i + 1] is "service" or "user" or "foreground": modeText = rest[++i]; break;
                case "--verbose": verbose = true; break;
                case "--full": full = true; break;
                case "--audit": audit = true; break;
                case "--yes": yes = true; break;
                case "--type" when i + 1 < rest.Count && rest[i + 1] is "standard" or "single": typeText = rest[++i]; break;
                case "--address" when i + 1 < rest.Count: addressText = rest[++i]; break;
                case "--from" when i + 1 < rest.Count: fromText = rest[++i]; break;
                case "--vault-env" when i + 1 < rest.Count: vaultEnv = rest[++i]; break;
                case "--key-store" when i + 1 < rest.Count && rest[i + 1] is "os" or "pezh-vault": keyStore = rest[++i]; break;
                case "--firewall" when i + 1 < rest.Count && rest[i + 1] is "yes" or "no": firewallText = rest[++i]; break;
                default:
                    if (rest[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        await Console.Error.WriteLineAsync("unknown argument: " + rest[i]).ConfigureAwait(false);
                        return Usage;
                    }
                    positional.Add(rest[i]);
                    break;
            }
        }
        bool either = modeText is null;
        // Commands that read the data files themselves use the installed service's data when there is one and no --mode was given.
        bool readsFiles = command is "logs" or "rotate-key" or "recovery-key" or "key-store";
        AgentMode mode = modeText switch
        {
            "service" => AgentMode.Service,
            "user" => AgentMode.User,
            "foreground" => AgentMode.Foreground,
            _ => command == "run" ? AgentMode.Foreground
                : readsFiles && KeyRing.Exists(AppPaths.ForMachine().KeyRingFile) ? AgentMode.Service : AgentMode.User,
        };
        var o = new AgentOptions { Mode = mode, DataDir = dataDir, StoreRoot = store, Verbose = verbose };

        switch (command)
        {
            case "run":
                return await RunAsync(o).ConfigureAwait(false);
            case "status":
                return await StatusAsync(o, either).ConfigureAwait(false);
            case "set-address" when positional.Count == 1:
                return await SetAddressAsync(o, positional[0], either).ConfigureAwait(false);
            case "logs":
                return await LogsAsync(o, audit).ConfigureAwait(false);
            case "rotate-key":
                return await RotateKeyAsync(o).ConfigureAwait(false);
            case "recovery-key" when sub is "verify":
                return await RecoveryVerifyAsync(o).ConfigureAwait(false);
            case "recovery-key" when sub is "restore":
                return await RecoveryRestoreAsync(o).ConfigureAwait(false);
            case "install":
                return await Install.Installer.InstallAsync(new Install.InstallOptions
                {
                    Type = typeText switch { "standard" => InstallType.Standard, "single" => InstallType.SingleWorkstation, _ => null },
                    Address = addressText == "every" ? "" : addressText,
                    Firewall = firewallText switch { "yes" => true, "no" => false, _ => null },
                    AssumeDefaults = yes,
                    VaultEnvFile = keyStore == "pezh-vault" ? vaultEnv ?? "" : null,
                }, Install.Installer.ForThisOs(), Console.In, Console.Out).ConfigureAwait(false);
            case "vault-check" when vaultEnv is not null:
                return await VaultCommands.CheckAsync(vaultEnv, Console.Out).ConfigureAwait(false);
            case "key-store" when sub is "pezh-vault" && vaultEnv is not null || sub is "os":
                if (await AgentRunsAsync(o).ConfigureAwait(false))
                {
                    await Console.Error.WriteLineAsync("Stop the agent first: it holds the current key in memory.").ConfigureAwait(false);
                    return 1;
                }
                return sub == "os" ? await VaultCommands.ToOsAsync(o.Paths, Console.Out).ConfigureAwait(false)
                    : await VaultCommands.ToVaultAsync(o.Paths, vaultEnv!, Console.Out).ConfigureAwait(false);
            case "import":
                return await ImportCommand.RunAsync(fromText, yes,
                    either ? AgentProtocol.EndpointFor(AgentMode.Service, AppPaths.ForMachine()) : AgentProtocol.EndpointFor(o.Mode, o.Paths),
                    Console.In, Console.Out).ConfigureAwait(false);
            case "uninstall":
                return await Install.Installer.UninstallAsync(Install.Installer.ForThisOs(), Console.Out).ConfigureAwait(false);
            case "start" or "stop" or "restart":
                return await ServiceCommandAsync(command).ConfigureAwait(false);
            case "samples" when positional.Count == 1:
            {
                IReadOnlyList<string> files = SampleData.WriteDemoSet(positional[0], full);
                await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"Wrote {files.Count} synthetic files to {Path.Combine(positional[0], "folder")} and a DICOMDIR set to {Path.Combine(positional[0], "dicomdir-set")}.")).ConfigureAwait(false);
                return 0;
            }
            default:
                await Console.Error.WriteLineAsync("unknown command; see siaara-agent --help").ConfigureAwait(false);
                return Usage;
        }
    }

    private static async Task<int> ServiceCommandAsync(string command)
    {
        Install.IOsInstall os = Install.Installer.ForThisOs();
        if (!os.IsElevated)
        {
            await Console.Error.WriteLineAsync(OperatingSystem.IsWindows() ? "Run this as an administrator." : "Run this with sudo.").ConfigureAwait(false);
            return 6;
        }
        if (!os.IsRegistered)
        {
            await Console.Error.WriteLineAsync("The SIAARA agent is not installed as a service (siaara-agent install).").ConfigureAwait(false);
            return 3;
        }
        try
        {
            if (command is "stop" or "restart")
            {
                os.Stop();
            }
            if (command is "start" or "restart")
            {
                os.Start();
                if (!await Install.Installer.WaitForAgentAsync(os.Endpoint, TimeSpan.FromSeconds(60)).ConfigureAwait(false))
                {
                    await Console.Error.WriteLineAsync("Started, but the agent does not answer: see the OS log.").ConfigureAwait(false);
                    return 1;
                }
            }
        }
        catch (Install.InstallException e)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
        return 0;
    }

    private const string HelpText = """
        siaara-agent: the SIAARA Viewer's background agent (store, receiver, transfers, the local web page).

          run [--mode service|user|foreground] [--data-dir DIR] [--store DIR] [--verbose]
                       Run the agent. The installed service runs "run --mode service"; "foreground" (the default) is
                       for tests and containers and stops with Ctrl+C. The first foreground run in a data folder sets
                       up the encryption and shows the recovery key once.
          status       Show whether the agent runs, the receiver and its address, and running transfers.
          logs [--audit]
                       Print the app log (or the audit trail) of a data folder. Needs the agent's key.
          set-address ADDRESS|every
                       Admin: the receiver's listen address (one of this computer's addresses, or "every" interface).
          rotate-key   Admin, with the agent stopped: a new key-encryption key; every file's key is re-wrapped.
          recovery-key verify|restore
                       Check a recovery key, or put the data back under this computer's key store with it.
          samples DIR [--full]
                       Write synthetic, non-patient sample data.
          install [--type standard|single] [--address ADDRESS|every] [--firewall yes|no] [--yes]
                       Install the agent as a system service (administrator / sudo). Asks for anything not given;
                       --yes takes the defaults (standard, main network card, firewall rule). The recovery key's check
                       group is always typed back. Run again on an installed computer to update the program.
          import [--from FOLDER] [--yes]
                       Import your data from an earlier version (default: your own data folder) into the agent. A
                       SIAARA admin runs it as the owner of that folder. The folder is only read, never changed.
          install ... --key-store pezh-vault --vault-env FILE
                       Install with the key-encryption key under a Pezh-Vault (FILE: the vault's onboarding file).
          vault-check --vault-env FILE
                       Check a Pezh-Vault: sign-in, data key, unwrap, rewrap, a refused wrong context. Writes nothing.
          key-store pezh-vault --vault-env FILE | key-store os
                       Move the key-encryption key under a Pezh-Vault, or back to the OS key store (agent stopped).
          uninstall    Remove the service, the firewall rule and empty groups. The data and its keys stay.
          start | stop | restart
                       Start, stop or restart the installed service (administrator / sudo).

        Exit codes: 0 done, 1 failed, 2 toolkit library problem, 3 not set up, 4 newer format (nothing changed),
        5 agent not running, 6 not allowed, 7 data locked, 64 usage, 70 not started by the service manager.
        """;

    private static async Task<int> RunAsync(AgentOptions o)
    {
        // The native toolkit must have the ABI this build was compiled against.
        try
        {
            if (!Tk.AbiMatches)
            {
                await Console.Error.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"siaara-agent: toolkit version mismatch (library ABI {Tk.AbiVersion}, expected {Tk.ExpectedAbiVersion}).")).ConfigureAwait(false);
                return 2;
            }
        }
        catch (DllNotFoundException e)
        {
            await Console.Error.WriteLineAsync("siaara-agent: the toolkit library was not found. " + e.Message).ConfigureAwait(false);
            return 2;
        }
        if (Environment.GetEnvironmentVariable("DOTNET_DbgEnableMiniDump") == "1")
        {
            // Crash dumps would hold patient data from memory: the agent never enables them.
            await Console.Error.WriteLineAsync("siaara-agent: crash dumps are enabled in the environment (DOTNET_DbgEnableMiniDump); unset it.").ConfigureAwait(false);
            return 2;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            OsLog.Write(OsLogLevel.Error, "crashed (" + (e.ExceptionObject as Exception)?.GetType().Name + ")");

        if (o.Mode == AgentMode.Foreground && !await FirstRunSetup.EnsureKeyRingAsync(o.Paths,
            RootKeyProviders.DefaultOsStore(o.Paths.KeyFolder, machineKey: false), Console.In, Console.Out, interactive: !Console.IsInputRedirected).ConfigureAwait(false))
        {
            return 3;
        }
        OsLog.ToSystem = o.Mode != AgentMode.Foreground;
        if (o.Mode == AgentMode.Service && OperatingSystem.IsWindows())
        {
            int code = WindowsService.Run((stop, life) => AgentRunner.RunAsync(o, life, stop));
            if (code == 70)
            {
                await Console.Error.WriteLineAsync("siaara-agent: \"run --mode service\" is started by the Windows service manager (sc start SiaaraAgent).").ConfigureAwait(false);
            }
            return code;
        }
        using var stop = new CancellationTokenSource();
        using PosixSignalRegistration term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using PosixSignalRegistration intr = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
        IAgentLifecycle life = SystemdNotify.Available ? new SystemdLifecycle() : new NoLifecycle();
        return await AgentRunner.RunAsync(o, life, stop.Token).ConfigureAwait(false);
    }

    // The agent of this user if it runs, else the service (unless --mode said which).
    private static async Task<(AgentIpcClient? Client, string Endpoint)> ConnectAsync(AgentOptions o, bool either)
    {
        var tries = new List<string> { AgentProtocol.EndpointFor(o.Mode, o.Paths) };
        if (either)
        {
            tries.Add(AgentProtocol.EndpointFor(AgentMode.Service, AppPaths.ForMachine()));
        }
        bool denied = false;
        foreach (string e in tries.Distinct(StringComparer.Ordinal))
        {
            try
            {
                return (await AgentIpcClient.ConnectAsync(e, TimeSpan.FromSeconds(3)).ConfigureAwait(false), e);
            }
            catch (UnauthorizedAccessException)
            {
                denied = true;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                // Next.
            }
        }
        return (null, denied ? Denied : tries[^1]);
    }

    private const string Denied = "denied";

    private static async Task<int> NotRunningAsync(string endpoint)
    {
        if (endpoint == Denied)
        {
            await Console.Error.WriteLineAsync(AgentIpcClient.NotAllowedMessage).ConfigureAwait(false);
            return 6;
        }
        await Console.Error.WriteLineAsync("The SIAARA agent is not running. Start it with: "
            + (OperatingSystem.IsWindows() ? "sc start SiaaraAgent" : OperatingSystem.IsMacOS() ? "sudo launchctl kickstart -k system/in.sthraas.siaara.agent"
                : "sudo systemctl start siaara-agent")).ConfigureAwait(false);
        return 5;
    }

    private static int CodeOf(JsonObject? r) => r is null ? 1 : r["ok"]?.GetValue<bool>() == true ? 0
        : r["error"]?.GetValue<string>() switch { "forbidden" => 6, "data-locked" => 7, _ => 1 };

    private static async Task<int> StatusAsync(AgentOptions o, bool either)
    {
        (AgentIpcClient? c, string ep) = await ConnectAsync(o, either).ConfigureAwait(false);
        if (c is null)
        {
            return await NotRunningAsync(ep).ConfigureAwait(false);
        }
        await using (c.ConfigureAwait(false))
        {
            JsonObject? r = await c.SendAsync(new JsonObject { ["type"] = "status" }).ConfigureAwait(false);
            await Console.Out.WriteLineAsync(r?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "no answer").ConfigureAwait(false);
            if (r?["error"] is not null)
            {
                await Console.Error.WriteLineAsync(r["message"]?.GetValue<string>()).ConfigureAwait(false);
            }
            return CodeOf(r);
        }
    }

    private static async Task<int> SetAddressAsync(AgentOptions o, string address, bool either)
    {
        (AgentIpcClient? c, string ep) = await ConnectAsync(o, either).ConfigureAwait(false);
        if (c is null)
        {
            return await NotRunningAsync(ep).ConfigureAwait(false);
        }
        await using (c.ConfigureAwait(false))
        {
            JsonObject? r = await c.SendAsync(new JsonObject { ["type"] = "set-address", ["address"] = address }).ConfigureAwait(false);
            await Console.Out.WriteLineAsync(r?["ok"]?.GetValue<bool>() == true ? "The receiver now listens on " + (address == "every" ? "every interface" : address) + "."
                : r?["message"]?.GetValue<string>() ?? "no answer").ConfigureAwait(false);
            return CodeOf(r);
        }
    }

    private static async Task<int> LogsAsync(AgentOptions o, bool audit)
    {
        AppPaths paths = o.Paths;
        using KeyRing? ring = TryOpenRing(paths);
        if (ring is null)
        {
            await Console.Error.WriteLineAsync("SIAARA is not set up in " + paths.BaseFolder + ".").ConfigureAwait(false);
            return 3;
        }
        {
            if (!ring.IsAvailable)
            {
                await Console.Error.WriteLineAsync("The data is locked: " + ring.LockedReason + ".").ConfigureAwait(false);
                return 7;
            }
            var files = new ProtectedFiles(ring);
            if (audit)
            {
                foreach (AuditEntry e in AuditLog.ReadEntries(paths.AuditFile, files))
                {
                    await Console.Out.WriteLineAsync(e.Seq.ToString(CultureInfo.InvariantCulture) + " " + e.Event + " " + e.Outcome
                        + (e.Reason.Length > 0 ? " (" + e.Reason + ")" : "") + " " + string.Join(" ", e.Data.Select(kv => kv.Key + "=" + kv.Value))).ConfigureAwait(false);
                }
                AuditVerification v = AuditLog.Verify(paths.AuditFile, AuditKeys.UnderKeyRing(files), files);
                await Console.Out.WriteLineAsync(v.IsIntact ? "audit trail intact (" + v.Lines + " entries)" : "AUDIT TRAIL NOT INTACT: " + v.Problem).ConfigureAwait(false);
                return v.IsIntact ? 0 : 1;
            }
            foreach (string f in AppLog.Files(paths.LogFolder))
            {
                RecordFileContent c = RecordReader.Read(ring, f, AppLog.Kind, AppLog.Kind);
                foreach (string line in c.Lines)
                {
                    await Console.Out.WriteLineAsync(line).ConfigureAwait(false);
                }
                if (c.Problem is not null)
                {
                    await Console.Out.WriteLineAsync("(" + Path.GetFileName(f) + ": " + c.Problem + ")").ConfigureAwait(false);
                }
            }
            return 0;
        }
    }

    private static KeyRing? TryOpenRing(AppPaths paths)
    {
        try
        {
            return KeySetup.Open(paths);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static async Task<RecoveryKey?> AskRecoveryKeyAsync()
    {
        await Console.Out.WriteAsync("Type the recovery key (the 8 groups, with or without the check group): ").ConfigureAwait(false);
        string? typed = await Console.In.ReadLineAsync().ConfigureAwait(false);
        try
        {
            return typed is null ? null : RecoveryKey.Parse(typed);
        }
        catch (FormatException e)
        {
            await Console.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task<bool> AgentRunsAsync(AgentOptions o)
    {
        (AgentIpcClient? c, _) = await ConnectAsync(o, either: false).ConfigureAwait(false);
        if (c is null)
        {
            return false;
        }
        await c.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    private static async Task<int> RotateKeyAsync(AgentOptions o)
    {
        AppPaths paths = o.Paths;
        if (await AgentRunsAsync(o).ConfigureAwait(false))
        {
            await Console.Error.WriteLineAsync("Stop the agent first: it holds the current key in memory.").ConfigureAwait(false);
            return 1;
        }
        using KeyRing? ring = TryOpenRing(paths);
        if (ring is null)
        {
            await Console.Error.WriteLineAsync("SIAARA is not set up in " + paths.BaseFolder + ".").ConfigureAwait(false);
            return 3;
        }
        {
            if (!ring.IsAvailable)
            {
                await Console.Error.WriteLineAsync("The data is locked: " + ring.LockedReason + ".").ConfigureAwait(false);
                return 7;
            }
            using RecoveryKey? rk = await AskRecoveryKeyAsync().ConfigureAwait(false);
            if (rk is null)
            {
                return 1;
            }
            RotationResult r = KeyRotation.Run(paths, ring, rk);
            var files = new ProtectedFiles(ring);
            using (var log = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files))
            {
                log.Append("key.rotated", r.Finished ? AuditOutcome.Success : AuditOutcome.Failure, new Dictionary<string, string>
                {
                    ["files"] = r.Files.ToString(CultureInfo.InvariantCulture),
                    ["rewrapped"] = r.Rewrapped.ToString(CultureInfo.InvariantCulture),
                    ["failed"] = r.Failed.Count.ToString(CultureInfo.InvariantCulture),
                    ["kekVersion"] = ring.KekVersion.ToString(CultureInfo.InvariantCulture),
                }, r.Finished ? null : "some files could not be re-wrapped; the earlier key is kept until they are dealt with");
            }
            await Console.Out.WriteLineAsync(r.Finished
                ? string.Create(CultureInfo.InvariantCulture, $"Done: {r.Files} files are under the new key (version {ring.KekVersion}); the earlier key was destroyed.")
                : string.Create(CultureInfo.InvariantCulture, $"Not finished: {r.Failed.Count} of {r.Files} files could not be re-wrapped; the earlier key is kept. Run rotate-key again after dealing with:")).ConfigureAwait(false);
            foreach ((string path, string problem) in r.Failed)
            {
                await Console.Out.WriteLineAsync("  " + path + ": " + problem).ConfigureAwait(false);
            }
            return r.Finished ? 0 : 1;
        }
    }

    private static async Task<int> RecoveryVerifyAsync(AgentOptions o)
    {
        AppPaths paths = o.Paths;
        if (!KeyRing.Exists(paths.KeyRingFile))
        {
            await Console.Error.WriteLineAsync("SIAARA is not set up in " + paths.BaseFolder + ".").ConfigureAwait(false);
            return 3;
        }
        using RecoveryKey? rk = await AskRecoveryKeyAsync().ConfigureAwait(false);
        if (rk is null)
        {
            return 1;
        }
        bool ok = KeyRing.VerifyRecovery(paths.KeyRingFile, rk);
        await Console.Out.WriteLineAsync(ok ? "This recovery key opens the data of this install." : "This recovery key does NOT belong to this install.").ConfigureAwait(false);
        return ok ? 0 : 1;
    }

    private static async Task<int> RecoveryRestoreAsync(AgentOptions o)
    {
        AppPaths paths = o.Paths;
        if (await AgentRunsAsync(o).ConfigureAwait(false))
        {
            await Console.Error.WriteLineAsync("Stop the agent first.").ConfigureAwait(false);
            return 1;
        }
        if (!KeyRing.Exists(paths.KeyRingFile))
        {
            await Console.Error.WriteLineAsync("SIAARA is not set up in " + paths.BaseFolder + " (no key ring to restore).").ConfigureAwait(false);
            return 3;
        }
        using RecoveryKey? rk = await AskRecoveryKeyAsync().ConfigureAwait(false);
        if (rk is null)
        {
            return 1;
        }
        IKeyProvider root = RootKeyProviders.DefaultOsStore(paths.KeyFolder, machineKey: o.Mode == AgentMode.Service, serviceMode: o.Mode == AgentMode.Service);
        try
        {
            using KeyRing ring = KeyRing.Restore(paths.KeyRingFile, rk, root);
            var files = new ProtectedFiles(ring);
            using var log = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files);
            log.Append("recovery.restore", AuditOutcome.Success, new Dictionary<string, string> { ["keyStore"] = root.KeyId });
        }
        catch (System.Security.Cryptography.CryptographicException e)
        {
            await Console.Error.WriteLineAsync("Not restored: " + e.Message).ConfigureAwait(false);
            return 1;
        }
        await Console.Out.WriteLineAsync("Restored: the data is now under " + root.KeyId + ". Start the agent.").ConfigureAwait(false);
        return 0;
    }
}
