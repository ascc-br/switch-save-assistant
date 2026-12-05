using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class TitleDbRegionalCoverageTests
{
    private const string A = "01006F8002326000", B = "010082400BCC6000";
    private static TitleDbGameRecord R(string key, string id, string name, bool? demo = false) => new(key, id, name, demo, false);
    private static TitleDbSnapshot S(TitleDbRegion region, params TitleDbGameRecord[] records) =>
        new(1, region, DateTimeOffset.UtcNow, records.Length, records);
    private static SharedGameIdentityResult L(string[] names, NxEmuFolderGameMapping[]? manual = null) =>
        new SharedGameIdentityService().Resolve(names, [], manual ?? []);
    private static IReadOnlyList<RegionalTitleDbRow> Analyze(string[] names, params TitleDbSnapshot[] sources) =>
        TitleDbRegionalCoverage.Analyze(sources, L(names), []);

    [Fact] public void SameRecordAcrossRegionsIsOneCandidateAndKeepsProvenance()
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("1", A, "Localized Name"))));
        Assert.Equal(TitleDbCoverageState.UniqueCandidate, row.State);
        Assert.Equal(1, row.DistinctRecords);
        Assert.Equal(2, row.Candidates.Count);
    }
    [Fact] public void ComplementaryRegionalNamesAreFound()
    {
        var rows = Analyze(["First", "Second"], S(TitleDbRegion.Brazil, R("1", A, "First")),
            S(TitleDbRegion.UnitedStates, R("2", B, "Second")));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(TitleDbCoverageState.UniqueCandidate, r.State));
    }
    [Fact] public void EditionInOtherRegionKeepsUniqueIdentityEvenWithDifferentName()
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("2", A, "Game Edition 2"))));
        Assert.Equal(TitleDbCoverageState.UniqueCandidate, row.State);
        Assert.Equal(1, row.DistinctIds);
        Assert.Equal(2, row.DistinctRecords);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void OtherEditionWithDemoOrUnknownFlagStillRequiresReview(bool? demo)
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("2", A, "Game Edition", demo))));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(1, row.DistinctIds);
        Assert.Equal(2, row.DistinctRecords);
    }
    [Fact] public void SameNameDifferentIdsRequiresReview()
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("2", B, "Game"))));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(2, row.DistinctIds);
    }
    [Fact] public void SameSourceRecordWithConflictingIdsRequiresReview()
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("1", B, "Other Name"))));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(2, row.DistinctIds);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void ConflictingOrUnknownDemoFlagRequiresReview(bool? demo)
    {
        var row = Assert.Single(Analyze(["Game"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("1", A, "Game", demo))));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
    }
    [Fact] public void LocalMappingIsPreservedAndReservedAcrossRegions()
    {
        NxEmuFolderGameMapping[] manual = [new("Existing", A)];
        var local = L(["Existing", "New"], manual);
        var rows = TitleDbRegionalCoverage.Analyze([S(TitleDbRegion.UnitedStates, R("1", A, "New"))], local, manual);
        Assert.Equal(TitleDbCoverageState.Existing, rows.Single(r => r.Local.GameName == "Existing").State);
        Assert.Equal(TitleDbCoverageState.ReviewRequired, rows.Single(r => r.Local.GameName == "New").State);
        Assert.Single(local.EffectiveMappings);
    }
    [Fact] public void CrossRegionalAliasesCollideAcrossFolderNames()
    {
        var rows = Analyze(["Game", "Other Name"], S(TitleDbRegion.Brazil, R("1", A, "Game")),
            S(TitleDbRegion.UnitedStates, R("1", A, "Other Name")));
        Assert.All(rows, r => Assert.Equal(TitleDbCoverageState.ReviewRequired, r.State));
    }
    [Fact] public void NoIndexDoesNotInventCandidate()
    {
        var row = Assert.Single(Analyze(["Game"]));
        Assert.Equal(TitleDbCoverageState.NoMatch, row.State);
        Assert.Empty(row.Candidates);
    }
    [Fact] public void DuplicateRegionRejected()
    {
        var snapshot = S(TitleDbRegion.Brazil, R("1", A, "Game"));
        Assert.Throws<ArgumentException>(() => Analyze(["Game"], snapshot, snapshot));
    }
}
