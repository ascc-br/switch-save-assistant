using Microsoft.Win32;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;
using SwitchSaveAssistant.Core.Settings;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using System.Globalization;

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
    private GameModulePresentation? _presentation;
    private Window? _editorWindow;
    private IReadOnlyList<ComparisonRow> _comparisonRows = [];
    private IReadOnlyDictionary<string, BitmapSource?> _gameIcons = new Dictionary<string, BitmapSource?>();
    private readonly Dictionary<string, bool> _expandedGroups = new(StringComparer.OrdinalIgnoreCase);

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
        if (App.NxEmuRealSyncEnabled)
            ModeHint.SetResourceReference(TextBlock.TextProperty, "Nx_NormalHint");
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
        ClearComparison();
        if (_editorWindow?.Content is FrameworkElement editor) editor.IsEnabled = false;
        GameEvidence.Clear();
        Warnings.Text = string.Empty;
        WarningPanel.Visibility = Visibility.Collapsed;
        FolderStatus.Text = _folderRoot is null ? T("Nx_NotSelected") : T("Common_Verifying");
        FolderStatus.ToolTip = null;
        NxEmuStatus.Text = _selection is null ? T("Nx_NotSelected") : T("Common_Verifying");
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
            ClearComparison();
            Players.ItemsSource = null;
            TitleIds.ItemsSource = null;
            Status.Text = T("Common_Error");
            FolderStatus.Text = _folderRoot is null ? T("Nx_NotSelected") : T("Common_Error");
            FolderStatus.ToolTip = null;
            NxEmuStatus.Text = _selection is null ? T("Nx_NotSelected") : T("Common_Error");
            Warnings.Text = F("Nx_OperationError", ex.Message);
        }
        finally
        {
            WarningPanel.Visibility = string.IsNullOrWhiteSpace(Warnings.Text) ? Visibility.Collapsed : Visibility.Visible;
            _busy = false;
            ContentPanel.IsEnabled = true;
            if (_editorWindow?.Content is FrameworkElement activeEditor) activeEditor.IsEnabled = true;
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
                NxEmuStatus.Text = F("Nx_RootSaveCount", entries.Count);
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
            catch (Exception ex)
            {
                NxEmuStatus.Text = T("Common_Error");
                issues.Add(F("Nx_ReadError", Platform, ex.Message));
            }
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
                if (folder is not null)
                {
                    var automatic = identification.Identity.Games.Count(g => g.State == FolderGameIdentityState.Automatic);
                    var manualCount = identification.Identity.Games.Count(g => g.State == FolderGameIdentityState.ManualConfirmed);
                    var conflicts = identification.Identity.Games.Count(g => g.State is FolderGameIdentityState.Ambiguous or FolderGameIdentityState.ManualConflict);
                    var pending = folder.Games.Count(g => g.TitleId is null);
                    FolderStatus.Text = F("Nx_FolderSaveCount", folder.IdentifiedSaves.Count);
                    var details = new List<string> { FolderStatus.Text, F("Nx_IdentitySummary", automatic, manualCount, conflicts) };
                    if (pending > 0)
                    {
                        FolderStatus.Text += " · " + F("Nx_PendingShort", pending);
                        details.Add(F("Nx_PendingGames", pending));
                    }
                    if (conflicts > 0)
                        FolderStatus.Text += " · " + F("Nx_ConflictCount", conflicts);
                    FolderStatus.ToolTip = string.Join(Environment.NewLine, details);
                }
                else if (_folderRoot is not null)
                    FolderStatus.Text = T("Common_Error");
            }
            catch (Exception ex)
            {
                if (_folderRoot is not null) FolderStatus.Text = T("Common_Error");
                FolderStatus.ToolTip = null;
                issues.Add(F("Nx_IdentityError", ex.Message));
            }
        }

        var presentation = await Task.Run(() => GameModulePresentation.LoadNx(_folderRoot, identification?.NativeMetadata ?? NxGlLocalMetadata.Empty, _selection));
        _presentation = presentation;
        string GameName(string id) => identification?.GameName(id) ?? T("Nx_Unidentified");
        string DescribeEvidence(IEnumerable<GameIdentityEvidence> evidence) => string.Join(Environment.NewLine,
            evidence.Select(e => $"{e.TitleId} | {e.Name} | {T("Nx_Evidence" + e.Kind)} | {e.Source}"));
        PlayerProfileLinksDocument? profiles = null;
        try { profiles = _links.LoadValidated(); }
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
        }
        if (entries is not null && folder is not null && profiles is not null)
        {
            try
            {
                var comparisons = await Task.Run(() => _comparer.Compare(entries, folder.IdentifiedSaves, profiles));
                var caches = identification?.IconCacheDirectories ?? [];
                _gameIcons = await Task.Run(() => comparisons.Select(c => c.TitleId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(128).ToDictionary(id => id,
                        id => presentation.Icon(id, caches), StringComparer.OrdinalIgnoreCase));
                _comparisonRows = comparisons.Select(c => new ComparisonRow(c, GameName(c.TitleId), c.TitleId,
                    c.LogicalPlayerName ?? (IsDevice(c) ? T("Profiles_StatusDevice") : "—"),
                    string.Join(", ", c.NxEmuEntries.Select(ProfileName)), string.Join(", ", c.FolderEntries.Select(e => e.Alias)),
                    T(c.State == NxEmuFolderState.NxEmuOnly && folder.HasUnidentifiedGames ? "Nx_StateProvisional" : c.State == NxEmuFolderState.Equal ? "Common_SynchronizedSingle" : "Nx_State" + c.State),
                    c.ChangeCount, DescribeEvidence(identification?.Evidence.Where(e =>
                        string.Equals(e.TitleId, c.TitleId, StringComparison.OrdinalIgnoreCase)) ?? []))).ToArray();
                RenderComparison();
                if (entries.Any(e => e.FileCount == 0))
                    issues.Add(T("Nx_EmptyWarning"));
                var summary = string.Join(" · ", _comparisonRows.GroupBy(r => r.State)
                    .Select(group => group.Key + ": " + group.Count()));
                Status.Text = F("Nx_CompareCount", comparisons.Count) +
                    (summary.Length == 0 ? string.Empty : " · " + summary);
            }
            catch (Exception ex)
            {
                ClearComparison();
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

    private Window DialogOwner => _editorWindow ?? this;

    private async void OpenBackups_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_selection is not string nx || _folderRoot is not string folder)
        {
            MessageBox.Show(this, T("Backups_NxSelectRoots"), T("Backups_NxTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            nx = Path.GetFullPath(ResolveNxRoot(nx));
            var backup = new SwitchSaveAssistant.Core.Backups.SafetyBackupCatalogService().NxEmuRoot(nx, folder);
            var center = new SafetyBackupsWindow(nx, folder, backup,
                (historical, ct) => ResolveRestorePair(nx, folder, historical, ct)) { Owner = this };
            center.ShowDialog();
            if (center.NxRestoreAttempted) await ReloadAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, T("Backups_NxTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // Re-read the actual catalog and player links, not the journal's identity alone.
    private NxEmuFolderSyncPlan ResolveRestorePair(string nxRoot, string folderRoot,
        NxEmuFolderSyncPlan historical, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var settings = _settings.Load();
        var standardEden = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "eden");
        var protectedRoots = new[] { settings.FolderPath, settings.NxEmuRootPath }
            .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        var identified = _identification.Read(folderRoot, nxRoot, settings.EdenRootPath, standardEden,
            protectedRoots, persistEvidence: false).Folder ?? throw new InvalidDataException("Folder identity unavailable.");
        var entries = new NxEmuSaveReader().Read(nxRoot);
        var profiles = _links.LoadValidated();
        var fromNx = historical.Direction == NxEmuFolderSyncDirection.NxEmuToFolder;
        var nxPath = fromNx ? historical.SourcePath : historical.DestinationPath;
        var folderPath = fromNx ? historical.DestinationPath : historical.SourcePath;
        var pair = _comparer.Compare(entries.Where(e => string.Equals(e.TitleId, historical.TitleId, StringComparison.OrdinalIgnoreCase)),
            identified.IdentifiedSaves.Where(e => string.Equals(e.TitleId, historical.TitleId, StringComparison.OrdinalIgnoreCase)), profiles)
            .SingleOrDefault(c => NxEmuRealSync.CanExecute(c) &&
                string.Equals(c.LogicalPlayerId, historical.LogicalPlayerId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.NxEmuEntries[0].SavePath, nxPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.FolderEntries[0].SavePath, folderPath, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Original game/player pair is no longer unambiguous.");
        return new NxEmuFolderSyncPlanner().Build(pair, pair, nxRoot, folderRoot, historical.Direction, token);
    }

    private async void OpenGameCatalog_Click(object sender, RoutedEventArgs e) => await OpenGameCatalogAsync(null);

    private async Task OpenGameCatalogAsync(string? search)
    {
        if (_busy || _editorWindow is not null) return;
        try
        {
            new GameCatalogWindow(_folderRoot, search, [_selection], null, _selection) { Owner = this }.ShowDialog();
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenMapping_Click(object sender, RoutedEventArgs e) => OpenEditor(MappingPanel, "Nx_MappingTab");
    private void OpenProfiles_Click(object sender, RoutedEventArgs e) => OpenEditor(ProfilesPanel, "Nx_ProfilesTab");

    private void OpenEditor(FrameworkElement panel, string titleKey)
    {
        if (_busy || _editorWindow is not null) return;
        var dialog = new Window
        {
            Owner = this, Title = T(titleKey), Width = 1040, Height = 580,
            MinWidth = 760, MinHeight = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        dialog.Closing += Window_Closing;
        EditorHost.Children.Remove(panel);
        _editorWindow = dialog;
        var host = new DockPanel();
        var feedback = new TextBlock { Margin = new Thickness(12, 8, 12, 0), TextWrapping = TextWrapping.Wrap };
        feedback.SetBinding(TextBlock.TextProperty, new Binding(nameof(TextBlock.Text)) { Source = Warnings });
        var feedbackScroll = new ScrollViewer { MaxHeight = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = feedback };
        DockPanel.SetDock(feedbackScroll, Dock.Top);
        if (ReferenceEquals(panel, MappingPanel))
        {
            var identityDetails = new TextBlock { Margin = new Thickness(12, 8, 12, 0), TextWrapping = TextWrapping.Wrap };
            identityDetails.SetBinding(TextBlock.TextProperty, new Binding(nameof(FrameworkElement.ToolTip)) { Source = FolderStatus });
            DockPanel.SetDock(identityDetails, Dock.Top);
            host.Children.Add(identityDetails);
        }
        host.Children.Add(feedbackScroll);
        try
        {
            host.Children.Add(panel);
            dialog.Content = host;
            dialog.ShowDialog();
        }
        finally
        {
            dialog.Content = null;
            host.Children.Remove(panel);
            EditorHost.Children.Add(panel);
            _editorWindow = null;
        }
    }

    private async void OpenCentralProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _editorWindow is null) return;
        try
        {
            _ = _links.LoadValidated();
            new PlayerProfilesWindow { Owner = DialogOwner }.ShowDialog();
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(DialogOwner, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ClearComparison()
    {
        _comparisonRows = [];
        _gameIcons = new Dictionary<string, BitmapSource?>();
        ComparisonCards.Children.Clear();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_busy) RenderComparison();
    }

    private void RenderComparison()
    {
        ComparisonCards.Children.Clear();
        var filter = (CatalogFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "All";
        var rows = _comparisonRows.Where(row => filter == "All" || row.Comparison.State.ToString() == filter);
        foreach (var group in rows.GroupBy(row => NxEmuCatalogGrouping.Key(row.Comparison), StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key == "device" ? 0 : 1).ThenBy(g => GroupName(g.First()), StringComparer.CurrentCultureIgnoreCase))
        {
            var panel = new StackPanel();
            foreach (var row in group.OrderBy(r => r.Game, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.TitleId))
                panel.Children.Add(CreateCard(row));
            var expander = new Expander
            {
                Header = GroupName(group.First()) + "  (" + group.Count() + ")", Content = panel,
                Margin = new Thickness(0, 0, 0, 6),
                IsExpanded = _expandedGroups.GetValueOrDefault(group.Key, true)
            };
            var key = group.Key;
            expander.Expanded += (_, _) => _expandedGroups[key] = true;
            expander.Collapsed += (_, _) => _expandedGroups[key] = false;
            ComparisonCards.Children.Add(expander);
        }
    }

    private static string GroupName(ComparisonRow row)
    {
        var key = NxEmuCatalogGrouping.Key(row.Comparison);
        if (key == "device") return T("Common_DeviceShared");
        if (row.Comparison.LogicalPlayerId is not null) return row.Player;
        if (key.StartsWith("nx:", StringComparison.Ordinal))
            return "NxEmu: " + row.NativeProfiles + " · " + key[3..];
        if (key.StartsWith("folder:", StringComparison.Ordinal)) return "Folder: " + row.FolderAliases;
        return row.State + " · " + row.TitleId;
    }

    private FrameworkElement CreateCard(ComparisonRow row)
    {
        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(12, 3, 2, 3) };
        card.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var bitmap = _gameIcons.GetValueOrDefault(row.TitleId);
        var icon = _presentation?.ProtectedRoots is { } roots
            ? SharedGameIconCache.CreateEditable(bitmap, row.TitleId, row.Game, this, image =>
            {
                var updated = new Dictionary<string, BitmapSource?>(_gameIcons, StringComparer.OrdinalIgnoreCase) { [row.TitleId] = image };
                _gameIcons = updated;
                RenderComparison();
            }, roots)
            : SharedGameIconCache.Create(bitmap);
        grid.Children.Add(GameModulePresentation.WithCatalogMenu(icon, () => _ = OpenGameCatalogAsync(row.TitleId)));
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        labels.Children.Add(new TextBlock { Text = _presentation?.Name(row.Game, row.TitleId) ?? row.Game, ToolTip = row.Game, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var id = new TextBlock { Text = row.TitleId, FontSize = 12 };
        id.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        labels.Children.Add(id);
        labels.Children.Add(CreateSides(row));
        Grid.SetColumn(labels, 1); grid.Children.Add(labels);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var (glyph, foreground, background) = row.Comparison.State switch
        {
            NxEmuFolderState.Equal => ("✓ ", "SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            NxEmuFolderState.Divergent or NxEmuFolderState.Ambiguous or NxEmuFolderState.Unlinked => ("⚠ ", "SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush"),
            NxEmuFolderState.Error => ("✕ ", "SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush"),
            NxEmuFolderState.NxEmuOnly => ("→ ", "TextFillColorSecondaryBrush", "SystemFillColorNeutralBackgroundBrush"),
            _ => ("← ", "TextFillColorSecondaryBrush", "SystemFillColorNeutralBackgroundBrush")
        };
        var state = new TextBlock { Text = glyph + row.State + (row.Changes is int count && count > 0 ? " (" + count + ")" : ""),
            FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 220, VerticalAlignment = VerticalAlignment.Center };
        state.SetResourceReference(TextBlock.ForegroundProperty, foreground);
        var badge = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4, 8, 4), Child = state, VerticalAlignment = VerticalAlignment.Center };
        badge.SetResourceReference(Border.BackgroundProperty, background);
        right.Children.Add(badge);
        var details = new Button { Content = T("Nx_Details"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
        details.Click += (_, _) => ShowDetails(row);
        right.Children.Add(details);
        if (NxEmuFolderSyncPlanner.CanPreview(row.Comparison))
        {
            var preview = new Button { Content = T(App.NxEmuRealSyncEnabled && NxEmuRealSync.CanExecute(row.Comparison) ? "Nx_RealOpen" : "Nx_PlanOpen"), Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
            preview.Click += async (_, _) => await ShowSyncPreviewAsync(row);
            right.Children.Add(preview);
        }
        Grid.SetColumn(right, 2); grid.Children.Add(right);
        card.Child = grid;
        return card;
    }

    private static string FormatDate(DateTime utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentUICulture);

    private static TextBlock CreateSides(ComparisonRow row)
    {
        var comparison = row.Comparison;
        var text = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        void Add(string side, string alias, DateTime? date, bool newer)
        {
            if (text.Inlines.Count != 0) text.Inlines.Add(new Run("  ·  "));
            text.Inlines.Add(new Run(side + ": " + (string.IsNullOrEmpty(alias) ? "—" : alias)));
            if (date is null) return;
            var run = new Run(" · " + FormatDate(date.Value) + (newer ? " · " + T("Common_MostRecent") : ""));
            if (newer)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "SystemFillColorSuccessBrush");
            }
            text.Inlines.Add(run);
        }
        Add("NxEmu", row.NativeProfiles, comparison.NxLatestUtc, comparison.NewerSide == 1);
        Add("Folder", row.FolderAliases, comparison.FolderLatestUtc, comparison.NewerSide == -1);
        text.ToolTip = T("Nx_DateHint");
        return text;
    }

    private async Task ShowSyncPreviewAsync(ComparisonRow row)
    {
        if (_busy || _selection is not string nxRoot || _folderRoot is not string folderRoot) return;
        var selected = row.Comparison;
        var blockedMessage = T("Nx_PlanBlocked");
        NxEmuFolderSyncPlan Build(NxEmuFolderSyncDirection direction, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var settings = _settings.Load();
            var standardEden = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "eden");
            var protectedRoots = new[] { settings.FolderPath, settings.NxEmuRootPath }
                .OfType<string>().Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            var identified = _identification.Read(folderRoot, nxRoot, settings.EdenRootPath, standardEden,
                protectedRoots, persistEvidence: false).Folder ?? throw new InvalidDataException(blockedMessage);
            var entries = new NxEmuSaveReader().Read(nxRoot);
            var profiles = _links.LoadValidated();
            var fresh = _comparer.Compare(entries.Where(e => string.Equals(e.TitleId, selected.TitleId, StringComparison.OrdinalIgnoreCase)),
                identified.IdentifiedSaves.Where(e => string.Equals(e.TitleId, selected.TitleId, StringComparison.OrdinalIgnoreCase)), profiles);
            var pair = fresh.SingleOrDefault(c => c.NxEmuEntries.Any(e => string.Equals(e.SavePath,
                selected.NxEmuEntries[0].SavePath, StringComparison.OrdinalIgnoreCase)) &&
                c.FolderEntries.Any(e => string.Equals(e.SavePath, selected.FolderEntries[0].SavePath, StringComparison.OrdinalIgnoreCase)))
                ?? throw new InvalidDataException(blockedMessage);
            token.ThrowIfCancellationRequested();
            return new NxEmuFolderSyncPlanner().Build(selected, pair, nxRoot, folderRoot, direction, token);
        }
        try
        {
            var real = App.NxEmuRealSyncEnabled && NxEmuRealSync.CanExecute(selected)
                ? new NxEmuRealSync(nxRoot, folderRoot, Build) : null;
            var preview = new NxEmuSyncPreviewWindow(row.Game, row.Player, row.TitleId, Build, null, real,
                (historical, ct) => ResolveRestorePair(nxRoot, folderRoot, historical, ct)) { Owner = this };
            preview.ShowDialog();
            if (real is not null && preview.ExecutionAttempted) await ReloadAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, T("Nx_PlanTitle"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ShowDetails(ComparisonRow row)
    {
        var text = string.Join(Environment.NewLine,
            new[] { row.Game, row.TitleId, row.Player, row.State, row.Changes is int n ? T("Nx_Changes") + ": " + n : null, row.Comparison.ErrorDetail }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Concat(row.Comparison.NxEmuEntries.Select(n => "NxEmu: " + n.SavePath))
                .Concat(row.Comparison.FolderEntries.Select(f => "Folder: " + f.SavePath))
                .Append(T("Nx_DateHint"))
                .Append("NxEmu: " + (row.Comparison.NxLatestUtc is DateTime nx ? FormatDate(nx) : "—"))
                .Append("Folder: " + (row.Comparison.FolderLatestUtc is DateTime folder ? FormatDate(folder) : "—"))
                .Append(row.Evidence));
        new Window
        {
            Owner = this, Title = T("Nx_Details"), Width = 760, Height = 420,
            MinWidth = 480, MinHeight = 260, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(12) }
        }.ShowDialog();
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
            MessageBox.Show(DialogOwner, T("Nx_InvalidTitle"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (title == row.ManualTitleId) return;
        if (MessageBox.Show(DialogOwner, F("Nx_ConfirmMap", row.Game, row.ManualTitleId ?? "—", title), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(() => Task.Run(() => ChangeMapping(root, row.Candidate, row.ManualTitleId, title)));
    }

    private async void RemoveMap_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Games.SelectedItem is not GameRow row || _folderRoot is not string root || row.ManualTitleId is null) return;
        if (MessageBox.Show(DialogOwner, F("Nx_ConfirmRemove", row.Game, row.ManualTitleId), Title,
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
        _mappings.SaveIfUnchanged(root, current, updated);
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Catalog.SelectedItem is not Row row || row.Entry.NativeId is not string id ||
            Players.SelectedItem is not LogicalPlayerProfile player) return;
        await RunAsync(() => Task.Run(() =>
        {
            var document = _links.LoadValidated();
            var current = document.Profiles.SingleOrDefault(p => p.Id == player.Id);
            if (current is null || current.Bindings.Any(b => string.Equals(b.Platform, Platform, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(T("Nx_ProfileChanged"));
            var existing = new PlayerProfileResolver(document).ResolveProviderNativeId(Platform, id);
            if (existing.Kind != ProfileAliasResolutionKind.Unlinked)
                throw new InvalidOperationException(T("Nx_ProfileChanged"));
            _links.Bind(player.Id, new PlayerProfileBinding
            {
                Platform = Platform, NativeId = id, DisplayName = row.Entry.Profile,
                IdentityKind = ProfileIdentityKind.StableId
            });
        }));
    }

    private async void Unlink_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Catalog.SelectedItem is not Row row || row.PlayerId is not string playerId) return;
        if (MessageBox.Show(DialogOwner, F("Nx_ConfirmUnlink", row.NativeProfile, row.Player ?? "—"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(() => Task.Run(() =>
        {
            var document = _links.LoadValidated();
            var current = document.Profiles.SingleOrDefault(p => p.Id == playerId);
            if (current is null || !current.Bindings.Any(b => string.Equals(b.Platform, Platform, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.NativeId, row.Entry.NativeId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(T("Nx_ProfileChanged"));
            _links.Unbind(playerId, Platform);
        }));
    }
}
