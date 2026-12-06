using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuFolderSyncLabTests : IDisposable
{
    private readonly NxEmuFolderSyncLab _lab = NxEmuFolderSyncLab.Create();

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu)]
    public void LabTransfersOnlySyntheticPayloadAndPreservesBackup(NxEmuFolderSyncDirection direction)
    {
        var plan = _lab.Build(direction, default);
        Assert.Equal(3, direction == NxEmuFolderSyncDirection.NxEmuToFolder ? plan.SourceManifest.Count : plan.DestinationManifest.Count);
        Assert.Equal(4, direction == NxEmuFolderSyncDirection.FolderToNxEmu ? plan.SourceManifest.Count : plan.DestinationManifest.Count);
        Assert.True(NxEmuFolderSyncPlanner.Contains(_lab.Root, plan.SourcePath));
        Assert.True(NxEmuFolderSyncPlanner.Contains(_lab.Root, plan.DestinationPath));
        var result = _lab.Execute(plan, default);
        Assert.True(result.Changed);
        Assert.True(NxEmuFolderSyncPlanner.Contains(_lab.BackupRoot, result.BackupPath!));
        Assert.True(NxEmuFolderSyncPlanner.Contains(_lab.Root, result.WorkspacePath!));
        Assert.True(NxEmuFolderSyncPlanner.Same(plan.DestinationManifest, NxEmuFolderSyncPlanner.Snapshot(result.BackupPath!, default)));
        Assert.True(NxEmuFolderSyncPlanner.Same(plan.SourceManifest, NxEmuFolderSyncPlanner.Snapshot(plan.SourcePath, default)));
        Assert.Empty(_lab.Build(direction, default).Changes);
    }

    [Fact]
    public void PlanFromAnotherLabIsRejectedWithoutWriting()
    {
        var another = NxEmuFolderSyncLab.Create();
        try
        {
            var plan = another.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
            Assert.Throws<InvalidDataException>(() => _lab.Execute(plan, default));
            Assert.Empty(Directory.GetFileSystemEntries(_lab.BackupRoot));
            Assert.Empty(Directory.GetFileSystemEntries(another.BackupRoot));
        }
        finally { Directory.Delete(another.Root, recursive: true); }
    }

    [Fact]
    public void ChangedSyntheticPayloadInvalidatesApprovedPlan()
    {
        var plan = _lab.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        File.WriteAllText(Path.Combine(plan.SourcePath, "progress.dat"), "new synthetic progress");
        Assert.Throws<InvalidDataException>(() => _lab.Execute(plan, default));
        Assert.Empty(Directory.GetFileSystemEntries(_lab.BackupRoot));
        Assert.True(NxEmuFolderSyncPlanner.Same(plan.DestinationManifest, NxEmuFolderSyncPlanner.Snapshot(plan.DestinationPath, default)));
    }

    public void Dispose() => Directory.Delete(_lab.Root, recursive: true);
}
