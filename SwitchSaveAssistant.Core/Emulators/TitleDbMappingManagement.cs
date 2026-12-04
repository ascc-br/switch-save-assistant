namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Plans one explicitly reviewed manual identity change. No I/O.</summary>
public static class TitleDbMappingManagement
{
    public static IReadOnlyList<NxEmuFolderGameMapping> Plan(IEnumerable<TitleDbSnapshot> sources,
        IEnumerable<string> names, IEnumerable<GameIdentityEvidence> evidence,
        IEnumerable<NxEmuFolderGameMapping> manual, string gameName, string? newTitleId)
    {
        var gameNames = names.ToArray();
        var localEvidence = evidence.ToArray();
        var previous = NxEmuFolderCatalogService.ValidateMappings(manual);
        var comparer = StringComparer.OrdinalIgnoreCase;
        var resolver = new SharedGameIdentityService();
        var before = resolver.Resolve(gameNames, localEvidence, previous);
        var row = before.Games.SingleOrDefault(g => comparer.Equals(g.GameName, gameName))
            ?? throw new InvalidDataException("Game directory no longer present.");
        var existing = previous.SingleOrDefault(m => comparer.Equals(m.GameName, gameName));
        if (existing is null && row.State == FolderGameIdentityState.Automatic)
            throw new InvalidDataException("Automatic identity cannot be edited or removed here.");
        var remaining = previous.Where(m => !comparer.Equals(m.GameName, gameName));
        NxEmuFolderGameMapping[] updated;
        if (newTitleId is null)
        {
            if (existing is null) throw new InvalidDataException("No manual mapping to remove.");
            updated = remaining.ToArray();
        }
        else
        {
            var requested = NxEmuFolderCatalogService.ValidateMappings([new(row.GameName, newTitleId)]).Single();
            if (requested.TitleId == "0000000000000000" || comparer.Equals(existing?.TitleId, requested.TitleId))
                throw new InvalidDataException("Invalid or unchanged Title ID.");
            var coverage = TitleDbRegionalCoverage.Analyze(sources, before, previous)
                .Single(r => comparer.Equals(r.Local.GameName, gameName));
            // For a new mapping with external candidates, require one of the displayed IDs.
            // The operator must verify the actual native save identity independently.
            if (existing is null && coverage.Candidates.Count > 0 &&
                !coverage.Candidates.Any(c => comparer.Equals(c.Game.TitleId, requested.TitleId)))
                throw new InvalidDataException("Title ID was not among the reviewed candidates.");
            updated = NxEmuFolderCatalogService.ValidateMappings(remaining.Append(requested));
        }
        var after = resolver.Resolve(gameNames, localEvidence, updated);
        if (newTitleId is not null && !after.Games.Any(g => comparer.Equals(g.GameName, gameName) &&
            g.State == FolderGameIdentityState.ManualConfirmed && comparer.Equals(g.TitleId, newTitleId)))
            throw new InvalidDataException("Identity conflicts with trusted local evidence.");
        if (before.EffectiveMappings.Any(m => !comparer.Equals(m.GameName, gameName) && !after.EffectiveMappings.Contains(m)))
            throw new InvalidDataException("Change would invalidate another effective identity.");
        return updated;
    }
}
