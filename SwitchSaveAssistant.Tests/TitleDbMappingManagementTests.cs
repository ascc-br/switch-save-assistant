using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class TitleDbMappingManagementTests
{
    private const string A = "01006F8002326000", B = "010082400BCC6000", C = "0100152000022000";
    private static TitleDbGameRecord R(string nsu, string id, string name) => new(nsu, id, name, false, false);
    private static TitleDbSnapshot S(params TitleDbGameRecord[] records) => new(1, TitleDbRegion.Brazil, DateTimeOffset.UtcNow, records.Length, records);
    private static IReadOnlyList<NxEmuFolderGameMapping> Plan(string? id, NxEmuFolderGameMapping[]? manual = null,
        GameIdentityEvidence[]? evidence = null, TitleDbSnapshot[]? sources = null, string[]? names = null) =>
        TitleDbMappingManagement.Plan(sources ?? [], names ?? ["Game", "Other"], evidence ?? [], manual ?? [], "Game", id);

    [Fact] public void SameIdDifferentEditionsCanBeExplicitlyMapped()
    {
        Assert.Equal(new NxEmuFolderGameMapping("Game", A), Assert.Single(Plan(A, sources: [S(R("1", A, "Game"), R("2", A, "Game Edition"))])));
    }

    [Fact] public void ExplicitChoiceBetweenTwoIdsIsAllowed()
    {
        Assert.Equal(B, Assert.Single(Plan(B, sources: [S(R("1", A, "Game"), R("2", B, "Game"))])).TitleId);
    }

    [Fact] public void UnreviewedCandidateIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => Plan(C, sources: [S(R("1", A, "Game"), R("2", B, "Game"))]));
    }

    [Fact] public void NoMatchAcceptsExplicitNativeId()
    {
        Assert.Equal(A, Assert.Single(Plan(A.ToLowerInvariant())).TitleId);
    }

    [Theory]
    [InlineData("0000000000000000")]
    [InlineData("bad")]
    public void InvalidIdsRejected(string id) => Assert.Throws<InvalidDataException>(() => Plan(id));

    [Fact] public void EditPreservesUnrelatedAndAbsentMappings()
    {
        var result = Plan(B, [new("Game", A), new("Absent", C)]);
        Assert.Contains(new NxEmuFolderGameMapping("Game", B), result);
        Assert.Contains(new NxEmuFolderGameMapping("Absent", C), result);
        Assert.Equal(2, result.Count);
    }

    [Fact] public void ReservedIdCannotBeReused() => Assert.Throws<InvalidDataException>(() => Plan(A, [new("Absent", A)]));

    [Fact] public void AutomaticIdentityCannotBeOverridden() => Assert.Throws<InvalidDataException>(() =>
        Plan(B, evidence: [new(A, "Game", "test", GameIdentityEvidenceKind.ValidatedMetadata)]));

    [Fact] public void EditCannotContradictTrustedEvidence() => Assert.Throws<InvalidDataException>(() =>
        Plan(B, [new("Game", A)], [new(A, "Game", "test", GameIdentityEvidenceKind.ValidatedMetadata)]));

    [Fact] public void CannotStealOtherAutomaticIdentity() => Assert.Throws<InvalidDataException>(() =>
        Plan(A, evidence: [new(A, "Other", "test", GameIdentityEvidenceKind.ValidatedMetadata)]));

    [Fact] public void RemovalKeepsOtherMapping()
    {
        Assert.Equal(new NxEmuFolderGameMapping("Other", B), Assert.Single(Plan(null, [new("Game", A), new("Other", B)])));
    }

    [Fact] public void RemovalMayRestoreAutomaticIdentity()
    {
        GameIdentityEvidence[] evidence = [new(A, "Game", "test", GameIdentityEvidenceKind.ValidatedMetadata)];
        var updated = Plan(null, [new("Game", A)], evidence);
        Assert.Empty(updated);
        Assert.Equal(FolderGameIdentityState.Automatic, Assert.Single(new SharedGameIdentityService().Resolve(["Game"], evidence, updated).Games).State);
    }

    [Fact] public void RemovalRequiresManualMapping() => Assert.Throws<InvalidDataException>(() => Plan(null));

    [Fact] public void MissingDirectoryRejected() => Assert.Throws<InvalidDataException>(() => Plan(A, names: ["Other"]));

    [Fact] public void UnchangedMappingRejected() => Assert.Throws<InvalidDataException>(() => Plan(A, [new("Game", A)]));
}
