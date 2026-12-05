using System.Diagnostics;
using System.IO;
using SwitchSaveAssistant.Core.Settings;
using System.Windows;
using System.Windows.Controls;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.App.Localization;

namespace SwitchSaveAssistant.App;

internal enum GameCatalogSourceAction { None, RefreshBoth, RefreshBrazil, RefreshUnitedStates, Import, RomScan, RomFolder }

public partial class GameCatalogSourcesWindow : Window
{
    internal GameCatalogSourceAction Action { get; private set; }

    internal bool ScanSubfolders { get; private set; }
    internal bool EmulatorSettingsChanged { get; private set; }
    private readonly bool _allowRootChanges;

    public GameCatalogSourcesWindow(string indexSummary, bool allowRootChanges)
    {
        _allowRootChanges = allowRootChanges;
        InitializeComponent();
        ChooseEdenRoot.IsEnabled = ChooseNxEmuRoot.IsEnabled = allowRootChanges;
        if (!allowRootChanges) EmulatorRootHelpText.Text = T("EmulatorRootScopedHelp");
        IndexSummary.Text = indexSummary;
        RefreshRomSettings();
        RefreshEmulators();
    }

    private static string T(string key) => LocalizationService.Get("GameCatalog_" + key);
    private readonly AssistantSettingsService _settings = new();

    private void RefreshRomSettings()
    {
        var settings = _settings.Load();
        var toolExists = File.Exists(settings.RomConvertoExecutablePath);
        ToolExpander.IsExpanded = !toolExists;
        ConfiguredToolPanel.Visibility = toolExists ? Visibility.Visible : Visibility.Collapsed;
        ToolStatus.Text = toolExists ? "✓ " + T("ToolSelected") : "⚠ " + T("RomNotConfigured");
        ToolStatus.SetResourceReference(TextBlock.ForegroundProperty, toolExists ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        IncludeSubfolders.IsChecked = settings.RomConvertoIncludeSubfolders;
        RomToolValue.Text = PathStatus(settings.RomConvertoExecutablePath, File.Exists(settings.RomConvertoExecutablePath));
        var accessExists = File.Exists(settings.RomConvertoAccessPath);
        AccessExpander.IsExpanded = !accessExists;
        AccessStatus.Text = accessExists ? "✓ " + T("ToolSelected") : "⚠ " + T("RomNotConfigured");
        AccessStatus.SetResourceReference(TextBlock.ForegroundProperty, accessExists ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        RomAccessValue.Text = string.IsNullOrWhiteSpace(settings.RomConvertoAccessPath)
            ? T("RomAccessDefault") : PathStatus(settings.RomConvertoAccessPath, accessExists);
        RomFolderValue.Text = PathStatus(settings.RomConvertoGameDirectory, Directory.Exists(settings.RomConvertoGameDirectory));
        RomAccessValue.SetResourceReference(TextBlock.ForegroundProperty, accessExists ? "AccentTextFillColorPrimaryBrush" : "SystemFillColorCautionBrush");
        AccessResetButton.IsEnabled = !string.IsNullOrWhiteSpace(settings.RomConvertoAccessPath);
    }

    private static string PathStatus(string? path, bool exists) => string.IsNullOrWhiteSpace(path)
        ? T("RomNotConfigured") : exists ? path : LocalizationService.Format("GameCatalog_RomPathUnavailable", path);

    private void ChangeSettings(Func<AssistantSettings, AssistantSettings> update)
    {
        try { _settings.Update(update, requireValidExisting: true); RefreshRomSettings(); }
        catch (Exception ex) { MessageBox.Show(this, T("Error") + " " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ConfigureTool_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = T("RomSelectTool"), Filter = "RomConverto CLI (*.exe)|*.exe", CheckFileExists = true, RestoreDirectory = true, ClientGuid = new Guid("d879aac4-73b8-40a6-9e37-60b9f7e762a1") };
        var current = _settings.Load().RomConvertoExecutablePath;
        if (File.Exists(current)) dialog.FileName = current!;
        if (dialog.ShowDialog(this) == true) ChangeSettings(s => s with { RomConvertoExecutablePath = dialog.FileName });
    }

    private void ConfigureAccess_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = T("RomConfigureAccess"), Filter = "Access file (*.keys)|*.keys", CheckFileExists = true, RestoreDirectory = true, ClientGuid = new Guid("f2dc740d-583c-4924-a06e-e3d7cfb23c39") };
        var current = _settings.Load().RomConvertoAccessPath;
        if (File.Exists(current)) dialog.FileName = current!;
        if (dialog.ShowDialog(this) == true) ChangeSettings(s => s with { RomConvertoAccessPath = dialog.FileName });
    }

    private void ClearAccess_Click(object sender, RoutedEventArgs e) => ChangeSettings(s => s with { RomConvertoAccessPath = null });

    private void RefreshEmulators()
    {
        var items = new EmulatorAvailabilityService().Detect(_settings.Load(), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        foreach (var item in items)
        {
            var status = item.Name == "Eden" ? EdenStatus : NxEmuStatus;
            var path = item.Name == "Eden" ? EdenPath : NxEmuPath;
            status.Text = (item.IsAvailable ? "✓ " : "⚠ ") + LocalizationService.Get(item.State switch
            {
                EmulatorRootState.Standard => "Main_EmulatorStandardRoot",
                EmulatorRootState.Configured => "Main_EmulatorConfiguredRoot",
                _ => "Main_EmulatorMissingRoot"
            });
            status.SetResourceReference(TextBlock.ForegroundProperty, item.IsAvailable ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
            path.Text = item.Root ?? T("RomNotConfigured");
        }
    }

    private void ChooseEmulatorRoot_Click(object sender, RoutedEventArgs e)
    {
        if (!_allowRootChanges || sender is not Button { Tag: string name } || name is not ("Eden" or "NxEmu")) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("ChooseEmulatorRoot") + " — " + name };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var settings = _settings.Load();
            var root = EmulatorAvailabilityService.ValidateSelection(name, dialog.FolderName, settings,
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), GameCatalogWindow.ReadContextFor(null, true).ProtectedRoots);
            _settings.Update(s => name == "Eden" ? s with { EdenRootPath = root } : s with { NxEmuRootPath = root }, requireValidExisting: true);
            EmulatorSettingsChanged = true;
            RefreshEmulators();
        }
        catch (Exception ex) { MessageBox.Show(this, T("EmulatorRootInvalid") + " " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void AccessHelp_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        T("RomAccessHelp") + "\n\n" + T("RomAccessLocationHelp") + "\n\n" + T("RomDefaultHelp"), Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void ImportHelp_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this, T("ImportHow"), Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void ResultsHelp_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        T("RomWhere"), Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private void OpenImages_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || name is not ("LocalExportedGameIcons" or "GameIcons")) return;
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwitchSaveAssistant", name);
            if (!Directory.Exists(directory)) { MessageBox.Show(this, T("ImageFolderMissing"), Title); return; }
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(this, T("Error") + " " + ex.Message, Title); }
    }

    private void RomFolder_Click(object sender, RoutedEventArgs e)
    {
        ScanSubfolders = IncludeSubfolders.IsChecked == true;
        Select(GameCatalogSourceAction.RomFolder);
    }

    private void Select(GameCatalogSourceAction action)
    {
        Action = action;
        DialogResult = true;
    }

    private void RefreshBoth_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshBoth);
    private void RefreshBrazil_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshBrazil);
    private void RefreshUnitedStates_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshUnitedStates);
    private void RomScan_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RomScan);
    private void Import_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.Import);

    private void GetRomConverto_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://github.com/DevYukine/rom-converto/releases");

    private void ImportGuide_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://github.com/DevYukine/rom-converto/blob/v0.25.0/docs/cli.md");

    private void OpenOfficialPage(string url)
    {
        // Explicit user action opens a fixed official page. Never downloads or runs a binary.
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, LocalizationService.Get("GameCatalog_Error") + " " + ex.Message,
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
