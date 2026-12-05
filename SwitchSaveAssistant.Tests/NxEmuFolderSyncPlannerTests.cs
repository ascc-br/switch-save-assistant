using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Models;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuFolderSyncPlannerTests : IDisposable
{
    private const string Title = "0100152000022000";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("NxPlan-");
    private readonly NxEmuFolderSyncPlanner _planner = new();
    private string NxRoot => Path.Combine(_temp.FullName, "nx");
    private string FolderRoot => Path.Combine(_temp.FullName, "folder");
    private string NxPath => Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "Test game", "Player");

    private NxEmuFolderComparison Pair()
    {
        Directory.CreateDirectory(NxPath);
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(Path.Combine(NxPath, "same"), "same");
        File.WriteAllText(Path.Combine(FolderPath, "same"), "same");
        return new(Title, "p1", "Player", [new NxEmuSaveEntry(Title, "Native", "account", 1)
            { NativeId = Native, SavePath = NxPath }], [new NxEmuFolderSaveEntry(Title, "Player", FolderPath)], NxEmuFolderState.Divergent);
    }
    private NxEmuFolderSyncPlan Build(NxEmuFolderComparison row, NxEmuFolderSyncDirection direction = NxEmuFolderSyncDirection.NxEmuToFolder) =>
        _planner.Build(row, row, NxRoot, FolderRoot, direction);

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu)]
    public void DirectionDeterminesAddsRemovesAndChangesWithoutWriting(NxEmuFolderSyncDirection direction)
    {
        var row = Pair();
        File.WriteAllText(Path.Combine(NxPath, "nx-only"), "nx");
        File.WriteAllText(Path.Combine(FolderPath, "folder-only"), "folder");
        File.WriteAllText(Path.Combine(NxPath, "same"), "new");
        var plan = Build(row, direction);
        var fromNx = direction == NxEmuFolderSyncDirection.NxEmuToFolder;
        Assert.Equal(fromNx ? NxPath : FolderPath, plan.SourcePath);
        Assert.Equal(fromNx ? FolderPath : NxPath, plan.DestinationPath);
        Assert.Equal(ManifestChangeType.Added, plan.Changes.Single(c => c.RelativePath == (fromNx ? "nx-only" : "folder-only")).ChangeType);
        Assert.Equal(ManifestChangeType.Removed, plan.Changes.Single(c => c.RelativePath == (fromNx ? "folder-only" : "nx-only")).ChangeType);
        Assert.Equal(ManifestChangeType.Modified, plan.Changes.Single(c => c.RelativePath == "same").ChangeType);
        Assert.Equal(3, plan.Changes.Count);
        Assert.Equal("new", File.ReadAllText(Path.Combine(NxPath, "same")));
        Assert.Equal("same", File.ReadAllText(Path.Combine(FolderPath, "same")));
        Assert.Equal(4, _temp.GetFiles("*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void EqualPayloadHasNoChangesAndRechecksSuccessfully()
    {
        var row = Pair();
        var plan = Build(row);
        Assert.Empty(plan.Changes);
        Assert.True(NxEmuFolderSyncPlanner.SamePlan(plan, Build(row)));
    }

    [Theory]
    [InlineData(NxEmuFolderState.NxEmuOnly)]
    [InlineData(NxEmuFolderState.FolderOnly)]
    [InlineData(NxEmuFolderState.Ambiguous)]
    [InlineData(NxEmuFolderState.Unlinked)]
    [InlineData(NxEmuFolderState.Error)]
    public void BlockedComparisonCannotProducePlan(NxEmuFolderState state)
    {
        var row = Pair() with { State = state };
        Assert.False(NxEmuFolderSyncPlanner.CanPreview(row));
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void ChangedMappingInvalidatesSelection()
    {
        var row = Pair();
        Assert.Throws<InvalidDataException>(() => _planner.Build(row, row with { LogicalPlayerId = "p2" },
            NxRoot, FolderRoot, NxEmuFolderSyncDirection.NxEmuToFolder));
    }

    [Fact]
    public void ChangedContentInvalidatesPlanEvenWhenDifferenceCountIsUnchanged()
    {
        var row = Pair();
        File.WriteAllText(Path.Combine(NxPath, "same"), "first");
        var before = Build(row);
        File.WriteAllText(Path.Combine(NxPath, "same"), "second");
        var after = Build(row);
        Assert.Single(before.Changes);
        Assert.Single(after.Changes);
        Assert.False(NxEmuFolderSyncPlanner.SamePlan(before, after));
    }

    [Fact]
    public void MissingDestinationIsNotCreated()
    {
        var row = Pair();
        Directory.Delete(FolderPath, true);
        Assert.ThrowsAny<IOException>(() => Build(row));
        Assert.False(Directory.Exists(FolderPath));
    }

    [Fact]
    public void EmptyDestinationIsBlocked()
    {
        var row = Pair();
        File.Delete(Path.Combine(FolderPath, "same"));
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void EmptySubdirectoryIsBlocked()
    {
        var row = Pair();
        Directory.CreateDirectory(Path.Combine(FolderPath, "empty"));
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void OverlappingRootsAreBlocked()
    {
        var row = Pair();
        Assert.Throws<InvalidDataException>(() => _planner.Build(row, row, NxRoot, NxRoot,
            NxEmuFolderSyncDirection.NxEmuToFolder));
    }

    [Fact]
    public void WrongLayoutIsBlocked()
    {
        var row = Pair();
        row = row with { NxEmuEntries = [row.NxEmuEntries[0] with { Layout = "unknown" }] };
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void PersonalSaveCannotPairWithDevice()
    {
        var row = Pair();
        row = row with { FolderEntries = [row.FolderEntries[0] with { Alias = "Device" }] };
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void FileDirectoryCollisionIsBlocked()
    {
        var row = Pair();
        File.WriteAllText(Path.Combine(NxPath, "collision"), "file");
        Directory.CreateDirectory(Path.Combine(FolderPath, "collision"));
        File.WriteAllText(Path.Combine(FolderPath, "collision", "child"), "data");
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void CaseOnlyPathDifferenceIsBlocked()
    {
        var row = Pair();
        File.WriteAllText(Path.Combine(NxPath, "FILE"), "file");
        File.WriteAllText(Path.Combine(FolderPath, "file"), "file");
        Assert.Throws<InvalidDataException>(() => Build(row));
    }

    [Fact]
    public void CancellationDoesNotWrite()
    {
        var row = Pair();
        Assert.Throws<OperationCanceledException>(() => _planner.Build(row, row, NxRoot, FolderRoot,
            NxEmuFolderSyncDirection.NxEmuToFolder, new CancellationToken(true)));
        Assert.Equal(2, _temp.GetFiles("*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("Legado")]
    public void SharedPayloadStaysSeparate(string layout)
    {
        var nx = layout == "device" ? Path.Combine(NxRoot, "nand", "user", "save", "device", Title, "0") :
            Path.Combine(NxRoot, "nand", "user", "save", "0000000000000000", new string('0', 32), Title);
        var folder = Path.Combine(FolderRoot, "Uninstalled games", "Test game", "Device");
        foreach (var path in new[] { nx, folder })
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "data"), "shared");
        }
        var row = new NxEmuFolderComparison(Title, null, null, [new NxEmuSaveEntry(Title, "Device", layout, 1)
            { SavePath = nx }], [new NxEmuFolderSaveEntry(Title, "Device", folder)], NxEmuFolderState.Equal);
        Assert.Null(Build(row).LogicalPlayerId);
        Assert.Equal("Device", Build(row).FolderAlias);
    }

    public void Dispose() => _temp.Delete(true);
}
