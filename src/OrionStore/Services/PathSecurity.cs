using System.IO.Compression;
using System.Security.Cryptography;

namespace OrionStore.Services;

public static class PathSecurity
{
    /// <summary>
    /// Validates and extracts only the safe leaf filename, rejecting any path traversal or rooted segments.
    /// </summary>
    public static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidOperationException("Filename cannot be empty.");

        var trimmed = fileName.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            Path.IsPathRooted(trimmed))
        {
            throw new InvalidOperationException($"Unsafe filename rejected: '{fileName}'.");
        }

        var invalid = Path.GetInvalidFileNameChars();
        if (trimmed.IndexOfAny(invalid) >= 0)
            throw new InvalidOperationException($"Filename contains invalid characters: '{fileName}'.");

        return trimmed;
    }

    /// <summary>
    /// Resolves a destination path inside rootDirectory and throws if it escapes the directory boundary.
    /// </summary>
    public static string ResolveConfinedPath(string rootDirectory, string relativeEntryPath)
    {
        if (string.IsNullOrWhiteSpace(relativeEntryPath))
            throw new InvalidOperationException("Archive entry path cannot be empty.");

        if (Path.IsPathRooted(relativeEntryPath) ||
            relativeEntryPath.StartsWith('/') ||
            relativeEntryPath.StartsWith('\\'))
        {
            throw new InvalidOperationException($"Rooted archive entry rejected: '{relativeEntryPath}'.");
        }

        var fullRoot = Path.GetFullPath(rootDirectory);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
            fullRoot += Path.DirectorySeparatorChar;

        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativeEntryPath));
        if (!combined.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Zip-slip path traversal blocked: '{relativeEntryPath}'.");
        }

        return combined;
    }

    public static void SafeExtractZip(string zipPath, string destinationDirectory, long maxTotalBytes = 2L * 1024 * 1024 * 1024)
    {
        Directory.CreateDirectory(destinationDirectory);
        using var archive = ZipFile.OpenRead(zipPath);
        long totalBytes = 0;

        foreach (var entry in archive.Entries)
        {
            // Directory entry
            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
            {
                var dirPath = ResolveConfinedPath(destinationDirectory, entry.FullName.TrimEnd('/', '\\'));
                Directory.CreateDirectory(dirPath);
                continue;
            }

            var targetPath = ResolveConfinedPath(destinationDirectory, entry.FullName);
            totalBytes += entry.Length;
            if (totalBytes > maxTotalBytes)
                throw new InvalidOperationException("Archive exceeds maximum allowed extracted size.");

            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<bool> VerifySha256Async(string filePath, string? expectedSha256, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256)) return true;
        var actual = await ComputeSha256Async(filePath, ct);
        return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
