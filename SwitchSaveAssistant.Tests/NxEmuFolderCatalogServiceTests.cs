using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuFolderCatalogServiceTests : IDisposable
{
    private const string Title = "010000000000012A";
    private const string OtherTitle = "010000000000012B";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("NxFolderCatalog-");
    private readonly NxEmuFolderCatalogService _catalog = new();
    private string Root => Path.Combine(_temp.FullName, "Folder");
    private string Storage => Path.Combine(_temp.FullName, "metadata");

    private string Save(string category, string game, string alias, string content = "save")
    {
        var path = Path.Combine(Root, category, game, alias);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "save.dat"), content);
        return path;
    }

    [Fact]
    public void DiscoversBothCategoriesIncludingUnknownGamesAndAliasesWithoutWriting()
    {
        var known = Save("Installed games", "Game A", "Player");
        var unknown = Save("Uninstalled games", "Game B", "Unknown alias");
        var emptyGame = Path.Combine(Root, "Installed games", "Empty game");
        Directory.CreateDirectory(emptyGame);
        var emptyProfile = Path.Combine(Root, "Installed games", "Game A", "Device");
        Directory.CreateDirectory(emptyProfile);
        var before = Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories).Order().ToArray();
        var result = _catalog.Read(Root, [new("Game A", Title.ToLowerInvariant())]);
        Assert.Equal(3, result.Games.Count);
        Assert.True(result.HasUnidentifiedGames);
        Assert.Equal(2, result.IdentifiedSaves.Count);
        Assert.Contains(result.IdentifiedSaves, e => e.SavePath == known && e.TitleId == Title && e.Alias == "Player");
        Assert.Contains(result.IdentifiedSaves, e => e.SavePath == emptyProfile && e.Alias == "Device");
        Assert.Equal(unknown, Assert.Single(Assert.Single(result.Games, g => g.GameName == "Game B").ProfilePaths));
        Assert.Empty(Assert.Single(result.Games, g => g.GameName == "Empty game").ProfilePaths);
        Assert.Equal(before, Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal("save", File.ReadAllText(Path.Combine(known, "save.dat")));
        Assert.False(Directory.Exists(Storage));
    }

    [Fact]
    public void DoesNotInferTitleFromNameOrEvenAHexadecimalDirectoryName()
    {
        Save("Installed games", Title, "Device");
        Save("Installed games", "Game-A", "Device");
        var result = _catalog.Read(Root, [new("Game A", Title)]);
        Assert.All(result.Games, g => Assert.Null(g.TitleId));
        Assert.Empty(result.IdentifiedSaves);
    }

    [Fact]
    public void DuplicateSaveAcrossCategoriesIsRetainedAndComparisonIsAmbiguous()
    {
        Save("Installed games", "Game A", "Device");
        Save("Uninstalled games", "Game A", "Device");
        var result = _catalog.Read(Root, [new("Game A", Title)]);
        Assert.Equal(2, result.IdentifiedSaves.Count);
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([], result.IdentifiedSaves, new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.Ambiguous, row.State);
    }

    [Fact]
    public void IdentifiedFolderOnlyGameReachesComparisonWithoutAnyNxEmuSave()
    {
        Save("Uninstalled games", "Game B", "Device");
        var result = _catalog.Read(Root, [new("Game B", OtherTitle)]);
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([], result.IdentifiedSaves, new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.FolderOnly, row.State);
        Assert.Equal(OtherTitle, row.TitleId);
        Assert.False(result.HasUnidentifiedGames);
    }

    [Fact]
    public void IdentifiedFolderPairsByTitleAndDeviceWhileUnknownAliasRemainsVisible()
    {
        Save("Installed games", "Game A", "Device", "identical");
        Save("Installed games", "Game A", "Unknown alias");
        var nx = Path.Combine(_temp.FullName, "NxEmuPayload");
        Directory.CreateDirectory(nx);
        File.WriteAllText(Path.Combine(nx, "save.dat"), "identical");
        var entry = new NxEmuSaveEntry(Title, "Device", "device", 1) { SavePath = nx };
        var catalog = _catalog.Read(Root, [new("Game A", Title)]);
        var rows = new NxEmuFolderComparisonService().Compare([entry], catalog.IdentifiedSaves, new PlayerProfileLinksDocument());
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.State == NxEmuFolderState.Equal);
        Assert.Contains(rows, row => row.State == NxEmuFolderState.Unlinked && row.FolderEntries.Count == 1);
    }

    [Fact]
    public void WrongRootAndNonDirectoryCategoryAreErrors()
    {
        Directory.CreateDirectory(Root);
        Assert.Throws<InvalidDataException>(() => _catalog.Read(Root, []));
        Directory.CreateDirectory(Path.Combine(Root, "Installed games"));
        File.WriteAllText(Path.Combine(Root, "Uninstalled games"), "not a directory");
        Assert.Throws<DirectoryNotFoundException>(() => _catalog.Read(Root, []));
    }

    [Theory]
    [InlineData("Game A", "invalid")]
    [InlineData("../Game A", Title)]
    [InlineData("C:\\Game A", Title)]
    [InlineData("", Title)]
    public void RejectsInvalidMapping(string name, string id)
    {
        Save("Installed games", "Game A", "Device");
        Assert.Throws<InvalidDataException>(() => _catalog.Read(Root, [new(name, id)]));
    }

    [Fact]
    public void RejectsDuplicateNamesAndTitleIdsRatherThanChoosingOne()
    {
        Save("Installed games", "Game A", "Device");
        Assert.Throws<InvalidDataException>(() => _catalog.Read(Root, [new("Game A", Title), new("game a", OtherTitle)]));
        Assert.Throws<InvalidDataException>(() => _catalog.Read(Root, [new("Game A", Title), new("Game B", Title.ToLowerInvariant())]));
    }

    [Fact]
    public void PersistsExplicitMappingsOutsideFolderAndIsolatesRoots()
    {
        Save("Installed games", "Game A", "Device");
        var store = new NxEmuFolderMappingStore(Storage);
        Assert.Empty(store.Load(Root));
        Assert.False(Directory.Exists(Storage));
        store.Save(Root, [new("Game A", Title.ToLowerInvariant())]);
        Assert.Equal(new NxEmuFolderGameMapping("Game A", Title), Assert.Single(new NxEmuFolderMappingStore(Storage).Load(Root + Path.DirectorySeparatorChar)));
        Assert.Empty(store.Load(Path.Combine(_temp.FullName, "Another Folder")));
        Assert.Single(Directory.GetFiles(Storage));
        Assert.Single(Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
        store.Save(Root, []);
        Assert.Empty(store.Load(Root));
    }

    [Fact]
    public void InvalidChangesDoNotReplacePreviouslySavedMapping()
    {
        Save("Installed games", "Game A", "Device");
        var store = new NxEmuFolderMappingStore(Storage);
        store.Save(Root, [new("Game A", Title)]);
        var file = Assert.Single(Directory.GetFiles(Storage));
        var original = File.ReadAllText(file);
        Assert.Throws<InvalidDataException>(() => store.Save(Root, [new("Missing game", OtherTitle)]));
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Throws<InvalidDataException>(() => store.Save(Root, [new("Game A", Title), new("Game A", OtherTitle)]));
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(Storage));
    }

    [Fact]
    public void ExistingMappingsForTemporarilyMissingGamesCanBePreserved()
    {
        var a = Save("Installed games", "Game A", "Device");
        Save("Installed games", "Game B", "Device");
        var store = new NxEmuFolderMappingStore(Storage);
        store.Save(Root, [new("Game A", Title)]);
        Directory.Delete(Path.GetDirectoryName(a)!, true);
        store.Save(Root, [..store.Load(Root), new("Game B", OtherTitle)]);
        Assert.Equal(2, store.Load(Root).Count);
        Assert.Equal(OtherTitle, Assert.Single(_catalog.Read(Root, store.Load(Root)).IdentifiedSaves).TitleId);
    }

    [Fact]
    public void CorruptMappingIsNotSilentlyResetOrOverwritten()
    {
        Save("Installed games", "Game A", "Device");
        var store = new NxEmuFolderMappingStore(Storage);
        store.Save(Root, [new("Game A", Title)]);
        var file = Assert.Single(Directory.GetFiles(Storage));
        File.WriteAllText(file, "not json");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => store.Load(Root));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => store.Save(Root, []));
        Assert.Equal("not json", File.ReadAllText(file));
    }

    [Fact]
    public void RefusesMappingStorageInsideFolderOrAnAncestor()
    {
        Save("Installed games", "Game A", "Device");
        var inside = Path.Combine(Root, "metadata");
        Assert.Throws<InvalidDataException>(() => new NxEmuFolderMappingStore(inside).Save(Root, []));
        Assert.Throws<InvalidDataException>(() => new NxEmuFolderMappingStore(_temp.FullName).Save(Root, []));
        Assert.False(Directory.Exists(inside));
    }

    public void Dispose() => _temp.Delete(true);
}
