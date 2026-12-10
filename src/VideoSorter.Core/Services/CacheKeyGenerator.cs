using System;
using System.Security.Cryptography;
using System.Text;

namespace VideoSorter.Core.Services;

/// <summary>
/// Provides deterministic cache key generation across VideoSorter core, media, and command layers.
/// </summary>
public static class CacheKeyGenerator
{
    /// <summary>
    /// Generates a deterministic 16-character hex hash cache key from file path, mtime, and size.
    /// </summary>
    public static string GenerateCacheKey(string filePath, string dateModified, long sizeBytes)
    {
        if (filePath == null) throw new ArgumentNullException(nameof(filePath));
        string rawKey = $"{filePath.ToLowerInvariant()}|{dateModified}|{sizeBytes}";
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
        return Convert.ToHexString(hashBytes).ToLowerInvariant()[..16];
    }
}
