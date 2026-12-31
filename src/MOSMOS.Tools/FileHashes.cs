using System.Security.Cryptography;
using System.Text;

namespace MOSMOS.Tools;

/// <summary>SHA-256 helpers shared by read tracking, change tracking and verification.</summary>
public static class FileHashes
{
    public static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256OfText(string text) => Sha256(Encoding.UTF8.GetBytes(text));

    public static bool IsValid(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 64)
        {
            return false;
        }

        foreach (var character in hash)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }
}
