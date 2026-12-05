using System.Text.Json;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuGameIdentificationServiceTests : IDisposable
{
    private const string Id = "010082400BCC6000";
    private const string Other = "010000000000012B";
    private const string Game = "Untitled Goose Game";
    private readonly string _root = Directory.CreateTempSubdirectory("NxIdentity-").FullName;
    private string Eden => Path.Combine(_root, "eden");
    private string Standard => Path.Combine(_root, "standard");
    private string Folder => Path.Combine(_root, "folder");
    private string Nx => Path.Combine(_root, "nxemu");
    private string Storage => Path.Combine(_root, "catalog");
    private NxEmuFolderMappingStore Mappings => new(Path.Combine(_root, "manual"));
    private NxEmuGameIdentificationService Service => new(Mappings, Storage);
    private string Save(string game = Game, string category = "Installed games")
    {
        var path = Path.Combine(Folder, category, game, "Device");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "save.dat"), "payload");
        return path;
    }
    private void Cache(string root, string id = Id, string name = Game)
    {
        var cache = Path.Combine(root, "cache", "game_list");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "game_metadata_cache.json"),
            JsonSerializer.Serialize(new { entries = new[] { new { program_id = id, title = name } } }));
    }
    private NxEmuGameIdentificationResult Read() => Service.Read(Folder, Nx, Eden, Standard);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ResolvesFromEdenAndPreservesPayloadAndManualStore()
    {
        var save = Save();
        Cache(Eden);
        var result = Read();
        Assert.Equal(FolderGameIdentityState.Automatic, Assert.Single(result.Identity.Games).State);
        Assert.Equal(Id, Assert.Single(result.Folder!.IdentifiedSaves).TitleId);
        Assert.Equal(Game, result.GameName(Id));
        Assert.Empty(Mappings.Load(Folder));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(save, "save.dat")));
        Assert.Equal(NxEmuFolderState.FolderOnly, Assert.Single(new NxEmuFolderComparisonService()
            .Compare([], result.Folder!.IdentifiedSaves, new PlayerProfileLinksDocument())).State);
    }

    [Fact]
    public void ReadOnlyPreviewCollectsEvidenceWithoutCreatingCatalog()
    {
        var save = Save(); Cache(Eden);
        var result = Service.Read(Folder, Nx, Eden, Standard, persistEvidence: false);
        Assert.Equal(Id, Assert.Single(result.Folder!.IdentifiedSaves).TitleId);
        Assert.False(Directory.Exists(Storage));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(save, "save.dat")));
    }

    [Fact]
    public void RestoresEvidenceWhenEdenIsUnavailable()
    {
        Save(); Cache(Eden); _ = Read();
        Directory.Delete(Eden, recursive: true);
        Assert.Equal(Id, Assert.Single(Read().Folder!.IdentifiedSaves).TitleId);
    }

    [Fact]
    public void ReadsStandardRootWithoutConfiguredEden()
    {
        Save(); Cache(Standard);
        var result = Service.Read(Folder, Nx, null, Standard);
        Assert.Equal(Id, Assert.Single(result.Folder!.IdentifiedSaves).TitleId);
    }

    [Fact]
    public void RecognizesPortableNandSaveAndSlotSelections()
    {
        var data = Path.Combine(Eden, "user");
        var nand = Path.Combine(data, "nand");
        var save = Path.Combine(nand, "user", "save");
        var slot = Path.Combine(save, "0000000000000000");
        Directory.CreateDirectory(slot);
        foreach (var selection in new[] { Eden, data, nand, save, slot })
            Assert.Equal(data, NxEmuGameIdentificationService.ResolveEdenDataRoot(selection));
    }

    [Fact]
    public void PreservesManualAndNeverPromotesItGlobally()
    {
        Save(); Mappings.Save(Folder, [new(Game, Id)]);
        var result = Read();
        Assert.Equal(FolderGameIdentityState.ManualConfirmed, Assert.Single(result.Identity.Games).State);
        Assert.Empty(result.Evidence);
        Assert.Single(Mappings.Load(Folder));
    }

    [Fact]
    public void ConflictingManualIsVisibleButHasNoEffectiveSave()
    {
        Save(); Mappings.Save(Folder, [new(Game, Id)]); Cache(Eden, Other);
        var result = Read();
        Assert.Equal(FolderGameIdentityState.ManualConflict, Assert.Single(result.Identity.Games).State);
        Assert.Empty(result.Folder!.IdentifiedSaves);
        Assert.True(result.Folder!.HasUnidentifiedGames);
        Assert.Equal(Id, Assert.Single(result.ManualMappings).TitleId);
    }

    [Fact]
    public void ConflictingSourcesNeverAuthorizePairs()
    {
        Save(); Cache(Eden); Cache(Standard, Other);
        var result = Read();
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(result.Identity.Games).State);
        Assert.Empty(result.Folder!.IdentifiedSaves);
    }

    [Fact]
    public void FilenameSuggestionNeverAuthorizesPair()
    {
        Save(); var config = Path.Combine(Eden, "config"); Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "qt-config.ini"), $"Paths\\recentFiles=C:/Games/{Game} [{Id}].nsp\n");
        var result = Read();
        Assert.Equal(FolderGameIdentityState.Suggestion, Assert.Single(result.Identity.Games).State);
        Assert.Empty(result.Folder!.IdentifiedSaves);
        Assert.Null(result.GameName(Id));
    }

    [Fact]
    public void SameGameInBothCategoriesKeepsBothPayloadsForAmbiguityDetection()
    {
        Save(); Save(category: "Uninstalled games"); Cache(Eden);
        var result = Read();
        Assert.Equal(2, result.Folder!.IdentifiedSaves.Count);
        Assert.Equal(NxEmuFolderState.Ambiguous, Assert.Single(new NxEmuFolderComparisonService()
            .Compare([], result.Folder!.IdentifiedSaves, new PlayerProfileLinksDocument())).State);
    }

    [Fact]
    public void FailedCollectionDoesNotFallBackSilentlyOrReplaceCatalog()
    {
        Save(); Cache(Eden); _ = Read();
        var catalog = Path.Combine(Storage, "catalog.json");
        var previous = File.ReadAllBytes(catalog);
        File.WriteAllText(Path.Combine(Eden, "cache", "game_list", "game_metadata_cache.json"), "{");
        Assert.ThrowsAny<JsonException>(() => Read());
        Assert.Equal(previous, File.ReadAllBytes(catalog));
    }

    [Fact]
    public void NamesNativeGameWithoutFolderFromTrustedEvidence()
    {
        Cache(Eden);
        var result = Service.Read(null, Nx, Eden, Standard);
        Assert.Null(result.Folder);
        Assert.Equal(Game, result.GameName(Id));
    }

    [Fact]
    public void RejectsMetadataRootInsideSaveTree()
    {
        Save(); var inside = Path.Combine(Folder, "eden"); Cache(inside);
        Assert.Throws<InvalidDataException>(() => Service.Read(Folder, Nx, inside, Standard));
        Assert.False(Directory.Exists(Storage));
    }
}
