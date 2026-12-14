// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>The two layouts of the envelope format.</summary>
public enum EnvelopeLayout
{
    /// <summary>Not a layout (never written).</summary>
    None = 0,

    /// <summary>One AES-256-GCM message (settings, nodes, annotations, secrets).</summary>
    Whole = 1,

    /// <summary>One AES-256-GCM record per line, closed by a final record (audit trail, app logs).</summary>
    Records = 2,
}

/// <summary>
/// The header of the envelope file format v1 (M3 Step 1, item A3). Layout, all integers big-endian:
/// <code>
/// magic "SIAENV\r\n" (8) | format version (1) = 1 | layout (1) | reserved (2) = 0 | file id (16)
/// | length (1) + KEK id, UTF-8 (empty when written while locked)
/// | length (2) + data key wrapped by the KEK (empty when written while locked)
/// | length (2) + data key wrapped to the write-only public key (always present)
/// </code>
/// then the body. The data key is bound to the file id, the file kind and the logical name (associated data), so a
/// wrapped key or a body moved to another file does not open. The wrapped keys are not part of the content's associated
/// data, so a re-wrap (rotation, write-only catch-up) replaces the header without re-encrypting the content.
/// </summary>
public sealed class EnvelopeHeader
{
    /// <summary>The format version this code writes and reads.</summary>
    public const byte FormatVersion = 1;

    /// <summary>The magic at the start of every envelope file.</summary>
    public static ReadOnlySpan<byte> Magic => "SIAENV\r\n"u8;

    private const int FixedBytes = 8 + 1 + 1 + 2 + 16;

    /// <summary>Layout of the body.</summary>
    public EnvelopeLayout Layout { get; init; }

    /// <summary>Random id of the file (fixed for its life, kept by a re-wrap).</summary>
    public ReadOnlyMemory<byte> FileId { get; init; }

    /// <summary>The KEK id the data key was wrapped by (empty when written while locked).</summary>
    public string KekId { get; init; } = "";

    /// <summary>The data key wrapped by the KEK (empty when written while locked).</summary>
    public ReadOnlyMemory<byte> KekWrapped { get; init; }

    /// <summary>The data key wrapped to the write-only public key.</summary>
    public ReadOnlyMemory<byte> WriteOnlyWrapped { get; init; }

    /// <summary>Number of bytes of the header as written.</summary>
    public int Length => FixedBytes + 1 + Encoding.UTF8.GetByteCount(KekId) + 2 + KekWrapped.Length + 2 + WriteOnlyWrapped.Length;

    /// <summary>True when the data key is only wrapped to the write-only key (written while locked; re-wrapped when the key is back).</summary>
    public bool WriteOnlyOnly => KekWrapped.Length == 0;

    /// <summary>Writes the header.</summary>
    /// <returns>The bytes.</returns>
    public byte[] ToBytes()
    {
        byte[] id = Encoding.UTF8.GetBytes(KekId);
        if (id.Length > 255 || FileId.Length != 16)
        {
            throw new InvalidOperationException("Envelope header fields out of range.");
        }
        byte[] b = new byte[Length];
        Magic.CopyTo(b);
        b[8] = FormatVersion;
        b[9] = (byte)Layout;
        FileId.Span.CopyTo(b.AsSpan(12));
        int at = FixedBytes;
        b[at++] = (byte)id.Length;
        id.CopyTo(b, at);
        at += id.Length;
        at = Put(b, at, KekWrapped);
        Put(b, at, WriteOnlyWrapped);
        return b;
    }

    /// <summary>True when the bytes start with the envelope magic (an encrypted file of this format).</summary>
    /// <param name="data">File bytes.</param>
    /// <returns>True for an envelope file.</returns>
    public static bool IsEnvelope(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(Magic);

    /// <summary>Reads a header.</summary>
    /// <param name="data">File bytes.</param>
    /// <returns>The header (its <see cref="Length"/> is where the body starts).</returns>
    /// <exception cref="CryptographicException">Not an envelope file or a damaged header.</exception>
    /// <exception cref="NotSupportedException">Written by a newer format version (nothing is changed).</exception>
    public static EnvelopeHeader Parse(ReadOnlySpan<byte> data)
    {
        if (!IsEnvelope(data) || data.Length < FixedBytes + 5)
        {
            throw new CryptographicException("Not an encrypted SIAARA file, or its header is damaged.");
        }
        if (data[8] > FormatVersion)
        {
            throw new NotSupportedException("The file was written by a newer SIAARA version (format " + data[8] + "); nothing was changed.");
        }
        if (data[8] != FormatVersion || data[9] is not ((byte)EnvelopeLayout.Whole or (byte)EnvelopeLayout.Records))
        {
            throw new CryptographicException("The encrypted file's header is damaged.");
        }
        try
        {
            int at = FixedBytes;
            int idLen = data[at++];
            string kekId = Encoding.UTF8.GetString(data.Slice(at, idLen));
            at += idLen;
            byte[] kekWrapped = Take(data, ref at);
            byte[] woWrapped = Take(data, ref at);
            return new EnvelopeHeader
            {
                Layout = (EnvelopeLayout)data[9],
                FileId = data.Slice(12, 16).ToArray(),
                KekId = kekId,
                KekWrapped = kekWrapped,
                WriteOnlyWrapped = woWrapped,
            };
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new CryptographicException("The encrypted file's header is damaged.", e);
        }
    }

    private static int Put(byte[] b, int at, ReadOnlyMemory<byte> v)
    {
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at, 2), checked((ushort)v.Length));
        v.Span.CopyTo(b.AsSpan(at + 2));
        return at + 2 + v.Length;
    }

    private static byte[] Take(ReadOnlySpan<byte> data, ref int at)
    {
        int n = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(at, 2));
        byte[] v = data.Slice(at + 2, n).ToArray();
        at += 2 + n;
        return v;
    }
}

/// <summary>
/// Encrypts and decrypts envelope files with a <see cref="KeyRing"/> (M3 Step 1, items A3, B20, B22, B24, B26).
/// Each file has its own random data key; the key is wrapped by the KEK and, always, to the write-only public key.
/// While the ring is locked only the write-only wrap is made, and the file is re-wrapped when the key is back.
/// Plain content stays in memory; data keys are zeroed after use.
/// </summary>
public static class Envelope
{
    /// <summary>Encrypts a whole file.</summary>
    /// <param name="ring">The key ring (may be locked: then write-only).</param>
    /// <param name="kind">File kind (for example "settings"); part of the associated data.</param>
    /// <param name="name">Logical name (for example "user:os:alice"); part of the associated data.</param>
    /// <param name="plain">The content.</param>
    /// <returns>The file bytes.</returns>
    public static byte[] SealWhole(KeyRing ring, string kind, string name, ReadOnlySpan<byte> plain)
    {
        ArgumentNullException.ThrowIfNull(ring);
        byte[] dek = KeyWrap.NewKey();
        try
        {
            EnvelopeHeader h = NewHeader(ring, EnvelopeLayout.Whole, kind, name, dek);
            byte[] head = h.ToBytes();
            byte[] file = new byte[head.Length + KeyWrap.NonceBytes + KeyWrap.TagBytes + plain.Length];
            head.CopyTo(file, 0);
            int at = head.Length;
            RandomNumberGenerator.Fill(file.AsSpan(at, KeyWrap.NonceBytes));
            using var aes = new AesGcm(dek, KeyWrap.TagBytes);
            aes.Encrypt(file.AsSpan(at, KeyWrap.NonceBytes), plain, file.AsSpan(at + KeyWrap.NonceBytes + KeyWrap.TagBytes),
                file.AsSpan(at + KeyWrap.NonceBytes, KeyWrap.TagBytes), WholeAd(h.FileId.Span, kind, name));
            return file;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>Decrypts a whole file. The caller zeroes the result when it held secrets.</summary>
    /// <param name="ring">The key ring (must be open).</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <param name="file">The file bytes.</param>
    /// <returns>The content.</returns>
    /// <exception cref="KeyLockedException">The ring is locked.</exception>
    /// <exception cref="CryptographicException">Damaged, swapped, renamed or another install's file (reported, never repaired).</exception>
    public static byte[] OpenWhole(KeyRing ring, string kind, string name, ReadOnlySpan<byte> file)
    {
        ArgumentNullException.ThrowIfNull(ring);
        EnvelopeHeader h = EnvelopeHeader.Parse(file);
        if (h.Layout != EnvelopeLayout.Whole)
        {
            throw new CryptographicException("The encrypted file is not of the expected layout.");
        }
        byte[] dek = UnwrapDek(ring, h, kind, name);
        try
        {
            int at = h.Length;
            if (file.Length < at + KeyWrap.NonceBytes + KeyWrap.TagBytes)
            {
                throw new CryptographicException("The encrypted file is truncated.");
            }
            byte[] plain = new byte[file.Length - at - KeyWrap.NonceBytes - KeyWrap.TagBytes];
            using var aes = new AesGcm(dek, KeyWrap.TagBytes);
            aes.Decrypt(file.Slice(at, KeyWrap.NonceBytes), file[(at + KeyWrap.NonceBytes + KeyWrap.TagBytes)..], file.Slice(at + KeyWrap.NonceBytes, KeyWrap.TagBytes),
                plain, WholeAd(h.FileId.Span, kind, name));
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>
    /// Re-wraps a file's data key under the ring's current KEK version (rotation, B24) and adds the KEK wrap to a file
    /// written while locked (write-only catch-up). The content is not re-encrypted.
    /// </summary>
    /// <param name="ring">The key ring (must be open).</param>
    /// <param name="kind">File kind.</param>
    /// <param name="name">Logical name.</param>
    /// <param name="file">The file bytes.</param>
    /// <returns>The new file bytes, or null when the file is already current.</returns>
    public static byte[]? Rewrap(KeyRing ring, string kind, string name, ReadOnlySpan<byte> file)
    {
        ArgumentNullException.ThrowIfNull(ring);
        EnvelopeHeader h = EnvelopeHeader.Parse(file);
        if (!h.WriteOnlyOnly && ring.IsCurrent(h.KekWrapped.Span))
        {
            return null;
        }
        byte[] dek = UnwrapDek(ring, h, kind, name);
        try
        {
            var nh = new EnvelopeHeader
            {
                Layout = h.Layout,
                FileId = h.FileId,
                KekId = ring.KeyId,
                KekWrapped = ring.Wrap(dek, DekAd(h.Layout, h.FileId.Span, kind, name)),
                WriteOnlyWrapped = h.WriteOnlyWrapped,
            };
            byte[] head = nh.ToBytes();
            byte[] result = new byte[head.Length + file.Length - h.Length];
            head.CopyTo(result, 0);
            file[h.Length..].CopyTo(result.AsSpan(head.Length));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    internal static EnvelopeHeader NewHeader(KeyRing ring, EnvelopeLayout layout, string kind, string name, byte[] dek)
    {
        CheckName(kind, nameof(kind));
        CheckName(name, nameof(name));
        byte[] fileId = RandomNumberGenerator.GetBytes(16);
        byte[] ad = DekAd(layout, fileId, kind, name);
        byte[] kekWrapped = [];
        string kekId = "";
        if (ring.IsAvailable)
        {
            try
            {
                kekWrapped = ring.Wrap(dek, ad);
                kekId = ring.KeyId;
            }
            catch (KeyLockedException)
            {
                // Locked between the check and the wrap: written write-only, re-wrapped later.
            }
        }
        return new EnvelopeHeader
        {
            Layout = layout,
            FileId = fileId,
            KekId = kekId,
            KekWrapped = kekWrapped,
            WriteOnlyWrapped = ring.WrapWriteOnly(dek, ad),
        };
    }

    internal static byte[] UnwrapDek(KeyRing ring, EnvelopeHeader h, string kind, string name)
    {
        byte[] ad = DekAd(h.Layout, h.FileId.Span, kind, name);
        return h.WriteOnlyOnly ? ring.Unwrap(h.WriteOnlyWrapped.Span, ad) : ring.Unwrap(h.KekWrapped.Span, ad);
    }

    internal static byte[] DekAd(EnvelopeLayout layout, ReadOnlySpan<byte> fileId, string kind, string name) =>
        Encoding.UTF8.GetBytes("SIAARA DEK v1|" + (int)layout + "|" + Convert.ToHexStringLower(fileId) + "|" + kind + "|" + name);

    internal static byte[] RecordAd(ReadOnlySpan<byte> fileId, string kind, string name, ulong seq, byte type) =>
        Encoding.UTF8.GetBytes("SIAARA record v1|" + Convert.ToHexStringLower(fileId) + "|" + kind + "|" + name + "|" + seq + "|" + type);

    private static byte[] WholeAd(ReadOnlySpan<byte> fileId, string kind, string name) =>
        Encoding.UTF8.GetBytes("SIAARA whole v1|" + Convert.ToHexStringLower(fileId) + "|" + kind + "|" + name);

    private static void CheckName(string value, string param)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, param);
        if (value.Contains('|', StringComparison.Ordinal) || value.Length > 200)
        {
            throw new ArgumentException("Kinds and logical names have no '|' and at most 200 characters.", param);
        }
    }
}
