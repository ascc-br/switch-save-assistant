using Microsoft.Win32;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;
using SwitchSaveAssistant.Core.Settings;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SwitchSaveAssistant.App;

public partial class NxEmuCatalogWindow : Window
{
    private const string Platform = "NxEmu";
    private readonly AssistantSettingsService _settings = new();
    private readonly PlayerProfileLinkService _links = new();
    private readonly NxEmuFolderMappingStore _mappings = new();
    private readonly NxEmuGameIdentificationService _identification = new();
    private readonly NxEmuFolderComparisonService _comparer = new();
    private string? _selection;
    private string? _folderRoot;
    private bool _busy;

    private sealed record Row(NxEmuSaveEntry Entry, string Game, string NativeProfile, string? Player, string? PlayerId);
    private sealed record GameRow(NxEmuFolderGameCandidate Candidate, string Game, string Category,
        string TitleId, string State, string Aliases, string? ManualTitleId, string Evidence);
    private sealed record ComparisonRow(NxEmuFolderComparison Comparison, string Game, string TitleId,
        string Player, string NativeProfiles, string FolderAliases, string State, int? Changes, string Evidence);

    private readonly string? _initialRoot;

    public NxEmuCatalogWindow() : this(null) { }

    public NxEmuCatalogWindow(string? initialRoot)
    {
        _initialRoot = initialRoot;
        InitializeComponent();
    }

    private static string T(string key) => LocalizationService.Get(key);
    private static string F(string key, params object[] args) => LocalizationService.Format(key, args);

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var settings = _settings.Load();
        _selection = _initialRoot ?? (string.IsNullOrWhiteSpace(settings.NxEmuRootPath) ? null : settings.NxEmuRootPath);
        _folderRoot = string.IsNullOrWhiteSpace(settings.FolderPath) ? null : settings.FolderPath;
        await ReloadAsync();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_busy) e.Cancel = true;
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = T("Nx_Prompt") };
        if (_selection is not null && Directory.Exists(_selection))
            dialog.InitialDirectory = _selection;
        if (dialog.ShowDialog(this) != true) return;
        _selection = dialog.FolderName;
        await ReloadAsync(rememberNxRoot: true);
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = T("Nx_FolderPrompt") };
        if (dialog.ShowDialog(this) != true) return;
        // The selection is local to this window; do not change the shared Folder setting.
        _folderRoot = dialog.FolderName;
        await ReloadAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();
    private Task ReloadAsync(bool rememberNxRoot = false) => RunAsync(() => Task.CompletedTask, rememberNxRoot);

    private async Task RunAsync(Func<Task> operation, bool rememberNxRoot = false)
    {
        if (_busy) return;
        _busy = true;
        ContentPanel.IsEnabled = false;
        Status.Text = T("Common_Verifying");
        Comparisons.ItemsSource = null;
        Details.Clear();
        GameEvidence.Clear();
        Warnings.Text = string.Empty;
        string? operationError = null;
        try
        {
            try { await operation(); }
            catch (Exception ex) { operationError = ex.Message; }
            await LoadCatalogAsync(rememberNxRoot);
            if (operationError is not null)
                Warnings.Text = string.Join(Environment.NewLine, new[] { F("Nx_OperationError", operationError), Warnings.Text }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        catch (Exception ex)
        {
            Catalog.ItemsSource = null;
            Games.ItemsSource = null;
            Comparisons.ItemsSource = null;
            Players.ItemsSource = null;
            TitleIds.ItemsSource = null;
            Status.Text = T("Common_Error");
            Warnings.Text = F("Nx_OperationError", ex.Message);
        }
        finally
        {
            _busy = false;
            ContentPanel.IsEnabled = true;
            UpdateButtons();
        }
    }

    private async Task LoadCatalogAsync(bool rememberNxRoot)
    {
        var selectedSave = (Catalog.SelectedItem as Row)?.Entry.SavePath;
        var selectedPlayer = (Players.SelectedItem as LogicalPlayerProfile)?.Id;
        var selectedGame = (Games.SelectedItem as GameRow)?.Candidate.GamePath;
        Catalog.ItemsSource = null;
        Games.ItemsSource = null;
        Players.ItemsSource = null;
        TitleIds.ItemsSource = null;
        TitleIds.Text = string.Empty;
        RootPath.Text = _selection ?? T("Nx_NotSelected");
        FolderPath.Text = _folderRoot ?? T("Nx_NotSelected");
        var issues = new List<string>();
        IReadOnlyList<NxEmuSaveEntry>? entries = null;
        NxEmuFolderCatalog? folder = null;
        NxEmuGameIdentificationResult? identification = null;

        if (_selection is string selection)
        {
            try
            {
                var nxRoot = Path.GetFullPath(ResolveNxRoot(selection));
                RootPath.Text = nxRoot;
                entries = await Task.Run(() => new NxEmuSaveReader().Read(nxRoot));
                _selection = nxRoot;
                if (rememberNxRoot)
                {
                    try
                    {
                        _settings.Update(current => current with { NxEmuRootPath = nxRoot }, requireValidExisting: true);
                    }
                    catch (Exception ex) { issues.Add(F("Nx_SaveRootError", ex.Message)); }
                }
            }
            catch (Exception ex) { issues.Add(F("Nx_ReadError", Platform, ex.Message)); }
        }

        if (_folderRoot is not null || _selection is not null)
        {
            try
            {
                if (_selection is not null && _folderRoot is not null && Overlaps(_selection, _folderRoot))
                    throw new InvalidDataException(T("Nx_Overlap"));
                var settings = _settings.Load();
                var standardEden = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "eden");
                var protectedRoots = new[] { settings.FolderPath, settings.NxEmuRootPath }
                    .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
                identification = await Task.Run(() => _identification.Read(_folderRoot, _selection,
                    settings.EdenRootPath, standardEden, protectedRoots));
                folder = identification.Folder;
                issues.Add(F("Nx_IdentitySummary", identification.Identity.Games.Count(g => g.State == FolderGameIdentityState.Automatic),
                    identification.Identity.Games.Count(g => g.State == FolderGameIdentityState.ManualConfirmed),
                    identification.Identity.Games.Count(g => g.State is FolderGameIdentityState.Ambiguous or FolderGameIdentityState.ManualConflict)));
            }
            catch (Exception ex) { issues.Add(F("Nx_IdentityError", ex.Message)); }
        }

        string GameName(string id) => identification?.GameName(id) ?? T("Nx_Unidentified");
        string DescribeEvidence(IEnumerable<GameIdentityEvidence> evidence) => string.Join(Environment.NewLine,
            evidence.Select(e => $"{e.TitleId} | {e.Name} | {T("Nx_Evidence" + e.Kind)} | {e.Source}"));
        PlayerProfileLinksDocument? profiles = null;
        try { profiles = _links.Load(); }
        catch (Exception ex) { issues.Add(F("Nx_ReadError", T("Profiles_Title"), ex.Message)); }

        if (entries is not null)
        {
            var resolver = profiles is null ? null : new PlayerProfileResolver(profiles);
            Players.ItemsSource = profiles?.Profiles;
            Players.SelectedItem = profiles?.Profiles.FirstOrDefault(p => p.Id == selectedPlayer);
            var rows = entries.Select(entry =>
            {
                var link = entry.NativeId is string id ? resolver?.ResolveProviderNativeId(Platform, id) : null;
                return new Row(entry, GameName(entry.TitleId), ProfileName(entry),
                    link?.Kind == ProfileAliasResolutionKind.Ambiguous ? T("Nx_StateAmbiguous") : link?.LogicalPlayerName, link?.LogicalPlayerId);
            }).ToArray();
            Catalog.ItemsSource = rows;
            Catalog.SelectedItem = rows.FirstOrDefault(r => r.Entry.SavePath == selectedSave);
        }
        TitleIds.ItemsSource = (entries?.Select(e => e.TitleId) ?? [])
            .Concat(identification?.Evidence.Select(e => e.TitleId) ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
        if (folder is not null && identification is not null)
        {
            var resolutions = identification.Identity.Games.ToDictionary(g => g.GameName, StringComparer.OrdinalIgnoreCase);
            var manual = identification.ManualMappings.ToDictionary(m => m.GameName, m => m.TitleId, StringComparer.OrdinalIgnoreCase);
            var games = folder.Games.Select(g =>
            {
                var resolution = resolutions[g.GameName];
                var sources = DescribeEvidence(resolution.Evidence);
                return new GameRow(g, g.GameName,
                    T(g.Category == "Installed games" ? "Nx_Installed" : "Nx_Uninstalled"),
                    resolution.TitleId ?? string.Empty, T("Nx_Identity" + resolution.State),
                    string.Join(", ", g.ProfilePaths.Select(p => Path.GetFileName(p))),
                    manual.GetValueOrDefault(g.GameName), sources);
            }).ToArray();
            Games.ItemsSource = games;
            Games.SelectedItem = games.FirstOrDefault(g => g.Candidate.GamePath == selectedGame);
            if (folder.HasUnidentifiedGames)
                issues.Add(F("Nx_PendingGames", folder.Games.Count(g => g.TitleId is null)));
        }
        if (entries is not null && folder is not null && profiles is not null)
        {
            try
            {
                var comparisons = await Task.Run(() => _comparer.Compare(entries, folder.IdentifiedSaves, profiles));
                Comparisons.ItemsSource = comparisons.Select(c => new ComparisonRow(c, GameName(c.TitleId), c.TitleId,
                    c.LogicalPlayerName ?? (IsDevice(c) ? T("Profiles_StatusDevice") : "—"),
                    string.Join(", ", c.NxEmuEntries.Select(ProfileName)), string.Join(", ", c.FolderEntries.Select(e => e.Alias)),
                    T(c.State == NxEmuFolderState.NxEmuOnly && folder.HasUnidentifiedGames ? "Nx_StateProvisional" : "Nx_State" + c.State),
                    c.ChangeCount, DescribeEvidence(identification?.Evidence.Where(e =>
                        string.Equals(e.TitleId, c.TitleId, StringComparison.OrdinalIgnoreCase)) ?? []))).ToArray();
                if (entries.Any(e => e.FileCount == 0))
                    issues.Add(T("Nx_EmptyWarning"));
                Status.Text = F("Nx_CompareCount", comparisons.Count, entries.Count, folder.IdentifiedSaves.Count);
            }
            catch (Exception ex)
            {
                Comparisons.ItemsSource = null;
                issues.Add(F("Nx_ReadError", T("Nx_CompareTab"), ex.Message));
                Status.Text = T("Common_Error");
            }
        }
        else
        {
            Status.Text = (_selection is not null && entries is null) || (_folderRoot is not null && folder is null) || profiles is null || ((_folderRoot is not null || _selection is not null) && identification is null)
                ? T("Common_Error") : T("Nx_ChooseBoth");
        }
        Warnings.Text = string.Join(Environment.NewLine, issues);
    }

    private static string ResolveNxRoot(string selection)
    {
        try { _ = File.GetAttributes(Path.Combine(selection, "nand")); return selection; }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        var portableUser = Path.Combine(selection, "user");
        return Directory.Exists(portableUser) ? portableUser : selection;
    }

    private static bool Overlaps(string first, string second)
    {
        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        static string Prefix(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        var a = Normalize(first);
        var b = Normalize(second);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
            Prefix(a).StartsWith(Prefix(b), StringComparison.OrdinalIgnoreCase) ||
            Prefix(b).StartsWith(Prefix(a), StringComparison.OrdinalIgnoreCase);
    }

    private static string ProfileName(NxEmuSaveEntry entry) => entry.NativeId is null && entry.Layout is "device" or "Legado"
        ? T("Profiles_StatusDevice") : entry.Profile == "Perfil sem nome" ? T("Profiles_Unregistered") : entry.Profile;

    private static bool IsDevice(NxEmuFolderComparison row) =>
        row.NxEmuEntries.Any(e => e.NativeId is null && e.Layout is "device" or "Legado") ||
        row.FolderEntries.Any(e => string.Equals(e.Alias, "Device", StringComparison.OrdinalIgnoreCase));

    private void ComparisonChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || Comparisons.SelectedItem is not ComparisonRow row)
        {
            if (Details is not null) Details.Clear();
            return;
        }
        Details.Text = string.Join(Environment.NewLine,
            new[] { row.Comparison.ErrorDetail }.Where(s => !string.IsNullOrWhiteSpace(s))
                .Concat(row.Comparison.NxEmuEntries.Select(n => "NxEmu: " + n.SavePath))
                .Concat(row.Comparison.FolderEntries.Select(f => "Folder: " + f.SavePath))
                .Append(row.Evidence));
    }

    private void GameChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var game = Games.SelectedItem as GameRow;
        SelectedGame.Text = game?.Candidate.GamePath ?? T("Nx_SelectGame");
        TitleIds.Text = game?.ManualTitleId ?? game?.TitleId ?? string.Empty;
        GameEvidence.Text = game?.Evidence ?? string.Empty;
        UpdateButtons();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) UpdateButtons();
    }

    private void UpdateButtons()
    {
        var row = Catalog.SelectedItem as Row;
        var player = Players.SelectedItem as LogicalPlayerProfile;
        LinkButton.IsEnabled = !_busy && row?.Entry.NativeId != null && row.PlayerId == null && row.Player == null && player != null &&
            !player.Bindings.Any(b => string.Equals(b.Platform, Platform, StringComparison.OrdinalIgnoreCase));
        UnlinkButton.IsEnabled = !_busy && row?.PlayerId != null;
        var game = Games.SelectedItem as GameRow;
        MapButton.IsEnabled = !_busy && game is not null;
        RemoveMapButton.IsEnabled = !_busy && game?.ManualTitleId is not null;
    }

    private async void Map_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Games.SelectedItem is not GameRow row || _folderRoot is not string root) return;
        var title = TitleIds.Text.Trim().ToUpperInvariant();
        if (title.Length != 16 || !title.All(Uri.IsHexDigit))
        {
            MessageBox.Show(this, T("Nx_InvalidTitle"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (title == row.ManualTitleId) return;
        if (MessageBox.Show(this, F("Nx_ConfirmMap", row.Game, row.ManualTitleId ?? "—", title), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(() => Task.Run(() => ChangeMapping(root, row.Candidate, row.ManualTitleId, title)));
    }

    private async void RemoveMap_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Games.SelectedItem is not GameRow row || _folderRoot is not string root || row.ManualTitleId is null) return;
        if (MessageBox.Show(this, F("Nx_ConfirmRemove", row.Game, row.ManualTitleId), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(() => Task.Run(() => ChangeMapping(root, row.Candidate, row.ManualTitleId, null)));
    }

    private void ChangeMapping(string root, NxEmuFolderGameCandidate game, string? expectedManualTitle, string? title)
    {
        var current = _mappings.Load(root);
        var existing = current.FirstOrDefault(m => string.Equals(m.GameName, game.GameName, StringComparison.OrdinalIgnoreCase));
        if (!string.Equals(existing?.TitleId, expectedManualTitle, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("Nx_MappingChanged"));
        if (title is not null && current.Any(m => !string.Equals(m.GameName, game.GameName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.TitleId, title, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(T("Nx_DuplicateTitle"));
        var updated = current.Where(m => !string.Equals(m.GameName, game.GameName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (title is not null) updated.Add(new(game.GameName, title));
        _mappings.Save(root, updated);
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Catalog.SelectedItem is not Row row || row.Entry.NativeId is not string id ||
            Players.SelectedItem is not LogicalPlayerProfile player) return;
        await RunAsync(() => Task.Run(() => _links.Bind(player.Id, new PlayerProfileBinding
        {
            Platform = Platform, NativeId = id, DisplayName = row.Entry.Profile,
            IdentityKind = ProfileIdentityKind.StableId
        })));
    }

    private async void Unlink_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Catalog.SelectedItem is not Row row || row.PlayerId is not string playerId) return;
        if (MessageBox.Show(this, F("Nx_ConfirmUnlink", row.NativeProfile, row.Player ?? "—"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(() => Task.Run(() => _links.Unbind(playerId, Platform)));
    }
}
