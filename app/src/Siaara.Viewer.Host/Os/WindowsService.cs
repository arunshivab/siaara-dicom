// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Siaara.Viewer.Host.Os;

/// <summary>Tells the service manager how the agent is doing (Windows service status, systemd notify, or nothing).</summary>
internal interface IAgentLifecycle
{
    /// <summary>Started and serving.</summary>
    void Ready();

    /// <summary>Stopping; the drain may take a while.</summary>
    void Stopping();

    /// <summary>Still alive and healthy (the watchdog).</summary>
    void Alive();
}

/// <summary>No service manager (foreground).</summary>
internal sealed class NoLifecycle : IAgentLifecycle
{
    public void Ready()
    {
    }

    public void Stopping()
    {
    }

    public void Alive()
    {
    }
}

/// <summary>systemd: READY=1, STOPPING=1, WATCHDOG=1.</summary>
internal sealed class SystemdLifecycle : IAgentLifecycle
{
    public void Ready() => SystemdNotify.Send("READY=1\nSTATUS=receiving");

    public void Stopping() => SystemdNotify.Send("STOPPING=1");

    public void Alive() => SystemdNotify.Send("WATCHDOG=1");
}

/// <summary>
/// The Windows service side of the agent (M3 Step 1, B1, B7): our own P/Invoke to <c>advapi32</c>
/// (<c>StartServiceCtrlDispatcherW</c>, <c>RegisterServiceCtrlHandlerExW</c>, <c>SetServiceStatus</c>); the hosting package
/// that does this is a NuGet package and is not used. Stop and shutdown requests cancel the agent's run, which drains
/// (B10) while the service reports "stop pending" with a growing checkpoint.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsService
{
    /// <summary>The service name.</summary>
    public const string Name = "SiaaraAgent";

    private const uint OwnProcess = 0x10;
    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const uint ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5;
    private const uint AcceptStop = 1, AcceptShutdown = 4;
    private const int ErrorFailedServiceControllerConnect = 1063;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public char* Name;
        public delegate* unmanaged<uint, char**, void> Proc;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW(ServiceTableEntry* table);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint RegisterServiceCtrlHandlerExW(char* name, delegate* unmanaged<uint, uint, nint, nint, uint> handler, nint context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(nint handle, ServiceStatus* status);

    private static Func<CancellationToken, IAgentLifecycle, Task<int>>? s_body;
    private static readonly CancellationTokenSource s_stop = new();
    private static nint s_handle;
    private static uint s_checkPoint;
    private static int s_exitCode;
    private static Timer? s_pending;

    /// <summary>
    /// Runs the agent as a Windows service: hands the main thread to the service control dispatcher, which calls back
    /// with the service's main function. Returns the agent's exit code.
    /// </summary>
    /// <param name="body">The agent's run (cancelled on stop / shutdown).</param>
    /// <returns>Exit code; 70 when the process was not started by the service manager.</returns>
    public static int Run(Func<CancellationToken, IAgentLifecycle, Task<int>> body)
    {
        s_body = body;
        fixed (char* name = Name)
        {
            ServiceTableEntry* table = stackalloc ServiceTableEntry[2];
            table[0] = new ServiceTableEntry { Name = name, Proc = &ServiceMain };
            table[1] = default;
            if (!StartServiceCtrlDispatcherW(table))
            {
                return Marshal.GetLastPInvokeError() == ErrorFailedServiceControllerConnect ? 70 : 71;
            }
        }
        return s_exitCode;
    }

    [UnmanagedCallersOnly]
    private static void ServiceMain(uint argc, char** argv)
    {
        fixed (char* name = Name)
        {
            s_handle = RegisterServiceCtrlHandlerExW(name, &Handler, 0);
        }
        if (s_handle == 0)
        {
            return;
        }
        SetState(StartPending, 30_000);
        try
        {
            s_exitCode = s_body!(s_stop.Token, new Lifecycle()).GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // The service must report "stopped" whatever went wrong; the agent logged it.
        catch (Exception)
#pragma warning restore CA1031
        {
            s_exitCode = 1;
        }
        s_pending?.Dispose();
        SetState(Stopped, 0, s_exitCode == 0 ? 0u : 1066u /* ERROR_SERVICE_SPECIFIC_ERROR */, (uint)s_exitCode);
    }

    [UnmanagedCallersOnly]
    private static uint Handler(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case ControlStop:
            case ControlShutdown:
                SetState(StopPending, 45_000);
                s_stop.Cancel();
                return 0;
            case ControlInterrogate:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void SetState(uint state, uint waitHint, uint win32Exit = 0, uint specificExit = 0)
    {
        var st = new ServiceStatus
        {
            ServiceType = OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == Running ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = win32Exit,
            ServiceSpecificExitCode = specificExit,
            CheckPoint = state is StartPending or StopPending ? ++s_checkPoint : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(s_handle, &st);
    }

    private sealed class Lifecycle : IAgentLifecycle
    {
        public void Ready() => SetState(Running, 0);

        public void Stopping()
        {
            SetState(StopPending, 45_000);
            // The drain (D5, 30 s) and closing the store may take longer than one wait hint: keep the checkpoint moving.
            s_pending ??= new Timer(_ => SetState(StopPending, 45_000), null, 10_000, 10_000);
        }

        public void Alive()
        {
        }
    }
}
