using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;

namespace SwitchSaveAssistant.App;

/// <summary>Per-window offline presentation snapshot. Failure leaves original names and generic artwork.</summary>
internal sealed class GameModulePresentation
{
    private readonly string? _folder;
    private readonly string?[] _activeRoots;
    private readonly string[]? _protectedRoots;
    private readonly GamePresentationPreferences? _preferences;
    private readonly TitleDbSnapshot[] _sources = [];
    private readonly SharedGameIdentityResult _identities = new([]);
    private readonly NxGlLocalMetadata _native = NxGlLocalMetadata.Empty;
    private readonly string[] _edenIcons = [];
    private readonly string[] _edenShortcutRoots = [];
    private readonly Dictionary<string, string?> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BitmapSource?> _icons = new(StringComparer.OrdinalIgnoreCase);

    private GameModulePresentation(string? folder, bool resolveFolder, string?[] activeRoots, NxGlLocalMetadata? native = null)
    {
        _folder = folder;
        _activeRoots = activeRoots;
        GameCatalogWindow.Context context;
        try { context = GameCatalogWindow.ReadContextFor(folder, false, activeRoots); }
        catch (Exception ex) when (Expected(ex)) { return; }
        _protectedRoots = context.ProtectedRoots;
        _edenShortcutRoots = context.EdenShortcutRoots;
        _edenIcons = context.EdenRoots.Select(root => Path.Combine(root, "cache", "game_list")).ToArray();
        try { _native = native ?? NxGlLocalMetadata.Read(context.NxRoot, context.NxExcludedRoots); }
        catch (Exception ex) when (Expected(ex)) { if (resolveFolder) return; }
        try
        {
            _preferences = new GamePresentationPreferences(context.ProtectedRoots);
            _sources = Enum.GetValues<TitleDbRegion>().Select(context.Store.Load).OfType<TitleDbSnapshot>().ToArray();
        }
        catch (Exception ex) when (Expected(ex)) { }
        if (!resolveFolder || folder is null || !Directory.Exists(folder)) return;
        try
        {
            var discovered = new NxEmuFolderCatalogService().Read(folder, []);
            var manual = new NxEmuFolderMappingStore().Load(folder);
            var evidence = new SharedGameCatalogStore(context.ProtectedRoots).Load();
            _identities = new SharedGameIdentityService().Resolve(discovered.Games.Select(g => g.GameName), evidence.Concat(_native.Evidence), manual);
        }
        catch (Exception ex) when (Expected(ex)) { }
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or
        InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException or InvalidOperationException;

    internal static GameModulePresentation Load(string? folder, bool resolveFolder, params string?[] roots) => new(folder, resolveFolder, roots);

    internal static GameModulePresentation LoadNx(string? folder, NxGlLocalMetadata native, string? root) =>
        new(folder, false, [root], native);

    internal static GameModulePresentation Ensure(ref GameModulePresentation? current, string? folder, bool resolveFolder, params string?[] roots)
    {
        if (current is null || !string.Equals(current._folder, folder, StringComparison.OrdinalIgnoreCase) ||
            !current._activeRoots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase))
            current = Load(folder, resolveFolder, roots);
        return current;
    }

    internal string? FolderId(string name, bool present) => ModuleGamePresentationLookup.FolderTitleId(_identities, name, present);

    internal string Name(string original, string? titleId)
    {
        if (!ModuleGamePresentationLookup.ValidTitle(titleId) || _preferences is null) return original;
        if (!_names.TryGetValue(titleId!, out var preferred))
        {
            try { preferred = ModuleGamePresentationLookup.PreferredName(titleId!, _preferences.Load(titleId!), _sources); }
            catch (Exception ex) when (Expected(ex)) { preferred = null; }
            _names[titleId!] = preferred;
        }
        return preferred ?? original;
    }

    internal BitmapSource? Icon(string? titleId, IEnumerable<string> cacheDirectories)
    {
        if (_protectedRoots is null || !ModuleGamePresentationLookup.ValidTitle(titleId)) return null;
        if (_icons.TryGetValue(titleId!, out var image)) return image;
        if (_icons.Count >= 128) return null;
        try { image = SharedGameIconCache.Load(titleId!, cacheDirectories.Concat(_edenIcons), _protectedRoots, _native.Image(titleId!), _edenShortcutRoots); }
        catch (Exception ex) when (Expected(ex)) { image = null; }
        _icons[titleId!] = image;
        return image;
    }

    internal IEnumerable<string>? ProtectedRoots => _protectedRoots;
    internal void ForgetIcon(string titleId) => _icons.Remove(titleId);

    internal static FrameworkElement WithCatalogMenu(FrameworkElement element, Action open)
    {
        var item = new MenuItem { Header = LocalizationService.Get("GameCatalog_Title") };
        item.Click += (_, _) => open();
        var menu = new ContextMenu();
        menu.Items.Add(item);
        element.ContextMenu = menu;
        return element;
    }
}
