// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Siaara.Viewer.Core.Measure;

/// <summary>
/// Annotations per user, SOP Instance and frame: &lt;root&gt;/&lt;user&gt;/&lt;key&gt;/&lt;frame&gt;.enc, JSON encrypted in the
/// envelope format (M3 Step 1, B20) and written atomically and owner-only. &lt;key&gt; is the SHA-256 (hex) of the SOP
/// Instance UID, so no UID (for example "..") can name a folder outside the store; the logical name bound into each
/// file is its user, key and frame, so a file copied to another place does not open there. Plain files of earlier
/// versions (UID folders, .json) are not read here: the migration (B27, B28) re-writes them in this format. The
/// files hold geometry and the labels the user typed, never dataset values.
/// </summary>
public sealed class AnnotationStore
{
    private const string Kind = "annotation";
    private readonly string _root;
    private readonly Crypto.ProtectedFiles _files;

    /// <summary>Creates the store.</summary>
    /// <param name="root">Folder.</param>
    /// <param name="user">User name (made file-name safe).</param>
    /// <param name="files">Encrypted file access.</param>
    public AnnotationStore(string root, string user, Crypto.ProtectedFiles files)
    {
        _root = root;
        _files = files ?? throw new ArgumentNullException(nameof(files));
        string u = Safe(string.IsNullOrWhiteSpace(user) ? "user" : user);
        User = u.Trim('.').Length == 0 ? "user" : u;
    }

    /// <summary>User folder name.</summary>
    public string User { get; }

    private static string Safe(string s) => new([.. s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')]);

    /// <summary>Folder name of a SOP Instance: the SHA-256 (hex) of its UID.</summary>
    /// <param name="sop">SOP Instance UID.</param>
    /// <returns>64 hex digits.</returns>
    public static string FolderKey(string sop) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sop ?? "")));

    internal string PathOf(string sop, int frame) =>
        Path.Combine(_root, User, FolderKey(sop), frame.ToString(CultureInfo.InvariantCulture) + ".enc");

    internal string CalibrationPath(string sop) => Path.Combine(_root, User, FolderKey(sop), "calibration.enc");

    private string NameOf(string sop, string leaf) => User + "/" + FolderKey(sop) + "/" + leaf;

    /// <summary>
    /// Writes an earlier version's annotation file as it is (B28: its bytes, encrypted; nothing re-written) and reads it
    /// back: true when the stored plain content is the same bytes.
    /// </summary>
    /// <param name="key">The SOP folder key (<see cref="FolderKey"/>).</param>
    /// <param name="leaf">The frame number or "calibration".</param>
    /// <param name="json">The file's bytes.</param>
    /// <returns>Verified.</returns>
    public bool ImportFile(string key, string leaf, byte[] json)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(leaf);
        if (key is not { Length: 64 } || !key.All(char.IsAsciiHexDigitLower)
            || leaf != "calibration" && !(leaf.Length is > 0 and < 10 && leaf.All(char.IsAsciiDigit)))
        {
            throw new ArgumentException("Not an annotation file name: " + key + "/" + leaf);
        }
        string path = Path.Combine(_root, User, key, leaf + ".enc");
        string name = User + "/" + key + "/" + leaf;
        _files.Write(path, Kind, name, json);
        byte[]? back = _files.Read(path, Kind, name);
        return back is not null && back.AsSpan().SequenceEqual(json);
    }

    // Where earlier versions kept a SOP Instance's files, or null when that name could leave the user's folder (the migration reads them).
    internal string? LegacyFolder(string sop)
    {
        string name = Safe(sop ?? "");
        return name.Length == 0 || name.Trim('.').Length == 0 ? null : Path.Combine(_root, User, name);
    }

    /// <summary>Loads a frame's document (empty when none).</summary>
    /// <param name="sop">SOP Instance UID.</param>
    /// <param name="frame">Frame.</param>
    /// <returns>The document.</returns>
    public AnnotationDocument Load(string sop, int frame)
    {
        string f = frame.ToString(CultureInfo.InvariantCulture);
        AnnotationDocument doc = Read(PathOf(sop, frame), NameOf(sop, f)) ?? new AnnotationDocument { SopInstanceUid = sop, Frame = frame };
        doc.CalibrationMmPerPixel = Read(CalibrationPath(sop), NameOf(sop, "calibration"))?.CalibrationMmPerPixel;
        return doc;
    }

    private AnnotationDocument? Read(string path, string name)
    {
        byte[]? content = _files.Read(path, Kind, name);
        if (content is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(content, AnnotationJsonContext.Default.AnnotationDocument);
        }
        catch (JsonException)
        {
            // Authenticated but not an annotation document (written by a newer version): reported, not replaced.
            _files.Report(new Crypto.DamagedFile(path, path, Kind, "the content is not an annotation document", null));
            return null;
        }
    }

    /// <summary>Saves a frame's annotations.</summary>
    /// <param name="doc">Document.</param>
    public void Save(AnnotationDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var copy = new AnnotationDocument { SopInstanceUid = doc.SopInstanceUid, Frame = doc.Frame, Annotations = doc.Annotations };
        _files.Write(PathOf(doc.SopInstanceUid, doc.Frame), Kind, NameOf(doc.SopInstanceUid, doc.Frame.ToString(CultureInfo.InvariantCulture)),
            JsonSerializer.SerializeToUtf8Bytes(copy, AnnotationJsonContext.Default.AnnotationDocument));
    }

    /// <summary>Saves or clears an instance's manual calibration.</summary>
    /// <param name="sop">SOP Instance UID.</param>
    /// <param name="mmPerPixel">Scale or null.</param>
    public void SaveCalibration(string sop, double? mmPerPixel)
    {
        var doc = new AnnotationDocument { SopInstanceUid = sop, Frame = -1, CalibrationMmPerPixel = mmPerPixel };
        _files.Write(CalibrationPath(sop), Kind, NameOf(sop, "calibration"), JsonSerializer.SerializeToUtf8Bytes(doc, AnnotationJsonContext.Default.AnnotationDocument));
    }
}
