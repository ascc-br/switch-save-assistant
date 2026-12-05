namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Session-only metadata from the configured NxEmu cache. Never opens a referenced ROM,
/// persists native claims, or uses an image to resolve identity.</summary>
public sealed class NxGlLocalMetadata
{
    private const string Source = "NxEmu NXGL v6 (game_list.bin)";
    private readonly Dictionary<string, byte[]> _images;
    public IReadOnlyList<GameIdentityEvidence> Evidence { get; }
    public static NxGlLocalMetadata Empty { get; } = new([], new(StringComparer.OrdinalIgnoreCase));

    private NxGlLocalMetadata(IReadOnlyList<GameIdentityEvidence> evidence, Dictionary<string, byte[]> images)
    { Evidence = evidence; _images = images; }

    public byte[]? Image(string id) => _images.TryGetValue(id, out var bytes) ? (byte[])bytes.Clone() : null;

    public static NxGlLocalMetadata Read(string? selection, IEnumerable<string> incompatibleRoots)
    {
        if (string.IsNullOrWhiteSpace(selection)) return Empty;
        if (!Path.IsPathFullyQualified(selection)) throw new InvalidDataException("Expected absolute NxEmu root.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selection));
        if (OperatingSystem.IsWindows() && (root.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(root)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)))
            throw new IOException("NxEmu metadata must be on a local drive.");
        PresentationPaths.RequireSeparate(root, incompatibleRoots);
        if (!SharedGameMetadataFiles.RequireOptionalDirectory(root)) return Empty;
        // Standard data directory or explicitly selected portable installation.
        if (!SharedGameMetadataFiles.RequireOptionalDirectory(Path.Combine(root, "nand")))
        {
            root = Path.Combine(root, "user");
            if (!SharedGameMetadataFiles.RequireOptionalDirectory(Path.Combine(root, "nand"))) return Empty;
        }
        var path = Path.Combine(root, "cache", "game_list.bin");
        if (!SharedGameMetadataFiles.RequireOptionalRegularFile(path)) return Empty;
        return FromSnapshot(NxGlCacheReader.Read(path));
    }

    public static NxGlLocalMetadata FromSnapshot(NxGlSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // Only the verified DNSP program type is admitted for now. Additional-content
        // records, NROs, unknown status values and update presentation are not identities.
        var eligible = snapshot.Files.Where(f => f.IsGame &&
                string.Equals(Path.GetExtension(f.SourcePath), ".dnsp", StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => f.Programs).Where(p => p.Type == 5 && p.IdStatus == 0 &&
                p.RelatedIdsStatus == 0 && p.TitleStatus == 0 &&
                (p.TitleId & 0xFFFF000000000000UL) == 0x0100000000000000UL &&
                (p.TitleId & 0xFFFUL) == 0 && p.RelatedIds.Contains(p.TitleId) &&
                !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length <= 512 && !p.Name.Any(char.IsControl))
            .ToArray();
        var evidence = SharedGameCatalogStore.Normalize(eligible.Select(p => new GameIdentityEvidence(
            p.TitleId.ToString("X16"), p.Name, Source, GameIdentityEvidenceKind.ValidatedMetadata)));
        var images = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in eligible.GroupBy(p => p.TitleId))
        {
            // Never pick arbitrarily among contradictory titles or different native images.
            if (group.Select(p => p.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) continue;
            var valid = group.Where(p => p.HasBoundedBaseJpeg).Select(p => p.Image).ToArray();
            if (valid.Length != 0 && valid.All(b => b.AsSpan().SequenceEqual(valid[0])))
                images.Add(group.Key.ToString("X16"), (byte[])valid[0].Clone());
        }
        return new(Array.AsReadOnly(evidence), images);
    }
}
