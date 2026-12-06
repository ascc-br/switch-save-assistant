using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Settings;
using SwitchSaveAssistant.Core.Emulators;
using System.Windows;

namespace SwitchSaveAssistant.App;

public partial class App : Application
{
    internal static bool NxEmuRealSyncEnabled { get; private set; }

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

        // Explicit isolated-copy pilot. No normal catalog or configured save roots are loaded.
        if (e.Args.Contains("--nxemu-valid-save-lab", StringComparer.OrdinalIgnoreCase))
        {
            if (e.Args.Length != 2 || !string.Equals(e.Args[0], "--nxemu-valid-save-lab", StringComparison.OrdinalIgnoreCase))
            { Shutdown(2); return; }
            try
            {
                var lab = NxEmuValidSaveLab.Open(e.Args[1]);
                var preview = new NxEmuSyncPreviewWindow(lab.GameName, lab.FolderAlias, lab.TitleId, lab.Build, lab)
                {
                    ShowInTaskbar = true,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen
                };
                MainWindow = preview;
                preview.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, LocalizationService.Get("Nx_ValidLabTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }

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

        // Normal launches enable the reviewed manual workflow. Explicit read-only and
        // unrecognized arguments do not enable writes; old pilot shortcut remains compatible.
        NxEmuRealSyncEnabled = e.Args.Length == 0 ||
            (e.Args.Length == 1 && string.Equals(e.Args[0], "--nxemu-real-sync", StringComparison.OrdinalIgnoreCase));

		var window =
			new MainWindow();

		MainWindow =
			window;

		window.Show();
	}
}
