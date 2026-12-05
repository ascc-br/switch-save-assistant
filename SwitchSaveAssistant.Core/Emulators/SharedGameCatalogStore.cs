using System.Text.Json;
using System.Text;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Local metadata only. Callers must supply all active Folder/emulator roots
/// as protected roots. Manual mappings remain in NxEmuFolderMappingStore.</summary>
public sealed class SharedGameCatalogStore
{
    private const int SchemaVersion = 1;
    private const int MaxEvidence = 20_000;
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _directory;
    private readonly string[] _protectedRoots;
    private string CatalogPath => Path.Combine(_directory, "catalog.json");
    private sealed record CatalogDocument(int SchemaVersion, GameIdentityEvidence[] Evidence);

    public SharedGameCatalogStore(IEnumerable<string> protectedRoots, string? storageDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(protectedRoots);
        _directory = NormalizePath(storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwitchSaveAssistant", "SharedGameCatalog"));
        _protectedRoots = protectedRoots.Select(NormalizePath).ToArray();
        if (_protectedRoots.Length == 0)
            throw new ArgumentException("At least one protected root is required.", nameof(protectedRoots));
        EnsureSafeStorage();
    }

    public IReadOnlyList<GameIdentityEvidence> Load()
    {
        EnsureSafeStorage();
        var json = SharedGameMetadataFiles.ReadOptionalText(CatalogPath, MaxBytes);
        if (json is null) return [];
        var document = JsonSerializer.Deserialize<CatalogDocument>(json)
            ?? throw new InvalidDataException("Missing shared game catalog.");
        if (document.SchemaVersion != SchemaVersion || document.Evidence is null)
            throw new InvalidDataException("Invalid shared game catalog schema.");
        return Normalize(document.Evidence);
    }

    /// <summary>Collects the same bounded local evidence for all consumers. Roots must be
    /// explicitly recognized as Eden data and isolated from Folder/other emulator trees.
    /// Failed or canceled collection does not silently fall back to a stale catalog.</summary>
    public IReadOnlyList<GameIdentityEvidence> RefreshEdenEvidence(IEnumerable<string> edenDataRoots,
        IEnumerable<string> incompatibleRoots, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edenDataRoots);
        ArgumentNullException.ThrowIfNull(incompatibleRoots);
        cancellationToken.ThrowIfCancellationRequested();
        var roots = edenDataRoots.Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var excluded = incompatibleRoots.Select(NormalizePath).ToArray();
        EnsureSafeStorage();
        foreach (var root in roots)
        {
            if (!_protectedRoots.Any(p => Contains(p, root)) || Contains(root, _directory) || Contains(_directory, root) ||
                excluded.Any(p => Contains(p, root) || Contains(root, p)))
                throw new InvalidDataException("Eden metadata and active save roots must be separate directory trees.");
        }
        var fresh = new EdenGameEvidenceCollector().Collect(roots);
        cancellationToken.ThrowIfCancellationRequested();
        return fresh.Count == 0 ? Load() : Merge(fresh);
    }

    /// <summary>Retains contradictory evidence and its original classification. A failed
    /// read/validation never replaces an existing catalog. No implicit manual promotion.</summary>
    public IReadOnlyList<GameIdentityEvidence> Merge(IEnumerable<GameIdentityEvidence> evidence)
    {
        var incoming = Normalize(evidence);
        EnsureSafeStorage();
        Directory.CreateDirectory(_directory);
        EnsureSafeStorage();
        var lockPath = Path.Combine(_directory, "catalog.lock");
        SharedGameMetadataFiles.RequireOptionalRegularFile(lockPath);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Load();
        var combined = Normalize(previous.Concat(incoming));
        if (combined.Length == previous.Count && File.Exists(CatalogPath)) return previous;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new CatalogDocument(SchemaVersion, combined), Options);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Shared game catalog exceeds size limit.");
        var temp = Path.Combine(_directory, "catalog." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            EnsureSafeStorage();
            File.Move(temp, CatalogPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return combined;
    }

    internal static GameIdentityEvidence[] Normalize(IEnumerable<GameIdentityEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var unique = new Dictionary<string, GameIdentityEvidence>(StringComparer.Ordinal);
        foreach (var entry in evidence)
        {
            if (entry is null || entry.TitleId is null || entry.TitleId.Length != 16 ||
                !entry.TitleId.All(Uri.IsHexDigit) || !ValidText(entry.Name, 512) ||
                !ValidText(entry.Source, 2048) || !Enum.IsDefined(entry.Kind) ||
                (entry.IconPath is not null && !ValidText(entry.IconPath, 2048)) ||
                (entry.Aliases is not null && (entry.Aliases.Count > 64 ||
                    entry.Aliases.Any(a => !ValidText(a, 512)))))
                throw new InvalidDataException("Invalid shared game catalog evidence.");
            var normalized = entry with
            {
                TitleId = entry.TitleId.ToUpperInvariant(), Name = NormalizeText(entry.Name),
                Aliases = entry.Aliases is null || entry.Aliases.Count == 0 ? null : entry.Aliases
                    .Select(NormalizeText).Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal).ToArray()
            };
            var key = JsonSerializer.Serialize(normalized);
            unique.TryAdd(key, normalized);
            if (unique.Count > MaxEvidence) throw new InvalidDataException("Too many shared game catalog entries.");
        }
        return unique.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).ToArray();
    }

    private static bool ValidText(string? value, int max) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= max && !value.Any(char.IsControl);
    private static string NormalizeText(string text) => text.Trim().Normalize(NormalizationForm.FormC);
    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static bool Contains(string parent, string child) =>
        string.Equals(parent, child, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private void EnsureSafeStorage()
    {
        if (_protectedRoots.Any(root => Contains(root, _directory) || Contains(_directory, root)))
            throw new InvalidDataException("Shared catalog and save/emulator roots must be separate directory trees.");
        SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
        SharedGameMetadataFiles.RequireOptionalRegularFile(CatalogPath);
    }
}

/// <summary>Bounded reads of explicitly named metadata, with no reparse-point traversal.</summary>
internal static class SharedGameMetadataFiles
{
    internal static bool RequireOptionalDirectory(string path)
    {
        var exists = true;
        for (DirectoryInfo? current = new(path); current is not null; current = current.Parent)
        {
            try
            {
                var attributes = File.GetAttributes(current.FullName);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw new IOException("Unsafe metadata directory: " + current.FullName);
            }
            catch (FileNotFoundException) { exists = false; }
            catch (DirectoryNotFoundException) { exists = false; }
        }
        return exists;
    }

    internal static bool RequireOptionalRegularFile(string path)
    {
        if (!RequireOptionalDirectory(Path.GetDirectoryName(path)!)) return false;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("Unsafe metadata file: " + path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string? ReadOptionalText(string path, int maxBytes)
    {
        if (!RequireOptionalRegularFile(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes) throw new InvalidDataException("Metadata exceeds size limit: " + path);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("Metadata changed during read: " + path);
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }
}
