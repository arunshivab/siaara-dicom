// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// A key provider (M3 Step 1, item A4): something that wraps and unwraps keys without handing out the key it
/// wraps them with. Used at two levels: a root provider (OS key store, passphrase, Pezh-Vault) wraps the
/// key-encryption key (KEK); the <see cref="KeyRing"/> wraps each file's data key (DEK) under the KEK. The same
/// interface is passed to the toolkit's encrypted store when it lands (toolkit 0.1.1).
/// </summary>
public interface IKeyProvider
{
    /// <summary>A stable id of the wrapping key and its version, stored next to each wrapped key (no secrets in it).</summary>
    string KeyId { get; }

    /// <summary>True when <see cref="Wrap"/> and <see cref="Unwrap"/> can be used now.</summary>
    bool IsAvailable { get; }

    /// <summary>Wraps (encrypts and authenticates) a key.</summary>
    /// <param name="key">The key to wrap.</param>
    /// <param name="context">Associated data the wrapped key is bound to; the same bytes are needed to unwrap it.</param>
    /// <returns>The wrapped key.</returns>
    /// <exception cref="KeyLockedException">The wrapping key cannot be reached now.</exception>
    byte[] Wrap(ReadOnlySpan<byte> key, ReadOnlySpan<byte> context);

    /// <summary>Unwraps a key wrapped by this provider. The caller zeroes the result after use.</summary>
    /// <param name="wrapped">The wrapped key.</param>
    /// <param name="context">The associated data it was wrapped with.</param>
    /// <returns>The key.</returns>
    /// <exception cref="KeyLockedException">The wrapping key cannot be reached now.</exception>
    /// <exception cref="System.Security.Cryptography.CryptographicException">The wrapped key is damaged, was wrapped by another key or with another context.</exception>
    byte[] Unwrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context);

    /// <summary>Re-wraps a key wrapped by this provider (an earlier key version included) under its current key version.</summary>
    /// <param name="wrapped">The wrapped key.</param>
    /// <param name="context">The associated data.</param>
    /// <returns>The key wrapped under the current version.</returns>
    byte[] Rewrap(ReadOnlySpan<byte> wrapped, ReadOnlySpan<byte> context);

    /// <summary>
    /// The public key (P-256, SubjectPublicKeyInfo) that new keys can additionally be wrapped to while the provider
    /// is locked (the write-only fall-back, K4); empty when the provider has none.
    /// </summary>
    ReadOnlyMemory<byte> PublicWrapKey { get; }
}

/// <summary>The wrapping key cannot be reached now (TPM or vault unavailable, passphrase not given); reading waits until it can.</summary>
public sealed class KeyLockedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public KeyLockedException() : base("The key-encryption key is locked; the data cannot be read until it is available again.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Message.</param>
    public KeyLockedException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Message.</param>
    /// <param name="inner">Cause.</param>
    public KeyLockedException(string message, Exception inner) : base(message, inner)
    {
    }
}
