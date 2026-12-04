using System.Buffers.Binary;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Reads only exact Title ID image names from explicitly selected local game_list caches.
/// Never trusts persisted IconPath values or follows reparse points.</summary>
public static class SharedGameIconReader
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxDimension = 2048;

    public static byte[]? Read(string titleId, IEnumerable<string> cacheDirectories)
    {
        if (titleId.Length != 16 || !titleId.All(Uri.IsHexDigit)) return null;
        foreach (var directory in cacheDirectories.Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
        {
            try
            {
                if (!Path.IsPathFullyQualified(directory)) continue;
                var cache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                if (!string.Equals(Path.GetFileName(cache), "game_list", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetFileName(Path.GetDirectoryName(cache)), "cache", StringComparison.OrdinalIgnoreCase)) continue;
                if (OperatingSystem.IsWindows() && (cache.StartsWith(@"\\", StringComparison.Ordinal) ||
                    new DriveInfo(Path.GetPathRoot(cache)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))) continue;
                foreach (var extension in new[] { ".jpeg", ".jpg", ".png" })
                {
                    var path = Path.Combine(cache, titleId.ToUpperInvariant() + extension);
                    try
                    {
                        if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) continue;
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (stream.Length is <= 0 or > MaxBytes) continue;
                        var bytes = new byte[(int)stream.Length];
                        stream.ReadExactly(bytes);
                        if (stream.ReadByte() != -1 || !HasBoundedDimensions(bytes, extension == ".png")) continue;
                        return bytes;
                    }
                    catch (Exception ex) when (IsReadFailure(ex)) { }
                }
            }
            catch (Exception ex) when (IsReadFailure(ex)) { }
        }
        return null;
    }

    private static bool IsReadFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;

    private static bool Valid(uint width, uint height) => width is > 0 and <= MaxDimension && height is > 0 and <= MaxDimension;

    internal static bool HasBoundedDimensions(ReadOnlySpan<byte> bytes, bool png)
    {
        if (png)
            return bytes.Length >= 33 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) == 13 && bytes.Slice(12, 4).SequenceEqual("IHDR"u8) &&
                Valid(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]));
        if (bytes.Length < 4 || bytes[0] != 255 || bytes[1] != 216) return false;
        int pos = 2;
        while (pos < bytes.Length)
        {
            if (bytes[pos++] != 255) return false;
            while (pos < bytes.Length && bytes[pos] == 255) pos++;
            if (pos >= bytes.Length) return false;
            byte marker = bytes[pos++];
            if (marker is 0xDA or 0xD9 || pos + 2 > bytes.Length) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[pos..]);
            if (length < 2 || length > bytes.Length - pos) return false;
            // Baseline and progressive JPEG only; other encodings use the fallback.
            if (marker is 0xC0 or 0xC2)
                return length >= 8 && Valid(BinaryPrimitives.ReadUInt16BigEndian(bytes[(pos + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(pos + 3)..]));
            pos += length;
        }
        return false;
    }
}
