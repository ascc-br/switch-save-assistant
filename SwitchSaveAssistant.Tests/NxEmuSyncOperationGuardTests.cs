using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuSyncOperationGuardTests : IDisposable
{
    private const NxEmuFolderSyncDirection Direction = NxEmuFolderSyncDirection.FolderToNxEmu;
    private readonly NxEmuFolderSyncLab _lab = NxEmuFolderSyncLab.Create();
    private NxEmuFolderSyncPlan Plan() => _lab.Build(Direction, default);
    private NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan p, NxEmuFolderSyncExecutor? executor = null) =>
        (executor ?? new NxEmuFolderSyncExecutor(emulatorRunning: () => false)).Execute(p, _lab.NxRoot, _lab.FolderRoot,
            _lab.BackupRoot, ct => _lab.Build(p.Direction, ct));
    private NxEmuFolderSyncRecovery Recovery => new(() => false);
    private IReadOnlyList<NxEmuRecoveryInspection> Scan() => Recovery.Scan(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot);
    private static void Verify(string path, IReadOnlyDictionary<string, string> manifest) =>
        Assert.True(NxEmuFolderSyncPlanner.Same(manifest, NxEmuFolderSyncPlanner.Snapshot(path, default)));
    private void NoNewBackup() => Assert.Empty(Directory.GetFileSystemEntries(_lab.BackupRoot));

    [Fact]
    public void NamedGuardRejectsForeignOwner()
    {
        var plan = Plan();
        void Check()
        {
            Assert.Throws<InvalidOperationException>(() => Execute(plan));
            Assert.Throws<InvalidOperationException>(() => Scan());
        }
        // Installer can hold the same mutex in its PowerShell process and run just this case.
        if (Environment.GetEnvironmentVariable("SSA_NXEMU_TEST_EXTERNAL_LOCK") == "1") Check();
        else
        {
            using var owner = new Mutex(false, NxEmuSyncOperationGuard.MutexName);
            Assert.True(owner.WaitOne(0));
            try
            {
                Exception? failure = null;
                var other = new Thread(() => { try { Check(); } catch (Exception e) { failure = e; } }) { IsBackground = true };
                other.Start();
                Assert.True(other.Join(TimeSpan.FromSeconds(10)));
                Assert.Null(failure);
            }
            finally { owner.ReleaseMutex(); }
        }
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.DestinationManifest);
        NoNewBackup();
    }

    [Fact]
    public void GuardReleasedAfterException()
    {
        Assert.Throws<IOException>(() => NxEmuFolderSyncExecutor.Exclusive<int>(() => throw new IOException("synthetic")));
        Assert.True(Execute(Plan()).Changed);
    }

    [Fact]
    public void AbandonedGuardDoesNotPreventInspectionOrSafeNewOperation()
    {
        using var owner = new Mutex(false, NxEmuSyncOperationGuard.MutexName);
        var acquired = false;
        var thread = new Thread(() => { acquired = owner.WaitOne(0); }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.True(acquired);
        Assert.Empty(Scan());
        Assert.True(Execute(Plan()).Changed);
    }

    [Fact]
    public void RunningEmulatorPreventsAnyTransferPreparation()
    {
        var plan = Plan();
        Assert.Throws<InvalidOperationException>(() => Execute(plan, new(emulatorRunning: () => true)));
        Verify(plan.DestinationPath, plan.DestinationManifest);
        NoNewBackup();
    }

    [Fact]
    public void EmulatorStartingDuringPreparationAbortsBeforeRename()
    {
        var plan = Plan(); var started = false;
        var executor = new NxEmuFolderSyncExecutor(phase => { if (phase == NxEmuSyncCheckpoint.Prepared) started = true; }, () => started);
        var failure = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Execute(plan, executor));
        Assert.IsType<InvalidOperationException>(failure.InnerException);
        Assert.False(failure.RecoveryRequired);
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.DestinationManifest);
        Assert.Equal(NxEmuRecoveryState.RecordedAborted, Assert.Single(Scan()).State);
    }

    [Fact]
    public void RunningEmulatorDoesNotPreventReadOnlyInspection()
    {
        var result = Execute(Plan());
        var guard = new NxEmuFolderSyncRecovery(() => true);
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, Assert.Single(guard.Scan(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot)).State);
        Assert.True(result.Changed);
    }

    [Fact]
    public void RunningEmulatorPreventsRestoringMissingDestination()
    {
        var plan = Plan(); var result = Execute(plan);
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        File.Delete(Path.Combine(journal, "05-completed.json"));
        Directory.Move(plan.DestinationPath, Path.Combine(result.WorkspacePath!, "staged"));
        var recovery = new NxEmuFolderSyncRecovery(() => true);
        Assert.Throws<InvalidOperationException>(() => recovery.RestoreMissingDestination(_lab.NxRoot, _lab.FolderRoot,
            _lab.BackupRoot, Path.GetFileName(journal), plan));
        Assert.False(Directory.Exists(plan.DestinationPath));
        Verify(Path.Combine(result.WorkspacePath!, "original"), plan.DestinationManifest);
    }

    [Fact]
    public void UnreadableJournalBlocksBeforeBackup()
    {
        var plan = Plan();
        var journal = Path.Combine(_lab.BackupRoot, "20261206-000000-000-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "plan.json"), "{");
        Assert.Throws<InvalidDataException>(() => Execute(plan));
        Assert.Equal(NxEmuRecoveryState.Unreadable, Assert.Single(Scan()).State);
        Assert.Equal(journal, Assert.Single(Directory.GetDirectories(_lab.BackupRoot)));
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Fact]
    public void OrphanWorkspaceBlocksBeforeBackupEvenWithoutJournal()
    {
        var plan = Plan();
        var orphan = Path.Combine(_lab.Root, ".ssa-nxemu-transaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(orphan);
        if (OperatingSystem.IsWindows()) File.SetAttributes(orphan, File.GetAttributes(orphan) | FileAttributes.Hidden);
        File.WriteAllText(Path.Combine(orphan, "keep.dat"), "preserve");
        Assert.Equal(NxEmuRecoveryState.OrphanWorkspace, Assert.Single(Scan()).State);
        Assert.Throws<InvalidDataException>(() => Execute(plan));
        Assert.Equal("preserve", File.ReadAllText(Path.Combine(orphan, "keep.dat")));
        Verify(plan.DestinationPath, plan.DestinationManifest);
        NoNewBackup();
    }

    [Fact]
    public void InstalledUnconfirmedBlocksNewTransferEvenIfCurrentSavesMatch()
    {
        var result = Execute(Plan());
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        File.Delete(Path.Combine(journal, "05-completed.json"));
        Assert.Equal(NxEmuRecoveryState.InstalledUnconfirmed, Assert.Single(Scan()).State);
        var current = Plan();
        Assert.Throws<InvalidDataException>(() => Execute(current));
        Assert.Single(Directory.GetDirectories(_lab.BackupRoot));
        Verify(current.DestinationPath, current.DestinationManifest);
    }

    [Fact]
    public void HistoricalCompletedJournalDoesNotBlockNewTransfer()
    {
        Assert.True(Execute(Plan()).Changed);
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, Assert.Single(Scan()).State);
        var current = Plan();
        File.WriteAllText(Path.Combine(current.SourcePath, "progress.dat"), "next version");
        Assert.True(Execute(Plan()).Changed);
        Assert.Equal(2, Scan().Count);
        Assert.All(Scan(), item => Assert.Equal(NxEmuRecoveryState.RecordedCompleted, item.State));
    }

    [Fact]
    public void MissingDestinationBlocksAnotherTransferBeforeRefresh()
    {
        var plan = Plan(); var result = Execute(plan);
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        File.Delete(Path.Combine(journal, "05-completed.json"));
        Directory.Move(plan.DestinationPath, Path.Combine(result.WorkspacePath!, "staged"));
        Assert.Equal(NxEmuRecoveryState.MissingDestinationRestorable, Assert.Single(Scan()).State);
        Assert.Throws<InvalidDataException>(() => Execute(plan));
        Assert.False(Directory.Exists(plan.DestinationPath));
        Verify(Path.Combine(result.WorkspacePath!, "original"), plan.DestinationManifest);
        Assert.Single(Directory.GetDirectories(_lab.BackupRoot));
    }

    [Fact]
    public void OriginalIntactWithoutTerminalMarkerStillRequiresReview()
    {
        var plan = Plan(); var result = Execute(plan);
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        foreach (var name in new[] { "05-completed", "04-staged-installed", "03-original-moved", "02-before-move-original" })
            File.Delete(Path.Combine(journal, name + ".json"));
        Directory.Move(plan.DestinationPath, Path.Combine(result.WorkspacePath!, "staged"));
        Directory.Move(Path.Combine(result.WorkspacePath!, "original"), plan.DestinationPath);
        Assert.Equal(NxEmuRecoveryState.OriginalIntact, Assert.Single(Scan()).State);
        Assert.Throws<InvalidDataException>(() => Execute(plan));
        Verify(plan.DestinationPath, plan.DestinationManifest);
        Assert.Single(Directory.GetDirectories(_lab.BackupRoot));
    }

    public void Dispose() => Directory.Delete(_lab.Root, recursive: true);
}
