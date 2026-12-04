using System.Text;
using SwitchSaveAssistant.Core.Profiles;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuSaveReaderTests
{
    [Fact]
    public void NxEmuLinksPersistByUuidAndRejectDevice()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new PlayerProfileLinkService(Path.Combine(root.FullName, "profiles.json"));
            var player = service.CreateProfile("Player");
            var binding = new PlayerProfileBinding
            {
                Platform = "NxEmu", NativeId = "0123456789ABCDEF0123456789ABCDEF",
                DisplayName = "Local", IdentityKind = ProfileIdentityKind.StableId
            };
            service.Bind(player.Id, binding);
            var resolver = new PlayerProfileResolver(service.Load());
            Assert.Equal(player.Id, resolver.ResolveProviderNativeId("NxEmu", binding.NativeId).LogicalPlayerId);
            Assert.Null(resolver.ResolveProviderNativeId("Eden", binding.NativeId).LogicalPlayerId);
            Assert.Throws<ArgumentException>(() => service.Bind(player.Id, binding with { NativeId = new string('0', 32) }));
            service.Unbind(player.Id, "NxEmu");
            Assert.Empty(Assert.Single(service.Load().Profiles).Bindings);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RecognizesBothUuidOrdersAndDeviceSlot()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nand = Path.Combine(root.FullName, "nand");
            var accounts = Directory.CreateDirectory(Path.Combine(nand, "system", "save", "8000000000000010", "su", "avators"));
            var raw = new byte[0x650];
            var uuid = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
            uuid.CopyTo(raw, 0x10);
            Encoding.UTF8.GetBytes("Player").CopyTo(raw, 0x38);
            File.WriteAllBytes(Path.Combine(accounts.FullName, "profiles.dat"), raw);

            var saves = Path.Combine(nand, "user", "save");
            const string title = "0100000000000123";
            foreach (var path in new[] {
                Path.Combine("0000000000000000", Convert.ToHexString(uuid.Reverse().ToArray()), title),
                Path.Combine("account", Convert.ToHexString(uuid), title, "0"),
                Path.Combine("device", title, "0") })
            {
                var slot = Directory.CreateDirectory(Path.Combine(saves, path));
                File.WriteAllText(Path.Combine(slot.FullName, "progress"), "test");
            }

            var entries = new NxEmuSaveReader().Read(root.FullName);
            Assert.All(entries.Where(e => e.Profile == "Player"),
                e => Assert.Equal(Convert.ToHexString(uuid), e.NativeId));
            Assert.Null(Assert.Single(entries, e => e.Layout == "device").NativeId);
            Assert.Equal(3, entries.Count);
            Assert.Equal(2, entries.Count(e => e.Profile == "Player"));
            Assert.Single(entries, e => e.Profile == "Dispositivo");
            Assert.All(entries, e => Assert.Equal(1, e.FileCount));
        }
        finally
        {
            root.Delete(true);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusesIncompleteRecognizedLayout(bool categoryIsFile)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var saves = Directory.CreateDirectory(Path.Combine(root.FullName, "nand", "user", "save"));
            if (categoryIsFile)
                File.WriteAllText(Path.Combine(saves.FullName, "account"), "not a directory");
            else
                Directory.CreateDirectory(Path.Combine(saves.FullName, "account", new string('1', 32), "0100000000000123"));
            Assert.ThrowsAny<IOException>(() => new NxEmuSaveReader().Read(root.FullName));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AllowsEmptySaveRootWithNoOptionalLayouts()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "nand", "user", "save"));
            Assert.Empty(new NxEmuSaveReader().Read(root.FullName));
        }
        finally { root.Delete(true); }
    }
}
