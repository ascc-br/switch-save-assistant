using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Settings;

namespace SwitchSaveAssistant.Tests;

public sealed class EmulatorAvailabilityServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("SsaEmulatorAvailability-").FullName;
    private string AppData => Path.Combine(_root, "roaming");

    private IReadOnlyList<EmulatorAvailability> Detect(AssistantSettings? settings = null) =>
        new EmulatorAvailabilityService().Detect(settings ?? AssistantSettings.Default, AppData);

    private string CreateRoot(string path, bool eden)
    {
        var save = Path.Combine(path, "nand", "user", "save");
        Directory.CreateDirectory(eden ? Path.Combine(save, "0000000000000000") : save);
        return path;
    }

    [Fact]
    public void ExplicitSelectionResolvesPortableRoot()
    {
        var portable = Path.Combine(_root, "portable");
        var user = CreateRoot(Path.Combine(portable, "user"), false);
        Assert.Equal(user, EmulatorAvailabilityService.ValidateSelection("NxEmu", portable, AssistantSettings.Default, AppData, []));
    }

    [Fact]
    public void ExplicitInvalidSelectionDoesNotFallBackToStandard()
    {
        CreateRoot(Path.Combine(AppData, "eden"), true);
        Assert.Throws<InvalidDataException>(() => EmulatorAvailabilityService.ValidateSelection("Eden", Path.Combine(_root, "missing"), AssistantSettings.Default, AppData, []));
    }

    [Fact]
    public void ExplicitSelectionRejectsFolderOverlap()
    {
        var eden = CreateRoot(Path.Combine(_root, "custom"), true);
        Assert.Throws<InvalidDataException>(() => EmulatorAvailabilityService.ValidateSelection("Eden", eden, new() { FolderPath = eden }, AppData, []));
    }

    [Fact]
    public void MissingRootsStillOfferBothModules()
    {
        var results = Detect();
        Assert.Equal(new[] { "Eden", "NxEmu" }, results.Select(r => r.Name));
        Assert.All(results, r => { Assert.Equal(EmulatorRootState.Missing, r.State); Assert.Null(r.Root); });
        Assert.Equal("Eden", EmulatorAvailabilityService.SelectPreferred("Automatic", results).Name);
    }

    [Fact]
    public void StandardEdenIsRecognizedEvenWhenPreviouslySaved()
    {
        var eden = CreateRoot(Path.Combine(AppData, "eden"), true);
        var result = Detect(new() { EdenRootPath = eden })[0];
        Assert.Equal(EmulatorRootState.Standard, result.State);
        Assert.Equal(eden, result.Root);
    }

    [Fact]
    public void StandardNxEmuDoesNotNeedExistingSaves()
    {
        var nx = CreateRoot(Path.Combine(AppData, "nxemu"), false);
        var result = Detect()[1];
        Assert.Equal(EmulatorRootState.Standard, result.State);
        Assert.Equal(nx, result.Root);
    }

    [Fact]
    public void ConfiguredPortableNxEmuTakesPrecedenceOverStandardRoot()
    {
        CreateRoot(Path.Combine(AppData, "nxemu"), false);
        var portable = Path.Combine(_root, "portable-nx");
        var user = CreateRoot(Path.Combine(portable, "user"), false);
        var result = Detect(new() { NxEmuRootPath = portable })[1];
        Assert.Equal(EmulatorRootState.Configured, result.State);
        Assert.Equal(user, result.Root);
    }

    [Fact]
    public void ConfiguredEdenNandRootIsRecognized()
    {
        var eden = CreateRoot(Path.Combine(_root, "custom"), true);
        var nand = Path.Combine(eden, "nand");
        var result = Detect(new() { EdenRootPath = nand })[0];
        Assert.Equal(EmulatorRootState.Configured, result.State);
        Assert.Equal(nand, result.Root);
    }

    [Fact]
    public void ConfiguredEdenSaveSlotResolvesToNand()
    {
        var eden = CreateRoot(Path.Combine(_root, "custom"), true);
        var nand = Path.Combine(eden, "nand");
        var slot = Path.Combine(nand, "user", "save", "0000000000000000");
        Assert.Equal(nand, Detect(new() { EdenRootPath = slot })[0].Root);
    }

    [Fact]
    public void MissingConfiguredRootFallsBackToStandard()
    {
        var eden = CreateRoot(Path.Combine(AppData, "eden"), true);
        var nx = CreateRoot(Path.Combine(AppData, "nxemu"), false);
        var results = Detect(new() { EdenRootPath = Path.Combine(_root, "missing1"), NxEmuRootPath = Path.Combine(_root, "missing2") });
        Assert.All(results, r => Assert.Equal(EmulatorRootState.Standard, r.State));
        Assert.Equal(eden, results[0].Root);
        Assert.Equal(nx, results[1].Root);
    }

    [Fact]
    public void MereDirectoryOrRelativePathIsNotAvailable()
    {
        var empty = Directory.CreateDirectory(Path.Combine(AppData, "nxemu")).FullName;
        var results = Detect(new() { EdenRootPath = "relative", NxEmuRootPath = empty });
        Assert.All(results, r => Assert.False(r.IsAvailable));
    }

    [Fact]
    public void AutomaticAndUnsupportedPreferencesChooseAvailableProvider()
    {
        CreateRoot(Path.Combine(AppData, "nxemu"), false);
        var results = Detect();
        Assert.Equal("NxEmu", EmulatorAvailabilityService.SelectPreferred("Automatic", results).Name);
        Assert.Equal("NxEmu", EmulatorAvailabilityService.SelectPreferred("Citron", results).Name);
        Assert.Equal("NxEmu", EmulatorAvailabilityService.SelectPreferred("Ryujinx", results).Name);
    }

    [Fact]
    public void ExplicitPreferenceRemainsSelectableWhenRootIsMissing()
    {
        CreateRoot(Path.Combine(AppData, "eden"), true);
        var result = EmulatorAvailabilityService.SelectPreferred("NxEmu", Detect());
        Assert.Equal("NxEmu", result.Name);
        Assert.False(result.IsAvailable);
    }

    [Fact]
    public void NxEmuPreferencePersistsWithoutChangingOtherSettings()
    {
        var store = new AssistantSettingsService(Path.Combine(_root, "settings.json"));
        var original = new AssistantSettings { DefaultEmulator = "Eden", FolderPath = "folder", NxEmuRootPath = "nx", EdenRootPath = "eden", Language = "pt-BR", Theme = "Dark" };
        store.Save(original);
        store.Update(s => s with { DefaultEmulator = "NxEmu" }, requireValidExisting: true);
        Assert.Equal(original with { DefaultEmulator = "NxEmu" }, store.Load());
    }

    [Fact]
    public void StrictPreferenceUpdateDoesNotOverwriteBrokenSettings()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "broken");
        var store = new AssistantSettingsService(path);
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => store.Update(s => s with { DefaultEmulator = "NxEmu" }, requireValidExisting: true));
        Assert.Equal("broken", File.ReadAllText(path));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
