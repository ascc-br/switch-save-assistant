using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Separate, compact regional index. Does not merge external suggestions into the
/// trusted SharedGameCatalogStore, manual mappings, or GameIcons. Supply all active save roots.</summary>
public sealed class TitleDbIndexStore
{
    private const int MaxIndexBytes = 32 * 1024 * 1024;
    private readonly string _directory;
    private readonly string[] _protectedRoots;
    private static readonly JsonSerializerOptions Options = new();

    public TitleDbIndexStore(IEnumerable<string> protectedRoots, string? storageDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(protectedRoots);
        _protectedRoots = protectedRoots.Select(NormalizePath).ToArray();
        if (_protectedRoots.Length == 0) throw new ArgumentException("Protected roots are required.", nameof(protectedRoots));
        _directory = NormalizePath(storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwitchSaveAssistant", "ExternalGameCatalog", "TitleDB"));
        EnsureSafeDirectory();
    }

    private string IndexPath(TitleDbRegion region) => Path.Combine(_directory, TitleDbMetadataProvider.RegionFile(region) + ".index.json");

    public TitleDbSnapshot? Load(TitleDbRegion region)
    {
        EnsureSafeDirectory();
        var json = SharedGameMetadataFiles.ReadOptionalText(IndexPath(region), MaxIndexBytes);
        if (json is null) return null;
        var result = JsonSerializer.Deserialize<TitleDbSnapshot>(json, Options) ?? throw new InvalidDataException("Missing TitleDB index.");
        result.Validate(region);
        return result;
    }

    public async Task<TitleDbSnapshot> RefreshAsync(TitleDbMetadataProvider provider, TitleDbRegion region,
        bool allowOnline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        EnsureSafeDirectory();
        var snapshot = await provider.FetchAsync(region, allowOnline, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        Save(snapshot, cancellationToken);
        return snapshot;
    }

    private void Save(TitleDbSnapshot snapshot, CancellationToken token)
    {
        snapshot.Validate(snapshot.Region);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Options);
        if (bytes.Length > MaxIndexBytes) throw new InvalidDataException("TitleDB index exceeds size limit.");
        EnsureSafeDirectory();
        Directory.CreateDirectory(_directory);
        EnsureSafeDirectory();
        var path = IndexPath(snapshot.Region);
        var lockPath = path + ".lock";
        SharedGameMetadataFiles.RequireOptionalRegularFile(lockPath);
        using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Load(snapshot.Region); // never replace a corrupt index implicitly
        if (previous is not null && previous.RetrievedUtc > snapshot.RetrievedUtc)
            throw new InvalidDataException("A newer TitleDB index is already installed.");
        var suffix = Guid.NewGuid().ToString("N");
        var temp = path + "." + suffix + ".tmp";
        var backup = path + "." + suffix + ".bak";
        var ownsTemp = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            EnsureSafeDirectory();
            token.ThrowIfCancellationRequested();
            if (previous is null) File.Move(temp, path);
            else
            {
                SharedGameMetadataFiles.RequireOptionalRegularFile(path);
                if (File.Exists(backup) || Directory.Exists(backup)) throw new IOException("Backup already exists.");
                File.Replace(temp, path, backup);
            }
        }
        finally { if (ownsTemp && File.Exists(temp)) File.Delete(temp); }
    }

    private void EnsureSafeDirectory()
    {
        if (_protectedRoots.Any(root => Contains(root, _directory) || Contains(_directory, root)))
            throw new InvalidDataException("External catalog and save roots must be separate directory trees.");
        SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
    }
    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Contains(string parent, string child) => string.Equals(parent, child, StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
