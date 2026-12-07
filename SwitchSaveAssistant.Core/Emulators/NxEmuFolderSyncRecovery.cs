using System.Text.Json;
using static SwitchSaveAssistant.Core.Emulators.NxEmuFolderSyncExecutor;

namespace SwitchSaveAssistant.Core.Emulators;

internal enum NxEmuRecoveryState
{
    RecordedCompleted, RecordedRolledBack, RecordedAborted,
    OriginalIntact, MissingDestinationRestorable, InstalledUnconfirmed, ManualReview, Unreadable, OrphanWorkspace
}

internal sealed record NxEmuRecoveryInspection(string Id, NxEmuRecoveryState State, string Detail);

internal enum NxEmuBackupIntegrity { Verified, Unverified }
internal sealed record NxEmuBackupInspection(NxEmuRecoveryInspection Transaction, NxEmuFolderSyncPlan? Plan,
    string? BackupPath, int FileCount, long TotalBytes, NxEmuBackupIntegrity Integrity, string? RestoreBackupId = null);

/// <summary>15K.1: inspect existing v1 journals without writing. Restoration is deliberately internal,
/// requires a separately trusted original plan and only fills an absent destination from a verified original.
/// No automatic completion, overwrite or deletion. Caller must exclude other processes and cloud clients.
/// Not yet exposed by App/Probe; no real-save recovery UI is provided.</summary>
internal sealed class NxEmuFolderSyncRecovery
{
    private const int MaxJournals = 10_000;
    private const int MaxJournalBytes = 64 * 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private sealed record Journal(int Version, string Id, NxEmuFolderSyncPlan Plan, string Workspace,
        string Backup, string Staged, string Original, string FailedPayload, string? RestoreBackupId = null);

    private const string WorkspacePrefix = ".ssa-nxemu-transaction-";
    private readonly Func<bool> _emulatorRunning;

    internal NxEmuFolderSyncRecovery(Func<bool>? emulatorRunning = null) =>
        _emulatorRunning = emulatorRunning ?? NxEmuSyncOperationGuard.IsEmulatorRunning;

    internal IReadOnlyList<NxEmuRecoveryInspection> Scan(string nxRoot, string folderRoot, string backupRoot,
        CancellationToken token = default) => Exclusive(() => ScanCore(ValidateRoots(nxRoot, folderRoot, backupRoot), token));

    // Read-only adapter for the shared backup center. Keep the guard for both journal inspection
    // and payload verification; a historical completion marker alone never certifies the backup.
    internal IReadOnlyList<NxEmuBackupInspection> ListBackups(string nxRoot, string folderRoot, string backupRoot,
        CancellationToken token = default) => Exclusive(() =>
    {
        var roots = ValidateRoots(nxRoot, folderRoot, backupRoot);
        var result = new List<NxEmuBackupInspection>();
        foreach (var inspection in ScanCore(roots, token))
        {
            token.ThrowIfCancellationRequested();
            if (inspection.State is NxEmuRecoveryState.Unreadable or NxEmuRecoveryState.OrphanWorkspace)
            {
                result.Add(new(inspection, null, null, 0, 0, NxEmuBackupIntegrity.Unverified));
                continue;
            }
            Journal? journal = null;
            try
            {
                journal = Load(roots, inspection.Id);
                Verify(journal.Backup, journal.Plan.DestinationManifest, token);
                long bytes = 0;
                foreach (var relative in journal.Plan.DestinationManifest.Keys)
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(journal.Backup, relative.Replace('/', Path.DirectorySeparatorChar));
                    SafeRoot(Path.GetDirectoryName(path)!);
                    if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new IOException("Unsafe backup file.");
                    bytes = checked(bytes + new FileInfo(path).Length);
                }
                Verify(journal.Backup, journal.Plan.DestinationManifest, token);
                result.Add(new(inspection, journal.Plan, journal.Backup, journal.Plan.DestinationManifest.Count,
                    bytes, NxEmuBackupIntegrity.Verified, journal.RestoreBackupId));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                JsonException or ArgumentException or NotSupportedException or OverflowException)
            {
                result.Add(new(inspection with { Detail = inspection.Detail + " | " + ex.Message },
                    journal?.Plan, null, 0, 0, NxEmuBackupIntegrity.Unverified));
            }
        }
        return result.ToArray();
    });

    // Called only while the shared operation guard is held. Dedicated backup root for this pair.
    internal static void RequireNoPending(string nxRoot, string folderRoot, string backupRoot, CancellationToken token)
    {
        var pending = ScanCore(ValidateRoots(nxRoot, folderRoot, backupRoot), token).FirstOrDefault(r =>
            r.State is not (NxEmuRecoveryState.RecordedCompleted or NxEmuRecoveryState.RecordedRolledBack or NxEmuRecoveryState.RecordedAborted));
        if (pending is not null)
            throw new InvalidDataException($"Pending NxEmu transaction: {pending.Id} ({pending.State}). Review recovery before another transfer.");
    }

    private static IReadOnlyList<NxEmuRecoveryInspection> ScanCore((string Nx, string Folder, string Backup) roots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var results = new List<NxEmuRecoveryInspection>();
        var knownWorkspaces = new HashSet<string>(Paths);
        void CheckLimit()
        {
            token.ThrowIfCancellationRequested();
            if (results.Count >= MaxJournals) throw new InvalidDataException("Too many recovery entries; manual review required.");
        }
        var enumeration = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        foreach (var entry in new DirectoryInfo(roots.Backup).EnumerateFileSystemInfos("*", enumeration))
        {
            CheckLimit();
            results.Add(InspectSafe(roots, entry.Name, token, knownWorkspaces));
        }
        // Workspaces live beside the destination root, never inside a save tree. A workspace
        // without a readable matching journal is not safe to reuse, even if its name looks valid.
        var parents = new[] { roots.Nx, roots.Folder }.Select(root =>
            Directory.GetParent(root)?.FullName ?? throw new InvalidDataException("Save root must have a parent."));
        var scanned = 0;
        foreach (var parent in parents.Distinct(Paths))
        {
            SafeRoot(parent);
            foreach (var entry in new DirectoryInfo(parent).EnumerateFileSystemInfos(WorkspacePrefix + "*", enumeration))
            {
                token.ThrowIfCancellationRequested();
                if (++scanned > MaxJournals) throw new InvalidDataException("Too many transaction workspaces; manual review required.");
                if (knownWorkspaces.Contains(entry.FullName)) continue;
                CheckLimit();
                results.Add(new(entry.Name, NxEmuRecoveryState.OrphanWorkspace, "Unmatched workspace: " + entry.FullName));
            }
        }
        return results.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
    }

    internal NxEmuRecoveryInspection Inspect(string nxRoot, string folderRoot, string backupRoot, string id,
        CancellationToken token = default) => Exclusive(() => InspectSafe(ValidateRoots(nxRoot, folderRoot, backupRoot), id, token));

    // trustedPlan must originate from a previously approved, independently retained plan, NOT from the journal alone.
    internal void RestoreMissingDestination(string nxRoot, string folderRoot, string backupRoot, string id,
        NxEmuFolderSyncPlan trustedPlan, CancellationToken token = default) => Exclusive(() =>
    {
        token.ThrowIfCancellationRequested();
        var roots = ValidateRoots(nxRoot, folderRoot, backupRoot);
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        var journal = Load(roots, id);
        if (!NxEmuFolderSyncPlanner.SamePlan(trustedPlan, journal.Plan) ||
            InspectCore(roots, journal, token).State != NxEmuRecoveryState.MissingDestinationRestorable)
            throw new InvalidDataException("Recovery requires an independently approved matching plan and a missing destination.");
        var destination = journal.Plan.DestinationPath;
        SafeRoot(Path.GetDirectoryName(destination)!);
        Verify(journal.Backup, trustedPlan.DestinationManifest, token);
        Verify(journal.Original, trustedPlan.DestinationManifest, token);
        EnsureAbsent(destination);
        token.ThrowIfCancellationRequested();
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        // No cancellation after the move begins. Never overwrite a recreated destination.
        Move(journal.Original, destination);
        Verify(destination, trustedPlan.DestinationManifest, CancellationToken.None);
        Verify(journal.Backup, trustedPlan.DestinationManifest, CancellationToken.None);
        Mark(Path.Combine(roots.Backup, id), "92-recovered-original");
        return true;
    });

    private static NxEmuRecoveryInspection InspectSafe((string Nx, string Folder, string Backup) roots, string id, CancellationToken token,
        HashSet<string>? knownWorkspaces = null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var journal = Load(roots, id);
            knownWorkspaces?.Add(journal.Workspace);
            return InspectCore(roots, journal, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { return new(id, NxEmuRecoveryState.Unreadable, ex.Message); }
    }

    private static NxEmuRecoveryInspection InspectCore((string Nx, string Folder, string Backup) roots, Journal j, CancellationToken token)
    {
        var container = Path.Combine(roots.Backup, j.Id);
        NxEmuRecoveryInspection Result(NxEmuRecoveryState state, string detail) => new(j.Id, state, detail);
        var prepared = Marker(container, "01-prepared");
        var before = Marker(container, "02-before-move-original");
        var moved = Marker(container, "03-original-moved");
        var installed = Marker(container, "04-staged-installed");
        var completed = Marker(container, "05-completed");
        var rolledBack = Marker(container, "90-rolled-back");
        var aborted = Marker(container, "91-aborted-before-swap");
        var recovered = Marker(container, "92-recovered-original");
        if (new[] { completed, rolledBack, aborted, recovered }.Count(x => x) > 1 ||
            (completed && !(prepared && before && moved && installed)) || (aborted && (moved || installed)))
            return Result(NxEmuRecoveryState.ManualReview, "Conflicting or incomplete journal markers.");
        // Terminal markers report a historical outcome, not the current save content.
        if (completed) return Result(NxEmuRecoveryState.RecordedCompleted, "Completion recorded; current payload not certified.");
        if (rolledBack || recovered) return Result(NxEmuRecoveryState.RecordedRolledBack, "Restoration recorded; current payload not certified.");
        if (aborted) return Result(NxEmuRecoveryState.RecordedAborted, "Abort recorded before swap; current payload not certified.");

        var p = j.Plan;
        // Always inspect the current filesystem for an unfinished journal; a marker can lag a rename.
        var destinationExists = ExistsDirectory(p.DestinationPath);
        var originalExists = ExistsDirectory(j.Original);
        if (destinationExists && !originalExists && Matches(p.DestinationPath, p.DestinationManifest, token))
            return Result(NxEmuRecoveryState.OriginalIntact, "Original content is present at destination; leave artifacts untouched.");
        var backupGood = Matches(j.Backup, p.DestinationManifest, token);
        var originalGood = originalExists && Matches(j.Original, p.DestinationManifest, token);
        if (!destinationExists && originalGood && backupGood)
        {
            if (!ExistsDirectory(Path.GetDirectoryName(p.DestinationPath)!))
                return Result(NxEmuRecoveryState.ManualReview, "Destination parent is missing; recovery must not create a new layout.");
            return Result(NxEmuRecoveryState.MissingDestinationRestorable, "Verified original and backup; explicit restoration may be considered.");
        }
        if (destinationExists && originalGood && backupGood && Matches(p.DestinationPath, p.SourceManifest, token))
            return Result(NxEmuRecoveryState.InstalledUnconfirmed, "New payload present, but completion was not recorded. Manual review required.");
        return Result(NxEmuRecoveryState.ManualReview, "Payloads or backup do not establish a safe recovery. No overwrite permitted.");
    }

    private static (string Nx, string Folder, string Backup) ValidateRoots(string nx, string folder, string backup)
    {
        nx = SafeRoot(nx); folder = SafeRoot(folder); backup = SafeRoot(backup);
        if (Overlap(nx, folder) || Overlap(nx, backup) || Overlap(folder, backup))
            throw new InvalidDataException("Recovery roots must be disjoint.");
        return (nx, folder, backup);
    }

    private static void ValidateId(string id)
    {
        if (id.Length != 52 || id[8] != '-' || id[15] != '-' || id[19] != '-' ||
            !DateTime.TryParseExact(id[..19], "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _) || !Guid.TryParseExact(id[20..], "N", out _))
            throw new InvalidDataException("Invalid transaction identifier.");
    }

    internal static string RestoreSourcePath(string backupRoot, string id)
    {
        ValidateId(id);
        return Path.Combine(backupRoot, id, "destination");
    }

    // Only called with the operation guard held. A completed journal and verified payload
    // are prerequisites, not authority to overwrite an arbitrary path. The caller must
    // resolve the live pair independently and match its identity to the historical plan.
    internal static NxEmuFolderSyncPlan ReadRestoreHistory(string nx, string folder, string backup, string id,
        CancellationToken token)
    {
        var roots = ValidateRoots(nx, folder, backup);
        var j = Load(roots, id);
        if (InspectCore(roots, j, token).State != NxEmuRecoveryState.RecordedCompleted)
            throw new InvalidDataException("Only completed transactions can be restored.");
        Verify(j.Backup, j.Plan.DestinationManifest, token);
        return j.Plan;
    }

    private static Journal Load((string Nx, string Folder, string Backup) roots, string id)
    {
        ValidateId(id);
        var container = SafeRoot(Path.Combine(roots.Backup, id));
        using var stream = ReadRegular(Path.Combine(container, "plan.json"), MaxJournalBytes);
        var j = JsonSerializer.Deserialize<Journal>(stream) ?? throw new InvalidDataException("Missing journal.");
        if (j.Version is not (1 or 2) || j.Id != id || j.Plan is null || !Enum.IsDefined(j.Plan.Direction) ||
            (j.Version == 2) != (j.RestoreBackupId is not null))
            throw new InvalidDataException("Invalid transaction journal.");
        if (j.RestoreBackupId is { } restoreId)
        {
            ValidateId(restoreId);
            if (Paths.Equals(id, restoreId)) throw new InvalidDataException("Restore journal references itself.");
        }
        var p = j.Plan;
        var fromNx = p.Direction == NxEmuFolderSyncDirection.NxEmuToFolder;
        var sourceRoot = fromNx ? roots.Nx : roots.Folder;
        var destinationRoot = fromNx ? roots.Folder : roots.Nx;
        if (!CanonicalChild(sourceRoot, p.SourcePath) || !CanonicalChild(destinationRoot, p.DestinationPath))
            throw new InvalidDataException("Journal payload paths outside trusted roots.");
        ValidateLayout(roots, p);
        var workspace = Path.Combine(Directory.GetParent(destinationRoot)?.FullName ?? throw new InvalidDataException("Missing parent."),
            ".ssa-nxemu-transaction-" + id);
        if (Overlap(workspace, roots.Nx) || Overlap(workspace, roots.Folder) || Overlap(workspace, roots.Backup) ||
            !Paths.Equals(j.Workspace, workspace) || !Paths.Equals(j.Backup, Path.Combine(container, "destination")) ||
            !Paths.Equals(j.Staged, Path.Combine(workspace, "staged")) || !Paths.Equals(j.Original, Path.Combine(workspace, "original")) ||
            !Paths.Equals(j.FailedPayload, Path.Combine(workspace, "failed-payload")))
            throw new InvalidDataException("Journal artifact paths do not match the transaction.");
        ValidateManifest(p.SourceManifest); ValidateManifest(p.DestinationManifest);
        // Derived paths, not arbitrary paths supplied by JSON, are used for all artifact access.
        return j with { Workspace = workspace, Backup = Path.Combine(container, "destination"), Staged = Path.Combine(workspace, "staged"),
            Original = Path.Combine(workspace, "original"), FailedPayload = Path.Combine(workspace, "failed-payload") };
    }

    private static void ValidateLayout((string Nx, string Folder, string Backup) roots, NxEmuFolderSyncPlan p)
    {
        static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);
        if (!Hex(p.TitleId, 16) || p.TitleId.All(c => c == '0') || string.IsNullOrWhiteSpace(p.FolderAlias))
            throw new InvalidDataException("Invalid journal game or player identity.");
        var shared = p.NativeId is null && (p.Layout is "device" or "Legado");
        if (shared != Paths.Equals(p.FolderAlias, "Device") || (shared ? p.LogicalPlayerId is not null : string.IsNullOrWhiteSpace(p.LogicalPlayerId)) ||
            (!shared && (!Hex(p.NativeId, 32) || p.NativeId!.All(c => c == '0'))))
            throw new InvalidDataException("Invalid journal player identity.");
        var saves = Path.Combine(roots.Nx, "nand", "user", "save");
        var nx = p.Layout switch
        {
            "account" when !shared => Path.Combine(saves, "account", p.NativeId!, p.TitleId, "0"),
            "device" when shared => Path.Combine(saves, "device", p.TitleId, "0"),
            "Legado" => Path.Combine(saves, "0000000000000000", shared ? new string('0', 32) :
                Convert.ToHexString(Convert.FromHexString(p.NativeId!).Reverse().ToArray()), p.TitleId),
            _ => throw new InvalidDataException("Invalid journal save layout.")
        };
        var fromNx = p.Direction == NxEmuFolderSyncDirection.NxEmuToFolder;
        var folder = Path.GetRelativePath(roots.Folder, fromNx ? p.DestinationPath : p.SourcePath).Split(Path.DirectorySeparatorChar);
        if (!Paths.Equals(nx, fromNx ? p.SourcePath : p.DestinationPath) || folder.Length != 3 ||
            !(Paths.Equals(folder[0], "Installed games") || Paths.Equals(folder[0], "Uninstalled games")) || !Paths.Equals(folder[2], p.FolderAlias))
            throw new InvalidDataException("Journal paths do not match the recognized save hierarchy.");
    }

    private static bool CanonicalChild(string root, string? path) => path is not null &&
        Paths.Equals(path, NxEmuFolderSyncPlanner.Normalize(path)) && StrictChild(root, path);

    private static void ValidateManifest(IReadOnlyDictionary<string, string>? manifest)
    {
        if (manifest is null || manifest.Count is 0 or > 100_000) throw new InvalidDataException("Invalid recovery manifest size.");
        var seen = new HashSet<string>(Paths);
        foreach (var item in manifest)
            if (item.Value is null || item.Value.Length != 64 || !item.Value.All(Uri.IsHexDigit) || !seen.Add(item.Key) ||
                item.Key.Split('/').Any(s => s.Length == 0 || s is "." or ".." || s.Contains('\\') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("Invalid recovery manifest entry.");
    }

    private static FileStream ReadRegular(string path, int limit)
    {
        SafeRoot(Path.GetDirectoryName(path)!);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Unsafe journal file.");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > limit) { stream.Dispose(); throw new InvalidDataException("Invalid journal size."); }
        return stream;
    }

    private static bool Marker(string container, string name)
    {
        try
        {
            using var stream = ReadRegular(Path.Combine(container, name + ".json"), 4096);
            using var record = JsonDocument.Parse(stream);
            if (record.RootElement.ValueKind != JsonValueKind.Object || !record.RootElement.TryGetProperty("AtUtc", out var date) ||
                date.ValueKind != JsonValueKind.String || !date.TryGetDateTimeOffset(out _))
                throw new InvalidDataException("Invalid recovery marker: " + name);
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static bool ExistsDirectory(string path)
    {
        // Validate every existing ancestor, even for absent paths. An absent intermediate directory is not a safe parent for a move.
        for (var parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
        {
            try { SafeRoot(parent.FullName); break; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        SafeRoot(path);
        return true;
    }

    private static bool Matches(string path, IReadOnlyDictionary<string, string> expected, CancellationToken token) =>
        ExistsDirectory(path) && NxEmuFolderSyncPlanner.Same(expected, NxEmuFolderSyncPlanner.Snapshot(path, token));
}
