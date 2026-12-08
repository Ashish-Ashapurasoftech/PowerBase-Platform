using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// AES-256-GCM for the platform's stored value format, <c>Base64( nonce(12) | tag(16) | ciphertext )</c>, without the per-value costs of
/// the straightforward code: no <see cref="AesGcm"/> built per value (it sets up a native key schedule each time), no intermediate
/// <c>byte[]</c> for the decoded Base64, the nonce, the tag, the ciphertext and the plaintext (stack or pooled buffers instead), and a
/// miss — a string that is not a ciphertext of the key — reported as <c>false</c> rather than as an exception (15-20 µs each).
/// The bytes written and read are exactly those of the old code; only where they are held changes.
///
/// <see cref="AesGcm"/> is not thread-safe, so each thread keeps its own small cache of instances keyed by the key's bytes
/// (<see cref="CacheSize"/> keys, replaced round-robin). A cached instance is only used inside one synchronous call, never across an
/// await, so a thread-static cache is safe with async callers.
/// </summary>
internal static class AesGcmCodec
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    /// <summary>Bytes a sealed value adds to its plaintext: nonce and tag.</summary>
    public const int Overhead = NonceSize + TagSize;

    /// <summary>Largest buffer taken from the stack; anything bigger comes from the shared array pool.</summary>
    private const int StackLimit = 1024;
    private const int CacheSize = 16;

    private sealed class CachedCipher(byte[] key, AesGcm aes)
    {
        public readonly byte[] Key = key;
        public readonly AesGcm Aes = aes;
    }

    [ThreadStatic] private static CachedCipher?[]? t_ciphers;
    [ThreadStatic] private static int t_nextSlot;

    /// <summary>This thread's <see cref="AesGcm"/> for <paramref name="key"/>: found by content (callers hand over fresh or later-zeroed
    /// arrays, so identity is no use), built and remembered on first use. The cache keeps its own copy of the key.</summary>
    private static AesGcm CipherFor(byte[] key)
    {
        var slots = t_ciphers ??= new CachedCipher?[CacheSize];
        for (var i = 0; i < slots.Length; i++)
        {
            var c = slots[i];
            if (c is not null && c.Key.AsSpan().SequenceEqual(key)) return c.Aes;
        }

        var aes = new AesGcm(key, TagSize);           // throws for an invalid key size, as the old code did
        var slot = t_nextSlot;
        t_nextSlot = (slot + 1) % CacheSize;
        slots[slot]?.Aes.Dispose();
        slots[slot] = new CachedCipher(key.ToArray(), aes);
        return aes;
    }

    // ── Probe ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether <paramref name="value"/> could be a sealed value: Base64 (whitespace ignored, as <see cref="Convert.FromBase64String"/>
    /// ignores it) that decodes to at least nonce + tag. No allocation and no decoding: a cheap look at the characters that rules out
    /// plain text, URLs, ids and short strings before any crypto runs. A string that passes may still not be a ciphertext of a given key.
    /// </summary>
    public static bool LooksLikeCiphertext(ReadOnlySpan<char> value)
    {
        var significant = 0;
        var padding = 0;
        foreach (var c in value)
        {
            if (c is ' ' or '\t' or '\r' or '\n') continue;
            if (c == '=') { padding++; if (padding > 2) return false; significant++; continue; }
            if (padding > 0) return false;                                  // data after padding
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')) return false;
            significant++;
        }
        if (significant % 4 != 0) return false;
        var decoded = significant / 4 * 3 - padding;
        return decoded >= Overhead;
    }

    // ── Encrypt ───────────────────────────────────────────────────────────────

    /// <summary>Seals <paramref name="plaintext"/> (UTF-8) under <paramref name="key"/> with a fresh random nonce; same layout and
    /// Base64 as the old <c>Encrypt</c>.</summary>
    public static string EncryptToBase64(string plaintext, byte[] key)
    {
        var ptLength = Encoding.UTF8.GetByteCount(plaintext);
        var total = Overhead + ptLength;

        byte[]? rentedPt = null, rentedOut = null;
        Span<byte> pt = ptLength <= StackLimit ? stackalloc byte[StackLimit] : (rentedPt = ArrayPool<byte>.Shared.Rent(ptLength));
        Span<byte> output = total <= StackLimit ? stackalloc byte[StackLimit] : (rentedOut = ArrayPool<byte>.Shared.Rent(total));
        try
        {
            pt = pt[..ptLength];
            output = output[..total];
            Encoding.UTF8.GetBytes(plaintext, pt);

            var nonce = output[..NonceSize];
            var tag = output.Slice(NonceSize, TagSize);
            RandomNumberGenerator.Fill(nonce);
            CipherFor(key).Encrypt(nonce, pt, output[Overhead..], tag);
            return Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pt);
            if (rentedPt is not null) ArrayPool<byte>.Shared.Return(rentedPt);
            if (rentedOut is not null) ArrayPool<byte>.Shared.Return(rentedOut);
        }
    }

    // ── Decrypt ───────────────────────────────────────────────────────────────

    /// <summary>The plaintext of <paramref name="base64"/>, or <c>false</c> when it is not a sealed value of <paramref name="key"/>: not
    /// Base64, shorter than nonce + tag, tampered, or sealed under another key. Never throws for those.</summary>
    public static bool TryDecryptFromBase64(string base64, byte[] key, out string? plaintext) =>
        DecryptCore(base64, key, throwOnFailure: false, out plaintext);

    /// <summary>The plaintext of <paramref name="base64"/>; throws as the old code did when it is not a sealed value of the key
    /// (<see cref="FormatException"/> for bad Base64, <see cref="CryptographicException"/> otherwise).</summary>
    public static string DecryptFromBase64(string base64, byte[] key)
    {
        DecryptCore(base64, key, throwOnFailure: true, out var plaintext);
        return plaintext!;
    }

    private static bool DecryptCore(string base64, byte[] key, bool throwOnFailure, out string? plaintext)
    {
        plaintext = null;
        var maxBytes = (base64.Length / 4 + 1) * 3;           // upper bound of what the Base64 can decode to

        byte[]? rentedData = null, rentedPt = null;
        Span<byte> data = maxBytes <= StackLimit ? stackalloc byte[StackLimit] : (rentedData = ArrayPool<byte>.Shared.Rent(maxBytes));
        Span<byte> pt = maxBytes <= StackLimit ? stackalloc byte[StackLimit] : (rentedPt = ArrayPool<byte>.Shared.Rent(maxBytes));
        var ptUsed = 0;
        try
        {
            if (!Convert.TryFromBase64Chars(base64, data, out var written))
            {
                if (!throwOnFailure) return false;
                Convert.FromBase64String(base64);                            // throws the genuine FormatException
                throw new FormatException("The input is not a valid Base-64 string.");
            }
            if (written < Overhead)
            {
                if (!throwOnFailure) return false;
                throw new CryptographicException("The ciphertext is shorter than a nonce and a tag.");
            }

            var cipherLength = written - Overhead;
            ptUsed = cipherLength;
            var aes = CipherFor(key);
            try
            {
                aes.Decrypt(data[..NonceSize], data.Slice(Overhead, cipherLength), data.Slice(NonceSize, TagSize), pt[..cipherLength]);
            }
            catch (CryptographicException) when (!throwOnFailure)
            {
                return false;                                                // tag mismatch: wrong key or not a ciphertext
            }
            plaintext = Encoding.UTF8.GetString(pt[..cipherLength]);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pt[..ptUsed]);
            if (rentedData is not null) ArrayPool<byte>.Shared.Return(rentedData);
            if (rentedPt is not null) ArrayPool<byte>.Shared.Return(rentedPt);
        }
    }
}
