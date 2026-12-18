using System;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

// Bottom-dock panel for offline broken-reference checks, deletion impact, and glTF reimport (Spec 0210 R3).
internal sealed class ProjectIssuesPanel : Border
{
    internal sealed record IssueRow(string Label, string Detail, EntityGuid? NodeGuid, string OwnerPath, bool IsWarning);

    private readonly TextBlock _summary = EditorVisuals.Secondary("Run Check Project to scan asset references.");
    private readonly Button _check = new() { Content = "Check Project", Focusable = false };
    private readonly TextBox _impactInput = new() { PlaceholderText = "Asset GUID or path for deletion impact", MinWidth = 210 };
    private readonly Button _impactRun = new() { Content = "Check Impact", Focusable = false };
    private readonly Button _importGltf = new() { Content = "Import glTF…", Focusable = false };
    private readonly Button _reimportGltf = new() { Content = "Reimport glTF…", Focusable = false };
    private readonly ListBox _list = new() { MinHeight = 90, MaxHeight = 174 };
    private readonly SelectableTextBlock _detail = EditorVisuals.Details("");
    private readonly Button _selectNode = new() { Content = "Select Node", IsEnabled = false };
    private readonly Button _copy = new() { Content = "Copy Diagnostics", IsEnabled = false };
    private readonly TextBlock _notice = EditorVisuals.Secondary("");
    private readonly ObservableCollection<IssueRow> _rows = new();
    private readonly Func<EntityGuid?, string, string> _onSelectNode;
    private ProjectDiagnosticsReport? _report;

    public ProjectIssuesPanel(
        Action onCheck,
        Action<string> onImpact,
        Action<bool> onImportGltf,
        Func<EntityGuid?, string, string> onSelectNode)
    {
        _onSelectNode = onSelectNode;
        IsVisible = false;
        Background = EditorVisuals.Pane;
        BorderBrush = EditorVisuals.Line;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(9, 6);

        AutomationProperties.SetName(_list, "Project asset and reference diagnostics");
        AutomationProperties.SetName(_selectNode, "Select impacted scene node");
        AutomationProperties.SetName(_impactInput, "Asset GUID or path for deletion impact");
        _list.ItemsSource = _rows;
        _list.ItemTemplate = new FuncDataTemplate<IssueRow>((row, _) =>
        {
            if (row is null) return new TextBlock();
            var text = EditorVisuals.Ellipsis(row.Label);
            text.Foreground = row.IsWarning ? EditorVisuals.Warning : EditorVisuals.ErrorText;
            return text;
        }, supportsRecycling: false);

        _list.SelectionChanged += (_, _) => DisplaySelection();
        _list.DoubleTapped += (_, _) => SelectCurrentRow();
        _check.Click += (_, _) => onCheck();
        _impactRun.Click += (_, _) =>
        {
            string query = (_impactInput.Text ?? "").Trim();
            if (query.Length == 0) { _notice.Text = "Enter an Asset GUID or relative path first."; return; }
            onImpact(query);
        };
        _importGltf.Click += (_, _) => onImportGltf(false);
        _reimportGltf.Click += (_, _) => onImportGltf(true);
        _selectNode.Click += (_, _) => SelectCurrentRow();
        _copy.Click += async (_, _) =>
        {
            if (_report is null) return;
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null) return;
                await clipboard.SetTextAsync(_report.FormatClipboardText());
                _notice.Text = "Project diagnostics copied.";
            }
            catch (Exception)
            {
                _notice.Text = "Could not copy project diagnostics.";
            }
        };

        var controls = EditorVisuals.Actions(_check, _impactInput, _impactRun, _importGltf, _reimportGltf);
        var detailScroll = EditorVisuals.Scroll(_detail);
        detailScroll.MaxHeight = 105;
        var right = EditorVisuals.Stack(4, detailScroll, EditorVisuals.Actions(_selectNode, _copy), _notice);
        right.Margin = new Thickness(12, 0, 0, 0);
        Child = EditorVisuals.Stack(5,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Project Issues & glTF"), _summary),
            controls,
            EditorVisuals.Columns("*,*", _list, right));
    }

    public void SetBusy(bool busy, string? notice = null)
    {
        _check.IsEnabled = !busy;
        _impactRun.IsEnabled = !busy;
        _importGltf.IsEnabled = !busy;
        _reimportGltf.IsEnabled = !busy;
        if (notice is not null) _notice.Text = notice;
    }

    public void ShowNotice(string text) => _notice.Text = text;

    public void ShowReport(ProjectDiagnosticsReport report, string? notice = null)
    {
        _report = report;
        _rows.Clear();
        foreach (MissingSourceDiagnostic m in report.MissingSources)
        {
            _rows.Add(new IssueRow(
                $"[Missing Source] {m.Type} {m.Root}:{m.Path}",
                $"Missing source file\nAsset GUID: {m.Guid}\nType: {m.Type}\nExpected: {m.ExpectedFile}",
                null, m.Path, IsWarning: false));
        }
        foreach (BrokenReferenceDiagnostic b in report.BrokenReferences)
        {
            string detail = b.DisplayLabel +
                (b.NodeGuid is EntityGuid g ? $"\nNode GUID: {g}" : "") +
                $"\nDetail: {b.Detail}";
            _rows.Add(new IssueRow(b.DisplayLabel, detail, b.NodeGuid, b.OwnerPath, IsWarning: false));
        }
        foreach (ImpactedNodeDiagnostic n in report.ImpactedNodes)
        {
            string detail = n.DisplayLabel +
                (n.NodeGuid is EntityGuid g ? $"\nNode GUID: {g}" : "") +
                $"\nImpact query: {report.ImpactQuery}";
            _rows.Add(new IssueRow(n.DisplayLabel, detail, n.NodeGuid, n.OwnerPath, IsWarning: true));
        }

        _summary.Text = report.Ok
            ? (report.ImpactedNodes.Count > 0 ? $"0 issues · {report.ImpactedNodes.Count} impacted node(s)" : "Healthy · 0 issues")
            : $"{report.IssueCount} issue(s) found";
        _summary.Foreground = report.Ok ? EditorVisuals.Success : EditorVisuals.ErrorText;
        _copy.IsEnabled = true;
        if (_rows.Count > 0) _list.SelectedIndex = 0;
        else DisplaySelection();
        if (notice is not null) _notice.Text = notice;
    }

    private void SelectCurrentRow()
    {
        if (_list.SelectedItem is not IssueRow row) return;
        _notice.Text = _onSelectNode(row.NodeGuid, row.OwnerPath);
    }

    private void DisplaySelection()
    {
        var row = _list.SelectedItem as IssueRow;
        _detail.Text = row?.Detail ?? (_report is { Ok: true } ? "No missing sources or broken references." : "");
        _selectNode.IsEnabled = row?.NodeGuid is not null;
    }
}
