using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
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

// Bottom-dock panel for asset references, glTF reimport, and structured script/Playtest diagnostics (Spec 0210 R3, Spec 0223 R3).
internal sealed class ProjectIssuesPanel : Border
{
    internal sealed record IssueRow(
        string Label,
        string Detail,
        EntityGuid? NodeGuid,
        string OwnerPath,
        bool IsWarning,
        string? SourceFilePath = null,
        string? CopyLocation = null);

    private readonly TextBlock _summary = EditorVisuals.Secondary("Run Check Project to scan asset references.");
    private readonly TextBlock _timingSummary = EditorVisuals.Secondary("");
    private readonly Button _check = new() { Content = "Check Project", Focusable = false };
    private readonly TextBox _impactInput = new() { PlaceholderText = "Asset GUID or path for deletion impact", MinWidth = 210 };
    private readonly Button _impactRun = new() { Content = "Check Impact", Focusable = false };
    private readonly Button _importGltf = new() { Content = "Import glTF…", Focusable = false };
    private readonly Button _reimportGltf = new() { Content = "Reimport glTF…", Focusable = false };
    private readonly ListBox _list = new() { MinHeight = 90, MaxHeight = 174 };
    private readonly SelectableTextBlock _detail = EditorVisuals.Details("");
    private readonly Button _selectNode = new() { Content = "Select Node", IsEnabled = false };
    private readonly Button _openFile = new() { Content = "Open File", IsEnabled = false };
    private readonly Button _copyLocation = new() { Content = "Copy file:line", IsEnabled = false };
    private readonly Button _copy = new() { Content = "Copy Diagnostics", IsEnabled = false };
    private readonly TextBlock _notice = EditorVisuals.Secondary("");
    private readonly ObservableCollection<IssueRow> _rows = new();
    private readonly Func<EntityGuid?, string, string> _onSelectNode;
    private ProjectDiagnosticsReport? _report;
    private IReadOnlyList<ScriptDiagnostic> _scriptDiagnostics = Array.Empty<ScriptDiagnostic>();
    private ProjectIterationReport? _iterationReport;
    private string? _projectRoot;

    public int TotalIssueCount =>
        (_report?.IssueCount ?? 0) + _scriptDiagnostics.Count(d => !d.IsWarning);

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

        AutomationProperties.SetName(_list, "Project asset and script diagnostics");
        AutomationProperties.SetName(_selectNode, "Select impacted scene node");
        AutomationProperties.SetName(_openFile, "Open diagnostic source file");
        AutomationProperties.SetName(_copyLocation, "Copy file and line location");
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
        _list.DoubleTapped += (_, _) => ActivateCurrentRow();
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
        _openFile.Click += (_, _) => OpenCurrentRowFile();
        _copyLocation.Click += async (_, _) =>
        {
            if (_list.SelectedItem is not IssueRow row || string.IsNullOrWhiteSpace(row.CopyLocation)) return;
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null) return;
                await clipboard.SetTextAsync(row.CopyLocation);
                _notice.Text = "Location copied: " + row.CopyLocation;
            }
            catch (Exception)
            {
                _notice.Text = "Could not copy location.";
            }
        };
        _copy.Click += async (_, _) =>
        {
            string text = FormatAllDiagnosticsForClipboard();
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null) return;
                await clipboard.SetTextAsync(text);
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
        var right = EditorVisuals.Stack(4, detailScroll, EditorVisuals.Actions(_selectNode, _openFile, _copyLocation, _copy), _notice);
        right.Margin = new Thickness(12, 0, 0, 0);
        var headerRight = EditorVisuals.Actions(_timingSummary, _summary);
        Child = EditorVisuals.Stack(5,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Project Issues, Scripts & glTF"), headerRight),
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
        RebuildRows(notice);
    }

    public void ShowScriptDiagnostics(
        IReadOnlyList<ScriptDiagnostic> diagnostics,
        ProjectIterationReport? iterationReport,
        string? projectRoot,
        string? notice = null)
    {
        _scriptDiagnostics = diagnostics;
        if (iterationReport is not null) _iterationReport = iterationReport;
        if (!string.IsNullOrWhiteSpace(projectRoot)) _projectRoot = projectRoot;
        RebuildRows(notice);
    }

    private void RebuildRows(string? notice)
    {
        _rows.Clear();
        foreach (ScriptDiagnostic s in _scriptDiagnostics)
        {
            var detail = new StringBuilder();
            detail.Append(s.DisplayLabel);
            if (!string.IsNullOrWhiteSpace(s.FilePath)) detail.Append("\nFile: ").Append(s.ClipboardFileLine);
            detail.Append("\nKind: ").Append(s.Kind).Append(" (").Append(s.Severity).Append(')');
            if (!string.IsNullOrWhiteSpace(s.RawLine)) detail.Append("\nRaw: ").Append(s.RawLine);
            _rows.Add(new IssueRow(
                s.DisplayLabel,
                detail.ToString(),
                null,
                s.FilePath ?? "",
                IsWarning: s.IsWarning,
                SourceFilePath: s.FilePath,
                CopyLocation: s.ClipboardFileLine));
        }
        if (_report is not null)
        {
            foreach (MissingSourceDiagnostic m in _report.MissingSources)
            {
                _rows.Add(new IssueRow(
                    $"[Missing Source] {m.Type} {m.Root}:{m.Path}",
                    $"Missing source file\nAsset GUID: {m.Guid}\nType: {m.Type}\nExpected: {m.ExpectedFile}",
                    null, m.Path, IsWarning: false));
            }
            foreach (BrokenReferenceDiagnostic b in _report.BrokenReferences)
            {
                string detail = b.DisplayLabel +
                    (b.NodeGuid is EntityGuid g ? $"\nNode GUID: {g}" : "") +
                    $"\nDetail: {b.Detail}";
                _rows.Add(new IssueRow(b.DisplayLabel, detail, b.NodeGuid, b.OwnerPath, IsWarning: false));
            }
            foreach (ImpactedNodeDiagnostic n in _report.ImpactedNodes)
            {
                string detail = n.DisplayLabel +
                    (n.NodeGuid is EntityGuid g ? $"\nNode GUID: {g}" : "") +
                    $"\nImpact query: {_report.ImpactQuery}";
                _rows.Add(new IssueRow(n.DisplayLabel, detail, n.NodeGuid, n.OwnerPath, IsWarning: true));
            }
        }

        _timingSummary.Text = _iterationReport is not null ? _iterationReport.FormatTimingSummary() + " ·" : "";
        int errors = TotalIssueCount;
        int warnings = _scriptDiagnostics.Count(d => d.IsWarning);
        if (errors == 0 && warnings == 0)
        {
            int impacted = _report?.ImpactedNodes.Count ?? 0;
            _summary.Text = impacted > 0 ? $"0 issues · {impacted} impacted node(s)" : "Healthy · 0 issues";
            _summary.Foreground = EditorVisuals.Success;
        }
        else if (errors == 0)
        {
            _summary.Text = $"{warnings} script warning(s)";
            _summary.Foreground = EditorVisuals.Warning;
        }
        else
        {
            _summary.Text = warnings > 0 ? $"{errors} error(s), {warnings} warning(s)" : $"{errors} issue(s) found";
            _summary.Foreground = EditorVisuals.ErrorText;
        }

        _copy.IsEnabled = _report is not null || _scriptDiagnostics.Count > 0 || _iterationReport is not null;
        if (_rows.Count > 0) _list.SelectedIndex = 0;
        else DisplaySelection();
        if (notice is not null) _notice.Text = notice;
    }

    private void ActivateCurrentRow()
    {
        if (_list.SelectedItem is not IssueRow row) return;
        if (row.NodeGuid is not null) SelectCurrentRow();
        else if (!string.IsNullOrWhiteSpace(row.SourceFilePath)) OpenCurrentRowFile();
    }

    private void SelectCurrentRow()
    {
        if (_list.SelectedItem is not IssueRow row) return;
        _notice.Text = _onSelectNode(row.NodeGuid, row.OwnerPath);
    }

    private void OpenCurrentRowFile()
    {
        if (_list.SelectedItem is not IssueRow row) return;
        if (!ProjectPlaytestModel.TryResolveProjectSourcePath(row.SourceFilePath, _projectRoot, out string fullPath))
        {
            _notice.Text = "Source file is outside the project directory or does not exist.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            _notice.Text = "Opened " + System.IO.Path.GetFileName(fullPath);
        }
        catch (Exception e)
        {
            _notice.Text = "Could not open file: " + e.Message;
        }
    }

    private string FormatAllDiagnosticsForClipboard()
    {
        var sb = new StringBuilder();
        if (_iterationReport is not null) sb.AppendLine(_iterationReport.FormatTimingSummary());
        foreach (ScriptDiagnostic s in _scriptDiagnostics)
            sb.AppendLine(s.DisplayLabel + (string.IsNullOrWhiteSpace(s.FilePath) ? "" : " @ " + s.ClipboardFileLine));
        if (_report is not null) sb.Append(_report.FormatClipboardText());
        return sb.ToString().Trim();
    }

    private void DisplaySelection()
    {
        var row = _list.SelectedItem as IssueRow;
        _detail.Text = row?.Detail ?? (TotalIssueCount == 0 ? "No missing sources, broken references, or script errors." : "");
        _selectNode.IsEnabled = row?.NodeGuid is not null;
        _openFile.IsEnabled = row is not null &&
            ProjectPlaytestModel.TryResolveProjectSourcePath(row.SourceFilePath, _projectRoot, out _);
        _copyLocation.IsEnabled = !string.IsNullOrWhiteSpace(row?.CopyLocation);
    }
}
