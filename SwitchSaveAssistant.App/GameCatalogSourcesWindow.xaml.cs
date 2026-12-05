using System.Diagnostics;
using System.Windows;
using SwitchSaveAssistant.App.Localization;

namespace SwitchSaveAssistant.App;

internal enum GameCatalogSourceAction { None, RefreshBoth, RefreshBrazil, RefreshUnitedStates, Import }

public partial class GameCatalogSourcesWindow : Window
{
    internal GameCatalogSourceAction Action { get; private set; }

    public GameCatalogSourcesWindow(string indexSummary)
    {
        InitializeComponent();
        IndexSummary.Text = indexSummary;
    }

    private void Select(GameCatalogSourceAction action)
    {
        Action = action;
        DialogResult = true;
    }

    private void RefreshBoth_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshBoth);
    private void RefreshBrazil_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshBrazil);
    private void RefreshUnitedStates_Click(object sender, RoutedEventArgs e) => Select(GameCatalogSourceAction.RefreshUnitedStates);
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
