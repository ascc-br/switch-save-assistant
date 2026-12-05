namespace SwitchSaveAssistant.Core.Emulators;

public enum TitleDbCoverageState { Existing, UniqueCandidate, ReviewRequired, NoMatch }

public sealed record TitleDbCoverageRow(FolderGameIdentityResolution Local,
    TitleDbCoverageState State, IReadOnlyList<TitleDbGameRecord> Candidates);

/// <summary>Read-only report. An external candidate is never an effective mapping.
/// Retain all editions for candidate IDs, even when only one edition matched the name.</summary>
public static class TitleDbFolderCoverage
{
    public static IReadOnlyList<TitleDbCoverageRow> Analyze(TitleDbSnapshot snapshot,
        SharedGameIdentityResult local, IEnumerable<NxEmuFolderGameMapping> manualMappings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(manualMappings);
        snapshot.Validate(snapshot.Region);
        var comparer = StringComparer.OrdinalIgnoreCase;
        var reserved = local.EffectiveMappings.Concat(manualMappings).Select(m => m.TitleId).ToHashSet(comparer);
        var byId = snapshot.Games.ToLookup(g => g.TitleId, comparer);
        var rows = new List<TitleDbCoverageRow>();
        foreach (var game in local.Games)
        {
            if (game.State is FolderGameIdentityState.Automatic or FolderGameIdentityState.ManualConfirmed)
            {
                rows.Add(new(game, TitleDbCoverageState.Existing, []));
                continue;
            }
            var ids = snapshot.FindNameCandidates(game.GameName).Select(g => g.TitleId).ToHashSet(comparer);
            // A conflicting manual ID is relevant even if its commercial name differs.
            if (game.State == FolderGameIdentityState.ManualConflict && game.TitleId is not null)
                ids.Add(game.TitleId);
            var candidates = ids.Order(comparer).SelectMany(id => byId[id]).ToArray();
            var blocked = game.State is FolderGameIdentityState.Ambiguous or FolderGameIdentityState.ManualConflict;
            var state = blocked ? TitleDbCoverageState.ReviewRequired : candidates.Length == 0 ? TitleDbCoverageState.NoMatch :
                candidates.Select(c => c.TitleId).Distinct(comparer).Count() != 1 ||
                candidates.Any(c => c.IsDemo != false) || reserved.Contains(candidates[0].TitleId) ||
                game.Evidence.Any(e => !comparer.Equals(e.TitleId, candidates[0].TitleId))
                    ? TitleDbCoverageState.ReviewRequired : TitleDbCoverageState.UniqueCandidate;
            rows.Add(new(game, state, candidates));
        }
        // Distinct Folder names claiming the same candidate ID require review, even if
        // one of the claims was already ambiguous. Never choose one by traversal order.
        var collisions = rows.SelectMany(r => r.Candidates.Select(c => (r.Local.GameName, c.TitleId)))
            .GroupBy(c => c.TitleId, comparer)
            .Where(g => g.Select(c => c.GameName).Distinct(comparer).Count() > 1)
            .Select(g => g.Key).ToHashSet(comparer);
        return rows.Select(r => r.State == TitleDbCoverageState.UniqueCandidate &&
            r.Candidates.Any(c => collisions.Contains(c.TitleId))
                ? r with { State = TitleDbCoverageState.ReviewRequired } : r).ToArray();
    }
}
