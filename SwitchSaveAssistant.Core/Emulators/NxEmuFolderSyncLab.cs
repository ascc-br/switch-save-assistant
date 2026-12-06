using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("SwitchSaveAssistant")]

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Temporary 15J-B UI fixture. No configured roots or user-supplied paths are accepted.
/// Each launch owns a new synthetic tree; the real catalog never invokes the executor.
/// Retain all artifacts for inspection. Remove this laboratory entry point before release.</summary>
internal sealed class NxEmuFolderSyncLab : INxEmuSyncLab
{
    internal const string Title = "0100000000001000";
    internal const string Player = "LabPlayer";
    private const string Native = "0123456789ABCDEF0123456789ABCDEF";
    public string Root { get; }
    public string NxRoot => Path.Combine(Root, "nx");
    public string FolderRoot => Path.Combine(Root, "folder");
    public string BackupRoot => Path.Combine(Root, "backups");
    public bool IsValidSaveLab => false;
    private string NxPath => Path.Combine(NxRoot, "nand", "user", "save", "account", Native, Title, "0");
    private string FolderPath => Path.Combine(FolderRoot, "Installed games", "SyntheticGame", Player);

    private NxEmuFolderSyncLab(string root) => Root = root;

    internal static NxEmuFolderSyncLab Create()
    {
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(Path.GetTempPath()));
        var lab = new NxEmuFolderSyncLab(Directory.CreateTempSubdirectory("SSA-NxEmu-Lab-").FullName);
        Directory.CreateDirectory(lab.NxPath);
        Directory.CreateDirectory(lab.FolderPath);
        Directory.CreateDirectory(lab.BackupRoot);
        File.WriteAllText(Path.Combine(lab.NxPath, "common.dat"), "synthetic common");
        File.WriteAllText(Path.Combine(lab.FolderPath, "common.dat"), "synthetic common");
        File.WriteAllText(Path.Combine(lab.NxPath, "progress.dat"), "synthetic NxEmu progress");
        File.WriteAllText(Path.Combine(lab.FolderPath, "progress.dat"), "synthetic Folder progress");
        File.WriteAllText(Path.Combine(lab.NxPath, "nx-only.dat"), "synthetic old slot");
        File.WriteAllText(Path.Combine(lab.FolderPath, "folder-only.dat"), "synthetic alternate slot");
        Directory.CreateDirectory(Path.Combine(lab.FolderPath, "nested"));
        File.WriteAllText(Path.Combine(lab.FolderPath, "nested", "settings.xml"), "<synthetic />");
        return lab;
    }

    public NxEmuFolderSyncPlan Build(NxEmuFolderSyncDirection direction, CancellationToken token)
    {
        // Only fixture identities; the real catalog and settings are intentionally not read here.
        var row = new NxEmuFolderComparison(Title, "lab-player", Player,
            [new NxEmuSaveEntry(Title, Player, "account", 1) { NativeId = Native, SavePath = NxPath }],
            [new NxEmuFolderSaveEntry(Title, Player, FolderPath)], NxEmuFolderState.Divergent);
        return new NxEmuFolderSyncPlanner().Build(row, row, NxRoot, FolderRoot, direction, token);
    }

    public NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan approved, CancellationToken token) =>
        new NxEmuFolderSyncExecutor().Execute(approved, NxRoot, FolderRoot, BackupRoot,
            ct => Build(approved.Direction, ct), token);
}
