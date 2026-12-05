namespace SwitchSaveAssistant.Core.Emulators;

public sealed record RegionalTitleDbCandidate(TitleDbRegion Region, TitleDbGameRecord Game);

public sealed record RegionalTitleDbRow(FolderGameIdentityResolution Local,
    TitleDbCoverageState State, IReadOnlyList<RegionalTitleDbCandidate> Candidates)
{
    public int DistinctIds => Candidates.Select(c => c.Game.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public int DistinctRecords => Candidates.Select(c => (c.Game.TitleId, c.Game.SourceRecordId)).Distinct().Count();

    // Preview only: an unambiguous local export can supply an image even without
    // a regional index. This property never participates in mapping confirmation.
    public string? LocalExportPreviewTitleId
    {
        get
        {
            if (Local.State != FolderGameIdentityState.Suggestion || Candidates.Count != 0 ||
                !Local.Evidence.Any(e => e.Source is LocalGameMetadataImport.Source or RomConvertoMetadataReader.EvidenceSource)) return null;
            var ids = Local.Evidence.Select(e => e.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return ids.Length == 1 ? ids[0] : null;
        }
    }
}

/// <summary>Combines regional suggestions without promoting them to effective mappings.
/// The same NSU record in two regions is not a second edition. Preserve regional variants,
/// and treat inconsistent IDs or demo flags conservatively.</summary>
public static class TitleDbRegionalCoverage
{
    public static IReadOnlyList<RegionalTitleDbRow> Analyze(IEnumerable<TitleDbSnapshot> snapshots,
        SharedGameIdentityResult local, IEnumerable<NxEmuFolderGameMapping> manualMappings)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(manualMappings);
        var sources = snapshots.ToArray();
        if (sources.Select(s => s.Region).Distinct().Count() != sources.Length)
            throw new ArgumentException("Duplicate regional snapshots.", nameof(snapshots));
        foreach (var source in sources) source.Validate(source.Region);
        var comparer = StringComparer.OrdinalIgnoreCase;
        var reserved = local.EffectiveMappings.Concat(manualMappings).Select(m => m.TitleId).ToHashSet(comparer);
        var records = sources.SelectMany(s => s.Games.Select(g => new RegionalTitleDbCandidate(s.Region, g))).ToArray();
        var byId = records.ToLookup(c => c.Game.TitleId, comparer);
        var byRecord = records.ToLookup(c => c.Game.SourceRecordId, StringComparer.Ordinal);
        var rows = new List<RegionalTitleDbRow>();
        foreach (var game in local.Games)
        {
            if (game.State is FolderGameIdentityState.Automatic or FolderGameIdentityState.ManualConfirmed)
            {
                rows.Add(new(game, TitleDbCoverageState.Existing, []));
                continue;
            }
            var ids = sources.SelectMany(s => s.FindNameCandidates(game.GameName)).Select(g => g.TitleId).ToHashSet(comparer);
            if (game.State == FolderGameIdentityState.ManualConflict && game.TitleId is not null) ids.Add(game.TitleId);
            // Include all editions of matched IDs and all variants of their source records.
            // An inconsistent source record must not become a unique candidate.
            var candidates = ids.SelectMany(id => byId[id])
                .SelectMany(c => byRecord[c.Game.SourceRecordId]).Distinct()
                .OrderBy(c => c.Game.TitleId, comparer).ThenBy(c => c.Game.SourceRecordId, StringComparer.Ordinal)
                .ThenBy(c => c.Region).ToArray();
            var blocked = game.State is FolderGameIdentityState.Ambiguous or FolderGameIdentityState.ManualConflict;
            var row = new RegionalTitleDbRow(game, TitleDbCoverageState.ReviewRequired, candidates);
            // Multiple commercial records for one ID do not imply distinct save identities.
            // Every regional variant must still be explicitly non-demo.
            var state = blocked ? TitleDbCoverageState.ReviewRequired : candidates.Length == 0 ? TitleDbCoverageState.NoMatch :
                row.DistinctIds != 1 || candidates.Any(c => c.Game.IsDemo != false) ||
                reserved.Contains(candidates[0].Game.TitleId) || game.Evidence.Any(e => !comparer.Equals(e.TitleId, candidates[0].Game.TitleId))
                    ? TitleDbCoverageState.ReviewRequired : TitleDbCoverageState.UniqueCandidate;
            rows.Add(row with { State = state });
        }
        var collisions = rows.SelectMany(r => r.Candidates.Select(c => (r.Local.GameName, c.Game.TitleId)))
            .GroupBy(c => c.TitleId, comparer).Where(g => g.Select(c => c.GameName).Distinct(comparer).Count() > 1)
            .Select(g => g.Key).ToHashSet(comparer);
        return rows.Select(r => r.State == TitleDbCoverageState.UniqueCandidate && r.Candidates.Any(c => collisions.Contains(c.Game.TitleId))
            ? r with { State = TitleDbCoverageState.ReviewRequired } : r).ToArray();
    }
}
