using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Reads an explicitly selected, already exported JSON document. No ROM access,
/// key handling, external process, network access or automatic identity confirmation.</summary>
public sealed record LocalGameMetadataImport(string TitleId, string Name, byte[] Png)
{
    public const int MaxJsonBytes = 16 * 1024 * 1024;
    public const string Source = "Local metadata export (user selected JSON)";
    public GameIdentityEvidence Evidence => new(TitleId, Name, Source, GameIdentityEvidenceKind.Suggestion);

    public static LocalGameMetadataImport Read(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))))
            throw new InvalidDataException("Select a local JSON export.");
        var text = SharedGameMetadataFiles.ReadOptionalText(path, MaxJsonBytes) ?? throw new FileNotFoundException("JSON export not found.");
        return Parse(text);
    }

    public static LocalGameMetadataImport Parse(string json)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxJsonBytes) throw new InvalidDataException("JSON export too large.");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (Text(root, "kind") != "nx") throw new InvalidDataException("Unsupported metadata export.");
        var full = Field(root, "full");
        var id = Text(full, "application_title_id_hex");
        if (Text(full, "title_kind") != "application" || id.Length != 16 ||
            !ulong.TryParse(id, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong number) ||
            (number & 0xFFFF000000000000UL) != 0x0100000000000000UL || (number & 0xFFFUL) != 0 ||
            Number(full, "application_title_id") != number)
            throw new InvalidDataException("Expected consistent base application Title ID.");
        var control = Field(full, "control");
        var titles = Field(control, "titles");
        if (titles.ValueKind != JsonValueKind.Array || titles.GetArrayLength() is < 1 or > 32)
            throw new InvalidDataException("Invalid title list.");
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var title in titles.EnumerateArray())
        {
            var language = Text(title, "language");
            var name = Text(title, "name");
            if (language.Length is < 1 or > 64 || language.Any(char.IsControl) ||
                name.Length is < 1 or > 512 || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
                !names.TryAdd(language, name.Trim())) throw new InvalidDataException("Invalid or duplicate localized title.");
        }
        var preferred = new[] { "BrazilianPortuguese", "Portuguese", "AmericanEnglish", "BritishEnglish" }
            .Select(language => names.GetValueOrDefault(language)).OfType<string>().FirstOrDefault() ?? names.Values.First();
        var icon = Field(control, "icon");
        var pixels = Field(icon, "png_bytes");
        if (pixels.ValueKind != JsonValueKind.Array || pixels.GetArrayLength() is < 33 or > SharedGameIconReader.MaxBytes)
            throw new InvalidDataException("Invalid PNG byte count.");
        var png = new byte[pixels.GetArrayLength()];
        int i = 0;
        foreach (var value in pixels.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetByte(out byte b))
                throw new InvalidDataException("Invalid PNG byte.");
            png[i++] = b;
        }
        if (!SharedGameIconReader.HasBoundedDimensions(png, true) ||
            Number(icon, "width") != BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)) ||
            Number(icon, "height") != BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)))
            throw new InvalidDataException("Invalid PNG header or declared dimensions.");
        return new(number.ToString("X16", CultureInfo.InvariantCulture), preferred, png);
    }

    private static JsonElement Field(JsonElement parent, string key)
    {
        if (parent.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Missing metadata object.");
        JsonElement result = default;
        foreach (var property in parent.EnumerateObject())
            if (property.NameEquals(key))
            {
                if (result.ValueKind != JsonValueKind.Undefined) throw new InvalidDataException("Duplicate metadata field: " + key);
                result = property.Value;
            }
        if (result.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException("Missing metadata field: " + key);
        return result;
    }

    private static string Text(JsonElement parent, string key)
    {
        var value = Field(parent, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : throw new InvalidDataException("Invalid metadata text: " + key);
    }

    private static ulong Number(JsonElement parent, string key)
    {
        var value = Field(parent, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong number) ? number :
            throw new InvalidDataException("Invalid metadata number: " + key);
    }

    public static SharedGameIconLibrary ImageLibrary(IEnumerable<string> protectedRoots, string? storageDirectory = null) =>
        new(storageDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SwitchSaveAssistant", "LocalExportedGameIcons"), protectedRoots);

    /// <summary>Never replaces an existing image. An identical retry is a no-op.
    /// The caller must first fully decode the PNG and obtain explicit consent.</summary>
    public void SaveImage(SharedGameIconLibrary library)
    {
        if (library.HasCustomFile(TitleId))
        {
            var previous = library.Read(TitleId);
            if (previous is not null && previous.AsSpan().SequenceEqual(Png)) return;
            throw new IOException("A different imported image already exists for this Title ID.");
        }
        library.ImportPng(TitleId, Png);
    }
}
