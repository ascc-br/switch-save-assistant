using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Settings;
using SwitchSaveAssistant.Core.Emulators;
using System.Windows;

namespace SwitchSaveAssistant.App;

public partial class App : Application
{
	protected override void OnStartup(
		StartupEventArgs e
	)
	{
		base.OnStartup(
			e
		);

		var settings =
			new AssistantSettingsService()
				.Load();

		LocalizationService.Apply(
			settings.Language
		);

		AppThemeService.Apply(
			settings.Theme
		);

        // Explicit synthetic-only launch. Do not instantiate the main window or discover real saves.
        if (e.Args.Contains("--nxemu-sync-lab", StringComparer.OrdinalIgnoreCase))
        {
            if (e.Args.Length != 1) { Shutdown(2); return; }
            try
            {
                var lab = NxEmuFolderSyncLab.Create();
                var preview = new NxEmuSyncPreviewWindow(LocalizationService.Get("Nx_LabGame"),
                    NxEmuFolderSyncLab.Player, NxEmuFolderSyncLab.Title, lab.Build, lab)
                {
                    ShowInTaskbar = true,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                MainWindow = preview;
                preview.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, LocalizationService.Get("Nx_LabTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

		var window =
			new MainWindow();

		MainWindow =
			window;

		window.Show();
	}
}
