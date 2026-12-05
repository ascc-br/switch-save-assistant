using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class TitleDbFolderCoverageTests
{
    private const string Id = "01006F8002326000";
    private const string Other = "010082400BCC6000";
    private static TitleDbGameRecord Record(string key, string id, string name, bool? demo = false) =>
        new(key, id, name, demo, false);
    private static TitleDbSnapshot Snapshot(params TitleDbGameRecord[] games) =>
        new(TitleDbSnapshot.CurrentSchema, TitleDbRegion.Brazil, DateTimeOffset.UtcNow, games.Length, games);
    private static SharedGameIdentityResult Local(string[] names, GameIdentityEvidence[]? evidence = null,
        NxEmuFolderGameMapping[]? manual = null) => new SharedGameIdentityService().Resolve(names, evidence ?? [], manual ?? []);

    [Fact] public void UniqueNormalizedNameIsOnlyCandidate()
    {
        var local = Local(["Animal Crossing New Horizons"]);
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Animal Crossing™: New Horizons")), local, []));
        Assert.Equal(TitleDbCoverageState.UniqueCandidate, row.State);
        Assert.Equal(Id, Assert.Single(row.Candidates).TitleId);
        Assert.Empty(local.EffectiveMappings);
    }

    [Fact] public void RetainsOtherEditionsEvenWhenOnlyOneNameMatched()
    {
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Animal Crossing"),
            Record("2", Id, "Animal Crossing Nintendo Switch 2 Edition")), Local(["Animal Crossing"]), []));
        Assert.Equal(TitleDbCoverageState.UniqueCandidate, row.State);
        Assert.Equal(2, row.Candidates.Count);
        Assert.All(row.Candidates, candidate => Assert.Equal(Id, candidate.TitleId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void OtherEditionWithDemoOrUnknownFlagStillRequiresReview(bool? demo)
    {
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game"),
            Record("2", Id, "Game Edition", demo)), Local(["Game"]), []));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(2, row.Candidates.Count);
    }

    [Fact] public void SameNameWithDifferentIdsRequiresReview()
    {
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game"), Record("2", Other, "Game")), Local(["Game"]), []));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(2, row.Candidates.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void DemoOrUnknownDemoFlagRequiresReview(bool? demo)
    {
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game", demo)), Local(["Game"]), []));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
    }

    [Fact] public void ExistingManualMappingIsNotOverridden()
    {
        NxEmuFolderGameMapping[] manual = [new("Game", Id)];
        var local = Local(["Game"], manual: manual);
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Other, "Game")), local, manual));
        Assert.Equal(TitleDbCoverageState.Existing, row.State);
        Assert.Equal(Id, row.Local.TitleId);
        Assert.Empty(row.Candidates);
    }

    [Fact] public void ReservedManualIdForMissingDirectoryBlocksCandidate()
    {
        NxEmuFolderGameMapping[] manual = [new("Absent Game", Id)];
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game")), Local(["Game"], manual: manual), manual));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
    }

    [Fact] public void AutomaticIdIsAlsoReserved()
    {
        var local = Local(["Existing", "New Name"], [new(Id, "Existing", "local", GameIdentityEvidenceKind.ValidatedMetadata)]);
        var rows = TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "New Name")), local, []);
        Assert.Equal(TitleDbCoverageState.Existing, rows.Single(r => r.Local.GameName == "Existing").State);
        Assert.Equal(TitleDbCoverageState.ReviewRequired, rows.Single(r => r.Local.GameName == "New Name").State);
    }

    [Fact] public void LocalAmbiguityDoesNotBecomeUniqueCandidate()
    {
        var local = Local(["Game"], [new(Id, "Game", "local1", GameIdentityEvidenceKind.ValidatedMetadata),
            new(Other, "Game", "local2", GameIdentityEvidenceKind.ValidatedMetadata)]);
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game")), local, []));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
    }

    [Fact] public void NoExactNormalizedNameDoesNotGuess()
    {
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game 2")), Local(["Game"]), []));
        Assert.Equal(TitleDbCoverageState.NoMatch, row.State);
        Assert.Empty(row.Candidates);
    }

    [Fact] public void DifferentFolderSpellingsClaimingSameIdRequireReview()
    {
        var rows = TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Game: Name")), Local(["Game Name", "Game - Name"]), []);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State));
    }

    [Fact] public void ConflictingManualMappingWithoutNameMatchStillNeedsReview()
    {
        NxEmuFolderGameMapping[] manual = [new("Game", Id)];
        var local = Local(["Game"], [new(Other, "Game", "local", GameIdentityEvidenceKind.ValidatedMetadata)], manual);
        var row = Assert.Single(TitleDbFolderCoverage.Analyze(Snapshot(Record("1", Id, "Different Name")), local, manual));
        Assert.Equal(TitleDbCoverageState.ReviewRequired, row.State);
        Assert.Equal(Id, Assert.Single(row.Candidates).TitleId);
    }
}
