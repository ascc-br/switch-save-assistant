using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.Tests;

public sealed class RomConvertoMetadataReaderTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void DiscoversOnlySupportedFiles(bool recursive, int expected)
    {
        var root = Directory.CreateTempSubdirectory("SsaScan-");
        try
        {
            var sub = root.CreateSubdirectory("child");
            File.WriteAllBytes(Path.Combine(root.FullName, "test.NSP"), []);
            File.WriteAllBytes(Path.Combine(root.FullName, "ignore.txt"), []);
            File.WriteAllBytes(Path.Combine(sub.FullName, "test.xci"), []);
            Assert.Equal(expected, RomConvertoMetadataReader.DiscoverInputs(root.FullName, recursive, [], CancellationToken.None).Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void AllowsMoreThanFormer64FileLimit()
    {
        var root = Directory.CreateTempSubdirectory("SsaScan-");
        try
        {
            for (int i = 0; i < 65; i++) File.WriteAllBytes(Path.Combine(root.FullName, $"test-{i}.nsp"), []);
            Assert.Equal(65, RomConvertoMetadataReader.DiscoverInputs(root.FullName, false, [], CancellationToken.None).Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RejectsLibraryContainingProtectedRoot()
    {
        var root = Directory.CreateTempSubdirectory("SsaScan-");
        try
        {
            var save = root.CreateSubdirectory("save");
            Assert.Throws<InvalidDataException>(() => RomConvertoMetadataReader.DiscoverInputs(root.FullName, true, [save.FullName], CancellationToken.None));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void FolderScanHonorsCancellation()
    {
        var root = Directory.CreateTempSubdirectory("SsaScan-");
        try
        {
            Assert.ThrowsAny<OperationCanceledException>(() => RomConvertoMetadataReader.DiscoverInputs(root.FullName, true, [], new CancellationToken(true)));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void LocalExportPreviewDoesNotCreateMapping(bool conflict, bool unrelated, bool expected)
    {
        const string id = "0100152000022000";
        const string name = "Synthetic game";
        var evidence = new List<GameIdentityEvidence> { new(id, name, unrelated ? "Other" : RomConvertoMetadataReader.EvidenceSource, GameIdentityEvidenceKind.Suggestion) };
        if (conflict) evidence.Add(new("0100633007D48000", name, "Other", GameIdentityEvidenceKind.Suggestion));
        var local = new SharedGameIdentityService().Resolve([name], evidence, []);
        var row = Assert.Single(TitleDbRegionalCoverage.Analyze([], local, []));
        Assert.Equal(expected ? id : null, row.LocalExportPreviewTitleId);
        Assert.Empty(local.EffectiveMappings);
    }

    [Fact]
    public void ExplicitAccessPathIsOneArgument()
    {
        var root = Path.GetTempPath();
        var exe = Path.Combine(root, "tool.exe");
        var game = Path.Combine(root, "game.nsp");
        var access = Path.Combine(root, "authorized access.keys");
        var info = RomConvertoMetadataReader.InfoStartInfo(exe, game, access);
        Assert.Equal(new[] { "nx", "info", game, "--json", "--no-update-check", "--keys", access }, info.ArgumentList.ToArray());
    }

    [Fact]
    public void RejectsIncompleteMetadataWithSpecificReason()
    {
        Assert.Throws<RomConvertoIncompleteMetadataException>(() => RomConvertoMetadataReader.ParseOutput("{\"kind\":\"nx\",\"full\":null}"));
    }

    [Fact]
    public void RejectsUnrelatedAccessFile()
    {
        var root = Path.GetTempPath();
        Assert.Throws<InvalidDataException>(() => RomConvertoMetadataReader.InfoStartInfo(Path.Combine(root, "tool.exe"), Path.Combine(root, "game.nsp"), Path.Combine(root, "file.txt")));
    }

    [Fact]
    public void PreferencesSurviveReloadWithoutChangingOtherSettings()
    {
        var root = Directory.CreateTempSubdirectory("RomPrefs-");
        try
        {
            var path = Path.Combine(root.FullName, "settings.json");
            var store = new SwitchSaveAssistant.Core.Settings.AssistantSettingsService(path);
            store.Save(new() { Language = "pt-BR", FolderPath = "existing-folder" });
            store.Update(s => s with { RomConvertoExecutablePath = "tool.exe", RomConvertoGameDirectory = "games", RomConvertoAccessPath = "access.keys", RomConvertoIncludeSubfolders = true }, true);
            var saved = new SwitchSaveAssistant.Core.Settings.AssistantSettingsService(path).Load();
            Assert.Equal("pt-BR", saved.Language);
            Assert.Equal("existing-folder", saved.FolderPath);
            Assert.Equal("tool.exe", saved.RomConvertoExecutablePath);
            Assert.Equal("games", saved.RomConvertoGameDirectory);
            Assert.Equal("access.keys", saved.RomConvertoAccessPath);
            Assert.True(saved.RomConvertoIncludeSubfolders);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(".nsp")]
    [InlineData(".xci")]
    [InlineData(".dnsp")]
    [InlineData(".dxci")]
    public void InspectionUsesOnlyFixedArguments(string extension)
    {
        var folder = Path.GetTempPath();
        var exe = Path.GetFullPath(Path.Combine(folder, "optional tool.exe"));
        var input = Path.GetFullPath(Path.Combine(folder, "Game & Other" + extension));
        var info = RomConvertoMetadataReader.InfoStartInfo(exe, input);
        Assert.Equal(exe, info.FileName);
        Assert.Equal(new[] { "nx", "info", input, "--json", "--no-update-check" }, info.ArgumentList.ToArray());
        Assert.False(info.UseShellExecute);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
        Assert.Empty(info.Arguments);
    }

    [Theory]
    [InlineData("game.zip")]
    [InlineData("game.exe")]
    [InlineData("game.json")]
    public void RejectsUnrelatedFormats(string name)
    {
        var folder = Path.GetTempPath();
        Assert.Throws<InvalidDataException>(() => RomConvertoMetadataReader.InfoStartInfo(
            Path.Combine(folder, "tool.exe"), Path.Combine(folder, name)));
    }

    [Fact]
    public void RejectsRelativePath()
    {
        Assert.Throws<InvalidDataException>(() => RomConvertoMetadataReader.InfoStartInfo("tool.exe", "game.nsp"));
    }

    [Fact]
    public async Task RejectsProtectedRootBeforeStartingExecutable()
    {
        var directory = Path.GetFullPath(Path.GetTempPath());
        await Assert.ThrowsAsync<InvalidDataException>(() => RomConvertoMetadataReader.VerifyVersionAsync(
            Path.Combine(directory, "tool.exe"), [directory], CancellationToken.None));
    }

    [Fact]
    public async Task RejectsMissingToolBeforeStartingExecutable()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "tool.exe");
        await Assert.ThrowsAsync<FileNotFoundException>(() => RomConvertoMetadataReader.VerifyVersionAsync(path, [], CancellationToken.None));
    }

    [Fact]
    public async Task RejectsChangedExecutableBeforeLaunching()
    {
        var root = Directory.CreateTempSubdirectory("RomConvertoReader-");
        try
        {
            var exe = Path.Combine(root.FullName, "tool.exe");
            var game = Path.Combine(root.FullName, "game.nsp");
            File.WriteAllBytes(exe, [1, 2, 3]);
            File.WriteAllBytes(game, [4]);
            await Assert.ThrowsAsync<InvalidDataException>(() => RomConvertoMetadataReader.ReadAsync(
                exe, game, [], new byte[32], CancellationToken.None));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task ReadsBoundedUtf8()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"name\":\"Jogo sintético\"}"));
        Assert.Equal("{\"name\":\"Jogo sintético\"}", await RomConvertoMetadataReader.ReadBoundedTextAsync(stream, 128, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsOversizeOutput()
    {
        using var stream = new MemoryStream(new byte[129]);
        await Assert.ThrowsAsync<InvalidDataException>(() => RomConvertoMetadataReader.ReadBoundedTextAsync(stream, 128, CancellationToken.None));
    }

    [Fact]
    public async Task RejectsInvalidUtf8()
    {
        using var stream = new MemoryStream([0xff]);
        await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(() => RomConvertoMetadataReader.ReadBoundedTextAsync(stream, 128, CancellationToken.None));
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        using var stream = new MemoryStream([1]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RomConvertoMetadataReader.ReadBoundedTextAsync(stream, 128, cancellation.Token));
    }
}
