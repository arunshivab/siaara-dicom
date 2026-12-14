// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host;

/// <summary>
/// Creates the key ring of a new install and shows the recovery key once (M3 Step 1, B23, D7, D8). Set-up does not
/// finish until the check group is typed back; after three wrong answers, or with no terminal to ask in, nothing is
/// kept and nothing starts. The recovery key is never written anywhere by the app.
/// </summary>
internal static class FirstRunSetup
{
    /// <summary>Times the check group may be typed before set-up gives up.</summary>
    public const int Tries = 3;

    /// <summary>Makes sure the data folder has a key ring, creating it (with the admin's confirmation) when it has none.</summary>
    /// <param name="paths">The data folders.</param>
    /// <param name="root">The root provider for a new ring (D7: the OS key store).</param>
    /// <param name="input">Where the check group is read from.</param>
    /// <param name="output">Where the recovery key is shown.</param>
    /// <param name="interactive">False when nobody can answer (no terminal): set-up is refused.</param>
    /// <returns>True when a key ring exists now.</returns>
    public static async Task<bool> EnsureKeyRingAsync(AppPaths paths, IKeyProvider root, TextReader input, TextWriter output, bool interactive)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (KeyRing.Exists(paths.KeyRingFile))
        {
            return true;
        }
        if (!interactive)
        {
            await output.WriteLineAsync("SIAARA is not set up in " + paths.BaseFolder + " yet. Run it once in a terminal to set it up: "
                + "it shows the recovery key, which you must write down.").ConfigureAwait(false);
            return false;
        }
        KeyRing? ring = KeySetup.Create(paths, root, out RecoveryKey recovery);
        try
        {
            using RecoveryKey shown = recovery;
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync("SIAARA encrypts everything it keeps. The key is held by: " + root.KeyId + ".").ConfigureAwait(false);
            await output.WriteLineAsync("If that key is ever lost (TPM reset, new motherboard, moving to another computer),").ConfigureAwait(false);
            await output.WriteLineAsync("this RECOVERY KEY is the only way to open the data again. It is shown only now.").ConfigureAwait(false);
            await output.WriteLineAsync("Print it or write it down, and keep it somewhere safe, away from this computer:").ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync("    " + recovery.ToDisplayString()).ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            for (int i = 0; i < Tries; i++)
            {
                await output.WriteAsync("To confirm you have it, type the last group (5 characters): ").ConfigureAwait(false);
                string? typed = await input.ReadLineAsync().ConfigureAwait(false);
                if (typed is null)
                {
                    break;
                }
                if (recovery.CheckGroupMatches(typed))
                {
                    await output.WriteLineAsync("Confirmed. Set-up is complete.").ConfigureAwait(false);
                    return true;
                }
                await output.WriteLineAsync("That is not the last group of the recovery key.").ConfigureAwait(false);
            }
            KeySetup.Abandon(paths, ring);
            ring = null;
        }
        finally
        {
            ring?.Dispose();
        }
        await output.WriteLineAsync("Set-up was not finished: the recovery key was not confirmed. Nothing was kept; run SIAARA again to start over.").ConfigureAwait(false);
        return false;
    }
}
