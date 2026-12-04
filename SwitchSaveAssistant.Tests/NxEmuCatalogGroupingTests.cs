using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuCatalogGroupingTests
{
    private const string Id = "010082400BCC6000";
    private static NxEmuFolderComparison Row(string? logical = null, NxEmuSaveEntry[]? nx = null, NxEmuFolderSaveEntry[]? folder = null)
        => new(Id, logical, "Same name", nx ?? [], folder ?? [], NxEmuFolderState.Unlinked);
    private static NxEmuSaveEntry Native(string? id, string layout = "account") => new(Id, "Same name", layout, 1) { NativeId = id, SavePath = "native/" + id };
    private static NxEmuFolderSaveEntry Folder(string alias) => new(Id, alias, "folder/" + alias);

    [Fact] public void UsesLogicalIdInsteadOfDisplayName()
        => Assert.NotEqual(NxEmuCatalogGrouping.Key(Row("a")), NxEmuCatalogGrouping.Key(Row("b")));
    [Fact] public void GroupsLinkedRowsAcrossProviders()
        => Assert.Equal(NxEmuCatalogGrouping.Key(Row("a", nx: [Native("id")])), NxEmuCatalogGrouping.Key(Row("a", folder: [Folder("Alias")])));
    [Fact] public void SeparatesNativeProfilesWithSameName()
        => Assert.NotEqual(NxEmuCatalogGrouping.Key(Row(nx: [Native("a")])), NxEmuCatalogGrouping.Key(Row(nx: [Native("b")])));
    [Fact] public void SeparatesUnlinkedProviders()
        => Assert.NotEqual(NxEmuCatalogGrouping.Key(Row(nx: [Native("Same name")])), NxEmuCatalogGrouping.Key(Row(folder: [Folder("Same name")])));
    [Fact] public void GroupsSharedDeviceAcrossProviders()
        => Assert.Equal("device", NxEmuCatalogGrouping.Key(Row(nx: [Native(null, "device")], folder: [Folder("Device")])));
    [Fact] public void GroupsLegacySharedDevice()
        => Assert.Equal("device", NxEmuCatalogGrouping.Key(Row(nx: [Native(null, "Legado")])));
    [Fact] public void DoesNotClassifyUnknownAccountAsDevice()
        => Assert.StartsWith("unresolved:", NxEmuCatalogGrouping.Key(Row(nx: [Native(null)])));
    [Fact] public void DoesNotGroupMixedIdentityAsDevice()
        => Assert.StartsWith("unresolved:", NxEmuCatalogGrouping.Key(Row(nx: [Native(null, "device"), Native("a")])));
}
