using Microsoft.Win32;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using System.IO;
using System.Windows;

namespace SwitchSaveAssistant.App;

public partial class NxEmuCatalogWindow : Window
{
    private string? _selection;

    public NxEmuCatalogWindow() => InitializeComponent();

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = LocalizationService.Get("Nx_Prompt") };
        if (dialog.ShowDialog(this) == true)
        {
            _selection = dialog.FolderName;
            await LoadCatalogAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadCatalogAsync();

    private async Task LoadCatalogAsync()
    {
        if (_selection is not string selection)
            return;

        Actions.IsEnabled = false;
        Catalog.ItemsSource = null;
        RootPath.Text = selection;
        Status.Text = LocalizationService.Get("Common_Verifying");
        try
        {
            var portable = Path.Combine(selection, "user");
            var root = Directory.Exists(Path.Combine(selection, "nand")) ? selection : portable;
            if (!Directory.Exists(Path.Combine(root, "nand", "user", "save")))
            {
                Status.Text = LocalizationService.Get("Nx_Missing");
                return;
            }

            RootPath.Text = root;
            var entries = await Task.Run(() => new NxEmuSaveReader().Read(root));
            Catalog.ItemsSource = entries;
            Status.Text = string.Format(LocalizationService.Get("Nx_Count"), entries.Count);
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
        }
        finally
        {
            Actions.IsEnabled = true;
            RefreshButton.IsEnabled = true;
        }
    }
}
