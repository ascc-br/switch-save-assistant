using SwitchSaveAssistant.Core.Emulators;
using static SwitchSaveAssistant.Core.Emulators.NxEmuFolderSyncExecutor;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuBackupRestoreTests : IDisposable
{
    private readonly NxEmuFolderSyncLab _lab = NxEmuFolderSyncLab.Create();
    private IReadOnlyList<NxEmuBackupInspection> List() => new NxEmuFolderSyncRecovery().ListBackups(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot);
    private NxEmuBackupRestore Open(Func<bool>? busy = null, Func<NxEmuFolderSyncPlan, CancellationToken, NxEmuFolderSyncPlan>? resolver = null,
        Action<NxEmuSyncCheckpoint>? checkpoint = null) => new(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot,
            resolver ?? ((p, ct) => _lab.Build(p.Direction, ct)), busy ?? (() => false), checkpoint);
    private NxEmuBackupInspection Complete(NxEmuFolderSyncDirection direction = NxEmuFolderSyncDirection.FolderToNxEmu)
    {
        new NxEmuFolderSyncExecutor(emulatorRunning: () => false).Execute(_lab.Build(direction, default), _lab.NxRoot,
            _lab.FolderRoot, _lab.BackupRoot, ct => _lab.Build(direction, ct));
        return Assert.Single(List());
    }
    private static void Check(string path, IReadOnlyDictionary<string, string> manifest) => Verify(path, manifest, default);
    private int Transactions => Directory.GetDirectories(_lab.BackupRoot).Length;

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder)]
    public void RestoresOnlyOriginalDestinationAndCanUndoRestore(NxEmuFolderSyncDirection direction)
    {
        var row = Complete(direction);
        var historical = row.Plan!;
        File.WriteAllText(Path.Combine(historical.DestinationPath, "progress.dat"), "new current progress");
        // The live counterpart can change; its contents must not be copied or modified.
        File.WriteAllText(Path.Combine(historical.SourcePath, "progress.dat"), "unrelated live progress");
        var counterpart = NxEmuFolderSyncPlanner.Snapshot(historical.SourcePath, default);
        var restore = Open();
        var plan = restore.Build(row);
        Assert.Equal(row.BackupPath, plan.BackupPath);
        Assert.Equal(1, Transactions); // preview only
        var result = restore.Execute(plan);
        Assert.True(result.Changed);
        Check(historical.DestinationPath, historical.DestinationManifest);
        Check(historical.SourcePath, counterpart);
        Check(row.BackupPath!, historical.DestinationManifest);
        Check(result.BackupPath!, plan.Transfer.DestinationManifest);
        Check(Path.Combine(result.WorkspacePath!, "original"), plan.Transfer.DestinationManifest);
        var undo = Assert.Single(List(), r => r.RestoreBackupId == row.Transaction.Id);
        Assert.True(NxEmuBackupRestore.CanRestore(undo));
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, undo.Transaction.State);
        Assert.True(restore.Execute(restore.Build(undo)).Changed);
        Check(historical.DestinationPath, plan.Transfer.DestinationManifest);
        Check(historical.SourcePath, counterpart);
        Assert.Equal(3, Transactions);
        Assert.All(List(), r => Assert.Equal(NxEmuRecoveryState.RecordedCompleted, r.Transaction.State));
    }

    [Fact]
    public void CorruptBackupBlocksPreview()
    {
        var row = Complete();
        File.WriteAllText(Path.Combine(row.BackupPath!, "progress.dat"), "corrupt");
        Assert.False(NxEmuBackupRestore.CanRestore(Assert.Single(List())));
        Assert.Throws<IOException>(() => Open().Build(row));
        Check(row.Plan!.DestinationPath, row.Plan.SourceManifest);
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void CorruptionAfterPreviewBlocksExecution()
    {
        var row = Complete(); var restore = Open(); var plan = restore.Build(row);
        File.WriteAllText(Path.Combine(row.BackupPath!, "progress.dat"), "corrupt");
        Assert.Throws<IOException>(() => restore.Execute(plan));
        Check(row.Plan!.DestinationPath, plan.Transfer.DestinationManifest);
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void DestinationChangedAfterConfirmationBlocksExecution()
    {
        var row = Complete(); var restore = Open(); var plan = restore.Build(row);
        File.WriteAllText(Path.Combine(row.Plan!.DestinationPath, "progress.dat"), "late edit");
        Assert.Throws<InvalidDataException>(() => restore.Execute(plan));
        Assert.Equal("late edit", File.ReadAllText(Path.Combine(row.Plan!.DestinationPath, "progress.dat")));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void IdentityChangedBlocksRestore()
    {
        var row = Complete();
        var restore = Open(resolver: (p, ct) => _lab.Build(p.Direction, ct) with { LogicalPlayerId = "other" });
        Assert.Throws<InvalidDataException>(() => restore.Build(row));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void IdentityChangedAfterPreviewBlocksExecution()
    {
        var row = Complete(); var changed = false;
        var restore = Open(resolver: (p, ct) => _lab.Build(p.Direction, ct) with { LogicalPlayerId = changed ? "other" : p.LogicalPlayerId });
        var plan = restore.Build(row); changed = true;
        Assert.Throws<InvalidDataException>(() => restore.Execute(plan));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void ExternalWriterBlocksExecution()
    {
        var row = Complete(); var busy = false; var restore = Open(() => busy); var plan = restore.Build(row); busy = true;
        Assert.Throws<InvalidOperationException>(() => restore.Execute(plan));
        Check(row.Plan!.DestinationPath, plan.Transfer.DestinationManifest);
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void PendingWorkspaceBlocksRestore()
    {
        var row = Complete(); var restore = Open(); var plan = restore.Build(row);
        Directory.CreateDirectory(Path.Combine(_lab.Root, ".ssa-nxemu-transaction-unmatched"));
        Assert.Throws<InvalidDataException>(() => restore.Execute(plan));
        Assert.Throws<InvalidDataException>(() => restore.Build(row));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void CancellationBeforeExecutionDoesNotWrite()
    {
        var row = Complete(); var restore = Open(); var plan = restore.Build(row);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => restore.Execute(plan, cts.Token));
        Check(row.Plan!.DestinationPath, plan.Transfer.DestinationManifest);
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void EqualRestoreIsNoOp()
    {
        var row = Complete(); var restore = Open();
        Assert.True(restore.Execute(restore.Build(row)).Changed);
        var again = restore.Build(row);
        Assert.Empty(again.Transfer.Changes);
        Assert.False(restore.Execute(again).Changed);
        Assert.Equal(2, Transactions);
    }

    [Theory]
    [InlineData(1)] // DestinationMoved
    [InlineData(2)] // Installed
    public void InjectedFailureRollsBackAndKeepsVerifiedBackup(int failure)
    {
        var row = Complete(); var restore = Open(checkpoint: cp => { if ((int)cp == failure) throw new IOException("injected"); });
        var plan = restore.Build(row);
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => restore.Execute(plan));
        Assert.True(error.DestinationRestored);
        Assert.False(error.RecoveryRequired);
        Check(plan.Transfer.DestinationPath, plan.Transfer.DestinationManifest);
        Check(error.BackupPath, plan.Transfer.DestinationManifest);
        Check(row.BackupPath!, row.Plan!.DestinationManifest);
        Assert.Contains(List(), r => r.Transaction.State == NxEmuRecoveryState.RecordedRolledBack);
    }

    [Fact]
    public void MissingDestinationIsNotRecreated()
    {
        var row = Complete(); Directory.Move(row.Plan!.DestinationPath, row.Plan!.DestinationPath + "-removed");
        Assert.ThrowsAny<IOException>(() => Open().Build(row));
        Assert.False(Directory.Exists(row.Plan!.DestinationPath));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void IneligibleRowsAreNotRestorable()
    {
        var row = Complete();
        Assert.False(NxEmuBackupRestore.CanRestore(row with { Integrity = NxEmuBackupIntegrity.Unverified }));
        Assert.False(NxEmuBackupRestore.CanRestore(row with { Transaction = row.Transaction with { State = NxEmuRecoveryState.RecordedRolledBack } }));
        Assert.False(NxEmuBackupRestore.CanRestore(row with { Plan = row.Plan! with { NativeId = null, Layout = "device", FolderAlias = "Device", LogicalPlayerId = null } }));
    }

    [Fact]
    public void ForgedBackupPathOrDestinationIsBlocked()
    {
        var row = Complete(); var restore = Open();
        Assert.Throws<InvalidDataException>(() => restore.Build(row with { BackupPath = _lab.FolderRoot }));
        var plan = restore.Build(row);
        Assert.Throws<InvalidDataException>(() => restore.Execute(plan with { Transfer = plan.Transfer with { DestinationPath = _lab.Root } }));
        Assert.Equal(1, Transactions);
    }

    [Fact]
    public void InterruptedRestoreUsesExistingRecoveryProtocol()
    {
        var row = Complete(); var destination = row.Plan!.DestinationPath;
        var restore = Open(checkpoint: cp =>
        {
            if (cp != NxEmuSyncCheckpoint.DestinationMoved) return;
            Directory.CreateDirectory(destination); // simulated competing writer prevents rollback
            throw new IOException("injected");
        });
        var plan = restore.Build(row);
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => restore.Execute(plan));
        Assert.True(error.RecoveryRequired);
        Assert.False(error.DestinationRestored);
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Directory.Delete(destination); // test fixture only; never delete user data for recovery
        var recovery = new NxEmuFolderSyncRecovery(() => false);
        var id = Path.GetFileName(Path.GetDirectoryName(error.BackupPath)!);
        Assert.Equal(NxEmuRecoveryState.MissingDestinationRestorable,
            recovery.Inspect(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, id).State);
        recovery.RestoreMissingDestination(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, id, plan.Transfer);
        Check(destination, plan.Transfer.DestinationManifest);
        Check(row.BackupPath!, row.Plan!.DestinationManifest);
        Assert.Equal(NxEmuRecoveryState.RecordedRolledBack,
            recovery.Inspect(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, id).State);
    }

    public void Dispose() => Directory.Delete(_lab.Root, recursive: true);
}
