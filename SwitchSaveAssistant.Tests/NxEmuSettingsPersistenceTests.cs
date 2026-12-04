using SwitchSaveAssistant.Core.Settings;

namespace SwitchSaveAssistant.Tests;

public sealed class NxEmuSettingsPersistenceTests
{
    [Fact]
    public void NxEmuRoot_UpdatePersistsAndPreservesOtherSettings()
    {
        var root = Directory.CreateTempSubdirectory("SsaNxEmuSettings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            var service = new AssistantSettingsService(path);
            var original = new AssistantSettings
            {
                FolderPath = @"D:\Folder", EdenRootPath = @"C:\Eden",
                Language = "pt-BR", Theme = "Dark", EdenFilter = "Divergent",
                DefaultEmulator = "Eden", CheckForUpdatesOnStartup = false
            };
            service.Save(original);
            service.Update(s => s with { NxEmuRootPath = @"C:\NxEmu\user" }, requireValidExisting: true);
            var reopened = new AssistantSettingsService(path);
            Assert.Equal(original with { NxEmuRootPath = @"C:\NxEmu\user" }, reopened.Load());
            reopened.Update(s => s with { SwitchFilter = "SwitchOnly" });
            Assert.Equal(@"C:\NxEmu\user", service.Load().NxEmuRootPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NxEmuRoot_LegacyOrMissingSettingsCanBeUpdated()
    {
        var root = Directory.CreateTempSubdirectory("SsaNxEmuSettings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            var service = new AssistantSettingsService(path);
            Assert.Null(service.Load().NxEmuRootPath);
            service.Update(s => s with { NxEmuRootPath = @"C:\NxEmu\user" }, requireValidExisting: true);
            Assert.Equal(@"C:\NxEmu\user", service.Load().NxEmuRootPath);
            File.WriteAllText(path, """{"Language":"pt-BR"}""");
            Assert.Null(service.Load().NxEmuRootPath);
            service.Update(s => s with { NxEmuRootPath = @"C:\NxEmu\user" }, requireValidExisting: true);
            Assert.Equal("pt-BR", service.Load().Language);
            Assert.Equal(@"C:\NxEmu\user", service.Load().NxEmuRootPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NxEmuRoot_InvalidSettingsAreNotOverwritten()
    {
        var root = Directory.CreateTempSubdirectory("SsaNxEmuSettings-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            const string invalid = "{ invalid";
            File.WriteAllText(path, invalid);
            var service = new AssistantSettingsService(path);
            Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
                service.Update(s => s with { NxEmuRootPath = @"C:\NxEmu\user" }, requireValidExisting: true));
            Assert.Equal(invalid, File.ReadAllText(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
