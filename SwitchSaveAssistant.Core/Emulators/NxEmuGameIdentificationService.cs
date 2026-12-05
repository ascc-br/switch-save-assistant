namespace SwitchSaveAssistant.Core.Emulators;

public sealed record NxEmuGameIdentificationResult(
    NxEmuFolderCatalog? Folder,
    SharedGameIdentityResult Identity,
    IReadOnlyList<NxEmuFolderGameMapping> ManualMappings,
    IReadOnlyList<GameIdentityEvidence> Evidence)
{
    public IReadOnlyList<string> IconCacheDirectories { get; init; } = [];
    public NxGlLocalMetadata NativeMetadata { get; init; } = NxGlLocalMetadata.Empty;

    public string? GameName(string titleId)
    {
        var manual = Identity.EffectiveMappings.FirstOrDefault(m =>
            string.Equals(m.TitleId, titleId, StringComparison.OrdinalIgnoreCase));
        if (manual is not null) return manual.GameName;
        var names = Evidence.Where(e => string.Equals(e.TitleId, titleId, StringComparison.OrdinalIgnoreCase) &&
                e.Kind is GameIdentityEvidenceKind.ValidatedMetadata or GameIdentityEvidenceKind.ConfirmedCatalog)
            .Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        // Display only unambiguous names even for games without a Folder counterpart.
        return names.Length == 1 ? names[0] : null;
    }
}

/// <summary>Combines local metadata and per-Folder manual mappings without modifying save payloads.
/// A collection or catalog error is propagated: never authorize pairs from a partial read.</summary>
public sealed class NxEmuGameIdentificationService
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private readonly NxEmuFolderMappingStore _mappings;
    private readonly string? _catalogDirectory;

    public NxEmuGameIdentificationService(NxEmuFolderMappingStore? mappings = null, string? catalogDirectory = null)
    {
        _mappings = mappings ?? new();
        _catalogDirectory = catalogDirectory;
    }

    public NxEmuGameIdentificationResult Read(string? folderRoot, string? nxRoot,
        string? configuredEdenRoot, string standardEdenRoot, IEnumerable<string>? additionalProtectedRoots = null, bool persistEvidence = true)
    {
        var saveRoots = new[] { folderRoot, nxRoot }.Concat(additionalProtectedRoots ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Normalize(p!)).Distinct(Comparer).ToArray();
        var configured = ResolveEdenDataRoot(configuredEdenRoot);
        var standard = Normalize(standardEdenRoot);
        var edenRoots = new[] { configured, ResolveEdenDataRoot(standard) }.OfType<string>().Distinct(Comparer).ToArray();
        if (edenRoots.Any(eden => saveRoots.Any(save => Overlaps(eden, save))))
            throw new InvalidDataException("Eden metadata and active save roots must be separate directory trees.");
        var protectedRoots = saveRoots.Concat(edenRoots).Append(standard)
            .Concat(string.IsNullOrWhiteSpace(configuredEdenRoot) ? [] : new[] { Normalize(configuredEdenRoot) })
            .Distinct(Comparer).ToArray();

        // Discover the Folder and validate the manual document before persisting evidence.
        IReadOnlyList<NxEmuFolderGameMapping> manual = folderRoot is null ? [] : _mappings.Load(folderRoot);
        var discovered = folderRoot is null ? null : new NxEmuFolderCatalogService().Read(folderRoot, []);
        var store = new SharedGameCatalogStore(protectedRoots, _catalogDirectory);
        if (nxRoot is not null && folderRoot is not null && Overlaps(Normalize(nxRoot), Normalize(folderRoot)))
            throw new InvalidDataException("NxEmu metadata and Folder must be separate directory trees.");
        var native = NxGlLocalMetadata.Read(nxRoot, edenRoots.Concat(saveRoots.Where(p =>
            nxRoot is null || !Comparer.Equals(p, Normalize(nxRoot)))));
        var localEvidence = persistEvidence ? store.RefreshEdenEvidence(edenRoots, saveRoots)
            : SharedGameCatalogStore.Normalize(store.Load().Concat(new EdenGameEvidenceCollector().Collect(edenRoots)));
        var evidence = SharedGameCatalogStore.Normalize(localEvidence.Concat(native.Evidence));
        var identity = new SharedGameIdentityService().Resolve(
            discovered?.Games.Select(g => g.GameName) ?? [], evidence, manual);
        var byName = identity.EffectiveMappings.ToDictionary(m => m.GameName, m => m.TitleId, Comparer);
        // Bind the already-discovered candidates, not a second directory enumeration.
        var folder = discovered is null ? null : new NxEmuFolderCatalog(discovered.Games.Select(game =>
        {
            if (!byName.TryGetValue(game.GameName, out var id)) return game;
            return game with { TitleId = id, IdentifiedSaves = game.ProfilePaths.Select(path =>
                new NxEmuFolderSaveEntry(id, Path.GetFileName(path), path)).ToArray() };
        }).ToArray());
        return new(folder, identity, manual, evidence)
        { IconCacheDirectories = edenRoots.Select(root => Path.Combine(root, "cache", "game_list")).ToArray(), NativeMetadata = native };
    }

    /// <summary>Recognizes the existing Eden data, portable, NAND, save and account-slot selections.
    /// Missing roots are normal (cached metadata remains usable). No recursive search.</summary>
    public static string? ResolveEdenDataRoot(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) return null;
        var root = Normalize(selection);
        if (!SharedGameMetadataFiles.RequireOptionalDirectory(root)) return null;
        var directory = new DirectoryInfo(root);
        if (Comparer.Equals(directory.Name, "0000000000000000") && Comparer.Equals(directory.Parent?.Name, "save"))
            directory = directory.Parent!;
        if (Comparer.Equals(directory.Name, "save") && Comparer.Equals(directory.Parent?.Name, "user") &&
            Comparer.Equals(directory.Parent?.Parent?.Name, "nand"))
            directory = directory.Parent!.Parent!;
        if (Comparer.Equals(directory.Name, "nand") && directory.Parent is not null)
            directory = directory.Parent;
        foreach (var candidate in new[] { directory.FullName, Path.Combine(directory.FullName, "user") })
        {
            if (!SharedGameMetadataFiles.RequireOptionalDirectory(candidate)) continue;
            if (SharedGameMetadataFiles.RequireOptionalDirectory(Path.Combine(candidate, "nand")) ||
                SharedGameMetadataFiles.RequireOptionalDirectory(Path.Combine(candidate, "cache", "game_list")) ||
                SharedGameMetadataFiles.RequireOptionalRegularFile(Path.Combine(candidate, "config", "qt-config.ini")) ||
                SharedGameMetadataFiles.RequireOptionalRegularFile(Path.Combine(candidate, "log", "eden_log.txt")))
                return Normalize(candidate);
        }
        return null;
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Overlaps(string a, string b) => Contains(a, b) || Contains(b, a);
    private static bool Contains(string parent, string child) => Comparer.Equals(parent, child) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
}
