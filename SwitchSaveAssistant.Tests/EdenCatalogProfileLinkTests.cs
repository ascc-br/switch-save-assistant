using SwitchSaveAssistant.Core.Profiles;

namespace SwitchSaveAssistant.Tests;

public sealed class EdenCatalogProfileLinkTests : IDisposable
{
    private const string Native = "241AA55C9FC9954AFAC2A0C24A473E47";
    private const string Other = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private readonly string _root = Directory.CreateTempSubdirectory("SsaEdenCatalogLinks-").FullName;
    private PlayerProfileLinkService Service => new(Path.Combine(_root, "profiles.json"));

    [Fact]
    public void LinkAndUnlinkPreserveOtherPlatformsAndSaveBytes()
    {
        var service = Service;
        var player = service.CreateProfile("Player");
        service.Bind(player.Id, new PlayerProfileBinding
        {
            Platform = "Switch", NativeId = "Console", DisplayName = "Console",
            IdentityKind = ProfileIdentityKind.DisplayNameOnly
        });
        service.Bind(player.Id, new PlayerProfileBinding
        {
            Platform = "NxEmu", NativeId = Other, DisplayName = "Nx",
            IdentityKind = ProfileIdentityKind.StableId
        });
        var save = Path.Combine(_root, "save.bin");
        File.WriteAllBytes(save, [1, 2, 3]);
        service.BindEdenCatalogProfile(player.Id, Native, "Eden user");
        var linked = new PlayerProfileResolver(Service.LoadValidated()).ResolveEdenProfileId(Native);
        Assert.Equal(player.Id, linked.LogicalPlayerId);
        Assert.Equal("Player", linked.LogicalPlayerName);
        Service.UnbindEdenCatalogProfile(player.Id, Native);
        var document = Service.LoadValidated();
        Assert.Equal(ProfileAliasResolutionKind.Unlinked, new PlayerProfileResolver(document).ResolveEdenProfileId(Native).Kind);
        Assert.Equal(2, Assert.Single(document.Profiles).Bindings.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(save));
    }

    [Theory]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("not-a-uuid")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void RejectInvalidOrDeviceIdentity(string id)
    {
        var service = Service;
        var player = service.CreateProfile("Player");
        var before = File.ReadAllText(service.ProfilesPath);
        Assert.Throws<ArgumentException>(() => service.BindEdenCatalogProfile(player.Id, id, "Eden"));
        Assert.Throws<ArgumentException>(() => service.UnbindEdenCatalogProfile(player.Id, id));
        Assert.Equal(before, File.ReadAllText(service.ProfilesPath));
    }

    [Fact]
    public void RefuseReplacingExistingEdenBinding()
    {
        var service = Service;
        var player = service.CreateProfile("Player");
        service.BindEdenCatalogProfile(player.Id, Native, "First");
        var before = File.ReadAllText(service.ProfilesPath);
        Assert.Throws<InvalidOperationException>(() => service.BindEdenCatalogProfile(player.Id, Other, "Other"));
        Assert.Equal(before, File.ReadAllText(service.ProfilesPath));
    }

    [Fact]
    public void RefuseNativeIdAlreadyOwnedByOtherPlayer()
    {
        var service = Service;
        var first = service.CreateProfile("First");
        var second = service.CreateProfile("Second");
        service.BindEdenCatalogProfile(first.Id, Native, "Native");
        var before = File.ReadAllText(service.ProfilesPath);
        Assert.Throws<InvalidOperationException>(() => service.BindEdenCatalogProfile(second.Id, Native.ToLowerInvariant(), "Other"));
        Assert.Equal(before, File.ReadAllText(service.ProfilesPath));
    }

    [Fact]
    public void RefuseCreatingConflictingFolderAlias()
    {
        var service = Service;
        service.CreateProfile("First");
        var second = service.CreateProfile("Second");
        var before = File.ReadAllText(service.ProfilesPath);
        Assert.Throws<InvalidOperationException>(() => service.BindEdenCatalogProfile(second.Id, Native, "first"));
        Assert.Equal(before, File.ReadAllText(service.ProfilesPath));
    }

    [Fact]
    public void StaleUnlinkDoesNotRemoveDifferentNativeIdentity()
    {
        var service = Service;
        var player = service.CreateProfile("Player");
        service.BindEdenCatalogProfile(player.Id, Other, "Native");
        var before = File.ReadAllText(service.ProfilesPath);
        Assert.Throws<InvalidOperationException>(() => service.UnbindEdenCatalogProfile(player.Id, Native));
        Assert.Equal(before, File.ReadAllText(service.ProfilesPath));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("{}")]
    [InlineData("{\"SchemaVersion\":2,\"Profiles\":[]}")]
    [InlineData("{\"SchemaVersion\":1,\"Profiles\":[{\"Id\":\"\",\"DisplayName\":\"Name\"}]}")]
    public void InvalidDocumentIsNeverOverwritten(string json)
    {
        var service = Service;
        File.WriteAllText(service.ProfilesPath, json);
        Assert.ThrowsAny<Exception>(() => service.BindEdenCatalogProfile("player", Native, "Native"));
        Assert.ThrowsAny<Exception>(() => service.UnbindEdenCatalogProfile("player", Native));
        Assert.Equal(json, File.ReadAllText(service.ProfilesPath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
