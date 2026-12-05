using System.Text.Json.Nodes;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class LocalGameMetadataImportTests : IDisposable
{
    private const string Id = "0100000000123000";
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGMM6AlgYGBgYmBgYGBgAAAOOgEwNEFSnAAAAABJRU5ErkJggg==");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("LocalGameMetadataImport-");
    private string Root => _root.FullName;
    private static JsonObject Valid() => new()
    {
        ["kind"] = "nx", ["full"] = new JsonObject
        {
            ["application_title_id_hex"] = Id, ["application_title_id"] = Convert.ToUInt64(Id, 16), ["title_kind"] = "application",
            ["control"] = new JsonObject
            {
                ["titles"] = new JsonArray(new JsonObject { ["language"] = "AmericanEnglish", ["name"] = "Synthetic Game" },
                    new JsonObject { ["language"] = "Portuguese", ["name"] = "Jogo Sintético" }),
                ["icon"] = new JsonObject { ["width"] = 2, ["height"] = 2,
                    ["png_bytes"] = new JsonArray(Png.Select(b => (JsonNode?)JsonValue.Create((int)b)).ToArray()) }
            }
        }
    };

    [Fact]
    public void ParsesOnlyBoundedFieldsAndPrefersPortuguese()
    {
        var data = Valid();
        data["files"] = new JsonArray(new JsonObject { ["name"] = "untrusted-path" });
        var imported = LocalGameMetadataImport.Parse(data.ToJsonString());
        Assert.Equal(Id, imported.TitleId);
        Assert.Equal("Jogo Sintético", imported.Name);
        Assert.Equal(Png, imported.Png);
        Assert.Equal(GameIdentityEvidenceKind.Suggestion, imported.Evidence.Kind);
        Assert.Null(imported.Evidence.IconPath);
        var result = new SharedGameIdentityService().Resolve([imported.Name], [imported.Evidence], []);
        Assert.Empty(result.EffectiveMappings);
        Assert.Equal(FolderGameIdentityState.Suggestion, Assert.Single(result.Games).State);
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("add_on_content")]
    [InlineData("unknown")]
    public void RejectsNonApplication(string kind)
    {
        var data = Valid(); data["full"]!["title_kind"] = kind;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Theory]
    [InlineData("0000000000000000")]
    [InlineData("0100000000123800")]
    [InlineData("0400000000123000")]
    [InlineData("0100000000123001")]
    public void RejectsNonBaseId(string id)
    {
        var data = Valid(); data["full"]!["application_title_id_hex"] = id;
        data["full"]!["application_title_id"] = Convert.ToUInt64(id, 16);
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void RejectsMismatchedNumericId()
    {
        var data = Valid(); data["full"]!["application_title_id"] = 1;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void RejectsDuplicateRelevantFields()
    {
        var json = Valid().ToJsonString().Replace("\"kind\":\"nx\"", "\"kind\":\"nx\",\"kind\":\"nx\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(json));
    }

    [Fact]
    public void RejectsNullFull()
    {
        var data = Valid(); data["full"] = null;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void RejectsDuplicateLanguage()
    {
        var data = Valid(); data["full"]!["control"]!["titles"]![1]!["language"] = "AmericanEnglish";
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(256)]
    public void RejectsInvalidByte(int value)
    {
        var data = Valid(); data["full"]!["control"]!["icon"]!["png_bytes"]![0] = value;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void RejectsDimensionMismatch()
    {
        var data = Valid(); data["full"]!["control"]!["icon"]!["width"] = 3;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void RejectsNonPng()
    {
        var data = Valid(); data["full"]!["control"]!["icon"]!["png_bytes"]![0] = 0;
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Parse(data.ToJsonString()));
    }

    [Fact]
    public void ReadsSelectedJsonWithoutModifyingIt()
    {
        var path = Path.Combine(Root, "export.json"); var json = Valid().ToJsonString();
        File.WriteAllText(path, json);
        Assert.Equal(Id, LocalGameMetadataImport.Read(path).TitleId);
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Throws<InvalidDataException>(() => LocalGameMetadataImport.Read(Path.Combine(Root, "game.nsp")));
    }

    [Fact]
    public void RetainsExistingImageAndAllowsIdenticalRetry()
    {
        var saveRoot = Path.Combine(Root, "saves");
        var library = LocalGameMetadataImport.ImageLibrary([saveRoot], Path.Combine(Root, "imported"));
        var imported = LocalGameMetadataImport.Parse(Valid().ToJsonString());
        imported.SaveImage(library); imported.SaveImage(library);
        Assert.Equal(Png, library.Read(Id));
        var different = (byte[])Png.Clone(); different[^1] ^= 1;
        Assert.Throws<IOException>(() => (imported with { Png = different }).SaveImage(library));
        Assert.Equal(Png, library.Read(Id));
    }

    [Fact]
    public void RejectsStorageInsideSaveRoot()
    {
        var library = LocalGameMetadataImport.ImageLibrary([Root], Path.Combine(Root, "imported"));
        var imported = LocalGameMetadataImport.Parse(Valid().ToJsonString());
        Assert.Throws<InvalidDataException>(() => imported.SaveImage(library));
        Assert.False(Directory.Exists(Path.Combine(Root, "imported")));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
