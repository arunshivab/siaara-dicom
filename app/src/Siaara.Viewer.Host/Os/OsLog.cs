// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Siaara.Viewer.Core.Logging;
using LogLevel = Siaara.Viewer.Core.Logging.LogLevel;

namespace Siaara.Viewer.Host.Os;

/// <summary>Severity of an OS log line.</summary>
internal enum OsLogLevel
{
    /// <summary>Information.</summary>
    Info,

    /// <summary>Warning.</summary>
    Warning,

    /// <summary>Error.</summary>
    Error,
}

/// <summary>
/// The agent's lifecycle messages in the OS's own log (M3 Step 1, B9): start, stop, crash, address fall-back, key locked.
/// Fixed texts only, never patient data. Windows: the Event Log (source "SiaaraAgent", RegisterEventSourceW / ReportEventW).
/// Linux: journald, through standard error with the syslog priority prefix systemd reads. macOS: unified logging through
/// the OS's own <c>/usr/bin/logger</c> (see the Step 1 notes: <c>os_log</c> is a C macro whose messages need the format
/// in the calling binary). In the foreground the lines go to standard error.
/// </summary>
internal static partial class OsLog
{
    /// <summary>The Event Log source name.</summary>
    public const string Source = "SiaaraAgent";

    /// <summary>True when lines should go to the OS log (service and per-user modes); false = standard error only.</summary>
    public static bool ToSystem { get; set; }

    /// <summary>Writes a lifecycle line (also to the app log).</summary>
    /// <param name="level">Severity.</param>
    /// <param name="message">Fixed text, no patient data.</param>
    public static void Write(OsLogLevel level, string message)
    {
        AppLog.Write(level switch { OsLogLevel.Error => LogLevel.Error, OsLogLevel.Warning => LogLevel.Warning, _ => LogLevel.Information }, "agent", message);
        try
        {
            if (!ToSystem)
            {
                Console.Error.WriteLine("siaara-agent: " + message);
            }
            else if (OperatingSystem.IsWindows())
            {
                WindowsEventLog(level, message);
            }
            else if (OperatingSystem.IsMacOS())
            {
                using Process? p = Process.Start(new ProcessStartInfo("/usr/bin/logger")
                {
                    ArgumentList = { "-t", "siaara-agent", "-p", level == OsLogLevel.Error ? "user.err" : level == OsLogLevel.Warning ? "user.warning" : "user.notice", message },
                    UseShellExecute = false,
                });
                p?.WaitForExit(2000);
            }
            else
            {
                // journald reads "<n>" at the start of a line as its priority (3 error, 4 warning, 6 information).
                Console.Error.WriteLine((level == OsLogLevel.Error ? "<3>" : level == OsLogLevel.Warning ? "<4>" : "<6>") + message);
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppLog.Warn("agent", "the OS log could not be written (" + e.GetType().Name + ")");
        }
    }

    [LibraryImport("advapi32.dll", EntryPoint = "RegisterEventSourceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint RegisterEventSource(string? server, string source);

    [LibraryImport("advapi32.dll", EntryPoint = "ReportEventW", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool ReportEvent(nint log, ushort type, ushort category, uint eventId, nint sid, ushort strings, uint dataSize, char** text, nint data);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeregisterEventSource(nint log);

    [SupportedOSPlatform("windows")]
    private static unsafe void WindowsEventLog(OsLogLevel level, string message)
    {
        nint h = RegisterEventSource(null, Source);
        if (h == 0)
        {
            return;
        }
        try
        {
            ushort type = level switch { OsLogLevel.Error => 1, OsLogLevel.Warning => 2, _ => 4 };
            fixed (char* m = message)
            {
                char* one = m;
                ReportEvent(h, type, 0, level switch { OsLogLevel.Error => 1003u, OsLogLevel.Warning => 1002u, _ => 1001u }, 0, 1, 0, &one, 0);
            }
        }
        finally
        {
            DeregisterEventSource(h);
        }
    }
}
