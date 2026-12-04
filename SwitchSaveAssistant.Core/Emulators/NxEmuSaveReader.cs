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
        if (!Directory.Exists(saves))
            throw new DirectoryNotFoundException("A raiz selecionada não contém nand/user/save.");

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
                if (!Directory.Exists(payload))
                    continue;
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
        if (!Directory.Exists(parent))
            yield break;
        foreach (var path in Directory.EnumerateDirectories(parent).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (name.Length == length && name.All(Uri.IsHexDigit))
                yield return path;
        }
    }
}
