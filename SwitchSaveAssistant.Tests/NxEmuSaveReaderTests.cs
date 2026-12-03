using System.Text;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuSaveReaderTests
{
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
}
