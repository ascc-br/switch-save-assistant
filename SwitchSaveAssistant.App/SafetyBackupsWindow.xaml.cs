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
    private bool _restoringNx;
    private bool _pendingNx = true;
    private readonly NxEmuBackupRestore? _nxRestore;
    internal bool NxRestoreAttempted { get; private set; }

    internal SafetyBackupsWindow(string nxRoot, string folderRoot, string backupRoot,
        Func<NxEmuFolderSyncPlan, CancellationToken, NxEmuFolderSyncPlan>? resolveRestore = null) : this()
    {
        _nxScope = (nxRoot, folderRoot, backupRoot);
        Title = LocalizationService.Get("Backups_NxTitle");
        HeaderTitle.Text = Title;
        if (App.NxEmuRealSyncEnabled && resolveRestore is not null)
            _nxRestore = new NxEmuBackupRestore(nxRoot, folderRoot, backupRoot, resolveRestore);
        RestoreButton.Visibility = _nxRestore is null ? Visibility.Collapsed : Visibility.Visible;
        Closing += (_, e) => { if (_restoringNx) e.Cancel = true; };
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
        if (_loadingNx || _restoringNx || _nxScope is not { } scope) return;
        _pendingNx = true;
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
            _pendingNx = pending != 0;
            SummaryText.Text = LocalizationService.Format("Backups_NxSummary", entries.Count, pending,
                entries.Count(r => r.Integrity == NxEmuBackupIntegrity.Verified));
            OpenFolderButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            SummaryText.Text = LocalizationService.Get("Common_Error");
            StatusText.Text = ex.Message;
        }
        finally { _loadingNx = false; RefreshButton.IsEnabled = true; if (_rows.Count != 0) UpdateSelection(); }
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
                (nx.Plan is { } p ? p.TitleId + " / " + p.FolderAlias + "\n" +
                    (nx.RestoreBackupId is { } rid ? LocalizationService.Format("Backups_NxRestoreFrom", rid) : p.Direction.ToString()) + "\n" +
                    LocalizationService.Format("Emulator_DestinationBlock", p.DestinationPath) + "\n\n" : "") +
                (nx.BackupPath is { } path ? LocalizationService.Format("Backups_BackupBlock", path) +
                    LocalizationService.Format("Backups_FilesLine", nx.FileCount) +
                    LocalizationService.Format("Backups_SizeLine", FormatBytes(nx.TotalBytes)) : "") + "\n" + nx.Transaction.Detail;
            var eligible = _nxRestore is not null && !_loadingNx && !_restoringNx && !_pendingNx && NxEmuBackupRestore.CanRestore(nx);
            StatusText.Text = LocalizationService.Get(eligible ? "Backups_NxRestoreReady" :
                _nxRestore is null ? "Backups_NxReadOnly" : "Backups_NxRestoreBlocked");
            RestoreButton.IsEnabled = eligible;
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

        if (_nxScope is not null)
        {
            if (row.Nx is { } nx) await RestoreNxAsync(row, nx);
            return;
        }
		var entry =
			row.Entry;

		if (!entry.IsRestorable)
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

    private async Task RestoreNxAsync(BackupRow row, NxEmuBackupInspection nx)
    {
        if (_nxRestore is not { } restore || _pendingNx || _loadingNx || _restoringNx || !NxEmuBackupRestore.CanRestore(nx)) return;
        _restoringNx = true;
        // Disable navigation/selection and prevent closing while the worker owns the transaction.
        IsEnabled = false;
        try
        {
            StatusText.Text = LocalizationService.Get("Common_Verifying");
            var plan = await Task.Run(() => restore.Build(nx));
            var p = plan.Transfer;
            if (p.Changes.Count == 0)
            {
                IsEnabled = true;
                MessageBox.Show(this, LocalizationService.Get("Backups_NoDifferencesDetected"), Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var changes = string.Join("\n", p.Changes.Take(8).Select(c =>
                LocalizationService.Get("Nx_Plan" + c.ChangeType) + ": " + c.RelativePath));
            if (p.Changes.Count > 8) changes += LocalizationService.Format("Backups_MoreChanges", p.Changes.Count - 8);
            var scope = _nxScope!.Value;
            var parent = Directory.GetParent(p.Direction == NxEmuFolderSyncDirection.NxEmuToFolder ? scope.Folder : scope.Nx)?.FullName ?? "—";
            var confirmation = LocalizationService.Format("Backups_NxRestoreConfirm", row.GameName,
                p.TitleId + " / " + p.FolderAlias + " / " + p.LogicalPlayerId, row.CreatedLocalText,
                plan.BackupPath, p.DestinationPath, scope.Backup, parent, p.Changes.Count, changes);
            // Re-enable owner for the modal confirmation. The busy flag still rejects nested operations.
            IsEnabled = true;
            if (MessageBox.Show(this, confirmation, LocalizationService.Get("Backups_ConfirmRestoreTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            IsEnabled = false;
            NxRestoreAttempted = true;
            StatusText.Text = LocalizationService.Get("Backups_NxRestoring");
            var result = await Task.Run(() => restore.Execute(plan));
            IsEnabled = true;
            var message = result.Changed ? LocalizationService.Get("Backups_RestoreSuccess") + "\n\n" +
                LocalizationService.Format("Nx_RealResult", result.FileCount, result.BackupPath!, result.WorkspacePath!) :
                LocalizationService.Get("Backups_NoDifferencesDetected");
            MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (NxEmuFolderSyncExecutionException ex)
        {
            IsEnabled = true;
            var status = LocalizationService.Get(ex.RecoveryRequired ? "Nx_RealRecovery" : ex.DestinationRestored ? "Nx_RealRestored" : "Nx_RealFailed");
            MessageBox.Show(this, status + "\n\n" + ex.Message + "\n" + ex.BackupPath + "\n" + ex.WorkspacePath,
                Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            IsEnabled = true;
            MessageBox.Show(this, LocalizationService.Get("Backups_RestoreFailedPrefix") + "\n\n" + ex.Message,
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsEnabled = true;
            _restoringNx = false;
            await RefreshNxAsync();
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






































