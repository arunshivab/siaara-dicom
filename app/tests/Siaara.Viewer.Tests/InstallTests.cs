// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Xml.Linq;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Settings;
using Siaara.Viewer.Host.Install;

namespace Siaara.Viewer.Tests;

/// <summary>
/// M3 Step 1, section 1 (install): what the installer writes for each OS, the take-back on failure and the runtime
/// check. The real install on each OS runs in CI (app/tools/install_check.py) as administrator / root.
/// </summary>
internal static class InstallTests
{
    private static readonly string[] UnitLines =
    [
        "Type=notify", "ExecStart=/opt/siaara/siaara-agent run --mode service", "User=siaara", "SupplementaryGroups=siaara-agent",
        "Environment=DOTNET_ROOT=/usr/lib/dotnet", "WatchdogSec=30", "Restart=on-failure", "RestartSec=5", "UMask=0077",
        "NoNewPrivileges=yes", "ProtectSystem=strict", "ProtectHome=yes", "PrivateTmp=yes", "CapabilityBoundingSet=",
        "ReadWritePaths=/var/lib/siaara", "LoadCredentialEncrypted=siaara-kek:/var/lib/siaara/keys/siaara-kek.cred",
        "WantedBy=multi-user.target",
    ];

    public static void Register()
    {
        T.Case("install: the systemd unit has Type=notify, the watchdog, restarts and the B8 hardening", () =>
        {
            if (OperatingSystem.IsWindows())
            {
                return; // the unit's paths are Linux paths
            }
            var paths = new AppPaths("/var/lib/siaara");
            string unit = LinuxInstall.Unit("/opt/siaara/siaara-agent", "/usr/lib/dotnet", paths, credential: true);
            foreach (string line in UnitLines)
            {
                T.Check(unit.Split('\n').Contains(line), "unit line " + line);
            }
            T.Check(unit.Contains("RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX", StringComparison.Ordinal));
            T.Check(!LinuxInstall.Unit("/opt/siaara/siaara-agent", null, paths, credential: false).Contains("LoadCredentialEncrypted", StringComparison.Ordinal));
        });

        T.Case("install: the LaunchDaemon runs as _siaara at load, kept alive, umask 077, with launchd's socket", () =>
        {
            XDocument plist = XDocument.Parse(MacInstall.Plist("/usr/local/siaara/siaara-agent", "/usr/local/share/dotnet", 990));
            XElement dict = plist.Root!.Element("dict")!;
            XElement? Value(XElement d, string key) => d.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().First();
            T.Check(Value(dict, "Label")!.Value == MacInstall.Label);
            T.Check(Value(dict, "UserName")!.Value == "_siaara");
            T.Check(Value(dict, "RunAtLoad")!.Name == "true" && Value(dict, "KeepAlive")!.Name == "true");
            T.Check(Value(dict, "Umask")!.Value == "63"); // 077
            T.Check(string.Join(' ', Value(dict, "ProgramArguments")!.Elements().Select(e => e.Value)) == "/usr/local/siaara/siaara-agent run --mode service");
            XElement socket = Value(Value(dict, "Sockets")!, LaunchdSockets.Name)!;
            T.Check(Value(socket, "SockPathName")!.Value == LaunchdSockets.Path);
            T.Check(Value(socket, "SockPathMode")!.Value == "432"); // 0660
            T.Check(Value(socket, "SockPathGroup")!.Value == "990");
            T.Check(AgentProtocol.ServiceSocketPath() == (OperatingSystem.IsMacOS() ? LaunchdSockets.Path : AgentProtocol.ServiceSocketPath()));
            // A path with XML characters stays one string.
            T.Check(XDocument.Parse(MacInstall.Plist("/a&b/<c>/siaara-agent", null, null)).Root is not null);
        });

        T.Case("install: a step that fails takes back the steps before it, newest first, and goes on past one that cannot be taken back", () =>
        {
            var order = new List<string>();
            var undo = new Undo();
            undo.Add("one", () => order.Add("one"));
            undo.Add("two", () => throw new InstallException("busy"));
            undo.Add("three", () => order.Add("three"));
            using var w = new StringWriter();
            undo.Run(w);
            T.Check(string.Join(',', order) == "three,one");
            T.Check(w.ToString().Contains("could not take back: two (busy)", StringComparison.Ordinal));
            undo.Run(w);
            T.Check(order.Count == 2); // run once
        });

        T.Case("install: the service's .NET runtime and program folder must be root-only (Q50)", () =>
        {
            if (OperatingSystem.IsWindows())
            {
                T.Check(Installer.RuntimeProblem(@"C:\Users\someone\.dotnet") is not null);
                T.Check(Installer.RuntimeProblem(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")) is null);
                return;
            }
            T.Check(Installer.RuntimeProblem("/root/.dotnet")!.Contains("home folder", StringComparison.Ordinal));
            T.Check(Installer.RuntimeProblem("/home/someone/.dotnet") is not null);
            T.Check(Installer.RuntimeProblem(null) is not null);
            string open = Path.Combine(Path.GetTempPath(), "siaara-open-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(open);
            try
            {
                T.Check(Installer.NotRootOnly(open) is not null); // the temp folder is writable by others
                T.Check(Installer.NotRootOnly("/usr") is null || Environment.UserName != "root");
            }
            finally
            {
                Directory.Delete(open);
            }
        });

        T.Case("install: a memory root key wraps like the others and is recorded under the provider that will hold it", () =>
        {
            byte[] k = KeyWrap.NewKey();
            using var p = new MemoryKeyProvider("systemd-credential:siaara-kek", k);
            byte[] dek = KeyWrap.NewKey();
            byte[] w = p.Wrap(dek, "ctx"u8);
            T.Check(p.KeyId == "systemd-credential:siaara-kek");
            T.Check(p.Unwrap(w, "ctx"u8).AsSpan().SequenceEqual(dek));
            T.Check(KeyWrap.Open(k, w, "ctx"u8).AsSpan().SequenceEqual(dek)); // the same key systemd will hand the service
            k[0] ^= 1;
            T.Check(p.Unwrap(w, "ctx"u8).AsSpan().SequenceEqual(dek)); // the provider keeps its own copy
        });
    }
}
