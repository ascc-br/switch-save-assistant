using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class SharedGameIdentityServiceTests
{
    private const string A = "010082400BCC6000";
    private const string B = "010000000000012B";
    private const string Game = "Untitled Goose Game";
    private readonly SharedGameIdentityService _service = new();

    private static GameIdentityEvidence Metadata(string id = A, string name = Game,
        string source = "Eden/cache", IReadOnlyList<string>? aliases = null) =>
        new(id, name, source, GameIdentityEvidenceKind.ValidatedMetadata, aliases);

    [Fact]
    public void ReusesEdenEvidenceForNxEmuFolderComparison()
    {
        var result = _service.Resolve([Game], [Metadata()], []);
        var row = Assert.Single(result.Games);
        Assert.Equal(FolderGameIdentityState.Automatic, row.State);
        Assert.Equal("Eden/cache", Assert.Single(row.Evidence).Source);
        Assert.Equal(new NxEmuFolderGameMapping(Game, A), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void NormalizesCaseAndUnicodeWithoutChangingDirectoryName()
    {
        const string folder = "CAFE\u0301";
        var result = _service.Resolve([folder], [Metadata(name: " Café ")], []);
        Assert.Equal(new NxEmuFolderGameMapping(folder, A), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void DoesNotGuessFromSimilarNames()
    {
        var result = _service.Resolve(["Untitled-Goose Game"], [Metadata()], []);
        Assert.Equal(FolderGameIdentityState.Unknown, Assert.Single(result.Games).State);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void FilenameSuggestionCannotAuthorizeComparison()
    {
        var suggestion = Metadata() with { Kind = GameIdentityEvidenceKind.Suggestion, Source = "Eden/filename" };
        var result = _service.Resolve([Game], [suggestion], []);
        Assert.Equal(FolderGameIdentityState.Suggestion, Assert.Single(result.Games).State);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void ExplicitAliasCanResolveDifferentDirectoryName()
    {
        var result = _service.Resolve(["Goose"], [Metadata(aliases: ["Goose"])], []);
        Assert.Equal(new NxEmuFolderGameMapping("Goose", A), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void ExplicitAliasExplainsDifferentNamesAcrossTrustedSources()
    {
        var result = _service.Resolve([Game], [Metadata(aliases: ["Goose"]), Metadata(name: "Goose", source: "NxEmu/cache")], []);
        Assert.Single(result.EffectiveMappings);
    }

    [Fact]
    public void DifferentTrustedTitlesForOneIdAreAmbiguous()
    {
        var result = _service.Resolve([Game], [Metadata(), Metadata(name: "Different game", source: "NxEmu/cache")], []);
        var row = Assert.Single(result.Games);
        Assert.Equal(FolderGameIdentityState.Ambiguous, row.State);
        Assert.Equal(2, row.Evidence.Count);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void SameNameWithDifferentTrustedIdsIsAmbiguous()
    {
        var result = _service.Resolve([Game], [Metadata(), Metadata(B)], []);
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(result.Games).State);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void SameNameAcrossCategoriesDoesNotCreateDuplicateIdentity()
    {
        var result = _service.Resolve([Game, Game.ToUpperInvariant()], [Metadata(), Metadata(source: "Other/cache")], []);
        Assert.Single(result.Games);
        Assert.Single(result.EffectiveMappings);
    }

    [Fact]
    public void DistinctFoldersClaimingSameIdAreBothAmbiguous()
    {
        var result = _service.Resolve([Game, "Goose"], [Metadata(aliases: ["Goose"])], []);
        Assert.All(result.Games, row => Assert.Equal(FolderGameIdentityState.Ambiguous, row.State));
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void AmbiguousSecondFolderAlsoBlocksAutomaticFirstFolder()
    {
        var result = _service.Resolve([Game, "Goose"],
            [Metadata(aliases: ["Goose"]), Metadata(B, "Goose")], []);
        Assert.All(result.Games, row => Assert.Equal(FolderGameIdentityState.Ambiguous, row.State));
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void ManualMappingRemainsUsableWithoutMetadata()
    {
        var result = _service.Resolve([Game], [], [new(Game, A.ToLowerInvariant())]);
        Assert.Equal(FolderGameIdentityState.ManualConfirmed, Assert.Single(result.Games).State);
        Assert.Equal(new NxEmuFolderGameMapping(Game, A), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void ConflictingMetadataDoesNotOverwriteOrAuthorizeManualMapping()
    {
        var manual = new NxEmuFolderGameMapping(Game, A);
        var result = _service.Resolve([Game], [Metadata(B)], [manual]);
        var row = Assert.Single(result.Games);
        Assert.Equal(FolderGameIdentityState.ManualConflict, row.State);
        Assert.Equal(A, row.TitleId);
        Assert.Empty(result.EffectiveMappings);
        Assert.Equal(A, manual.TitleId);
    }

    [Fact]
    public void AbsentManualMappingStillReservesItsId()
    {
        var result = _service.Resolve(["Goose"], [Metadata(name: "Goose")], [new(Game, A)]);
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(result.Games).State);
        Assert.Empty(result.EffectiveMappings);
    }

    [Fact]
    public void ManualMappingTakesPrecedenceOverAnotherFolderAlias()
    {
        var result = _service.Resolve([Game, "Goose"], [Metadata(aliases: ["Goose"])], [new(Game, A)]);
        Assert.Equal(FolderGameIdentityState.Ambiguous, Assert.Single(result.Games, g => g.GameName == "Goose").State);
        Assert.Equal(new NxEmuFolderGameMapping(Game, A), Assert.Single(result.EffectiveMappings));
    }

    [Fact]
    public void WeakConflictingSuggestionIsVisibleButDoesNotOverrideTrustedMetadata()
    {
        var result = _service.Resolve([Game], [Metadata(), Metadata(B) with { Kind = GameIdentityEvidenceKind.Suggestion }], []);
        Assert.Equal(2, Assert.Single(result.Games).Evidence.Count);
        Assert.Equal(new NxEmuFolderGameMapping(Game, A), Assert.Single(result.EffectiveMappings));
    }

    [Theory]
    [InlineData("123")]
    [InlineData("010082400BCC600Z")]
    public void RejectsInvalidTitleIds(string invalid)
    {
        Assert.Throws<InvalidDataException>(() => _service.Resolve([Game], [Metadata(invalid)], []));
    }

    [Fact]
    public void LocalManualMappingDoesNotBecomeGlobalEvidence()
    {
        Assert.Single(_service.Resolve([Game], [], [new(Game, A)]).EffectiveMappings);
        Assert.Empty(_service.Resolve([Game], [], []).EffectiveMappings);
    }
}
