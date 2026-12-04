using System.Buffers.Binary;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;

namespace SwitchSaveAssistant.Tests;

public sealed class SharedGamePresentationTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("GamePresentation-");
    private static byte[] Png => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGMM6AlgYGBgYmBgYGBgAAAOOgEwNEFSnAAAAABJRU5ErkJggg==");
    private string Cache => Directory.CreateDirectory(Path.Combine(_root.FullName, "cache", "game_list")).FullName;
    private string Icon => Path.Combine(Cache, Title + ".png");

    [Fact]
    public void ReadsExactTitleIdPngWithoutChanges()
    {
        File.WriteAllBytes(Icon, Png);
        Assert.Equal(Png, SharedGameIconReader.Read(Title.ToLowerInvariant(), [Cache]));
        Assert.Equal(Png, File.ReadAllBytes(Icon));
    }

    [Fact]
    public void ReadsExactTitleIdJpeg()
    {
        var bytes = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwClRRRXmnkn/9k=");
        File.WriteAllBytes(Path.Combine(Cache, Title + ".jpeg"), bytes);
        Assert.Equal(bytes, SharedGameIconReader.Read(Title, [Cache]));
    }

    [Fact]
    public void DoesNotReadAnotherTitleId()
    {
        File.WriteAllBytes(Icon, Png);
        Assert.Null(SharedGameIconReader.Read("010082400BCC6001", [Cache]));
    }

    [Fact]
    public void MissingIconUsesFallback()
    {
        Assert.Null(SharedGameIconReader.Read(Title, [Cache]));
    }

    [Fact]
    public void RejectsUnexpectedCacheDirectory()
    {
        File.WriteAllBytes(Path.Combine(_root.FullName, Title + ".png"), Png);
        Assert.Null(SharedGameIconReader.Read(Title, [_root.FullName]));
    }

    [Fact]
    public void RejectsInvalidIdentifier()
    {
        Assert.Null(SharedGameIconReader.Read("../" + Title, [Cache]));
    }

    [Fact]
    public void RejectsExcessiveDimensions()
    {
        var bytes = Png;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 2049);
        File.WriteAllBytes(Icon, bytes);
        Assert.Null(SharedGameIconReader.Read(Title, [Cache]));
    }

    [Fact]
    public void RejectsOversizedFile()
    {
        using (var stream = File.Create(Icon)) stream.SetLength(2 * 1024 * 1024 + 1);
        Assert.Null(SharedGameIconReader.Read(Title, [Cache]));
    }

    [Fact]
    public void RejectsWrongFormatAndTruncatedHeader()
    {
        File.WriteAllBytes(Path.Combine(Cache, Title + ".jpg"), Png);
        File.WriteAllBytes(Icon, Png[..24]);
        Assert.Null(SharedGameIconReader.Read(Title, [Cache]));
    }

    [Fact]
    public void FallsBackToNextCacheWhenFirstUnavailable()
    {
        File.WriteAllBytes(Icon, Png);
        Assert.Equal(Png, SharedGameIconReader.Read(Title, [Path.Combine(_root.FullName, "missing", "cache", "game_list"), Cache]));
    }

    [Fact]
    public void InvalidOptionalIconDoesNotSuppressMetadata()
    {
        Directory.CreateDirectory(Path.Combine(Cache, Title + ".jpeg"));
        File.WriteAllBytes(Icon, Png);
        File.WriteAllText(Path.Combine(Cache, Title + ".appname.txt"), "Untitled Goose Game");
        var evidence = Assert.Single(new EdenGameEvidenceCollector().Collect([_root.FullName]));
        Assert.Equal(Title, evidence.TitleId);
        Assert.Equal(Icon, evidence.IconPath);
    }

    private static DateTime Epoch => new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private string Save(string side, string data, DateTime time)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, side));
        var file = Path.Combine(dir.FullName, "save.dat");
        File.WriteAllText(file, data);
        File.SetLastWriteTimeUtc(file, time);
        return dir.FullName;
    }

    private static NxEmuSaveEntry Nx(string path) => new(Title, "Device", "device", 1) { SavePath = path };
    private static NxEmuFolderSaveEntry Folder(string path) => new(Title, "Device", path);

    [Theory]
    [InlineData(10, 1)]
    [InlineData(-10, -1)]
    [InlineData(2, 0)]
    public void DivergenceUsesLatestFileTimeWithTolerance(int seconds, int newer)
    {
        var left = Save("nx", "left", Epoch.AddSeconds(seconds));
        var right = Save("folder", "right", Epoch);
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([Nx(left)], [Folder(right)], new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.Divergent, row.State);
        Assert.Equal(Epoch.AddSeconds(seconds), row.NxLatestUtc);
        Assert.Equal(Epoch, row.FolderLatestUtc);
        Assert.Equal(newer, row.NewerSide);
    }

    [Fact]
    public void UsesNewestNestedFileInsteadOfDirectoryTime()
    {
        var left = Save("nx", "left", Epoch);
        var child = Directory.CreateDirectory(Path.Combine(left, "nested"));
        var file = Path.Combine(child.FullName, "other.dat");
        File.WriteAllText(file, "other");
        File.SetLastWriteTimeUtc(file, Epoch.AddMinutes(1));
        Directory.SetLastWriteTimeUtc(left, Epoch.AddDays(5));
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([Nx(left)], [], new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.NxEmuOnly, row.State);
        Assert.Equal(Epoch.AddMinutes(1), row.NxLatestUtc);
    }

    [Fact]
    public void EqualContentDoesNotPreferNewerTimestamp()
    {
        var left = Save("nx", "same", Epoch.AddDays(1));
        var right = Save("folder", "same", Epoch);
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([Nx(left)], [Folder(right)], new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.Equal, row.State);
        Assert.Equal(0, row.NewerSide);
    }

    [Fact]
    public void OneSidedEmptySaveHasNoDate()
    {
        var left = Directory.CreateDirectory(Path.Combine(_root.FullName, "empty")).FullName;
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([Nx(left)], [], new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.NxEmuOnly, row.State);
        Assert.Null(row.NxLatestUtc);
        Assert.Null(row.FolderLatestUtc);
        Assert.Equal(0, row.NewerSide);
    }

    [Fact]
    public void UnlinkedFolderCanDisplayDateWithoutAuthorizingComparison()
    {
        var right = Save("folder", "right", Epoch);
        var row = Assert.Single(new NxEmuFolderComparisonService().Compare([], [new(Title, "unknown", right)], new PlayerProfileLinksDocument()));
        Assert.Equal(NxEmuFolderState.Unlinked, row.State);
        Assert.Equal(Epoch, row.FolderLatestUtc);
        Assert.Equal(0, row.NewerSide);
    }

    public void Dispose() => _root.Delete(true);
}
