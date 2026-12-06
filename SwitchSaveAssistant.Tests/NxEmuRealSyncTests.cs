using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuRealSyncTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("NxRealPilot-");
    private string NxRoot => Path.Combine(_temp.FullName, "nx");
    private string FolderRoot => Path.Combine(_temp.FullName, "folder");
    private string BackupRoot => Path.Combine(_temp.FullName, "backup-parent", "backups");
    private string NxPath(bool legacy) => legacy ? Path.Combine(NxRoot, "nand", "user", "save", "0000000000000000",
        Convert.ToHexString(Convert.FromHexString(Native).Reverse().ToArray()), Title) :
        Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "Goose", "Player");

    private NxEmuFolderComparison Pair(bool legacy = false, bool equal = false)
    {
        Directory.CreateDirectory(NxPath(legacy));
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(Path.Combine(NxPath(legacy), "progress"), "nx");
        File.WriteAllText(Path.Combine(FolderPath, "progress"), equal ? "nx" : "folder");
        File.WriteAllText(Path.Combine(NxPath(legacy), "nx-only"), "nx");
        File.WriteAllText(Path.Combine(FolderPath, equal ? "nx-only" : "folder-only"), "nx");
        return new(Title, "player", "Player", [new NxEmuSaveEntry(Title, "Native", legacy ? "Legado" : "account", 2)
            { NativeId = Native, SavePath = NxPath(legacy) }], [new NxEmuFolderSaveEntry(Title, "Player", FolderPath)],
            equal ? NxEmuFolderState.Equal : NxEmuFolderState.Divergent);
    }

    private NxEmuRealSync Open(NxEmuFolderComparison row, Func<bool>? busy = null,
        Func<NxEmuFolderComparison>? fresh = null) => new(NxRoot, FolderRoot,
        (direction, ct) => new NxEmuFolderSyncPlanner().Build(row, fresh?.Invoke() ?? row, NxRoot, FolderRoot, direction, ct),
        busy ?? (() => false), BackupRoot);
    private static void Verify(string path, IReadOnlyDictionary<string, string> expected) =>
        Assert.True(NxEmuFolderSyncPlanner.Same(expected, NxEmuFolderSyncPlanner.Snapshot(path, default)));

    [Theory]
    [InlineData(false, NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(false, NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData(true, NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(true, NxEmuFolderSyncDirection.FolderToNxEmu)]
    public void ExistingPersonalSavesTransferWithVerifiedBackup(bool legacy, NxEmuFolderSyncDirection direction)
    {
        var real = Open(Pair(legacy));
        var plan = real.Build(direction, default);
        Assert.False(Directory.Exists(BackupRoot));
        var result = real.Execute(plan, default);
        Assert.True(result.Changed);
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.SourceManifest);
        Verify(result.BackupPath!, plan.DestinationManifest);
        Verify(Path.Combine(result.WorkspacePath!, "original"), plan.DestinationManifest);
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, new NxEmuFolderSyncRecovery().Scan(NxRoot, FolderRoot, BackupRoot).Single().State);
    }

    [Fact]
    public void EqualPayloadDoesNotCreateBackupRoot()
    {
        var real = Open(Pair(equal: true));
        Assert.False(real.Execute(real.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default), default).Changed);
        Assert.False(Directory.Exists(BackupRoot));
    }

    [Fact]
    public void ExternalWriterBlocksBeforeAnyWrite()
    {
        var real = Open(Pair(), () => true);
        var plan = real.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        Assert.Throws<InvalidOperationException>(() => real.Execute(plan, default));
        Assert.False(Directory.Exists(BackupRoot));
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Fact]
    public void ChangedPayloadInvalidatesApprovedPlan()
    {
        var real = Open(Pair());
        var plan = real.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        File.WriteAllText(Path.Combine(plan.SourcePath, "progress"), "changed");
        Assert.Throws<InvalidDataException>(() => real.Execute(plan, default));
        Assert.False(Directory.Exists(BackupRoot));
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Fact]
    public void ChangedLogicalIdentityInvalidatesApprovedPlan()
    {
        var row = Pair(); var fresh = row;
        var real = Open(row, fresh: () => fresh);
        var plan = real.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        fresh = row with { LogicalPlayerId = "changed" };
        Assert.Throws<InvalidDataException>(() => real.Execute(plan, default));
        Assert.False(Directory.Exists(BackupRoot));
    }

    [Fact]
    public void DeviceAndOneSidedOrAmbiguousRowsAreNotEligible()
    {
        var row = Pair();
        Assert.True(NxEmuRealSync.CanExecute(row));
        Assert.False(NxEmuRealSync.CanExecute(row with { LogicalPlayerId = null }));
        Assert.False(NxEmuRealSync.CanExecute(row with { NxEmuEntries = [row.NxEmuEntries[0] with { NativeId = null, Layout = "device" }] }));
        Assert.False(NxEmuRealSync.CanExecute(row with { State = NxEmuFolderState.Ambiguous }));
        Assert.False(NxEmuRealSync.CanExecute(row with { State = NxEmuFolderState.FolderOnly, NxEmuEntries = [] }));
    }

    [Fact]
    public void OrphanWorkspaceBlocksRealTransfer()
    {
        var real = Open(Pair());
        var plan = real.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        Directory.CreateDirectory(Path.Combine(_temp.FullName, ".ssa-nxemu-transaction-unmatched"));
        Assert.Throws<InvalidDataException>(() => real.Execute(plan, default));
        Assert.Empty(Directory.GetFileSystemEntries(BackupRoot));
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Fact]
    public void ForgedDestinationOutsideSelectedRootsIsRejected()
    {
        var real = Open(Pair());
        var plan = real.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        Assert.Throws<InvalidDataException>(() => real.Execute(plan with { DestinationPath = _temp.FullName }, default));
        Assert.False(Directory.Exists(BackupRoot));
    }

    [Fact]
    public void CompletedTransferDoesNotPreventFreshReverseTransfer()
    {
        var real = Open(Pair());
        var first = real.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        Assert.True(real.Execute(first, default).Changed);
        File.WriteAllText(Path.Combine(FolderPath, "progress"), "new folder progress");
        var second = real.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        Assert.True(real.Execute(second, default).Changed);
        Verify(second.DestinationPath, second.SourceManifest);
        Assert.Equal(2, Directory.GetDirectories(BackupRoot).Length);
    }

    [Fact]
    public void CancellationBeforeTransferLeavesBothSavesUntouched()
    {
        var real = Open(Pair());
        var plan = real.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => real.Execute(plan, cts.Token));
        Assert.False(Directory.Exists(BackupRoot));
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    public void Dispose() => _temp.Delete(true);
}
