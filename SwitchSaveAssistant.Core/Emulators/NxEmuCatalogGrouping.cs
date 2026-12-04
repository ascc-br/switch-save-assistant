namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Presentation-only grouping. Never uses display names as logical identities.</summary>
public static class NxEmuCatalogGrouping
{
    public static string Key(NxEmuFolderComparison row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!string.IsNullOrWhiteSpace(row.LogicalPlayerId)) return "logical:" + row.LogicalPlayerId;
        if ((row.NxEmuEntries.Count + row.FolderEntries.Count) > 0 &&
            row.NxEmuEntries.All(e => e.NativeId is null && e.Layout is "device" or "Legado") &&
            row.FolderEntries.All(e => string.Equals(e.Alias, "Device", StringComparison.OrdinalIgnoreCase)))
            return "device";
        var nativeIds = row.NxEmuEntries.Select(e => e.NativeId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (row.FolderEntries.Count == 0 && nativeIds.Length == 1 && !string.IsNullOrWhiteSpace(nativeIds[0]))
            return "nx:" + nativeIds[0];
        var aliases = row.FolderEntries.Select(e => e.Alias).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (row.NxEmuEntries.Count == 0 && aliases.Length == 1 && !string.IsNullOrWhiteSpace(aliases[0]))
            return "folder:" + aliases[0];
        // Unknown/mixed entries remain separate from ordinary player groups.
        return "unresolved:" + row.TitleId + "|" + string.Join("|", row.NxEmuEntries.Select(e => "nx:" + e.SavePath)
            .Concat(row.FolderEntries.Select(e => "folder:" + e.SavePath)).Order(StringComparer.OrdinalIgnoreCase));
    }
}
