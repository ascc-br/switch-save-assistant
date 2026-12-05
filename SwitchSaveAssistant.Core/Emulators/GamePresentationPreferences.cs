namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Presentation only: a preferred commercial record per verified Title ID.</summary>
public sealed class GamePresentationPreferences
{
    private readonly string _directory;
    private readonly string[] _protectedRoots;
    public GamePresentationPreferences(IEnumerable<string> protectedRoots, string? storageDirectory = null)
    {
        _protectedRoots = protectedRoots.Select(Path.GetFullPath).ToArray();
        if (_protectedRoots.Length == 0) throw new ArgumentException("Protected roots required.", nameof(protectedRoots));
        _directory = Path.GetFullPath(storageDirectory ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "SwitchSaveAssistant", "GamePresentation"));
        EnsureSafe();
    }

    private void EnsureSafe()
    {
        PresentationPaths.RequireSeparate(_directory, _protectedRoots);
        SharedGameMetadataFiles.RequireOptionalDirectory(_directory);
    }

    private string PreferencePath(string titleId)
    {
        if (!TitleDbMetadataProvider.IsTitleId(titleId)) throw new ArgumentException("Invalid Title ID.", nameof(titleId));
        return Path.Combine(_directory, titleId.ToUpperInvariant() + ".nsu.txt");
    }

    private static bool ValidRecord(string value) => value.Length is > 0 and <= 32 && value.All(c => c is >= '0' and <= '9');

    public string? Load(string titleId)
    {
        EnsureSafe();
        var value = SharedGameMetadataFiles.ReadOptionalText(PreferencePath(titleId), 128);
        if (value is not null && !ValidRecord(value)) throw new InvalidDataException("Invalid presentation preference.");
        return value;
    }

    public static TitleDbGameRecord? Resolve(string titleId, string? recordId, IEnumerable<TitleDbSnapshot> sources)
    {
        if (recordId is null || !ValidRecord(recordId) || !TitleDbMetadataProvider.IsTitleId(titleId)) return null;
        var matches = sources.OrderBy(s => s.Region).SelectMany(s => s.Games)
            .Where(g => g.SourceRecordId == recordId).ToArray();
        // A contradictory source record or demo must not be used for presentation.
        return matches.Length > 0 && matches.All(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase) && g.IsDemo == false)
            ? matches[0] : null;
    }

    public void SaveIfUnchanged(string titleId, string? expected, string? preferred, IEnumerable<TitleDbSnapshot> sources)
    {
        var path = PreferencePath(titleId);
        if (preferred is not null && Resolve(titleId, preferred, sources) is null)
            throw new InvalidDataException("Commercial record is missing or inconsistent.");
        EnsureSafe();
        if (expected == preferred && Load(titleId) == expected) return;
        Directory.CreateDirectory(_directory);
        EnsureSafe();
        SharedGameMetadataFiles.RequireOptionalRegularFile(path + ".lock");
        using var gate = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (Load(titleId) != expected) throw new IOException("Presentation preference changed during review.");
        if (preferred == expected) return;
        var backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
        if (preferred is null) { File.Move(path, backup); return; }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                stream.Write(System.Text.Encoding.UTF8.GetBytes(preferred));
                stream.Flush(flushToDisk: true);
            }
            EnsureSafe();
            if (expected is null) File.Move(temp, path);
            else File.Replace(temp, path, backup);
        }
        finally { if (ownsTemp && File.Exists(temp)) File.Delete(temp); }
    }
}

internal static class PresentationPaths
{
    internal static void RequireSeparate(string directory, IEnumerable<string> roots)
    {
        static string Normalize(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p));
        static bool Contains(string parent, string child) => string.Equals(parent, child, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        var target = Normalize(directory);
        if (roots.Select(Normalize).Any(root => Contains(root, target) || Contains(target, root)))
            throw new InvalidDataException("Presentation and save roots must be separate directory trees.");
    }
}
