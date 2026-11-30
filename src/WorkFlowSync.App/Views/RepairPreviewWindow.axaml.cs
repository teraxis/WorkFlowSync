using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using WorkFlowSync.Core.Execution;
using WorkFlowSync.Core.I18n;

namespace WorkFlowSync.App.Views;

public partial class RepairPreviewWindow : Window
{
    private TargetRepair.Plan? _plan;
    private TargetRebind.Plan? _rebindPlan;
    private bool _isLegacyRecovery;

    public RepairPreviewWindow() => InitializeComponent();

    public static Task<bool> ShowAsync(Window owner, TargetRebind.Plan plan)
    {
        var window = new RepairPreviewWindow { _rebindPlan = plan };
        window.Title = I18n.T("troubleshoot.rebind_preview_title");
        window.HintText.Text = I18n.T("troubleshoot.rebind_preview_hint");
        window.ExportButton.Content = I18n.T("troubleshoot.export");
        window.CancelButton.Content = I18n.T("common.cancel");
        window.ApplyButton.Content = I18n.T("troubleshoot.apply_rebind");
        window.DuplicateCleanupCheck.IsVisible = false;
        window.ApplyButton.IsEnabled = plan.ActionCount > 0;
        static string Gb(long bytes) => (bytes / 1_000_000_000d).ToString("N2");
        window.SummaryText.Text = I18n.T("troubleshoot.rebind_preview_summary",
            plan.RebindFiles, Gb(plan.RebindBytes), plan.AlreadyMatched,
            plan.SizeMismatches, plan.MissingOnTarget, plan.SkippedNonActive);
        window.RowsText.Text = string.Join(Environment.NewLine, plan.Rows.Take(100)
            .Select(r => $"{r.Action}: {r.Path} ({r.RecordedMtimeUtc:u} → {r.TargetMtimeUtc:u}) {r.Detail}"));
        return window.ShowDialog<bool>(owner);
    }

    public static Task<bool> ShowAsync(Window owner, TargetRepair.Plan plan, bool isLegacyRecovery = false)
    {
        var window = new RepairPreviewWindow { _plan = plan, _isLegacyRecovery = isLegacyRecovery };
        window.Title = I18n.T(isLegacyRecovery ? "troubleshoot.legacy_preview_title" : "repair.preview_title");
        window.HintText.Text = I18n.T(plan.HasWidespreadMappingFailures
            ? "repair.preview_mapping_failure"
            : (isLegacyRecovery ? "troubleshoot.legacy_preview_hint" : "repair.preview_hint"));
        window.ExportButton.Content = I18n.T("troubleshoot.export");
        window.CancelButton.Content = I18n.T("common.cancel");
        window.ApplyButton.Content = I18n.T(isLegacyRecovery ? "troubleshoot.apply_legacy" : "troubleshoot.apply_paths");
        window.DuplicateCleanupCheck.IsVisible = !isLegacyRecovery;
        if (!isLegacyRecovery)
        {
            window.DuplicateCleanupCheck.Content = I18n.T("repair.cleanup_option", plan.RecycleFiles,
                plan.Rows.Count(r => r.Action == "recycle-empty-directory"));
        }
        else
        {
            plan.IncludeDuplicateCleanup = false;
        }
        window.RefreshPlan();
        return window.ShowDialog<bool>(owner);
    }

    private void OnCleanupChanged(object? sender, RoutedEventArgs e)
    {
        if (_plan is null || _isLegacyRecovery) return;
        _plan.IncludeDuplicateCleanup = DuplicateCleanupCheck.IsChecked == true;
        RefreshPlan();
    }

    private void RefreshPlan()
    {
        var plan = _plan;
        if (plan is null) return;
        ApplyButton.IsEnabled = plan.ActionCount > 0 && !plan.HasWidespreadMappingFailures;
        static string Gb(long bytes) => (bytes / 1_000_000_000d).ToString("N2");
        if (_isLegacyRecovery)
        {
            SummaryText.Text = I18n.T("troubleshoot.legacy_preview_summary",
                plan.RenameFiles, Gb(plan.RenameBytes), plan.Conflicts);
        }
        else
        {
            var full = plan.Rows.Count(r => r.OldPath.Length > 260 || r.NewPath.Length > 260);
            var segments240 = plan.Rows.Count(r => r.OldPath.Split('\\').Any(s => System.Text.Encoding.UTF8.GetByteCount(s) > 240));
            var segments200 = plan.Rows.Count(r => r.OldPath.Split('\\').Any(s => System.Text.Encoding.UTF8.GetByteCount(s) > 200));
            SummaryText.Text = I18n.T("repair.preview_summary", plan.KeepFiles, Gb(plan.KeepBytes),
                plan.RenameFiles, Gb(plan.RenameBytes), plan.IncludeDuplicateCleanup ? plan.RecycleFiles : 0,
                Gb(plan.IncludeDuplicateCleanup ? plan.RecycleBytes : 0),
                plan.Conflicts, full, segments240, segments200);
        }
        RowsText.Text = string.Join(Environment.NewLine, plan.Rows.Where(r =>
                plan.IncludeDuplicateCleanup || !TargetRepair.IsCleanupAction(r.Action)).Take(100)
            .Select(r => $"{r.Action}: {r.OldPath} → {r.NewPath} {r.Detail}"));
    }

    private async void OnExport(object? sender, RoutedEventArgs e)
    {
        if (_plan is null && _rebindPlan is null) return;
        var prefix = _rebindPlan is not null ? "rebind" : "repair";
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            SuggestedFileName = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("CSV") { Patterns = new[] { "*.csv" } } },
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            if (_rebindPlan is not null) TargetRebind.WriteCsv(_rebindPlan, path);
            else if (_plan is not null) TargetRepair.WriteCsv(_plan, path);
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
    private void OnApply(object? sender, RoutedEventArgs e) => Close(true);
}
