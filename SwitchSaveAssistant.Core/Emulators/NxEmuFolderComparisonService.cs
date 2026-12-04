using SwitchSaveAssistant.Core.Profiles;
using SwitchSaveAssistant.Core.Sync;

namespace SwitchSaveAssistant.Core.Emulators;

// TitleId must come from verified game metadata or an explicit mapping, never a fuzzy name match.
public sealed record NxEmuFolderSaveEntry(string TitleId, string Alias, string SavePath);

public enum NxEmuFolderState
{
    Equal,
    Divergent,
    NxEmuOnly,
    FolderOnly,
    Unlinked,
    Ambiguous,
    Error
}

public sealed record NxEmuFolderComparison(
    string TitleId,
    string? LogicalPlayerId,
    string? LogicalPlayerName,
    IReadOnlyList<NxEmuSaveEntry> NxEmuEntries,
    IReadOnlyList<NxEmuFolderSaveEntry> FolderEntries,
    NxEmuFolderState State,
    int? ChangeCount = null,
    string? ErrorDetail = null)
{
    public DateTime? NxLatestUtc { get; init; }
    public DateTime? FolderLatestUtc { get; init; }
    public int NewerSide => NxLatestUtc is DateTime nx && FolderLatestUtc is DateTime folder &&
        State == NxEmuFolderState.Divergent && (nx - folder).Duration() > TimeSpan.FromSeconds(2)
        ? (nx > folder ? 1 : -1) : 0;
}

/// <summary>Read-only comparison of saves with verified Title IDs. No writes, backups or baseline updates.</summary>
public sealed class NxEmuFolderComparisonService
{
    private readonly LocalSnapshotService _snapshots = new();
    private readonly ManifestComparisonService _manifests = new();

    private sealed record Identity(string Key, string? Id = null, string? Name = null,
        NxEmuFolderState? Blocked = null);

    public IReadOnlyList<NxEmuFolderComparison> Compare(
        IEnumerable<NxEmuSaveEntry> nxEmu,
        IEnumerable<NxEmuFolderSaveEntry> folder,
        PlayerProfileLinksDocument profiles)
    {
        ArgumentNullException.ThrowIfNull(nxEmu);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(profiles);
        var resolver = new PlayerProfileResolver(profiles);
        var nxGroups = nxEmu.Select(entry => (Entry: entry, Identity: ResolveNx(entry, resolver)))
            .GroupBy(item => (TitleId: NormalizeTitleId(item.Entry.TitleId), item.Identity.Key))
            .ToDictionary(group => group.Key, group => group.ToArray());
        var folderGroups = folder.Select(entry => (Entry: entry, Identity: ResolveFolder(entry, resolver)))
            .GroupBy(item => (TitleId: NormalizeTitleId(item.Entry.TitleId), item.Identity.Key))
            .ToDictionary(group => group.Key, group => group.ToArray());
        var rows = new List<NxEmuFolderComparison>();
        foreach (var key in nxGroups.Keys.Union(folderGroups.Keys)
                     .OrderBy(key => key.TitleId, StringComparer.Ordinal)
                     .ThenBy(key => key.Key, StringComparer.Ordinal))
        {
            nxGroups.TryGetValue(key, out var nxGroup);
            folderGroups.TryGetValue(key, out var folderGroup);
            var identity = nxGroup is not null ? nxGroup[0].Identity : folderGroup![0].Identity;
            var left = nxGroup?.Select(item => item.Entry).ToArray() ?? [];
            var right = folderGroup?.Select(item => item.Entry).ToArray() ?? [];
            var row = new NxEmuFolderComparison(key.TitleId, identity.Id, identity.Name,
                left, right, NxEmuFolderState.Error);
            if (left.Length > 1 || right.Length > 1)
            {
                rows.Add(row with { State = NxEmuFolderState.Ambiguous });
                continue;
            }
            if (identity.Blocked is { } blocked)
            {
                rows.Add(row with { State = blocked,
                    NxLatestUtc = blocked == NxEmuFolderState.Unlinked ? TryReadLatest(left.Select(e => e.SavePath)) : null,
                    FolderLatestUtc = blocked == NxEmuFolderState.Unlinked ? TryReadLatest(right.Select(e => e.SavePath)) : null });
                continue;
            }
            try
            {
                // A stale or unsafe entry must never look like an ordinary one-sided save.
                row = row with {
                    NxLatestUtc = left.Length == 0 ? null : ValidateTree(left[0].SavePath),
                    FolderLatestUtc = right.Length == 0 ? null : ValidateTree(right[0].SavePath) };
                if (left.Length == 0)
                    rows.Add(row with { State = NxEmuFolderState.FolderOnly });
                else if (right.Length == 0)
                    rows.Add(row with { State = NxEmuFolderState.NxEmuOnly });
                else
                {
                    RejectOverlappingPaths(left[0].SavePath, right[0].SavePath);
                    // Compare all payload files. NxEmu-specific technical exclusions need evidence first.
                    var comparison = _manifests.Compare(_snapshots.Create(left[0].SavePath),
                        _snapshots.Create(right[0].SavePath));
                    rows.Add(row with
                    {
                        State = comparison.AreEqual ? NxEmuFolderState.Equal : NxEmuFolderState.Divergent,
                        ChangeCount = comparison.Changes.Count
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
            {
                rows.Add(row with { State = NxEmuFolderState.Error, ErrorDetail = ex.Message });
            }
        }
        return rows;
    }

    private static string NormalizeTitleId(string titleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(titleId);
        if (titleId.Length != 16 || !titleId.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected a verified 16-digit hexadecimal Title ID.", nameof(titleId));
        return titleId.ToUpperInvariant();
    }

    private static Identity ResolveNx(NxEmuSaveEntry entry, PlayerProfileResolver resolver)
    {
        if (entry.NativeId is null && (entry.Layout is "device" or "Legado")) return new("device");
        if (string.IsNullOrWhiteSpace(entry.NativeId) || entry.NativeId.All(c => c == '0'))
            return new("nx:invalid:" + entry.SavePath, Blocked: NxEmuFolderState.Error);
        return Resolve(resolver.ResolveProviderNativeId("NxEmu", entry.NativeId),
            "nx:" + entry.NativeId.ToUpperInvariant());
    }

    private static Identity ResolveFolder(NxEmuFolderSaveEntry entry, PlayerProfileResolver resolver)
    {
        if (string.Equals(entry.Alias, "Device", StringComparison.OrdinalIgnoreCase)) return new("device");
        return Resolve(resolver.ResolveFolderAlias(entry.Alias), "folder:" + entry.Alias.Trim().ToUpperInvariant());
    }

    private static Identity Resolve(ProfileAliasResolution resolution, string fallback)
    {
        if (resolution.Kind == ProfileAliasResolutionKind.Linked &&
            !string.IsNullOrWhiteSpace(resolution.LogicalPlayerId))
            return new("logical:" + resolution.LogicalPlayerId.ToUpperInvariant(),
                resolution.LogicalPlayerId, resolution.LogicalPlayerName);
        return new(fallback, Blocked: resolution.Kind == ProfileAliasResolutionKind.Ambiguous
            ? NxEmuFolderState.Ambiguous : NxEmuFolderState.Unlinked);
    }

    private static DateTime? TryReadLatest(IEnumerable<string> paths)
    {
        var items = paths.ToArray();
        if (items.Length != 1) return null;
        try { return ValidateTree(items[0]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static DateTime? ValidateTree(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var root = new DirectoryInfo(Path.GetFullPath(path));
        if (!root.Exists) throw new DirectoryNotFoundException(root.FullName);
        for (DirectoryInfo? current = root; current is not null; current = current.Parent)
            RejectReparsePoint(current);
        DateTime? latest = null;
        var dateUnavailable = false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions
                     { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false }))
            {
                RejectReparsePoint(entry);
                if (entry is DirectoryInfo child) pending.Push(child);
                else
                {
                    try
                    {
                        var modified = entry.LastWriteTimeUtc;
                        if (latest is null || modified > latest.Value) latest = modified;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { dateUnavailable = true; }
                }
            }
        }
        return dateUnavailable ? null : latest;
    }

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse point in save path: " + entry.FullName);
    }

    private static void RejectOverlappingPaths(string left, string right)
    {
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)) + Path.DirectorySeparatorChar;
        var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)) + Path.DirectorySeparatorChar;
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Save paths overlap.");
    }
}
