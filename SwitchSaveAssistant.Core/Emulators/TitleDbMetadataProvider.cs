using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

public enum TitleDbRegion { Brazil, UnitedStates }

// Each regional source record is retained independently, including editions sharing an ID.
// HasIconReference is informational only; no external image URL is persisted or followed.
public sealed record TitleDbGameRecord(string SourceRecordId, string TitleId, string Name,
    bool? IsDemo, bool HasIconReference);

public sealed record TitleDbSnapshot(int SchemaVersion, TitleDbRegion Region, DateTimeOffset RetrievedUtc,
    int SourceEntries, TitleDbGameRecord[] Games)
{
    public const int CurrentSchema = 1;
    public const int MaxRecords = 100_000;

    public IReadOnlyList<TitleDbGameRecord> FindByTitleId(string titleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(titleId);
        if (!TitleDbMetadataProvider.IsTitleId(titleId)) throw new ArgumentException("Invalid Title ID.", nameof(titleId));
        return Games.Where(g => string.Equals(g.TitleId, titleId, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Candidate search only. Never supplies effective save mappings or trusted evidence.</summary>
    public IReadOnlyList<TitleDbGameRecord> FindNameCandidates(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = SearchKey(name);
        return key.Length == 0 ? [] : Games.Where(g => SearchKey(g.Name) == key).ToArray();
    }

    private static string SearchKey(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value.Normalize(NormalizationForm.FormC))
        {
            if (c is '\u2122' or '\u00ae' or '\u00a9') continue;
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) builder.Append(' ');
            else builder.Append(char.ToUpperInvariant(c));
        }
        return string.Join(" ", builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    internal void Validate(TitleDbRegion expectedRegion)
    {
        if (SchemaVersion != CurrentSchema || !Enum.IsDefined(Region) || Region != expectedRegion ||
            RetrievedUtc == default || Games is null || Games.Length == 0 || Games.Length > MaxRecords ||
            SourceEntries < Games.Length || SourceEntries > MaxRecords)
            throw new InvalidDataException("Invalid TitleDB snapshot.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var game in Games)
            if (game is null || !TitleDbMetadataProvider.ValidText(game.SourceRecordId, 128) ||
                !TitleDbMetadataProvider.IsTitleId(game.TitleId) || game.TitleId != game.TitleId.ToUpperInvariant() ||
                !TitleDbMetadataProvider.ValidText(game.Name, 512) || !seen.Add(game.SourceRecordId))
                throw new InvalidDataException("Invalid or duplicate TitleDB source record.");
    }
}

/// <summary>Explicit, regional metadata refresh. No ROMs, save files, game IDs or personal paths
/// are sent to the network. Image downloads are deliberately not implemented.</summary>
public sealed class TitleDbMetadataProvider : IDisposable
{
    public const int MaxResponseBytes = 128 * 1024 * 1024;
    private readonly HttpClient _client;

    public TitleDbMetadataProvider() : this(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { }

    // The injected handler is a trusted dependency (e.g. a test fixture); production uses the
    // parameterless constructor with the fixed transport policy above.
    public TitleDbMetadataProvider(HttpMessageHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("SwitchSaveAssistant/MetadataCatalog");
    }

    public static Uri SourceUri(TitleDbRegion region) => new(
        "https://raw.githubusercontent.com/blawar/titledb/master/" + RegionFile(region) + ".json");

    internal static string RegionFile(TitleDbRegion region) => region switch
    {
        TitleDbRegion.Brazil => "BR.pt", TitleDbRegion.UnitedStates => "US.en",
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    public async Task<TitleDbSnapshot> FetchAsync(TitleDbRegion region, bool allowOnline,
        CancellationToken cancellationToken = default)
    {
        if (!allowOnline) throw new InvalidOperationException("Explicit online authorization required.");
        cancellationToken.ThrowIfCancellationRequested();
        var uri = SourceUri(region);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(180));
        var token = deadline.Token;
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("TitleDB HTTP " + (int)response.StatusCode);
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("TitleDB response exceeds byte limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxResponseBytes) throw new InvalidDataException("TitleDB response exceeds byte limit.");
            buffer.Write(chunk, 0, count);
        }
        buffer.Position = 0;
        // Accept an optional UTF-8 BOM, not a different text encoding.
        if (buffer.ReadByte() != 0xef || buffer.ReadByte() != 0xbb || buffer.ReadByte() != 0xbf) buffer.Position = 0;
        using var document = await JsonDocument.ParseAsync(buffer, new JsonDocumentOptions { MaxDepth = 64 }, token).ConfigureAwait(false);
        return Project(document.RootElement, region, token);
    }

    private static TitleDbSnapshot Project(JsonElement root, TitleDbRegion region, CancellationToken token)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Unexpected TitleDB root.");
        var games = new List<TitleDbGameRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = 0;
        foreach (var property in root.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (++entries > TitleDbSnapshot.MaxRecords || !seen.Add(property.Name))
                throw new InvalidDataException("Too many or duplicate TitleDB source entries.");
            var entry = property.Value;
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in entry.EnumerateObject())
                if (!fields.Add(field.Name)) throw new InvalidDataException("Duplicate TitleDB record field.");
            var id = StringField(entry, "id");
            var name = StringField(entry, "name")?.Trim();
            if (!IsTitleId(id) || !ValidText(name, 512) || !ValidText(property.Name, 128)) continue;
            bool? demo = entry.TryGetProperty("isDemo", out var flag) ? flag.ValueKind switch
            {
                JsonValueKind.True => true, JsonValueKind.False => false, _ => null
            } : null;
            games.Add(new(property.Name, id!.ToUpperInvariant(), name!, demo,
                !string.IsNullOrWhiteSpace(StringField(entry, "iconUrl"))));
        }
        var result = new TitleDbSnapshot(TitleDbSnapshot.CurrentSchema, region, DateTimeOffset.UtcNow, entries,
            games.OrderBy(g => g.TitleId, StringComparer.Ordinal).ThenBy(g => g.SourceRecordId, StringComparer.Ordinal).ToArray());
        result.Validate(region);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static string? StringField(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool IsTitleId(string? value) => value is { Length: 16 } && value.All(Uri.IsHexDigit) && value != "0000000000000000";
    internal static bool ValidText(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    public void Dispose() => _client.Dispose();
}
