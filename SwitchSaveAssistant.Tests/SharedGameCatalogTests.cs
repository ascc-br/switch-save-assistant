using System.Text.Json;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class SharedGameCatalogTests : IDisposable
{
    private const string Id = "010082400BCC6000";
    private const string OtherId = "010000000000012B";
    private const string Game = "Untitled Goose Game";
    private readonly string _root = Directory.CreateTempSubdirectory("SharedGameCatalog-").FullName;
    private string Eden => Path.Combine(_root, "eden");
    private string Folder => Path.Combine(_root, "folder");
    private string NxEmu => Path.Combine(_root, "nxemu");
    private string Storage => Path.Combine(_root, "catalog");
    private string CatalogFile => Path.Combine(Storage, "catalog.json");
    private SharedGameCatalogStore Store() => new([Folder, Eden, NxEmu], Storage);
    private static GameIdentityEvidence Evidence(string name = Game, string id = Id,
        GameIdentityEvidenceKind kind = GameIdentityEvidenceKind.ValidatedMetadata, string source = "Eden/cache") =>
        new(id, name, source, kind);
    private string Write(string relative, string content)
    {
        var path = Path.GetFullPath(Path.Combine(Eden, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
    private void Cache(params (string Id, string Name)[] entries) => Write("cache/game_list/game_metadata_cache.json",
        JsonSerializer.Serialize(new { entries = entries.Select(e => new { program_id = e.Id, title = e.Name }) }));
    private IReadOnlyList<GameIdentityEvidence> Collect() => new EdenGameEvidenceCollector().Collect([Eden]);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ReadsStructuredCacheWithProvenanceAndIcon()
    {
        Cache((Id.ToLowerInvariant(), Game));
        var icon = Write("cache/game_list/" + Id + ".png", "not decoded by collector");
        var entry = Assert.Single(Collect());
        Assert.Equal(Id, entry.TitleId);
        Assert.Equal(Game, entry.Name);
        Assert.Equal(GameIdentityEvidenceKind.ValidatedMetadata, entry.Kind);
        Assert.EndsWith("game_metadata_cache.json", entry.Source);
        Assert.Equal(icon, entry.IconPath);
    }

    [Fact]
    public void AppNameAndNativeLogRetainConflictingNames()
    {
        Write("cache/game_list/" + Id + ".appname.txt", Game + "\0\n");
        Write("log/eden_log.txt", $"[ 1.23] Core <Info> core\\core.cpp:327:Load: Loading Different game ({Id}) ...\n");
        var evidence = Collect();
        Assert.Equal(2, evidence.Count);
        Assert.All(evidence, e => Assert.Equal(GameIdentityEvidenceKind.ValidatedMetadata, e.Kind));
        var row = Assert.Single(new SharedGameIdentityService().Resolve([Game], evidence, []).Games);
        Assert.Equal(FolderGameIdentityState.Ambiguous, row.State);
    }

    [Fact]
    public void PreservesConflictingRowsInOneCache()
    {
        Cache((Id, Game), (Id, "Another title"), (Id, Game));
        Assert.Equal(2, Collect().Count);
    }

    [Fact]
    public void BootLogProvidesIdAndTitleButBareIdsDoNot()
    {
        Write("log/eden_log.txt", $"Title ID: {OtherId}\nBooting game: {Id} | {Game} (64-bit)\n");
        var entry = Assert.Single(Collect());
        Assert.Equal(Id, entry.TitleId);
        Assert.Equal(Game, entry.Name);
    }

    [Fact]
    public void RecentFilenameRemainsSuggestionAfterPersistence()
    {
        Write("config/qt-config.ini", $"Paths\\recentFiles=\"D:/private/{Game} [NSP] [{Id}][v0].nsp\"\n");
        Store().Merge(Collect());
        var entry = Assert.Single(Store().Load());
        Assert.Equal(Game, entry.Name);
        Assert.Equal(GameIdentityEvidenceKind.Suggestion, entry.Kind);
        Assert.DoesNotContain("D:/private", entry.Source);
        Assert.Empty(new SharedGameIdentityService().Resolve([Game], [entry], []).EffectiveMappings);
    }

    [Fact]
    public void FilenameInLogIsNotTrusted()
    {
        Write("log/eden_log.txt", $"Loading {Game}.nsp ({Id})\n");
        Assert.Equal(GameIdentityEvidenceKind.Suggestion, Assert.Single(Collect()).Kind);
    }

    [Fact]
    public void NoRomDirectoryOrSaveScanning()
    {
        Write("roms/" + Game + " [" + Id + "].nsp", "not read");
        Write("nand/user/save/eden_log.txt", $"Loading {Game} ({Id})");
        Write("config/qt-config.ini", "Paths\\gamedirs\\1\\path=" + Path.Combine(Eden, "roms") + "\n");
        Assert.Empty(Collect());
    }

    [Fact]
    public void MissingSourcesAreEmpty()
    {
        Assert.Empty(Collect());
        Assert.Empty(Store().Load());
        Assert.False(Directory.Exists(Storage));
    }

    [Fact]
    public void InvalidCacheSchemaBlocksCollection()
    {
        Write("cache/game_list/game_metadata_cache.json", "{\"entries\":{}}");
        Assert.Throws<InvalidDataException>(() => Collect());
    }

    [Fact]
    public void OversizedAppNameIsRejected()
    {
        Write("cache/game_list/" + Id + ".appname.txt", new string('x', 8193));
        Assert.Throws<InvalidDataException>(() => Collect());
    }

    [Fact]
    public void PersistedMetadataResolvesWithoutEdenPresent()
    {
        Cache((Id, Game));
        Store().Merge(Collect());
        Directory.Delete(Eden, recursive: true);
        var result = new SharedGameIdentityService().Resolve([Game], Store().Load(), []);
        Assert.Equal(new NxEmuFolderGameMapping(Game, Id), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void RepeatedMergeIsIdempotentAndPreservesClassification()
    {
        var suggestion = Evidence(kind: GameIdentityEvidenceKind.Suggestion);
        var trusted = Evidence(source: "Eden/log") with { Aliases = ["Goose"] };
        Store().Merge([suggestion, trusted]);
        var bytes = File.ReadAllBytes(CatalogFile);
        Store().Merge([trusted, suggestion]);
        Assert.Equal(bytes, File.ReadAllBytes(CatalogFile));
        var loaded = Store().Load();
        Assert.Equal(2, loaded.Count);
        Assert.Contains(loaded, e => e.Kind == GameIdentityEvidenceKind.Suggestion);
        Assert.Contains(loaded, e => e.Aliases?.Contains("Goose") == true);
    }

    [Fact]
    public void LaterConflictingEvidenceDoesNotOverwritePriorEvidence()
    {
        Store().Merge([Evidence()]);
        Store().Merge([Evidence(id: OtherId, source: "Eden/log")]);
        var result = new SharedGameIdentityService().Resolve([Game], Store().Load(), []);
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(result.Games).State);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void ManualMappingsStayScopedAndAreNotPromoted()
    {
        var manual = new NxEmuFolderGameMapping(Game, Id);
        Store().Merge([Evidence(kind: GameIdentityEvidenceKind.Suggestion)]);
        var service = new SharedGameIdentityService();
        Assert.Single(service.Resolve([Game], Store().Load(), [manual]).EffectiveMappings);
        Assert.Empty(service.Resolve([Game], Store().Load(), []).EffectiveMappings);
    }

    [Fact]
    public void CorruptJsonIsNotOverwritten()
    {
        Directory.CreateDirectory(Storage);
        File.WriteAllText(CatalogFile, "{broken");
        var bytes = File.ReadAllBytes(CatalogFile);
        Assert.ThrowsAny<JsonException>(() => Store().Merge([Evidence()]));
        Assert.Equal(bytes, File.ReadAllBytes(CatalogFile));
    }

    [Fact]
    public void UnsupportedSchemaIsNotOverwritten()
    {
        Directory.CreateDirectory(Storage);
        const string invalid = "{\"SchemaVersion\":2,\"Evidence\":[]}";
        File.WriteAllText(CatalogFile, invalid);
        Assert.Throws<InvalidDataException>(() => Store().Merge([Evidence()]));
        Assert.Equal(invalid, File.ReadAllText(CatalogFile));
    }

    [Fact]
    public void InvalidIncomingEvidenceDoesNotChangeExistingCatalog()
    {
        Store().Merge([Evidence()]);
        var bytes = File.ReadAllBytes(CatalogFile);
        Assert.Throws<InvalidDataException>(() => Store().Merge([Evidence(id: "invalid")]));
        Assert.Equal(bytes, File.ReadAllBytes(CatalogFile));
    }

    [Fact]
    public void StorageCannotBeInsideOrAncestorOfProtectedRoot()
    {
        Assert.Throws<InvalidDataException>(() => new SharedGameCatalogStore([Folder], Path.Combine(Folder, "catalog")));
        Assert.Throws<InvalidDataException>(() => new SharedGameCatalogStore([NxEmu], _root));
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void CollectionAndPersistenceLeaveSaveAndManualMappingUntouched()
    {
        var payload = Write("nand/user/save/payload.bin", "save content");
        Directory.CreateDirectory(Path.Combine(Folder, "Installed games", Game, "Player"));
        var mappings = new NxEmuFolderMappingStore(Path.Combine(_root, "mappings"));
        mappings.Save(Folder, [new(Game, Id)]);
        Cache((Id, Game));
        Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]);
        Assert.Equal("save content", File.ReadAllText(payload));
        Assert.Equal(new NxEmuFolderGameMapping(Game, Id), Assert.Single(mappings.Load(Folder)));
    }

    [Fact]
    public void RefreshCollectsNewMetadataWithoutOpeningNxEmu()
    {
        Assert.Empty(Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]));
        Cache((Id, "Mario Kart™ 8 Deluxe"));
        var evidence = Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]);
        var resolved = new SharedGameIdentityService().Resolve(["Mario Kart 8 Deluxe"], evidence, []);
        Assert.Equal(Id, Assert.Single(resolved.EffectiveMappings).TitleId);
        Assert.Equal(Id, Assert.Single(Store().Load()).TitleId);
        var previous = File.ReadAllBytes(CatalogFile);
        Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]);
        Assert.Equal(previous, File.ReadAllBytes(CatalogFile));
    }

    [Fact]
    public void RefreshPreservesCatalogWhenSourceIsMissing()
    {
        Cache((Id, Game));
        Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]);
        Directory.Delete(Eden, recursive: true);
        Assert.Equal(Id, Assert.Single(Store().RefreshEdenEvidence([], [Folder, NxEmu])).TitleId);
    }

    [Fact]
    public void RefreshFailsClosedOnMalformedMetadata()
    {
        Cache((Id, Game));
        Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]);
        var previous = File.ReadAllBytes(CatalogFile);
        Write("cache/game_list/game_metadata_cache.json", "{");
        Assert.ThrowsAny<JsonException>(() => Store().RefreshEdenEvidence([Eden], [Folder, NxEmu]));
        Assert.Equal(previous, File.ReadAllBytes(CatalogFile));
    }

    [Fact]
    public void RefreshRejectsOverlappingOrUnprotectedRoots()
    {
        Assert.Throws<InvalidDataException>(() => Store().RefreshEdenEvidence([Folder], [Folder, NxEmu]));
        Assert.Throws<InvalidDataException>(() => Store().RefreshEdenEvidence([Path.Combine(_root, "unknown")], [Folder, NxEmu]));
        Assert.False(Directory.Exists(Storage));
    }

    [Fact]
    public void CanceledRefreshDoesNotWriteCatalog()
    {
        Cache((Id, Game));
        Assert.ThrowsAny<OperationCanceledException>(() => Store().RefreshEdenEvidence([Eden], [Folder, NxEmu], new CancellationToken(true)));
        Assert.False(Directory.Exists(Storage));
    }
}
