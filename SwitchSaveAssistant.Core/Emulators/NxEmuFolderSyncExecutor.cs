using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("SwitchSaveAssistant.Tests")]

namespace SwitchSaveAssistant.Core.Emulators;

internal enum NxEmuSyncCheckpoint { Prepared, DestinationMoved, Installed }

internal sealed record NxEmuFolderSyncExecutionResult(bool Changed, string? BackupPath, string? WorkspacePath, int FileCount);

internal sealed class NxEmuFolderSyncExecutionException(string message, Exception cause, string backupPath,
    string workspacePath, bool destinationRestored, bool recoveryRequired) : IOException(message, cause)
{
    public string BackupPath { get; } = backupPath;
    public string WorkspacePath { get; } = workspacePath;
    public bool DestinationRestored { get; } = destinationRestored;
    public bool RecoveryRequired { get; } = recoveryRequired;
}

/// <summary>15J-A: internal engine, not connected to the application or Probe.
/// Requires an approved plan and a trusted fresh-plan provider. Caller must ensure exclusive access
/// (including emulator/cloud clients) throughout. Directory moves are not a multi-step atomic transaction.
/// Keeps the verified backup and original destination outside the save trees; never recursively deletes data.
/// An interrupted process requires recovery from the journal before another transfer.</summary>
internal sealed class NxEmuFolderSyncExecutor
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static int _executing;
    private readonly Action<NxEmuSyncCheckpoint>? _checkpoint;
    private readonly Func<bool> _emulatorRunning;

    internal NxEmuFolderSyncExecutor(Action<NxEmuSyncCheckpoint>? checkpoint = null, Func<bool>? emulatorRunning = null)
    {
        _checkpoint = checkpoint;
        _emulatorRunning = emulatorRunning ?? NxEmuSyncOperationGuard.IsEmulatorRunning;
    }

    public NxEmuFolderSyncExecutionResult Execute(NxEmuFolderSyncPlan approved, string nxRoot, string folderRoot,
        string backupRoot, Func<CancellationToken, NxEmuFolderSyncPlan> refresh, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(approved);
        ArgumentNullException.ThrowIfNull(refresh);
        return Exclusive(() => ExecuteCore(approved, nxRoot, folderRoot, backupRoot, refresh, token));
    }

    internal static T Exclusive<T>(Func<T> action)
    {
        if (Interlocked.CompareExchange(ref _executing, 1, 0) != 0)
            throw new InvalidOperationException("Another NxEmu transfer or recovery is in progress in this process.");
        try { using var lease = NxEmuSyncOperationGuard.Acquire(); return action(); }
        finally { Interlocked.Exchange(ref _executing, 0); }
    }

    // A restore uses the same transaction protocol. The historical pair remains in Plan
    // for layout validation; the actual read source is the verified backup, not the other live save.
    internal NxEmuFolderSyncExecutionResult ExecuteRestore(NxEmuFolderSyncPlan approved, string nxRoot, string folderRoot,
        string backupRoot, string restoreBackupId, Func<CancellationToken, NxEmuFolderSyncPlan> refresh, CancellationToken token) =>
        Exclusive(() => ExecuteCore(approved, nxRoot, folderRoot, backupRoot, refresh, token, restoreBackupId));

    private NxEmuFolderSyncExecutionResult ExecuteCore(NxEmuFolderSyncPlan approved, string nxRoot, string folderRoot,
        string backupRoot, Func<CancellationToken, NxEmuFolderSyncPlan> refresh, CancellationToken token, string? restoreBackupId = null)
    {
        token.ThrowIfCancellationRequested();
        nxRoot = SafeRoot(nxRoot);
        folderRoot = SafeRoot(folderRoot);
        backupRoot = SafeRoot(backupRoot); // Caller creates this dedicated directory outside save trees.
        if (Overlap(nxRoot, folderRoot) || Overlap(backupRoot, nxRoot) || Overlap(backupRoot, folderRoot))
            throw new InvalidDataException("Save and backup roots must be disjoint.");
        NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
        NxEmuFolderSyncRecovery.RequireNoPending(nxRoot, folderRoot, backupRoot, token);
        var plan = Refresh(approved, refresh, token);
        var fromNx = plan.Direction switch
        {
            NxEmuFolderSyncDirection.NxEmuToFolder => true,
            NxEmuFolderSyncDirection.FolderToNxEmu => false,
            _ => throw new InvalidDataException("Unknown transfer direction.")
        };
        var sourceRoot = fromNx ? nxRoot : folderRoot;
        var destinationRoot = fromNx ? folderRoot : nxRoot;
        var source = SafeRoot(restoreBackupId is null ? plan.SourcePath :
            NxEmuFolderSyncRecovery.RestoreSourcePath(backupRoot, restoreBackupId));
        var destination = SafeRoot(plan.DestinationPath);
        if (!StrictChild(restoreBackupId is null ? sourceRoot : backupRoot, source) || !StrictChild(destinationRoot, destination) || Overlap(source, destination))
            throw new InvalidDataException("Transfer paths must belong to their respective save roots.");
        Verify(source, plan.SourceManifest, token);
        Verify(destination, plan.DestinationManifest, token);
        if (NxEmuFolderSyncPlanner.Same(plan.SourceManifest, plan.DestinationManifest))
            return new(false, null, null, plan.SourceManifest.Count);

        // Work outside both save roots, on the destination volume, so a retained original is not
        // recognized as a player/game by save discovery. Backup root may be on another local volume.
        var parent = Directory.GetParent(destinationRoot)?.FullName
            ?? throw new InvalidDataException("Destination root must have a parent directory.");
        SafeRoot(parent);
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        var workspace = Path.Combine(parent, ".ssa-nxemu-transaction-" + id);
        var backupContainer = Path.Combine(backupRoot, id);
        if (Overlap(workspace, backupRoot) || Overlap(workspace, nxRoot) || Overlap(workspace, folderRoot))
            throw new InvalidDataException("Transaction workspace overlaps a protected root.");
        var backup = Path.Combine(backupContainer, "destination");
        var staged = Path.Combine(workspace, "staged");
        var original = Path.Combine(workspace, "original");
        var failed = Path.Combine(workspace, "failed-payload");
        var backupOwned = false;
        var oldMoved = false;
        var installed = false;
        var restored = false;
        try
        {
            NewDirectory(backupContainer);
            backupOwned = true;
            NewDirectory(workspace);
            // Write the recovery description before any destination change, including both manifests.
            if (restoreBackupId is null)
                WriteRecord(backupContainer, "plan.json", new { Version = 1, Id = id, Plan = plan, Workspace = workspace,
                    Backup = backup, Staged = staged, Original = original, FailedPayload = failed });
            else
                WriteRecord(backupContainer, "plan.json", new { Version = 2, Id = id, Plan = plan, Workspace = workspace,
                    Backup = backup, Staged = staged, Original = original, FailedPayload = failed, RestoreBackupId = restoreBackupId });
            CopyTree(destination, backup, plan.DestinationManifest, token);
            Verify(backup, plan.DestinationManifest, token);
            CopyTree(source, staged, plan.SourceManifest, token);
            Verify(staged, plan.SourceManifest, token);
            Mark(backupContainer, "01-prepared");
            _checkpoint?.Invoke(NxEmuSyncCheckpoint.Prepared);

            // A new identity/path/content resolution after preparation is mandatory.
            Refresh(plan, refresh, token);
            Verify(backup, plan.DestinationManifest, token);
            Verify(staged, plan.SourceManifest, token);
            Verify(source, plan.SourceManifest, token);
            Verify(destination, plan.DestinationManifest, token);
            token.ThrowIfCancellationRequested();
            NxEmuSyncOperationGuard.RequireStopped(_emulatorRunning);
            Mark(backupContainer, "02-before-move-original");
            token.ThrowIfCancellationRequested();

            // Critical section: cancellation is no longer honored until verified commit or rollback.
            Move(destination, original);
            oldMoved = true;
            Mark(backupContainer, "03-original-moved");
            _checkpoint?.Invoke(NxEmuSyncCheckpoint.DestinationMoved);
            Move(staged, destination);
            installed = true;
            Mark(backupContainer, "04-staged-installed");
            _checkpoint?.Invoke(NxEmuSyncCheckpoint.Installed);
            Verify(destination, plan.SourceManifest, CancellationToken.None);
            Verify(source, plan.SourceManifest, CancellationToken.None);
            Verify(original, plan.DestinationManifest, CancellationToken.None);
            Verify(backup, plan.DestinationManifest, CancellationToken.None);
            Mark(backupContainer, "05-completed");
            return new(true, backup, workspace, plan.SourceManifest.Count);
        }
        catch (Exception error)
        {
            Exception? rollbackError = null;
            if (oldMoved)
            {
                try
                {
                    // Never delete or overwrite an occupied destination. Preserve the installed copy too.
                    Verify(original, plan.DestinationManifest, CancellationToken.None);
                    if (installed) Move(destination, failed);
                    Move(original, destination);
                    Verify(destination, plan.DestinationManifest, CancellationToken.None);
                    restored = true;
                    Mark(backupContainer, "90-rolled-back");
                }
                catch (Exception ex) { rollbackError = ex; }
            }
            else if (backupOwned)
            {
                try { Mark(backupContainer, "91-aborted-before-swap"); }
                catch (Exception) { /* Preserve the primary error and all artifacts. */ }
            }
            if (error is OperationCanceledException && !oldMoved) throw;
            var recoveryRequired = oldMoved && !restored;
            var cause = rollbackError is null ? error : new AggregateException(error, rollbackError);
            throw new NxEmuFolderSyncExecutionException(
                recoveryRequired ? "Transfer failed; manual recovery is required. Do not retry or open the emulator." :
                restored ? "Transfer failed; original destination restored." : "Transfer aborted before destination replacement.",
                cause, backup, workspace, restored, recoveryRequired);
        }
    }

    private static NxEmuFolderSyncPlan Refresh(NxEmuFolderSyncPlan expected,
        Func<CancellationToken, NxEmuFolderSyncPlan> refresh, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = refresh(token);
        if (!NxEmuFolderSyncPlanner.SamePlan(expected, current))
            throw new InvalidDataException("Approved plan no longer matches the current identity or content.");
        return current;
    }

    internal static string SafeRoot(string path)
    {
        var full = NxEmuFolderSyncPlanner.Normalize(path);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Only local fixed volumes are supported by this transfer engine.");
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(full));
        return full;
    }

    internal static bool Overlap(string a, string b) =>
        NxEmuFolderSyncPlanner.Contains(a, b) || NxEmuFolderSyncPlanner.Contains(b, a);
    internal static bool StrictChild(string root, string path) =>
        !string.Equals(root, path, StringComparison.OrdinalIgnoreCase) && NxEmuFolderSyncPlanner.Contains(root, path);

    internal static void EnsureAbsent(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("Path already exists: " + path);
    }

    private static void NewDirectory(string path)
    {
        SafeRoot(Path.GetDirectoryName(path)!);
        EnsureAbsent(path);
        Directory.CreateDirectory(path);
        SafeRoot(path);
    }

    internal static void Move(string source, string target)
    {
        SafeRoot(source);
        SafeRoot(Path.GetDirectoryName(target)!);
        EnsureAbsent(target);
        Directory.Move(source, target);
    }

    internal static void Verify(string path, IReadOnlyDictionary<string, string> expected, CancellationToken token)
    {
        SafeRoot(path);
        if (expected.Count == 0 || !NxEmuFolderSyncPlanner.Same(expected, NxEmuFolderSyncPlanner.Snapshot(path, token)))
            throw new IOException("Payload does not match the expected SHA-256 manifest: " + path);
    }

    internal static void CopyTree(string source, string target, IReadOnlyDictionary<string, string> manifest, CancellationToken token)
    {
        NewDirectory(target);
        var buffer = new byte[128 * 1024];
        foreach (var relative in manifest.Keys.OrderBy(p => p, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var src = ChildFile(source, relative);
            var dst = ChildFile(target, relative);
            SafeRoot(Path.GetDirectoryName(src)!);
            if ((File.GetAttributes(src) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Unsafe source file: " + src);
            var parent = Path.GetDirectoryName(dst)!;
            // Create each missing directory separately, checking existing ancestors for reparse points.
            var missing = new Stack<string>();
            for (var p = parent; !Directory.Exists(p); p = Path.GetDirectoryName(p)!)
            {
                if (!StrictChild(target, p)) throw new IOException("Copy root disappeared during preparation.");
                missing.Push(p);
            }
            while (missing.TryPop(out var p)) NewDirectory(p);
            SafeRoot(parent);
            using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int read;
            while ((read = input.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush(flushToDisk: true);
        }
    }

    private static string ChildFile(string root, string relative)
    {
        var segments = relative.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.Contains('\\')))
            throw new InvalidDataException("Unsafe relative path: " + relative);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!StrictChild(root, path)) throw new InvalidDataException("Path escapes the payload root.");
        return path;
    }

    internal static void Mark(string container, string name) => WriteRecord(container, name + ".json", new { AtUtc = DateTimeOffset.UtcNow });
    private static void WriteRecord<T>(string container, string name, T value)
    {
        SafeRoot(container);
        using var stream = new FileStream(Path.Combine(container, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value, Json);
        stream.Flush(flushToDisk: true);
    }
}
