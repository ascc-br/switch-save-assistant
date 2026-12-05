using System.Buffers.Binary;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Presentation only: reads existing Eden shortcut icons from selected local data roots.
/// Does not inspect shortcuts, launch programs, or establish game identity.</summary>
public static class EdenShortcutIconReader
{
    public static string[] SelectRoots(IEnumerable<string> edenRoots, IEnumerable<string> incompatibleRoots)
    {
        var excluded = incompatibleRoots.ToArray();
        var result = new List<string>();
        foreach (var root in edenRoots.Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
        {
            try
            {
                if (!Path.IsPathFullyQualified(root)) continue;
                var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                PresentationPaths.RequireSeparate(absolute, excluded);
                result.Add(absolute);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException) { }
        }
        return result.ToArray();
    }

    public static IEnumerable<byte[]> ReadFrames(string titleId, IEnumerable<string> edenRoots)
    {
        if (!SharedGameIconLibrary.ValidTitle(titleId) || titleId == "0000000000000000") yield break;
        foreach (var root in edenRoots.Distinct(StringComparer.OrdinalIgnoreCase).Take(8))
        {
            byte[]? bytes = null;
            try
            {
                if (!Path.IsPathFullyQualified(root)) continue;
                var path = Path.GetFullPath(root);
                if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))) continue;
                var file = Path.Combine(path, "icons", "eden-" + titleId.ToUpperInvariant() + ".ico");
                if (!SharedGameMetadataFiles.RequireOptionalRegularFile(file)) continue;
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 22 or > SharedGameIconReader.MaxBytes) continue;
                var buffer = new byte[(int)stream.Length];
                stream.ReadExactly(buffer);
                if (stream.ReadByte() == -1) bytes = buffer;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.Security.SecurityException) { }
            if (bytes is null) continue;
            foreach (var frame in SplitFrames(bytes)) yield return frame;
        }
    }

    // Rebuild individual ICO containers so a decoder never sees unvalidated siblings.
    internal static IReadOnlyList<byte[]> SplitFrames(byte[] bytes)
    {
        if (bytes.Length < 22 || bytes.Length > SharedGameIconReader.MaxBytes ||
            U16(bytes, 0) != 0 || U16(bytes, 2) != 1) return [];
        int count = U16(bytes, 4);
        int tableEnd = 6 + count * 16;
        if (count is < 1 or > 32 || tableEnd > bytes.Length) return [];
        var entries = new List<(int Entry, int Offset, int Length, int Width, int Height)>();
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            int width = bytes[entry] == 0 ? 256 : bytes[entry];
            int height = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
            uint length = U32(bytes, entry + 8), offset = U32(bytes, entry + 12);
            if (bytes[entry + 3] != 0 || length == 0 || offset < tableEnd ||
                offset > bytes.Length || length > bytes.Length - offset) return [];
            entries.Add((entry, (int)offset, (int)length, width, height));
        }
        var ranges = entries.OrderBy(e => e.Offset).ToArray();
        for (int i = 1; i < ranges.Length; i++)
            if (ranges[i].Offset < ranges[i - 1].Offset + ranges[i - 1].Length) return [];

        var frames = new List<byte[]>();
        foreach (var e in entries.OrderByDescending(e => e.Width * e.Height).ThenByDescending(e => U16(bytes, e.Entry + 6)))
        {
            var payload = bytes.AsSpan(e.Offset, e.Length);
            if (!ValidPayload(payload, e.Width, e.Height)) continue;
            var single = new byte[22 + e.Length];
            bytes.AsSpan(0, 4).CopyTo(single);
            BinaryPrimitives.WriteUInt16LittleEndian(single.AsSpan(4), 1);
            bytes.AsSpan(e.Entry, 16).CopyTo(single.AsSpan(6));
            BinaryPrimitives.WriteUInt32LittleEndian(single.AsSpan(18), 22);
            payload.CopyTo(single.AsSpan(22));
            frames.Add(single);
        }
        return frames;
    }

    private static bool ValidPayload(ReadOnlySpan<byte> p, int width, int height)
    {
        if (SharedGameIconReader.HasBoundedDimensions(p, true))
            return BinaryPrimitives.ReadUInt32BigEndian(p[16..]) == width &&
                BinaryPrimitives.ReadUInt32BigEndian(p[20..]) == height;
        // Conservative subset: standard BITMAPINFOHEADER, uncompressed 24/32-bit DIB.
        // ICO stores the XOR bitmap and AND mask as a doubled height.
        if (p.Length < 40 || U32(p, 0) != 40 || U32(p, 4) != width || U32(p, 8) != height * 2 ||
            U16(p, 12) != 1 || U32(p, 16) != 0 || U32(p, 32) != 0) return false;
        int bits = U16(p, 14);
        if (bits is not (24 or 32)) return false;
        int xor = ((width * bits + 31) / 32) * 4 * height;
        int mask = ((width + 31) / 32) * 4 * height;
        return p.Length == 40 + xor + mask || (bits == 32 && p.Length == 40 + xor);
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
