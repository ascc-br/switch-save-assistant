using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class TitleDbMappingConfirmationTests : IDisposable
{
    private const string A = "01006F8002326000", B = "010082400BCC6000", C = "0100152000022000";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("TitleDbConfirm-");
    private string Root => Path.Combine(_temp.FullName, "Folder");
    private string Storage => Path.Combine(_temp.FullName, "metadata");
    private static TitleDbGameRecord R(string nsu, string id, string name, bool? demo = false) => new(nsu, id, name, demo, false);
    private static TitleDbSnapshot S(params TitleDbGameRecord[] records) => new(1, TitleDbRegion.Brazil, DateTimeOffset.UtcNow, records.Length, records);
    private static IReadOnlyList<NxEmuFolderGameMapping> Plan(TitleDbSnapshot source, string[] names,
        NxEmuFolderGameMapping[] selected, NxEmuFolderGameMapping[]? manual = null, GameIdentityEvidence[]? evidence = null) =>
        TitleDbMappingConfirmation.Plan([source], names, evidence ?? [], manual ?? [], selected);

    [Fact] public void AdditiveBatchPreservesExistingAndAbsentManualMappings()
    {
        var result = Plan(S(R("1", A, "Game A"), R("2", B, "Game B")), ["Game A", "Game B"],
            [new("Game A", A), new("Game B", B)], [new("Absent", C)]);
        Assert.Equal(3, result.Count);
        Assert.Contains(new NxEmuFolderGameMapping("Absent", C), result);
        Assert.Contains(new NxEmuFolderGameMapping("Game A", A), result);
        Assert.Contains(new NxEmuFolderGameMapping("Game B", B), result);
    }

    [Fact] public void UnreviewedIdCannotBeConfirmed()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Game"], [new("Game", B)]));
    }

    [Fact] public void MissingGameCannotBeConfirmed()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Other"], [new("Game", A)]));
    }

    [Fact] public void MultipleEditionsOfOneIdAreEligibleForExplicitBatch()
    {
        var result = Plan(S(R("1", A, "Game"), R("2", A, "Game Edition"), R("3", B, "Other")),
            ["Game", "Other"], [new("Game", A), new("Other", B)]);
        Assert.Equal(2, result.Count);
        Assert.Contains(new NxEmuFolderGameMapping("Game", A), result);
        Assert.Contains(new NxEmuFolderGameMapping("Other", B), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void MultipleEditionsWithDemoOrUnknownFlagRemainIneligible(bool? demo)
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game"), R("2", A, "Game Edition", demo)),
            ["Game"], [new("Game", A)]));
    }

    [Fact] public void MultipleIdsAreNotEligibleForBatch()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game"), R("2", B, "Game")), ["Game"], [new("Game", A)]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void DemoOrUnknownDemoIsNotEligible(bool? demo)
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game", demo)), ["Game"], [new("Game", A)]));
    }

    [Fact] public void ExistingMappingCannotBeReplaced()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Game"], [new("Game", A)], [new("Game", B)]));
    }

    [Fact] public void ConflictingLocalSuggestionBlocksBatch()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Game"], [new("Game", A)],
            evidence: [new(B, "Game", "test", GameIdentityEvidenceKind.Suggestion)]));
    }

    [Fact] public void ConflictingTrustedMetadataForCandidateIdBlocksManualResolution()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Game"], [new("Game", A)],
            evidence: [new(A, "Different A", "test", GameIdentityEvidenceKind.ValidatedMetadata),
                new(A, "Different B", "test", GameIdentityEvidenceKind.ValidatedMetadata)]));
    }

    [Fact] public void CompareAndSaveRejectsStaleDocumentAndPreservesPayload()
    {
        var path = Path.Combine(Root, "Installed games", "Game", "Device");
        Directory.CreateDirectory(path);
        var payload = Path.Combine(path, "save.dat"); File.WriteAllText(payload, "original");
        var store = new NxEmuFolderMappingStore(Storage);
        store.Save(Root, [new("Game", A)]);
        Assert.Throws<InvalidOperationException>(() => store.SaveIfUnchanged(Root, [], [new("Game", B)]));
        Assert.Equal(A, Assert.Single(store.Load(Root)).TitleId);
        Assert.Equal("original", File.ReadAllText(payload));
        Assert.Empty(Directory.GetFiles(Storage, "*.bak"));
    }

    [Fact] public void CompareAndSaveBacksUpPreviousDocumentAndKeepsPayload()
    {
        var path = Path.Combine(Root, "Installed games", "Game", "Device");
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(Path.Combine(Root, "Installed games", "Second"));
        var payload = Path.Combine(path, "save.dat"); File.WriteAllText(payload, "original");
        var store = new NxEmuFolderMappingStore(Storage);
        store.Save(Root, [new("Game", A)]);
        var oldFile = Assert.Single(Directory.GetFiles(Storage, "*.json"));
        var previous = File.ReadAllBytes(oldFile);
        store.SaveIfUnchanged(Root, store.Load(Root), [new("Game", A), new("Second", B)], [Root]);
        Assert.Equal(2, store.Load(Root).Count);
        Assert.Equal(previous, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Storage, "*.bak"))));
        Assert.Equal("original", File.ReadAllText(payload));
    }

    [Fact] public void RejectsStorageOverlappingAnotherProtectedRoot()
    {
        Directory.CreateDirectory(Path.Combine(Root, "Installed games", "Game"));
        var store = new NxEmuFolderMappingStore(Storage);
        Assert.Throws<InvalidDataException>(() => store.SaveIfUnchanged(Root, [], [new("Game", A)], [Storage]));
        Assert.False(Directory.Exists(Storage));
    }

    [Fact] public void ReservedIdOfAbsentMappingIsNotReused()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game")), ["Game"], [new("Game", A)], [new("Absent", A)]));
    }

    [Fact] public void BatchWithOneInvalidPairIsRejectedCompletely()
    {
        Assert.Throws<InvalidDataException>(() => Plan(S(R("1", A, "Game"), R("2", B, "Second")), ["Game", "Second"],
            [new("Game", A), new("Second", C)]));
    }

    [Fact] public void FirstCompareAndSaveCreatesOnlyMappingDocumentWithoutBackup()
    {
        Directory.CreateDirectory(Path.Combine(Root, "Installed games", "Game"));
        var store = new NxEmuFolderMappingStore(Storage);
        store.SaveIfUnchanged(Root, [], [new("Game", A)]);
        Assert.Equal(new NxEmuFolderGameMapping("Game", A), Assert.Single(store.Load(Root)));
        Assert.Empty(Directory.GetFiles(Storage, "*.bak"));
    }

    public void Dispose() => _temp.Delete(true);
}
