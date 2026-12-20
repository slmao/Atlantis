using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Core;

namespace Atlantis.Editor.UiEditor;

// Studio Avalonia UI Editor shell matching EditorVisuals dark theme: doc tabs, 3-section toolbar, 3-pane splitters, zoom overlay, drawer, and status bar (Spec 0250 R2).
public sealed class UiEditorWindow : Window
{
    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Action<UiEditorWorkspaceModel>? _onTogglePlaytest;

    private readonly StackPanel _docTabsStrip = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Border _loopbackPill = new() { CornerRadius = new CornerRadius(999), Padding = new Thickness(9, 0), Height = 24, BorderThickness = new Thickness(1) };
    private readonly Border _loopbackDot = new() { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _loopbackText = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, VerticalAlignment = VerticalAlignment.Center };

    private readonly Button _undoBtn;
    private readonly Button _redoBtn;
    private readonly Button _editModeBtn;
    private readonly Button _previewModeBtn;
    private readonly Button _enBtn;
    private readonly Button _zhBtn;
    private readonly ComboBox _presetCombo;
    private readonly ComboBox _themeCombo;
    private readonly ComboBox _controllerCombo;
    private readonly ToggleButton _safeToggle;
    private readonly ToggleButton _snapToggle;
    private readonly ToggleButton _gridToggle;
    private readonly Button _playtestBtn;
    private readonly TextBlock _playtestLabel = new() { Text = "Playtest", FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _zoomLabel = new() { Text = "Fit", FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink, MinWidth = 38, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private readonly TextBlock _sbValidity = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sbPath = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _sbBatches = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sbRev = new() { FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center };

    private bool _syncingPreset;

    public UiEditorWindow(
        UiEditorWorkspaceModel workspace,
        Action<UiEditorWorkspaceModel>? onTogglePlaytest = null)
    {
        _workspace = workspace;
        _onTogglePlaytest = onTogglePlaytest;

        Title = "Atlantis UI Editor";
        Width = 1380;
        Height = 860;
        Background = UiEditorTheme.AppBg;
        Foreground = UiEditorTheme.Ink;
        FontFamily = UiEditorTheme.UiFont;

        _undoBtn = MakeIconButton(UiEditorTheme.IconUndo, "Undo (Ctrl+Z)", () => _workspace.Undo(out _));
        _redoBtn = MakeIconButton(UiEditorTheme.IconRedo, "Redo (Ctrl+Y)", () => _workspace.Redo(out _));
        _editModeBtn = MakeSegmentButton(UiEditorTheme.IconEdit, "Edit", () => _workspace.SetMode(UiEditorMode.Edit));
        _previewModeBtn = MakeSegmentButton(UiEditorTheme.IconPlay, "Preview", () => _workspace.SetMode(UiEditorMode.InteractivePreview), filledIcon: true);
        _enBtn = MakeSegmentButton(null, "EN", () => _workspace.SetLocale("en"));
        _zhBtn = MakeSegmentButton(null, "中文", () => _workspace.SetLocale("zh-CN"));

        _presetCombo = new ComboBox
        {
            ItemsSource = UiViewportPreset.BuiltIn.Select(static p => p.Name).ToList(),
            SelectedIndex = 0,
            Width = 152,
            Height = 28,
            MinHeight = 28,
            FontSize = 11.5,
            FontFamily = UiEditorTheme.MonoFont,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _presetCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingPreset) return;
            int idx = _presetCombo.SelectedIndex;
            if (idx >= 0 && idx < UiViewportPreset.BuiltIn.Count)
                _workspace.SetViewportPreset(UiViewportPreset.BuiltIn[idx]);
        };

        _themeCombo = new ComboBox
        {
            Width = 126,
            Height = 28,
            MinHeight = 28,
            FontSize = 11,
            FontFamily = UiEditorTheme.MonoFont,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        _themeCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingPreset) return;
            if (_themeCombo.SelectedItem is string spec) _workspace.SetDocumentTheme(spec);
        };

        _controllerCombo = new ComboBox
        {
            Width = 132,
            Height = 28,
            MinHeight = 28,
            FontSize = 11,
            FontFamily = UiEditorTheme.MonoFont,
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(6),
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = false,
        };
        _controllerCombo.SelectionChanged += (_, _) =>
        {
            if (_syncingPreset) return;
            if (_controllerCombo.SelectedItem is string entry)
            {
                int sep = entry.IndexOf(':');
                if (sep > 0 && sep + 1 < entry.Length)
                    _workspace.SetPreviewControllerPage(entry.Substring(0, sep), entry.Substring(sep + 1));
            }
        };

        _safeToggle = MakeOverlayToggle("Safe Area", _workspace.ShowSafeAreaOverlay, v => _workspace.SetShowSafeAreaOverlay(v));
        _snapToggle = MakeOverlayToggle("Snap", _workspace.SnapEnabled, v => _workspace.SetSnapEnabled(v));
        _gridToggle = MakeOverlayToggle("Grid", _workspace.ShowGrid, v => _workspace.SetShowGrid(v));

        var playRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        playRow.Children.Add(UiEditorTheme.CreateIcon(UiEditorTheme.IconPlay, UiEditorTheme.SuccessText, 11, filled: true));
        playRow.Children.Add(_playtestLabel);
        _playtestBtn = new Button
        {
            Content = playRow,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(6),
            IsVisible = _onTogglePlaytest is not null,
        };
        _playtestBtn.Click += (_, _) => _onTogglePlaytest?.Invoke(_workspace);

        var shell = new Grid { RowDefinitions = new RowDefinitions("38,42,*,Auto,24") };

        Control header = BuildStudioHeader();
        Grid.SetRow(header, 0);
        shell.Children.Add(header);

        Control toolbar = BuildStudioToolbar();
        Grid.SetRow(toolbar, 1);
        shell.Children.Add(toolbar);

        Control workspaceGrid = BuildThreePaneWorkspace();
        Grid.SetRow(workspaceGrid, 2);
        shell.Children.Add(workspaceGrid);

        var bottomDrawer = new UiBottomDrawerPanel(_workspace);
        Grid.SetRow(bottomDrawer, 3);
        shell.Children.Add(bottomDrawer);

        Control statusBar = BuildStatusBar();
        Grid.SetRow(statusBar, 4);
        shell.Children.Add(statusBar);

        Content = shell;

        KeyDown += OnShortcutKeyDown;
        // Marshal background loopback syncs onto the Avalonia UI thread without coupling Model to Avalonia (Spec 0249 R2).
        _workspace.SetUiThreadDispatcher(PostToUi);
        _workspace.StateChanged += OnWorkspaceStateChanged;
        Closed += (_, _) =>
        {
            _workspace.StateChanged -= OnWorkspaceStateChanged;
            _workspace.SetUiThreadDispatcher(null);
        };
        RefreshChrome();
    }

    public UiEditorWorkspaceModel Workspace => _workspace;

    private Control BuildStudioHeader()
    {
        var brandMark = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(5),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromUInt32(0xFF2867EB), 0), new GradientStop(Color.FromUInt32(0xFF38BDF8), 1) },
            },
            Child = UiEditorTheme.CreateIcon(UiEditorTheme.IconBrandGrid, Brushes.White, 11),
        };
        var brandRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        brandRow.Children.Add(brandMark);
        brandRow.Children.Add(new TextBlock { Text = "Atlantis UI Editor", FontWeight = FontWeight.Bold, FontSize = 12.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });

        var brandBorder = new Border
        {
            Padding = new Thickness(0, 0, 12, 0),
            Margin = new Thickness(0, 0, 10, 0),
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = brandRow,
        };

        var loopRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        loopRow.Children.Add(_loopbackDot);
        loopRow.Children.Add(_loopbackText);
        _loopbackPill.Child = loopRow;

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(brandBorder, Dock.Left);
        DockPanel.SetDock(_loopbackPill, Dock.Right);
        dock.Children.Add(brandBorder);
        dock.Children.Add(_loopbackPill);
        dock.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _docTabsStrip,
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
        var leftGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        leftGroup.Children.Add(MakeGhostTool(UiEditorTheme.IconNewFile, "New", () => _workspace.NewDocument("untitled-ui")));
        leftGroup.Children.Add(MakeGhostTool(UiEditorTheme.IconFolder, "Open…", async () => await OpenDocumentAsync()));
        leftGroup.Children.Add(MakeGhostTool(UiEditorTheme.IconSave, "Save", async () => await SaveDocumentAsync()));
        leftGroup.Children.Add(MakeGhostTool(UiEditorTheme.IconFolder, "Asset", async () => await ImportAssetAsync()));
        leftGroup.Children.Add(UiEditorTheme.CreateSeparatorV());
        leftGroup.Children.Add(_undoBtn);
        leftGroup.Children.Add(_redoBtn);

        var centerGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        centerGroup.Children.Add(WrapSegmented(_editModeBtn, _previewModeBtn));
        centerGroup.Children.Add(UiEditorTheme.CreateSeparatorV());
        centerGroup.Children.Add(_presetCombo);
        centerGroup.Children.Add(_themeCombo);
        centerGroup.Children.Add(_controllerCombo);
        centerGroup.Children.Add(WrapSegmented(_enBtn, _zhBtn));
        centerGroup.Children.Add(UiEditorTheme.CreateSeparatorV());
        centerGroup.Children.Add(_safeToggle);
        centerGroup.Children.Add(_snapToggle);
        centerGroup.Children.Add(_gridToggle);

        var rightGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        rightGroup.Children.Add(_playtestBtn);

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(leftGroup, Dock.Left);
        DockPanel.SetDock(rightGroup, Dock.Right);
        dock.Children.Add(leftGroup);
        dock.Children.Add(rightGroup);
        dock.Children.Add(centerGroup);

        return new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0),
            Child = dock,
        };
    }

    private Control BuildThreePaneWorkspace()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("268,4,*,4,328") };

        var left = new UiHierarchyPalettePanel(_workspace);
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var splitL = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitL, 1);
        grid.Children.Add(splitL);

        // Center stage: UiCanvasControl + floating bottom-right Zoom pill.
        var stageGrid = new Grid();
        stageGrid.Children.Add(new UiCanvasControl(_workspace));
        stageGrid.Children.Add(BuildZoomPillOverlay());
        Grid.SetColumn(stageGrid, 2);
        grid.Children.Add(stageGrid);

        var splitR = new GridSplitter { Background = UiEditorTheme.LineSubtle, ResizeDirection = GridResizeDirection.Columns };
        Grid.SetColumn(splitR, 3);
        grid.Children.Add(splitR);

        var right = new UiInspectorPanel(_workspace);
        Grid.SetColumn(right, 4);
        grid.Children.Add(right);

        return grid;
    }

    private Control BuildZoomPillOverlay()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(MakeZoomBtn("−", () => StepZoom(-0.15)));
        row.Children.Add(_zoomLabel);
        row.Children.Add(MakeZoomBtn("+", () => StepZoom(0.15)));
        var fitBtn = MakeZoomBtn("Fit", () => _workspace.SetZoomFactor(null));
        fitBtn.Width = double.NaN;
        fitBtn.Padding = new Thickness(6, 0);
        row.Children.Add(fitBtn);

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 14, 12),
            Padding = new Thickness(6, 3),
            Background = UiEditorTheme.Alpha(0xE0, 0x14161C),
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = row,
        };
    }

    private Control BuildStatusBar()
    {
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(_sbValidity);
        left.Children.Add(_sbPath);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_sbBatches);
        right.Children.Add(_sbRev);

        var dock = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(left);

        return new Border
        {
            Background = UiEditorTheme.StatusBarBg,
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = dock,
        };
    }

    private void StepZoom(double delta)
    {
        double current = _workspace.ZoomFactor ?? 0.75;
        _workspace.SetZoomFactor(current + delta);
    }

    private async System.Threading.Tasks.Task OpenDocumentAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open UI Document", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) _workspace.OpenFile(path, out _);
    }

    private async System.Threading.Tasks.Task ImportAssetAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import Font or Image Asset", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            string subdir = path.EndsWith(".afont.json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ? "fonts" : "images";
            _workspace.ImportAssetFile(path, subdir, out _, out _);
        }
    }

    private async System.Threading.Tasks.Task SaveDocumentAsync()
    {
        if (!string.IsNullOrWhiteSpace(_workspace.BackingPath))
        {
            _workspace.Save();
            return;
        }
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save UI Document",
            SuggestedFileName = (_workspace.DocumentId ?? "ui") + ".ui.json",
        });
        if (file?.TryGetLocalPath() is { } path) _workspace.Save(path);
    }

    private void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.Z) { _workspace.Undo(out _); e.Handled = true; }
        else if (e.Key == Key.Y) { _workspace.Redo(out _); e.Handled = true; }
        else if (e.Key == Key.S) { _ = SaveDocumentAsync(); e.Handled = true; }
    }

    private void OnWorkspaceStateChanged() => PostToUi(RefreshChrome);

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private void RefreshChrome()
    {
        string dirty = _workspace.HasUnsavedChanges ? " *" : "";
        Title = $"Atlantis UI Editor — {_workspace.DocumentId ?? "(empty)"}{dirty} (r{_workspace.Revision})";

        RebuildDocumentTabs();

        // Loopback status pill.
        if (_workspace.LoopbackServer is { } srv)
        {
            _loopbackPill.Background = UiEditorTheme.SuccessSoft;
            _loopbackPill.BorderBrush = UiEditorTheme.SuccessBorder;
            _loopbackDot.Background = UiEditorTheme.Success;
            _loopbackText.Foreground = UiEditorTheme.SuccessText;
            _loopbackText.Text = $"MCP Loopback · :{srv.Port} · Preview-Only";
        }
        else
        {
            _loopbackPill.Background = UiEditorTheme.RaisedBg;
            _loopbackPill.BorderBrush = UiEditorTheme.LineStrong;
            _loopbackDot.Background = UiEditorTheme.Dim;
            _loopbackText.Foreground = UiEditorTheme.Subtle;
            _loopbackText.Text = "Loopback Offline";
        }

        _undoBtn.IsEnabled = _workspace.CanUndo;
        _redoBtn.IsEnabled = _workspace.CanRedo;

        StyleSegment(_editModeBtn, _workspace.Mode == UiEditorMode.Edit);
        StyleSegment(_previewModeBtn, _workspace.Mode == UiEditorMode.InteractivePreview);
        StyleSegment(_enBtn, !string.Equals(_workspace.Locale, "zh-CN", StringComparison.OrdinalIgnoreCase));
        StyleSegment(_zhBtn, string.Equals(_workspace.Locale, "zh-CN", StringComparison.OrdinalIgnoreCase));

        _syncingPreset = true;
        int pIdx = UiViewportPreset.BuiltIn.ToList().FindIndex(p => string.Equals(p.Name, _workspace.ViewportPreset.Name, StringComparison.Ordinal));
        if (pIdx >= 0) _presetCombo.SelectedIndex = pIdx;

        // Sync project theme selector & preview controller switcher (Spec 0252 R4).
        var themes = _workspace.ProjectCatalog?.Themes.Themes.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
        if (themes is { Count: > 0 })
        {
            _themeCombo.IsVisible = true;
            _themeCombo.ItemsSource = themes;
            string? curTheme = _workspace.Document?.Theme?.Specifier;
            int tIdx = curTheme is not null ? themes.IndexOf(curTheme) : -1;
            if (tIdx >= 0) _themeCombo.SelectedIndex = tIdx;
        }
        else
        {
            _themeCombo.IsVisible = false;
        }

        var ctrlEntries = new System.Collections.Generic.List<string>();
        foreach (var kv in _workspace.GetPreviewControllers())
            foreach (string page in kv.Value)
                ctrlEntries.Add($"{kv.Key}:{page}");
        _controllerCombo.IsVisible = ctrlEntries.Count > 0;
        if (ctrlEntries.Count > 0) _controllerCombo.ItemsSource = ctrlEntries;
        _syncingPreset = false;

        _safeToggle.IsChecked = _workspace.ShowSafeAreaOverlay;
        _snapToggle.IsChecked = _workspace.SnapEnabled;
        _gridToggle.IsChecked = _workspace.ShowGrid;

        bool playing = _workspace.IsPlaytestActive;
        _playtestLabel.Text = playing ? "Stop Playtest" : "Playtest";
        _playtestBtn.Background = playing ? UiEditorTheme.ErrorSoft : UiEditorTheme.SuccessSoft;
        _playtestBtn.BorderBrush = playing ? UiEditorTheme.ErrorBorder : UiEditorTheme.SuccessBorder;
        _playtestLabel.Foreground = playing ? UiEditorTheme.ErrorText : UiEditorTheme.SuccessText;

        _zoomLabel.Text = _workspace.ZoomFactor.HasValue ? $"{(int)Math.Round(_workspace.ZoomFactor.Value * 100)}%" : "Fit";

        // Status bar.
        int errors = _workspace.Diagnostics.Count(static d => d.Severity == UiDiagnosticSeverity.Error);
        _sbValidity.Text = errors == 0 ? "● Valid (0 errors)" : $"● {errors} error(s)";
        _sbValidity.Foreground = errors == 0 ? UiEditorTheme.Success : UiEditorTheme.Error;
        _sbPath.Text = _workspace.BackingPath ?? "(unsaved draft)";

        int batchCount = _workspace.LastGoodBatches?.Batches.Length ?? 0;
        string fontState = _workspace.ProjectCatalog?.HasBakedFonts == true ? "OFL .afont" : "Fallback";
        _sbBatches.Text = $"Batches: {batchCount} · {fontState} · 0 B/frame";
        _sbRev.Text = $"Rev r{_workspace.Revision} · LastGood r{_workspace.LastGoodRevision}";
    }

    private void RebuildDocumentTabs()
    {
        _docTabsStrip.Children.Clear();
        string? activePath = _workspace.BackingPath;
        bool addedActive = false;

        foreach (string screenFile in _workspace.ProjectScreenFiles)
        {
            bool isActive = activePath is not null && string.Equals(Path.GetFullPath(screenFile), Path.GetFullPath(activePath), StringComparison.OrdinalIgnoreCase);
            if (isActive) addedActive = true;
            string captured = screenFile;
            _docTabsStrip.Children.Add(CreateDocTab(
                Path.GetFileName(screenFile),
                isActive,
                isActive && _workspace.HasUnsavedChanges,
                isActive ? $"r{_workspace.Revision}" : null,
                () => { if (!isActive) _workspace.OpenFile(captured, out _); }));
        }

        if (!addedActive && _workspace.DocumentId is not null)
        {
            string title = !string.IsNullOrWhiteSpace(activePath) ? Path.GetFileName(activePath) : _workspace.DocumentId + ".ui.json";
            _docTabsStrip.Children.Add(CreateDocTab(title, true, _workspace.HasUnsavedChanges, $"r{_workspace.Revision}", () => { }));
        }
    }

    private static Button CreateDocTab(string label, bool active, bool dirty, string? revText, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        if (dirty) row.Children.Add(UiEditorTheme.CreateDot(UiEditorTheme.Warning, 6, 3));
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = active ? UiEditorTheme.Ink : UiEditorTheme.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrEmpty(revText))
        {
            row.Children.Add(new Border
            {
                Background = UiEditorTheme.InsetBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Child = new TextBlock { Text = revText, FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Subtle },
            });
        }

        var btn = new Button
        {
            Content = row,
            Height = 31,
            MinHeight = 31,
            Padding = new Thickness(12, 0),
            Background = active ? UiEditorTheme.ToolbarBg : Brushes.Transparent,
            BorderBrush = active ? UiEditorTheme.Line : Brushes.Transparent,
            BorderThickness = new Thickness(1, 1, 1, 0),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeGhostTool(string iconPath, string label, Action onClick)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        sp.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Muted, 13));
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = sp,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(6),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeIconButton(string iconPath, string tip, Action onClick)
    {
        var btn = new Button
        {
            Content = UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Ink, 13),
            Width = 28,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(6),
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeSegmentButton(string? iconPath, string label, Action onClick, bool filledIcon = false)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        if (iconPath is not null) sp.Children.Add(UiEditorTheme.CreateIcon(iconPath, UiEditorTheme.Ink, 11, filledIcon));
        sp.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var btn = new Button
        {
            Content = sp,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(10, 0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border WrapSegmented(params Button[] buttons)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (Button b in buttons) sp.Children.Add(b);
        return new Border
        {
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(2),
            Child = sp,
        };
    }

    private static void StyleSegment(Button btn, bool active)
    {
        btn.Background = active ? UiEditorTheme.Primary : Brushes.Transparent;
        btn.Foreground = active ? Brushes.White : UiEditorTheme.Subtle;
    }

    private static ToggleButton MakeOverlayToggle(string label, bool initial, Action<bool> onChanged)
    {
        var t = new ToggleButton
        {
            Content = label,
            IsChecked = initial,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(9, 0),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(6),
        };
        t.IsCheckedChanged += (_, _) => onChanged(t.IsChecked == true);
        return t;
    }

    private static Button MakeZoomBtn(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Width = 22,
            Height = 22,
            MinHeight = 22,
            Padding = new Thickness(0),
            FontSize = 11,
            FontFamily = UiEditorTheme.MonoFont,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            Foreground = UiEditorTheme.Subtle,
            CornerRadius = new CornerRadius(4),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
