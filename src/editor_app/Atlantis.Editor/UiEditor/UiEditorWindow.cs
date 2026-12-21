using System;
using System.Collections.Generic;
using System.Globalization;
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
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Editor.UiEditor;

// Studio Avalonia UI Editor shell matching EditorVisuals dark theme: doc tabs, 3-section toolbar, 3-pane splitters, zoom overlay, drawer, and status bar (Spec 0250 R2).
public sealed class UiEditorWindow : Window
{
    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Action<UiEditorWorkspaceModel>? _onTogglePlaytest;

    private readonly StackPanel _docTabsStrip = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _loopbackBtn = new()
    {
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(9, 0),
        Height = 24,
        MinHeight = 24,
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Flyout _authFlyout = new() { Placement = PlacementMode.BottomEdgeAlignedRight };
    private readonly StackPanel _authFlyoutBody = new() { Spacing = 8, Width = 286 };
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
    private readonly Button _statesBtn;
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
    private bool _allowCloseWithoutPrompt;

    public UiEditorWindow(
        UiEditorWorkspaceModel workspace,
        Action<UiEditorWorkspaceModel>? onTogglePlaytest = null,
        bool suppressClosePrompt = false)
    {
        _workspace = workspace;
        _onTogglePlaytest = onTogglePlaytest;
        _allowCloseWithoutPrompt = suppressClosePrompt;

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

        _statesBtn = new Button
        {
            Content = "States",
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            Foreground = UiEditorTheme.Ink,
            CornerRadius = new CornerRadius(6),
        };
        ToolTip.SetTip(_statesBtn, "Edit document state controllers (e.g. saveState: noSave / hasSave)");
        _statesBtn.Click += async (_, _) => await OpenControllersDialogAsync();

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
        Closing += OnWindowClosing;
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
        _loopbackBtn.Content = loopRow;
        _authFlyout.Content = new Border
        {
            Background = UiEditorTheme.CardBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            Child = _authFlyoutBody,
        };
        _authFlyout.Opening += (_, _) => RebuildAuthFlyoutContent();
        _loopbackBtn.Flyout = _authFlyout;
        ToolTip.SetTip(_loopbackBtn, "Click to manage live AI authoring authorization");

        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(brandBorder, Dock.Left);
        DockPanel.SetDock(_loopbackBtn, Dock.Right);
        dock.Children.Add(brandBorder);
        dock.Children.Add(_loopbackBtn);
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
        centerGroup.Children.Add(_statesBtn);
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

    private async Task OpenDocumentAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open UI Document", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await OpenFilePathSafeAsync(path);
    }

    // Guards cross-project dirty drafts and same-ID copies before opening a file from disk (Spec 0269 R1).
    internal async Task<bool> OpenFilePathSafeAsync(string path)
    {
        if (_workspace.TryGetOpenTabByPath(path, out UiOpenDocumentTab? existing) && existing is not null)
        {
            await ActivateOpenTabAsync(existing);
            return true;
        }

        UiOpenFileImpact impact = _workspace.InspectOpenFileImpact(path);
        if (impact.ConflictKind == UiOpenFileConflictKind.DirtyProjectSwitch)
        {
            string choice = await ShowChoiceDialogAsync(
                "Switch UI Project",
                $"{impact.DirtyTabCount} open UI document(s) have unsaved changes. Save or discard before switching projects?",
                new[] { ("save", "Save All", true), ("discard", "Discard All", false), ("cancel", "Cancel", false) },
                cancelChoiceId: "cancel");
            if (choice == "save")
            {
                foreach (UiOpenDocumentTab tab in _workspace.GetOpenTabs().Where(static t => t.HasUnsavedChanges).ToArray())
                {
                    _workspace.SwitchToDocument(tab.DocumentId);
                    if (!await SaveDocumentAsync() || _workspace.HasUnsavedChanges) return false;
                }
                return _workspace.OpenFileWithResolution(path, allowDiscardDirtyOnProjectSwitch: false, allowReplaceSameDocumentId: false, out _);
            }
            if (choice == "discard")
                return _workspace.OpenFileWithResolution(path, allowDiscardDirtyOnProjectSwitch: true, allowReplaceSameDocumentId: false, out _);
            return false;
        }
        if (impact.ConflictKind == UiOpenFileConflictKind.DuplicateDocumentId)
        {
            string choice = await ShowChoiceDialogAsync(
                "Duplicate Document ID",
                $"Document ID '{impact.CandidateDocumentId}' is already open from '{impact.ExistingPath ?? "(unsaved)"}'. Keep current draft, open as a separate copy, or replace?",
                new[] { ("keep", "Keep Current", true), ("copy", "Open as Copy", false), ("replace", "Replace Current", false) },
                cancelChoiceId: "keep");
            if (choice == "copy") return _workspace.OpenFileAsUniqueCopy(path, out _);
            if (choice == "replace")
            {
                bool ok = _workspace.OpenFileWithResolution(path, allowDiscardDirtyOnProjectSwitch: false, allowReplaceSameDocumentId: true, out _);
                if (!ok)
                {
                    string confirm = await ShowChoiceDialogAsync(
                        "Unsaved Changes on Existing Tab",
                        $"Discard unsaved edits in '{impact.CandidateDocumentId}' and open '{Path.GetFileName(path)}'?",
                        new[] { ("cancel", "Keep Current", true), ("discard", "Discard & Replace", false) },
                        cancelChoiceId: "cancel");
                    if (confirm == "discard")
                        return _workspace.OpenFileWithResolution(path, allowDiscardDirtyOnProjectSwitch: true, allowReplaceSameDocumentId: true, out _);
                }
                return ok;
            }
            return false;
        }
        return _workspace.OpenOrActivateFile(path, out _);
    }

    private async Task ImportAssetAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import Font or Image Asset", AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            string subdir = path.EndsWith(".afont.json", StringComparison.OrdinalIgnoreCase) ||
                            path.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                            path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)
                ? "fonts"
                : "images";
            _workspace.ImportAssetFile(path, subdir, out _, out _);
        }
    }

    private async Task<bool> SaveDocumentAsync()
    {
        if (!string.IsNullOrWhiteSpace(_workspace.BackingPath))
        {
            if (_workspace.HasExternalDiskChange(out _))
            {
                string choice = await ShowChoiceDialogAsync(
                    "External Disk Change",
                    $"'{Path.GetFileName(_workspace.BackingPath)}' was modified outside the UI Editor. Overwrite disk or reload?",
                    new[] { ("overwrite", "Overwrite Disk", true), ("reload", "Reload Disk", false), ("cancel", "Cancel", false) });
                if (choice == "reload") { _workspace.ReloadFromDisk(out _); return true; }
                if (choice != "overwrite") return false;
                return _workspace.Save(forceOverwrite: true).Ok;
            }
            return _workspace.Save().Ok;
        }
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save UI Document",
            SuggestedFileName = (_workspace.DocumentId ?? "ui") + ".ui.json",
        });
        if (file?.TryGetLocalPath() is { } path) return _workspace.Save(path).Ok;
        return false;
    }

    private async Task ActivateOpenTabAsync(UiOpenDocumentTab tab)
    {
        _workspace.SwitchToDocument(tab.DocumentId);
        if (_workspace.HasExternalDiskChange(tab.DocumentId, out _))
        {
            string choice = await ShowChoiceDialogAsync(
                "External Disk Change",
                $"'{tab.DisplayName}' changed on disk since it was opened. Keep your in-memory draft or reload from disk?",
                new[] { ("keep", "Keep Draft", true), ("reload", "Reload from Disk", false) },
                cancelChoiceId: "keep");
            if (choice == "reload") _workspace.ReloadFromDisk(out _);
        }
    }

    private async Task CloseTabAsync(UiOpenDocumentTab tab)
    {
        if (!tab.HasUnsavedChanges)
        {
            _workspace.CloseDocument(tab.DocumentId);
            return;
        }
        string choice = await ShowChoiceDialogAsync(
            "Unsaved Changes",
            $"Save changes to '{tab.DisplayName}' before closing?",
            new[] { ("save", "Save", true), ("discard", "Discard", false), ("cancel", "Cancel", false) });
        if (choice == "save")
        {
            _workspace.SwitchToDocument(tab.DocumentId);
            if (await SaveDocumentAsync() && !_workspace.HasUnsavedChanges)
                _workspace.CloseDocument(tab.DocumentId);
        }
        else if (choice == "discard")
        {
            _workspace.CloseDocument(tab.DocumentId, forceDiscard: true);
        }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseWithoutPrompt || !_workspace.HasAnyUnsavedChanges) return;
        e.Cancel = true;
        int dirtyCount = _workspace.GetOpenTabs().Count(static t => t.HasUnsavedChanges);
        string choice = await ShowChoiceDialogAsync(
            "Unsaved UI Drafts",
            $"{dirtyCount} open UI document(s) have unsaved changes. Save before closing?",
            new[] { ("save", "Save All", true), ("discard", "Discard All", false), ("cancel", "Cancel", false) });
        if (choice == "save")
        {
            foreach (UiOpenDocumentTab tab in _workspace.GetOpenTabs().Where(static t => t.HasUnsavedChanges).ToArray())
            {
                _workspace.SwitchToDocument(tab.DocumentId);
                if (!await SaveDocumentAsync()) return;
            }
            _allowCloseWithoutPrompt = true;
            Close();
        }
        else if (choice == "discard")
        {
            _workspace.DiscardAllOpenDocuments();
            _allowCloseWithoutPrompt = true;
            Close();
        }
    }

    private void RebuildAuthFlyoutContent()
    {
        _authFlyoutBody.Children.Clear();
        bool hasServer = _workspace.LoopbackServer is not null;
        string docText = _workspace.DocumentId ?? "(none)";
        string selText = _workspace.SelectedNodeId ?? "(none)";
        string summary = _workspace.GetAiAuthorizationSummary();
        bool activeOnDoc = hasServer && _workspace.IsAiAuthorizedOnActiveDocument;

        _authFlyoutBody.Children.Add(new TextBlock { Text = "AI AUTHORIZATION", FontSize = 11, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.Muted });
        _authFlyoutBody.Children.Add(new TextBlock
        {
            Text = $"Doc: {docText} · Target: {selText}\nPolicy: {summary}",
            FontSize = 11,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = activeOnDoc ? UiEditorTheme.WarningText : UiEditorTheme.Subtle,
            TextWrapping = TextWrapping.Wrap,
        });

        var saveCheck = new CheckBox
        {
            Content = "Allow AI Disk Save (ui.save)",
            IsChecked = _workspace.AiDiskSaveAuthorized,
            IsEnabled = hasServer && _workspace.DocumentId is not null && activeOnDoc,
            FontSize = 11.5,
            Foreground = UiEditorTheme.Ink,
        };
        saveCheck.IsCheckedChanged += (_, _) =>
        {
            // Toggle only AllowAiDiskSave without re-reading current selection or widening scope (Spec 0269 R3).
            if (_workspace.AiAuthorizationMode != UiAiAuthorizationMode.PreviewOnly)
            {
                _workspace.SetAiDiskSaveAllowed(saveCheck.IsChecked == true);
                RebuildAuthFlyoutContent();
            }
        };

        Button MakeModeBtn(string label, UiAiAuthorizationMode mode, bool selected)
        {
            var b = new Button
            {
                Content = label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 28,
                MinHeight = 28,
                Padding = new Thickness(10, 0),
                FontSize = 11.5,
                IsEnabled = mode == UiAiAuthorizationMode.PreviewOnly || (hasServer && _workspace.DocumentId is not null),
                Background = selected ? UiEditorTheme.AccentSoft : UiEditorTheme.RaisedBg,
                BorderBrush = selected ? UiEditorTheme.AccentBorder : UiEditorTheme.LineStrong,
                Foreground = selected ? Brushes.White : UiEditorTheme.Ink,
                CornerRadius = new CornerRadius(6),
            };
            b.Click += (_, _) =>
            {
                bool allowSave = mode != UiAiAuthorizationMode.PreviewOnly && saveCheck.IsChecked == true;
                _workspace.SetAiAuthorization(mode, allowDiskSave: allowSave);
                RebuildAuthFlyoutContent();
            };
            return b;
        }

        _authFlyoutBody.Children.Add(MakeModeBtn("Preview-Only (Default, No AI Writes)", UiAiAuthorizationMode.PreviewOnly, !activeOnDoc));
        _authFlyoutBody.Children.Add(MakeModeBtn($"Selected Target ({selText})", UiAiAuthorizationMode.SelectedTarget, activeOnDoc && _workspace.AiAuthorizationMode == UiAiAuthorizationMode.SelectedTarget));
        _authFlyoutBody.Children.Add(MakeModeBtn($"Current Document ({docText})", UiAiAuthorizationMode.CurrentDocument, activeOnDoc && _workspace.AiAuthorizationMode == UiAiAuthorizationMode.CurrentDocument));
        _authFlyoutBody.Children.Add(saveCheck);

        var revokeBtn = new Button
        {
            Content = "Revoke AI Authorization",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Height = 28,
            MinHeight = 28,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            IsEnabled = _workspace.Session.Policy.AllowAiDraftWrites || _workspace.Session.Policy.AllowAiDiskSave,
            Background = UiEditorTheme.ErrorSoft,
            BorderBrush = UiEditorTheme.ErrorBorder,
            Foreground = UiEditorTheme.ErrorText,
            CornerRadius = new CornerRadius(6),
        };
        revokeBtn.Click += (_, _) =>
        {
            _workspace.RevokeAiAuthorization();
            _authFlyout.Hide();
        };
        _authFlyoutBody.Children.Add(revokeBtn);
    }

    private async Task OpenControllersDialogAsync()
    {
        if (_workspace.Document is null) return;
        var dlg = new Window
        {
            Title = "Document State Controllers",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.CardBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
        };

        var root = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        var existingList = new StackPanel { Spacing = 4 };
        void RefreshExisting()
        {
            existingList.Children.Clear();
            if (_workspace.Document is null || _workspace.Document.Controllers.Count == 0)
            {
                existingList.Children.Add(new TextBlock { Text = "No controllers authored yet.", FontSize = 11.5, Foreground = UiEditorTheme.Dim });
                return;
            }
            foreach (UiControllerDefinition c in _workspace.Document.Controllers)
            {
                string cname = c.Name;
                var row = new DockPanel();
                var rm = new Button { Content = "Remove", Height = 22, MinHeight = 22, Padding = new Thickness(7, 0), FontSize = 10.5, Background = UiEditorTheme.ErrorSoft, BorderBrush = UiEditorTheme.ErrorBorder, Foreground = UiEditorTheme.ErrorText, CornerRadius = new CornerRadius(4) };
                rm.Click += (_, _) => { _workspace.RemoveControllerOperation(cname); RefreshExisting(); };
                DockPanel.SetDock(rm, Dock.Right);
                row.Children.Add(rm);
                row.Children.Add(new TextBlock { Text = $"{c.Name} [{string.Join(", ", c.Pages)}] ({c.Gears.Count} gear(s))", FontSize = 11.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
                existingList.Children.Add(row);
            }
        }
        RefreshExisting();
        root.Children.Add(new TextBlock { Text = "EXISTING CONTROLLERS", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.Muted });
        root.Children.Add(existingList);
        root.Children.Add(new Border { Height = 1, Background = UiEditorTheme.Line });

        var nameBox = new TextBox { Text = "saveState", PlaceholderText = "Controller name (e.g. saveState)", Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
        var pagesBox = new TextBox { Text = "noSave, hasSave", PlaceholderText = "Pages comma-separated", Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
        var targetBox = new TextBox { Text = _workspace.SelectedNodeId ?? _workspace.Document.Root.Id, PlaceholderText = "Target node ID", Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
        var propCombo = new ComboBox { ItemsSource = new[] { "disabled", "visible", "opacity", "text", "label", "color", "backgroundColor", "borderColor", "borderWidth" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var valsBox = new TextBox { Text = "noSave=true, hasSave=false", PlaceholderText = "page=value pairs (e.g. noSave=true, hasSave=false)", Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };

        root.Children.Add(new TextBlock { Text = "ADD / UPDATE CONTROLLER", FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = UiEditorTheme.Muted });
        root.Children.Add(nameBox);
        root.Children.Add(pagesBox);
        root.Children.Add(targetBox);
        root.Children.Add(propCombo);
        root.Children.Add(valsBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Close", Height = 28, MinHeight = 28, Padding = new Thickness(12, 0), Background = UiEditorTheme.RaisedBg, BorderBrush = UiEditorTheme.LineStrong, CornerRadius = new CornerRadius(6) };
        cancelBtn.Click += (_, _) => dlg.Close();
        var saveBtn = new Button { Content = "Save Controller", Height = 28, MinHeight = 28, Padding = new Thickness(12, 0), Background = UiEditorTheme.Primary, BorderBrush = UiEditorTheme.PrimaryBorder, Foreground = Brushes.White, CornerRadius = new CornerRadius(6) };
        saveBtn.Click += (_, _) =>
        {
            string cname = (nameBox.Text ?? "").Trim();
            string[] pages = (pagesBox.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (string.IsNullOrEmpty(cname) || pages.Length == 0) return;
            // Merge into existing controller gears (or create new) and commit via undoable SetController op (Spec 0259 R2).
            UiControllerDefinition? existing = _workspace.Document?.Controllers.FirstOrDefault(c => string.Equals(c.Name, cname, StringComparison.Ordinal));
            UiControllerDefinition def = existing is not null ? existing.DeepClone() : new UiControllerDefinition { Name = cname, DefaultPage = pages[0] };
            def.Pages.Clear();
            def.Pages.AddRange(pages);
            if (!def.Pages.Contains(def.DefaultPage, StringComparer.Ordinal)) def.DefaultPage = pages[0];
            string target = (targetBox.Text ?? "").Trim();
            string prop = propCombo.SelectedItem as string ?? "visible";
            if (!string.IsNullOrEmpty(target))
            {
                var gear = new UiControllerGear { Target = target, Property = prop };
                foreach (string entry in (valsBox.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int eq = entry.IndexOf('=');
                    if (eq <= 0) continue;
                    string page = entry[..eq].Trim();
                    string rawVal = entry[(eq + 1)..].Trim();
                    if (prop is "visible" or "disabled")
                        gear.PageValues[page] = UiPropValue.FromBool(bool.TryParse(rawVal, out bool bv) && bv);
                    else if (prop is "opacity" or "borderWidth" && double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        gear.PageValues[page] = UiPropValue.FromDouble(dv);
                    else if (prop is "color" or "backgroundColor" or "borderColor" && rawVal.Split(';', StringSplitOptions.TrimEntries) is { Length: 4 } ch &&
                             double.TryParse(ch[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double cr) &&
                             double.TryParse(ch[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double cg) &&
                             double.TryParse(ch[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double cb) &&
                             double.TryParse(ch[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double ca))
                        gear.PageValues[page] = UiPropValue.FromVec4(cr, cg, cb, ca);
                    else
                        gear.PageValues[page] = UiPropValue.FromString(rawVal);
                }
                if (gear.PageValues.Count > 0)
                {
                    def.Gears.RemoveAll(g => string.Equals(g.Target, target, StringComparison.Ordinal) && string.Equals(g.Property, prop, StringComparison.Ordinal));
                    def.Gears.Add(gear);
                }
            }
            _workspace.SetControllerOperation(def);
            RefreshExisting();
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(saveBtn);
        root.Children.Add(buttons);
        dlg.Content = root;
        await dlg.ShowDialog(this);
    }

    private async Task<string> ShowChoiceDialogAsync(
        string title,
        string message,
        IReadOnlyList<(string Id, string Label, bool Primary)> choices,
        string? cancelChoiceId = null)
    {
        // Closing via X/Esc always falls back to the explicit safe cancelChoiceId (never the last destructive button) (Spec 0269 R1).
        string result = cancelChoiceId ?? "cancel";
        var dlg = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.CardBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
        };
        var root = new StackPanel { Spacing = 14, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = message, FontSize = 12.5, Foreground = UiEditorTheme.Ink, TextWrapping = TextWrapping.Wrap });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (id, label, primary) in choices)
        {
            string cid = id;
            var btn = new Button
            {
                Content = label,
                Height = 28,
                MinHeight = 28,
                Padding = new Thickness(12, 0),
                Background = primary ? UiEditorTheme.Primary : UiEditorTheme.RaisedBg,
                BorderBrush = primary ? UiEditorTheme.PrimaryBorder : UiEditorTheme.LineStrong,
                Foreground = primary ? Brushes.White : UiEditorTheme.Ink,
                CornerRadius = new CornerRadius(6),
            };
            btn.Click += (_, _) => { result = cid; dlg.Close(); };
            row.Children.Add(btn);
        }
        root.Children.Add(row);
        dlg.Content = root;
        await dlg.ShowDialog(this);
        return result;
    }

    private void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F8)
        {
            _workspace.JumpToNextDiagnostic();
            e.Handled = true;
            return;
        }
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            if (e.Key == Key.L) { _workspace.AlignSelected(Atlantis.Ui.Authoring.UiAlignMode.Left); e.Handled = true; return; }
            if (e.Key == Key.R) { _workspace.AlignSelected(Atlantis.Ui.Authoring.UiAlignMode.Right); e.Handled = true; return; }
            if (e.Key == Key.T) { _workspace.AlignSelected(Atlantis.Ui.Authoring.UiAlignMode.Top); e.Handled = true; return; }
            if (e.Key == Key.B) { _workspace.AlignSelected(Atlantis.Ui.Authoring.UiAlignMode.Bottom); e.Handled = true; return; }
        }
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

        // Live loopback & AI authorization status pill (Spec 0254 R2).
        if (_workspace.LoopbackServer is { } srv)
        {
            string authSummary = _workspace.GetAiAuthorizationSummary();
            bool aiGrantedHere = _workspace.IsAiAuthorizedOnActiveDocument;
            _loopbackBtn.Background = aiGrantedHere ? UiEditorTheme.WarningSoft : UiEditorTheme.SuccessSoft;
            _loopbackBtn.BorderBrush = aiGrantedHere ? UiEditorTheme.WarningBorder : UiEditorTheme.SuccessBorder;
            _loopbackDot.Background = aiGrantedHere ? UiEditorTheme.Warning : UiEditorTheme.Success;
            _loopbackText.Foreground = aiGrantedHere ? UiEditorTheme.WarningText : UiEditorTheme.SuccessText;
            _loopbackText.Text = $"MCP Loopback · :{srv.Port} · {authSummary}";
        }
        else
        {
            _loopbackBtn.Background = UiEditorTheme.RaisedBg;
            _loopbackBtn.BorderBrush = UiEditorTheme.LineStrong;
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
        IReadOnlyList<UiOpenDocumentTab> openTabs = _workspace.GetOpenTabs();
        var openPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Render all open tabs preserving per-document revision, dirty dot, and safe close action (Spec 0254 R1).
        foreach (UiOpenDocumentTab tab in openTabs)
        {
            if (!string.IsNullOrWhiteSpace(tab.BackingPath))
                openPaths.Add(Path.GetFullPath(tab.BackingPath));
            UiOpenDocumentTab captured = tab;
            _docTabsStrip.Children.Add(CreateDocTab(
                tab.DisplayName,
                tab.IsActive,
                tab.HasUnsavedChanges,
                $"r{tab.Revision}",
                () => { if (!captured.IsActive) _ = ActivateOpenTabAsync(captured); },
                () => _ = CloseTabAsync(captured)));
        }

        // Render unopened project screen files; clicking opens them without resetting existing tabs.
        foreach (string screenFile in _workspace.ProjectScreenFiles)
        {
            string full = Path.GetFullPath(screenFile);
            if (openPaths.Contains(full)) continue;
            string captured = screenFile;
            _docTabsStrip.Children.Add(CreateDocTab(
                Path.GetFileName(screenFile),
                active: false,
                dirty: false,
                revText: null,
                onClick: () => _ = OpenFilePathSafeAsync(captured),
                onClose: null));
        }
    }

    private static Control CreateDocTab(string label, bool active, bool dirty, string? revText, Action onClick, Action? onClose)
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

        var selectBtn = new Button
        {
            Content = row,
            Height = 31,
            MinHeight = 31,
            Padding = new Thickness(10, 0, onClose is not null ? 4 : 10, 0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };
        selectBtn.Click += (_, _) => onClick();

        var containerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        containerRow.Children.Add(selectBtn);
        if (onClose is not null)
        {
            var closeBtn = new Button
            {
                Content = "×",
                Width = 18,
                Height = 18,
                MinHeight = 18,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 5, 0),
                FontSize = 12,
                Foreground = UiEditorTheme.Subtle,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(closeBtn, "Close tab");
            closeBtn.Click += (_, _) => onClose();
            containerRow.Children.Add(closeBtn);
        }

        return new Border
        {
            Height = 31,
            Background = active ? UiEditorTheme.ToolbarBg : Brushes.Transparent,
            BorderBrush = active ? UiEditorTheme.Line : Brushes.Transparent,
            BorderThickness = new Thickness(1, 1, 1, 0),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Child = containerRow,
        };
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
