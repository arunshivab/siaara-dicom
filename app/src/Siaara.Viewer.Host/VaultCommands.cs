// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using Siaara.Viewer.Core.Audit;
using Siaara.Viewer.Core.Crypto;
using Siaara.Viewer.Core.Crypto.PezhVault;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Host;

/// <summary>
/// The Pezh-Vault commands (Q59): <c>vault-check</c> (talks to a vault and reports each step; writes nothing),
/// <c>key-store pezh-vault</c> (moves an install's KEK under a vault root) and <c>key-store os</c> (moves it back).
/// </summary>
internal static class VaultCommands
{
    /// <summary>
    /// Checks a vault from an onboarding file: sign-in with the protected channel, a data key, unwrap, rewrap, unwrap of
    /// the rewrapped text, and a refused wrong context. Nothing is written; every key is cleared.
    /// </summary>
    public static async Task<int> CheckAsync(string envFile, TextWriter output)
    {
        PezhVaultSettings s;
        string pem;
        try
        {
            s = PezhVaultSettings.FromEnvFile(envFile, out pem);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or FormatException)
        {
            await output.WriteLineAsync("Cannot read " + envFile + ": " + e.Message).ConfigureAwait(false);
            return 64;
        }
        await output.WriteLineAsync("Vault " + s.Url + ", instance " + s.Instance + ", app " + s.App + " (kid " + s.Kid + "), key " + s.KeyName).ConfigureAwait(false);
        using var app = ECDsa.Create();
        app.ImportFromPem(pem);
        using var c = new PezhVaultClient(s, app);
        byte[] context = System.Text.Encoding.UTF8.GetBytes("siaara/vault-check/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
        int failed = 0;

        async Task<T?> Step<T>(string name, Func<Task<T>> run, Func<T, string?> check)
        {
            try
            {
                T r = await run().ConfigureAwait(false);
                string? problem = check(r);
                await output.WriteLineAsync((problem is null ? "PASS  " : "FAIL  ") + name + (problem is null ? "" : ": " + problem)).ConfigureAwait(false);
                failed += problem is null ? 0 : 1;
                return r;
            }
            catch (Exception e) when (e is PezhVaultUnavailableException or PezhVaultRefusedException)
            {
                failed++;
                await output.WriteLineAsync("FAIL  " + name + ": " + e.Message).ConfigureAwait(false);
                return default;
            }
        }

        PezhVaultDataKey? dk = await Step("sign-in (protected channel) and data-key", () => c.DataKeyAsync(context),
            r => r.Plaintext.Length == 32 && r.Wrapped.Length > 0 ? null : "unexpected answer").ConfigureAwait(false);
        if (dk is null)
        {
            return 1;
        }
        try
        {
            byte[]? k1 = await Step("unwrap gives the same key", () => c.UnwrapAsync(dk.Wrapped, context),
                r => r.AsSpan().SequenceEqual(dk.Plaintext) ? null : "a different key").ConfigureAwait(false);
            if (k1 is not null)
            {
                CryptographicOperations.ZeroMemory(k1);
            }
            string? re = await Step("rewrap gives a new wrapped text", () => c.RewrapAsync(dk.Wrapped, context),
                r => r.Length > 0 ? null : "empty").ConfigureAwait(false);
            if (re is not null)
            {
                byte[]? k2 = await Step("unwrap of the rewrapped text gives the same key", () => c.UnwrapAsync(re, context),
                    r => r.AsSpan().SequenceEqual(dk.Plaintext) ? null : "a different key").ConfigureAwait(false);
                if (k2 is not null)
                {
                    CryptographicOperations.ZeroMemory(k2);
                }
            }
            try
            {
                byte[] wrong = await c.UnwrapAsync(dk.Wrapped, "siaara/vault-check/other"u8.ToArray()).ConfigureAwait(false);
                CryptographicOperations.ZeroMemory(wrong);
                failed++;
                await output.WriteLineAsync("FAIL  a wrong context is refused: the vault unwrapped it").ConfigureAwait(false);
            }
            catch (PezhVaultRefusedException e) when (e.Code == "BAD_REQUEST")
            {
                await output.WriteLineAsync("PASS  a wrong context is refused (BAD_REQUEST)").ConfigureAwait(false);
            }
            catch (Exception e) when (e is PezhVaultRefusedException or PezhVaultUnavailableException)
            {
                failed++;
                await output.WriteLineAsync("FAIL  a wrong context is refused: " + e.Message).ConfigureAwait(false);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dk.Plaintext);
        }
        await output.WriteLineAsync(failed == 0 ? "Vault check passed." : failed + " step(s) failed.").ConfigureAwait(false);
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Moves the KEK under a Pezh-Vault root (agent stopped). The OS key store that wrapped it keeps the app's signing key.</summary>
    public static async Task<int> ToVaultAsync(AppPaths paths, string envFile, TextWriter output)
    {
        using KeyRing? ring = Open(paths, out string? why);
        if (ring is null)
        {
            await output.WriteLineAsync(why).ConfigureAwait(false);
            return why!.StartsWith("SIAARA is not set up", StringComparison.Ordinal) ? 3 : 7;
        }
        if (ring.RootKeyId.StartsWith(PezhVaultProvider.KeyIdPrefix, StringComparison.Ordinal))
        {
            await output.WriteLineAsync("The key is already under a Pezh-Vault (" + ring.RootKeyId + ").").ConfigureAwait(false);
            return 1;
        }
        IKeyProvider? osStore = RootKeyProviders.FromKeyId(ring.RootKeyId, paths.KeyFolder);
        if (osStore is null)
        {
            await output.WriteLineAsync("The current key store (" + ring.RootKeyId + ") cannot be opened here.").ConfigureAwait(false);
            return 7;
        }
        PezhVaultSettings s = PezhVaultSettings.FromEnvFile(envFile, out string pem);
        PezhVaultProvider vault;
        try
        {
#pragma warning disable CA2000 // disposed by the using block below
            vault = PezhVaultProvider.Create(paths.KeyFolder, s, pem, osStore);
#pragma warning restore CA2000
        }
        catch (KeyLockedException e)
        {
            await output.WriteLineAsync("The vault cannot be used: " + e.Message).ConfigureAwait(false);
            return 7;
        }
        using (vault)
        {
            string from = ring.RootKeyId;
            ring.ChangeRoot(vault);
            Audit(paths, ring, from, vault.KeyId, vault.Describe);
            await output.WriteLineAsync("The key-encryption key is now under the Pezh-Vault " + vault.Describe
                + ". The recovery key still opens the data. The agent needs the vault at each start.").ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>Moves the KEK back from a Pezh-Vault root to the OS key store that keeps the app's signing key.</summary>
    public static async Task<int> ToOsAsync(AppPaths paths, TextWriter output)
    {
        using KeyRing? ring = Open(paths, out string? why);
        if (ring is null)
        {
            await output.WriteLineAsync(why).ConfigureAwait(false);
            return why!.StartsWith("SIAARA is not set up", StringComparison.Ordinal) ? 3 : 7;
        }
        if (!ring.RootKeyId.StartsWith(PezhVaultProvider.KeyIdPrefix, StringComparison.Ordinal))
        {
            await output.WriteLineAsync("The key is not under a Pezh-Vault (" + ring.RootKeyId + ").").ConfigureAwait(false);
            return 1;
        }
        IKeyProvider? osStore = RootKeyProviders.FromKeyId(ring.RootKeyId[PezhVaultProvider.KeyIdPrefix.Length..], paths.KeyFolder);
        if (osStore is null)
        {
            await output.WriteLineAsync("The OS key store cannot be opened here.").ConfigureAwait(false);
            return 7;
        }
        string from = ring.RootKeyId;
        ring.ChangeRoot(osStore);
        Audit(paths, ring, from, osStore.KeyId, "OS key store");
        await output.WriteLineAsync("The key-encryption key is now under the OS key store (" + osStore.KeyId + "). The vault files are kept in "
            + paths.KeyFolder + " and can be deleted.").ConfigureAwait(false);
        return 0;
    }

    private static KeyRing? Open(AppPaths paths, out string? why)
    {
        why = null;
        KeyRing ring;
        try
        {
#pragma warning disable CA2000 // returned to the caller, or disposed below when locked
            ring = KeySetup.Open(paths);
#pragma warning restore CA2000
        }
        catch (FileNotFoundException)
        {
            why = "SIAARA is not set up in " + paths.BaseFolder + ".";
            return null;
        }
        if (!ring.IsAvailable)
        {
            why = "The data is locked: " + ring.LockedReason + ".";
            ring.Dispose();
            return null;
        }
        return ring;
    }

    private static void Audit(AppPaths paths, KeyRing ring, string from, string to, string what)
    {
        var files = new ProtectedFiles(ring);
        using var log = new AuditLog(paths.AuditFile, AuditKeys.UnderKeyRing(files), files);
        log.Append("key.store-changed", AuditOutcome.Success, new Dictionary<string, string> { ["from"] = from, ["to"] = to, ["store"] = what });
    }
}
