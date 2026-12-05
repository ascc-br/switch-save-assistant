using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Settings;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Media;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.App.Updates;

namespace SwitchSaveAssistant.App;

public partial class MainWindow : Window
{
	private readonly AssistantSettingsService
		_settingsService =
			new();

	public MainWindow()
	{
		InitializeComponent();
		Loaded += CheckUpdatesOnStartup;
		Loaded += async (_, _) => await RefreshEmulatorsAsync();
	}

    private async void OpenGameCatalog_Click(object sender, RoutedEventArgs e)
    {
        new GameCatalogWindow { Owner = this }.ShowDialog();
        await RefreshEmulatorsAsync();
    }

	private void OpenProfiles_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		var window =
			new PlayerProfilesWindow
				{
					Owner =
						this
				};

		window.ShowDialog();
	}
	private async void OpenSettings_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		var window =
			new SettingsWindow
				{
					Owner =
						this
				};

		window.ShowDialog();
        _sessionEmulator = null;
        await RefreshEmulatorsAsync();
	}

	private void OpenFolderSwitch_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		var window =
			new FolderSwitchWindow
				{
					Owner =
						this
				};

		window.ShowDialog();
	}

    private IReadOnlyList<EmulatorAvailability> _availability = [];
    private EmulatorAvailability? _selectedEmulator;
    private int _refreshVersion;
    private string? _sessionEmulator;

    private async Task RefreshEmulatorsAsync()
    {
        var version = ++_refreshVersion;
        ChooseEmulatorButton.IsEnabled = OpenEmulatorButton.IsEnabled = false;
        EmulatorStatusGlyph.Text = "…";
        EmulatorStatusGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        EmulatorActionText.Text = LocalizationService.Get("Main_EmulatorChecking");
        OpenEmulatorButton.ToolTip = EmulatorActionText.Text;
        var settings = _settingsService.Load();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var availability = await Task.Run(() => new EmulatorAvailabilityService().Detect(settings, appData));
        if (!IsLoaded || version != _refreshVersion) return;
        _availability = availability;
        _selectedEmulator = EmulatorAvailabilityService.SelectPreferred(_sessionEmulator ?? settings.DefaultEmulator, availability);
        UpdateEmulatorButton();
        ChooseEmulatorButton.IsEnabled = OpenEmulatorButton.IsEnabled = true;
    }

    private static string RootStatus(EmulatorAvailability item) => LocalizationService.Get(item.State switch
    {
        EmulatorRootState.Standard => "Main_EmulatorStandardRoot",
        EmulatorRootState.Configured => "Main_EmulatorConfiguredRoot",
        _ => "Main_EmulatorMissingRoot"
    });

    private static string RootTooltip(EmulatorAvailability item) => item.Root is string root
        ? RootStatus(item) + Environment.NewLine + root : RootStatus(item);

    private static void SetStatusGlyph(TextBlock glyph, EmulatorAvailability item)
    {
        glyph.Text = item.State switch
        {
            EmulatorRootState.Standard => "✔",
            EmulatorRootState.Configured => "✓",
            _ => "⚠"
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, item.IsAvailable
            ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
    }

    private void UpdateEmulatorButton()
    {
        if (_selectedEmulator is not { } item) return;
        SetStatusGlyph(EmulatorStatusGlyph, item);
        EmulatorActionText.Text = LocalizationService.Format("Main_OpenEmulatorFormat", item.Name);
        OpenEmulatorButton.ToolTip = RootTooltip(item);
        AutomationProperties.SetName(OpenEmulatorButton, EmulatorActionText.Text + " — " + RootStatus(item));
    }

    private void ChooseEmulator_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ChooseEmulatorButton, Placement = PlacementMode.Bottom };
        foreach (var item in _availability)
        {
            var glyph = new TextBlock { FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 15 };
            SetStatusGlyph(glyph, item);
            var option = new MenuItem
            {
                Header = item.Name + " — " + RootStatus(item), Icon = glyph, ToolTip = RootTooltip(item),
                FontWeight = item.Name == _selectedEmulator?.Name ? FontWeights.SemiBold : FontWeights.Normal
            };
            option.Click += (_, _) => SelectEmulator(item);
            menu.Items.Add(option);
        }
        ChooseEmulatorButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void SelectEmulator(EmulatorAvailability item)
    {
        try
        {
            _settingsService.Update(settings => settings with { DefaultEmulator = item.Name }, requireValidExisting: true);
            _sessionEmulator = null;
        }
        catch (Exception ex)
        {
            // The module remains usable for this session without overwriting a damaged settings file.
            _sessionEmulator = item.Name;
            MessageBox.Show(this, LocalizationService.Format("Main_EmulatorPreferenceError", ex.Message),
                LocalizationService.Get("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _selectedEmulator = item;
        UpdateEmulatorButton();
    }

    private async void OpenEmulatorFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedEmulator is not { } item) return;
        Window window = item.Name == "NxEmu"
            ? new NxEmuCatalogWindow(item.Root) : new EmulatorFolderWindow();
        window.Owner = this;
        window.ShowDialog();
        await RefreshEmulatorsAsync();
    }

    private async void CheckUpdatesOnStartup(object sender, RoutedEventArgs e)
    {
        Loaded -= CheckUpdatesOnStartup;
        if (!_settingsService.Load().CheckForUpdatesOnStartup) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var result = await AppUpdates.Service.CheckAsync(AppUpdates.CurrentVersion, AppUpdates.PackageKind, timeout.Token);
            if (!IsLoaded || !_settingsService.Load().CheckForUpdatesOnStartup) return;
            AppUpdates.Latest = result.Update;
            if (result.Update is { } update)
            {
                UpdateBannerText.Text = LocalizationService.Format("Updates_Available", update.Version);
                UpdateBanner.Visibility = Visibility.Visible;
            }
        }
        catch (Exception) { /* Startup remains usable offline or when the API is unavailable. */ }
    }
}

