using Microsoft.Win32;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Profiles;
using System.Windows.Controls;
using System.IO;
using System.Windows;

namespace SwitchSaveAssistant.App;

public partial class NxEmuCatalogWindow : Window
{
    private string? _selection;

    private const string Platform = "NxEmu";
    private readonly PlayerProfileLinkService _links = new();
    private sealed record Row(NxEmuSaveEntry Entry, string? Player, string? PlayerId);

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var row = Catalog.SelectedItem as Row;
        var player = Players.SelectedItem as LogicalPlayerProfile;
        LinkButton.IsEnabled = row?.Entry.NativeId != null && row.PlayerId == null && player != null &&
            !player.Bindings.Any(b => string.Equals(b.Platform, Platform, StringComparison.OrdinalIgnoreCase));
        UnlinkButton.IsEnabled = row?.PlayerId != null;
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        if (Catalog.SelectedItem is not Row row || row.Entry.NativeId is not string id ||
            Players.SelectedItem is not LogicalPlayerProfile player) return;
        try
        {
            _links.Bind(player.Id, new PlayerProfileBinding
            {
                Platform = Platform, NativeId = id, DisplayName = row.Entry.Profile,
                IdentityKind = ProfileIdentityKind.StableId
            });
            await LoadCatalogAsync();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void Unlink_Click(object sender, RoutedEventArgs e)
    {
        if (Catalog.SelectedItem is not Row row || row.PlayerId is not string playerId) return;
        try
        {
            _links.Unbind(playerId, Platform);
            await LoadCatalogAsync();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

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
            var profiles = _links.Load();
            Players.ItemsSource = profiles.Profiles;
            var resolver = new PlayerProfileResolver(profiles);
            Catalog.ItemsSource = entries.Select(entry =>
            {
                var link = entry.NativeId is string id ? resolver.ResolveProviderNativeId(Platform, id) : null;
                return new Row(entry, link?.LogicalPlayerName, link?.LogicalPlayerId);
            }).ToArray();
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
