using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Editor.UiEditor;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.VfxEditor;

// Avalonia VFX Editor Studio Shell aligned with UI Editor (Spec 0250) & Animation Editor (Spec 0297) (Spec 0304).
public sealed class VfxEditorWindow : Window
{
    private readonly VfxEditorWorkspaceModel _model;
    private readonly DispatcherTimer _playTimer;
    private double _playAccumulator;
    private bool _syncingUi;
    private bool _allowCloseWithoutPrompt;

    // Row 1: Studio Titlebar & Document Tabs.
    private readonly StackPanel _docTabsStrip = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _openBtn;
    private readonly Button _saveBtn;
    private readonly Button _saveAsBtn;
    private readonly Border _loopbackPill;
    private readonly TextBlock _loopbackText = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText };
    private readonly ToggleButton _autoHotReloadToggle;

    // Row 2: Mode-Aware Studio Toolbar.
    private readonly Button _segAuthorBtn;
    private readonly Button _segCompareBtn;
    private readonly Button _segAuditBtn;
    private readonly Border _comparePendingBadge;
    private readonly StackPanel _authorToolbarGroup = new() { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _auditToolbarGroup = new() { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _playBtn;
    private readonly ComboBox _speedCombo;
    private readonly ToggleButton _loopToggle;
    private readonly TextBlock _timecodeText = new() { FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _gridToggle;
    private readonly ToggleButton _boundsToggle;
    private readonly ToggleButton _gizmosToggle;
    private readonly ToggleButton _subEmittersToggle;
    private readonly ToggleButton _overdrawToggle;
    private readonly ToggleButton _lightingToggle;
    private readonly Button _auditDesktopBtn;
    private readonly Button _auditMobileBtn;
    private readonly TextBlock _auditChipText = new() { FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _undoBtn;
    private readonly Button _redoBtn;

    // Row 3: 3-Pane Workspace.
    private readonly Grid _workspaceGrid;
    private readonly Border _leftDockHost;
    private readonly GridSplitter _leftSplitter;
    private readonly Grid _catalogGrid = new() { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 5, RowSpacing = 5 };
    private readonly ComboBox _extraTemplateCombo;
    private readonly TextBlock _emitterCountBadge = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _emitterSearchBox;
    private readonly StackPanel _emitterTreeList = new() { Spacing = 2 };

    private readonly Grid _authorCenterHost;
    private readonly VfxViewportPanel _viewportPanel;
    private readonly VfxTimelinePanel _timelinePanel;
    private readonly VfxAuditPanel _auditPanel;
    private readonly VfxInspectorPanel _inspectorPanel;

    // Row 4: Collapsible Bottom Studio Drawer.
    private readonly Border _drawerHost;
    private readonly ScrollViewer _drawerScroll;
    private readonly StackPanel _drawerContent = new() { Spacing = 5, Margin = new Thickness(12, 8) };
    private readonly Button _dtabHistoryBtn;
    private readonly Button _dtabDiagBtn;
    private readonly Button _dtabLogBtn;
    private readonly TextBlock _cntHistoryText = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = VfxEditorTheme.VioletText };
    private readonly TextBlock _cntDiagText = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.SuccessText };
    private readonly TextBlock _cntLogText = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted };
    private readonly StackPanel _undoPolicyWrap;
    private readonly ComboBox _undoPolicyCombo;
    private readonly Button _drawerToggleBtn;

    // Row 5: Studio Status Bar.
    private readonly TextBlock _statusMsgText = new() { FontSize = 11, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _statusStatsText = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };

    public VfxEditorWindow(VfxEditorWorkspaceModel model, bool suppressClosePrompt = false)
    {
        _allowCloseWithoutPrompt = suppressClosePrompt;
        _model = model;
        Title = "Atlantis VFX Editor · Studio";
        Width = 1420;
        Height = 880;
        MinWidth = 1040;
        MinHeight = 680;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _playTimer.Tick += OnPlayTick;

        _openBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconFolder, "Open…", async () => await ExecuteOpenFileAsync(), tooltip: "Open .vfx.json source (Ctrl+O)");
        _openBtn.Height = 24; _openBtn.MinHeight = 24;
        _saveBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconSave, "Save", async () => await ExecuteSaveAsync(saveAs: false), primary: true, tooltip: "Save active .vfx.json atomically (Ctrl+S)");
        _saveBtn.Height = 24; _saveBtn.MinHeight = 24;
        _saveAsBtn = VfxEditorTheme.MakeToolButton(null, "Save As…", async () => await ExecuteSaveAsync(saveAs: true), tooltip: "Save active .vfx.json to a new file");
        _saveAsBtn.Height = 24; _saveAsBtn.MinHeight = 24;

        _loopbackPill = new Border
        {
            Height = 24,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(999),
            Background = UiEditorTheme.SuccessSoft,
            BorderBrush = UiEditorTheme.SuccessBorder,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { UiEditorTheme.CreateDot(UiEditorTheme.Success, 6, 3), _loopbackText },
            },
        };
        _autoHotReloadToggle = VfxEditorTheme.MakeOverlayToggle("Auto Hot-Reload", _model.AutoHotReloadEnabled, on =>
        {
            if (_syncingUi) return;
            _model.AutoHotReloadEnabled = on;
            if (on) _model.ExportHotReloadAvfx();
        });
        _autoHotReloadToggle.Height = 24;
        _autoHotReloadToggle.MinHeight = 24;

        _segAuthorBtn = VfxEditorTheme.MakeSegmentButton(VfxEditorTheme.IconCube, "Author", () => _model.SetWorkspaceMode(VfxWorkspaceMode.Author));
        _comparePendingBadge = new Border
        {
            Background = VfxEditorTheme.VioletSoft,
            BorderBrush = VfxEditorTheme.VioletBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 0),
            Child = new TextBlock { Text = "1", FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = VfxEditorTheme.VioletText },
        };
        var cmpRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                UiEditorTheme.CreateIcon(VfxEditorTheme.IconSplit, UiEditorTheme.Muted, 11.5),
                new TextBlock { Text = "Compare A/B", FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                _comparePendingBadge,
            },
        };
        _segCompareBtn = new Button
        {
            Content = cmpRow,
            Height = 23,
            MinHeight = 23,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _segCompareBtn.Click += (_, _) => _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
        _segAuditBtn = VfxEditorTheme.MakeSegmentButton(VfxEditorTheme.IconShield, "Audit", () => _model.SetWorkspaceMode(VfxWorkspaceMode.Audit));

        _playBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, "Play", TogglePlayback, primary: true, filledIcon: true, tooltip: "Play / Pause (Space)");
        _speedCombo = VfxEditorTheme.MakeCompactCombo(["0.25×", "0.5×", "1.0×", "2.0×"], 1, 64);
        _speedCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _model.PlaybackSpeed = _speedCombo.SelectedIndex switch { 0 => 0.25f, 2 => 1.0f, 3 => 2.0f, _ => 0.5f };
        };
        _loopToggle = VfxEditorTheme.MakeOverlayToggle("Loop", _model.LoopPlayback, on => { if (!_syncingUi) _model.SetLoopPlayback(on); }, VfxEditorTheme.IconLoop);
        _gridToggle = VfxEditorTheme.MakeOverlayToggle("Grid", _model.ShowGrid, on => { if (!_syncingUi) _model.SetShowGrid(on); }, VfxEditorTheme.IconGrid);
        _boundsToggle = VfxEditorTheme.MakeOverlayToggle("Bounds", _model.ShowBounds, on => { if (!_syncingUi) _model.SetShowBounds(on); }, VfxEditorTheme.IconCube);
        _gizmosToggle = VfxEditorTheme.MakeOverlayToggle("Gizmos", _model.ShowGizmos, on => { if (!_syncingUi) _model.SetShowGizmos(on); }, VfxEditorTheme.IconGizmo);
        ToolTip.SetTip(_gizmosToggle, "Show Emit-Shape Wireframe, Analytic Collision Plane & Impact Rings");
        _subEmittersToggle = VfxEditorTheme.MakeOverlayToggle("Links", _model.ShowSubEmitters, on => { if (!_syncingUi) _model.SetShowSubEmitters(on); }, VfxEditorTheme.IconLink);
        ToolTip.SetTip(_subEmittersToggle, "Show Sub-Emitter DAG Links & Trigger Origin Pulses");
        _overdrawToggle = VfxEditorTheme.MakeOverlayToggle("Overdraw", _model.ShowOverdraw, on => { if (!_syncingUi) _model.SetShowOverdraw(on); }, VfxEditorTheme.IconFlame, warnAccent: true);
        _lightingToggle = VfxEditorTheme.MakeOverlayToggle("Lighting", _model.ShowLighting, on => { if (!_syncingUi) _model.SetShowLighting(on); }, VfxEditorTheme.IconSun);

        _auditDesktopBtn = VfxEditorTheme.MakeSegmentButton(null, "Desktop Budget", () => _model.SetAuditTier(VfxAuditTier.Desktop));
        _auditMobileBtn = VfxEditorTheme.MakeSegmentButton(null, "Mobile Budget", () => _model.SetAuditTier(VfxAuditTier.Mobile));

        _undoBtn = VfxEditorTheme.MakeIconButton(UiEditorTheme.IconUndo, "Undo (Ctrl+Z)", () => _model.Undo());
        _redoBtn = VfxEditorTheme.MakeIconButton(UiEditorTheme.IconRedo, "Redo (Ctrl+Y)", () => _model.Redo());

        _extraTemplateCombo = VfxEditorTheme.MakeCompactCombo(VfxEditorWorkspaceModel.ExtraTemplates, 0, 132);
        _extraTemplateCombo.Height = 24;
        _extraTemplateCombo.MinHeight = 24;
        _extraTemplateCombo.FontSize = 11;
        _emitterSearchBox = new TextBox
        {
            PlaceholderText = "Filter emitters or locked...",
            Height = 26,
            MinHeight = 26,
            FontSize = 11.5,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3),
        };
        _emitterSearchBox.TextChanged += (_, _) => { if (!_syncingUi) _model.SetEmitterSearchFilter(_emitterSearchBox.Text); };

        _viewportPanel = new VfxViewportPanel(_model);
        _timelinePanel = new VfxTimelinePanel(_model, StopPlayback);
        _auditPanel = new VfxAuditPanel(_model);
        _inspectorPanel = new VfxInspectorPanel(_model, () => this, StopPlayback);

        _authorCenterHost = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        _authorCenterHost.Children.Add(_viewportPanel);
        Grid.SetRow(_timelinePanel, 1);
        _authorCenterHost.Children.Add(_timelinePanel);

        _leftDockHost = BuildLeftDock();
        _leftSplitter = new GridSplitter { Background = UiEditorTheme.Line, ResizeDirection = GridResizeDirection.Columns };
        var rightSplitter = new GridSplitter { Background = UiEditorTheme.Line, ResizeDirection = GridResizeDirection.Columns };
        var rightDock = new Border
        {
            Background = UiEditorTheme.DockBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = _inspectorPanel,
        };

        var centerHost = new Grid { Background = UiEditorTheme.StageBg };
        centerHost.Children.Add(_authorCenterHost);
        centerHost.Children.Add(_auditPanel);

        _workspaceGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("272,3,*,3,356") };
        Grid.SetColumn(_leftDockHost, 0);
        Grid.SetColumn(_leftSplitter, 1);
        Grid.SetColumn(centerHost, 2);
        Grid.SetColumn(rightSplitter, 3);
        Grid.SetColumn(rightDock, 4);
        _workspaceGrid.Children.Add(_leftDockHost);
        _workspaceGrid.Children.Add(_leftSplitter);
        _workspaceGrid.Children.Add(centerHost);
        _workspaceGrid.Children.Add(rightSplitter);
        _workspaceGrid.Children.Add(rightDock);

        _dtabHistoryBtn = MakeDrawerTab(VfxEditorTheme.IconClock, "History & Selective Undo", _cntHistoryText, () => _model.SetBottomDrawerTab(VfxBottomDrawerTab.History));
        _dtabDiagBtn = MakeDrawerTab(VfxEditorTheme.IconShield, "Diagnostics & Budgets", _cntDiagText, () => _model.SetBottomDrawerTab(VfxBottomDrawerTab.Diagnostics));
        _dtabLogBtn = MakeDrawerTab(VfxEditorTheme.IconTerminal, "Loopback / MCP Log", _cntLogText, () => _model.SetBottomDrawerTab(VfxBottomDrawerTab.ProtocolLog));
        _undoPolicyCombo = VfxEditorTheme.MakeCompactCombo(["PreserveHumanOverlap", "AbortOnOverlap"], 0, 174);
        _undoPolicyCombo.Height = 22;
        _undoPolicyCombo.MinHeight = 22;
        _undoPolicyCombo.FontSize = 10.5;
        _undoPolicyCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingUi) return;
            _model.SetSelectiveUndoPolicy(_undoPolicyCombo.SelectedIndex == 1
                ? VfxSelectiveUndoPolicy.AbortOnOverlap
                : VfxSelectiveUndoPolicy.PreserveHumanOverlap);
        };
        _undoPolicyWrap = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Undo Policy:", FontSize = 10.5, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center },
                _undoPolicyCombo,
            },
        };
        _drawerToggleBtn = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconChevronDown, "Collapse / Expand Drawer", () => _model.SetBottomDrawerExpanded(!_model.BottomDrawerExpanded));
        _drawerToggleBtn.Width = 24;
        _drawerToggleBtn.Height = 24;
        _drawerToggleBtn.MinWidth = 24;
        _drawerToggleBtn.MinHeight = 24;
        _drawerScroll = new ScrollViewer { Content = _drawerContent };
        _drawerHost = BuildBottomDrawer();

        // 5-Row Studio Shell: 38px Title/Tabs | 42px Toolbar | 1fr Workspace | Auto Drawer | 24px StatusBar.
        var shell = new Grid { RowDefinitions = new RowDefinitions("38,42,*,Auto,24") };
        Control header = BuildStudioHeader();
        Control toolbar = BuildStudioToolbar();
        Control statusBar = BuildStatusBar();
        Grid.SetRow(header, 0);
        Grid.SetRow(toolbar, 1);
        Grid.SetRow(_workspaceGrid, 2);
        Grid.SetRow(_drawerHost, 3);
        Grid.SetRow(statusBar, 4);
        shell.Children.Add(header);
        shell.Children.Add(toolbar);
        shell.Children.Add(_workspaceGrid);
        shell.Children.Add(_drawerHost);
        shell.Children.Add(statusBar);
        Content = shell;

        KeyDown += OnStudioKeyDown;
        Closing += OnWindowClosing;
        _model.StateChanged += OnModelStateChanged;
        Closed += (_, _) =>
        {
            _playTimer.Stop();
            _model.StateChanged -= OnModelStateChanged;
        };

        RefreshView();
    }

    public VfxEditorWorkspaceModel Workspace => _model;

    public void SwitchWorkspaceMode(VfxWorkspaceMode mode) => _model.SetWorkspaceMode(mode);

    private Control BuildStudioHeader()
    {
        var brandMark = new Border
        {
            Width = 21,
            Height = 21,
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromUInt32(0xFF2867EB), 0.0),
                    new GradientStop(Color.FromUInt32(0xFF38BDF8), 0.55),
                    new GradientStop(Color.FromUInt32(0xFFFB923C), 1.0),
                },
            },
            Child = UiEditorTheme.CreateIcon(VfxEditorTheme.IconFlame, Brushes.White, 12),
        };
        var brand = new Border
        {
            Padding = new Thickness(0, 0, 12, 0),
            Margin = new Thickness(0, 0, 10, 0),
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    brandMark,
                    new TextBlock { Text = "Atlantis VFX Editor", FontWeight = FontWeight.Bold, FontSize = 12.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
                    UiEditorTheme.CreatePill("STUDIO", UiEditorTheme.CyanSoft, UiEditorTheme.CyanBorder, UiEditorTheme.CyanText, 9.5),
                },
            },
        };

        Button addVariantBtn = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconPlus, "Create Non-Destructive Variant (+)", () =>
        {
            string baseTpl = VfxEditorWorkspaceModel.ShowcaseTemplates
                .FirstOrDefault(t => _model.ActiveDocument.Id.Contains(t, StringComparison.OrdinalIgnoreCase)) ?? "impact_metal";
            _model.CreateVariantFromTemplate(baseTpl);
        });
        addVariantBtn.Width = 24;
        addVariantBtn.Height = 24;
        addVariantBtn.MinWidth = 24;
        addVariantBtn.MinHeight = 24;
        addVariantBtn.Margin = new Thickness(4, 0, 0, 4);
        addVariantBtn.VerticalAlignment = VerticalAlignment.Bottom;

        var tabsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Stretch,
            Children = { _docTabsStrip, addVariantBtn },
        };

        var rightStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _openBtn, _saveBtn, _saveAsBtn, UiEditorTheme.CreateSeparatorV(), _autoHotReloadToggle, _loopbackPill },
        };

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(brand, Dock.Left);
        DockPanel.SetDock(rightStrip, Dock.Right);
        dock.Children.Add(brand);
        dock.Children.Add(rightStrip);
        dock.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = tabsRow,
        });

        return new Border
        {
            Background = UiEditorTheme.TitleBarBg,
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0, 10, 0),
            Child = dock,
        };
    }

    private Control BuildStudioToolbar()
    {
        var leftGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                VfxEditorTheme.WrapSegmented(_segAuthorBtn, _segCompareBtn, _segAuditBtn),
                UiEditorTheme.CreateSeparatorV(),
            },
        };

        // Author / Compare center controls.
        Button stepBack = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconStepBack, "Step Back -1 tick (,)", () => { StopPlayback(); _model.SeekTick(_model.CurrentTick - 1); });
        Button stepFwd = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconStepFwd, "Step Forward +1 tick (.)", () => { StopPlayback(); _model.SeekTick(_model.CurrentTick + 1); });
        Button resetCam = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconResetCam, "Reset Orbit Camera", () => _model.ResetCamera());
        var timecodeChip = new Border
        {
            Height = 27,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _timecodeText,
        };
        foreach (Control c in new Control[]
                 {
                     _playBtn, stepBack, stepFwd, _speedCombo, _loopToggle, timecodeChip,
                     UiEditorTheme.CreateSeparatorV(),
                     _gridToggle, _boundsToggle, _gizmosToggle, _subEmittersToggle, _overdrawToggle, _lightingToggle, resetCam,
                 })
        {
            _authorToolbarGroup.Children.Add(c);
        }

        // Audit center controls.
        Button runAuditBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconPlay, "Run Local Audit", () => _model.RunLocalTemplateAudit(), primary: true, filledIcon: true);
        Button stageMobileFixBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSparkles, "Stage Mobile Fix", () =>
        {
            _model.LoadTemplate("impact_metal", stageDefaultMobileProposal: false);
            _model.GenerateMobileProposal();
            _model.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
            _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
        }, aiAccent: true);
        var auditChip = new Border
        {
            Height = 27,
            Padding = new Thickness(9, 0),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _auditChipText,
        };
        foreach (Control c in new Control[]
                 {
                     VfxEditorTheme.WrapSegmented(_auditDesktopBtn, _auditMobileBtn),
                     UiEditorTheme.CreateSeparatorV(),
                     runAuditBtn, stageMobileFixBtn, auditChip,
                 })
        {
            _auditToolbarGroup.Children.Add(c);
        }

        var centerHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _authorToolbarGroup, _auditToolbarGroup },
        };

        Button compileBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconWrench, "Compile", () => _model.CompileActiveToAvfx(), tooltip: "Compile .vfx.json to .avfx v5");
        Button hotReloadBtn = VfxEditorTheme.MakeToolButton(null, "Reload", () => _model.ExportHotReloadAvfx(), tooltip: "Export atomic .avfx for live hot-reload");
        Button vulkanBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconMonitor, "Vulkan", () => _model.LaunchLiveVulkanPreview(), tooltip: "Launch Live Vulkan Preview");
        Button aiBtn = VfxEditorTheme.MakeToolButton(VfxEditorTheme.IconSparkles, "AI Propose", () =>
        {
            if (_model.StagedProposal is null) _model.GenerateMobileProposal();
            _model.SetInspectorSubTab(VfxInspectorSubTab.AiReview);
            _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
        }, aiAccent: true);

        var rightGroup = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _undoBtn, _redoBtn, UiEditorTheme.CreateSeparatorV(), compileBtn, hotReloadBtn, vulkanBtn, aiBtn },
        };

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(leftGroup, Dock.Left);
        DockPanel.SetDock(rightGroup, Dock.Right);
        dock.Children.Add(leftGroup);
        dock.Children.Add(rightGroup);
        dock.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = centerHost,
        });

        return new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0),
            Child = dock,
        };
    }

    private Border BuildLeftDock()
    {
        var extraRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(0, 7, 0, 0),
            Children =
            {
                _extraTemplateCombo,
                VfxEditorTheme.MakeMiniChip("Load", () =>
                {
                    if (_extraTemplateCombo.SelectedItem is string tpl)
                        _model.LoadTemplate(tpl, stageDefaultMobileProposal: false);
                }),
                VfxEditorTheme.MakeMiniChip("Reset", () =>
                    _model.ResetActiveFromTemplate("impact_metal", confirmDiscardUnsaved: !_model.IsActiveDocumentDirty, stageDefaultMobileProposal: true)),
            },
        };

        var addEmitterWrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
        foreach ((string label, string preset) in new[]
                 {
                     ("+ Billboard", "Billboard"),
                     ("+ Stretched", "Stretched"),
                     ("+ Ribbon", "Ribbon"),
                     ("+ 3D Mesh", "Mesh"),
                     ("+ GPU", "GpuCompute"),
                 })
        {
            string capturedPreset = preset;
            Button chip = VfxEditorTheme.MakeMiniChip(label, () => _model.AddEmitterFromPreset(capturedPreset));
            chip.Margin = new Thickness(0, 0, 4, 4);
            addEmitterWrap.Children.Add(chip);
        }

        var catalogWrap = new Border
        {
            Padding = new Thickness(8),
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new StackPanel { Children = { _catalogGrid, extraRow, addEmitterWrap } },
        };

        var searchWrap = new Border
        {
            Padding = new Thickness(8, 7, 8, 4),
            Child = _emitterSearchBox,
        };

        Button dupEmBtn = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconCopy, "Duplicate Selected Emitter", () => _model.DuplicateSelectedEmitter());
        dupEmBtn.Width = 22; dupEmBtn.Height = 22; dupEmBtn.MinWidth = 22; dupEmBtn.MinHeight = 22;
        Button delEmBtn = VfxEditorTheme.MakeIconButton(VfxEditorTheme.IconTrash, "Remove Selected Emitter", () => _model.RemoveSelectedEmitter());
        delEmBtn.Width = 22; delEmBtn.Height = 22; delEmBtn.MinWidth = 22; delEmBtn.MinHeight = 22;
        var treeHeaderRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _emitterCountBadge, dupEmBtn, delEmBtn },
        };

        var dock = new DockPanel { LastChildFill = true };
        Border catHead = UiEditorTheme.CreatePaneHeader("EFFECT LIBRARY (7)", new TextBlock { Text = ".vfx.json", FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim, VerticalAlignment = VerticalAlignment.Center });
        Border treeHead = UiEditorTheme.CreatePaneHeader("EMITTERS & SUB-DAG", treeHeaderRight);
        DockPanel.SetDock(catHead, Dock.Top);
        DockPanel.SetDock(catalogWrap, Dock.Top);
        DockPanel.SetDock(treeHead, Dock.Top);
        DockPanel.SetDock(searchWrap, Dock.Top);
        dock.Children.Add(catHead);
        dock.Children.Add(catalogWrap);
        dock.Children.Add(treeHead);
        dock.Children.Add(searchWrap);
        dock.Children.Add(new ScrollViewer { Padding = new Thickness(6, 4, 6, 8), Content = _emitterTreeList });

        return new Border
        {
            Background = UiEditorTheme.DockBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = dock,
        };
    }

    private Border BuildBottomDrawer()
    {
        var tabRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _dtabHistoryBtn, _dtabDiagBtn, _dtabLogBtn },
        };
        var rightRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _undoPolicyWrap, _drawerToggleBtn },
        };
        var headDock = new DockPanel();
        DockPanel.SetDock(rightRow, Dock.Right);
        headDock.Children.Add(rightRow);
        headDock.Children.Add(tabRow);

        var header = new Border
        {
            Height = 32,
            Padding = new Thickness(10, 0),
            Background = UiEditorTheme.PaneHeaderBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headDock,
        };

        var root = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(_drawerScroll);

        return new Border
        {
            Height = 168,
            Background = UiEditorTheme.DrawerBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = root,
        };
    }

    private Control BuildStatusBar()
    {
        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = ".avfx v5", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.SuccessText, VerticalAlignment = VerticalAlignment.Center },
                _statusMsgText,
            },
        };
        var shortcuts = new TextBlock
        {
            Text = "Space Play · ,/. Step · 1/2/3 Mode · Ctrl+O/S/Z/Y",
            FontSize = 10.5,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = UiEditorTheme.Dim,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 14 };
        Grid.SetColumn(left, 0);
        Grid.SetColumn(_statusStatsText, 1);
        Grid.SetColumn(shortcuts, 2);
        grid.Children.Add(left);
        grid.Children.Add(_statusStatsText);
        grid.Children.Add(shortcuts);

        return new Border
        {
            Background = UiEditorTheme.StatusBarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = grid,
        };
    }

    private static Button MakeDrawerTab(string iconPath, string label, TextBlock countText, Action onClick)
    {
        var cntBadge = new Border
        {
            Background = UiEditorTheme.InsetBg,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 0),
            Child = countText,
        };
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Subtle, 11.5),
                new TextBlock { Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
                cntBadge,
            },
        };
        var btn = new Button
        {
            Content = row,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(9, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void OnStudioKeyDown(object? sender, KeyEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (e.Key == Key.Z) { _model.Undo(); e.Handled = true; }
            else if (e.Key == Key.Y) { _model.Redo(); e.Handled = true; }
            else if (e.Key == Key.S) { _ = ExecuteSaveAsync(saveAs: e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; }
            else if (e.Key == Key.O) { _ = ExecuteOpenFileAsync(); e.Handled = true; }
            return;
        }
        switch (e.Key)
        {
            case Key.Space: TogglePlayback(); e.Handled = true; break;
            case Key.OemComma: StopPlayback(); _model.SeekTick(_model.CurrentTick - 1); e.Handled = true; break;
            case Key.OemPeriod: StopPlayback(); _model.SeekTick(_model.CurrentTick + 1); e.Handled = true; break;
            case Key.D1: _model.SetWorkspaceMode(VfxWorkspaceMode.Author); e.Handled = true; break;
            case Key.D2: _model.SetWorkspaceMode(VfxWorkspaceMode.CompareAB); e.Handled = true; break;
            case Key.D3: _model.SetWorkspaceMode(VfxWorkspaceMode.Audit); e.Handled = true; break;
        }
    }

    private void TogglePlayback()
    {
        _model.IsPlaying = !_model.IsPlaying;
        if (_model.IsPlaying) _playTimer.Start(); else _playTimer.Stop();
        UpdatePlayButtonVisual();
    }

    private void StopPlayback()
    {
        _model.IsPlaying = false;
        _playTimer.Stop();
        UpdatePlayButtonVisual();
    }

    private void UpdatePlayButtonVisual()
    {
        if (_playBtn.Content is StackPanel sp && sp.Children.Count >= 2)
        {
            sp.Children[0] = UiEditorTheme.CreateIcon(_model.IsPlaying ? VfxEditorTheme.IconPause : UiEditorTheme.IconPlay, Brushes.White, 12, filled: true);
            if (sp.Children[1] is TextBlock tb) tb.Text = _model.IsPlaying ? "Pause" : "Play";
        }
    }

    private void OnPlayTick(object? sender, EventArgs e)
    {
        _playAccumulator += _model.PlaybackSpeed;
        if (_playAccumulator >= 1.0)
        {
            int step = (int)_playAccumulator;
            _playAccumulator -= step;
            int next = _model.CurrentTick + step;
            if (next > VfxEditorWorkspaceModel.MaxTimelineTick)
            {
                if (_model.LoopPlayback) next %= VfxEditorWorkspaceModel.MaxTimelineTick + 1;
                else { next = VfxEditorWorkspaceModel.MaxTimelineTick; StopPlayback(); }
            }
            _model.SeekTick(next);
        }
    }

    private void OnModelStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) RefreshView();
        else Dispatcher.UIThread.Post(RefreshView);
    }

    private void RefreshView()
    {
        _syncingUi = true;
        try
        {
            VfxEffectDocument doc = _model.ActiveDocument;
            VfxProposalRecord? staged = _model.StagedProposal;
            bool isAudit = _model.WorkspaceMode == VfxWorkspaceMode.Audit;

            // Row 1: Loopback pill & flush-bottom multi-document tabs.
            _loopbackText.Text = _model.LoopbackServer is { } srv
                ? $"Loopback :{srv.Discovery.Port}"
                : "Local Session";
            _saveBtn.Background = _model.IsActiveDocumentDirty ? UiEditorTheme.Primary : UiEditorTheme.RaisedBg;
            _saveBtn.BorderBrush = _model.IsActiveDocumentDirty ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong;
            _autoHotReloadToggle.IsChecked = _model.AutoHotReloadEnabled;
            VfxEditorTheme.ApplyToggleStyle(_autoHotReloadToggle);
            RebuildDocTabs(doc.Id);

            // Row 2: Mode-aware toolbar state.
            VfxEditorTheme.SetSegmentActive(_segAuthorBtn, _model.WorkspaceMode == VfxWorkspaceMode.Author);
            VfxEditorTheme.SetSegmentActive(_segCompareBtn, _model.WorkspaceMode == VfxWorkspaceMode.CompareAB, violetAccent: true);
            VfxEditorTheme.SetSegmentActive(_segAuditBtn, isAudit, violetAccent: true);
            _comparePendingBadge.IsVisible = staged is not null;

            _authorToolbarGroup.IsVisible = !isAudit;
            _auditToolbarGroup.IsVisible = isAudit;
            UpdatePlayButtonVisual();
            _timecodeText.Text = $"t={_model.CurrentTick:00} · {_model.CurrentTick / 60.0:0.00}s @ 60Hz";
            _loopToggle.IsChecked = _model.LoopPlayback; VfxEditorTheme.ApplyToggleStyle(_loopToggle);
            _gridToggle.IsChecked = _model.ShowGrid; VfxEditorTheme.ApplyToggleStyle(_gridToggle);
            _boundsToggle.IsChecked = _model.ShowBounds; VfxEditorTheme.ApplyToggleStyle(_boundsToggle);
            _gizmosToggle.IsChecked = _model.ShowGizmos; VfxEditorTheme.ApplyToggleStyle(_gizmosToggle);
            _subEmittersToggle.IsChecked = _model.ShowSubEmitters; VfxEditorTheme.ApplyToggleStyle(_subEmittersToggle);
            _overdrawToggle.IsChecked = _model.ShowOverdraw; VfxEditorTheme.ApplyToggleStyle(_overdrawToggle, warnAccent: true);
            _lightingToggle.IsChecked = _model.ShowLighting; VfxEditorTheme.ApplyToggleStyle(_lightingToggle);

            VfxEditorTheme.SetSegmentActive(_auditDesktopBtn, _model.AuditTier == VfxAuditTier.Desktop);
            VfxEditorTheme.SetSegmentActive(_auditMobileBtn, _model.AuditTier == VfxAuditTier.Mobile);
            if (_model.AuditEntries.Count > 0)
            {
                bool mob = _model.AuditTier == VfxAuditTier.Mobile;
                int pass = _model.AuditEntries.Count(e => mob ? e.MobileBudgetPass : e.DesktopBudgetPass);
                _auditChipText.Text = $"{pass}/{_model.AuditEntries.Count} {(mob ? "Mobile" : "Desktop")} PASS";
            }

            // Row 3: Workspace layout & Left Dock.
            _leftDockHost.IsVisible = !isAudit;
            _leftSplitter.IsVisible = !isAudit;
            _workspaceGrid.ColumnDefinitions = isAudit
                ? new ColumnDefinitions("0,0,*,3,356")
                : new ColumnDefinitions("272,3,*,3,356");
            _authorCenterHost.IsVisible = !isAudit;
            _auditPanel.IsVisible = isAudit;

            RebuildCatalogGrid(doc.Id);
            RebuildEmitterTree(doc);

            // Row 4: Bottom Drawer.
            _drawerHost.Height = _model.BottomDrawerExpanded ? 168 : 32;
            _drawerScroll.IsVisible = _model.BottomDrawerExpanded;
            _drawerToggleBtn.Content = UiEditorTheme.CreateIcon(
                _model.BottomDrawerExpanded ? VfxEditorTheme.IconChevronDown : VfxEditorTheme.IconChevronUp,
                UiEditorTheme.Muted, 12);
            _undoPolicyWrap.IsVisible = _model.BottomDrawerTab == VfxBottomDrawerTab.History;
            _undoPolicyCombo.SelectedIndex = _model.SelectiveUndoPolicy == VfxSelectiveUndoPolicy.AbortOnOverlap ? 1 : 0;
            RebuildBottomDrawer(doc);

            // Row 5: Status Bar.
            VfxBudgetSummary budget = _model.ComputeCurrentBudgetSummary();
            _statusMsgText.Text = _model.StatusMessage;
            _statusMsgText.Foreground = _model.StatusIsWarning ? UiEditorTheme.WarningText : UiEditorTheme.Muted;
            _statusStatsText.Text = $"Peak {budget.PeakLiveParticles} · Overdraw {budget.EstimatedPeakOverdraw:0.00}× · Desktop {(budget.DesktopBudgetPass ? "PASS" : "WARN")} · Mobile {(budget.MobileBudgetPass ? "PASS" : "WARN")} · 60 Hz";
        }
        finally
        {
            _syncingUi = false;
        }

        if (_model.WorkspaceMode == VfxWorkspaceMode.Audit)
        {
            _auditPanel.Refresh();
        }
        else
        {
            _viewportPanel.Render();
            _timelinePanel.Refresh();
        }
        _inspectorPanel.Refresh();
    }

    private void RebuildDocTabs(string activeId)
    {
        _docTabsStrip.Children.Clear();
        foreach (VfxOpenDocumentTabInfo tab in _model.GetOpenDocumentTabs())
        {
            bool active = tab.DocumentId == activeId;
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    UiEditorTheme.CreateDot(VfxEditorTheme.TemplateAccent(tab.DocumentId), 7, 3.5),
                    new TextBlock { Text = tab.DocumentId, FontSize = 11.5, FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal, Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center },
                },
            };
            if (tab.IsDirty)
                row.Children.Add(UiEditorTheme.CreateDot(UiEditorTheme.Warning, 6, 3));
            row.Children.Add(UiEditorTheme.CreatePill($"r{tab.Revision}", UiEditorTheme.InsetBg, active ? UiEditorTheme.AccentBorder : UiEditorTheme.Line, active ? UiEditorTheme.AccentLight : UiEditorTheme.Subtle, 9.5));

            string captured = tab.DocumentId;
            var btn = new Button
            {
                Content = row,
                Height = 31,
                MinHeight = 31,
                Padding = new Thickness(10, 0),
                CornerRadius = new CornerRadius(7, 7, 0, 0),
                Background = active ? UiEditorTheme.ToolbarBg : Brushes.Transparent,
                BorderBrush = active ? UiEditorTheme.Line : Brushes.Transparent,
                BorderThickness = active ? new Thickness(1, 1, 1, 0) : new Thickness(0),
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            btn.Click += (_, _) => _model.ActivateDocument(captured);
            _docTabsStrip.Children.Add(btn);
        }
    }

    private void RebuildCatalogGrid(string activeId)
    {
        _catalogGrid.Children.Clear();
        _catalogGrid.RowDefinitions.Clear();
        string[] templates = VfxEditorWorkspaceModel.ShowcaseTemplates;
        int rows = (templates.Length + 1) / 2;
        for (int r = 0; r < rows; ++r) _catalogGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int i = 0; i < templates.Length; ++i)
        {
            string tpl = templates[i];
            bool active = activeId.Contains(tpl, StringComparison.OrdinalIgnoreCase);
            bool isGpu = tpl == "gpu_ember_storm";
            var top = new DockPanel();
            Border tierPill = UiEditorTheme.CreatePill(
                isGpu ? "GPU" : "CPU",
                isGpu ? VfxEditorTheme.OrangeSoft : UiEditorTheme.CyanSoft,
                isGpu ? VfxEditorTheme.OrangeBorder : UiEditorTheme.CyanBorder,
                isGpu ? VfxEditorTheme.OrangeText : UiEditorTheme.CyanText, 8.5);
            DockPanel.SetDock(tierPill, Dock.Right);
            top.Children.Add(tierPill);
            top.Children.Add(new TextBlock
            {
                Text = VfxEditorTheme.ShortTemplateLabel(tpl),
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = UiEditorTheme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var btn = new Button
            {
                Content = top,
                Padding = new Thickness(7, 5),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = active ? UiEditorTheme.AccentSoft : UiEditorTheme.CardBg,
                BorderBrush = active ? UiEditorTheme.AccentBorder : UiEditorTheme.Line,
                BorderThickness = new Thickness(1),
            };
            string captured = tpl;
            btn.Click += (_, _) => _model.LoadTemplate(captured, stageDefaultMobileProposal: captured == "impact_metal");
            Grid.SetRow(btn, i / 2);
            Grid.SetColumn(btn, i % 2);
            _catalogGrid.Children.Add(btn);
        }
    }

    private void RebuildEmitterTree(VfxEffectDocument doc)
    {
        _emitterCountBadge.Text = doc.Emitters.Count.ToString();
        _emitterTreeList.Children.Clear();
        string q = _model.EmitterSearchFilter.Trim();

        foreach (VfxEmitterModel em in doc.Emitters)
        {
            if (q.Length > 0 &&
                !em.Id.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !em.RenderMode.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(em.AiLocked && "locked".Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            bool selected = em.Id == _model.SelectedEmitterId;
            bool visible = _model.IsEmitterVisible(em.Id);
            string captured = em.Id;

            var visBtn = new Button
            {
                Content = UiEditorTheme.CreateIcon(visible ? VfxEditorTheme.IconEye : VfxEditorTheme.IconEyeOff, visible ? UiEditorTheme.Dim : UiEditorTheme.ErrorText, 11),
                Width = 22, Height = 22, MinWidth = 22, MinHeight = 22, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(visBtn, "Toggle Preview Visibility");
            visBtn.Click += (_, _) => _model.ToggleEmitterVisibility(captured);

            var lockBtn = new Button
            {
                Content = UiEditorTheme.CreateIcon(em.AiLocked ? VfxEditorTheme.IconLock : VfxEditorTheme.IconUnlock, em.AiLocked ? UiEditorTheme.WarningText : UiEditorTheme.Dim, 11),
                Width = 22, Height = 22, MinWidth = 22, MinHeight = 22, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Background = em.AiLocked ? UiEditorTheme.WarningSoft : Brushes.Transparent,
                BorderBrush = em.AiLocked ? UiEditorTheme.WarningBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(lockBtn, "Toggle AI Edit Lock");
            lockBtn.Click += (_, _) => _model.ToggleEmitterLock(captured);

            var rightControls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    UiEditorTheme.CreatePill(
                        em.SimulationTier == VfxSimulationTierKind.GpuCompute ? "GPU" : "CPU",
                        em.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeSoft : UiEditorTheme.CyanSoft,
                        em.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeBorder : UiEditorTheme.CyanBorder,
                        em.SimulationTier == VfxSimulationTierKind.GpuCompute ? VfxEditorTheme.OrangeText : UiEditorTheme.CyanText, 8.5),
                    visBtn,
                    lockBtn,
                },
            };

            var leftInfo = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(em.TriggeredOnly ? 12 : 0, 0, 0, 0),
                Children =
                {
                    UiEditorTheme.CreateDot(VfxEditorTheme.RenderModeBrush(em.RenderMode), 7, 2),
                    new TextBlock
                    {
                        Text = em.TriggeredOnly ? $"↳ {em.Id}" : em.Id,
                        FontSize = 11.5,
                        FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                        Foreground = UiEditorTheme.Ink,
                        Opacity = visible ? 1.0 : 0.45,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            };
            if (em.TriggeredOnly)
            {
                leftInfo.Children.Add(UiEditorTheme.CreatePill("Sub", VfxEditorTheme.PinkSoft, VfxEditorTheme.PinkAccent, VfxEditorTheme.PinkText, 8.5));
            }

            var rowDock = new DockPanel();
            DockPanel.SetDock(rightControls, Dock.Right);
            rowDock.Children.Add(rightControls);
            rowDock.Children.Add(leftInfo);

            var rowBorder = new Border
            {
                Height = 30,
                Padding = new Thickness(6, 0),
                CornerRadius = new CornerRadius(6),
                Background = selected ? UiEditorTheme.AccentSoft : Brushes.Transparent,
                BorderBrush = selected ? UiEditorTheme.AccentBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = rowDock,
            };
            rowBorder.PointerPressed += (_, e) =>
            {
                if (e.Source is Control c && c is Button) return;
                _model.SelectEmitter(captured);
            };
            _emitterTreeList.Children.Add(rowBorder);
        }
    }

    private void RebuildBottomDrawer(VfxEffectDocument doc)
    {
        IReadOnlyList<VfxHistoryTransaction> history = _model.History;
        VfxBudgetSummary budget = _model.ComputeCurrentBudgetSummary();

        _cntHistoryText.Text = history.Count.ToString();
        _cntDiagText.Text = budget.MobileBudgetPass ? "PASS" : "WARN";
        _cntDiagText.Foreground = budget.MobileBudgetPass ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText;
        _cntLogText.Text = _model.ProtocolLog.Count.ToString();

        StyleDrawerTab(_dtabHistoryBtn, _model.BottomDrawerTab == VfxBottomDrawerTab.History);
        StyleDrawerTab(_dtabDiagBtn, _model.BottomDrawerTab == VfxBottomDrawerTab.Diagnostics);
        StyleDrawerTab(_dtabLogBtn, _model.BottomDrawerTab == VfxBottomDrawerTab.ProtocolLog);

        _drawerContent.Children.Clear();
        if (_model.BottomDrawerTab == VfxBottomDrawerTab.History)
        {
            if (history.Count == 0)
            {
                _drawerContent.Children.Add(new TextBlock { Text = "No committed edits yet. Accept an AI proposal or adjust a parameter to record a revision.", FontSize = 11.5, Foreground = UiEditorTheme.Subtle });
                return;
            }
            foreach (VfxHistoryTransaction tx in history.Reverse())
            {
                bool canSelectiveUndo = tx.Actor == VfxActorKind.Agent && !tx.Undone;
                string txId = tx.TransactionId;
                var rowDock = new DockPanel();
                if (tx.Undone)
                {
                    Border pill = UiEditorTheme.CreatePill("Selectively Undone", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, 9.5);
                    DockPanel.SetDock(pill, Dock.Right);
                    rowDock.Children.Add(pill);
                }
                else if (canSelectiveUndo)
                {
                    Button suBtn = VfxEditorTheme.MakeMiniChip("↺ Selective Undo AI", () => _model.SelectiveUndoTransaction(txId, _model.SelectiveUndoPolicy), violet: true);
                    DockPanel.SetDock(suBtn, Dock.Right);
                    rowDock.Children.Add(suBtn);
                }

                bool isAi = tx.Actor == VfxActorKind.Agent;
                var left = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        UiEditorTheme.CreatePill($"r{tx.RevisionAfter}", UiEditorTheme.InsetBg, UiEditorTheme.Line, UiEditorTheme.Subtle, 9.5),
                        UiEditorTheme.CreatePill(isAi ? "AI" : "Human", isAi ? VfxEditorTheme.VioletSoft : UiEditorTheme.AccentSoft, isAi ? VfxEditorTheme.VioletBorder : UiEditorTheme.AccentBorder, isAi ? VfxEditorTheme.VioletText : UiEditorTheme.AccentLight, 9.5),
                        new TextBlock { Text = tx.Summary, FontSize = 11.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center },
                    },
                };
                rowDock.Children.Add(left);

                _drawerContent.Children.Add(new Border
                {
                    Background = UiEditorTheme.CardBg,
                    BorderBrush = UiEditorTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(9, 5),
                    Opacity = tx.Undone ? 0.5 : 1.0,
                    Child = rowDock,
                });
            }
        }
        else if (_model.BottomDrawerTab == VfxBottomDrawerTab.Diagnostics)
        {
            VfxCompileResult compile = VfxBinaryCompiler.Compile(doc, _model.Session.Policy.MobileSmokeTickBudget);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1.2*,*"), ColumnSpacing = 12 };
            var leftChecks = new StackPanel
            {
                Spacing = 5,
                Children =
                {
                    MakeDiagRow(compile.IsOk, $"Binary .avfx v5 Compile ({compile.AvfxBytes?.Length ?? 0} B)", $"SHA {compile.SemanticHash?[..Math.Min(10, compile.SemanticHash.Length)] ?? "n/a"}"),
                    MakeDiagRow(true, "60 Hz Deterministic Simulation & Sub-Emitter DAG", $"Seed {doc.Seed} · {doc.Emitters.Count} emitters"),
                    MakeDiagRow(budget.MobileBudgetPass, "Mobile Overdraw & Particle Budget", $"{budget.EstimatedPeakOverdraw:0.00}× / 4.00× · Peak {budget.PeakLiveParticles}"),
                },
            };
            var rightMeters = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    MakeMeter("Desktop Overdraw", budget.EstimatedPeakOverdraw, 24.0, budget.DesktopBudgetPass ? UiEditorTheme.Primary : UiEditorTheme.Error),
                    MakeMeter("Mobile Overdraw", budget.EstimatedPeakOverdraw, 4.0, budget.MobileBudgetPass ? UiEditorTheme.Success : UiEditorTheme.Warning),
                },
            };
            Grid.SetColumn(leftChecks, 0);
            Grid.SetColumn(rightMeters, 1);
            grid.Children.Add(leftChecks);
            grid.Children.Add(rightMeters);
            _drawerContent.Children.Add(grid);
        }
        else
        {
            foreach (VfxProtocolLogEntry entry in _model.ProtocolLog)
            {
                IBrush barCol = entry.Kind switch
                {
                    "ai" => UiEditorTheme.ComponentAccent,
                    "warn" => UiEditorTheme.Warning,
                    "err" => UiEditorTheme.Error,
                    _ => UiEditorTheme.Success,
                };
                _drawerContent.Children.Add(new Border
                {
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = barCol,
                    BorderThickness = new Thickness(2.5, 0, 0, 0),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = entry.Timestamp, FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim },
                            new TextBlock { Text = entry.Method, FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.CyanText },
                            new TextBlock { Text = entry.Detail, FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted },
                        },
                    },
                });
            }
        }
    }

    private async Task ExecuteOpenFileAsync()
    {
        StopPlayback();
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Atlantis VFX Source (.vfx.json)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Atlantis VFX Source") { Patterns = ["*.vfx.json", "*.json"] },
            ],
        });
        string? localPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath)) return;
        try
        {
            _model.OpenFile(localPath);
        }
        catch (Exception ex)
        {
            _model.AppendProtocolLog("err", "vfx.open", ex.Message);
            RefreshView();
        }
    }

    private async Task<bool> ExecuteSaveAsync(bool saveAs) =>
        await SaveDocumentTabAsync(_model.ActiveDocument.Id, saveAs);

    private async Task<bool> SaveDocumentTabAsync(string documentId, bool forceSaveAs)
    {
        StopPlayback();
        string? boundPath = _model.GetDocumentPath(documentId);
        string? targetPath = boundPath;
        if (forceSaveAs || string.IsNullOrWhiteSpace(targetPath))
        {
            string suggested = documentId.Replace("fx.", "", StringComparison.OrdinalIgnoreCase);
            if (!suggested.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase))
                suggested += ".vfx.json";
            IStorageFile? picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Save VFX Source ({documentId})",
                SuggestedFileName = suggested,
                DefaultExtension = "json",
                FileTypeChoices =
                [
                    new FilePickerFileType("Atlantis VFX Source") { Patterns = ["*.vfx.json"] },
                ],
            });
            targetPath = picked?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetPath)) return false;
        }

        VfxSaveResult res = _model.SaveDocumentById(documentId, targetPath, forceOverwrite: false);
        if (res.Ok) return true;

        if (res.ErrorCode is "FileAlreadyExists" or "FileChanged" or "FileDeletedExternally")
        {
            bool overwrite = await ShowOverwriteConfirmDialogAsync(res.ErrorCode, targetPath, res.Message);
            if (!overwrite) return false;
            VfxSaveResult retry = _model.SaveDocumentById(
                documentId,
                targetPath,
                forceOverwrite: true,
                expectedTargetSha256: res.DiskSha256);
            return retry.Ok;
        }
        return false;
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseWithoutPrompt) return;
        IReadOnlyList<string> dirtyIds = _model.GetDirtyDocumentIds();
        if (dirtyIds.Count == 0) return;

        e.Cancel = true;
        int choice = await ShowDirtyCloseDialogAsync(dirtyIds);
        if (choice == 0) return; // Cancel
        if (choice == 1) // Save All
        {
            foreach (string id in dirtyIds)
            {
                if (!await SaveDocumentTabAsync(id, forceSaveAs: false)) return;
            }
        }
        _allowCloseWithoutPrompt = true;
        Close();
    }

    private async Task<bool> ShowOverwriteConfirmDialogAsync(string errorCode, string targetPath, string detail)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title = $"Confirm Overwrite ({errorCode})",
            Width = 460,
            Height = 178,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.DockBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
        };
        Button overwriteBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconSave, "Overwrite File", () => { confirmed = true; dlg.Close(); }, primary: true);
        Button cancelBtn = VfxEditorTheme.MakeToolButton(null, "Cancel", () => dlg.Close());
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = $"{detail}\nTarget: {Path.GetFileName(targetPath)}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = UiEditorTheme.WarningText },
                new TextBlock { Text = "Overwrite is bound to the inspected disk SHA-256 so concurrent external writes remain protected.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = UiEditorTheme.Muted },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelBtn, overwriteBtn },
                },
            },
        };
        await dlg.ShowDialog(this);
        return confirmed;
    }

    private async Task<int> ShowDirtyCloseDialogAsync(IReadOnlyList<string> dirtyIds)
    {
        int choice = 0; // 0 = Cancel, 1 = Save All, 2 = Discard
        var dlg = new Window
        {
            Title = "Unsaved VFX Drafts",
            Width = 440,
            Height = 164,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.DockBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
        };
        Button saveBtn = VfxEditorTheme.MakeToolButton(UiEditorTheme.IconSave, "Save All", () => { choice = 1; dlg.Close(); }, primary: true);
        Button discardBtn = VfxEditorTheme.MakeToolButton(null, "Discard", () => { choice = 2; dlg.Close(); }, dangerAccent: true);
        Button cancelBtn = VfxEditorTheme.MakeToolButton(null, "Cancel", () => { choice = 0; dlg.Close(); });
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = $"Unsaved changes in: {string.Join(", ", dirtyIds)}.\nSave all dirty drafts before closing?",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = UiEditorTheme.Ink,
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelBtn, discardBtn, saveBtn },
                },
            },
        };
        await dlg.ShowDialog(this);
        return choice;
    }

    private static void StyleDrawerTab(Button btn, bool active)
    {
        btn.Background = active ? UiEditorTheme.RaisedBg : Brushes.Transparent;
        btn.BorderBrush = active ? UiEditorTheme.LineStrong : Brushes.Transparent;
        btn.Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle;
    }

    private static Border MakeDiagRow(bool ok, string label, string detail)
    {
        var dock = new DockPanel();
        var right = new TextBlock { Text = detail, FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(new TextBlock
        {
            Text = $"{(ok ? "✓" : "⚠")} {label}",
            FontSize = 11.5,
            Foreground = ok ? UiEditorTheme.SuccessText : UiEditorTheme.WarningText,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return new Border
        {
            Background = UiEditorTheme.CardBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 5),
            Child = dock,
        };
    }

    private static StackPanel MakeMeter(string title, double val, double max, IBrush fill)
    {
        double frac = Math.Clamp(val / max, 0.03, 1.0);
        var top = new DockPanel();
        var readout = new TextBlock { Text = $"{val:0.00}× / {max:0.0}×", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Muted };
        DockPanel.SetDock(readout, Dock.Right);
        top.Children.Add(readout);
        top.Children.Add(new TextBlock { Text = title, FontSize = 11, Foreground = UiEditorTheme.Ink });
        var bar = new Border
        {
            Height = 7,
            CornerRadius = new CornerRadius(4),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = frac * 240.0,
                CornerRadius = new CornerRadius(4),
                Background = fill,
            },
        };
        return new StackPanel { Spacing = 4, Children = { top, bar } };
    }
}
