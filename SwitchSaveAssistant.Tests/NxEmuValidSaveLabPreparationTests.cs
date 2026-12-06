using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuValidSaveLabPreparationTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("SSA-ValidLabTests-");
    private string NxRoot => Path.Combine(_temp.FullName, "nx");
    private string FolderRoot => Path.Combine(_temp.FullName, "folder");
    private string NxPath => Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "Game", "Player");
    private readonly List<string> _sessions = [];

    private void Seed(string? nxPath = null)
    {
        nxPath ??= NxPath;
        Directory.CreateDirectory(Path.Combine(nxPath, "nested"));
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(Path.Combine(nxPath, "progress"), "nx");
        File.WriteAllText(Path.Combine(nxPath, "nested", "config"), "config");
        File.WriteAllText(Path.Combine(FolderPath, "progress"), "folder");
    }

    private NxEmuValidSaveLabPreparation.Session Prepare(string? nxPath = null, string title = Title)
    {
        var session = new NxEmuValidSaveLabPreparation(() => false).Prepare(NxRoot, nxPath ?? NxPath, FolderRoot, FolderPath, title);
        _sessions.Add(session.Root);
        return session;
    }

    [Fact]
    public void IndependentCopiesPreserveOriginalManifestsAndAreNeverSynced()
    {
        Seed();
        var n = NxEmuFolderSyncPlanner.Snapshot(NxPath, default);
        var f = NxEmuFolderSyncPlanner.Snapshot(FolderPath, default);
        var s = Prepare();
        Assert.Equal(2, s.NxFiles);
        Assert.Equal(1, s.FolderFiles);
        Assert.Equal(2, s.Differences);
        Assert.True(File.Exists(s.Receipt));
        Assert.True(File.Exists(Path.Combine(s.Root, "preparation-completed.json")));
        Assert.Empty(Directory.GetFileSystemEntries(s.BackupRoot));
        Assert.False(NxEmuFolderSyncExecutor.Overlap(s.Root, _temp.FullName));
        Assert.True(NxEmuFolderSyncPlanner.Same(n, NxEmuFolderSyncPlanner.Snapshot(s.NxPayload, default)));
        Assert.True(NxEmuFolderSyncPlanner.Same(f, NxEmuFolderSyncPlanner.Snapshot(s.FolderPayload, default)));
        File.WriteAllText(Path.Combine(s.NxPayload, "progress"), "changed copy");
        Assert.True(NxEmuFolderSyncPlanner.Same(n, NxEmuFolderSyncPlanner.Snapshot(NxPath, default)));
        Assert.True(NxEmuFolderSyncPlanner.Same(f, NxEmuFolderSyncPlanner.Snapshot(FolderPath, default)));
        var second = Prepare();
        Assert.NotEqual(s.Root, second.Root);
        Assert.Equal("nx", File.ReadAllText(Path.Combine(second.NxPayload, "progress")));
    }

    [Fact]
    public void LegacyPersonalLayoutRetainsNativeIdentityAndHierarchy()
    {
        var reversed = Convert.ToHexString(Convert.FromHexString(Native).Reverse().ToArray());
        var legacy = Path.Combine(NxRoot, "nand", "user", "save", "0000000000000000", reversed, Title);
        Seed(legacy);
        var s = Prepare(legacy);
        Assert.Equal("Legado", s.Layout);
        Assert.Equal(Native, s.NativeId);
        Assert.Equal(Path.GetRelativePath(NxRoot, legacy), Path.GetRelativePath(s.NxRoot, s.NxPayload));
    }

    [Fact]
    public void EqualPayloadIsAcceptedWithoutInventingDifferences()
    {
        Seed();
        Directory.CreateDirectory(Path.Combine(FolderPath, "nested"));
        File.Copy(Path.Combine(NxPath, "nested", "config"), Path.Combine(FolderPath, "nested", "config"));
        File.Copy(Path.Combine(NxPath, "progress"), Path.Combine(FolderPath, "progress"), true);
        Assert.Equal(0, Prepare().Differences);
    }

    [Fact]
    public void WrongTitleIsRejected()
    {
        Seed();
        Assert.Throws<InvalidDataException>(() => Prepare(title: "0100000000001000"));
    }

    [Fact]
    public void DeviceLayoutIsRejected()
    {
        var device = Path.Combine(NxRoot, "nand", "user", "save", "device", Title, "0");
        Seed(device);
        Assert.Throws<InvalidDataException>(() => Prepare(device));
    }

    [Fact]
    public void EmptyPayloadIsRejected()
    {
        Seed();
        File.Delete(Path.Combine(FolderPath, "progress"));
        Assert.Throws<InvalidDataException>(() => Prepare());
    }

    [Fact]
    public void RunningEmulatorIsRejected()
    {
        Seed();
        Assert.Throws<InvalidOperationException>(() => new NxEmuValidSaveLabPreparation(() => true)
            .Prepare(NxRoot, NxPath, FolderRoot, FolderPath, Title));
    }

    [Fact]
    public void OverlappingOriginalRootsAreRejected()
    {
        Seed();
        Assert.Throws<InvalidDataException>(() => new NxEmuValidSaveLabPreparation(() => false)
            .Prepare(_temp.FullName, NxPath, FolderRoot, FolderPath, Title));
    }

    [Fact]
    public void CancelledPreparationIsRejected()
    {
        Seed();
        Assert.Throws<OperationCanceledException>(() => new NxEmuValidSaveLabPreparation(() => false)
            .Prepare(NxRoot, NxPath, FolderRoot, FolderPath, Title, new CancellationToken(true)));
    }

    public void Dispose()
    {
        foreach (var session in _sessions) Directory.Delete(session, recursive: true);
        _temp.Delete(recursive: true);
    }
}
