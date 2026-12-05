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
    private CancellationTokenSource? _running;
    private NxEmuFolderSyncPlan? _plan;

    public NxEmuSyncPreviewWindow(string game, string player, string titleId,
        Func<NxEmuFolderSyncDirection, CancellationToken, NxEmuFolderSyncPlan> build)
    {
        _build = build;
        InitializeComponent();
        MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 24);
        Height = Math.Min(Height, MaxHeight);
        GameText.Text = game;
        IdentityText.Text = LocalizationService.Format("Preview_ProfileValue", player) + " · " + titleId;
    }

    private static string T(string key) => LocalizationService.Get(key);
    private async void ToFolder_Click(object sender, RoutedEventArgs e) => await Simulate(NxEmuFolderSyncDirection.NxEmuToFolder);
    private async void ToNx_Click(object sender, RoutedEventArgs e) => await Simulate(NxEmuFolderSyncDirection.FolderToNxEmu);
    private async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (_plan is { } plan) await Simulate(plan.Direction, plan);
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _running?.Cancel();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_running is not null) { _running.Cancel(); e.Cancel = true; }
    }

    private async Task Simulate(NxEmuFolderSyncDirection direction, NxEmuFolderSyncPlan? previous = null)
    {
        if (_running is not null) return;
        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        _plan = null;
        Report.Clear();
        ToFolder.IsEnabled = ToNx.IsEnabled = Recheck.IsEnabled = CloseButton.IsEnabled = false;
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
            report.AppendLine().AppendLine(T("Nx_PlanReplaceHint"));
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
            CancelRead.IsEnabled = false;
        }
    }

    private void Status(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }
}
