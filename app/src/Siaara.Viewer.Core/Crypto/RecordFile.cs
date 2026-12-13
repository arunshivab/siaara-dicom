// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>How a record file ended when it was read.</summary>
public enum RecordFileEnd
{
    /// <summary>A closing record ends the file (rotated or closed cleanly).</summary>
    Closed,

    /// <summary>No closing record: the file is still being written (or the writer stopped without closing it).</summary>
    Open,

    /// <summary>The last record is incomplete (the writer stopped mid-record); every complete record before it was read.</summary>
    IncompleteLastRecord,

    /// <summary>A record failed authentication, is out of sequence, or follows the closing record; reading stopped there.</summary>
    Damaged,
}

/// <summary>What was read from a record file.</summary>
/// <param name="Lines">The plain lines, in order, up to the first problem.</param>
/// <param name="End">How the file ended.</param>
/// <param name="Problem">The problem in plain words, or null.</param>
/// <param name="GoodBytes">Bytes of the file up to the end of the last good record (where a problem starts).</param>
/// <param name="Summary">The text of the closing record, or null.</param>
public sealed record RecordFileContent(IReadOnlyList<string> Lines, RecordFileEnd End, string? Problem, long GoodBytes = 0, string? Summary = null);

/// <summary>
/// The append-only layout of the envelope format (M3 Step 1, A3): after the header, records of
/// <c>length (4) | type (1) | sequence (8) | nonce (12) | tag (16) | ciphertext</c>, where the length counts every
/// byte after itself. Type 1 is a line, type 2 the closing record written at rotation. The associated data of each
/// record is the file id, kind, logical name, sequence number and type, so records cannot be reordered, dropped from
/// the middle, moved between files or turned into a closing record. One writer per file; the data key stays in
/// memory while it is open and is zeroed on dispose.
/// </summary>
public sealed class RecordWriter : IDisposable
{
    private const byte LineType = 1;
    private const byte CloseType = 2;
    private const int PrefixBytes = 4 + 1 + 8;
    private const int MaxRecordBytes = 1 << 20;

    private readonly string _kind;
    private readonly string _name;
    private readonly byte[] _fileId;
    private readonly FileStream _stream;
    private byte[]? _dek;
    private ulong _next;

    private RecordWriter(FileStream stream, string kind, string name, byte[] fileId, byte[] dek, ulong next)
    {
        _stream = stream;
        _kind = kind;
        _name = name;
        _fileId = fileId;
        _dek = dek;
        _next = next;
    }

    /// <summary>The file being written.</summary>
    public string FilePath => _stream.Name;

    /// <summary>Current size of the file in bytes.</summary>
    public long Length => _stream.Length;

    /// <summary>Number of line records written so far (the next sequence number).</summary>
    public ulong Count => _next;

    /// <summary>True when the file was started while the ring was locked (its data key is only wrapped to the write-only key).</summary>
    public bool WriteOnly { get; private init; }

    /// <summary>Creates a new record file (fails when the file exists). Works while the ring is locked (write-only).</summary>
    /// <param name="ring">The key ring.</param>
    /// <param name="path">The file to create (owner-only).</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <returns>The writer.</returns>
    public static RecordWriter Create(KeyRing ring, string path, string kind, string name)
    {
        ArgumentNullException.ThrowIfNull(ring);
        byte[] dek = KeyWrap.NewKey();
        try
        {
            EnvelopeHeader h = Envelope.NewHeader(ring, EnvelopeLayout.Records, kind, name, dek);
            string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
            Platform.OwnerOnly.CreateDirectory(dir);
            FileStream fs = Platform.OwnerOnly.CreateNew(path, FileShare.Read); // readers may check the file while it is written
            byte[] head = h.ToBytes();
            fs.Write(head);
            fs.Flush(flushToDisk: true);
            return new RecordWriter(fs, kind, name, h.FileId.ToArray(), dek, 0) { WriteOnly = h.WriteOnlyOnly };
        }
        catch
        {
            CryptographicOperations.ZeroMemory(dek);
            throw;
        }
    }

    /// <summary>
    /// Opens an existing record file to append to it. Needs the ring open; fails (and the caller starts a new file) when
    /// the file is closed, damaged or ends with an incomplete record, so nothing is written after a problem.
    /// </summary>
    /// <param name="ring">The key ring (open).</param>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <returns>The writer, positioned at the end.</returns>
    /// <exception cref="InvalidDataException">The file cannot be appended to (closed, damaged, incomplete last record).</exception>
    public static RecordWriter Append(KeyRing ring, string path, string kind, string name)
    {
        ArgumentNullException.ThrowIfNull(ring);
        byte[] data = RecordReader.ReadShared(path);
        EnvelopeHeader h = EnvelopeHeader.Parse(data);
        if (h.Layout != EnvelopeLayout.Records)
        {
            throw new InvalidDataException("Not a record file.");
        }
        byte[] dek = Envelope.UnwrapDek(ring, h, kind, name);
        RecordFileContent content = RecordReader.ReadBody(dek, h, kind, name, data);
        if (content.End != RecordFileEnd.Open)
        {
            CryptographicOperations.ZeroMemory(dek);
            throw new InvalidDataException("The record file cannot be appended to: " + (content.Problem ?? "it is closed") + ".");
        }
        var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
        fs.Seek(0, SeekOrigin.End);
        return new RecordWriter(fs, kind, name, h.FileId.ToArray(), dek, (ulong)content.Lines.Count) { WriteOnly = h.WriteOnlyOnly };
    }

    /// <summary>Appends one line and flushes it to disk.</summary>
    /// <param name="line">The line (no end-of-line needed).</param>
    public void WriteLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        Write(LineType, Encoding.UTF8.GetBytes(line));
    }

    /// <summary>Writes the closing record (at rotation) and closes the file; nothing can be appended after it.</summary>
    /// <param name="summary">A short plain summary kept in the closing record (for example the last hash of the audit chain).</param>
    public void Close(string summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        Write(CloseType, Encoding.UTF8.GetBytes(summary));
        Dispose();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_dek is not null)
        {
            CryptographicOperations.ZeroMemory(_dek);
            _dek = null;
        }
        _stream.Dispose();
    }

    private void Write(byte type, byte[] plain)
    {
        byte[] dek = _dek ?? throw new ObjectDisposedException(nameof(RecordWriter));
        if (plain.Length > MaxRecordBytes)
        {
            throw new ArgumentException("A record is at most 1 MiB.", nameof(plain));
        }
        int rest = 1 + 8 + KeyWrap.NonceBytes + KeyWrap.TagBytes + plain.Length;
        byte[] rec = new byte[4 + rest];
        BinaryPrimitives.WriteInt32BigEndian(rec, rest);
        rec[4] = type;
        BinaryPrimitives.WriteUInt64BigEndian(rec.AsSpan(5, 8), _next);
        RandomNumberGenerator.Fill(rec.AsSpan(PrefixBytes, KeyWrap.NonceBytes));
        using (var aes = new AesGcm(dek, KeyWrap.TagBytes))
        {
            aes.Encrypt(rec.AsSpan(PrefixBytes, KeyWrap.NonceBytes), plain, rec.AsSpan(PrefixBytes + KeyWrap.NonceBytes + KeyWrap.TagBytes),
                rec.AsSpan(PrefixBytes + KeyWrap.NonceBytes, KeyWrap.TagBytes), Envelope.RecordAd(_fileId, _kind, _name, _next, type));
        }
        CryptographicOperations.ZeroMemory(plain);
        _stream.Write(rec);
        _stream.Flush(flushToDisk: true);
        _next++;
    }

    internal static int Prefix => PrefixBytes;

    internal static byte Line => LineType;

    internal static byte Closing => CloseType;
}

/// <summary>Reads record files (M3 Step 1, A3, B25): a problem is reported with the lines read before it, never repaired.</summary>
public static class RecordReader
{
    /// <summary>Reads a record file.</summary>
    /// <param name="ring">The key ring (open).</param>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <returns>The lines and how the file ended.</returns>
    /// <exception cref="KeyLockedException">The ring is locked.</exception>
    /// <exception cref="CryptographicException">The header is damaged or the data key does not open (another file or install).</exception>
    public static RecordFileContent Read(KeyRing ring, string path, string kind, string name)
    {
        ArgumentNullException.ThrowIfNull(ring);
        byte[] data = ReadShared(path);
        EnvelopeHeader h = EnvelopeHeader.Parse(data);
        if (h.Layout != EnvelopeLayout.Records)
        {
            throw new CryptographicException("Not a record file.");
        }
        byte[] dek = Envelope.UnwrapDek(ring, h, kind, name);
        try
        {
            return ReadBody(dek, h, kind, name, data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>The text of the closing record, or null when the file has none (read through <see cref="Read"/> first).</summary>
    /// <param name="ring">The key ring (open).</param>
    /// <param name="path">The file.</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <returns>The closing summary or null.</returns>
    public static string? ClosingSummary(KeyRing ring, string path, string kind, string name)
    {
        ArgumentNullException.ThrowIfNull(ring);
        byte[] data = ReadShared(path);
        EnvelopeHeader h = EnvelopeHeader.Parse(data);
        byte[] dek = Envelope.UnwrapDek(ring, h, kind, name);
        try
        {
            string? summary = null;
            Walk(dek, h, kind, name, data, (type, text) =>
            {
                if (type == RecordWriter.Closing)
                {
                    summary = text;
                }
            });
            return summary;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>Reads a whole file while another handle may be writing it (the current audit or log file).</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its bytes.</returns>
    public static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }

    internal static RecordFileContent ReadBody(byte[] dek, EnvelopeHeader h, string kind, string name, byte[] data)
    {
        var lines = new List<string>();
        string? summary = null;
        (RecordFileEnd end, string? problem, long good) = Walk(dek, h, kind, name, data, (type, text) =>
        {
            if (type == RecordWriter.Line)
            {
                lines.Add(text);
            }
            else
            {
                summary = text;
            }
        });
        return new RecordFileContent(lines, end, problem, good, summary);
    }

    private static (RecordFileEnd End, string? Problem, long GoodBytes) Walk(byte[] dek, EnvelopeHeader h, string kind, string name, byte[] data, Action<byte, string> onRecord)
    {
        using var aes = new AesGcm(dek, KeyWrap.TagBytes);
        int at = h.Length;
        ulong seq = 0;
        bool closed = false;
        while (at < data.Length)
        {
            if (closed)
            {
                return (RecordFileEnd.Damaged, "data after the closing record (record " + seq + ")", at);
            }
            if (data.Length - at < 4)
            {
                return (RecordFileEnd.IncompleteLastRecord, "the last record is incomplete (record " + seq + ")", at);
            }
            int rest = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at, 4));
            if (rest < 1 + 8 + KeyWrap.NonceBytes + KeyWrap.TagBytes || rest > (1 << 20) + 64)
            {
                return (RecordFileEnd.Damaged, "record " + seq + " has an impossible length", at);
            }
            if (data.Length - at - 4 < rest)
            {
                return (RecordFileEnd.IncompleteLastRecord, "the last record is incomplete (record " + seq + ")", at);
            }
            byte type = data[at + 4];
            ulong got = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 5, 8));
            if (got != seq || type is not (1 or 2))
            {
                return (RecordFileEnd.Damaged, "record " + seq + " is out of sequence or of an unknown type", at);
            }
            int p = at + RecordWriter.Prefix;
            int ctLen = rest - 1 - 8 - KeyWrap.NonceBytes - KeyWrap.TagBytes;
            byte[] plain = new byte[ctLen];
            try
            {
                aes.Decrypt(data.AsSpan(p, KeyWrap.NonceBytes), data.AsSpan(p + KeyWrap.NonceBytes + KeyWrap.TagBytes, ctLen),
                    data.AsSpan(p + KeyWrap.NonceBytes, KeyWrap.TagBytes), plain, Envelope.RecordAd(h.FileId.Span, kind, name, seq, type));
            }
            catch (AuthenticationTagMismatchException)
            {
                return (RecordFileEnd.Damaged, "record " + seq + " failed its authentication check", at);
            }
            onRecord(type, Encoding.UTF8.GetString(plain));
            CryptographicOperations.ZeroMemory(plain);
            closed = type == RecordWriter.Closing;
            if (!closed)
            {
                seq++;
            }
            at += 4 + rest;
        }
        return closed ? (RecordFileEnd.Closed, null, at) : (RecordFileEnd.Open, null, at);
    }
}
