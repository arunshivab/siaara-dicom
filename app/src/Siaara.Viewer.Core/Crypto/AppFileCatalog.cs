// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>An encrypted file of the app and what it is bound to.</summary>
/// <param name="Path">Where it is.</param>
/// <param name="Kind">File kind.</param>
/// <param name="Name">Logical name.</param>
public sealed record AppFile(string Path, string Kind, string Name);

/// <summary>Every encrypted file the app keeps in a data folder, with its kind and logical name (rotation, migration checks).</summary>
public static class AppFileCatalog
{
    /// <summary>The app's encrypted files in a data folder (damaged files kept aside are left out: they do not open).</summary>
    /// <param name="paths">The data folders.</param>
    /// <returns>The files.</returns>
    public static IReadOnlyList<AppFile> Enumerate(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = new List<AppFile>();
        void Add(string path, string kind, string name)
        {
            if (File.Exists(path) && !System.IO.Path.GetFileName(path).Contains(".damaged-", StringComparison.Ordinal))
            {
                list.Add(new AppFile(path, kind, name));
            }
        }
        foreach (string f in Glob(paths.BaseFolder, "settings.enc*", SearchOption.TopDirectoryOnly))
        {
            Add(f, SettingsStore.Kind, "settings");
        }
        foreach (string f in Glob(paths.SecretsFolder, "*.enc", SearchOption.TopDirectoryOnly))
        {
            Add(f, "secret", System.IO.Path.GetFileNameWithoutExtension(f));
        }
        if (Directory.Exists(paths.AnnotationFolder))
        {
            foreach (string f in Directory.GetFiles(paths.AnnotationFolder, "*.enc", SearchOption.AllDirectories))
            {
                string rel = System.IO.Path.GetRelativePath(paths.AnnotationFolder, f).Replace('\\', '/');
                Add(f, "annotation", rel[..^4]);
            }
        }
        string audit = System.IO.Path.GetDirectoryName(paths.AuditFile)!;
        Add(Audit.AuditKeys.RingKeyFile(audit), "audit-key", "audit-key");
        Add(Audit.AuditLog.AnchorPath(paths.AuditFile), "audit-anchor", "audit-anchor");
        foreach (string f in Glob(audit, "audit*.rec*", SearchOption.TopDirectoryOnly))
        {
            string n = System.IO.Path.GetFileName(f);
            Add(f, "audit", n.StartsWith("audit.locked-", StringComparison.Ordinal) ? "audit-locked" : "audit");
        }
        foreach (string f in Glob(paths.LogFolder, "siaara-*.rec", SearchOption.TopDirectoryOnly))
        {
            Add(f, Logging.AppLog.Kind, Logging.AppLog.Kind);
        }
        if (Directory.Exists(paths.UsersFolder))
        {
            foreach (string u in Directory.GetDirectories(paths.UsersFolder))
            {
                foreach (string f in Glob(u, "settings.enc*", SearchOption.TopDirectoryOnly))
                {
                    Add(f, SettingsStore.Kind, "user:" + System.IO.Path.GetFileName(u));
                }
            }
        }
        return list;
    }

    private static string[] Glob(string folder, string pattern, SearchOption option) =>
        Directory.Exists(folder) ? Directory.GetFiles(folder, pattern, option) : [];
}

/// <summary>What a key rotation did.</summary>
/// <param name="Files">Files looked at.</param>
/// <param name="Rewrapped">Files whose data key was re-wrapped.</param>
/// <param name="Failed">Files that could not be re-wrapped (path and reason); the earlier KEK is kept until they are dealt with.</param>
/// <param name="Finished">True when every file is under the new KEK and the earlier KEK was destroyed.</param>
public sealed record RotationResult(int Files, int Rewrapped, IReadOnlyList<(string Path, string Problem)> Failed, bool Finished);

/// <summary>
/// Key rotation (M3 Step 1, B24): a new KEK version; every file's data key is re-wrapped under it (the content is not
/// re-encrypted); each file is checked; only when all are current is the earlier KEK destroyed. An interrupted
/// rotation continues where it stopped. Run with the agent stopped (the agent holds the KEK in memory).
/// </summary>
public static class KeyRotation
{
    /// <summary>Rotates the KEK of a data folder.</summary>
    /// <param name="paths">The data folders.</param>
    /// <param name="ring">The open key ring.</param>
    /// <param name="recovery">The recovery key (the new KEK is wrapped by it too, so the printed key stays valid).</param>
    /// <returns>What was done.</returns>
    public static RotationResult Run(AppPaths paths, KeyRing ring, RecoveryKey recovery)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(ring);
        if (!KeyRing.VerifyRecovery(paths.KeyRingFile, recovery))
        {
            throw new CryptographicException("That recovery key does not belong to this install.");
        }
        if (ring.PreviousVersions.Count == 0)
        {
            ring.BeginRotation(recovery);
        }
        var files = new ProtectedFiles(ring);
        IReadOnlyList<AppFile> all = AppFileCatalog.Enumerate(paths);
        int rewrapped = 0;
        var failed = new List<(string, string)>();
        foreach (AppFile f in all)
        {
            try
            {
                if (files.Rewrap(f.Path, f.Kind, f.Name))
                {
                    rewrapped++;
                }
                EnvelopeHeader h = EnvelopeHeader.Parse(File.ReadAllBytes(f.Path));
                if (h.WriteOnlyOnly || !ring.IsCurrent(h.KekWrapped.Span))
                {
                    failed.Add((f.Path, "not under the new key after re-wrapping"));
                }
            }
            catch (Exception e) when (e is CryptographicException or IOException or NotSupportedException)
            {
                failed.Add((f.Path, e.Message));
            }
        }
        if (failed.Count == 0)
        {
            ring.FinishRotation();
        }
        return new RotationResult(all.Count, rewrapped, failed, failed.Count == 0);
    }
}
