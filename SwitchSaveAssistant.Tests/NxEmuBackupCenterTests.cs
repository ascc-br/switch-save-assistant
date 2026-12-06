using SwitchSaveAssistant.Core.Backups;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuBackupCenterTests : IDisposable
{
    private readonly NxEmuFolderSyncLab _lab = NxEmuFolderSyncLab.Create();
    private readonly SafetyBackupCatalogService _catalog = new();

    private IReadOnlyList<NxEmuBackupInspection> List() => _catalog.ListNxEmu(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot);

    private NxEmuFolderSyncExecutionResult Complete(NxEmuFolderSyncDirection direction = NxEmuFolderSyncDirection.FolderToNxEmu) =>
        _lab.Execute(_lab.Build(direction, default), default);

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu, 3)]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder, 4)]
    public void SharedCatalogVerifiesOriginalBackupWithoutWriting(NxEmuFolderSyncDirection direction, int files)
    {
        var result = Complete(direction);
        var before = Inventory();
        var row = Assert.Single(List());
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, row.Transaction.State);
        Assert.Equal(NxEmuBackupIntegrity.Verified, row.Integrity);
        Assert.Equal(result.BackupPath, row.BackupPath);
        Assert.Equal(files, row.FileCount);
        var plan = Assert.IsType<NxEmuFolderSyncPlan>(row.Plan);
        Assert.Equal(direction, plan.Direction);
        Assert.Equal(plan.DestinationManifest.Count, row.FileCount);
        Assert.True(row.TotalBytes > 0);
        Assert.True(NxEmuFolderSyncPlanner.Same(before, Inventory()));
    }

    [Fact]
    public void CompletedJournalDoesNotCertifyCorruptBackup()
    {
        var result = Complete();
        File.WriteAllText(Path.Combine(result.BackupPath!, "progress.dat"), "corrupt");
        var row = Assert.Single(List());
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, row.Transaction.State);
        Assert.Equal(NxEmuBackupIntegrity.Unverified, row.Integrity);
        Assert.Null(row.BackupPath);
    }

    [Fact]
    public void UnconfirmedInstallationIsShownWithoutCompletingIt()
    {
        var result = Complete();
        var marker = Path.Combine(Path.GetDirectoryName(result.BackupPath!)!, "05-completed.json");
        File.Delete(marker);
        var row = Assert.Single(List());
        Assert.Equal(NxEmuRecoveryState.InstalledUnconfirmed, row.Transaction.State);
        Assert.Equal(NxEmuBackupIntegrity.Verified, row.Integrity);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void MalformedJournalDoesNotExposePayload()
    {
        var result = Complete();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(result.BackupPath!)!, "plan.json"), "{");
        var rows = List();
        Assert.Contains(rows, r => r.Transaction.State == NxEmuRecoveryState.Unreadable);
        Assert.Contains(rows, r => r.Transaction.State == NxEmuRecoveryState.OrphanWorkspace);
        Assert.All(rows, r => { Assert.Null(r.BackupPath); Assert.Null(r.Plan); });
    }

    [Fact]
    public void EmptyExistingBackupRootIsNotCreatedOrModified()
    {
        Assert.Empty(List());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_lab.BackupRoot));
    }

    [Fact]
    public void PairSpecificRootIsStableAndSeparateFromEden()
    {
        var first = _catalog.NxEmuRoot(_lab.NxRoot, _lab.FolderRoot);
        Assert.Equal(first, _catalog.NxEmuRoot(_lab.NxRoot + Path.DirectorySeparatorChar, _lab.FolderRoot));
        Assert.NotEqual(first, _catalog.NxEmuRoot(_lab.FolderRoot, _lab.NxRoot));
        Assert.False(NxEmuFolderSyncExecutor.Overlap(first, _catalog.DefaultRoot));
        Assert.False(NxEmuFolderSyncExecutor.Overlap(first, _lab.NxRoot));
    }

    [Theory]
    [InlineData("FolderToNxEmu", "NxEmu", true)]
    [InlineData("NxEmuToFolder", "Folder", true)]
    [InlineData("EdenToFolder", "Folder", false)]
    public void LegacyRestoreRejectsNxEmuOrReadOnlyEntryEvenWhenCalledDirectly(string direction, string side, bool restorable)
    {
        var backup = new SafetyBackupEntry("test", DateTimeOffset.UtcNow, "Game", "Player", direction,
            side, Path.Combine(_lab.Root, "nonexistent-destination"), _lab.BackupRoot, _lab.Root,
            0, 0, restorable, "test");
        var service = new SafetyBackupRestoreService();
        Assert.Throws<InvalidOperationException>(() => service.BuildPlan(backup));
        var rollback = Path.Combine(_lab.Root, "rollback");
        Assert.Throws<InvalidOperationException>(() => service.Execute(new SafetyBackupRestorePlan(backup, [], false), rollback));
        Assert.False(Directory.Exists(backup.OriginalDestinationPath));
        Assert.False(Directory.Exists(rollback));
    }

    private Dictionary<string, string> Inventory() => Directory.EnumerateFiles(_lab.Root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => path, path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));

    public void Dispose() => Directory.Delete(_lab.Root, recursive: true);
}
