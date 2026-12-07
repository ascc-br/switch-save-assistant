using System.Collections.ObjectModel;
using System.Security.Cryptography;
using SwitchSaveAssistant.Core.Models;
using SwitchSaveAssistant.Core.Sync;

namespace SwitchSaveAssistant.Core.Emulators;

public enum NxEmuFolderSyncDirection { NxEmuToFolder, FolderToNxEmu }

public sealed record NxEmuFolderSyncPlan(NxEmuFolderSyncDirection Direction, string TitleId,
    string? LogicalPlayerId, string Layout, string? NativeId, string FolderAlias,
    string SourcePath, string DestinationPath,
    IReadOnlyDictionary<string, string> SourceManifest, IReadOnlyDictionary<string, string> DestinationManifest,
    IReadOnlyList<ManifestChange> Changes);

/// <summary>Simulation only. Requires a freshly resolved comparison and two existing payloads.
/// The resulting plan is not permission to write. Future execution must independently revalidate.</summary>
public sealed class NxEmuFolderSyncPlanner
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private const int MaxEntries = 100_000;

    public static bool CanPreview(NxEmuFolderComparison row) =>
        (row.State is NxEmuFolderState.Equal or NxEmuFolderState.Divergent) &&
        row.NxEmuEntries.Count == 1 && row.FolderEntries.Count == 1;

    public NxEmuFolderSyncPlan Build(NxEmuFolderComparison selected, NxEmuFolderComparison fresh,
        string nxRoot, string folderRoot, NxEmuFolderSyncDirection direction, CancellationToken token = default)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (!CanPreview(selected) || !CanPreview(fresh))
            throw new InvalidDataException("Both saves must exist with an unambiguous, verified identity.");
        var nx = fresh.NxEmuEntries.Single();
        var folder = fresh.FolderEntries.Single();
        var oldNx = selected.NxEmuEntries.Single();
        var oldFolder = selected.FolderEntries.Single();
        if (!Paths.Equals(selected.TitleId, fresh.TitleId) || !Paths.Equals(selected.LogicalPlayerId, fresh.LogicalPlayerId) ||
            !Paths.Equals(oldNx.NativeId, nx.NativeId) || oldNx.Layout != nx.Layout ||
            !Paths.Equals(oldFolder.Alias, folder.Alias) || !Paths.Equals(oldNx.SavePath, nx.SavePath) ||
            !Paths.Equals(oldFolder.SavePath, folder.SavePath))
            throw new InvalidDataException("Game or player mapping changed. Refresh the comparison.");
        var title = fresh.TitleId;
        if (!Hex(title, 16) || title.All(c => c == '0') || !Paths.Equals(nx.TitleId, title) || !Paths.Equals(folder.TitleId, title))
            throw new InvalidDataException("Invalid or inconsistent Title ID.");
        var shared = nx.NativeId is null && (nx.Layout is "device" or "Legado");
        if (shared != Paths.Equals(folder.Alias, "Device") || (shared ? fresh.LogicalPlayerId is not null : string.IsNullOrWhiteSpace(fresh.LogicalPlayerId)))
            throw new InvalidDataException("Device and personal saves must not be mixed.");
        if (!shared && (!Hex(nx.NativeId, 32) || nx.NativeId!.All(c => c == '0')))
            throw new InvalidDataException("Invalid native player identifier.");
        nxRoot = Normalize(nxRoot);
        folderRoot = Normalize(folderRoot);
        if (Contains(nxRoot, folderRoot) || Contains(folderRoot, nxRoot))
            throw new InvalidDataException("The NxEmu and Folder roots overlap.");
        var nxPath = Normalize(nx.SavePath);
        var folderPath = Normalize(folder.SavePath);
        var saves = Path.Combine(nxRoot, "nand", "user", "save");
        var expected = nx.Layout switch
        {
            "account" when !shared => Path.Combine(saves, "account", nx.NativeId!, title, "0"),
            "device" when shared => Path.Combine(saves, "device", title, "0"),
            "Legado" => Path.Combine(saves, "0000000000000000", shared ? new string('0', 32) : ReverseId(nx.NativeId!), title),
            _ => throw new InvalidDataException("Unknown NxEmu save layout.")
        };
        if (!Paths.Equals(nxPath, expected) || !Contains(folderRoot, folderPath))
            throw new InvalidDataException("Save path is outside the recognized layout.");
        var segments = Path.GetRelativePath(folderRoot, folderPath).Split(Path.DirectorySeparatorChar);
        if (segments.Length != 3 || !(Paths.Equals(segments[0], "Installed games") || Paths.Equals(segments[0], "Uninstalled games")) ||
            !Paths.Equals(segments[2], folder.Alias))
            throw new InvalidDataException("Folder save does not match the recognized game/profile hierarchy.");
        var source = direction == NxEmuFolderSyncDirection.NxEmuToFolder ? nxPath : folderPath;
        var destination = direction == NxEmuFolderSyncDirection.NxEmuToFolder ? folderPath : nxPath;
        var sourceManifest = Snapshot(source, token);
        var destinationManifest = Snapshot(destination, token);
        // Refuse empty payloads and ambiguous case/file-directory transitions rather than invent write rules.
        ValidatePair(sourceManifest, destinationManifest);
        var changes = new ManifestComparisonService().Compare(destinationManifest, sourceManifest).Changes;
        // A second independent read detects observed changes during preparation. It is not an atomic lock.
        if (!Same(sourceManifest, Snapshot(source, token)) || !Same(destinationManifest, Snapshot(destination, token)))
            throw new IOException("Save changed during preview. Close the emulator and retry.");
        return new(direction, title, fresh.LogicalPlayerId, nx.Layout, nx.NativeId, folder.Alias,
            source, destination, sourceManifest, destinationManifest, Array.AsReadOnly(changes.ToArray()));
    }

    public static bool SamePlan(NxEmuFolderSyncPlan previous, NxEmuFolderSyncPlan current) =>
        previous.Direction == current.Direction && Paths.Equals(previous.TitleId, current.TitleId) &&
        Paths.Equals(previous.LogicalPlayerId, current.LogicalPlayerId) && previous.Layout == current.Layout &&
        Paths.Equals(previous.NativeId, current.NativeId) && Paths.Equals(previous.FolderAlias, current.FolderAlias) &&
        Paths.Equals(previous.SourcePath, current.SourcePath) && Paths.Equals(previous.DestinationPath, current.DestinationPath) &&
        Same(previous.SourceManifest, current.SourceManifest) && Same(previous.DestinationManifest, current.DestinationManifest);

    internal static IReadOnlyDictionary<string, string> Snapshot(string root, CancellationToken token)
    {
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(root));
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(Paths);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(root));
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            NxEmuFolderCatalogService.RequireSafeDirectory(directory);
            var hasChildren = false;
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions
                     { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false }))
            {
                token.ThrowIfCancellationRequested();
                hasChildren = true;
                var relative = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || !seen.Add(relative) || seen.Count > MaxEntries)
                    throw new InvalidDataException("Unsafe, duplicate or excessively large save tree.");
                if (entry is DirectoryInfo child) pending.Push(child);
                else
                {
                    using var stream = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    files.Add(relative, Convert.ToHexString(SHA256.HashData(stream)));
                }
            }
            if (!hasChildren) throw new InvalidDataException("Empty save or directory; no replacement plan is available.");
        }
        return new ReadOnlyDictionary<string, string>(files);
    }

    internal static void ValidatePair(IReadOnlyDictionary<string, string> source, IReadOnlyDictionary<string, string> destination)
    {
        var paths = new Dictionary<string, (string Spelling, bool IsFile)>(Paths);
        foreach (var path in source.Keys.Concat(destination.Keys))
        {
            var segments = path.Split('/');
            for (var i = 1; i <= segments.Length; i++)
            {
                var prefix = string.Join("/", segments.Take(i));
                var value = (prefix, i == segments.Length);
                if (paths.TryGetValue(prefix, out var existing) && existing != value)
                    throw new InvalidDataException("File/directory or case-only path collision between saves.");
                paths[prefix] = value;
            }
        }
    }

    internal static bool Same(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(item => b.TryGetValue(item.Key, out var hash) && Paths.Equals(item.Value, hash));
    private static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);
    private static string ReverseId(string id) => Convert.ToHexString(Convert.FromHexString(id).Reverse().ToArray());
    internal static string Normalize(string path) => Path.IsPathFullyQualified(path)
        ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : throw new InvalidDataException("Expected an absolute path.");
    internal static bool Contains(string root, string child) => Paths.Equals(root, child) ||
        child.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
