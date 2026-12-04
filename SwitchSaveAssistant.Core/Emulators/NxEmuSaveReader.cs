namespace SwitchSaveAssistant.Core.Emulators;

public sealed record NxEmuSaveEntry(string TitleId, string Profile, string Layout, int FileCount)
{
    public string? NativeId { get; init; }
    public string SavePath { get; init; } = string.Empty;
}

public sealed class NxEmuSaveReader
{
    public IReadOnlyList<NxEmuSaveEntry> Read(string dataRoot)
    {
        var nand = Path.Combine(Path.GetFullPath(dataRoot), "nand");
        var saves = Path.Combine(nand, "user", "save");
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(saves));

        var names = new EdenMetadataService().ReadProfileNames(nand, includeReversedIds: false);
        var result = new List<NxEmuSaveEntry>();
        var legacyRoot = Path.Combine(saves, "0000000000000000");
        foreach (var profile in HexDirectories(legacyRoot, 32))
        {
            var bytes = Convert.FromHexString(Path.GetFileName(profile));
            Array.Reverse(bytes);
            var id = Convert.ToHexString(bytes);
            var name = bytes.All(b => b == 0) ? "Dispositivo" : names.GetValueOrDefault(id, "Perfil sem nome");
            AddTitles(profile, name, id, "Legado", false);
        }

        foreach (var profile in HexDirectories(Path.Combine(saves, "account"), 32))
            AddTitles(profile, names.GetValueOrDefault(Path.GetFileName(profile), "Perfil sem nome"), Path.GetFileName(profile).ToUpperInvariant(), "account", true);

        AddTitles(Path.Combine(saves, "device"), "Dispositivo", null, "device", true);
        return result;

        void AddTitles(string parent, string profile, string? nativeId, string layout, bool slotZero)
        {
            foreach (var title in HexDirectories(parent, 16))
            {
                var payload = slotZero ? Path.Combine(title, "0") : title;
                NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(payload));
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false
                };
                var count = Directory.EnumerateFiles(payload, "*", options).Count();
                result.Add(new(Path.GetFileName(title).ToUpperInvariant(), profile, layout, count)
                {
                    NativeId = nativeId == "00000000000000000000000000000000" ? null : nativeId,
                    SavePath = payload
                });
            }
        }
    }

    private static IEnumerable<string> HexDirectories(string parent, int length)
    {
        if (!OptionalDirectoryExists(parent)) yield break;
        foreach (var path in Directory.EnumerateFileSystemEntries(parent, "*", new EnumerationOptions
                     { AttributesToSkip = 0, IgnoreInaccessible = false }).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (name.Length == length && name.All(Uri.IsHexDigit))
            {
                NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(path));
                yield return path;
            }
        }
    }

    private static bool OptionalDirectoryExists(string path)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        NxEmuFolderCatalogService.RequireSafeDirectory(new DirectoryInfo(path));
        return true;
    }
}
