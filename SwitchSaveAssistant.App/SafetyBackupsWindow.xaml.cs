using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Backups;
using SwitchSaveAssistant.Core.Emulators;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace SwitchSaveAssistant.App;

public partial class SafetyBackupsWindow : Window
{
	private readonly SafetyBackupCatalogService
		_catalog =
			new();

	private readonly SafetyBackupRestoreService
		_restore =
			new();

	private List<BackupRow>
		_rows =
			new();

    private readonly (string Nx, string Folder, string Backup)? _nxScope;
    private bool _loadingNx;

    internal SafetyBackupsWindow(string nxRoot, string folderRoot, string backupRoot) : this()
    {
        _nxScope = (nxRoot, folderRoot, backupRoot);
        Title = LocalizationService.Get("Backups_NxTitle");
        HeaderTitle.Text = Title;
        RestoreButton.Visibility = Visibility.Collapsed;
        OpenFolderButton.IsEnabled = Directory.Exists(backupRoot);
    }

	public SafetyBackupsWindow()
	{
		InitializeComponent();

		Loaded +=
			(_, _) =>
				RefreshList();
	}

	private void Refresh_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		RefreshList();
	}

	private void RefreshList()
	{
        if (_nxScope is not null) { _ = RefreshNxAsync(); return; }
		var entries =
			_catalog.List();

		_rows =
			entries
				.Select(
					entry =>
						new BackupRow(
							entry
						)
				)
				.ToList();

		BackupsGrid.ItemsSource =
			_rows;

		var restorable =
			_rows.Count(
				row =>
					row.Entry.IsRestorable
			);

		var legacy =
			_rows.Count -
			restorable;

		SummaryText.Text =
			LocalizationService.Format("Backups_SummaryTotal", _rows.Count) +
			LocalizationService.Format("Backups_SummaryRestorable", restorable) +
			LocalizationService.Format("Backups_SummaryLegacy", legacy);

		FooterText.Text =
			LocalizationService.Format("Backups_FolderPath", _catalog.DefaultRoot);

		UpdateSelection();
	}

    private async Task RefreshNxAsync()
    {
        if (_loadingNx || _nxScope is not { } scope) return;
        _loadingNx = true;
        RefreshButton.IsEnabled = false;
        OpenFolderButton.IsEnabled = false;
        _rows = [];
        BackupsGrid.ItemsSource = _rows;
        UpdateSelection();
        FooterText.Text = LocalizationService.Format("Backups_FolderPath", scope.Backup);
        SummaryText.Text = LocalizationService.Get("Backups_Loading");
        try
        {
            // Do not create a backup root merely by opening the window. Absence is not a clean scan.
            if (!Directory.Exists(scope.Backup))
            {
                SummaryText.Text = LocalizationService.Get("Backups_NxMissingRoot");
                return;
            }
            var entries = await Task.Run(() => _catalog.ListNxEmu(scope.Nx, scope.Folder, scope.Backup));
            _rows = entries.Select(record => new BackupRow(record)).ToList();
            BackupsGrid.ItemsSource = _rows;
            var pending = entries.Count(r => r.Transaction.State is not (NxEmuRecoveryState.RecordedCompleted or
                NxEmuRecoveryState.RecordedRolledBack or NxEmuRecoveryState.RecordedAborted));
            SummaryText.Text = LocalizationService.Format("Backups_NxSummary", entries.Count, pending,
                entries.Count(r => r.Integrity == NxEmuBackupIntegrity.Verified));
            OpenFolderButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            SummaryText.Text = LocalizationService.Get("Common_Error");
            StatusText.Text = ex.Message;
        }
        finally { _loadingNx = false; RefreshButton.IsEnabled = true; }
    }

	private void BackupsGrid_SelectionChanged(
		object sender,
		SelectionChangedEventArgs e
	)
	{
		UpdateSelection();
	}

	private void UpdateSelection()
	{
		if (BackupsGrid.SelectedItem
			is not BackupRow row)
		{
			DetailsText.Text =
				LocalizationService.Get("Backups_SelectBackup");

			StatusText.Text =
				LocalizationService.Get("Backups_NoneSelected");

			RestoreButton.IsEnabled =
				false;

			OpenSelectedButton.IsEnabled =
				false;

			return;
		}

        if (row.Nx is { } nx)
        {
            DetailsText.Text = nx.Transaction.Id + "\n" + row.Status + "\n\n" +
                (nx.Plan is { } p ? p.TitleId + " / " + p.FolderAlias + "\n" + p.Direction + "\n" +
                    LocalizationService.Format("Emulator_DestinationBlock", p.DestinationPath) + "\n\n" : "") +
                (nx.BackupPath is { } path ? LocalizationService.Format("Backups_BackupBlock", path) +
                    LocalizationService.Format("Backups_FilesLine", nx.FileCount) +
                    LocalizationService.Format("Backups_SizeLine", FormatBytes(nx.TotalBytes)) : "") + "\n" + nx.Transaction.Detail;
            StatusText.Text = LocalizationService.Get("Backups_NxReadOnly");
            RestoreButton.IsEnabled = false;
            OpenSelectedButton.IsEnabled = nx.BackupPath is not null;
            return;
        }
		var entry =
			row.Entry;

		DetailsText.Text =
			LocalizationService.Format("Backups_GameLine", entry.GameName) +
			LocalizationService.Format("Backups_ProfileLine", entry.ProfileName) +
			LocalizationService.Format("Backups_DateLine", entry.CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")) +
			LocalizationService.Format("Backups_DestinationLine", entry.DestinationSide) +
			LocalizationService.Format("Backups_FilesLine", entry.FileCount) +
			LocalizationService.Format("Backups_SizeLine", FormatBytes(entry.TotalBytes)) +
			LocalizationService.Format("Backups_BackupBlock", entry.BackupPayloadPath) +
			(
				entry.OriginalDestinationPath is null
					? LocalizationService.Get("Backups_OriginalUnknown")
					: LocalizationService.Format("Backups_OriginalBlock", entry.OriginalDestinationPath)
			);

		StatusText.Text =
			entry.IsRestorable
				? LocalizationService.Get("Backups_RestorableDetail")
				: LocalizationService.Get("Backups_LegacyDetail");

		RestoreButton.IsEnabled =
			entry.IsRestorable;

		OpenSelectedButton.IsEnabled =
			Directory.Exists(
				entry.BackupPayloadPath
			);
	}

	private async void Restore_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		if (BackupsGrid.SelectedItem
			is not BackupRow row)
		{
			return;
		}

		var entry =
			row.Entry;

		if (_nxScope is not null || !entry.IsRestorable)
		{
			return;
		}

		if (string.Equals(
				entry.DestinationSide,
				"Eden",
				StringComparison.OrdinalIgnoreCase
			) &&
			IsEdenRunning())
		{
			MessageBox.Show(
				this,
				LocalizationService.Get("Backups_CloseEdenRestore"),
				LocalizationService.Get("Emulator_EdenOpenTitle"),
				MessageBoxButton.OK,
				MessageBoxImage.Warning
			);

			return;
		}

		SafetyBackupRestorePlan plan;

		try
		{
			plan =
				_restore.BuildPlan(
					entry
				);
		}
		catch (Exception ex)
		{
			MessageBox.Show(
				this,
				ex.Message,
				LocalizationService.Get("Backups_NotRestorableTitle"),
				MessageBoxButton.OK,
				MessageBoxImage.Warning
			);

			return;
		}

		var preview =
			string.Join(
				"\n",
				plan.Changes
					.Take(
						8
					)
					.Select(
						change =>
							$"• {change.Operation}: {change.RelativePath}"
					)
			);

		if (plan.Changes.Count >
			8)
		{
			preview +=
				LocalizationService.Format("Backups_MoreChanges", plan.Changes.Count - 8);
		}

		var confirmation =
			LocalizationService.Get("Backups_RestoreQuestion") +
			LocalizationService.Format("Backups_GameLine", entry.GameName) +
			LocalizationService.Format("Backups_ProfileLine", entry.ProfileName) +
			LocalizationService.Format("Backups_BackupDateLine", entry.CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")) +
			LocalizationService.Format("Emulator_DestinationBlock", entry.OriginalDestinationPath ?? string.Empty) + "\n\n" +
			LocalizationService.Format("Backups_PlannedChangesLine", plan.Changes.Count) +
			(
				string.IsNullOrWhiteSpace(
					preview
				)
					? LocalizationService.Get("Backups_NoDifferencesDetected")
					: preview
			) +
			LocalizationService.Get("Backups_BeforeReplaceRollback");

		if (MessageBox.Show(
				this,
				confirmation,
				LocalizationService.Get("Backups_ConfirmRestoreTitle"),
				MessageBoxButton.YesNo,
				MessageBoxImage.Warning
			) !=
			MessageBoxResult.Yes)
		{
			return;
		}

		RestoreButton.IsEnabled =
			false;

		var rollbackRoot =
			Path.Combine(
				Environment.GetFolderPath(
					Environment.SpecialFolder.LocalApplicationData
				),
				"SwitchSaveAssistant",
				"SafetyBackups",
				"RestoreRollback"
			);

		IProgress<string> progress =
			new Progress<string>(
				message =>
					StatusText.Text =
					LocalizationService.TranslateRuntimeMessage(message)
			);

		try
		{
			var result =
				await Task.Run(
					() =>
						_restore.Execute(
							plan,
							rollbackRoot,
							message =>
								progress.Report(
									message
								)
						)
				);

			var message =
				LocalizationService.Get("Backups_RestoreSuccess") + "\n\n" +
				LocalizationService.Format("Emulator_DestinationBlock", result.DestinationPath) + "\n\n" +
				LocalizationService.Format("Emulator_VerifiedFiles", result.FileCount);

			if (!string.IsNullOrWhiteSpace(
				result.RollbackPath
			))
			{
				message +=
					"\n\n" + LocalizationService.Format("Backups_RollbackBlock", result.RollbackPath);
			}

			MessageBox.Show(
				this,
				message,
				LocalizationService.Get("Backups_RestoreCompletedTitle"),
				MessageBoxButton.OK,
				MessageBoxImage.Information
			);

			RefreshList();
		}
		catch (Exception ex)
		{
			MessageBox.Show(
				this,
				LocalizationService.Get("Backups_RestoreFailedPrefix") + "\n\n" +
				ex.Message,
				LocalizationService.Get("Backups_RestoreFailedTitle"),
				MessageBoxButton.OK,
				MessageBoxImage.Error
			);

			UpdateSelection();
		}
	}

	private void OpenFolder_Click(
		object sender,
		RoutedEventArgs e
	)
	{
        if (_nxScope is { } scope) { OpenExistingNxFolder(scope.Backup); return; }
		OpenExplorer(
			_catalog.DefaultRoot
		);
	}

	private void OpenSelected_Click(
		object sender,
		RoutedEventArgs e
	)
	{
		if (BackupsGrid.SelectedItem
			is BackupRow row)
		{
            if (_nxScope is not null)
            {
                if (row.Nx?.BackupPath is { } path) OpenExistingNxFolder(path);
                return;
            }
			OpenExplorer(
				row.Entry.BackupPayloadPath
			);
		}
	}

	private void OpenExistingNxFolder(string path)
	{
        try
        {
            NxEmuFolderSyncExecutor.SafeRoot(path);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/n,\"{path}\"", UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

	private static void OpenExplorer(
		string path
	)
	{
		Directory.CreateDirectory(
			path
		);

		Process.Start(
			new ProcessStartInfo
				{
					FileName =
						"explorer.exe",

					Arguments =
						$"/n,\"{path}\"",

					UseShellExecute =
						true
				}
		);
	}

	private static bool IsEdenRunning()
	{
		try
		{
			return Process
				.GetProcesses()
				.Any(
					process =>
						string.Equals(
							process.ProcessName,
							"eden",
							StringComparison.OrdinalIgnoreCase
						)
				);
		}
		catch
		{
			return false;
		}
	}

	private static string FormatBytes(
		long bytes
	)
	{
		string[] units =
		[
			"B",
			"KB",
			"MB",
			"GB"
		];

		double value =
			bytes;

		var unit =
			0;

		while (value >=
				1024 &&
			unit <
				units.Length -
					1)
		{
			value /=
				1024;

			unit++;
		}

		return unit ==
			0
				? $"{bytes:N0} B"
				: $"{value:N1} {units[unit]}";
	}

	private sealed class BackupRow
	{
		public SafetyBackupEntry Entry
		{
			get;
		}

        internal NxEmuBackupInspection? Nx { get; }

		public string CreatedLocalText =>
            Nx is not null && Entry.CreatedAtUtc == DateTimeOffset.MinValue ? "—" :
			Entry.CreatedAtUtc
				.ToLocalTime()
				.ToString(
					"dd/MM/yyyy HH:mm"
				);

		public string GameName =>
			Entry.GameName;

		public string ProfileName =>
			Entry.ProfileName;

		public string DestinationSide =>
			Entry.DestinationSide;

		public string Status =>
            Nx is { } nx ? LocalizationService.Get("Backups_NxState_" + nx.Transaction.State) + " • " +
                LocalizationService.Get("Backups_NxIntegrity_" + nx.Integrity) :
			Entry.IsRestorable
				? LocalizationService.Get(
					"Backups_StatusRestorable"
				)
				: LocalizationService.Get(
					"Backups_StatusLegacy"
				);

        internal BackupRow(NxEmuBackupInspection nx)
        {
            Nx = nx;
            var id = nx.Transaction.Id;
            var date = id.Length >= 19 && DateTimeOffset.TryParseExact(id[..19], "yyyyMMdd-HHmmss-fff",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var utc)
                ? utc : DateTimeOffset.MinValue;
            var p = nx.Plan;
            var folderPayload = p is null ? null : p.Direction == NxEmuFolderSyncDirection.NxEmuToFolder ? p.DestinationPath : p.SourcePath;
            var game = folderPayload is null ? id : Path.GetFileName(Path.GetDirectoryName(folderPayload)) ?? p!.TitleId;
            Entry = new SafetyBackupEntry(id, date, game, p?.FolderAlias ?? "—",
                p?.Direction.ToString() ?? "—", p is null ? "—" : p.Direction == NxEmuFolderSyncDirection.NxEmuToFolder ? "Folder" : "NxEmu",
                p?.DestinationPath, nx.BackupPath ?? "", "", nx.FileCount, nx.TotalBytes, false, nx.Transaction.State.ToString());
        }

		public BackupRow(
			SafetyBackupEntry entry
		)
		{
			Entry =
				entry;
		}
	}
}






































