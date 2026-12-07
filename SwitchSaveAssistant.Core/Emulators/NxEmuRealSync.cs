using System.Diagnostics;
using SwitchSaveAssistant.Core.Backups;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Explicitly enabled personal-save pilot. The caller must resolve a fresh comparison
/// and obtain confirmation; this is not a sandbox or an OS lock against external writers.</summary>
internal sealed class NxEmuRealSync
{
    private readonly Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> _build;
    private readonly Func<bool> _busy;
    internal string NxRoot { get; }
    internal string FolderRoot { get; }
    internal string BackupRoot { get; }

    internal NxEmuRealSync(string nxRoot, string folderRoot,
        Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> build,
        Func<bool>? busy = null, string? testBackupRoot = null)
    {
        NxRoot = NxEmuFolderSyncExecutor.SafeRoot(nxRoot);
        FolderRoot = NxEmuFolderSyncExecutor.SafeRoot(folderRoot);
        BackupRoot = NxEmuFolderSyncPlanner.Normalize(testBackupRoot ?? new SafetyBackupCatalogService().NxEmuRoot(NxRoot, FolderRoot));
        if (NxEmuFolderSyncExecutor.Overlap(NxRoot, FolderRoot) ||
            NxEmuFolderSyncExecutor.Overlap(NxRoot, BackupRoot) || NxEmuFolderSyncExecutor.Overlap(FolderRoot, BackupRoot))
            throw new InvalidDataException("Save and backup roots must be disjoint.");
        _build = build ?? throw new ArgumentNullException(nameof(build));
        _busy = busy ?? IsExternalWriterRunning;
    }

    internal static bool CanExecute(NxEmuFolderComparison row) => NxEmuFolderSyncPlanner.CanPreview(row) &&
        !string.IsNullOrWhiteSpace(row.LogicalPlayerId) && row.NxEmuEntries[0].NativeId is not null &&
        (row.NxEmuEntries[0].Layout is "account" or "Legado") &&
        !string.Equals(row.FolderEntries[0].Alias, "Device", StringComparison.OrdinalIgnoreCase);

    internal NxEmuFolderSyncPlan Build(NxEmuFolderSyncDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var plan = _build(direction, token);
        if (plan.Direction != direction || string.IsNullOrWhiteSpace(plan.LogicalPlayerId) ||
            plan.NativeId is null || plan.NativeId.Length != 32 || !plan.NativeId.All(Uri.IsHexDigit) ||
            plan.NativeId.All(c => c == '0') || plan.Layout is not ("account" or "Legado") ||
            string.IsNullOrWhiteSpace(plan.FolderAlias) || string.Equals(plan.FolderAlias, "Device", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Real pilot supports verified personal saves only.");
        var fromNx = direction switch
        {
            NxEmuFolderSyncDirection.NxEmuToFolder => true,
            NxEmuFolderSyncDirection.FolderToNxEmu => false,
            _ => throw new InvalidDataException("Unknown direction.")
        };
        var src = NxEmuFolderSyncExecutor.SafeRoot(plan.SourcePath);
        var dst = NxEmuFolderSyncExecutor.SafeRoot(plan.DestinationPath);
        if (!NxEmuFolderSyncExecutor.StrictChild(fromNx ? NxRoot : FolderRoot, src) ||
            !NxEmuFolderSyncExecutor.StrictChild(fromNx ? FolderRoot : NxRoot, dst))
            throw new InvalidDataException("Plan escapes the selected roots.");
        return plan;
    }

    internal NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan approved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireQuiet();
        var fresh = Build(approved.Direction, token);
        if (!NxEmuFolderSyncPlanner.SamePlan(approved, fresh))
            throw new InvalidDataException("Approved plan changed. Reopen the comparison.");
        if (NxEmuFolderSyncPlanner.Same(fresh.SourceManifest, fresh.DestinationManifest))
            return new(false, null, null, fresh.SourceManifest.Count);
        token.ThrowIfCancellationRequested();
        RequireQuiet();
        EnsureBackupDirectory(BackupRoot);
        // The executor independently acquires the shared operation guard and checks pending journals,
        // paths, manifests and external writers again before the irreversible section.
        return new NxEmuFolderSyncExecutor(emulatorRunning: _busy).Execute(approved, NxRoot, FolderRoot, BackupRoot,
            ct => { RequireQuiet(); return Build(approved.Direction, ct); }, token);
    }

    private void RequireQuiet()
    {
        if (_busy()) throw new InvalidOperationException("Close emulators, cloud sync clients and other SSA processes before the real transfer.");
    }

    private static void EnsureBackupDirectory(string path)
    {
        if (Directory.Exists(path)) { NxEmuFolderSyncExecutor.SafeRoot(path); return; }
        var parent = Path.GetDirectoryName(path) ?? throw new InvalidDataException("Invalid backup directory.");
        EnsureBackupDirectory(parent);
        NxEmuFolderSyncExecutor.EnsureAbsent(path);
        Directory.CreateDirectory(path);
        NxEmuFolderSyncExecutor.SafeRoot(path);
    }

    // Conservative process-name check, not proof of exclusive access. The user must also
    // stop unrecognized clients and prevent external writes during the operation.
    internal static bool IsExternalWriterRunning()
    {
        foreach (var name in new[] { "NxEmu", "Eden", "Ryujinx", "Dropbox", "OneDrive", "GoogleDriveFS", "Nextcloud", "Syncthing", "SwitchSaveAssistant", "SwitchSaveAssistant.Probe" })
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Any(p => p.Id != Environment.ProcessId)) return true; }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        return false;
    }
}
