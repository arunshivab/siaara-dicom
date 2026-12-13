// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using Siaara.Viewer.Core.Logging;
using Siaara.Viewer.Core.Settings;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>A file of the app that failed its check (M3 Step 1, B25).</summary>
/// <param name="Path">Where it was.</param>
/// <param name="KeptAs">Where the damaged file was kept (never deleted, never repaired).</param>
/// <param name="Kind">File kind.</param>
/// <param name="Problem">The problem in plain words.</param>
/// <param name="RolledBackTo">The previous good copy used instead, or null (D9).</param>
public sealed record DamagedFile(string Path, string KeptAs, string Kind, string Problem, string? RolledBackTo);

/// <summary>Event data of <see cref="ProtectedFiles.Damaged"/>.</summary>
/// <param name="file">The damaged file.</param>
public sealed class DamagedFileEventArgs(DamagedFile file) : EventArgs
{
    /// <summary>The damaged file.</summary>
    public DamagedFile File { get; } = file;
}

/// <summary>
/// Every whole file the app keeps goes through here (M3 Step 1, B20, B25, B26, D9): written in the envelope format
/// under the key ring, read back into memory only. A file that fails its check is kept aside as
/// <c>&lt;name&gt;.damaged-&lt;UTC time&gt;</c>, reported (<see cref="Damaged"/>: log, audit line <c>file.damaged</c>, banner),
/// and never silently replaced; where previous good copies are kept (settings and nodes: one, D9) the newest good
/// one is used instead. No option turns this off (Arun's Q6).
/// </summary>
public sealed class ProtectedFiles
{
    private readonly Lock _gate = new();
    private readonly List<DamagedFile> _damaged = [];

    /// <summary>Uses a key ring.</summary>
    /// <param name="ring">The install's key ring (open or locked).</param>
    public ProtectedFiles(KeyRing ring)
    {
        Ring = ring ?? throw new ArgumentNullException(nameof(ring));
    }

    /// <summary>The key ring.</summary>
    public KeyRing Ring { get; }

    /// <summary>Raised for each damaged file found (the audit log and the banner subscribe).</summary>
    public event EventHandler<DamagedFileEventArgs>? Damaged;

    /// <summary>Damaged files found since start (for the banner, and for subscribers that came late).</summary>
    public IReadOnlyList<DamagedFile> DamagedFiles
    {
        get
        {
            lock (_gate)
            {
                return [.. _damaged];
            }
        }
    }

    /// <summary>The previous-copy file of a path (1 = newest).</summary>
    /// <param name="path">The file.</param>
    /// <param name="n">Which copy.</param>
    /// <returns>Its path.</returns>
    public static string PreviousPath(string path, int n) => path + ".prev" + n.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a whole file into memory. Missing: null. Damaged: kept aside, reported, and the newest good previous copy
    /// returned (or null when there is none).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind (part of the associated data).</param>
    /// <param name="name">Logical name (part of the associated data).</param>
    /// <param name="previousCopies">How many previous copies are kept for this kind (D9: 1 for settings and nodes).</param>
    /// <returns>The content, or null.</returns>
    /// <exception cref="KeyLockedException">The key ring is locked ("data locked").</exception>
    /// <exception cref="NotSupportedException">Written by a newer SIAARA version (B11: nothing is changed).</exception>
    public byte[]? Read(string path, string kind, string name, int previousCopies = 0)
    {
        string? problem = null, kept = null;
        if (File.Exists(path))
        {
            try
            {
                return Envelope.OpenWhole(Ring, kind, name, File.ReadAllBytes(path));
            }
            catch (CryptographicException e)
            {
                problem = e.Message;
                kept = KeepAside(path);
            }
        }
        byte[]? rolled = FirstGoodPrevious(path, kind, name, previousCopies, out string? from);
        if (problem is not null)
        {
            Report(new DamagedFile(path, kept!, kind, problem, from));
        }
        else if (from is not null)
        {
            // The file is gone but a previous copy is not: report it rather than use the copy quietly.
            Report(new DamagedFile(path, "", kind, "the file is missing", from));
        }
        return rolled;
    }

    /// <summary>
    /// Writes a whole file atomically (owner-only). With <paramref name="previousCopies"/> &gt; 0 the current file
    /// becomes the newest previous copy first (D9). Works while the ring is locked (write-only).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <param name="content">The content (the caller zeroes it when it held secrets).</param>
    /// <param name="previousCopies">How many previous copies to keep.</param>
    public void Write(string path, string kind, string name, ReadOnlySpan<byte> content, int previousCopies = 0)
    {
        byte[] file = Envelope.SealWhole(Ring, kind, name, content);
        lock (_gate)
        {
            if (previousCopies > 0 && File.Exists(path))
            {
                for (int n = previousCopies; n > 1; n--)
                {
                    if (File.Exists(PreviousPath(path, n - 1)))
                    {
                        File.Move(PreviousPath(path, n - 1), PreviousPath(path, n), overwrite: true);
                    }
                }
                File.Copy(path, PreviousPath(path, 1), overwrite: true);
            }
            AtomicFile.WriteAllBytes(path, file);
        }
    }

    /// <summary>Deletes a file and its previous copies.</summary>
    /// <param name="path">The file.</param>
    /// <param name="previousCopies">How many previous copies are kept.</param>
    public static void Delete(string path, int previousCopies = 0)
    {
        File.Delete(path);
        for (int n = 1; n <= previousCopies; n++)
        {
            File.Delete(PreviousPath(path, n));
        }
    }

    /// <summary>
    /// Re-wraps a file's data key under the current KEK version (rotation) or adds the KEK wrap to a file written while
    /// locked. The content is not re-encrypted. False when it was already current.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <returns>True when the file was re-wrapped.</returns>
    public bool Rewrap(string path, string kind, string name)
    {
        lock (_gate)
        {
            byte[]? next = Envelope.Rewrap(Ring, kind, name, File.ReadAllBytes(path));
            if (next is null)
            {
                return false;
            }
            AtomicFile.WriteAllBytes(path, next);
            return true;
        }
    }

    /// <summary>Records a damaged file found by another reader (record files) and raises <see cref="Damaged"/>.</summary>
    /// <param name="file">What was found.</param>
    public void Report(DamagedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (_gate)
        {
            _damaged.Add(file);
        }
        AppLog.Warn("files", "a " + file.Kind + " file failed its check and was kept aside (" + file.Problem + ")"
            + (file.RolledBackTo is null ? "" : "; the previous good copy is used"));
        Damaged?.Invoke(this, new DamagedFileEventArgs(file));
    }

    /// <summary>Moves a damaged file aside (its bytes unchanged) and returns where it went.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The new path.</returns>
    public static string KeepAside(string path)
    {
        string aside = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        File.Move(path, aside);
        return aside;
    }

    private byte[]? FirstGoodPrevious(string path, string kind, string name, int previousCopies, out string? from)
    {
        from = null;
        for (int n = 1; n <= previousCopies; n++)
        {
            string prev = PreviousPath(path, n);
            if (!File.Exists(prev))
            {
                continue;
            }
            try
            {
                byte[] content = Envelope.OpenWhole(Ring, kind, name, File.ReadAllBytes(prev));
                from = prev;
                return content;
            }
            catch (CryptographicException e)
            {
                Report(new DamagedFile(prev, KeepAside(prev), kind, e.Message, null));
            }
        }
        return null;
    }
}
