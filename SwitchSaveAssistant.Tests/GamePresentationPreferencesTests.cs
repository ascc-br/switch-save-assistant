using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class GamePresentationPreferencesTests : IDisposable
{
    private const string Title = "01006F8002326000";
    private const string Other = "0100152000022000";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GamePresentation-");
    private string DirectoryPath => Path.Combine(_root.FullName, "Presentation");
    private GamePresentationPreferences Store => new([Path.Combine(_root.FullName, "Saves")], DirectoryPath);
    private static TitleDbGameRecord Original => new("70010000027619", Title, "Animal Crossing", false, true);
    private static TitleDbGameRecord Edition => new("70010000110440", Title, "Animal Crossing Switch 2 Edition", false, true);
    private static TitleDbSnapshot Snapshot(TitleDbRegion region, params TitleDbGameRecord[] games) =>
        new(1, region, DateTimeOffset.UtcNow, games.Length, games);
    private static TitleDbSnapshot[] Sources => [Snapshot(TitleDbRegion.Brazil, Original, Edition)];

    [Fact] public void MissingDoesNotCreateDirectory()
    {
        Assert.Null(Store.Load(Title));
        Assert.False(Directory.Exists(DirectoryPath));
    }
    [Fact] public void PersistsChoiceByTitleAcrossInstances()
    {
        Store.SaveIfUnchanged(Title, null, Edition.SourceRecordId, Sources);
        Assert.Equal(Edition.SourceRecordId, Store.Load(Title));
        Assert.Null(Store.Load(Other));
        Assert.Equal(Edition, GamePresentationPreferences.Resolve(Title, Store.Load(Title), Sources));
    }
    [Fact] public void ReplacementAndResetPreservePriorVersions()
    {
        Store.SaveIfUnchanged(Title, null, Original.SourceRecordId, Sources);
        Store.SaveIfUnchanged(Title, Original.SourceRecordId, Edition.SourceRecordId, Sources);
        Store.SaveIfUnchanged(Title, Edition.SourceRecordId, null, Sources);
        Assert.Null(Store.Load(Title));
        var backups = Directory.GetFiles(DirectoryPath, "*.bak").Select(File.ReadAllText).ToArray();
        Assert.Equal(2, backups.Length);
        Assert.Contains(Original.SourceRecordId, backups);
        Assert.Contains(Edition.SourceRecordId, backups);
    }
    [Fact] public void StaleWriterCannotReplaceChoice()
    {
        Store.SaveIfUnchanged(Title, null, Original.SourceRecordId, Sources);
        Assert.Throws<IOException>(() => Store.SaveIfUnchanged(Title, null, Edition.SourceRecordId, Sources));
        Assert.Equal(Original.SourceRecordId, Store.Load(Title));
    }
    [Fact] public void CannotAssignRecordFromAnotherTitle()
    {
        Assert.Throws<InvalidDataException>(() => Store.SaveIfUnchanged(Other, null, Original.SourceRecordId, Sources));
        Assert.False(Directory.Exists(DirectoryPath));
    }
    [Fact] public void MissingRecordFallsBackWithoutDeletingPreference()
    {
        Store.SaveIfUnchanged(Title, null, Edition.SourceRecordId, Sources);
        Assert.Null(GamePresentationPreferences.Resolve(Title, Store.Load(Title), [Snapshot(TitleDbRegion.Brazil, Original)]));
        Assert.Equal(Edition.SourceRecordId, Store.Load(Title));
    }
    [Fact] public void ContradictoryRegionalRecordIsNotResolved()
    {
        Assert.Null(GamePresentationPreferences.Resolve(Title, Original.SourceRecordId,
            [Snapshot(TitleDbRegion.Brazil, Original), Snapshot(TitleDbRegion.UnitedStates, Original with { TitleId = Other })]));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void DemoOrUnknownIsNotResolved(bool? demo)
    {
        Assert.Null(GamePresentationPreferences.Resolve(Title, Original.SourceRecordId,
            [Snapshot(TitleDbRegion.Brazil, Original with { IsDemo = demo })]));
    }
    [Fact] public void BrazilianNamePreferredOverAmerican()
    {
        Assert.Equal(Original, GamePresentationPreferences.Resolve(Title, Original.SourceRecordId,
            [Snapshot(TitleDbRegion.UnitedStates, Original with { Name = "American name" }), Snapshot(TitleDbRegion.Brazil, Original)]));
    }
    [Fact] public void RejectsProtectedRootOverlap()
    {
        Assert.Throws<InvalidDataException>(() => new GamePresentationPreferences([_root.FullName], DirectoryPath));
    }
    [Fact] public void CorruptPreferenceIsNotSilentlyOverwritten()
    {
        Directory.CreateDirectory(DirectoryPath);
        var path = Path.Combine(DirectoryPath, Title + ".nsu.txt");
        File.WriteAllText(path, "invalid");
        Assert.Throws<InvalidDataException>(() => Store.SaveIfUnchanged(Title, null, Original.SourceRecordId, Sources));
        Assert.Equal("invalid", File.ReadAllText(path));
    }
    [Fact] public void InvalidTitleIsRejected()
    {
        Assert.Throws<ArgumentException>(() => Store.Load("../invalid"));
    }
    public void Dispose() => _root.Delete(recursive: true);
}
