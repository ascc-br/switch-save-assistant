using System.Security.Cryptography;
using System.Text;

namespace SwitchSaveAssistant.Core.Emulators;

public sealed record NxGlProgram(uint Type, uint IdStatus, ulong TitleId, uint RelatedIdsStatus,
    IReadOnlyList<ulong> RelatedIds, uint TitleStatus, string Name, uint IconStatus, byte[] Image,
    uint VersionStatus, string Version, string Developer, bool UpdateValid, ulong UpdateFingerprint,
    string UpdateName, byte[] UpdateImage, string UpdateVersion)
{
    // A bounded JPEG header is only a preliminary check. The UI must still decode safely.
    public bool HasBoundedBaseJpeg => IconStatus == 0 && IsBoundedJpeg(Image);
    public bool HasBoundedUpdateJpeg => UpdateValid && IsBoundedJpeg(UpdateImage);
    private static bool IsBoundedJpeg(byte[] bytes) => bytes.Length >= 4 &&
        bytes[^2] == 255 && bytes[^1] == 217 && SharedGameIconReader.HasBoundedDimensions(bytes, false);
}

public sealed record NxGlAdditionalContent(ulong TitleId, uint TitleType, uint ContentType, uint Version);
public sealed record NxGlFile(string SourcePath, ulong FileSize, ulong ModificationStamp, bool IsGame,
    IReadOnlyList<NxGlProgram> Programs, IReadOnlyList<NxGlAdditionalContent> AdditionalContent);
public sealed record NxGlDirectory(string SourcePath, bool ScanSubfolders);
public sealed record NxGlSnapshot(uint Language, int ByteLength, string Sha256,
    IReadOnlyList<NxGlFile> Files, IReadOnlyList<NxGlDirectory> Directories);

/// <summary>Read-only NXGL v6 structural reader. It neither opens referenced game files nor authorizes save mappings.
/// Format reference: NxEmu 0ea97fb8, src/nxemu-loader/game_list_cache.cpp (binary layout only).
/// Unknown status values are retained as data, not treated as successful metadata.</summary>
public static class NxGlCacheReader
{
    public const int MaxCacheBytes = 64 * 1024 * 1024;
    private const int MaxTextBytes = 65536, MaxFiles = 10000, MaxPerFile = 4096;
    private const int MaxPrograms = 20000, MaxAdditional = 100000, MaxRelated = 100000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static NxGlSnapshot Read(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Cache path must be absolute.", nameof(path));
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new IOException("Cache must be on a local drive.");
        if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) throw new FileNotFoundException("NXGL cache not found.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 20 or > MaxCacheBytes) throw new InvalidDataException("NXGL cache size is outside supported bounds.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("NXGL cache changed during reading.");
        return Parse(bytes);
    }

    public static NxGlSnapshot Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 20 or > MaxCacheBytes) throw new InvalidDataException("NXGL cache size is outside supported bounds.");
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var r = new BinaryReader(stream);
            if (!Block(r, 4, 4).AsSpan().SequenceEqual("NXGL"u8) || r.ReadUInt32() != 6)
                throw new InvalidDataException("Unsupported NXGL signature or version.");
            var language = r.ReadUInt32();
            var files = new List<NxGlFile>();
            int totalPrograms = 0, totalAdditional = 0, totalRelated = 0;
            int fileCount = Count(r, MaxFiles);
            for (int i = 0; i < fileCount; i++)
            {
                string source = Text(r);
                ulong size = r.ReadUInt64(), stamp = r.ReadUInt64();
                bool isGame = Flag(r);
                int programCount = Count(r, MaxPerFile);
                totalPrograms += programCount;
                if (totalPrograms > MaxPrograms) throw new InvalidDataException("Too many NXGL programs.");
                var programs = new List<NxGlProgram>();
                for (int j = 0; j < programCount; j++)
                {
                    uint type = r.ReadUInt32(), idStatus = r.ReadUInt32();
                    ulong id = r.ReadUInt64();
                    uint idsStatus = r.ReadUInt32();
                    int relatedCount = Count(r, MaxPerFile);
                    totalRelated += relatedCount;
                    if (totalRelated > MaxRelated) throw new InvalidDataException("Too many NXGL related IDs.");
                    var related = new ulong[relatedCount];
                    for (int k = 0; k < related.Length; k++) related[k] = r.ReadUInt64();
                    uint titleStatus = r.ReadUInt32();
                    string name = Text(r);
                    uint iconStatus = r.ReadUInt32();
                    byte[] image = Block(r, r.ReadUInt32(), SharedGameIconReader.MaxBytes);
                    uint versionStatus = r.ReadUInt32();
                    string version = Text(r), developer = Text(r);
                    bool updateValid = Flag(r);
                    ulong fingerprint = r.ReadUInt64();
                    string updateName = Text(r);
                    byte[] updateImage = Block(r, r.ReadUInt32(), SharedGameIconReader.MaxBytes);
                    string updateVersion = Text(r);
                    programs.Add(new(type, idStatus, id, idsStatus, Array.AsReadOnly(related), titleStatus,
                        name, iconStatus, image, versionStatus, version, developer, updateValid, fingerprint,
                        updateName, updateImage, updateVersion));
                }
                int additionalCount = Count(r, MaxPerFile);
                totalAdditional += additionalCount;
                if (totalAdditional > MaxAdditional) throw new InvalidDataException("Too many NXGL additional records.");
                var additional = new List<NxGlAdditionalContent>();
                for (int j = 0; j < additionalCount; j++)
                    additional.Add(new(r.ReadUInt64(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32()));
                files.Add(new(source, size, stamp, isGame, programs.AsReadOnly(), additional.AsReadOnly()));
            }
            int directoryCount = Count(r, MaxPerFile);
            var directories = new List<NxGlDirectory>();
            for (int i = 0; i < directoryCount; i++) directories.Add(new(Text(r), Flag(r)));
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing data in NXGL cache.");
            return new(language, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), files.AsReadOnly(), directories.AsReadOnly());
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated NXGL cache.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid NXGL UTF-8 field.", ex); }
    }

    private static bool Flag(BinaryReader r) => Count(r, 1) == 1;
    private static int Count(BinaryReader r, int max)
    {
        uint count = r.ReadUInt32();
        if (count > (uint)max) throw new InvalidDataException("NXGL count exceeds supported limit.");
        return (int)count;
    }
    private static string Text(BinaryReader r) => StrictUtf8.GetString(Block(r, r.ReadUInt32(), MaxTextBytes));
    private static byte[] Block(BinaryReader r, uint count, int max)
    {
        if (count > (uint)max || count > r.BaseStream.Length - r.BaseStream.Position)
            throw new InvalidDataException("NXGL field length exceeds supported bounds.");
        var bytes = r.ReadBytes((int)count);
        if (bytes.Length != (int)count) throw new InvalidDataException("Truncated NXGL field.");
        return bytes;
    }
}
