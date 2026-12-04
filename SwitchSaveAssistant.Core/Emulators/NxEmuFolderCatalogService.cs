using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

public sealed record NxEmuFolderGameMapping(string GameName, string TitleId);

public sealed record NxEmuFolderGameCandidate(
    string Category, string GameName, string GamePath, string? TitleId,
    IReadOnlyList<NxEmuFolderSaveEntry> IdentifiedSaves,
    IReadOnlyList<string> ProfilePaths);

public sealed record NxEmuFolderCatalog(IReadOnlyList<NxEmuFolderGameCandidate> Games)
{
    public IReadOnlyList<NxEmuFolderSaveEntry> IdentifiedSaves =>
        Games.SelectMany(game => game.IdentifiedSaves).ToArray();

    public bool HasUnidentifiedGames => Games.Any(game => game.TitleId is null);
}

/// <summary>Discovers the existing Folder hierarchy without guessing Title IDs or writing files.</summary>
public sealed class NxEmuFolderCatalogService
{
    private static readonly string[] Categories = ["Installed games", "Uninstalled games"];

    public NxEmuFolderCatalog Read(string folderRoot, IEnumerable<NxEmuFolderGameMapping> mappings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderRoot);
        var byName = ValidateMappings(mappings).ToDictionary(m => m.GameName, m => m.TitleId,
            StringComparer.OrdinalIgnoreCase);
        var root = new DirectoryInfo(Path.GetFullPath(folderRoot));
        RequireSafeDirectory(root);
        var games = new List<NxEmuFolderGameCandidate>();
        var categoryCount = 0;
        foreach (var category in Categories)
        {
            var categoryDirectory = new DirectoryInfo(Path.Combine(root.FullName, category));
            // Do not interpret a file, dangling reparse point or inaccessible path as an absent category.
            try { _ = File.GetAttributes(categoryDirectory.FullName); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            RequireSafeDirectory(categoryDirectory);
            categoryCount++;
            foreach (var game in Directories(categoryDirectory))
            {
                RequireSafeDirectory(game);
                var profiles = Directories(game).ToArray();
                foreach (var profile in profiles) RequireSafeDirectory(profile);
                byName.TryGetValue(game.Name, out var titleId);
                var entries = titleId is null ? Array.Empty<NxEmuFolderSaveEntry>() : profiles
                    .Select(profile => new NxEmuFolderSaveEntry(titleId, profile.Name, profile.FullName)).ToArray();
                games.Add(new(category, game.Name, game.FullName, titleId, entries,
                    profiles.Select(profile => profile.FullName).ToArray()));
            }
        }
        if (categoryCount == 0)
            throw new InvalidDataException("Folder must contain Installed games or Uninstalled games.");
        return new(games);
    }

    internal static NxEmuFolderGameMapping[] ValidateMappings(IEnumerable<NxEmuFolderGameMapping> mappings)
    {
        ArgumentNullException.ThrowIfNull(mappings);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<NxEmuFolderGameMapping>();
        foreach (var mapping in mappings)
        {
            if (mapping is null || string.IsNullOrWhiteSpace(mapping.GameName) ||
                mapping.GameName is "." or ".." || mapping.GameName.IndexOfAny(['/', '\\', ':']) >= 0 ||
                mapping.GameName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("A mapping must identify an exact game directory name, not a path.");
            if (mapping.TitleId is null || mapping.TitleId.Length != 16 || !mapping.TitleId.All(Uri.IsHexDigit))
                throw new InvalidDataException("A mapping must contain a 16-digit hexadecimal Title ID.");
            if (!names.Add(mapping.GameName) || !ids.Add(mapping.TitleId))
                throw new InvalidDataException("Duplicate game name or Title ID in Folder mappings.");
            result.Add(mapping with { TitleId = mapping.TitleId.ToUpperInvariant() });
        }
        return result.OrderBy(m => m.GameName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<DirectoryInfo> Directories(DirectoryInfo root) =>
        root.EnumerateDirectories("*", new EnumerationOptions
        { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false })
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);

    internal static void RequireSafeDirectory(DirectoryInfo directory)
    {
        // Attributes (rather than Exists alone) surfaces inaccessible paths and dangling links.
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            var attributes = File.GetAttributes(current.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse point in directory path: " + current.FullName);
            if ((attributes & FileAttributes.Directory) == 0 || !current.Exists)
                throw new DirectoryNotFoundException(current.FullName);
        }
    }
}

/// <summary>Stores only explicitly supplied name/Title ID mappings, separately for each Folder root.</summary>
public sealed class NxEmuFolderMappingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _storageDirectory;
    private sealed record MappingDocument(int SchemaVersion, string FolderRoot, NxEmuFolderGameMapping[] Mappings);

    public NxEmuFolderMappingStore(string? storageDirectory = null) =>
        _storageDirectory = Path.GetFullPath(storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwitchSaveAssistant", "NxEmuFolderMappings"));

    public IReadOnlyList<NxEmuFolderGameMapping> Load(string folderRoot)
    {
        var root = NormalizeRoot(folderRoot);
        var path = GetPath(root);
        // Read directly; File.Exists would hide some access errors.
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var document = JsonSerializer.Deserialize<MappingDocument>(json)
            ?? throw new InvalidDataException("Missing Folder mapping document.");
        if (document.SchemaVersion != 1 || document.Mappings is null ||
            !string.Equals(document.FolderRoot, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid Folder mapping document or root.");
        return NxEmuFolderCatalogService.ValidateMappings(document.Mappings);
    }

    public void Save(string folderRoot, IEnumerable<NxEmuFolderGameMapping> mappings) =>
        SaveCore(folderRoot, mappings, null, [], false);

    /// <summary>Compare-and-save for reviewed changes. All current writers share the same
    /// per-root lock. Preserve the prior document when replacing it.</summary>
    public void SaveIfUnchanged(string folderRoot, IEnumerable<NxEmuFolderGameMapping> expected,
        IEnumerable<NxEmuFolderGameMapping> mappings, IEnumerable<string>? protectedRoots = null) =>
        SaveCore(folderRoot, mappings, NxEmuFolderCatalogService.ValidateMappings(expected), protectedRoots ?? [], true);

    private void SaveCore(string folderRoot, IEnumerable<NxEmuFolderGameMapping> mappings,
        NxEmuFolderGameMapping[]? expected, IEnumerable<string> protectedRoots, bool backupPrevious)
    {
        var root = NormalizeRoot(folderRoot);
        var path = GetPath(root);
        foreach (var protectedRoot in protectedRoots.Select(NormalizeRoot))
            if (Contains(protectedRoot, _storageDirectory) || Contains(_storageDirectory, protectedRoot))
                throw new InvalidDataException("Mapping storage overlaps a protected root.");
        var validated = NxEmuFolderCatalogService.ValidateMappings(mappings);
        var catalog = new NxEmuFolderCatalogService().Read(root, validated);
        EnsureStoragePathSafe();
        Directory.CreateDirectory(_storageDirectory);
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(_storageDirectory));
        // Keep coordination artifacts in a subdirectory, not among mapping documents.
        var lockDirectory = Path.Combine(_storageDirectory, "locks");
        SharedGameMetadataFiles.RequireOptionalDirectory(lockDirectory);
        Directory.CreateDirectory(lockDirectory);
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(lockDirectory));
        var lockPath = Path.Combine(lockDirectory, Path.GetFileName(path) + ".lock");
        SharedGameMetadataFiles.RequireOptionalRegularFile(lockPath);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Load(root);
        if (expected is not null && !previous.SequenceEqual(expected))
            throw new InvalidOperationException("Folder mappings changed; reload and review again.");
        foreach (var mapping in validated)
            if (!previous.Contains(mapping) && !catalog.Games.Any(game => string.Equals(game.GameName, mapping.GameName,
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Mapping refers to a missing game directory: " + mapping.GameName);
        var suffix = Guid.NewGuid().ToString("N");
        var temp = path + "." + suffix + ".tmp";
        var backup = path + "." + suffix + ".bak";
        var ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                JsonSerializer.Serialize(stream, new MappingDocument(1, root, validated), JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            EnsureStoragePathSafe();
            if (SharedGameMetadataFiles.RequireOptionalRegularFile(path))
            {
                if (backupPrevious)
                {
                    if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("Backup already exists.");
                    File.Replace(temp, path, backup);
                }
                else File.Move(temp, path, overwrite: true);
            }
            else File.Move(temp, path);
        }
        finally { if (ownsTemp && File.Exists(temp)) File.Delete(temp); }
    }

    private string GetPath(string root)
    {
        // Never store mapping metadata in the central save tree or its ancestors.
        if (Contains(root, _storageDirectory) || Contains(_storageDirectory, root))
            throw new InvalidDataException("Folder and mapping storage must be separate directory trees.");
        EnsureStoragePathSafe();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
        var path = Path.Combine(_storageDirectory, key + ".json");
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Reparse point in mapping file: " + path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        return path;
    }

    private void EnsureStoragePathSafe()
    {
        for (DirectoryInfo? current = new(_storageDirectory); current is not null; current = current.Parent)
        {
            try
            {
                var attributes = File.GetAttributes(current.FullName);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new IOException("Unsafe mapping storage path: " + current.FullName);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static string NormalizeRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private static bool Contains(string parent, string child)
    {
        parent = Path.TrimEndingDirectorySeparator(parent);
        child = Path.TrimEndingDirectorySeparator(child);
        return string.Equals(parent, child, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }
}
