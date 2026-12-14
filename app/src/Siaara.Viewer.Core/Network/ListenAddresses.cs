// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Siaara.Viewer.Core.Network;

/// <summary>An address of this machine the receiver can listen on.</summary>
/// <param name="Address">The address.</param>
/// <param name="Interface">The network card's name.</param>
/// <param name="IsMain">True for the main LAN card (pre-selected at install, Q2).</param>
public sealed record ListenCandidate(IPAddress Address, string Interface, bool IsMain);

/// <summary>
/// The receiver's listen address (Q2; M3 Step 1, B3, B4). The admin picks it once at install, from this machine's
/// addresses with the main LAN card's address pre-selected and "every interface" (an empty setting) offered. At each
/// start the saved address is used if this machine still has it; if not, the main LAN card's address is used and the
/// fall-back is logged and audited (<c>receiver.address_fallback</c>). It never falls back to every interface; with no
/// LAN card at all it falls back to this computer only (127.0.0.1).
/// </summary>
public static class ListenAddresses
{
    /// <summary>The IPv4 and IPv6 unicast addresses of the network cards that are up (no loopback), main card first.</summary>
    /// <returns>The candidates.</returns>
    public static IReadOnlyList<ListenCandidate> Candidates()
    {
        var list = new List<ListenCandidate>();
        string? main = MainInterfaceId();
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (UnicastIPAddressInformation a in ni.GetIPProperties().UnicastAddresses)
            {
                if (a.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(a.Address)
                    && !(a.Address.IsIPv6LinkLocal || a.Address.IsIPv6Multicast))
                {
                    list.Add(new ListenCandidate(a.Address, ni.Name, ni.Id == main && a.Address.AddressFamily == AddressFamily.InterNetwork));
                }
            }
        }
        return [.. list.OrderByDescending(c => c.IsMain).ThenBy(c => c.Address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)];
    }

    /// <summary>The main LAN card's IPv4 address: the first card that is up and has a default gateway, else the first card that is up.</summary>
    /// <returns>The address, or null when the machine has no network card up.</returns>
    public static IPAddress? MainLanAddress() => Candidates().FirstOrDefault(c => c.IsMain)?.Address
        ?? Candidates().FirstOrDefault(c => c.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;

    /// <summary>The address to listen on now, from the saved setting (B4).</summary>
    /// <param name="saved">The saved address; empty = every interface (an explicit choice at install).</param>
    /// <param name="candidates">This machine's addresses (tests give their own).</param>
    /// <returns>The address to bind ("" = every interface) and, when the saved one was gone, why.</returns>
    public static (string Bind, string? FallbackReason) Resolve(string saved, IReadOnlyList<ListenCandidate>? candidates = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        string s = saved.Trim();
        if (s.Length == 0)
        {
            return ("", null);
        }
        if (!IPAddress.TryParse(s, out IPAddress? want) || IPAddress.IsLoopback(want))
        {
            return (s, null);
        }
        candidates ??= Candidates();
        if (candidates.Any(c => c.Address.Equals(want)))
        {
            return (s, null);
        }
        IPAddress? main = candidates.FirstOrDefault(c => c.IsMain)?.Address ?? candidates.FirstOrDefault(c => c.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
        return main is null
            ? ("127.0.0.1", "the saved address is not on this computer any more and no network card is up; listening on this computer only")
            : (main.ToString(), "the saved address is not on this computer any more; listening on the main network card's address");
    }

    private static string? MainInterfaceId()
    {
        foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus == OperationalStatus.Up && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && ni.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any)))
            {
                return ni.Id;
            }
        }
        return null;
    }
}
