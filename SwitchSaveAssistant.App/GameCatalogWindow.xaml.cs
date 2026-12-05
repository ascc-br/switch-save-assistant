using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Settings;

namespace SwitchSaveAssistant.App;

public partial class GameCatalogWindow : Window
{
    internal sealed record Context(string? Folder, TitleDbIndexStore Store, string[] ProtectedRoots,
        string[] EdenRoots, string[] IncompatibleRoots, string NxRoot, string[] NxExcludedRoots, string[] EdenShortcutRoots);
    private sealed record CatalogView(TitleDbSnapshot[] Sources, IReadOnlyList<RegionalTitleDbRow> Rows,
        IReadOnlyDictionary<string, int> Counts, string? Folder,
        IReadOnlyList<NxEmuFolderGameMapping> Manual, IReadOnlyList<GameIdentityEvidence> Evidence, string[] ProtectedRoots,
        NxGlLocalMetadata NativeMetadata, string[] EdenIconDirectories, string[] EdenShortcutRoots);
    private sealed record DisplayRow(RegionalTitleDbRow Row, string Name, string Identifier, string Status, BitmapSource? Icon, string? PreferredRecord, string? PreferredName, bool PreferenceError)
    {
        public string StateKey => Row.State.ToString();
        public string DisplayName => PreferredName ?? Name;
    }
    private CatalogView? _view;
    private DisplayRow[] _rows = [];
    private TitleDbSnapshot[] _sources = [];
    private CancellationTokenSource? _operation;
    private bool _ready;
    private bool _closing;

    private readonly bool _useConfiguredFolder;
    private readonly string? _scopeFolder;
    private readonly string?[] _scopeRoots;
    private readonly string? _initialSearch;
    private readonly string? _activeEdenRoot;
    private readonly string? _activeNxRoot;

    public GameCatalogWindow()
    {
        _useConfiguredFolder = true;
        _scopeRoots = [];
        InitializeComponent();
    }

    internal GameCatalogWindow(string? folder, string? initialSearch, params string?[] activeRoots)
        : this(folder, initialSearch, activeRoots, null) { }

    internal GameCatalogWindow(string? folder, string? initialSearch, string?[] activeRoots, string? activeEdenRoot, string? activeNxRoot = null)
    {
        _activeNxRoot = activeNxRoot;
        _activeEdenRoot = activeEdenRoot;
        _scopeFolder = folder;
        _scopeRoots = activeRoots.ToArray();
        _initialSearch = initialSearch;
        InitializeComponent();
    }

    private static string T(string key) => LocalizationService.Get("GameCatalog_" + key);
    private static string F(string key, params object[] args) => LocalizationService.Format("GameCatalog_" + key, args);
    private static string RegionLabel(TitleDbRegion region) => region == TitleDbRegion.Brazil ? "BR.pt" : "US.en";

    private Context ReadContext() => ReadContextCore(_scopeFolder, _useConfiguredFolder, _activeEdenRoot, _scopeRoots, _activeNxRoot);

    internal static Context ReadContextFor(string? scopedFolder, bool useConfiguredFolder, params string?[] activeRoots)
        => ReadContextCore(scopedFolder, useConfiguredFolder, null, activeRoots);

    private static Context ReadContextCore(string? scopedFolder, bool useConfiguredFolder, string? activeEdenRoot, string?[] activeRoots, string? activeNxRoot = null)
    {
        var path = new AssistantSettingsService().SettingsPath;
        // An invalid settings file must not silently become a different set of protected roots.
        AssistantSettings settings;
        try { settings = JsonSerializer.Deserialize<AssistantSettings>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid settings."); }
        catch (FileNotFoundException) { settings = AssistantSettings.Default; }
        catch (DirectoryNotFoundException) { settings = AssistantSettings.Default; }
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var eden = Path.Combine(appData, "eden");
        var nx = Path.Combine(appData, "nxemu");
        var configuredFolder = string.IsNullOrWhiteSpace(settings.FolderPath) ? null : Absolute(settings.FolderPath);
        var folder = useConfiguredFolder ? configuredFolder : string.IsNullOrWhiteSpace(scopedFolder) ? null : Absolute(scopedFolder);
        var edenSelections = new[] { settings.EdenRootPath, eden, activeEdenRoot }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Absolute(p!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var edenRoots = edenSelections.Select(NxEmuGameIdentificationService.ResolveEdenDataRoot)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // Only the explicit Eden entry point supplies active Eden roots. Do not treat
        // arbitrary NxEmu selections with a NAND directory as Eden evidence sources.
        var incompatible = new[] { folder, configuredFolder, settings.NxEmuRootPath, nx }
            .Concat(activeEdenRoot is null ? activeRoots : [])
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Absolute(p!))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var roots = incompatible.Concat(edenSelections).Concat(edenRoots).Concat(activeRoots
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Absolute(p!)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var nxSelection = Absolute(activeNxRoot ?? (string.IsNullOrWhiteSpace(settings.NxEmuRootPath) ? nx : settings.NxEmuRootPath));
        var nxExcluded = new[] { folder, configuredFolder }.OfType<string>().Concat(edenSelections).Concat(edenRoots).ToArray();
        var shortcutRoots = EdenShortcutIconReader.SelectRoots(edenRoots,
            new[] { folder, configuredFolder, nxSelection, nx, settings.NxEmuRootPath }
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Absolute(p!)));
        return new(folder, new TitleDbIndexStore(roots), roots, edenRoots, incompatible, nxSelection, nxExcluded, shortcutRoots);
    }

    private static string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
        : throw new InvalidDataException("Expected absolute path.");

    private static CatalogView ReadView(Context context, CancellationToken token)
    {
        var sources = Enum.GetValues<TitleDbRegion>().Select(context.Store.Load).OfType<TitleDbSnapshot>().ToArray();
        token.ThrowIfCancellationRequested();
        if (context.Folder is not { } folder) return new(sources, [], new Dictionary<string, int>(), null, [], [], context.ProtectedRoots, NxGlLocalMetadata.Empty, [], []);
        var discovered = new NxEmuFolderCatalogService().Read(folder, []);
        var manual = new NxEmuFolderMappingStore().Load(folder);
        var native = NxGlLocalMetadata.Read(context.NxRoot, context.NxExcludedRoots);
        var edenIcons = context.EdenRoots.Select(root => Path.Combine(root, "cache", "game_list")).ToArray();
        var evidence = new SharedGameCatalogStore(context.ProtectedRoots)
            .RefreshEdenEvidence(context.EdenRoots, context.IncompatibleRoots, token).Concat(native.Evidence).ToArray();
        var local = new SharedGameIdentityService().Resolve(discovered.Games.Select(g => g.GameName), evidence, manual);
        var rows = TitleDbRegionalCoverage.Analyze(sources, local, manual);
        var counts = discovered.Games.GroupBy(g => g.GameName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        token.ThrowIfCancellationRequested();
        return new(sources, rows, counts, folder, manual, evidence, context.ProtectedRoots, native, edenIcons, context.EdenShortcutRoots);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _ready = true;
        if (!string.IsNullOrWhiteSpace(_initialSearch)) SearchBox.Text = _initialSearch;
        await LoadAsync();
    }
    private async Task ImportLocalMetadataAsync()
    {
        if (_operation is not null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON|*.json", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        bool imageSaved = false;
        try
        {
            var imported = LocalGameMetadataImport.Read(dialog.FileName);
            SharedGameIconCache.ValidateExportedPng(imported.Png);
            if (MessageBox.Show(this, F("ConfirmLocalMetadata", imported.Name, imported.TitleId), T("Title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var context = ReadContext();
            var store = new SharedGameCatalogStore(context.ProtectedRoots);
            // Check the existing catalog before writing an independent presentation file.
            _ = store.Load();
            imported.SaveImage(LocalGameMetadataImport.ImageLibrary(context.ProtectedRoots));
            imageSaved = true;
            store.Merge([imported.Evidence]);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T(imageSaved ? "LocalMetadataPartial" : "Error") + " " + ex.Message,
                T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ImportRomMetadataAsync(bool folderMode = false, bool recursive = false)
    {
        if (_operation is not null) return;
        var settingsService = new AssistantSettingsService();
        var settings = settingsService.Load();
        var executable = settings.RomConvertoExecutablePath;
        if (!File.Exists(executable))
        {
            var tool = new Microsoft.Win32.OpenFileDialog { Title = T("RomSelectTool"), Filter = "RomConverto CLI (*.exe)|*.exe", CheckFileExists = true, RestoreDirectory = true, ClientGuid = new Guid("d879aac4-73b8-40a6-9e37-60b9f7e762a1") };
            if (tool.ShowDialog(this) != true) return;
            executable = tool.FileName;
        }
        var accessPath = settings.RomConvertoAccessPath;
        if (!string.IsNullOrWhiteSpace(accessPath) && !File.Exists(accessPath))
        {
            MessageBox.Show(this, T("RomAccessMissing"), T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var initial = Directory.Exists(settings.RomConvertoGameDirectory) ? settings.RomConvertoGameDirectory! : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!Directory.Exists(initial)) initial = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] files;
        string? selectedDirectory = null;
        if (folderMode)
        {
            var folderDialog = new Microsoft.Win32.OpenFolderDialog { Title = T("RomScanFolder"), InitialDirectory = initial };
            if (folderDialog.ShowDialog(this) != true) return;
            selectedDirectory = folderDialog.FolderName;
            using var discovery = new CancellationTokenSource();
            _operation = discovery;
            SetBusy(true);
            try
            {
                StatusText.Text = T("RomDiscovering");
                var roots = ReadContext().ProtectedRoots;
                files = await Task.Run(() => RomConvertoMetadataReader.DiscoverInputs(selectedDirectory!, recursive, roots, discovery.Token), discovery.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { MessageBox.Show(this, T("RomScanFailed") + " " + ex.Message, T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            finally { _operation = null; SetBusy(false); if (_closing) Close(); }
            if (_closing) return;
        }
        else
        {
            var inputs = new Microsoft.Win32.OpenFileDialog { Title = T("RomSelectGames"), Filter = "NSP / XCI / DNSP / DXCI|*.nsp;*.xci;*.dnsp;*.dxci", CheckFileExists = true, Multiselect = true, RestoreDirectory = true, InitialDirectory = initial, ClientGuid = new Guid("2bc65a8d-5dd3-4c44-9d2a-1bc0e4209e27") };
            if (inputs.ShowDialog(this) != true) return;
            files = inputs.FileNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        if (files.Length == 0) { MessageBox.Show(this, T("RomNoFiles"), T("Title")); return; }
        if (files.Length is < 1 or > RomConvertoMetadataReader.MaxFiles)
        {
            MessageBox.Show(this, F("RomLimit", RomConvertoMetadataReader.MaxFiles), T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this, F("RomConsent", executable!, files.Length) + "\n" + T(string.IsNullOrWhiteSpace(accessPath) ? "RomAccessDefault" : "RomAccessSelected"), T("Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _operation = cancellation;
        SetBusy(true);
        int importedCount = 0, skipped = 0, partial = 0;
        bool failed = false;
        var details = new List<string>();
        try
        {
            var context = ReadContext();
            var store = new SharedGameCatalogStore(context.ProtectedRoots);
            _ = store.Load();
            var library = LocalGameMetadataImport.ImageLibrary(context.ProtectedRoots);
            StatusText.Text = T("RomChecking");
            var expectedSha256 = await RomConvertoMetadataReader.VerifyVersionAsync(executable!, context.ProtectedRoots, token);
            settingsService.Update(s => s with { RomConvertoExecutablePath = executable, RomConvertoGameDirectory = selectedDirectory ?? Path.GetDirectoryName(files[0]), RomConvertoIncludeSubfolders = folderMode ? recursive : s.RomConvertoIncludeSubfolders }, requireValidExisting: true);
            for (int i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                StatusText.Text = F("RomProgress", i + 1, files.Length);
                bool imageSaved = false;
                string stage = "RomReadFailed";
                try
                {
                    var imported = await Task.Run(() => RomConvertoMetadataReader.ReadAsync(executable!, files[i], context.ProtectedRoots, expectedSha256, token, accessPath), token);
                    token.ThrowIfCancellationRequested();
                    stage = "RomImageInvalid";
                    SharedGameIconCache.ValidateExportedPng(imported.Png);
                    stage = "RomImageSaveFailed";
                    imported.SaveImage(library);
                    imageSaved = true;
                    stage = "RomEvidenceFailed";
                    store.Merge([imported.Evidence with { Source = RomConvertoMetadataReader.EvidenceSource }]);
                    importedCount++;
                    details.Add(Path.GetFileName(files[i]) + "\n" + F("RomItemSuccess", imported.Name, imported.TitleId));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException or NotSupportedException or InvalidOperationException or FormatException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
                {
                    if (imageSaved) partial++; else skipped++;
                    details.Add(Path.GetFileName(files[i]) + "\n" + T(ex is RomConvertoIncompleteMetadataException ? "RomIncomplete" : stage));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { failed = true; details.Add(T("RomFailure")); }
        finally
        {
            _operation = null;
            SetBusy(false);
            if (_closing) Close();
        }
        if (_closing) return;
        await LoadAsync();
        if (_closing) return;
        var summary = F("RomResult", importedCount, skipped, partial, files.Length - importedCount - skipped - partial) +
            (failed ? "\n" + T("RomFailure") : "") + (token.IsCancellationRequested ? "\n" + T("Canceled") : "") + "\n\n" + T("RomWhere");
        ShowRomResults(summary, details);
    }

    private void ShowRomResults(string summary, IEnumerable<string> details)
    {
        var dialog = new Window { Title = T("RomResultsTitle"), Owner = this, Width = 640, Height = 480,
            MinWidth = 420, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new DockPanel { Margin = new Thickness(16) };
        var close = new Button { Content = T("SourcesClose"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        var text = new TextBox { Text = summary + "\n\n" + string.Join("\n\n", details), IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(text);
        dialog.Content = panel;
        dialog.ShowDialog();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void Sources_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var index = _view is null ? T("SourcesUnknown") : _sources.Length == 0 ? T("NoIndex") : string.Join("\n", _sources.Select(s =>
            F("Index", RegionLabel(s.Region), s.Games.Select(g => g.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count(), s.RetrievedUtc.LocalDateTime.ToString("g"))));
        GameCatalogSourcesWindow dialog;
        try { dialog = new GameCatalogSourcesWindow(index, _useConfiguredFolder) { Owner = this }; }
        catch (Exception ex) { MessageBox.Show(this, T("Error") + " " + ex.Message, T("Title")); return; }
        var accepted = dialog.ShowDialog() == true;
        if (dialog.EmulatorSettingsChanged) await LoadAsync();
        if (!accepted || _closing) return;
        switch (dialog.Action)
        {
            case GameCatalogSourceAction.RefreshBoth:
                await ConfirmRefresh(TitleDbRegion.Brazil, TitleDbRegion.UnitedStates); break;
            case GameCatalogSourceAction.RefreshBrazil:
                await ConfirmRefresh(TitleDbRegion.Brazil); break;
            case GameCatalogSourceAction.RefreshUnitedStates:
                await ConfirmRefresh(TitleDbRegion.UnitedStates); break;
            case GameCatalogSourceAction.Import:
                await ImportLocalMetadataAsync(); break;
            case GameCatalogSourceAction.RomScan:
                await ImportRomMetadataAsync(); break;
            case GameCatalogSourceAction.RomFolder:
                await ImportRomMetadataAsync(true, dialog.ScanSubfolders); break;
        }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_operation is null) return;
        e.Cancel = true;
        _closing = true;
        _operation.Cancel();
    }

    private async Task ConfirmRefresh(params TitleDbRegion[] regions)
    {
        if (_operation is not null) return;
        if (MessageBox.Show(this, (regions.Length == 2 ? T("ConfirmBoth") : F("Confirm", RegionLabel(regions[0]))), T("Title"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await LoadAsync(regions);
    }

    private async Task LoadAsync(params TitleDbRegion[] refresh)
    {
        if (_operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        var token = cancellation.Token;
        SetBusy(true);
        StatusText.Text = refresh.Length == 0 ? T("Loading") : T("Downloading");
        try
        {
            var view = await Task.Run(async () =>
            {
                var context = ReadContext();
                foreach (var region in refresh)
                {
                    token.ThrowIfCancellationRequested();
                    using var provider = new TitleDbMetadataProvider();
                    await context.Store.RefreshAsync(provider, region, true, token).ConfigureAwait(false);
                }
                return ReadView(context, token);
            }, token);
            if (!token.IsCancellationRequested) Present(view);
            else _view = null;
            StatusText.Text = token.IsCancellationRequested ? T("Canceled") : T("ReadOnly");
        }
        catch (OperationCanceledException) { _view = null; StatusText.Text = T("Canceled"); }
        catch (Exception ex)
        {
            // Never present stale results as a successful refresh; the store protects prior indices.
            _view = null; _rows = []; _sources = [];
            SummaryText.Text = ""; SetCounts(0, 0, 0, 0, 0);
            ApplyFilter();
            StatusText.Text = T("Error") + " " + ex.Message + (refresh.Length > 1 ? " " + T("PartialRefresh") : "");
        }
        finally
        {
            _operation = null;
            SetBusy(false);
            if (_closing) Close();
        }
    }

    private void SetBusy(bool busy)
    {
        SourcesButton.IsEnabled = ReloadButton.IsEnabled = !busy;
        SearchBox.IsEnabled = StateFilter.IsEnabled = GameList.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        DetailPanel.IsEnabled = !busy;
        AllCount.IsEnabled = ExistingCount.IsEnabled = CandidateCount.IsEnabled = ReviewCount.IsEnabled = MissingCount.IsEnabled = !busy;
        UpdateActions();
    }

    private void Present(CatalogView view)
    {
        _sources = view.Sources;
        GamePresentationPreferences? preferences = null;
        try { preferences = new GamePresentationPreferences(view.ProtectedRoots); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        var loadedIcons = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        _rows = view.Rows.Select(row =>
        {
            var id = row.State == TitleDbCoverageState.Existing ? row.Local.TitleId :
                row.DistinctIds == 1 ? row.Candidates[0].Game.TitleId : row.LocalExportPreviewTitleId;
            BitmapSource? icon = null;
            if (id is not null)
            {
                if (!loadedIcons.TryGetValue(id, out icon) && loadedIcons.Count < 128)
                {
                    icon = SharedGameIconCache.Load(id, view.EdenIconDirectories, view.ProtectedRoots, view.NativeMetadata.Image(id), view.EdenShortcutRoots);
                    loadedIcons[id] = icon;
                }
            }
            var identifier = id is not null && row.State != TitleDbCoverageState.Existing ? F("UnconfirmedId", id) :
                id ?? F("Ids", row.DistinctIds);
            var status = row.LocalExportPreviewTitleId is not null ? T("LocalState_Suggestion") :
                row.State == TitleDbCoverageState.NoMatch && _sources.Length == 0 ? T("NotSearched") : T(row.State.ToString());
            string? preferred = null;
            string? preferredName = null;
            var preferenceError = false;
            if (row.State == TitleDbCoverageState.Existing && row.Local.TitleId is { } confirmed)
            {
                try
                {
                    if (preferences is null) throw new IOException("Presentation storage unavailable.");
                    preferred = preferences.Load(confirmed);
                    preferredName = GamePresentationPreferences.Resolve(confirmed, preferred, view.Sources)?.Name;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { preferenceError = true; }
            }
            return new DisplayRow(row, row.Local.GameName, identifier, StateSymbol(row.State) + status, icon, preferred, preferredName, preferenceError);
        }).ToArray();
        int Count(TitleDbCoverageState state) => view.Rows.Where(r => r.State == state).Sum(r => view.Counts[r.Local.GameName]);
        SummaryText.Text = view.Folder is null ? T("NoFolder") : F("ActiveFolder", view.Folder);
        SummaryText.Visibility = Visibility.Visible;
        SetCounts(view.Counts.Values.Sum(), Count(TitleDbCoverageState.Existing), Count(TitleDbCoverageState.UniqueCandidate),
            Count(TitleDbCoverageState.ReviewRequired), Count(TitleDbCoverageState.NoMatch));
        _view = view;
        ApplyFilter();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) { if (_ready) ApplyFilter(); }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) { if (_ready) ApplyFilter(); }
    private void ApplyFilter()
    {
        var selected = (GameList.SelectedItem as DisplayRow)?.Name;
        var term = SearchBox.Text.Trim();
        TitleDbCoverageState? state = StateFilter.SelectedIndex switch
        {
            1 => TitleDbCoverageState.Existing, 2 => TitleDbCoverageState.UniqueCandidate,
            3 => TitleDbCoverageState.ReviewRequired, 4 => TitleDbCoverageState.NoMatch, _ => null
        };
        bool Match(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        var visible = _rows.Where(r => (state is null || r.Row.State == state) && (term.Length == 0 || Match(r.Name) || Match(r.PreferredName) ||
            Match(r.Row.Local.TitleId) || r.Row.Local.Evidence.Any(e => Match(e.TitleId) || Match(e.Name)) || r.Row.Candidates.Any(c => Match(c.Game.Name) || Match(c.Game.TitleId)))).ToArray();
        GameList.ItemsSource = visible;
        VisibleText.Text = F("Visible", visible.Length, _rows.Length);
        GameList.SelectedItem = visible.FirstOrDefault(r => r.Name == selected) ?? visible.FirstOrDefault();
        ShowDetails();
        UpdateActions();
    }

    private static string StateSymbol(TitleDbCoverageState state) => state switch
    {
        TitleDbCoverageState.Existing => "✓ ", TitleDbCoverageState.UniqueCandidate => "◇ ",
        TitleDbCoverageState.ReviewRequired => "⚠ ", _ => "? "
    };

    private static string StateBrush(TitleDbCoverageState state) => state switch
    {
        TitleDbCoverageState.Existing => "SystemFillColorSuccessBrush",
        TitleDbCoverageState.UniqueCandidate => "AccentTextFillColorPrimaryBrush",
        TitleDbCoverageState.ReviewRequired => "SystemFillColorCautionBrush",
        _ => "TextFillColorSecondaryBrush"
    };

    private void SetCounts(int total, int existing, int candidates, int review, int missing)
    {
        AllCount.Content = F("CountAll", total);
        ExistingCount.Content = "✓ " + T("Existing") + ": " + existing;
        CandidateCount.Content = "◇ " + T("UniqueCandidate") + ": " + candidates;
        ReviewCount.Content = "⚠ " + T("ReviewRequired") + ": " + review;
        MissingCount.Content = "? " + T("NoMatch") + ": " + missing;
    }

    private void Count_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || sender is not Button button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        // Counts describe the whole Folder, so remove a previous text restriction.
        SearchBox.Clear();
        StateFilter.SelectedIndex = index;
    }

    private void Game_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        ShowDetails();
        UpdateActions();
    }

    private static TextBlock DetailLine(string text, bool strong = false, string? brush = null)
    {
        var line = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
        if (strong) line.FontWeight = FontWeights.SemiBold;
        if (brush is not null) line.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return line;
    }

    private static Border DetailCard(StackPanel content)
    {
        var card = new Border { Child = content, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 3, 0, 3) };
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        return card;
    }

    private void ShowDetails()
    {
        DetailPanel.Children.Clear();
        if (GameList.SelectedItem is not DisplayRow item) { DetailPanel.Children.Add(DetailLine(T("Select"))); return; }
        var row = item.Row;
        DetailPanel.Children.Add(DetailLine(item.DisplayName, true));
        if (item.PreferredName is not null && item.PreferredName != item.Name)
            DetailPanel.Children.Add(DetailLine(F("FolderName", item.Name), brush: "TextFillColorSecondaryBrush"));
        DetailPanel.Children.Add(DetailLine(item.Status, true, StateBrush(row.State)));
        DetailPanel.Children.Add(DetailLine(item.Identifier));
        DetailPanel.Children.Add(DetailLine(T("LocalState_" + row.Local.State), brush: "TextFillColorSecondaryBrush"));
        var candidates = row.Candidates;
        if (row.State == TitleDbCoverageState.Existing && row.Local.TitleId is { } id)
            candidates = _sources.SelectMany(s => s.FindByTitleId(id).Select(g => new RegionalTitleDbCandidate(s.Region, g))).ToArray();
        if (row.State == TitleDbCoverageState.Existing && row.Local.TitleId is { } confirmedId && _view is { } view)
            ShowPresentation(item, confirmedId, view, candidates);
        if (candidates.Count > 0)
        {
            var groups = candidates.GroupBy(c => (c.Game.TitleId, c.Game.SourceRecordId)).ToArray();
            var ids = candidates.Select(c => c.Game.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            DetailPanel.Children.Add(DetailLine(F("CandidateSummary", ids, groups.Length), true));
            if (row.State != TitleDbCoverageState.Existing)
                DetailPanel.Children.Add(DetailLine(T(ids > 1 ? "IdentityAmbiguity" : groups.Length > 1 ? "EditionAmbiguity" : "CandidateNotice"),
                    brush: StateBrush(row.State)));
            foreach (var group in groups.Take(100))
            {
                var content = new StackPanel();
                content.Children.Add(DetailLine(group.Key.TitleId + " · NSU " + group.Key.SourceRecordId, true));
                // Preserve regional variants but do not repeat identical editions.
                foreach (var variant in group.GroupBy(c => (c.Game.Name, c.Game.IsDemo)))
                {
                    content.Children.Add(DetailLine(variant.Key.Name));
                    content.Children.Add(DetailLine(string.Join(" / ", variant.Select(c => RegionLabel(c.Region)).Distinct()) + " · " +
                        T(variant.Key.IsDemo switch { true => "Demo", false => "NotDemo", _ => "DemoUnknown" }),
                        brush: "TextFillColorSecondaryBrush"));
                }
                DetailPanel.Children.Add(DetailCard(content));
            }
            if (groups.Length > 100) DetailPanel.Children.Add(DetailLine(F("More", groups.Length - 100)));
        }
        if (row.Local.Evidence.Count > 0)
        {
            var content = new StackPanel();
            content.Children.Add(DetailLine(T("Evidence"), true));
            foreach (var evidence in row.Local.Evidence.Take(20))
                content.Children.Add(DetailLine($"{evidence.TitleId} · {evidence.Name} · {evidence.Kind} · {evidence.Source}"));
            DetailPanel.Children.Add(DetailCard(content));
        }
    }

    private void ShowPresentation(DisplayRow item, string id, CatalogView view, IReadOnlyList<RegionalTitleDbCandidate> candidates)
    {
        var content = new StackPanel();
        content.Children.Add(DetailLine(T("Presentation"), true));
        FrameworkElement image = item.Icon is null ? SharedGameIconCache.Create(null) : new Image
        { Source = item.Icon, Width = 64, Height = 64, Stretch = System.Windows.Media.Stretch.Uniform };
        var actions = new WrapPanel { Margin = new Thickness(0, 3, 0, 3) };
        Button CreateAction(string key, Action handler, bool enabled = true)
        {
            var button = new Button { Content = T(key), Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 5, 4), IsEnabled = enabled };
            button.Click += (_, _) => handler();
            return button;
        }
        var library = new SharedGameIconLibrary(protectedRoots: view.ProtectedRoots);
        var custom = false;
        var safe = true;
        try { custom = library.HasCustomFile(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { safe = false; }
        var info = DetailLine(T(!safe ? "PresentationError" : custom ? "CustomImage" : item.Icon is not null ? "EmulatorImage" : "NoCustomImage"));
        info.VerticalAlignment = VerticalAlignment.Center; info.Margin = new Thickness(8, 0, 0, 0);
        // DockPanel allows the label to wrap within the details column.
        var imageRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4) };
        DockPanel.SetDock(image, Dock.Left); imageRow.Children.Add(image); imageRow.Children.Add(info);
        content.Children.Add(imageRow);
        actions.Children.Add(CreateAction(custom ? "ReplaceImage" : "ImportImage", () => ManageArtwork(item, id, false), safe));
        actions.Children.Add(CreateAction("RemoveImage", () => ManageArtwork(item, id, true), safe && custom));
        content.Children.Add(actions);
        content.Children.Add(DetailLine(T("PresentationOnly"), brush: "TextFillColorSecondaryBrush"));
        var editions = candidates.Select(c => c.Game.SourceRecordId).Distinct()
            .Select(nsu => GamePresentationPreferences.Resolve(id, nsu, view.Sources)).OfType<TitleDbGameRecord>().ToArray();
        if (item.PreferenceError) content.Children.Add(DetailLine(T("PreferenceError"), brush: "SystemFillColorCautionBrush"));
        else
        {
            content.Children.Add(DetailLine(item.PreferredRecord is null ? T("DefaultEdition") : item.PreferredName is null ?
                F("StaleEdition", item.PreferredRecord) : F("PreferredEdition", item.PreferredRecord), true));
            var editionActions = new WrapPanel();
            editionActions.Children.Add(CreateAction("ChooseEdition", () => ManageEdition(item, id, editions, false), editions.Length > 0 && editions.Length <= 100));
            editionActions.Children.Add(CreateAction("ResetEdition", () => ManageEdition(item, id, editions, true), item.PreferredRecord is not null));
            content.Children.Add(editionActions);
        }
        DetailPanel.Children.Add(DetailCard(content));
    }

    private Context CurrentPresentationContext(DisplayRow item, string id)
    {
        if (_operation is not null || _view is not { Folder: not null } view || item.Row.State != TitleDbCoverageState.Existing ||
            item.Row.Local.TitleId != id) throw new InvalidOperationException(T("ReviewChanged"));
        var context = ReadContext();
        if (!string.Equals(context.Folder, view.Folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(T("ReviewChanged"));
        var current = ReadView(context, CancellationToken.None);
        if (!current.Rows.Any(r => r.Local.GameName == item.Name && r.State == TitleDbCoverageState.Existing && r.Local.TitleId == id))
            throw new InvalidOperationException(T("ReviewChanged"));
        return context;
    }

    private void ManageArtwork(DisplayRow item, string id, bool remove)
    {
        try
        {
            var context = CurrentPresentationContext(item, id);
            var library = new SharedGameIconLibrary(protectedRoots: context.ProtectedRoots);
            if (remove)
            {
                if (MessageBox.Show(this, F("ConfirmRemoveImage", item.Name, id), T("Title"), MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                if (!library.RemoveToBackup(id)) throw new IOException(T("ReviewChanged"));
            }
            else if (SharedGameIconCache.Import(this, id, item.Name, library) is null) return;
            _ = LoadAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, T("Error") + " " + ex.Message, T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ManageEdition(DisplayRow item, string id, TitleDbGameRecord[] editions, bool reset)
    {
        string? chosen = null;
        if (!reset)
        {
            var dialog = new Window { Owner = this, Title = T("ChooseEdition"), Width = 620, Height = 430,
                MinWidth = 400, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
            var layout = new DockPanel { Margin = new Thickness(14) }; dialog.Content = layout;
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = T("Cancel"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
            var accept = new Button { Content = T("ConfirmSelection"), IsEnabled = false };
            footer.Children.Add(cancel); footer.Children.Add(accept); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
            var list = new StackPanel(); list.Children.Add(DetailLine(T("PresentationOnly")));
            foreach (var edition in editions)
            {
                var radio = new RadioButton { Content = DetailLine(edition.Name + " · NSU " + edition.SourceRecordId),
                    GroupName = "CommercialEdition", Margin = new Thickness(0, 6, 0, 6) };
                radio.Checked += (_, _) => { chosen = edition.SourceRecordId; accept.IsEnabled = chosen != item.PreferredRecord; };
                list.Children.Add(radio);
            }
            layout.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            accept.Click += (_, _) => { if (accept.IsEnabled) dialog.DialogResult = true; };
            if (dialog.ShowDialog() != true || chosen is null) return;
        }
        if (MessageBox.Show(this, F(reset ? "ConfirmResetEdition" : "ConfirmEdition", item.Name, id), T("Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            var context = CurrentPresentationContext(item, id);
            var sources = Enum.GetValues<TitleDbRegion>().Select(context.Store.Load).OfType<TitleDbSnapshot>().ToArray();
            if (chosen is not null && GamePresentationPreferences.Resolve(id, chosen, sources) != editions.SingleOrDefault(e => e.SourceRecordId == chosen))
                throw new InvalidOperationException(T("ReviewChanged"));
            new GamePresentationPreferences(context.ProtectedRoots).SaveIfUnchanged(id, item.PreferredRecord, chosen, sources);
            _ = LoadAsync();
        }
        catch (Exception ex) { MessageBox.Show(this, T("Error") + " " + ex.Message, T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private static bool Eligible(DisplayRow row) => row.Row.State == TitleDbCoverageState.UniqueCandidate && row.Row.DistinctIds == 1;
    private DisplayRow[] VisibleCandidates() => GameList.Items.OfType<DisplayRow>().Where(Eligible).ToArray();
    private void UpdateActions()
    {
        var available = _operation is null && _view?.Folder is not null;
        ConfirmOne.IsEnabled = available && GameList.SelectedItem is DisplayRow row && Eligible(row);
        ConfirmBatch.IsEnabled = available && VisibleCandidates().Length > 0;
        var item = GameList.SelectedItem as DisplayRow;
        var manual = item is not null && _view?.Manual.Any(m => string.Equals(m.GameName, item.Name, StringComparison.OrdinalIgnoreCase)) == true;
        ManageIdentity.IsEnabled = available && item is not null && (manual || item.Row.State is TitleDbCoverageState.ReviewRequired or TitleDbCoverageState.NoMatch);
        ManageIdentity.Content = T(manual ? "EditIdentity" : "ManageIdentity");
        RemoveIdentity.IsEnabled = available && manual;
    }

    private async void ConfirmOne_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is null && GameList.SelectedItem is DisplayRow row && Eligible(row)) await ReviewAndConfirm([row]);
    }

    private async void ConfirmBatch_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is null) await ReviewAndConfirm(VisibleCandidates());
    }

    private async Task ReviewAndConfirm(DisplayRow[] candidates)
    {
        if (_view is not { Folder: not null } reviewedView || candidates.Length == 0) return;
        if (candidates.Length > TitleDbMappingConfirmation.MaxBatch)
        {
            MessageBox.Show(this, F("BatchLimit", TitleDbMappingConfirmation.MaxBatch), T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // Default unchecked for a batch; the user must explicitly review the displayed pairs.
        var dialog = new Window { Owner = this, Title = T("ReviewBatch"), Width = 650, Height = 510,
            MinWidth = 400, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var layout = new DockPanel { Margin = new Thickness(14), LastChildFill = true };
        dialog.Content = layout;
        var header = new StackPanel();
        header.Children.Add(DetailLine(T("BatchNotice"), true));
        var all = new CheckBox { Content = T("SelectAll"), Margin = new Thickness(0, 8, 0, 8) };
        header.Children.Add(all); DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = T("Cancel"), IsCancel = true, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        var accept = new Button { Content = T("ConfirmSelection"), Padding = new Thickness(12, 5, 12, 5) };
        footer.Children.Add(cancel); footer.Children.Add(accept); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var list = new StackPanel();
        var choices = candidates.Select(row => (Row: row, Box: new CheckBox { Content = DetailLine(row.Name + " — " + row.Row.Candidates[0].Game.TitleId),
            IsChecked = candidates.Length == 1, Margin = new Thickness(0, 4, 0, 4) })).ToArray();
        foreach (var choice in choices) list.Children.Add(choice.Box);
        layout.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        void UpdateSelection() { var count = choices.Count(c => c.Box.IsChecked == true); accept.IsEnabled = count > 0; accept.Content = F("ConfirmCount", count); }
        bool settingAll = false;
        void SyncSelection()
        {
            if (settingAll) return;
            settingAll = true;
            all.IsChecked = choices.All(c => c.Box.IsChecked == true);
            settingAll = false;
            UpdateSelection();
        }
        foreach (var choice in choices) { choice.Box.Checked += (_, _) => SyncSelection(); choice.Box.Unchecked += (_, _) => SyncSelection(); }
        all.Click += (_, _) => { settingAll = true; foreach (var choice in choices) choice.Box.IsChecked = all.IsChecked == true; settingAll = false; UpdateSelection(); };
        SyncSelection();
        accept.Click += (_, _) => { dialog.DialogResult = true; };
        if (dialog.ShowDialog() != true) return;
        var selected = choices.Where(c => c.Box.IsChecked == true).Select(c => c.Row).ToArray();
        if (selected.Length == 0 || MessageBox.Show(this, F("ConfirmFinal", selected.Length), T("Title"), MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await SaveReviewed(reviewedView, selected);
    }

    private async Task SaveReviewed(CatalogView reviewedView, DisplayRow[] selected)
    {
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetBusy(true);
        CancelButton.IsEnabled = false;
        StatusText.Text = T("SavingMappings");
        var committed = false;
        var changedMessage = T("ReviewChanged");
        try
        {
            var view = await Task.Run(() =>
            {
                var context = ReadContext();
                var current = ReadView(context, cancellation.Token);
                if (context.Folder is not { } folder || !string.Equals(folder, reviewedView.Folder, StringComparison.OrdinalIgnoreCase) ||
                    !current.Manual.SequenceEqual(reviewedView.Manual)) throw new InvalidOperationException(changedMessage);
                foreach (var item in selected)
                {
                    var fresh = current.Rows.SingleOrDefault(r => string.Equals(r.Local.GameName, item.Name, StringComparison.OrdinalIgnoreCase));
                    if (fresh is null || fresh.State != TitleDbCoverageState.UniqueCandidate ||
                        !fresh.Candidates.SequenceEqual(item.Row.Candidates)) throw new InvalidOperationException(changedMessage);
                }
                var requested = selected.Select(r => new NxEmuFolderGameMapping(r.Name, r.Row.Candidates[0].Game.TitleId));
                var updated = TitleDbMappingConfirmation.Plan(current.Sources, current.Counts.Keys, current.Evidence, current.Manual, requested);
                cancellation.Token.ThrowIfCancellationRequested();
                new NxEmuFolderMappingStore().SaveIfUnchanged(folder, current.Manual, updated, context.ProtectedRoots);
                committed = true;
                return ReadView(context, CancellationToken.None);
            });
            Present(view);
            SearchBox.Clear(); StateFilter.SelectedIndex = 1;
            StatusText.Text = F("SavedMappings", selected.Length);
        }
        catch (Exception ex)
        {
            _view = null;
            StatusText.Text = T(committed ? "SavedReloadFailed" : "Error") + " " + ex.Message;
        }
        finally
        {
            _operation = null; SetBusy(false);
            if (_closing) Close();
        }
    }

    private async void ManageIdentity_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _view is not { Folder: not null } reviewed || GameList.SelectedItem is not DisplayRow item) return;
        var manual = reviewed.Manual.SingleOrDefault(m => string.Equals(m.GameName, item.Name, StringComparison.OrdinalIgnoreCase));
        if (manual is null && item.Row.State is not (TitleDbCoverageState.ReviewRequired or TitleDbCoverageState.NoMatch)) return;
        var dialog = new Window { Owner = this, Title = T(manual is null ? "ManageIdentity" : "EditIdentity"), Width = 680, Height = 560,
            MinWidth = 420, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var layout = new DockPanel { Margin = new Thickness(14), LastChildFill = true };
        dialog.Content = layout;
        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var verified = new CheckBox { Content = DetailLine(T("VerifyNativeId")), Margin = new Thickness(0, 4, 0, 8) };
        footer.Children.Add(verified);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(new Button { Content = T("Cancel"), IsCancel = true, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) });
        var accept = new Button { Content = T("ConfirmSelection"), IsEnabled = false, Padding = new Thickness(12, 5, 12, 5) };
        buttons.Children.Add(accept); footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var content = new StackPanel();
        content.Children.Add(DetailLine(item.Name, true));
        content.Children.Add(DetailLine(T("ManualIdentityNotice"), brush: "SystemFillColorCautionBrush"));
        if (manual is not null) content.Children.Add(DetailLine(F("PreviousId", manual.TitleId)));
        var groups = item.Row.Candidates.GroupBy(c => c.Game.TitleId, StringComparer.OrdinalIgnoreCase).ToArray();
        if (manual is null && (groups.Length > 100 || item.Row.Candidates.Count > 200))
        {
            MessageBox.Show(this, T("TooManyIdentities"), T("Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var choices = new List<RadioButton>();
        TextBox? input = null;
        if (manual is null && groups.Length > 0)
        {
            content.Children.Add(DetailLine(T("ChooseId"), true));
            foreach (var group in groups)
            {
                var card = new StackPanel();
                card.Children.Add(DetailLine(group.Key, true));
                foreach (var name in group.Select(c => c.Game.Name).Distinct()) card.Children.Add(DetailLine(name));
                if (group.Any(c => c.Game.IsDemo != false)) card.Children.Add(DetailLine(T("DemoCaution"), brush: "SystemFillColorCautionBrush"));
                var radio = new RadioButton { Content = card, Tag = group.Key, GroupName = "Identity", Margin = new Thickness(0, 4, 0, 4) };
                choices.Add(radio); content.Children.Add(radio);
            }
        }
        else
        {
            content.Children.Add(DetailLine(T("EnterId"), true));
            input = new TextBox { MaxLength = 16, CharacterCasing = CharacterCasing.Upper, Margin = new Thickness(0, 4, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetName(input, T("EnterId"));
            content.Children.Add(input);
        }
        if (item.Row.Local.Evidence.Count > 0)
        {
            content.Children.Add(DetailLine(T("Evidence"), true));
            foreach (var evidence in item.Row.Local.Evidence.Take(20))
                content.Children.Add(DetailLine($"{evidence.TitleId} · {evidence.Name} · {evidence.Kind} · {evidence.Source}"));
        }
        layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        string? Chosen() => input?.Text.Trim().ToUpperInvariant() ?? choices.FirstOrDefault(r => r.IsChecked == true)?.Tag as string;
        void Update()
        {
            var candidateId = Chosen();
            accept.IsEnabled = verified.IsChecked == true && candidateId is { Length: 16 } && candidateId.All(Uri.IsHexDigit) &&
                candidateId != "0000000000000000" && candidateId != manual?.TitleId;
        }
        foreach (var radio in choices) radio.Checked += (_, _) => { verified.IsChecked = false; Update(); };
        if (input is not null) input.TextChanged += (_, _) => { verified.IsChecked = false; Update(); };
        verified.Checked += (_, _) => Update(); verified.Unchecked += (_, _) => Update();
        accept.Click += (_, _) => { if (accept.IsEnabled) dialog.DialogResult = true; };
        if (dialog.ShowDialog() != true || Chosen() is not { } id) return;
        if (MessageBox.Show(this, F("ConfirmManualFinal", item.Name, id), T("Title"), MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await SaveIdentity(reviewed, item, id);
    }

    private async void RemoveIdentity_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _view is not { Folder: not null } reviewed || GameList.SelectedItem is not DisplayRow item) return;
        var mapping = reviewed.Manual.SingleOrDefault(m => string.Equals(m.GameName, item.Name, StringComparison.OrdinalIgnoreCase));
        if (mapping is null || MessageBox.Show(this, F("ConfirmRemoveIdentity", mapping.GameName, mapping.TitleId), T("Title"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await SaveIdentity(reviewed, item, null);
    }

    private async Task SaveIdentity(CatalogView reviewed, DisplayRow item, string? id)
    {
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        SetBusy(true); CancelButton.IsEnabled = false;
        StatusText.Text = T("SavingMappings");
        var committed = false;
        var changedMessage = T("ReviewChanged");
        try
        {
            var view = await Task.Run(() =>
            {
                var context = ReadContext();
                var current = ReadView(context, cancellation.Token);
                var fresh = current.Rows.SingleOrDefault(r => string.Equals(r.Local.GameName, item.Name, StringComparison.OrdinalIgnoreCase));
                if (context.Folder is not { } folder || !string.Equals(folder, reviewed.Folder, StringComparison.OrdinalIgnoreCase) ||
                    !current.Manual.SequenceEqual(reviewed.Manual) || fresh is null || fresh.State != item.Row.State ||
                    !fresh.Candidates.SequenceEqual(item.Row.Candidates) || fresh.Local.State != item.Row.Local.State ||
                    fresh.Local.TitleId != item.Row.Local.TitleId ||
                    JsonSerializer.Serialize(fresh.Local.Evidence) != JsonSerializer.Serialize(item.Row.Local.Evidence))
                    throw new InvalidOperationException(changedMessage);
                var updated = TitleDbMappingManagement.Plan(current.Sources, current.Counts.Keys, current.Evidence, current.Manual, item.Name, id);
                cancellation.Token.ThrowIfCancellationRequested();
                new NxEmuFolderMappingStore().SaveIfUnchanged(folder, current.Manual, updated, context.ProtectedRoots);
                committed = true;
                return ReadView(context, CancellationToken.None);
            });
            Present(view);
            SearchBox.Clear(); StateFilter.SelectedIndex = 0;
            GameList.SelectedItem = _rows.FirstOrDefault(r => r.Name == item.Name);
            StatusText.Text = T(id is null ? "RemovedIdentity" : "SavedIdentity");
        }
        catch (Exception ex)
        {
            _view = null;
            StatusText.Text = T(committed ? "SavedReloadFailed" : "Error") + " " + ex.Message;
        }
        finally
        {
            _operation = null; SetBusy(false);
            if (_closing) Close();
        }
    }
}
