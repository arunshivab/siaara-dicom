// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using System.Security.Cryptography;
using System.Text;

namespace Siaara.Viewer.Core.Crypto;

/// <summary>
/// The recovery key (M3 Step 1, B23 / D8): 256 random bits shown once at install, to be printed and kept. It is a
/// second wrap of the key-encryption key, so the data can be opened again after a TPM reset, a board swap or a move
/// to a new machine. Written as 8 groups of 7 base32 characters (RFC 4648 alphabet A–Z, 2–7): the 256 key bits and
/// 24 bits of a checksum that catches typing errors, then a 5-character check group that the admin types back at
/// install (proof that it was written down). Never stored in plain anywhere.
/// </summary>
public sealed class RecoveryKey : IDisposable
{
    /// <summary>Number of 7-character groups that carry the key and its checksum.</summary>
    public const int Groups = 8;

    private const int GroupChars = 7;
    private const int CheckChars = 5;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private static readonly byte[] s_wrapInfo = Encoding.ASCII.GetBytes("SIAARA recovery wrap v1");
    private static readonly byte[] s_checkInfo = Encoding.ASCII.GetBytes("SIAARA recovery check v1");
    private readonly byte[] _secret;

    private RecoveryKey(byte[] secret)
    {
        _secret = secret;
    }

    /// <summary>A new random recovery key.</summary>
    /// <returns>The key.</returns>
    public static RecoveryKey Create() => new(RandomNumberGenerator.GetBytes(KeyWrap.KeyBytes));

    /// <summary>
    /// Reads a recovery key as typed: case, spaces and '-' are ignored; the check group may be given or left out.
    /// </summary>
    /// <param name="text">The typed key.</param>
    /// <returns>The key.</returns>
    /// <exception cref="FormatException">Not a recovery key, or a typing error (the checksum does not match).</exception>
    public static RecoveryKey Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var chars = new StringBuilder();
        foreach (char c in text)
        {
            if (c is ' ' or '-' or '\t' or '\r' or '\n')
            {
                continue;
            }
            char u = char.ToUpperInvariant(c);
            if (!Alphabet.Contains(u, StringComparison.Ordinal))
            {
                throw new FormatException("A recovery key uses only the letters A to Z and the digits 2 to 7.");
            }
            chars.Append(u);
        }
        int body = Groups * GroupChars;
        if (chars.Length != body && chars.Length != body + CheckChars)
        {
            throw new FormatException("A recovery key has 8 groups of 7 characters (and a check group of 5).");
        }
        byte[] bits = FromBase32(chars.ToString(0, body)); // 35 bytes: 32 key + 3 checksum
        byte[] secret = bits[..KeyWrap.KeyBytes];
        byte[] sum = Checksum(secret);
        bool ok = CryptographicOperations.FixedTimeEquals(bits.AsSpan(KeyWrap.KeyBytes, 3), sum.AsSpan(0, 3));
        CryptographicOperations.ZeroMemory(bits);
        if (!ok)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new FormatException("The recovery key has a typing error (its checksum does not match).");
        }
        var key = new RecoveryKey(secret);
        if (chars.Length == body + CheckChars && !key.CheckGroupMatches(chars.ToString(body, CheckChars)))
        {
            key.Dispose();
            throw new FormatException("The check group does not belong to this recovery key.");
        }
        return key;
    }

    /// <summary>The key as shown to the admin: 8 groups and the check group, separated by '-'.</summary>
    /// <returns>The text (show once; do not log or store it).</returns>
    public string ToDisplayString()
    {
        byte[] bits = new byte[KeyWrap.KeyBytes + 3];
        _secret.CopyTo(bits, 0);
        Checksum(_secret).AsSpan(0, 3).CopyTo(bits.AsSpan(KeyWrap.KeyBytes));
        string body = ToBase32(bits);
        CryptographicOperations.ZeroMemory(bits);
        var sb = new StringBuilder();
        for (int g = 0; g < Groups; g++)
        {
            sb.Append(body, g * GroupChars, GroupChars).Append('-');
        }
        return sb.Append(CheckGroup()).ToString();
    }

    /// <summary>The 5-character check group the admin types back at install (D8).</summary>
    /// <returns>The check group.</returns>
    public string CheckGroup()
    {
        byte[] h = HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, 4, salt: [], s_checkInfo);
        return ToBase32(h)[..CheckChars];
    }

    /// <summary>True when the typed text is this key's check group (case and spaces ignored).</summary>
    /// <param name="typed">What the admin typed.</param>
    /// <returns>True when it matches.</returns>
    public bool CheckGroupMatches(string typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        string t = typed.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(t), Encoding.ASCII.GetBytes(CheckGroup()));
    }

    /// <summary>The 32-byte wrapping key derived from the recovery key (HKDF-SHA-256). The caller zeroes it.</summary>
    /// <returns>The wrapping key.</returns>
    public byte[] WrappingKey() => HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret, KeyWrap.KeyBytes, salt: [], s_wrapInfo);

    /// <inheritdoc/>
    public void Dispose() => CryptographicOperations.ZeroMemory(_secret);

    private static byte[] Checksum(byte[] secret) => SHA256.HashData(secret);

    private static string ToBase32(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0)
        {
            sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }
        return sb.ToString();
    }

    private static byte[] FromBase32(string text)
    {
        byte[] result = new byte[text.Length * 5 / 8];
        int buffer = 0, bits = 0, at = 0;
        foreach (char c in text)
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(c, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                result[at++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
            }
        }
        return result;
    }
}
