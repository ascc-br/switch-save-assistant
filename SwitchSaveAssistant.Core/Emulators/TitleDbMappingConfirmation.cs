namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Plans an additive, explicitly reviewed batch. No network, filesystem or save writes.</summary>
public static class TitleDbMappingConfirmation
{
    public const int MaxBatch = 100;

    public static IReadOnlyList<NxEmuFolderGameMapping> Plan(IEnumerable<TitleDbSnapshot> sources,
        IEnumerable<string> names, IEnumerable<GameIdentityEvidence> evidence,
        IEnumerable<NxEmuFolderGameMapping> manual, IEnumerable<NxEmuFolderGameMapping> selected)
    {
        var gameNames = names.ToArray();
        var localEvidence = evidence.ToArray();
        var previous = NxEmuFolderCatalogService.ValidateMappings(manual);
        var requested = NxEmuFolderCatalogService.ValidateMappings(selected);
        if (requested.Length == 0 || requested.Length > MaxBatch)
            throw new InvalidDataException("Invalid confirmation batch size.");
        var resolver = new SharedGameIdentityService();
        var before = resolver.Resolve(gameNames, localEvidence, previous);
        var rows = TitleDbRegionalCoverage.Analyze(sources, before, previous);
        foreach (var mapping in requested)
        {
            var row = rows.SingleOrDefault(r => string.Equals(r.Local.GameName, mapping.GameName, StringComparison.OrdinalIgnoreCase));
            if (row is null || row.State != TitleDbCoverageState.UniqueCandidate || row.DistinctIds != 1 ||
                !string.Equals(row.Candidates[0].Game.TitleId, mapping.TitleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Candidate no longer eligible: " + mapping.GameName);
        }
        var updated = NxEmuFolderCatalogService.ValidateMappings(previous.Concat(requested));
        var after = resolver.Resolve(gameNames, localEvidence, updated);
        foreach (var mapping in requested)
            if (!after.Games.Any(g => g.State == FolderGameIdentityState.ManualConfirmed &&
                string.Equals(g.GameName, mapping.GameName, StringComparison.OrdinalIgnoreCase) && g.TitleId == mapping.TitleId))
                throw new InvalidDataException("Confirmation conflicts with local evidence: " + mapping.GameName);
        // A new manual mapping must not invalidate any previously effective pair.
        if (before.EffectiveMappings.Any(m => !after.EffectiveMappings.Contains(m)))
            throw new InvalidDataException("Confirmation would invalidate a local mapping.");
        return updated;
    }
}
