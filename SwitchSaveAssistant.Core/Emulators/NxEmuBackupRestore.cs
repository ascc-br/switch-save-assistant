using SwitchSaveAssistant.Core.Sync;
using static SwitchSaveAssistant.Core.Emulators.NxEmuFolderSyncExecutor;

namespace SwitchSaveAssistant.Core.Emulators;

internal sealed record NxEmuBackupRestorePlan(string BackupId, string BackupPath,
    NxEmuFolderSyncPlan Historical, NxEmuFolderSyncPlan Transfer);

/// <summary>Explicit restore of a completed, verified personal-save backup to its recorded destination.
/// Requires an independently resolved current pair; never uses the Eden restore protocol.</summary>
internal sealed class NxEmuBackupRestore(string nxRoot, string folderRoot, string backupRoot,
    Func<NxEmuFolderSyncPlan, CancellationToken, NxEmuFolderSyncPlan> resolveCurrent,
    Func<bool>? busy = null, Action<NxEmuSyncCheckpoint>? checkpoint = null)
{
    private readonly Func<bool> _busy = busy ?? NxEmuRealSync.IsExternalWriterRunning;

    internal static bool CanRestore(NxEmuBackupInspection row) =>
        row.Transaction.State == NxEmuRecoveryState.RecordedCompleted &&
        row.Integrity == NxEmuBackupIntegrity.Verified && row.BackupPath is not null &&
        row.Plan is { } p && IsPersonal(p);

    private static bool IsPersonal(NxEmuFolderSyncPlan p) =>
        !string.IsNullOrWhiteSpace(p.LogicalPlayerId) && p.NativeId is { Length: 32 } native &&
        native.All(Uri.IsHexDigit) && native.Any(c => c != '0') && (p.Layout is "account" or "Legado") &&
        !string.IsNullOrWhiteSpace(p.FolderAlias) && !string.Equals(p.FolderAlias, "Device", StringComparison.OrdinalIgnoreCase);

    internal NxEmuBackupRestorePlan Build(NxEmuBackupInspection row, CancellationToken token = default)
    {
        if (!CanRestore(row)) throw new InvalidDataException("Backup is not eligible for restore.");
        return Exclusive(() =>
        {
            NxEmuFolderSyncRecovery.RequireNoPending(nxRoot, folderRoot, backupRoot, token);
            var plan = BuildCore(row.Transaction.Id, row.Plan!, token);
            if (!string.Equals(plan.BackupPath, row.BackupPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup path changed.");
            return plan;
        });
    }

    private NxEmuBackupRestorePlan BuildCore(string id, NxEmuFolderSyncPlan expectedHistory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NxEmuSyncOperationGuard.RequireStopped(_busy);
        var historical = NxEmuFolderSyncRecovery.ReadRestoreHistory(nxRoot, folderRoot, backupRoot, id, token);
        if (!IsPersonal(historical) || !NxEmuFolderSyncPlanner.SamePlan(expectedHistory, historical))
            throw new InvalidDataException("Historical backup identity or manifest changed.");
        var current = resolveCurrent(historical, token);
        // Match every identity/path field, independently of content (the live save may have changed since backup).
        if (!IsPersonal(current) || !NxEmuFolderSyncPlanner.SamePlan(historical,
            current with { SourceManifest = historical.SourceManifest, DestinationManifest = historical.DestinationManifest }))
            throw new InvalidDataException("Current game, player or save paths no longer match the backup.");
        var path = NxEmuFolderSyncRecovery.RestoreSourcePath(backupRoot, id);
        var source = NxEmuFolderSyncPlanner.Snapshot(SafeRoot(path), token);
        if (!NxEmuFolderSyncPlanner.Same(historical.DestinationManifest, source))
            throw new InvalidDataException("Backup changed during restore preparation.");
        var destination = NxEmuFolderSyncPlanner.Snapshot(SafeRoot(current.DestinationPath), token);
        if (!NxEmuFolderSyncPlanner.Same(current.DestinationManifest, destination))
            throw new InvalidDataException("Destination changed during restore preparation.");
        NxEmuFolderSyncPlanner.ValidatePair(source, destination);
        var changes = new ManifestComparisonService().Compare(destination, source).Changes;
        var transfer = current with { SourceManifest = source, DestinationManifest = destination,
            Changes = Array.AsReadOnly(changes.ToArray()) };
        return new(id, path, historical, transfer);
    }

    internal NxEmuFolderSyncExecutionResult Execute(NxEmuBackupRestorePlan approved, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return new NxEmuFolderSyncExecutor(checkpoint, _busy).ExecuteRestore(approved.Transfer,
            nxRoot, folderRoot, backupRoot, approved.BackupId, ct =>
            {
                var fresh = BuildCore(approved.BackupId, approved.Historical, ct);
                if (!string.Equals(approved.BackupPath, fresh.BackupPath, StringComparison.OrdinalIgnoreCase) ||
                    !NxEmuFolderSyncPlanner.SamePlan(approved.Transfer, fresh.Transfer))
                    throw new InvalidDataException("Approved restoration changed. Reopen the backup preview.");
                return fresh.Transfer;
            }, token);
    }
}
