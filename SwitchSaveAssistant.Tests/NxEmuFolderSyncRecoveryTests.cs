using System.Text.Json.Nodes;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuFolderSyncRecoveryTests : IDisposable
{
    private readonly NxEmuFolderSyncLab _lab = NxEmuFolderSyncLab.Create();
    private const NxEmuFolderSyncDirection Direction = NxEmuFolderSyncDirection.FolderToNxEmu;

    private (NxEmuFolderSyncPlan Plan, string Id, string Journal, string Original, string Staged, string Backup) Completed(
        NxEmuFolderSyncDirection direction = Direction)
    {
        var p = _lab.Build(direction, default);
        var result = _lab.Execute(p, default);
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        return (p, Path.GetFileName(journal), journal, Path.Combine(result.WorkspacePath!, "original"),
            Path.Combine(result.WorkspacePath!, "staged"), result.BackupPath!);
    }

    private void Forget(string journal, params string[] names)
    {
        foreach (var name in names) File.Delete(Path.Combine(journal, name + ".json"));
    }

    private NxEmuRecoveryInspection Inspect(string id, CancellationToken token = default) =>
        new NxEmuFolderSyncRecovery().Inspect(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, id, token);
    private void Restore(string id, NxEmuFolderSyncPlan plan, CancellationToken token = default) =>
        new NxEmuFolderSyncRecovery().RestoreMissingDestination(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, id, plan, token);
    private static void Verify(string path, IReadOnlyDictionary<string, string> manifest) =>
        Assert.True(NxEmuFolderSyncPlanner.Same(manifest, NxEmuFolderSyncPlanner.Snapshot(path, default)));

    // Model filesystem states at the crash boundaries using only a synthetic fixture, not process termination.
    private void SimulateMissingDestination(NxEmuFolderSyncPlan plan, string journal, string staged)
    {
        Directory.Move(plan.DestinationPath, staged);
        Forget(journal, "05-completed", "04-staged-installed", "03-original-moved");
    }

    [Fact]
    public void CompletedMarkerIsHistoricalNotCurrentPayloadCertification()
    {
        var t = Completed();
        File.WriteAllText(Path.Combine(t.Plan.DestinationPath, "progress.dat"), "later progress");
        Assert.Equal(NxEmuRecoveryState.RecordedCompleted, Inspect(t.Id).State);
        Assert.Equal("later progress", File.ReadAllText(Path.Combine(t.Plan.DestinationPath, "progress.dat")));
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
    }

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder)]
    public void MissingDestinationRestoresOnlyVerifiedOriginalAndPreservesBackup(NxEmuFolderSyncDirection direction)
    {
        var t = Completed(direction);
        SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        Assert.Equal(NxEmuRecoveryState.MissingDestinationRestorable, Inspect(t.Id).State);
        Assert.False(Directory.Exists(t.Plan.DestinationPath));
        Restore(t.Id, t.Plan);
        Verify(t.Plan.DestinationPath, t.Plan.DestinationManifest);
        Verify(t.Plan.SourcePath, t.Plan.SourceManifest);
        Verify(t.Backup, t.Plan.DestinationManifest);
        Verify(t.Staged, t.Plan.SourceManifest);
        Assert.Equal(NxEmuRecoveryState.RecordedRolledBack, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
    }

    [Fact]
    public void InstalledWithoutCompletionDoesNotAutoFinishOrRestore()
    {
        var t = Completed(); Forget(t.Journal, "05-completed", "04-staged-installed");
        Assert.Equal(NxEmuRecoveryState.InstalledUnconfirmed, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Verify(t.Plan.DestinationPath, t.Plan.SourceManifest);
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Fact]
    public void OriginalAtDestinationBeforeSwapIsLeftIntact()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        Directory.Move(t.Original, t.Plan.DestinationPath);
        Forget(t.Journal, "02-before-move-original");
        Assert.Equal(NxEmuRecoveryState.OriginalIntact, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Verify(t.Plan.DestinationPath, t.Plan.DestinationManifest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorruptionOfEitherOriginalOrBackupBlocksRestoration(bool original)
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        File.WriteAllText(Path.Combine(original ? t.Original : t.Backup, "progress.dat"), "corrupt");
        Assert.Equal(NxEmuRecoveryState.ManualReview, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Assert.False(Directory.Exists(t.Plan.DestinationPath));
    }

    [Fact]
    public void RecreatedDestinationNeverOverwritten()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        Assert.Equal(NxEmuRecoveryState.MissingDestinationRestorable, Inspect(t.Id).State);
        Directory.CreateDirectory(t.Plan.DestinationPath);
        File.WriteAllText(Path.Combine(t.Plan.DestinationPath, "new.dat"), "external");
        Assert.Equal(NxEmuRecoveryState.ManualReview, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Assert.Equal("external", File.ReadAllText(Path.Combine(t.Plan.DestinationPath, "new.dat")));
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Fact]
    public void DifferentTrustedPlanCannotAuthorizeRecovery()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan with { LogicalPlayerId = "someone-else" }));
        Assert.False(Directory.Exists(t.Plan.DestinationPath));
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Theory]
    [InlineData("Workspace")]
    [InlineData("Original")]
    [InlineData("Backup")]
    public void JournalCannotRedirectArtifactPaths(string field)
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        var path = Path.Combine(t.Journal, "plan.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json[field] = t.Plan.SourcePath;
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(NxEmuRecoveryState.Unreadable, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Verify(t.Plan.SourcePath, t.Plan.SourceManifest);
    }

    [Fact]
    public void ScanReportsCorruptAndMissingJournalsWithoutRemovingThem()
    {
        var t = Completed();
        File.WriteAllText(Path.Combine(t.Journal, "plan.json"), "{");
        var incomplete = Path.Combine(_lab.BackupRoot, "20261206-000000-000-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(incomplete);
        var results = new NxEmuFolderSyncRecovery().Scan(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot);
        Assert.Equal(3, results.Count);
        Assert.Equal(2, results.Count(item => item.State == NxEmuRecoveryState.Unreadable));
        Assert.Single(results, item => item.State == NxEmuRecoveryState.OrphanWorkspace);
        Assert.True(Directory.Exists(incomplete));
        Assert.True(File.Exists(Path.Combine(t.Journal, "plan.json")));
    }

    [Fact]
    public void InvalidIdentifierNeverEscapesBackupRoot()
    {
        Assert.Equal(NxEmuRecoveryState.Unreadable, Inspect("../folder").State);
        Assert.Empty(Directory.GetFileSystemEntries(_lab.BackupRoot));
    }

    [Fact]
    public void ConflictingTerminalMarkersRequireManualReview()
    {
        var t = Completed();
        File.Copy(Path.Combine(t.Journal, "05-completed.json"), Path.Combine(t.Journal, "90-rolled-back.json"));
        Assert.Equal(NxEmuRecoveryState.ManualReview, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
    }

    [Fact]
    public void MissingParentDoesNotAuthorizeCreationOfNewLayout()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        var parent = Path.GetDirectoryName(t.Plan.DestinationPath)!;
        Directory.Delete(parent);
        Assert.Equal(NxEmuRecoveryState.ManualReview, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Assert.False(Directory.Exists(parent));
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Fact]
    public void InvalidMarkerDoesNotCertifyCompletion()
    {
        var t = Completed();
        File.WriteAllText(Path.Combine(t.Journal, "05-completed.json"), "{}");
        Assert.Equal(NxEmuRecoveryState.Unreadable, Inspect(t.Id).State);
        Verify(t.Plan.DestinationPath, t.Plan.SourceManifest);
    }

    [Fact]
    public void JournalCannotRedirectPayloadWithinTrustedRoot()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        var path = Path.Combine(t.Journal, "plan.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["Plan"]!.AsObject()["DestinationPath"] = Path.Combine(_lab.NxRoot, "different");
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(NxEmuRecoveryState.Unreadable, Inspect(t.Id).State);
        Assert.Throws<InvalidDataException>(() => Restore(t.Id, t.Plan));
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Fact]
    public void CancelledRecoveryLeavesDestinationAbsentAndOriginalIntact()
    {
        var t = Completed(); SimulateMissingDestination(t.Plan, t.Journal, t.Staged);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Restore(t.Id, t.Plan, cancel.Token));
        Assert.False(Directory.Exists(t.Plan.DestinationPath));
        Verify(t.Original, t.Plan.DestinationManifest);
    }

    [Fact]
    public void RecoveryAndExecutorShareProcessGuard()
    {
        var plan = _lab.Build(Direction, default);
        var executor = new NxEmuFolderSyncExecutor(checkpoint =>
        {
            if (checkpoint == NxEmuSyncCheckpoint.Prepared)
                Assert.Throws<InvalidOperationException>(() => new NxEmuFolderSyncRecovery().Scan(_lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot));
        });
        Assert.True(executor.Execute(plan, _lab.NxRoot, _lab.FolderRoot, _lab.BackupRoot, ct => _lab.Build(Direction, ct)).Changed);
    }

    public void Dispose() => Directory.Delete(_lab.Root, recursive: true);
}
