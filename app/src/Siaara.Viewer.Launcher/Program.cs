// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Text.Json.Nodes;
using Siaara.Viewer.Core.Agent;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Launcher;

/// <summary>
/// siaara-viewer, the per-user launcher (M3 Step 1, B13, B15, B16): connects to the agent's local socket (this user's
/// per-user agent if there is one, else the system service), asks for a single-use launch token for this OS user,
/// writes the one-shot launch page (owner-only, in the user's own folder) and opens the browser on it. The page is
/// deleted after 60 s, used or not.
/// <code>
/// siaara-viewer [--no-browser] [--print-url] [--print-launch-file] [--data-dir DIR] [--no-wait]
/// </code>
/// Exit codes: 0 opened; 1 failed; 5 the agent is not running; 6 not allowed (not in a SIAARA group); 7 the data is
/// locked; 64 usage.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        bool noBrowser = false, printUrl = false, printFile = false, noWait = false;
        string? dataDir = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--no-browser": noBrowser = true; break;
                case "--print-url": printUrl = true; break;
                case "--print-launch-file": printFile = true; break;
                case "--no-wait": noWait = true; break;
                case "--data-dir" when i + 1 < args.Length: dataDir = args[++i]; break;
                case "-h" or "--help":
                    await Console.Out.WriteLineAsync("siaara-viewer [--no-browser] [--print-url] [--print-launch-file] [--data-dir DIR] [--no-wait]\n"
                        + "Opens a SIAARA Viewer window for you. The SIAARA agent (the background service) must be running.").ConfigureAwait(false);
                    return 0;
                default:
                    await Console.Error.WriteLineAsync("unknown argument: " + args[i]).ConfigureAwait(false);
                    return 64;
            }
        }
        AppPaths mine = dataDir is null ? AppPaths.ForCurrentUser() : new AppPaths(dataDir);
        LaunchResult r = await LaunchAsync(mine, [AgentProtocol.EndpointFor(AgentMode.User, mine), AgentProtocol.EndpointFor(AgentMode.Service, AppPaths.ForMachine())],
            TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (r.Code != 0)
        {
            await Console.Error.WriteLineAsync(r.Message).ConfigureAwait(false);
            return r.Code;
        }
        using var pages = new LaunchPages(mine.LaunchFolder);
        pages.Sweep(); // pages an earlier launcher left (older than 60 s)
        if (printUrl)
        {
            // Asked for: the address with its single-use secret goes to standard output (60 s, once).
            await Console.Out.WriteLineAsync(r.Endpoint!.AbsoluteUri + "?k=" + r.Secret).ConfigureAwait(false);
        }
        string page = pages.Write(r.Endpoint!, r.Secret!);
        if (printFile)
        {
            await Console.Out.WriteLineAsync(page).ConfigureAwait(false);
        }
        if (!noBrowser && !BrowserLauncher.Open(page))
        {
            await Console.Error.WriteLineAsync("No browser could be started. Open this file in a browser on this computer within 60 seconds: " + page).ConfigureAwait(false);
        }
        await OfferImportAsync(mine, AgentProtocol.EndpointFor(AgentMode.Service, AppPaths.ForMachine())).ConfigureAwait(false);
        if (!noWait)
        {
            // B16: the page (it holds the secret) goes after 60 s whether or not it was used; the agent refuses it then anyway.
            await Task.Delay(LaunchPages.Lifetime).ConfigureAwait(false);
            pages.Delete(r.Secret!);
        }
        return 0;
    }

    /// <summary>
    /// B27: when this user's data folder still holds data from an earlier version that the agent has not imported, says
    /// so and how to import it (an admin's yes, D10). Nothing is imported or changed here.
    /// </summary>
    internal static async Task OfferImportAsync(AppPaths mine, string serviceEndpoint)
    {
        Core.Migration.LegacyData old = Core.Migration.LegacyData.Find(mine.BaseFolder);
        if (!old.Any)
        {
            return;
        }
        try
        {
            AgentIpcClient c = await AgentIpcClient.ConnectAsync(serviceEndpoint, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await using (c.ConfigureAwait(false))
            {
                JsonObject? r = await c.SendAsync(new JsonObject { ["type"] = "import.status", ["folderRef"] = Core.Migration.LegacyData.FolderRef(mine.BaseFolder) }).ConfigureAwait(false);
                if (r?["imported"]?.GetValue<bool>() == true)
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return; // no service: nothing to import into
        }
        await Console.Out.WriteLineAsync("Your images and settings from an earlier SIAARA version are still in " + mine.BaseFolder
            + ". To bring them into SIAARA, a SIAARA admin signed in as you runs: siaara-agent import (it only copies; nothing there is changed).").ConfigureAwait(false);
    }

    /// <summary>What the agent answered.</summary>
    /// <param name="Code">0, or an exit code.</param>
    /// <param name="Message">Plain words for the user when it failed.</param>
    /// <param name="Endpoint">The launch address.</param>
    /// <param name="Secret">The single-use secret.</param>
    internal sealed record LaunchResult(int Code, string Message, Uri? Endpoint = null, string? Secret = null);

    /// <summary>Asks the first agent that answers for a launch token (tests call this directly).</summary>
    /// <param name="paths">The user's folders.</param>
    /// <param name="endpoints">Agents to try, in order.</param>
    /// <param name="timeout">Connect timeout per agent.</param>
    /// <returns>The answer.</returns>
    internal static async Task<LaunchResult> LaunchAsync(AppPaths paths, IReadOnlyList<string> endpoints, TimeSpan timeout)
    {
        _ = paths;
        bool denied = false;
        foreach (string e in endpoints.Distinct(StringComparer.Ordinal))
        {
            AgentIpcClient c;
            try
            {
                c = await AgentIpcClient.ConnectAsync(e, timeout).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                denied = true;
                continue;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                continue;
            }
            await using (c.ConfigureAwait(false))
            {
                JsonObject? r = await c.SendAsync(new JsonObject { ["type"] = "launch" }).ConfigureAwait(false);
                if (r is null)
                {
                    return new LaunchResult(1, "The SIAARA agent closed the connection without an answer.");
                }
                if (r["ok"]?.GetValue<bool>() == true)
                {
                    return new LaunchResult(0, "", new Uri(r["endpoint"]!.GetValue<string>()), r["secret"]!.GetValue<string>());
                }
                string message = r["message"]?.GetValue<string>() ?? "The SIAARA agent refused.";
                return r["error"]?.GetValue<string>() switch
                {
                    "forbidden" => new LaunchResult(6, message),
                    "data-locked" => new LaunchResult(7, message),
                    _ => new LaunchResult(1, message),
                };
            }
        }
        if (denied)
        {
            return new LaunchResult(6, AgentIpcClient.NotAllowedMessage);
        }
        return new LaunchResult(5, "The SIAARA agent is not running, so no window can be opened. Ask an administrator to start it"
            + (OperatingSystem.IsWindows() ? " (sc start SiaaraAgent)."
                : OperatingSystem.IsMacOS() ? " (sudo launchctl kickstart -k system/in.sthraas.siaara.agent)."
                : " (sudo systemctl start siaara-agent)."));
    }
}
