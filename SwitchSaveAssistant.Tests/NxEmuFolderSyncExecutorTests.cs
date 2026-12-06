using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

[Collection("NxEmu sync engine")]
public sealed class NxEmuFolderSyncExecutorTests : IDisposable
{
    private const string Title = "010082400BCC6000";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("NxExecute-");
    private string NxRoot => Path.Combine(_temp.FullName, "nx");
    private string FolderRoot => Path.Combine(_temp.FullName, "folder");
    private string BackupRoot => Path.Combine(_temp.FullName, "backups");
    private string NxPath => Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "Goose", "Player");
    private NxEmuFolderComparison Pair(bool equal = false)
    {
        Directory.CreateDirectory(NxPath);
        Directory.CreateDirectory(FolderPath);
        Directory.CreateDirectory(BackupRoot);
        File.WriteAllText(Path.Combine(NxPath, "same"), "same");
        File.WriteAllText(Path.Combine(FolderPath, "same"), equal ? "same" : "folder-version");
        if (!equal)
        {
            File.WriteAllText(Path.Combine(NxPath, "Goose0"), "nx-progress");
            File.WriteAllText(Path.Combine(FolderPath, "Goose1"), "folder-progress");
            File.WriteAllText(Path.Combine(FolderPath, "SaveTime1"), "time");
            Directory.CreateDirectory(Path.Combine(FolderPath, "nested"));
            File.WriteAllText(Path.Combine(FolderPath, "nested", "ControlBinding.xml"), "controls");
            File.WriteAllText(Path.Combine(FolderPath, ".yuzu_save_size"), "no implicit exclusion");
        }
        return new(Title, "player", "Player", [new NxEmuSaveEntry(Title, "Native", "account", 1)
            { NativeId = Native, SavePath = NxPath }], [new NxEmuFolderSaveEntry(Title, "Player", FolderPath)],
            equal ? NxEmuFolderState.Equal : NxEmuFolderState.Divergent);
    }
    private NxEmuFolderSyncPlan Plan(NxEmuFolderComparison row, NxEmuFolderSyncDirection direction = NxEmuFolderSyncDirection.FolderToNxEmu,
        CancellationToken token = default) => new NxEmuFolderSyncPlanner().Build(row, row, NxRoot, FolderRoot, direction, token);
    private NxEmuFolderSyncExecutionResult Run(NxEmuFolderComparison row, NxEmuFolderSyncPlan plan,
        NxEmuFolderSyncExecutor? executor = null, Func<CancellationToken, NxEmuFolderSyncPlan>? refresh = null,
        CancellationToken token = default, string? backupRoot = null) => (executor ?? new()).Execute(plan, NxRoot, FolderRoot,
        backupRoot ?? BackupRoot, refresh ?? (ct => Plan(row, plan.Direction, ct)), token);
    private static void Verify(string path, IReadOnlyDictionary<string, string> manifest) =>
        Assert.True(NxEmuFolderSyncPlanner.Same(manifest, NxEmuFolderSyncPlanner.Snapshot(path, default)));
    private void AssertNoArtifacts()
    {
        Assert.Empty(Directory.GetFileSystemEntries(BackupRoot));
        Assert.Empty(Directory.GetDirectories(_temp.FullName, ".ssa-nxemu-transaction-*"));
    }

    [Theory]
    [InlineData(NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData(NxEmuFolderSyncDirection.FolderToNxEmu)]
    public void FullReplacementPreservesSourceBackupAndOriginal(NxEmuFolderSyncDirection direction)
    {
        var row = Pair(); var plan = Plan(row, direction);
        var result = Run(row, plan);
        Assert.True(result.Changed);
        Assert.Equal(plan.SourceManifest.Count, result.FileCount);
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.SourceManifest);
        Verify(result.BackupPath!, plan.DestinationManifest);
        Verify(Path.Combine(result.WorkspacePath!, "original"), plan.DestinationManifest);
        var journal = Path.GetDirectoryName(result.BackupPath!)!;
        Assert.True(File.Exists(Path.Combine(journal, "plan.json")));
        Assert.True(File.Exists(Path.Combine(journal, "05-completed.json")));
        Assert.False(Directory.Exists(Path.Combine(result.WorkspacePath!, "staged")));
        Assert.False(NxEmuFolderSyncPlanner.Contains(NxRoot, result.WorkspacePath!));
        Assert.False(NxEmuFolderSyncPlanner.Contains(FolderRoot, result.WorkspacePath!));
    }

    [Theory]
    [InlineData("Legado", false, NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData("Legado", false, NxEmuFolderSyncDirection.NxEmuToFolder)]
    [InlineData("Legado", true, NxEmuFolderSyncDirection.FolderToNxEmu)]
    [InlineData("device", true, NxEmuFolderSyncDirection.NxEmuToFolder)]
    public void RecognizedLegacyAndDeviceLayoutsRetainTheirIdentity(string layout, bool shared, NxEmuFolderSyncDirection direction)
    {
        var native = shared ? null : Native;
        var reversed = shared ? new string('0', 32) : Convert.ToHexString(Convert.FromHexString(Native).Reverse().ToArray());
        var root = Path.Combine(NxRoot, "nand", "user", "save");
        var nx = layout == "Legado" ? Path.Combine(root, "0000000000000000", reversed, Title) :
            Path.Combine(root, "device", Title, "0");
        var alias = shared ? "Device" : "Player";
        var folder = Path.Combine(FolderRoot, "Installed games", "Goose", alias);
        Directory.CreateDirectory(nx);
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(BackupRoot);
        File.WriteAllText(Path.Combine(nx, "Goose0"), "nx-progress");
        File.WriteAllText(Path.Combine(folder, "Goose1"), "folder-progress");
        var row = new NxEmuFolderComparison(Title, shared ? null : "player", shared ? null : "Player",
            [new NxEmuSaveEntry(Title, alias, layout, 1) { NativeId = native, SavePath = nx }],
            [new NxEmuFolderSaveEntry(Title, alias, folder)], NxEmuFolderState.Divergent);
        var plan = Plan(row, direction);
        var result = Run(row, plan);
        Assert.True(result.Changed);
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.SourceManifest);
        Verify(result.BackupPath!, plan.DestinationManifest);
        Assert.Equal(native, plan.NativeId);
        Assert.Equal(alias, plan.FolderAlias);
    }

    [Fact]
    public void EqualSaveDoesNotCreateBackupOrWorkspace()
    {
        var row = Pair(equal: true); var plan = Plan(row);
        var result = Run(row, plan);
        Assert.False(result.Changed);
        Assert.Null(result.BackupPath);
        AssertNoArtifacts();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StalePlanBeforePreparationDoesNotWrite(bool sourceChanged)
    {
        var row = Pair(); var plan = Plan(row);
        File.WriteAllText(Path.Combine(sourceChanged ? plan.SourcePath : plan.DestinationPath, "same"), "changed");
        Assert.Throws<InvalidDataException>(() => Run(row, plan));
        AssertNoArtifacts();
    }

    [Fact]
    public void ChangedPlayerBeforePreparationDoesNotWrite()
    {
        var row = Pair(); var plan = Plan(row);
        Assert.Throws<InvalidDataException>(() => Run(row, plan, refresh: ct => Plan(row with { LogicalPlayerId = "other" }, token: ct)));
        AssertNoArtifacts();
    }

    [Fact]
    public void BackupRootInsideSaveRootIsRejected()
    {
        var row = Pair(); var plan = Plan(row);
        Assert.Throws<InvalidDataException>(() => Run(row, plan, backupRoot: FolderPath));
        Verify(plan.DestinationPath, plan.DestinationManifest);
        AssertNoArtifacts();
    }

    [Fact]
    public void MissingBackupRootIsNotCreated()
    {
        var row = Pair(); var plan = Plan(row);
        var missing = Path.Combine(_temp.FullName, "missing");
        Assert.ThrowsAny<IOException>(() => Run(row, plan, backupRoot: missing));
        Assert.False(Directory.Exists(missing));
        AssertNoArtifacts();
    }

    [Fact]
    public void CancelBeforePreparationDoesNotWrite()
    {
        var row = Pair(); var plan = Plan(row);
        Assert.Throws<OperationCanceledException>(() => Run(row, plan, token: new CancellationToken(true)));
        AssertNoArtifacts();
    }

    [Fact]
    public void CancelAfterPreparationLeavesDestinationUntouched()
    {
        var row = Pair(); var plan = Plan(row); using var cancellation = new CancellationTokenSource();
        var executor = new NxEmuFolderSyncExecutor(phase => { if (phase == NxEmuSyncCheckpoint.Prepared) cancellation.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => Run(row, plan, executor, token: cancellation.Token));
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(plan.DestinationPath, plan.DestinationManifest);
        Assert.True(File.Exists(Path.Combine(Assert.Single(Directory.GetDirectories(BackupRoot)), "91-aborted-before-swap.json")));
    }

    [Fact]
    public void CancellationDuringSwapDoesNotInterruptVerification()
    {
        var row = Pair(); var plan = Plan(row); using var cancellation = new CancellationTokenSource();
        var executor = new NxEmuFolderSyncExecutor(phase => { if (phase == NxEmuSyncCheckpoint.DestinationMoved) cancellation.Cancel(); });
        Assert.True(Run(row, plan, executor, token: cancellation.Token).Changed);
        Verify(plan.DestinationPath, plan.SourceManifest);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangeDuringPreparationBlocksReplacement(bool sourceChanged)
    {
        var row = Pair(); var plan = Plan(row);
        var changed = sourceChanged ? plan.SourcePath : plan.DestinationPath;
        var executor = new NxEmuFolderSyncExecutor(phase =>
        {
            if (phase == NxEmuSyncCheckpoint.Prepared) File.WriteAllText(Path.Combine(changed, "same"), "external-change");
        });
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Assert.False(error.RecoveryRequired);
        Assert.Equal("external-change", File.ReadAllText(Path.Combine(changed, "same")));
        Verify(error.BackupPath, plan.DestinationManifest);
        Assert.False(Directory.Exists(Path.Combine(error.WorkspacePath, "original")));
    }

    [Fact]
    public void CorruptedBackupPreventsSwap()
    {
        var row = Pair(); var plan = Plan(row);
        var executor = new NxEmuFolderSyncExecutor(phase =>
        {
            if (phase == NxEmuSyncCheckpoint.Prepared)
                File.WriteAllText(Path.Combine(Assert.Single(Directory.GetDirectories(BackupRoot)), "destination", "same"), "corrupt");
        });
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Assert.False(error.RecoveryRequired);
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Fact]
    public void CorruptedStagingPreventsSwap()
    {
        var row = Pair(); var plan = Plan(row);
        var executor = new NxEmuFolderSyncExecutor(phase =>
        {
            if (phase == NxEmuSyncCheckpoint.Prepared)
                File.WriteAllText(Path.Combine(Assert.Single(Directory.GetDirectories(_temp.FullName, ".ssa-nxemu-transaction-*")), "staged", "same"), "corrupt");
        });
        Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Verify(plan.DestinationPath, plan.DestinationManifest);
    }

    [Theory]
    [InlineData((int)NxEmuSyncCheckpoint.DestinationMoved)]
    [InlineData((int)NxEmuSyncCheckpoint.Installed)]
    public void FailureAfterRenameRestoresOriginal(int checkpoint)
    {
        var failAt = (NxEmuSyncCheckpoint)checkpoint;
        var row = Pair(); var plan = Plan(row);
        var executor = new NxEmuFolderSyncExecutor(phase => { if (phase == failAt) throw new IOException("synthetic failure"); });
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Assert.True(error.DestinationRestored);
        Assert.False(error.RecoveryRequired);
        Verify(plan.DestinationPath, plan.DestinationManifest);
        Verify(plan.SourcePath, plan.SourceManifest);
        Verify(error.BackupPath, plan.DestinationManifest);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(error.BackupPath)!, "90-rolled-back.json")));
        Verify(Path.Combine(error.WorkspacePath, failAt == NxEmuSyncCheckpoint.Installed ? "failed-payload" : "staged"), plan.SourceManifest);
    }

    [Fact]
    public void FinalHashFailurePreservesFailedCopyAndRestoresOriginal()
    {
        var row = Pair(); var plan = Plan(row);
        var executor = new NxEmuFolderSyncExecutor(phase =>
        {
            if (phase == NxEmuSyncCheckpoint.Installed) File.WriteAllText(Path.Combine(plan.DestinationPath, "same"), "corrupt");
        });
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Assert.True(error.DestinationRestored);
        Verify(plan.DestinationPath, plan.DestinationManifest);
        Assert.Equal("corrupt", File.ReadAllText(Path.Combine(error.WorkspacePath, "failed-payload", "same")));
    }

    [Fact]
    public void UnexpectedDestinationIsNeverOverwrittenDuringRollback()
    {
        var row = Pair(); var plan = Plan(row);
        var executor = new NxEmuFolderSyncExecutor(phase =>
        {
            if (phase != NxEmuSyncCheckpoint.DestinationMoved) return;
            Directory.CreateDirectory(plan.DestinationPath);
            File.WriteAllText(Path.Combine(plan.DestinationPath, "external"), "do not overwrite");
        });
        var error = Assert.Throws<NxEmuFolderSyncExecutionException>(() => Run(row, plan, executor));
        Assert.True(error.RecoveryRequired);
        Assert.False(error.DestinationRestored);
        Assert.Equal("do not overwrite", File.ReadAllText(Path.Combine(plan.DestinationPath, "external")));
        Verify(Path.Combine(error.WorkspacePath, "original"), plan.DestinationManifest);
        Verify(error.BackupPath, plan.DestinationManifest);
    }

    public void Dispose() => _temp.Delete(true);
}
