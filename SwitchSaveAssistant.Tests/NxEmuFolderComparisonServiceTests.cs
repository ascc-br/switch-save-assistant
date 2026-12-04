using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuFolderComparisonServiceTests : IDisposable
{
    private const string Title = "010000000000012A";
    private const string NativeId = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("NxCompare-");
    private readonly NxEmuFolderComparisonService _service = new();

    private static PlayerProfileLinksDocument Profiles(string platform = "NxEmu") => new()
    {
        Profiles = [new LogicalPlayerProfile
        {
            Id = "player-1", DisplayName = "Logical player",
            Bindings = [new PlayerProfileBinding
            {
                Platform = platform, NativeId = NativeId, DisplayName = "Native alias",
                IdentityKind = ProfileIdentityKind.StableId
            }]
        }]
    };

    private string Save(string name, string content)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, name));
        Directory.CreateDirectory(Path.Combine(dir.FullName, "sub"));
        File.WriteAllText(Path.Combine(dir.FullName, "sub", "save.dat"), content);
        return dir.FullName;
    }

    private NxEmuSaveEntry Nx(string path, string title = Title) =>
        new(title, "Native alias", "account", 1) { NativeId = NativeId, SavePath = path };

    private static NxEmuFolderSaveEntry Folder(string path, string alias = "Logical player", string title = Title) =>
        new(title, alias, path);

    [Theory]
    [InlineData("same", "same", NxEmuFolderState.Equal, 0)]
    [InlineData("left", "rght", NxEmuFolderState.Divergent, 1)]
    public void ComparesHashesWithoutWriting(string a, string b, NxEmuFolderState expected, int count)
    {
        var left = Save("nx", a);
        var right = Save("folder", b);
        var row = Assert.Single(_service.Compare([Nx(left)], [Folder(right, title: Title.ToLowerInvariant())], Profiles()));
        Assert.Equal(expected, row.State);
        Assert.Equal(count, row.ChangeCount);
        Assert.Equal("player-1", row.LogicalPlayerId);
        Assert.Equal(a, File.ReadAllText(Path.Combine(left, "sub", "save.dat")));
        Assert.Equal(b, File.ReadAllText(Path.Combine(right, "sub", "save.dat")));
        Assert.Equal(2, _root.GetFiles("*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void DifferentTitleIdsDoNotPair()
    {
        var rows = _service.Compare([Nx(Save("nx", "same"))],
            [Folder(Save("folder", "same"), title: "010000000000012B")], Profiles());
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.State == NxEmuFolderState.NxEmuOnly);
        Assert.Contains(rows, r => r.State == NxEmuFolderState.FolderOnly);
    }

    [Fact]
    public void NativeNameAndOtherProviderUuidDoNotCreateImplicitLink()
    {
        var rows = _service.Compare([Nx(Save("nx", "same"))],
            [Folder(Save("folder", "same"), "Native alias")], Profiles("Eden"));
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.State == NxEmuFolderState.Unlinked && r.NxEmuEntries.Count == 1);
        Assert.DoesNotContain(rows, r => r.State == NxEmuFolderState.Equal);
    }

    [Fact]
    public void FolderAliasCollisionBlocksComparison()
    {
        var row = Assert.Single(_service.Compare([Nx(Save("nx", "same"))],
            [Folder(Save("folder", "same")), Folder(Save("alias", "different"), "Native alias")], Profiles()));
        Assert.Equal(NxEmuFolderState.Ambiguous, row.State);
        Assert.Equal(2, row.FolderEntries.Count);
        Assert.Null(row.ChangeCount);
    }

    [Fact]
    public void DuplicateNxLayoutsBlockComparisonEvenWhenIdentical()
    {
        var row = Assert.Single(_service.Compare([Nx(Save("nx", "same")),
                Nx(Save("legacy", "same")) with { Layout = "Legado" }],
            [Folder(Save("folder", "same"))], Profiles()));
        Assert.Equal(NxEmuFolderState.Ambiguous, row.State);
        Assert.Equal(2, row.NxEmuEntries.Count);
    }

    [Fact]
    public void DeviceMatchesOnlyDeviceWithoutLogicalPlayer()
    {
        var device = Nx(Save("device", "same")) with { NativeId = null, Layout = "device", Profile = "Dispositivo" };
        var rows = _service.Compare([device],
            [Folder(Save("folder-device", "same"), "Device"), Folder(Save("folder-user", "same"))], Profiles());
        var shared = Assert.Single(rows, r => r.State == NxEmuFolderState.Equal);
        Assert.Null(shared.LogicalPlayerId);
        Assert.Equal("Device", Assert.Single(shared.FolderEntries).Alias);
        Assert.Contains(rows, r => r.State == NxEmuFolderState.FolderOnly);
    }

    [Fact]
    public void InvalidAccountWithoutNativeIdIsNotDevice()
    {
        var rows = _service.Compare([Nx(Save("nx", "same")) with { NativeId = null }],
            [Folder(Save("folder", "same"), "Device")], Profiles());
        Assert.Contains(rows, r => r.State == NxEmuFolderState.Error);
        Assert.DoesNotContain(rows, r => r.State == NxEmuFolderState.Equal);
    }

    [Fact]
    public void MissingOrOverlappingPathsAreErrors()
    {
        var path = Save("nx", "same");
        var missing = Path.Combine(_root.FullName, "missing");
        Assert.Equal(NxEmuFolderState.Error,
            Assert.Single(_service.Compare([Nx(path)], [Folder(missing)], Profiles())).State);
        Assert.Equal(NxEmuFolderState.Error,
            Assert.Single(_service.Compare([Nx(path)], [Folder(path)], Profiles())).State);
    }

    [Fact]
    public void AllPayloadFilesAreComparedUntilAnExclusionIsVerified()
    {
        var left = Save("nx", "same");
        var right = Save("folder", "same");
        File.WriteAllText(Path.Combine(left, ".yuzu_save_size"), "metadata");
        var row = Assert.Single(_service.Compare([Nx(left)], [Folder(right)], Profiles()));
        Assert.Equal(NxEmuFolderState.Divergent, row.State);
        Assert.Equal(1, row.ChangeCount);
    }

    [Fact]
    public void ReaderReturnsActualPayloadRootForEachLayout()
    {
        var saves = Path.Combine(_root.FullName, "nand", "user", "save");
        var legacy = Path.Combine(saves, "0000000000000000", new string('0', 32), Title);
        var account = Path.Combine(saves, "account", NativeId, Title, "0");
        var device = Path.Combine(saves, "device", Title, "0");
        foreach (var path in new[] { legacy, account, device }) Directory.CreateDirectory(path);
        var entries = new NxEmuSaveReader().Read(_root.FullName);
        Assert.Equal(3, entries.Count);
        Assert.Equal(legacy, Assert.Single(entries, e => e.Layout == "Legado").SavePath);
        Assert.Equal(account, Assert.Single(entries, e => e.Layout == "account").SavePath);
        Assert.Equal(device, Assert.Single(entries, e => e.Layout == "device").SavePath);
    }

    public void Dispose() => _root.Delete(true);
}
