using System.Buffers;
using System.Security.Cryptography;

namespace VidMesh.Shared;

/// <summary>
/// SHA-256 helpers. A chunk's hash is both its name (file name on disk, URL segment)
/// and its integrity check, so every service must produce the exact same string:
/// 64 characters, lowercase hex, no separators.
/// </summary>
public static class ChunkHash
{
    /// <summary>Length of a SHA-256 hash in hex characters (32 bytes * 2).</summary>
    public const int HexLength = 64;

    private static readonly SearchValues<char> LowerHexChars = SearchValues.Create("0123456789abcdef");

    /// <summary>Hashes a byte buffer and returns the lowercase hex string.</summary>
    public static string Compute(ReadOnlySpan<byte> data)
        => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>Hashes a stream from its current position to its end, without loading it into memory.</summary>
    public static async Task<string> ComputeAsync(Stream stream, CancellationToken cancellationToken = default)
        => Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));

    /// <summary>
    /// True only for a well-formed hash: exactly 64 chars, all 0-9 or a-f (lowercase).
    /// Uppercase is rejected on purpose so a hash has exactly one spelling.
    /// </summary>
    public static bool IsValid(string? hash)
        => hash is { Length: HexLength } && !hash.AsSpan().ContainsAnyExcept(LowerHexChars);

    /// <summary>Compares a computed hash with an expected one (both normalized lowercase hex).</summary>
    public static bool Matches(ReadOnlySpan<byte> data, string expectedHash)
        => IsValid(expectedHash) && string.Equals(Compute(data), expectedHash, StringComparison.Ordinal);
}
