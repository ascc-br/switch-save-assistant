using System.Text;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Classifies the evidence, not the emulator that supplied it.</summary>
public enum GameIdentityEvidenceKind
{
    Suggestion,
    ValidatedMetadata,
    ConfirmedCatalog
}

public sealed record GameIdentityEvidence(
    string TitleId, string Name, string Source, GameIdentityEvidenceKind Kind,
    IReadOnlyList<string>? Aliases = null, string? IconPath = null);

public enum FolderGameIdentityState
{
    Unknown,
    Suggestion,
    Automatic,
    ManualConfirmed,
    Ambiguous,
    ManualConflict
}

public sealed record FolderGameIdentityResolution(
    string GameName, FolderGameIdentityState State, string? TitleId,
    IReadOnlyList<GameIdentityEvidence> Evidence);

public sealed record SharedGameIdentityResult(IReadOnlyList<FolderGameIdentityResolution> Games)
{
    // An explicit allow-list: suggestions and conflicts never become comparison pairs.
    public IReadOnlyList<NxEmuFolderGameMapping> EffectiveMappings => Games
        .Where(g => g.State is FolderGameIdentityState.Automatic or FolderGameIdentityState.ManualConfirmed)
        .Select(g => new NxEmuFolderGameMapping(g.GameName, g.TitleId!)).ToArray();
}

/// <summary>
/// Resolves game identities from supplied evidence. No filesystem access, network access,
/// persistence, profile resolution or save modification. Adapters must validate provenance
/// before classifying metadata as trusted. A filename guess is only a suggestion.
/// </summary>
public sealed class SharedGameIdentityService
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public SharedGameIdentityResult Resolve(
        IEnumerable<string> folderGameNames,
        IEnumerable<GameIdentityEvidence> evidence,
        IEnumerable<NxEmuFolderGameMapping> manualMappings)
    {
        ArgumentNullException.ThrowIfNull(folderGameNames);
        ArgumentNullException.ThrowIfNull(evidence);
        var manual = NxEmuFolderCatalogService.ValidateMappings(manualMappings);
        var manualByName = manual.ToDictionary(m => m.GameName, Comparer);
        var reservedIds = manual.Select(m => m.TitleId).ToHashSet(Comparer);
        var names = folderGameNames.Select(ValidateDirectoryName).Distinct(Comparer)
            .OrderBy(n => n, Comparer).ToArray();
        var entries = evidence.Select(ValidateEvidence).ToArray();
        var byId = entries.ToLookup(e => e.TitleId, Comparer);
        var conflictingIds = byId.Where(group => HasTitleConflict(group))
            .Select(group => group.Key).ToHashSet(Comparer);
        var rows = new List<FolderGameIdentityResolution>();
        var claims = new List<(string Name, string Id)>();
        foreach (var name in names)
        {
            var normalized = NormalizeName(name);
            GameIdentityEvidence[] matching = normalized.Length == 0 ? [] : entries.Where(e => Names(e).Contains(normalized, Comparer)).ToArray();
            var trustedIds = matching.Where(IsTrusted).Select(e => e.TitleId).Distinct(Comparer).ToArray();
            if (manualByName.TryGetValue(name, out var confirmed))
            {
                var conflict = trustedIds.Any(id => !Comparer.Equals(id, confirmed.TitleId)) ||
                    conflictingIds.Contains(confirmed.TitleId);
                rows.Add(new(name, conflict ? FolderGameIdentityState.ManualConflict : FolderGameIdentityState.ManualConfirmed,
                    confirmed.TitleId, RelevantEvidence(matching, byId, confirmed.TitleId)));
                continue;
            }
            claims.AddRange(trustedIds.Select(id => (name, id)));
            if (trustedIds.Length == 0)
            {
                rows.Add(new(name, matching.Length == 0 ? FolderGameIdentityState.Unknown : FolderGameIdentityState.Suggestion,
                    null, matching));
                continue;
            }
            var id = trustedIds.Length == 1 ? trustedIds[0] : null;
            var ambiguous = id is null || conflictingIds.Contains(id) || reservedIds.Contains(id);
            rows.Add(new(name, ambiguous ? FolderGameIdentityState.Ambiguous : FolderGameIdentityState.Automatic,
                ambiguous ? null : id, RelevantEvidence(matching, byId, id)));
        }

        // Distinct directory names (including aliases of the same title) must not both
        // map to one Title ID. Identical names across Folder categories are intentionally
        // grouped here; the existing save comparison detects duplicate payloads later.
        var duplicates = claims.GroupBy(c => c.Id, Comparer)
            .Where(g => g.Select(c => c.Name).Distinct(Comparer).Count() > 1)
            .Select(g => g.Key).ToHashSet(Comparer);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].State == FolderGameIdentityState.Automatic && duplicates.Contains(rows[i].TitleId!))
                rows[i] = rows[i] with { State = FolderGameIdentityState.Ambiguous, TitleId = null };

        // Validate the final comparison candidates against the existing Folder contract.
        var result = new SharedGameIdentityResult(rows.ToArray());
        _ = NxEmuFolderCatalogService.ValidateMappings(result.EffectiveMappings);
        return result;
    }

    private static GameIdentityEvidence[] RelevantEvidence(GameIdentityEvidence[] matching,
        ILookup<string, GameIdentityEvidence> byId, string? selectedId)
    {
        var ids = matching.Select(e => e.TitleId).ToHashSet(Comparer);
        if (selectedId is not null) ids.Add(selectedId);
        return ids.OrderBy(id => id, Comparer).SelectMany(id => byId[id]).ToArray();
    }

    // Different names for one ID are not silently merged. An explicit alias on a trusted
    // entry can explain alternate names. Require all trusted entries to agree pairwise;
    // indirect alias chains alone are not sufficient to authorize a comparison.
    private static bool HasTitleConflict(IEnumerable<GameIdentityEvidence> evidence)
    {
        var sets = evidence.Where(IsTrusted).Select(e => Names(e).ToHashSet(Comparer)).ToArray();
        for (var i = 0; i < sets.Length; i++)
            for (var j = i + 1; j < sets.Length; j++)
                if (!sets[i].Overlaps(sets[j])) return true;
        return false;
    }

    private static bool IsTrusted(GameIdentityEvidence evidence) =>
        evidence.Kind is GameIdentityEvidenceKind.ValidatedMetadata or GameIdentityEvidenceKind.ConfirmedCatalog;

    private static IEnumerable<string> Names(GameIdentityEvidence evidence) =>
        new[] { evidence.Name }.Concat(evidence.Aliases ?? []).Select(NormalizeName).Where(n => n.Length > 0);

    // Windows directories cannot contain a colon. Allow that separator, spacing and
    // trademark-only differences; do not strip other punctuation, accents or editions.
    // Apply the same key to all claims so normalization collisions remain ambiguous.
    private static string NormalizeName(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value.Normalize(NormalizationForm.FormC))
        {
            if (c is '\u2122' or '\u00ae' or '\u00a9') continue;
            builder.Append(c == ':' || char.IsWhiteSpace(c) ? ' ' : c);
        }
        return string.Join(" ", builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ValidateDirectoryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(['/', '\\', ':']) >= 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Expected an exact Folder game directory name, not a path.");
        return name;
    }

    private static GameIdentityEvidence ValidateEvidence(GameIdentityEvidence evidence)
    {
        if (evidence is null || evidence.TitleId is null || evidence.TitleId.Length != 16 ||
            !evidence.TitleId.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(evidence.Name) ||
            string.IsNullOrWhiteSpace(evidence.Source) || !Enum.IsDefined(evidence.Kind) ||
            (evidence.Aliases?.Any(string.IsNullOrWhiteSpace) ?? false))
            throw new InvalidDataException("Invalid game identity evidence.");
        return evidence with { TitleId = evidence.TitleId.ToUpperInvariant(), Aliases = evidence.Aliases?.ToArray() };
    }
}
