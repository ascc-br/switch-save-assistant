using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class ModuleGamePresentationLookupTests
{
    private const string Id = "01006F8002326000";
    private const string Other = "0100152000022000";
    private const string Record = "70010000027619";
    private static SharedGameIdentityResult Identity(FolderGameIdentityState state, string? id = Id) =>
        new([new("Original", state, id, [])]);
    private static TitleDbSnapshot Snapshot(params TitleDbGameRecord[] games) =>
        new(1, TitleDbRegion.Brazil, DateTimeOffset.UtcNow, games.Length, games);

    [Theory]
    [InlineData(FolderGameIdentityState.Automatic)]
    [InlineData(FolderGameIdentityState.ManualConfirmed)]
    public void OnlyEffectiveFolderMappingCanPresent(FolderGameIdentityState state) =>
        Assert.Equal(Id, ModuleGamePresentationLookup.FolderTitleId(Identity(state), "original", true));

    [Theory]
    [InlineData(FolderGameIdentityState.Unknown)]
    [InlineData(FolderGameIdentityState.Suggestion)]
    [InlineData(FolderGameIdentityState.Ambiguous)]
    [InlineData(FolderGameIdentityState.ManualConflict)]
    public void PendingIdentityDoesNotSupplyArtworkId(FolderGameIdentityState state) =>
        Assert.Null(ModuleGamePresentationLookup.FolderTitleId(Identity(state), "Original", true));

    [Fact] public void SwitchOnlyNeverInfersIdFromName() =>
        Assert.Null(ModuleGamePresentationLookup.FolderTitleId(Identity(FolderGameIdentityState.ManualConfirmed), "Original", false));

    [Fact] public void DifferentNameDoesNotInferAlias() =>
        Assert.Null(ModuleGamePresentationLookup.FolderTitleId(Identity(FolderGameIdentityState.Automatic), "Original!", true));

    [Fact] public void AllZeroIdRejected() =>
        Assert.Null(ModuleGamePresentationLookup.FolderTitleId(Identity(FolderGameIdentityState.Automatic, "0000000000000000"), "Original", true));

    [Fact] public void PreferenceOnlyChangesLabel()
    {
        var identities = Identity(FolderGameIdentityState.ManualConfirmed);
        var before = ModuleGamePresentationLookup.FolderTitleId(identities, "Original", true);
        Assert.Equal("Preferred", ModuleGamePresentationLookup.PreferredName(before, Record,
            [Snapshot(new TitleDbGameRecord(Record, Id, "Preferred", false, true))]));
        Assert.Equal(before, ModuleGamePresentationLookup.FolderTitleId(identities, "Original", true));
        Assert.Equal("Original", identities.Games[0].GameName);
    }

    [Fact] public void PreferenceForOtherIdFallsBack() =>
        Assert.Null(ModuleGamePresentationLookup.PreferredName(Id, Record,
            [Snapshot(new TitleDbGameRecord(Record, Other, "Other", false, true))]));

    [Fact] public void MissingPreferenceFallsBack() =>
        Assert.Null(ModuleGamePresentationLookup.PreferredName(Id, Record, []));
}
