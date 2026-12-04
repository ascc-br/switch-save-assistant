using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Collects evidence from the local formats supported by EdenMetadataService,
/// before the legacy first-name-wins consolidation. Does not scan ROM directories,
/// read save payloads or change the existing Eden display behavior.</summary>
public sealed class EdenGameEvidenceCollector
{
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private const int MaxFiles = 5_000;
    private const int MaxTotalCharacters = 32 * 1024 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Loading = new(@"\bLoading\s+(?<title>.+?)\s+\((?<id>[0-9A-Fa-f]{16})\)",
        RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Boot = new(@"\bBooting game:\s*(?<id>[0-9A-Fa-f]{16})\s*\|\s*(?<title>.+?)(?:\s+\(64-bit\)|\s+\|\s+|$)",
        RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Recent = new(@"(?<path>[^,\r\n]*?\[(?<id>[0-9A-Fa-f]{16})\][^,\r\n]*)",
        RegexOptions.None, RegexTimeout);
    private static readonly Regex FormatSuffix = new(@"\s*\[(?:NSP|NSZ|XCI|XCZ)\]\s*$",
        RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex[] LogPatterns = [Loading, Boot];
    private static readonly string[] LogNames = ["eden_log.txt", "eden_log.txt.old.txt", "eden_log.txt.old"];
    private static readonly string[] IconExtensions = [".jpeg", ".jpg", ".png"];

    private static bool IsOptionalIcon(string path)
    {
        try { return SharedGameMetadataFiles.RequireOptionalRegularFile(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    public IReadOnlyList<GameIdentityEvidence> Collect(IEnumerable<string> edenDataRoots)
    {
        ArgumentNullException.ThrowIfNull(edenDataRoots);
        var result = new List<GameIdentityEvidence>();
        var files = 0;
        long characters = 0;
        string? Read(string path, int limit = MaxFileBytes)
        {
            var text = SharedGameMetadataFiles.ReadOptionalText(path, limit);
            if (text is null) return null;
            if (++files > MaxFiles || (characters += text.Length) > MaxTotalCharacters)
                throw new InvalidDataException("Eden metadata collection exceeds its safety limits.");
            return text;
        }

        foreach (var root in edenDataRoots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Root selection/detection belongs to the caller; never scan unrelated directories.
            if (!SharedGameMetadataFiles.RequireOptionalDirectory(root)) continue;
            var cache = Path.Combine(root, "cache", "game_list");
            void Add(string id, string? title, string file, GameIdentityEvidenceKind kind)
            {
                if (id.Length != 16 || !id.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(title)) return;
                title = title.Trim();
                // Do not persist paths accidentally captured from logs as game names.
                if (title.Contains('\\') || title.Contains('/') || title.Any(char.IsControl)) return;
                if (new[] { ".nsp", ".nsz", ".xci", ".xcz", ".nca" }.Any(ext => title.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                    kind = GameIdentityEvidenceKind.Suggestion;
                var normalizedId = id.ToUpperInvariant();
                string? icon = null;
                if (kind == GameIdentityEvidenceKind.ValidatedMetadata)
                    icon = IconExtensions.Select(ext => Path.Combine(cache, normalizedId + ext))
                        .FirstOrDefault(IsOptionalIcon);
                result.Add(new(normalizedId, title, "Eden:" + file, kind, IconPath: icon));
                if (result.Count > 20_000) throw new InvalidDataException("Too many Eden metadata observations.");
            }

            if (SharedGameMetadataFiles.RequireOptionalDirectory(cache))
            {
                var jsonPath = Path.Combine(cache, "game_metadata_cache.json");
                if (Read(jsonPath) is { } json)
                {
                    using var document = JsonDocument.Parse(json);
                    if (document.RootElement.ValueKind != JsonValueKind.Object ||
                        !document.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                        throw new InvalidDataException("Invalid Eden metadata cache schema.");
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object ||
                            !entry.TryGetProperty("program_id", out var id) || id.ValueKind != JsonValueKind.String ||
                            !entry.TryGetProperty("title", out var name) || name.ValueKind != JsonValueKind.String)
                            throw new InvalidDataException("Invalid Eden metadata cache entry.");
                        Add(id.GetString()!, name.GetString(), jsonPath, GameIdentityEvidenceKind.ValidatedMetadata);
                    }
                }
                foreach (var file in Directory.EnumerateFiles(cache, "*.appname.txt", new EnumerationOptions
                         { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false }))
                {
                    const string suffix = ".appname.txt";
                    var name = Path.GetFileName(file);
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    var id = name[..^suffix.Length];
                    if (id.Length != 16 || !id.All(Uri.IsHexDigit)) continue;
                    Add(id, Read(file, 8192)?.Trim('\0', '\r', '\n', ' ', '\t'), file,
                        GameIdentityEvidenceKind.ValidatedMetadata);
                }
            }

            foreach (var logName in LogNames)
            {
                var path = Path.Combine(root, "log", logName);
                if (Read(path) is not { } log) continue;
                using var lines = new StringReader(log);
                while (lines.ReadLine() is { } line)
                {
                    foreach (var pattern in LogPatterns)
                    {
                        var match = pattern.Match(line);
                        if (match.Success)
                            Add(match.Groups["id"].Value, match.Groups["title"].Value, path,
                                GameIdentityEvidenceKind.ValidatedMetadata);
                    }
                }
            }

            var config = Path.Combine(root, "config", "qt-config.ini");
            if (Read(config) is not { } ini) continue;
            using var configLines = new StringReader(ini);
            while (configLines.ReadLine() is { } line)
            {
                const string prefix = "Paths\\recentFiles=";
                if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (Match match in Recent.Matches(line[prefix.Length..]))
                {
                    var path = match.Groups["path"].Value.Trim().Trim('"').Replace('\\', '/');
                    var basename = path[(path.LastIndexOf('/') + 1)..];
                    var id = match.Groups["id"].Value;
                    var marker = basename.IndexOf("[" + id + "]", StringComparison.OrdinalIgnoreCase);
                    if (marker < 0) continue;
                    var title = FormatSuffix.Replace(basename[..marker], "").Trim(' ', '-', '_', '.');
                    Add(id, title, config, GameIdentityEvidenceKind.Suggestion);
                }
            }
        }
        return SharedGameCatalogStore.Normalize(result);
    }
}
