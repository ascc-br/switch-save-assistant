namespace SwitchSaveAssistant.Core.Emulators;

/// <summary>Presentation only. Never derives a save identity from an external name or image.</summary>
public static class ModuleGamePresentationLookup
{
    public static string? FolderTitleId(SharedGameIdentityResult identities, string gameName, bool presentInFolder)
    {
        if (!presentInFolder) return null;
        var matches = identities.Games.Where(g => string.Equals(g.GameName, gameName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || matches[0].State is not (FolderGameIdentityState.Automatic or FolderGameIdentityState.ManualConfirmed)) return null;
        return ValidTitle(matches[0].TitleId) ? matches[0].TitleId : null;
    }

    public static bool ValidTitle(string? titleId) => titleId is not null &&
        TitleDbMetadataProvider.IsTitleId(titleId) && titleId != "0000000000000000";

    public static string? PreferredName(string? titleId, string? preference, IEnumerable<TitleDbSnapshot> sources) =>
        ValidTitle(titleId) ? GamePresentationPreferences.Resolve(titleId!, preference, sources)?.Name : null;
}
