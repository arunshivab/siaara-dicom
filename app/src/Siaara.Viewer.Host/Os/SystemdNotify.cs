// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Siaara.Viewer.Host.Os;

/// <summary>
/// systemd's notify protocol (M3 Step 1, B7: <c>Type=notify</c>, <c>WatchdogSec=30</c>): one datagram to
/// <c>$NOTIFY_SOCKET</c> per message ("READY=1", "STOPPING=1", "WATCHDOG=1", "STATUS=..."). No library: a unix datagram
/// socket of our own.
/// </summary>
internal static class SystemdNotify
{
    /// <summary>True when systemd asked for notifications.</summary>
    public static bool Available => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOTIFY_SOCKET"));

    /// <summary>How often to send WATCHDOG=1 (half the interval systemd set), or null when systemd keeps no watchdog for us.</summary>
    public static TimeSpan? WatchdogInterval
    {
        get
        {
            string? usec = Environment.GetEnvironmentVariable("WATCHDOG_USEC");
            string? pid = Environment.GetEnvironmentVariable("WATCHDOG_PID");
            if (string.IsNullOrEmpty(usec) || !long.TryParse(usec, NumberStyles.None, CultureInfo.InvariantCulture, out long us) || us <= 0)
            {
                return null;
            }
            if (!string.IsNullOrEmpty(pid) && pid != Environment.ProcessId.ToString(CultureInfo.InvariantCulture))
            {
                return null;
            }
            return TimeSpan.FromMicroseconds(us / 2);
        }
    }

    /// <summary>Sends one notification (ignored when systemd did not ask for them).</summary>
    /// <param name="state">For example "READY=1".</param>
    /// <returns>True when sent.</returns>
    public static bool Send(string state)
    {
        string? path = Environment.GetEnvironmentVariable("NOTIFY_SOCKET");
        if (string.IsNullOrEmpty(path) || OperatingSystem.IsWindows())
        {
            return false;
        }
        if (path[0] == '@')
        {
            path = "\0" + path[1..]; // abstract namespace
        }
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path));
            s.Send(Encoding.UTF8.GetBytes(state));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
