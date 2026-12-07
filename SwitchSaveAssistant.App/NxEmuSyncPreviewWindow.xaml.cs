using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using SwitchSaveAssistant.App.Localization;
using SwitchSaveAssistant.Core.Emulators;
using SwitchSaveAssistant.Core.Models;

namespace SwitchSaveAssistant.App;

public partial class NxEmuSyncPreviewWindow : Window
{
    private readonly Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> _build;
    private readonly INxEmuSyncLab? _lab;
    private readonly NxEmuRealSync? _real;
    private readonly Func<NxEmuFolderSyncPlan, CancellationToken, NxEmuFolderSyncPlan>? _resolveRestore;
    internal bool ExecutionAttempted => _executionUsed;
    private bool _executionUsed;
    private CancellationTokenSource? _running;
    private NxEmuFolderSyncPlan? _plan;

    public NxEmuSyncPreviewWindow(string game, string player, string titleId,
        Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> build)
        : this(game, player, titleId, build, null) { }

    internal NxEmuSyncPreviewWindow(string game, string player, string titleId,
        Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> build, INxEmuSyncLab? lab, NxEmuRealSync? real = null,
        Func<NxEmuFolderSyncPlan, CancellationToken, NxEmuFolderSyncPlan>? resolveRestore = null)
    {
        if (lab is not null && real is not null) throw new ArgumentException("Lab and real modes are mutually exclusive.");
        _build = real is null ? build : real.Build;
        _lab = lab;
        _real = real;
        _resolveRestore = resolveRestore;
        InitializeComponent();
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 24);
        Height = Math.Min(Height, MaxHeight);
        GameText.Text = game;
        IdentityText.Text = LocalizationService.Format("Preview_ProfileValue", player) + " · " + titleId;
        if (_lab is not null)
        {
            Title = T(_lab.IsValidSaveLab ? "Nx_ValidLabTitle" : "Nx_LabTitle");
            HintText.Text = LocalizationService.Format(_lab.IsValidSaveLab ? "Nx_ValidLabHint" : "Nx_LabHint", _lab.Root);
            Recheck.Visibility = Visibility.Collapsed;
            ExecuteButton.Visibility = Visibility.Visible;
            if (_lab.IsValidSaveLab) ExecuteButton.Content = T("Nx_ValidLabExecute");
            LabBackupsButton.Visibility = Visibility.Visible;
        }
        else if (_real is not null)
        {
            Title = T("Nx_RealTitle");
            HintText.Text = T("Nx_RealHint");
            ExecuteButton.Content = T("Nx_RealExecute");
            ExecuteButton.Visibility = LabBackupsButton.Visibility = Visibility.Visible;
            LabBackupsButton.IsEnabled = true;
        }
    }

    private static string T(string key) => LocalizationService.Get(key);
    private async void ToFolder_Click(object sender, RoutedEventArgs e) => await Simulate(NxEmuFolderSyncDirection.NxEmuToFolder);
    private async void ToNx_Click(object sender, RoutedEventArgs e) => await Simulate(NxEmuFolderSyncDirection.FolderToNxEmu);
    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (_plan is { } plan) await Simulate(plan.Direction, plan);
    }
    private void LabBackups_Click(object sender, RoutedEventArgs e)
    {
        if (_running is not null) return;
        if (_real is { } real)
        {
            var center = new SafetyBackupsWindow(real.NxRoot, real.FolderRoot, real.BackupRoot, _resolveRestore) { Owner = this };
            center.ShowDialog();
            // A restore invalidates every preview, even if it failed after beginning preparation.
            if (center.NxRestoreAttempted) { _executionUsed = true; _plan = null; Close(); }
        }
        else if (_lab is { } lab && _executionUsed)
            new SafetyBackupsWindow(lab.NxRoot, lab.FolderRoot, lab.BackupRoot) { Owner = this }.ShowDialog();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _running?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_running is not null) { _running.Cancel(); e.Cancel = true; }
    }

    private async Task Simulate(NxEmuFolderSyncDirection direction, NxEmuFolderSyncPlan? previous = null)
    {
        if (_running is not null || _executionUsed) return;
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        _plan = null;
        Report.Clear();
        ToFolder.IsEnabled = ToNx.IsEnabled = Recheck.IsEnabled = CloseButton.IsEnabled = ExecuteButton.IsEnabled = false;
        LabBackupsButton.IsEnabled = false;
        CancelRead.IsEnabled = true;
        Status(T("Common_Verifying"), "TextFillColorSecondaryBrush");
        try
        {
            var plan = await Task.Run(() => _build(direction, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (previous is not null && !NxEmuFolderSyncPlanner.SamePlan(previous, plan))
            {
                Status(T("Nx_PlanChanged"), "SystemFillColorCautionBrush");
                return;
            }
            var report = new StringBuilder();
            report.AppendLine(T("Preview_Source") + ": " + plan.SourcePath);
            report.AppendLine(T("Preview_Destination") + ": " + plan.DestinationPath);
            report.AppendLine("NxEmu layout: " + plan.Layout);
            report.AppendLine("NxEmu ID: " + (plan.NativeId ?? "Device"));
            report.AppendLine("Folder: " + plan.FolderAlias);
            report.AppendLine().AppendLine(LocalizationService.Format("Nx_PlanCounts", plan.SourceManifest.Count,
                plan.DestinationManifest.Count, plan.Changes.Count(c => c.ChangeType == ManifestChangeType.Added),
                plan.Changes.Count(c => c.ChangeType == ManifestChangeType.Modified),
                plan.Changes.Count(c => c.ChangeType == ManifestChangeType.Removed)));
            report.AppendLine().AppendLine(T(_real is null ? "Nx_PlanReplaceHint" : "Nx_RealReplaceHint"));
            foreach (var change in plan.Changes)
                report.AppendLine(T("Nx_Plan" + change.ChangeType) + "  " + change.RelativePath);
            Report.Text = report.ToString();
            _plan = plan;
            Status(plan.Changes.Count == 0 ? T("Preview_NoDifferences") : T(previous is null ? "Nx_PlanReady" : "Nx_PlanUnchanged"),
                "SystemFillColorSuccessBrush");
        }
        catch (OperationCanceledException) { Status(T("Nx_PlanCanceled"), "TextFillColorSecondaryBrush"); }
        catch (Exception ex) { Status(T("Nx_PlanBlocked"), "SystemFillColorCautionBrush"); Report.Text = ex.Message; }
        finally
        {
            _running = null;
            ToFolder.IsEnabled = ToNx.IsEnabled = CloseButton.IsEnabled = true;
            Recheck.IsEnabled = _plan is not null;
            ExecuteButton.IsEnabled = (_lab is not null || _real is not null) && !_executionUsed && _plan is { Changes.Count: > 0 };
            CancelRead.IsEnabled = false;
            LabBackupsButton.IsEnabled = _real is not null || (_lab is not null && _executionUsed);
        }
    }

    private async void Execute_Click(object sender, RoutedEventArgs e)
    {
        var real = _real;
        var lab = _lab;
        if ((lab is null && real is null) || _executionUsed || _running is not null || _plan is not { } plan || plan.Changes.Count == 0) return;
        var confirm = real is not null
            ? LocalizationService.Format("Nx_RealConfirm", plan.SourcePath, plan.DestinationPath, real.BackupRoot, GameText.Text, IdentityText.Text,
                System.IO.Directory.GetParent(plan.Direction == NxEmuFolderSyncDirection.NxEmuToFolder ? real.FolderRoot : real.NxRoot)?.FullName ?? "—")
            : LocalizationService.Format(lab!.IsValidSaveLab ? "Nx_ValidLabConfirm" : "Nx_LabConfirm", plan.SourcePath, plan.DestinationPath);
        if (MessageBox.Show(this, confirm, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _executionUsed = true; // Require a new preview window; isolated sessions retain their own durable claim.
        _plan = null;
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        ToFolder.IsEnabled = ToNx.IsEnabled = Recheck.IsEnabled = CloseButton.IsEnabled = ExecuteButton.IsEnabled = false;
        CancelRead.IsEnabled = true;
        Status(T(real is not null ? "Nx_RealRunning" : "Nx_LabRunning"), "TextFillColorSecondaryBrush");
        try
        {
            // Execute revalidates the approved plan and payloads; never report cancellation after a verified commit.
            var result = await Task.Run(() => real is not null ? real.Execute(plan, cancellation.Token) : lab!.Execute(plan, cancellation.Token));
            Status(T(result.Changed ? (real is not null ? "Nx_RealDone" : "Nx_LabDone") : "Preview_NoDifferences"), "SystemFillColorSuccessBrush");
            if (result.Changed)
                Report.AppendText(Environment.NewLine + Environment.NewLine + LocalizationService.Format(real is not null ? "Nx_RealResult" : lab!.IsValidSaveLab ? "Nx_ValidLabResult" : "Nx_LabResult", result.FileCount,
                    result.BackupPath!, result.WorkspacePath!));
        }
        catch (OperationCanceledException)
        {
            Status(T(real is not null ? "Nx_RealCanceled" : "Nx_LabCanceled"), "TextFillColorSecondaryBrush");
        }
        catch (NxEmuFolderSyncExecutionException ex)
        {
            Status(T(real is not null ? (ex.RecoveryRequired ? "Nx_RealRecovery" : ex.DestinationRestored ? "Nx_RealRestored" : "Nx_RealFailed") : (ex.RecoveryRequired ? "Nx_LabRecovery" : ex.DestinationRestored ? (lab!.IsValidSaveLab ? "Nx_ValidLabRestored" : "Nx_LabRestored") : "Nx_LabFailed")),
                "SystemFillColorCautionBrush");
            Report.AppendText(Environment.NewLine + ex.Message + Environment.NewLine + ex.BackupPath + Environment.NewLine + ex.WorkspacePath);
        }
        catch (Exception ex)
        {
            Status(T(real is not null ? "Nx_RealFailed" : "Nx_LabFailed"), "SystemFillColorCautionBrush");
            Report.AppendText(Environment.NewLine + ex.Message);
        }
        finally
        {
            _running = null;
            CancelRead.IsEnabled = false;
            CloseButton.IsEnabled = true;
            LabBackupsButton.IsEnabled = true;
            // Keep the final result visible. One execution per isolated session.
            Report.ScrollToEnd();
        }
    }

    private void Status(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }
}
