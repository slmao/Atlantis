using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Atlantis.Editor.Model.ExperimentReview;
using Atlantis.Editor.UiEditor;
using Atlantis.Experiment.Authoring;

namespace Atlantis.Editor.ExperimentReview;

// 3-pane Avalonia Experiment Review Studio: version ledger, candidate queue (Verify/Accept/Rollback), 2D protection map, and TRS/Web inspector (Spec 0349 R3).
public sealed class ExperimentReviewWindow : Window
{
    private readonly ExperimentReviewWorkspaceModel _model;
    private readonly TextBox _workspacePathBox = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Width = 280, Height = 26, MinHeight = 26 };
    private readonly TextBox _oraclePathBox = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Width = 260, Height = 26, MinHeight = 26 };
    private readonly Border _activeVersionPillHost = new();
    private readonly TextBlock _statusBanner = new() { FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _statusBannerBorder;

    private readonly StackPanel _candidatesList = new() { Spacing = 6 };
    private readonly StackPanel _ledgerList = new() { Spacing = 4 };
    private readonly TextBlock _centerHeaderText = new() { FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _showActiveBtn;
    private readonly ExperimentProtectionMapPanel _mapPanel = new();
    private readonly ExperimentReviewInspectorPanel _inspectorPanel = new();

    public ExperimentReviewWindow(ExperimentReviewWorkspaceModel model, string? initialOracleDll = null)
    {
        _model = model;
        Title = "Atlantis Experiment Review · Studio";
        Width = 1380;
        Height = 840;
        MinWidth = 1000;
        MinHeight = 640;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        _oraclePathBox.Text = initialOracleDll ?? ExperimentReviewWorkspaceModel.TryDiscoverDefaultOracleDll(model.WorkspaceRoot) ?? "";
        _workspacePathBox.Text = model.WorkspaceRoot ?? "";

        // Top Studio Toolbar.
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        toolbar.Children.Add(new TextBlock { Text = "Workspace:", FontSize = 11, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center });
        toolbar.Children.Add(_workspacePathBox);
        toolbar.Children.Add(ExperimentReviewTheme.MakeButton("Open", () => _model.OpenWorkspace(_workspacePathBox.Text ?? ""), primary: true));
        toolbar.Children.Add(ExperimentReviewTheme.MakeButton("Browse…", () => _ = BrowseWorkspaceAsync()));
        toolbar.Children.Add(ExperimentReviewTheme.MakeButton("Refresh", () => _model.Refresh()));
        toolbar.Children.Add(ExperimentReviewTheme.MakeButton("Playtest", () => _model.RunPlaytest(), tooltip: "Run deterministic playtest triage on active or selected candidate"));
        toolbar.Children.Add(new TextBlock { Text = "Oracle:", FontSize = 11, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        toolbar.Children.Add(_oraclePathBox);
        toolbar.Children.Add(_activeVersionPillHost);

        var topBar = new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = toolbar,
        };

        // Left Pane: Candidate Queue + Version Ledger.
        var leftStack = new StackPanel { Spacing = 12, Margin = new Thickness(10) };
        leftStack.Children.Add(ExperimentReviewTheme.MakeSectionHeader("AI & Web Candidates"));
        leftStack.Children.Add(_candidatesList);
        leftStack.Children.Add(new Separator { Background = UiEditorTheme.Line });
        leftStack.Children.Add(ExperimentReviewTheme.MakeSectionHeader("Immutable Version Ledger"));
        leftStack.Children.Add(_ledgerList);
        var leftPane = new Border
        {
            Background = UiEditorTheme.DockBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new ScrollViewer { Content = leftStack },
        };

        // Center Pane: Protection & Diff Overlay Canvas.
        _showActiveBtn = ExperimentReviewTheme.MakeButton("Show Active", () => _model.SelectCandidate(null));
        var centerTop = new DockPanel { LastChildFill = false, Margin = new Thickness(10, 6) };
        DockPanel.SetDock(_centerHeaderText, Dock.Left);
        DockPanel.SetDock(_showActiveBtn, Dock.Right);
        centerTop.Children.Add(_centerHeaderText);
        centerTop.Children.Add(_showActiveBtn);
        var centerGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(centerTop, 0);
        Grid.SetRow(_mapPanel, 1);
        centerGrid.Children.Add(new Border
        {
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = centerTop,
        });
        centerGrid.Children.Add(_mapPanel);

        // Right Pane: Inspector + Web Bridge.
        var rightPane = new Border
        {
            Background = UiEditorTheme.DockBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = _inspectorPanel,
        };

        var bodyGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("340,*,360") };
        Grid.SetColumn(leftPane, 0);
        Grid.SetColumn(centerGrid, 1);
        Grid.SetColumn(rightPane, 2);
        bodyGrid.Children.Add(leftPane);
        bodyGrid.Children.Add(centerGrid);
        bodyGrid.Children.Add(rightPane);

        // Bottom Status Banner (surfaces verbatim EX_* error codes on refusal/conflict).
        _statusBannerBorder = new Border
        {
            Background = UiEditorTheme.StatusBarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 6),
            Child = _statusBanner,
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(topBar, 0);
        Grid.SetRow(bodyGrid, 1);
        Grid.SetRow(_statusBannerBorder, 2);
        root.Children.Add(topBar);
        root.Children.Add(bodyGrid);
        root.Children.Add(_statusBannerBorder);
        Content = root;

        _mapPanel.EntitySelected += guid => _model.SelectEntity(guid);
        _inspectorPanel.ProposeEditRequested += (g, p, r, s, v, d) => _model.ProposeWritableEntityEdit(g, p, r, s, v, d);
        _inspectorPanel.HumanCommitRequested += (g, p, r, s, v, d) => _model.CommitHumanTransformEdit(g, p, r, s, expectedSourceVersion: v, expectedSourceDigest: d);
        _inspectorPanel.ExportWebRequested += () => _ = ExportWebBundleAsync();
        _inspectorPanel.ImportWebIntentRequested += asHuman => _ = ImportWebIntentAsync(asHuman);

        _model.StateChanged += RefreshUi;
        Closed += (_, _) => _model.StateChanged -= RefreshUi;
        RefreshUi();
    }

    internal ExperimentProtectionMapPanel ProtectionMapPanel => _mapPanel;
    internal ExperimentReviewInspectorPanel InspectorPanel => _inspectorPanel;

    private void RefreshUi()
    {
        if (!string.IsNullOrWhiteSpace(_model.WorkspaceRoot))
            _workspacePathBox.Text = _model.WorkspaceRoot;

        if (_model.Active is { } active)
        {
            string shortDigest = active.ContentDigest.Length >= 10 ? active.ContentDigest[..10] : active.ContentDigest;
            _activeVersionPillHost.Child = ExperimentReviewTheme.MakePill($"ACTIVE v{active.ActiveVersion:D4} · {shortDigest}", UiEditorTheme.SuccessSoft, UiEditorTheme.SuccessText);
        }
        else
        {
            _activeVersionPillHost.Child = ExperimentReviewTheme.MakePill("NO WORKSPACE", UiEditorTheme.RaisedBg, UiEditorTheme.Subtle);
        }

        _statusBanner.Text = _model.LastActionMessage;
        _statusBanner.Foreground = _model.LastActionOk ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText;
        _statusBannerBorder.Background = _model.LastActionOk ? UiEditorTheme.StatusBarBg : UiEditorTheme.ErrorSoft;

        _centerHeaderText.Text = _model.SelectedCandidate is { } sc
            ? $"Candidate: {sc.Manifest.CandidateId} (base v{sc.Manifest.BaseVersion:D4}{(sc.IsStale ? ", STALE" : "")})"
            : _model.InspectedHistoricalVersion.HasValue
                ? $"Historical Snapshot: v{_model.InspectedHistoricalVersion.Value:D4}"
                : _model.Active is not null
                    ? $"Active Snapshot: v{_model.Active.ActiveVersion:D4}"
                    : "Protection Overlay";
        _showActiveBtn.IsEnabled = _model.SelectedCandidateId is not null || _model.InspectedHistoricalVersion.HasValue;

        RebuildCandidatesList();
        RebuildLedgerList();
        _mapPanel.UpdateOverlay(_model.ProtectionOverlay, _model.SelectedEntityGuid);
        _inspectorPanel.Bind(_model);
    }

    private void RebuildCandidatesList()
    {
        _candidatesList.Children.Clear();
        if (_model.Candidates.Count == 0)
        {
            _candidatesList.Children.Add(new TextBlock { Text = "No candidates materialized.", FontSize = 11, Foreground = UiEditorTheme.Subtle });
            return;
        }

        foreach (ExperimentCandidateView cand in _model.Candidates)
        {
            CandidateManifest cm = cand.Manifest;
            bool selected = string.Equals(_model.SelectedCandidateId, cm.CandidateId, StringComparison.Ordinal);

            var cardBody = new StackPanel { Spacing = 5 };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            header.Children.Add(new TextBlock { Text = cm.CandidateId, FontSize = 11.5, FontWeight = FontWeight.SemiBold, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink });
            (IBrush pillBg, IBrush pillFg, string pillText) = cand.IsStale
                ? (ExperimentReviewTheme.ChangedSoft, ExperimentReviewTheme.StaleFill, "STALE")
                : cm.VerificationStatus.ToUpperInvariant() switch
                {
                    "PASS" or "VERIFIED_PASS" => (UiEditorTheme.SuccessSoft, ExperimentReviewTheme.VerifiedFill, "PASS"),
                    "FAIL" or "VERIFIED_FAIL" => (ExperimentReviewTheme.LockedSoft, ExperimentReviewTheme.LockedFill, "FAIL"),
                    "INCONCLUSIVE" => (ExperimentReviewTheme.ChangedSoft, ExperimentReviewTheme.ChangedFill, "INCONCLUSIVE"),
                    _ => (UiEditorTheme.RaisedBg, UiEditorTheme.Muted, "PENDING"),
                };
            header.Children.Add(ExperimentReviewTheme.MakePill(pillText, pillBg, pillFg));
            cardBody.Children.Add(header);

            cardBody.Children.Add(new TextBlock
            {
                Text = $"base v{cm.BaseVersion:D4} · {cm.DiffSummary}",
                FontSize = 10.5,
                Foreground = UiEditorTheme.Subtle,
                TextWrapping = TextWrapping.Wrap,
            });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            actions.Children.Add(ExperimentReviewTheme.MakeButton(selected ? "Inspecting" : "Inspect", () => _model.SelectCandidate(cm.CandidateId)));
            actions.Children.Add(ExperimentReviewTheme.MakeButton("Playtest", () => _model.RunPlaytest(candidateId: cm.CandidateId)));
            actions.Children.Add(ExperimentReviewTheme.MakeButton("Auto-Repair", () => _model.RunAutoRepair(cm.CandidateId)));
            actions.Children.Add(ExperimentReviewTheme.MakeButton("Verify", () => _model.VerifyCandidate(cm.CandidateId, _oraclePathBox.Text ?? "")));
            Button acceptBtn = ExperimentReviewTheme.MakeButton("Accept", () => _model.AcceptCandidate(cm.CandidateId), primary: cand.CanAccept);
            acceptBtn.IsEnabled = cand.CanAccept;
            actions.Children.Add(acceptBtn);
            cardBody.Children.Add(actions);

            _candidatesList.Children.Add(new Border
            {
                Background = selected ? UiEditorTheme.RaisedBg : UiEditorTheme.CardBg,
                BorderBrush = selected ? UiEditorTheme.PrimaryBorder : UiEditorTheme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8),
                Child = cardBody,
            });
        }
    }

    private void RebuildLedgerList()
    {
        _ledgerList.Children.Clear();
        if (_model.LedgerEntries.Count == 0)
        {
            _ledgerList.Children.Add(new TextBlock { Text = "No ledger history.", FontSize = 11, Foreground = UiEditorTheme.Subtle });
            return;
        }

        int activeVer = _model.Active?.ActiveVersion ?? -1;
        foreach (LedgerEntry entry in _model.LedgerEntries.Reverse())
        {
            var row = new DockPanel { LastChildFill = false };
            var info = new StackPanel { Spacing = 1 };
            info.Children.Add(new TextBlock
            {
                Text = $"v{entry.Version:D4} · {entry.Kind} ({entry.Actor})",
                FontSize = 11,
                FontWeight = entry.Version == activeVer ? FontWeight.SemiBold : FontWeight.Normal,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = entry.Actor == "human" ? UiEditorTheme.WarningText : UiEditorTheme.Ink,
            });
            info.Children.Add(new TextBlock
            {
                Text = entry.ReceiptId,
                FontSize = 10,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Subtle,
            });

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (entry.Version != activeVer)
            {
                int targetV = entry.Version;
                btns.Children.Add(ExperimentReviewTheme.MakeButton("Diff", () => _model.SelectHistoricalVersion(targetV)));
                btns.Children.Add(ExperimentReviewTheme.MakeButton("Rollback", () => _model.RollbackToVersion(targetV)));
            }
            else
            {
                btns.Children.Add(ExperimentReviewTheme.MakePill("HEAD", UiEditorTheme.SuccessSoft, UiEditorTheme.SuccessText));
            }

            DockPanel.SetDock(info, Dock.Left);
            DockPanel.SetDock(btns, Dock.Right);
            row.Children.Add(info);
            row.Children.Add(btns);

            _ledgerList.Children.Add(new Border
            {
                Background = UiEditorTheme.CardBg,
                BorderBrush = UiEditorTheme.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 5),
                Child = row,
            });
        }
    }

    private async Task BrowseWorkspaceAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open ExperimentWorkspace Folder", AllowMultiple = false });
        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _model.OpenWorkspace(path);
    }

    private async Task ExportWebBundleAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Select Output Directory for Three.js Web Bundle", AllowMultiple = false });
        string? outDir = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(outDir))
            _model.ExportWebBundle(outDir, version: _model.InspectedHistoricalVersion, candidateId: _model.SelectedCandidateId);
    }

    private async Task ImportWebIntentAsync(bool asHuman)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import atlantis.web_intent/1 JSON",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("JSON") { Patterns = new[] { "*.json" } } },
        });
        string? file = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(file))
            _model.ImportWebIntentFile(file, asHuman: asHuman);
    }
}
