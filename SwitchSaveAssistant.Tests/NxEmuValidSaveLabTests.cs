using System.Text.Json.Nodes;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuValidSaveLabTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("SSA-ValidLabRunTests-");
    private readonly List<string> _sessions = [];
    private string NxRoot => Path.Combine(_temp.FullName, "nx");
    private string FolderRoot => Path.Combine(_temp.FullName, "folder");
    private string NxPath(bool legacy) => legacy
        ? Path.Combine(NxRoot, "nand", "user", "save", "0000000000000000",
            Convert.ToHexString(Convert.FromHexString(Native).Reverse().ToArray()), Title)
        : Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "Game", "Player");

    private NxEmuValidSaveLabPreparation.Session Prepare(bool legacy = false, bool equal = false)
    {
        var n = NxPath(legacy);
        Directory.CreateDirectory(n);
        Directory.CreateDirectory(FolderPath);
        File.WriteAllText(Path.Combine(n, "progress"), "nx");
        File.WriteAllText(Path.Combine(n, "nx-only"), "nx-only");
        File.WriteAllText(Path.Combine(FolderPath, "progress"), equal ? "nx" : "folder");
        File.WriteAllText(Path.Combine(FolderPath, equal ? "nx-only" : "folder-only"), equal ? "nx-only" : "folder-only");
        var session = new NxEmuValidSaveLabPreparation(() => false).Prepare(NxRoot, n, FolderRoot, FolderPath, Title);
        _sessions.Add(session.Root);
        return session;
    }

    private static NxEmuValidSaveLab Open(NxEmuValidSaveLabPreparation.Session s) => NxEmuValidSaveLab.Open(s.Root, () => false);
    private static IReadOnlyDictionary<string, string> Snapshot(string p) => NxEmuFolderSyncPlanner.Snapshot(p, default);
    private static void Same(IReadOnlyDictionary<string, string> expected, string p) => Assert.True(NxEmuFolderSyncPlanner.Same(expected, Snapshot(p)));

    [Theory]
    [InlineData(false, NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(false, NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData(true, NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(true, NxEmuFolderSyncDirection.FolderToNxEmu)]
    public void TransferReplacesOnlyIsolatedDestinationAndPreservesBackup(bool legacy, NxEmuFolderSyncDirection direction)
    {
        var s = Prepare(legacy);
        var n = Snapshot(NxPath(legacy));
        var f = Snapshot(FolderPath);
        var lab = Open(s);
        Assert.Equal("Game", lab.GameName);
        Assert.Equal("Player", lab.FolderAlias);
        Assert.Equal(Title, lab.TitleId);
        var plan = lab.Build(direction, default);
        var result = lab.Execute(plan, default);
        Assert.True(result.Changed);
        Same(plan.SourceManifest, plan.SourcePath);
        Same(plan.SourceManifest, plan.DestinationPath);
        Same(plan.DestinationManifest, result.BackupPath!);
        Same(n, NxPath(legacy));
        Same(f, FolderPath);
        Assert.True(File.Exists(Path.Combine(s.Root, "transfer-attempted.json")));
        Assert.ThrowsAny<IOException>(() => Open(s));
    }

    [Fact]
    public void EqualCopiesDoNotClaimOrExecute()
    {
        var s = Prepare(equal: true);
        var lab = Open(s);
        var plan = lab.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        Assert.Empty(plan.Changes);
        Assert.Throws<InvalidDataException>(() => lab.Execute(plan, default));
        Assert.False(File.Exists(Path.Combine(s.Root, "transfer-attempted.json")));
        Assert.Empty(Directory.GetFileSystemEntries(s.BackupRoot));
    }

    [Fact]
    public void ChangedCopyAfterPreviewIsRejectedBeforeClaim()
    {
        var s = Prepare();
        var lab = Open(s);
        var plan = lab.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        File.WriteAllText(Path.Combine(s.FolderPayload, "progress"), "changed");
        Assert.Throws<InvalidDataException>(() => lab.Execute(plan, default));
        Assert.False(File.Exists(Path.Combine(s.Root, "transfer-attempted.json")));
        Assert.Empty(Directory.GetFileSystemEntries(s.BackupRoot));
    }

    [Fact]
    public void ChangedReceiptAfterOpenIsRejected()
    {
        var s = Prepare();
        var lab = Open(s);
        File.AppendAllText(s.Receipt, " ");
        Assert.Throws<InvalidDataException>(() => lab.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default));
    }

    [Fact]
    public void MissingCompletionMarkerIsRejected()
    {
        var s = Prepare();
        File.Delete(Path.Combine(s.Root, "preparation-completed.json"));
        Assert.ThrowsAny<IOException>(() => Open(s));
    }

    [Fact]
    public void ReceiptCannotRedirectToOriginalPayload()
    {
        var s = Prepare();
        var doc = JsonNode.Parse(File.ReadAllText(s.Receipt))!;
        doc["Session"]!["NxPayload"] = NxPath(false);
        File.WriteAllText(s.Receipt, doc.ToJsonString());
        Assert.Throws<InvalidDataException>(() => Open(s));
    }

    [Fact]
    public void NonSessionRootIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => NxEmuValidSaveLab.Open(_temp.FullName, () => false));
    }

    [Fact]
    public void UnexpectedBackupArtifactBlocksUse()
    {
        var s = Prepare();
        File.WriteAllText(Path.Combine(s.BackupRoot, "existing"), "preserve");
        Assert.Throws<InvalidDataException>(() => Open(s));
    }

    [Fact]
    public void RunningEmulatorBlocksUse()
    {
        var s = Prepare();
        Assert.Throws<InvalidOperationException>(() => NxEmuValidSaveLab.Open(s.Root, () => true));
    }

    [Fact]
    public void DurableClaimBlocksAnotherAlreadyOpenedInstance()
    {
        var s = Prepare();
        var first = Open(s);
        var second = Open(s);
        var p1 = first.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        var p2 = second.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default);
        first.Execute(p1, default);
        Assert.ThrowsAny<IOException>(() => second.Execute(p2, default));
        Assert.Single(Directory.GetDirectories(s.BackupRoot));
    }

    [Fact]
    public void ChangedOriginalsAfterPreparationAreNotReadOrWrittenByLab()
    {
        var s = Prepare();
        File.WriteAllText(Path.Combine(NxPath(false), "progress"), "new original progress");
        File.WriteAllText(Path.Combine(FolderPath, "progress"), "new folder progress");
        var n = Snapshot(NxPath(false));
        var f = Snapshot(FolderPath);
        var lab = Open(s);
        lab.Execute(lab.Build(NxEmuFolderSyncDirection.FolderToNxEmu, default), default);
        Same(n, NxPath(false));
        Same(f, FolderPath);
    }

    [Fact]
    public void ForgedApprovedDestinationIsRejectedBeforeClaim()
    {
        var s = Prepare();
        var lab = Open(s);
        var plan = lab.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default) with { DestinationPath = FolderPath };
        Assert.Throws<InvalidDataException>(() => lab.Execute(plan, default));
        Assert.False(File.Exists(Path.Combine(s.Root, "transfer-attempted.json")));
        Assert.Empty(Directory.GetFileSystemEntries(s.BackupRoot));
    }

    [Fact]
    public void FailureAfterClaimDoesNotAllowReuse()
    {
        var s = Prepare();
        var checks = 0;
        var lab = NxEmuValidSaveLab.Open(s.Root, () => ++checks >= 4);
        var plan = lab.Build(NxEmuFolderSyncDirection.NxEmuToFolder, default);
        Assert.Throws<InvalidOperationException>(() => lab.Execute(plan, default));
        Assert.True(File.Exists(Path.Combine(s.Root, "transfer-attempted.json")));
        Assert.ThrowsAny<IOException>(() => Open(s));
        Assert.Empty(Directory.GetFileSystemEntries(s.BackupRoot));
    }

    public void Dispose()
    {
        foreach (var session in _sessions) Directory.Delete(session, recursive: true);
        _temp.Delete(recursive: true);
    }
}
