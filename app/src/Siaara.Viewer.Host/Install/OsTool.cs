// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Diagnostics;

namespace Siaara.Viewer.Host.Install;

/// <summary>An install step failed; the message says which and why in plain words.</summary>
internal sealed class InstallException : Exception
{
    public InstallException()
    {
    }

    public InstallException(string message) : base(message)
    {
    }

    public InstallException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// Runs the OS's own tools at install (M3 Step 1, section 5: net / netsh / sc, useradd / groupadd / systemctl /
/// firewall-cmd / ufw / systemd-creds, dscl / dseditgroup / launchctl / socketfilterfw). Arguments go as a list, never
/// through a shell; output is kept for the error message.
/// </summary>
internal static class OsTool
{
    /// <summary>Runs a tool and waits (2 minutes at most).</summary>
    /// <param name="file">The program.</param>
    /// <param name="args">Its arguments.</param>
    /// <param name="stdin">Bytes for its standard input, or null.</param>
    /// <returns>Exit code and the combined output.</returns>
    public static (int Code, string Output) Run(string file, IReadOnlyList<string> args, byte[]? stdin = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }
        try
        {
            using Process p = Process.Start(psi) ?? throw new InstallException(file + " could not be started.");
            if (stdin is not null)
            {
                p.StandardInput.BaseStream.Write(stdin);
                p.StandardInput.Close();
            }
            Task<string> o = p.StandardOutput.ReadToEndAsync();
            Task<string> e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120_000))
            {
                p.Kill(entireProcessTree: true);
                return (-1, file + " did not finish within 2 minutes");
            }
            return (p.ExitCode, (o.GetAwaiter().GetResult() + e.GetAwaiter().GetResult()).Trim());
        }
        catch (System.ComponentModel.Win32Exception x)
        {
            return (-1, file + " was not found (" + x.Message + ")");
        }
    }

    /// <summary>Runs a tool that must succeed.</summary>
    /// <param name="what">The step in plain words.</param>
    /// <param name="file">The program.</param>
    /// <param name="args">Its arguments.</param>
    /// <param name="stdin">Standard input, or null.</param>
    /// <returns>The output.</returns>
    public static string Must(string what, string file, IReadOnlyList<string> args, byte[]? stdin = null)
    {
        (int code, string output) = Run(file, args, stdin);
        if (code != 0)
        {
            throw new InstallException(what + " failed (" + Path.GetFileName(file) + " exit " + code + "): " + output);
        }
        return output;
    }

    /// <summary>True when a program exists at this path, or on PATH for a bare name.</summary>
    /// <param name="file">Path or name.</param>
    /// <returns>True when found.</returns>
    public static bool Exists(string file)
    {
        if (Path.IsPathRooted(file))
        {
            return File.Exists(file);
        }
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, file)) || File.Exists(Path.Combine(dir, file + ".exe")))
            {
                return true;
            }
        }
        return false;
    }
}
