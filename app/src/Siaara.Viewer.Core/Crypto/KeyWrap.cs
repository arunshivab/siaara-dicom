// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// The two key-wrap forms used by the app (all .NET in-box crypto). Symmetric: AES-256-GCM with a random 96-bit
/// nonce, laid out as <c>[1][nonce 12][tag 16][ciphertext]</c>. Public-key (the write-only fall-back, K4): an
/// ephemeral P-256 key agreed with the install's public key, HKDF-SHA-256 to an AES-256-GCM key, laid out as
/// <c>[2][length of the ephemeral public key, 2 bytes][ephemeral SubjectPublicKeyInfo][nonce 12][tag 16][ciphertext]</c>.
/// In both the caller's context is the GCM associated data.
/// </summary>
public static class KeyWrap
{
    /// <summary>Length of the keys the app wraps and wraps with (AES-256).</summary>
    public const int KeyBytes = 32;

    /// <summary>GCM nonce length.</summary>
    public const int NonceBytes = 12;

    /// <summary>GCM tag length.</summary>
    public const int TagBytes = 16;

    private const byte SymmetricForm = 1;
    private const byte PublicForm = 2;
    private static readonly byte[] s_publicInfo = Encoding.ASCII.GetBytes("SIAARA K4 wrap v1");

    /// <summary>Wraps a key under a symmetric key.</summary>
    /// <param name="wrappingKey">The 32-byte wrapping key.</param>
    /// <param name="key">The key to wrap.</param>
    /// <param name="context">Associated data.</param>
    /// <returns>The wrapped key.</returns>
    public static byte[] Seal(ReadOnlySpan<byte> wrappingKey, ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        CheckKey(wrappingKey);
        byte[] blob = new byte[1 + NonceBytes + TagBytes + key.Length];
        blob[0] = SymmetricForm;
        RandomNumberGenerator.Fill(blob.AsSpan(1, NonceBytes));
        using var aes = new AesGcm(wrappingKey, TagBytes);
        aes.Encrypt(blob.AsSpan(1, NonceBytes), key, blob.AsSpan(1 + NonceBytes + TagBytes), blob.AsSpan(1 + NonceBytes, TagBytes), context);
        return blob;
    }

    /// <summary>Unwraps a key wrapped by <see cref="Seal"/>.</summary>
    /// <param name="wrappingKey">The 32-byte wrapping key.</param>
    /// <param name="wrapped">The wrapped key.</param>
    /// <param name="context">Associated data.</param>
    /// <returns>The key.</returns>
    /// <exception cref="CryptographicException">Damaged, another key or another context.</exception>
    public static byte[] Open(ReadOnlySpan<byte> wrappingKey, ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        CheckKey(wrappingKey);
        if (wrapped.Length < 1 + NonceBytes + TagBytes || wrapped[0] != SymmetricForm)
        {
            throw new CryptographicException("A wrapped key is damaged or of an unknown form.");
        }
        byte[] key = new byte[wrapped.Length - 1 - NonceBytes - TagBytes];
        using var aes = new AesGcm(wrappingKey, TagBytes);
        aes.Decrypt(wrapped.Slice(1, NonceBytes), wrapped[(1 + NonceBytes + TagBytes)..], wrapped.Slice(1 + NonceBytes, TagBytes), key, context);
        return key;
    }

    /// <summary>Wraps a key to a P-256 public key (write-only: only the holder of the private key can unwrap it).</summary>
    /// <param name="publicKey">The recipient's SubjectPublicKeyInfo.</param>
    /// <param name="key">The key to wrap.</param>
    /// <param name="context">Associated data.</param>
    /// <returns>The wrapped key.</returns>
    public static byte[] SealToPublic(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> key, ReadOnlySpan<byte> context)
    {
        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(publicKey, out _);
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] ephPublic = ephemeral.ExportSubjectPublicKeyInfo();
        byte[] aesKey = DeriveKey(ephemeral, recipient.PublicKey, ephPublic, publicKey);
        try
        {
            byte[] blob = new byte[1 + 2 + ephPublic.Length + NonceBytes + TagBytes + key.Length];
            blob[0] = PublicForm;
            BinaryPrimitives.WriteUInt16BigEndian(blob.AsSpan(1, 2), checked((ushort)ephPublic.Length));
            ephPublic.CopyTo(blob.AsSpan(3));
            int at = 3 + ephPublic.Length;
            RandomNumberGenerator.Fill(blob.AsSpan(at, NonceBytes));
            using var aes = new AesGcm(aesKey, TagBytes);
            aes.Encrypt(blob.AsSpan(at, NonceBytes), key, blob.AsSpan(at + NonceBytes + TagBytes), blob.AsSpan(at + NonceBytes, TagBytes), context);
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    /// <summary>Unwraps a key wrapped by <see cref="SealToPublic"/>.</summary>
    /// <param name="privateKey">The recipient's private key.</param>
    /// <param name="wrapped">The wrapped key.</param>
    /// <param name="context">Associated data.</param>
    /// <returns>The key.</returns>
    /// <exception cref="CryptographicException">Damaged, another key or another context.</exception>
    public static byte[] OpenFromPublic(ECDiffieHellman privateKey, ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        if (wrapped.Length < 3 || wrapped[0] != PublicForm)
        {
            throw new CryptographicException("A write-only wrapped key is damaged or of an unknown form.");
        }
        int ephLength = BinaryPrimitives.ReadUInt16BigEndian(wrapped.Slice(1, 2));
        int at = 3 + ephLength;
        if (wrapped.Length < at + NonceBytes + TagBytes)
        {
            throw new CryptographicException("A write-only wrapped key is damaged.");
        }
        using var ephemeral = ECDiffieHellman.Create();
        ephemeral.ImportSubjectPublicKeyInfo(wrapped.Slice(3, ephLength), out _);
        byte[] aesKey = DeriveKey(privateKey, ephemeral.PublicKey, wrapped.Slice(3, ephLength), privateKey.ExportSubjectPublicKeyInfo());
        try
        {
            byte[] key = new byte[wrapped.Length - at - NonceBytes - TagBytes];
            using var aes = new AesGcm(aesKey, TagBytes);
            aes.Decrypt(wrapped.Slice(at, NonceBytes), wrapped[(at + NonceBytes + TagBytes)..], wrapped.Slice(at + NonceBytes, TagBytes), key, context);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    /// <summary>True when the wrapped key is of the public-key (write-only) form.</summary>
    /// <param name="wrapped">A wrapped key.</param>
    /// <returns>True for the K4 form.</returns>
    public static bool IsPublicForm(ReadOnlySpan<byte> wrapped) => wrapped.Length > 0 && wrapped[0] == PublicForm;

    /// <summary>A new random 32-byte key.</summary>
    /// <returns>The key.</returns>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    // The HKDF salt binds both public keys, so a wrapped key cannot be moved to another recipient key.
    private static byte[] DeriveKey(ECDiffieHellman own, ECDiffieHellmanPublicKey other, ReadOnlySpan<byte> ephPublic, ReadOnlySpan<byte> recipientPublic)
    {
        byte[] shared = own.DeriveRawSecretAgreement(other);
        byte[] salt = new byte[ephPublic.Length + recipientPublic.Length];
        ephPublic.CopyTo(salt);
        recipientPublic.CopyTo(salt.AsSpan(ephPublic.Length));
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyBytes, salt, s_publicInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static void CheckKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes)
        {
            throw new ArgumentException("Wrapping keys are 32 bytes.", nameof(key));
        }
    }
}
