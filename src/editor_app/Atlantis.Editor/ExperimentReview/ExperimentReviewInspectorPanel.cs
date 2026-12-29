using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.Model.ExperimentReview;
using Atlantis.Editor.UiEditor;
using Atlantis.WebExport.Authoring;

namespace Atlantis.Editor.ExperimentReview;

// Right-hand inspector showing entity protection status, TRS editing (propose vs owner override), diff summary, and Web bridge (Spec 0349 R3).
public sealed class ExperimentReviewInspectorPanel : UserControl
{
    private readonly TextBlock _entityTitle = new() { FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.Ink };
    private readonly TextBlock _entityGuidText = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle };
    private readonly Border _modePillHost = new();
    private readonly TextBlock _policyDetails = new() { FontSize = 11, Foreground = UiEditorTheme.Muted, TextWrapping = TextWrapping.Wrap };

    private readonly TextBox[] _posBoxes = CreateVec3Boxes();
    private readonly TextBox[] _rotBoxes = CreateVec3Boxes();
    private readonly TextBox[] _sclBoxes = CreateVec3Boxes();
    private readonly CheckBox _ownerOverrideCheck = new() { Content = "Owner Override (ApplyHumanEdit)", FontSize = 11, Foreground = UiEditorTheme.WarningText };
    private readonly Button _proposeBtn;
    private readonly Button _humanCommitBtn;

    private readonly TextBlock _diffSummary = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted, TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox _importAsHumanCheck = new() { Content = "Import Web Intent as Owner Edit", FontSize = 11, Foreground = UiEditorTheme.WarningText };
    private readonly Button _exportWebBtn;
    private readonly Button _importIntentBtn;

    private WebObjectMapNode? _currentNode;

    public event Action<string, float[], float[], float[]>? ProposeEditRequested;
    public event Action<string, float[], float[], float[]>? HumanCommitRequested;
    public event Action? ExportWebRequested;
    public event Action<bool>? ImportWebIntentRequested;

    public ExperimentReviewInspectorPanel()
    {
        _proposeBtn = ExperimentReviewTheme.MakeButton("Propose Edit", OnProposeClicked, primary: true,
            tooltip: "Validate and materialize an isolated PENDING candidate via ExperimentWorkspace.ProposeScenePatch");
        _humanCommitBtn = ExperimentReviewTheme.MakeButton("Commit Human Edit", OnHumanCommitClicked,
            tooltip: "Owner-only ApplyHumanEdit advancing vN+1 and invalidating stale candidates");
        _exportWebBtn = ExperimentReviewTheme.MakeButton("Export Web Bundle…", () => ExportWebRequested?.Invoke(),
            tooltip: "Export active version or selected candidate as deterministic glTF 2.0 + static Three.js viewer");
        _importIntentBtn = ExperimentReviewTheme.MakeButton("Import Web Intent…", () => ImportWebIntentRequested?.Invoke(_importAsHumanCheck.IsChecked == true),
            tooltip: "Import atlantis.web_intent/1 JSON through WebIntentImporter + ExperimentWorkspace");

        _ownerOverrideCheck.IsCheckedChanged += (_, _) => UpdateEditButtons();

        var root = new StackPanel { Spacing = 10, Margin = new Thickness(10) };

        // Entity Protection & TRS Card.
        var entityHeader = new StackPanel { Spacing = 3 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(_entityTitle);
        titleRow.Children.Add(_modePillHost);
        entityHeader.Children.Add(ExperimentReviewTheme.MakeSectionHeader("Selected Entity & Protection"));
        entityHeader.Children.Add(titleRow);
        entityHeader.Children.Add(_entityGuidText);
        entityHeader.Children.Add(_policyDetails);
        root.Children.Add(MakeCard(entityHeader));

        var trsBody = new StackPanel { Spacing = 6 };
        trsBody.Children.Add(ExperimentReviewTheme.MakeSectionHeader("Local Transform (TRS)"));
        trsBody.Children.Add(MakeVec3Row("Pos", _posBoxes));
        trsBody.Children.Add(MakeVec3Row("Rot", _rotBoxes));
        trsBody.Children.Add(MakeVec3Row("Scl", _sclBoxes));
        trsBody.Children.Add(_ownerOverrideCheck);
        var trsActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        trsActions.Children.Add(_proposeBtn);
        trsActions.Children.Add(_humanCommitBtn);
        trsBody.Children.Add(trsActions);
        root.Children.Add(MakeCard(trsBody));

        // Candidate Diff Card.
        var diffBody = new StackPanel { Spacing = 4 };
        diffBody.Children.Add(ExperimentReviewTheme.MakeSectionHeader("Candidate / Snapshot Diff"));
        diffBody.Children.Add(_diffSummary);
        root.Children.Add(MakeCard(diffBody));

        // P1-A Web Bridge Card.
        var webBody = new StackPanel { Spacing = 6 };
        webBody.Children.Add(ExperimentReviewTheme.MakeSectionHeader("Three.js Web Review Bridge"));
        webBody.Children.Add(_importAsHumanCheck);
        var webBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        webBtns.Children.Add(_exportWebBtn);
        webBtns.Children.Add(_importIntentBtn);
        webBody.Children.Add(webBtns);
        root.Children.Add(MakeCard(webBody));

        Content = new ScrollViewer { Content = root };
        UpdateEditButtons();
    }

    public void Bind(ExperimentReviewWorkspaceModel model)
    {
        _currentNode = model.GetSelectedEntityNode();
        _exportWebBtn.IsEnabled = model.IsOpen;
        _importIntentBtn.IsEnabled = model.IsOpen;

        if (_currentNode is null)
        {
            _entityTitle.Text = "No Entity Selected";
            _entityGuidText.Text = "";
            _modePillHost.Child = null;
            _policyDetails.Text = "Select an entity on the 2D protection map.";
            SetVec3(_posBoxes, null);
            SetVec3(_rotBoxes, null);
            SetVec3(_sclBoxes, null);
        }
        else
        {
            _entityTitle.Text = _currentNode.Label;
            _entityGuidText.Text = _currentNode.EntityGuid;
            (IBrush bg, IBrush fg, string label) = _currentNode.ProtectionMode switch
            {
                "locked" => (ExperimentReviewTheme.LockedSoft, ExperimentReviewTheme.LockedFill, "LOCKED"),
                "writable" => (ExperimentReviewTheme.WritableSoft, ExperimentReviewTheme.WritableFill, "WRITABLE"),
                _ => (UiEditorTheme.RaisedBg, ExperimentReviewTheme.ReadOnlyFill, "READ-ONLY"),
            };
            _modePillHost.Child = ExperimentReviewTheme.MakePill(label, bg, fg);

            string locksText = _currentNode.Locks.Count > 0 ? $"Locks: {string.Join(", ", _currentNode.Locks)}" : "Locks: none";
            string fieldsText = _currentNode.AllowedFields.Count > 0 ? $"Allowed: {string.Join(", ", _currentNode.AllowedFields)}" : "Allowed: none";
            _policyDetails.Text = $"{locksText}\n{fieldsText}\nComponents: {_currentNode.Components.Count}";

            SetVec3(_posBoxes, _currentNode.LocalTrs.Position);
            SetVec3(_rotBoxes, _currentNode.LocalTrs.RotationEulerYxz);
            SetVec3(_sclBoxes, _currentNode.LocalTrs.Scale);
        }

        _diffSummary.Text = FormatDiff(model.SelectedDiffOverlay, model.Diagnostics, model.SelectedPlaytestTriage);
        UpdateEditButtons();
    }

    private void UpdateEditButtons()
    {
        bool hasNode = _currentNode is not null;
        bool isWritable = hasNode && string.Equals(_currentNode!.ProtectionMode, "writable", StringComparison.Ordinal);
        bool ownerOverride = _ownerOverrideCheck.IsChecked == true;

        _proposeBtn.IsEnabled = isWritable;
        _humanCommitBtn.IsEnabled = hasNode && (isWritable || ownerOverride);

        bool editableInputs = hasNode && (isWritable || ownerOverride);
        foreach (TextBox tb in _posBoxes.Concat(_rotBoxes).Concat(_sclBoxes))
            tb.IsReadOnly = !editableInputs;
    }

    private void OnProposeClicked()
    {
        if (_currentNode is null) return;
        if (!TryReadVec3(_posBoxes, out var p) || !TryReadVec3(_rotBoxes, out var r) || !TryReadVec3(_sclBoxes, out var s)) return;
        ProposeEditRequested?.Invoke(_currentNode.EntityGuid, p, r, s);
    }

    private void OnHumanCommitClicked()
    {
        if (_currentNode is null) return;
        if (!TryReadVec3(_posBoxes, out var p) || !TryReadVec3(_rotBoxes, out var r) || !TryReadVec3(_sclBoxes, out var s)) return;
        HumanCommitRequested?.Invoke(_currentNode.EntityGuid, p, r, s);
    }

    private static string FormatDiff(
        WebDiffOverlayDocument? diff,
        Atlantis.Experiment.Authoring.WorkspaceDiagnosticsReport? diag,
        Atlantis.Experiment.Authoring.PlaytestTriageReport? triage)
    {
        var lines = new System.Collections.Generic.List<string>();
        if (triage is not null)
        {
            lines.Add($"Playtest Triage: {triage.Verdict} | score={triage.Score}/100 | {triage.TriageStatus}");
            foreach (var a in triage.Anomalies)
            {
                string loc = a.AtTick.HasValue ? $"@{a.AtTick.Value}t" : (a.EntityGuid ?? "");
                lines.Add($"  [!] {a.Code} {loc}: {a.Message}");
            }
            if (triage.SuggestedRepair is { } sr)
                lines.Add($"  Suggested Repair: {sr.Summary}");
        }
        if (diag is not null)
        {
            var sa = diag.ScheduleAnalysis;
            string minB = sa.MinInteriorBreatherTicks.HasValue ? $"{sa.MinInteriorBreatherTicks.Value}t" : "n/a";
            lines.Add($"Schedule [{sa.GroupId} {sa.WindowStartTick}..{sa.WindowEndTick}): pulses={sa.PulseCount}, peak={sa.PeakConcurrentActive}@{sa.PeakTick}t, minBreather={minB}");
            if (diag.RebaseDiff is { } rb)
                lines.Add($"Stale Rebase: {rb.CompactSummary}");
        }
        if (diff is null)
        {
            if (lines.Count == 0) return "Inspecting active snapshot (select a candidate or historical version to view deltas).";
            return string.Join("\n", lines);
        }
        lines.Add($"Base v{diff.CompareBaseVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"} -> Target | Changed entities: {diff.ChangedEntities.Count}");
        foreach (WebEntityDiff ed in diff.ChangedEntities)
        {
            string bPos = string.Join(", ", ed.BeforeTrs.Position.Select(static v => v.ToString("0.###", CultureInfo.InvariantCulture)));
            string aPos = string.Join(", ", ed.AfterTrs.Position.Select(static v => v.ToString("0.###", CultureInfo.InvariantCulture)));
            lines.Add($"  • {ed.Label}: [{bPos}] -> [{aPos}]");
        }
        if (diff.WaveDiff is { } wd)
        {
            lines.Add($"Moved items: {wd.MovedSpawns.Count}");
            lines.Add($"Ticks before: [{string.Join(", ", wd.BeforePulseTicks)}]");
            lines.Add($"Ticks after:  [{string.Join(", ", wd.AfterPulseTicks)}]");
        }
        else
        {
            lines.Add("Schedule: unchanged");
        }
        return string.Join("\n", lines);
    }

    private static Border MakeCard(Control child) => new()
    {
        Background = UiEditorTheme.CardBg,
        BorderBrush = UiEditorTheme.Line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10),
        Child = child,
    };

    private static TextBox[] CreateVec3Boxes() => new[] { MakeNumBox(), MakeNumBox(), MakeNumBox() };

    private static TextBox MakeNumBox() => new()
    {
        FontSize = 11,
        FontFamily = UiEditorTheme.MonoFont,
        Height = 26,
        MinHeight = 26,
        Padding = new Thickness(6, 2),
        Background = UiEditorTheme.InsetBg,
        Foreground = UiEditorTheme.Ink,
        BorderBrush = UiEditorTheme.LineStrong,
    };

    private static Grid MakeVec3Row(string label, TextBox[] boxes)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("34,*,*,*"), ColumnSpacing = 4 };
        var lbl = new TextBlock { Text = label, FontSize = 11, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(lbl, 0);
        g.Children.Add(lbl);
        for (int i = 0; i < 3; ++i)
        {
            Grid.SetColumn(boxes[i], i + 1);
            g.Children.Add(boxes[i]);
        }
        return g;
    }

    private static void SetVec3(TextBox[] boxes, float[]? vals)
    {
        for (int i = 0; i < 3; ++i)
            boxes[i].Text = vals is not null && vals.Length == 3 ? vals[i].ToString("0.###", CultureInfo.InvariantCulture) : "";
    }

    private static bool TryReadVec3(TextBox[] boxes, out float[] vec)
    {
        vec = new float[3];
        for (int i = 0; i < 3; ++i)
        {
            if (!float.TryParse(boxes[i].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
                return false;
            vec[i] = v;
        }
        return true;
    }
}
