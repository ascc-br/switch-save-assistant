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
    private sealed record Context(string? Folder, TitleDbIndexStore Store, string[] ProtectedRoots);
    private sealed record CatalogView(TitleDbSnapshot[] Sources, IReadOnlyList<RegionalTitleDbRow> Rows,
        IReadOnlyDictionary<string, int> Counts, bool HasFolder);
    private sealed record DisplayRow(RegionalTitleDbRow Row, string Name, string Identifier, string Status, BitmapSource? Icon);
    private DisplayRow[] _rows = [];
    private TitleDbSnapshot[] _sources = [];
    private CancellationTokenSource? _operation;
    private bool _ready;
    private bool _closing;

    public GameCatalogWindow() => InitializeComponent();

    private static string T(string key) => LocalizationService.Get("GameCatalog_" + key);
    private static string F(string key, params object[] args) => LocalizationService.Format("GameCatalog_" + key, args);
    private static string RegionLabel(TitleDbRegion region) => region == TitleDbRegion.Brazil ? "BR.pt" : "US.en";

    private static Context ReadContext()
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
        var folder = string.IsNullOrWhiteSpace(settings.FolderPath) ? null : Absolute(settings.FolderPath);
        var roots = new[] { folder, settings.EdenRootPath, settings.NxEmuRootPath, eden, nx }
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Absolute(p!))
            .Concat(new[] { settings.EdenRootPath, eden }.Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => NxEmuGameIdentificationService.ResolveEdenDataRoot(Absolute(p!))).OfType<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(folder, new TitleDbIndexStore(roots), roots);
    }

    private static string Absolute(string path) => Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
        : throw new InvalidDataException("Expected absolute path.");

    private static CatalogView ReadView(Context context, CancellationToken token)
    {
        var sources = Enum.GetValues<TitleDbRegion>().Select(context.Store.Load).OfType<TitleDbSnapshot>().ToArray();
        token.ThrowIfCancellationRequested();
        if (context.Folder is not { } folder) return new(sources, [], new Dictionary<string, int>(), false);
        var discovered = new NxEmuFolderCatalogService().Read(folder, []);
        var manual = new NxEmuFolderMappingStore().Load(folder);
        var evidence = new SharedGameCatalogStore(context.ProtectedRoots).Load();
        var local = new SharedGameIdentityService().Resolve(discovered.Games.Select(g => g.GameName), evidence, manual);
        var rows = TitleDbRegionalCoverage.Analyze(sources, local, manual);
        var counts = discovered.Games.GroupBy(g => g.GameName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        token.ThrowIfCancellationRequested();
        return new(sources, rows, counts, true);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _ready = true;
        await LoadAsync();
    }
    private async void Reload_Click(object sender, RoutedEventArgs e) => await LoadAsync();
    private async void RefreshBr_Click(object sender, RoutedEventArgs e) => await ConfirmRefresh(TitleDbRegion.Brazil);
    private async void RefreshUs_Click(object sender, RoutedEventArgs e) => await ConfirmRefresh(TitleDbRegion.UnitedStates);
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_operation is null) return;
        e.Cancel = true;
        _closing = true;
        _operation.Cancel();
    }

    private async Task ConfirmRefresh(TitleDbRegion region)
    {
        if (_operation is not null) return;
        if (MessageBox.Show(this, F("Confirm", RegionLabel(region)), T("Title"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await LoadAsync(region);
    }

    private async Task LoadAsync(TitleDbRegion? refresh = null)
    {
        if (_operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        var token = cancellation.Token;
        SetBusy(true);
        StatusText.Text = refresh is null ? T("Loading") : T("Downloading");
        try
        {
            var view = await Task.Run(async () =>
            {
                var context = ReadContext();
                if (refresh is { } region)
                {
                    using var provider = new TitleDbMetadataProvider();
                    await context.Store.RefreshAsync(provider, region, true, token).ConfigureAwait(false);
                }
                return ReadView(context, token);
            }, token);
            if (!token.IsCancellationRequested) Present(view);
            StatusText.Text = token.IsCancellationRequested ? T("Canceled") : T("ReadOnly");
        }
        catch (OperationCanceledException) { StatusText.Text = T("Canceled"); }
        catch (Exception ex)
        {
            // Never present stale results as a successful refresh; the store protects prior indices.
            _rows = []; _sources = [];
            SummaryText.Text = ""; IndexText.Text = "";
            ApplyFilter();
            StatusText.Text = T("Error") + " " + ex.Message;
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
        RefreshBr.IsEnabled = RefreshUs.IsEnabled = ReloadButton.IsEnabled = !busy;
        SearchBox.IsEnabled = StateFilter.IsEnabled = GameList.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
    }

    private void Present(CatalogView view)
    {
        _sources = view.Sources;
        var loadedIcons = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        _rows = view.Rows.Select(row =>
        {
            var id = row.State == TitleDbCoverageState.Existing ? row.Local.TitleId : null;
            BitmapSource? icon = null;
            if (id is not null)
            {
                if (!loadedIcons.TryGetValue(id, out icon) && loadedIcons.Count < 128)
                {
                    icon = SharedGameIconCache.Load(id, []);
                    loadedIcons[id] = icon;
                }
            }
            var identifier = id ?? (row.DistinctIds == 1 ? row.Candidates[0].Game.TitleId : F("Ids", row.DistinctIds));
            var status = row.State == TitleDbCoverageState.NoMatch && _sources.Length == 0 ? T("NotSearched") : T(row.State.ToString());
            return new DisplayRow(row, row.Local.GameName, identifier, status, icon);
        }).ToArray();
        int Count(TitleDbCoverageState state) => view.Rows.Where(r => r.State == state).Sum(r => view.Counts[r.Local.GameName]);
        SummaryText.Text = view.HasFolder ? F("Summary", view.Counts.Values.Sum(), Count(TitleDbCoverageState.Existing),
            Count(TitleDbCoverageState.UniqueCandidate), Count(TitleDbCoverageState.ReviewRequired), Count(TitleDbCoverageState.NoMatch)) : T("NoFolder");
        IndexText.Text = _sources.Length == 0 ? T("NoIndex") : string.Join("\n", _sources.Select(s =>
            F("Index", RegionLabel(s.Region), s.Games.Select(g => g.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count(), s.RetrievedUtc.LocalDateTime.ToString("g"))));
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
        var visible = _rows.Where(r => (state is null || r.Row.State == state) && (term.Length == 0 || Match(r.Name) ||
            Match(r.Row.Local.TitleId) || r.Row.Candidates.Any(c => Match(c.Game.Name) || Match(c.Game.TitleId)))).ToArray();
        GameList.ItemsSource = visible;
        VisibleText.Text = F("Visible", visible.Length, _rows.Length);
        GameList.SelectedItem = visible.FirstOrDefault(r => r.Name == selected) ?? visible.FirstOrDefault();
        if (visible.Length == 0) DetailText.Text = T("Select");
    }

    private void Game_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (GameList.SelectedItem is not DisplayRow item) { DetailText.Text = T("Select"); return; }
        var row = item.Row;
        var details = new List<string> { item.Name, item.Status, item.Identifier, T("LocalState_" + row.Local.State) };
        var candidates = row.Candidates;
        if (row.State == TitleDbCoverageState.Existing && row.Local.TitleId is { } id)
            candidates = _sources.SelectMany(s => s.FindByTitleId(id).Select(g => new RegionalTitleDbCandidate(s.Region, g))).ToArray();
        if (candidates.Count > 0)
        {
            details.Add(F("CandidateSummary", candidates.Select(c => c.Game.TitleId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                candidates.Select(c => (c.Game.TitleId, c.Game.SourceRecordId)).Distinct().Count()));
            foreach (var candidate in candidates.Take(100))
                details.Add($"{RegionLabel(candidate.Region)} · {candidate.Game.Name}\n{candidate.Game.TitleId} · NSU {candidate.Game.SourceRecordId}\n" +
                    T(candidate.Game.IsDemo switch { true => "Demo", false => "NotDemo", _ => "DemoUnknown" }));
            if (candidates.Count > 100) details.Add(F("More", candidates.Count - 100));
        }
        if (row.Local.Evidence.Count > 0)
            details.Add(T("Evidence") + "\n" + string.Join("\n", row.Local.Evidence.Take(20).Select(e => $"{e.TitleId} · {e.Name} · {e.Kind}")));
        DetailText.Text = string.Join("\n\n", details);
    }
}
