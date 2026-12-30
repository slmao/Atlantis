using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private Border BuildWorkspaceCommandBar()
    {
        _saveDirtyDot.IsVisible = false;
        _saveDirtyDot.Margin = new Thickness(5, 0, 0, 0);
        _save.Classes.Add("workspace-command");
        _save.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            WorkspaceRow(EditorVisuals.WorkspaceLabel(EditorVisuals.Save, text ?? "Save"), _saveDirtyDot));
        EditorVisuals.WorkspaceGlyph(_undo, EditorVisuals.Undo, "");
        EditorVisuals.WorkspaceGlyph(_redo, EditorVisuals.Redo, "");
        EditorVisuals.WorkspaceGlyph(_toolbarStats, EditorVisuals.Chart, "");
        EditorVisuals.WorkspaceGlyph(_toolbarResetLayout, EditorVisuals.Layout, "");
        _toolbarStats.Click += (_, _) => OpenSceneStatistics();
        _toolbarResetLayout.IsVisible = _workspaceStore is not null;
        _toolbarResetLayout.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanResetWorkspace())
            {
                UpdateWorkspaceReset();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _toolbarResetLayout.Click += (_, _) => _resetWorkspaceAction?.Invoke();
        ToolTip.SetShowOnDisabled(_toolbarResetLayout, true);
        AutomationProperties.SetName(_toolbarStats, "Scene statistics");
        ToolTip.SetTip(_toolbarStats, "Scene statistics");
        AutomationProperties.SetName(_toolbarResetLayout, "Reset Workspace Layout");

        _retryApply.Content = "Apply";
        _retryApply.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Upload, text ?? "Apply"));
        _retryApply.Padding = new Thickness(11, 4);
        AutomationProperties.SetName(_retryApply, "Apply current document or retry");
        ToolTip.SetTip(_retryApply, "Apply current document to Runtime");
        ToolTip.SetShowOnDisabled(_retryApply, true);

        foreach (Button button in new[] { _save, _undo, _redo, _play, _pause, _step })
        {
            AutomationProperties.SetName(button, button.Content?.ToString());
            ToolTip.SetTip(button, ReferenceEquals(button, _save) ? "Save (Ctrl+S)" : button.Content);
            ToolTip.SetShowOnDisabled(button, true);
            button.Classes.Add("workspace-command");
        }
        foreach (Button button in new[] { _play, _pause, _step }) button.MinHeight = 26;
        UpdateTransportPresentation();

        var transport = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_play, _pause, _step)
        };
        var center = new Grid { Children = { transport } };

        _transportState.FontSize = 11.5;
        _transportState.VerticalAlignment = VerticalAlignment.Center;
        _transportState.Margin = new Thickness(6, 0, 0, 0);
        var transportPill = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 3),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_transportDot, _transportState),
        };

        var rightUtilities = WorkspaceRow(_toolbarStats, _toolbarResetLayout, EditorVisuals.Divider(20), _retryApply);
        rightUtilities.HorizontalAlignment = HorizontalAlignment.Right;
        var right = EditorVisuals.Columns("Auto,*,Auto", transportPill, new Border(), rightUtilities);
        var left = WorkspaceRow(_save, EditorVisuals.Divider(20), _undo, _redo);
        var bar = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0),
            Height = 42,
            Child = EditorVisuals.Columns("*,Auto,*", left, center, right),
        };
        bar.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 1140;
            if (compact == _transportCompact) return;
            _transportCompact = compact;
            UpdateTransportPresentation();
        };
        return bar;
    }

    private void UpdateTransportPresentation()
    {
        bool labels = !_transportCompact;
        _play.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.WorkspaceLabel(PlaytestActive ? EditorVisuals.StopSquare : EditorVisuals.Play,
                PlaytestActive ? "Stop" : (labels ? "Play" : "")));
        _pause.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Pause, labels ? "Pause" : ""));
        _step.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Step, labels ? "Step" : ""));
        foreach (Button button in new[] { _play, _pause, _step })
        {
            button.MinWidth = labels ? 36 : 30;
            button.Padding = labels ? new Thickness(10, 3) : new Thickness(6, 3);
        }
        UpdateTransportIndicator();
    }

    private void UpdateTransportIndicator()
    {
        if (PlaytestActive)
        {
            _transportState.Text = "Playing";
            _transportState.Foreground = EditorVisuals.Success;
            _transportDot.Fill = EditorVisuals.Success;
            return;
        }
        string state = _transportState.Text ?? "";
        if (state == "Playing") state = _lastTransportRunning ? "Running" : "Paused";
        _transportState.Text = state;
        _transportState.Foreground = EditorVisuals.Muted;
        _transportDot.Fill = state switch
        {
            "Running" => EditorVisuals.Success,
            "Paused" => EditorVisuals.Warning,
            "Disconnected" => EditorVisuals.Error,
            _ => EditorVisuals.Subtle,
        };
    }

    private static StackPanel WorkspaceRow(params Control[] controls)
    {
        var row = EditorVisuals.Stack(3, controls);
        row.Orientation = Orientation.Horizontal;
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    private Button CreateWorkspaceMenu(string title, Panel contents, bool main = false)
    {
        var popup = new Flyout
        {
            Content = contents,
            Placement = title == "More" ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.BottomEdgeAlignedLeft,
        };
        var trigger = new Button
        {
            Content = main ? title : EditorVisuals.Columns("Auto,Auto",
                new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, null, 11)),
            Flyout = popup,
        };
        trigger.Classes.Add("workspace-command");
        if (!main && title is "View" or "Surface") title = "Viewport " + title;
        AutomationProperties.SetName(trigger, title);
        _workspaceMenus.Add((trigger, popup));
        WireWorkspaceMenu(trigger, popup, contents);
        return trigger;
    }

    private void CloseWorkspaceMenus()
    {
        foreach (var (_, popup) in _workspaceMenus)
            if (popup.IsOpen) popup.Hide();
        if (_snapSettingsFlyout?.IsOpen == true) _snapSettingsFlyout.Hide();
        if (_giDebugFlyout?.IsOpen == true) _giDebugFlyout.Hide();
        if (_activeInspectorFlyout?.IsOpen == true) _activeInspectorFlyout.Hide();
        _activeInspectorFlyout = null;
        CloseSceneFileModal();
        CloseCommandPaletteIfInactive();
        CloseHierarchyContextMenu();
    }

    private Border BuildViewportCommandBar()
    {
        foreach (Button button in new[] { _modeMove, _modeRotate, _modeScale, _spaceWorld, _spaceLocal })
        {
            button.Classes.Add("seg-button");
            ToolTip.SetShowOnDisabled(button, true);
        }
        AutomationProperties.SetName(_modeMove, "Move");
        AutomationProperties.SetName(_modeRotate, "Rotate");
        AutomationProperties.SetName(_modeScale, "Scale");
        AutomationProperties.SetName(_spaceWorld, "World");
        AutomationProperties.SetName(_spaceLocal, "Local");
        _modeMove.Click += (_, _) => _gizmoMode.SelectedIndex = 0;
        _modeRotate.Click += (_, _) => _gizmoMode.SelectedIndex = 1;
        _modeScale.Click += (_, _) => _gizmoMode.SelectedIndex = 2;
        _spaceWorld.Click += (_, _) => _gizmoSpace.SelectedIndex = 0;
        _spaceLocal.Click += (_, _) => _gizmoSpace.SelectedIndex = 1;

        var modeSegment = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_modeMove, _modeRotate, _modeScale),
        };
        AutomationProperties.SetName(modeSegment, "Transform mode");

        var spaceSegment = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_spaceWorld, _spaceLocal),
        };
        AutomationProperties.SetName(spaceSegment, "Coordinate space");

        _snapToggle.Classes.Add("workspace-command");
        _snapToggle.MinWidth = 28;
        AutomationProperties.SetName(_snapToggle, "Snap");
        ToolTip.SetTip(_snapToggle, "Snap (V) · " + _snapSettings.FormatSummary());
        ToolTip.SetShowOnDisabled(_snapToggle, true);
        _snapToggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncingGizmoSettings) return;
            _gizmoSnap.IsChecked = _snapToggle.IsChecked;
        };

        var snapPanel = EditorVisuals.Stack(8);
        snapPanel.MinWidth = 248;
        var snapHeader = EditorVisuals.SectionTitle("Snap increments");
        snapPanel.Children.Add(snapHeader);
        var snapRefreshers = new List<Action>();
        void AddSnapPresetRow(string heading, string prefix, float[] presets, Func<float, string> format,
            Func<float> read, Action<float> write)
        {
            var row = EditorVisuals.Stack(4);
            row.Children.Add(EditorVisuals.Secondary(heading));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            foreach (float preset in presets)
            {
                string label = format(preset);
                var btn = new Button { Content = label, MinWidth = 38, Padding = new Thickness(6, 3) };
                btn.Classes.Add("seg-button");
                AutomationProperties.SetName(btn, $"{prefix} snap {label}");
                btn.Click += (_, _) =>
                {
                    write(preset);
                    _refreshSnapSettingsUi?.Invoke();
                    SyncGizmoSegments();
                    SendGizmoSettings();
                };
                snapRefreshers.Add(() => btn.Classes.Set("seg-active", MathF.Abs(read() - preset) < 1e-5f));
                buttons.Children.Add(btn);
            }
            row.Children.Add(new Border
            {
                Background = EditorVisuals.Inset,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2),
                Child = buttons,
            });
            snapPanel.Children.Add(row);
        }
        AddSnapPresetRow("Move (m)", "Move", GizmoSnapSettings.TranslatePresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##} m"),
            () => _snapSettings.Translate, v => _snapSettings = _snapSettings with { Translate = v });
        AddSnapPresetRow("Rotate (deg)", "Rotate", GizmoSnapSettings.RotateDegreesPresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##}°"),
            () => _snapSettings.RotateDegrees, v => _snapSettings = _snapSettings with { RotateDegrees = v });
        AddSnapPresetRow("Scale", "Scale", GizmoSnapSettings.ScalePresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##}"),
            () => _snapSettings.Scale, v => _snapSettings = _snapSettings with { Scale = v });
        var snapHint = EditorVisuals.Secondary("Hold Ctrl while dragging a gizmo to temporarily invert Snap.");
        snapHint.TextWrapping = TextWrapping.Wrap;
        snapHint.MaxWidth = 248;
        snapPanel.Children.Add(snapHint);
        _refreshSnapSettingsUi = () => { foreach (Action refresh in snapRefreshers) refresh(); };
        _refreshSnapSettingsUi();

        _snapSettingsFlyout = new Flyout
        {
            Content = snapPanel,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
        };
        _snapSettingsFlyout.Opening += (_, _) => _refreshSnapSettingsUi?.Invoke();
        snapPanel.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                _snapSettingsFlyout.Hide();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        _snapSettingsButton.Flyout = _snapSettingsFlyout;
        _snapSettingsButton.Classes.Add("workspace-command");
        AutomationProperties.SetName(_snapSettingsButton, "Snap settings");
        ToolTip.SetTip(_snapSettingsButton, "Snap increments · " + _snapSettings.FormatSummary());
        ToolTip.SetShowOnDisabled(_snapSettingsButton, true);

        EditorVisuals.WorkspaceGlyph(_focusSelection, EditorVisuals.FocusSelection, "");
        _focusSelection.MinWidth = 28;
        EditorVisuals.WorkspaceGlyph(_resetCamera, EditorVisuals.Camera);
        ConfigureRenderDocButton();
        ConfigureGiDebugMenu();
        ConfigureVfxPreviewToggle();
        ConfigurePhysicsColliderToggle();
        var viewActions = EditorVisuals.Stack(3);
        var surfaceActions = EditorVisuals.Stack(3);
        var moreActions = EditorVisuals.Stack(3);
        var viewMenu = CreateWorkspaceMenu("View", viewActions);
        var surfaceMenu = CreateWorkspaceMenu("Surface", surfaceActions);
        var moreMenu = CreateWorkspaceMenu("More", moreActions);
        AutomationProperties.SetHelpText(moreMenu, "Additional viewport commands");
        var viewTools = new Control[] { _viewDirection, _viewportGuides, _giDebugButton, _navigationSpeed, _bistroViews, _viewBookmarks };
        _alignSurfaces.Focusable = true;
        ToolTip.SetTip(_navigationSpeed, "Navigation speed");
        moreActions.MinWidth = 192;
        var surfaceTools = new Control[] { _alignSurfaces, _locateSurfaceMaterial, _locateGlass };
        _viewportGuides.Content = "Viewport guides";
        _viewportGuides.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Compass, text ?? "Viewport guides"));
        _viewBookmarks.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Bookmark, text ?? "View Bookmarks"));
        _bistroViews.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Camera, text ?? "Reference Views"));
        _alignSurfaces.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.AlignSurface, text ?? "Align to Surface"));
        _locateSurfaceMaterial.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Eyedropper, text ?? "Locate Surface Material"));
        _locateGlass.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Search, text ?? "Locate Glass"));
        _viewDirection.HorizontalAlignment = HorizontalAlignment.Stretch;
        _navigationSpeed.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (Control item in viewTools.Concat(surfaceTools))
        {
            if (item is Button menuAction)
            {
                menuAction.Classes.Add("workspace-command");
                menuAction.Classes.Add("workspace-menu-item");
                menuAction.HorizontalAlignment = HorizontalAlignment.Stretch;
                menuAction.HorizontalContentAlignment = HorizontalAlignment.Left;
                menuAction.MinHeight = 28;
                menuAction.Padding = new Thickness(8, 3);
            }
            else if (item is ToggleButton toggleAction)
            {
                toggleAction.Classes.Add("workspace-command");
                toggleAction.Classes.Add("workspace-menu-item");
                toggleAction.HorizontalAlignment = HorizontalAlignment.Stretch;
                toggleAction.HorizontalContentAlignment = HorizontalAlignment.Left;
                toggleAction.MinHeight = 28;
                toggleAction.Padding = new Thickness(8, 3);
            }
        }
        BindMarquee();

        var speedChip = new Button { Content = "1×", MinHeight = 26, MinWidth = 34, Padding = new Thickness(6, 2), FontSize = 11.5 };
        speedChip.Classes.Add("workspace-command");
        AutomationProperties.SetName(speedChip, "Camera speed");
        ToolTip.SetTip(speedChip, "Cycle camera navigation speed (0.5× / 1× / 2×)");
        void SyncSpeedChip() => speedChip.Content = _navigationSpeed.SelectedIndex switch { 0 => "0.5×", 2 => "2×", _ => "1×" };
        speedChip.Click += (_, _) => _navigationSpeed.SelectedIndex = (_navigationSpeed.SelectedIndex + 1) % 3;
        _navigationSpeed.SelectionChanged += (_, _) => SyncSpeedChip();
        SyncSpeedChip();

        var divider = EditorVisuals.Divider(18);
        var tools = new WrapPanel { VerticalAlignment = VerticalAlignment.Center,
            Children = { modeSegment, spaceSegment, _snapToggle, divider, _focusSelection, _isolateViewport, _vfxPreviewToggle, _physicsColliderToggle } };
        var views = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Children = { speedChip, _resetCamera } };
        var bar = new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 0),
            Height = 36,
            Child = EditorVisuals.Columns("*,Auto", tools, views),
        };
        int layout = -1;
        void Reflow(double width)
        {
            int next = width >= 660 ? 0 : 1;
            if (next == layout) return;
            bool restoreMenuFocus = new[] { viewMenu, surfaceMenu, moreMenu }.Any(button =>
                button.IsKeyboardFocusWithin || button.Flyout is Flyout { IsOpen: true }) || _viewDirection.IsKeyboardFocusWithin;
            bool hadMenuOrigin = _menuFocus is not null;
            CloseWorkspaceMenus();
            layout = next;
            _viewportBarCompact = next != 0;
            tools.Children.Remove(_boxSelect);
            tools.Children.Remove(_snapSettingsButton);
            views.Children.Remove(_renderDocCapture);
            views.Children.Remove(viewMenu);
            views.Children.Remove(surfaceMenu);
            views.Children.Remove(moreMenu);
            viewActions.Children.Clear();
            surfaceActions.Children.Clear();
            moreActions.Children.Clear();

            _resetCamera.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Camera, next == 0 ? "Scene camera" : ""));
            ToolTip.SetTip(_focusSelection, "Focus selection (F)");
            ToolTip.SetTip(_resetCamera, "Reset to scene camera");
            if (next == 0)
            {
                _snapSettingsButton.Classes.Set("workspace-menu-item", false);
                _snapSettingsButton.Content = EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, null, 12);
                _snapSettingsButton.MinWidth = 22;
                _snapSettingsButton.MinHeight = 28;
                _snapSettingsButton.Padding = new Thickness(4, 2);
                _snapSettingsButton.HorizontalAlignment = HorizontalAlignment.Left;
                _snapSettingsButton.HorizontalContentAlignment = HorizontalAlignment.Center;
                if (_snapSettingsFlyout is not null) _snapSettingsFlyout.Placement = PlacementMode.BottomEdgeAlignedLeft;
                int snapIndex = tools.Children.IndexOf(_snapToggle);
                tools.Children.Insert(snapIndex >= 0 ? snapIndex + 1 : tools.Children.Count, _snapSettingsButton);

                _boxSelect.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceIcon(EditorVisuals.BoxSelect));
                _boxSelect.MinWidth = 28;
                _boxSelect.HorizontalAlignment = HorizontalAlignment.Left;
                _boxSelect.HorizontalContentAlignment = HorizontalAlignment.Center;
                int isolateIndex = tools.Children.IndexOf(_isolateViewport);
                tools.Children.Insert(isolateIndex >= 0 ? isolateIndex : tools.Children.Count, _boxSelect);

                _renderDocCapture.Classes.Set("workspace-menu-item", false);
                _renderDocCapture.MinWidth = 28;
                _renderDocCapture.MinHeight = 28;
                _renderDocCapture.Padding = new Thickness(6, 3);
                _renderDocCapture.HorizontalAlignment = HorizontalAlignment.Left;
                _renderDocCapture.HorizontalContentAlignment = HorizontalAlignment.Center;
                foreach (Control control in viewTools) viewActions.Children.Add(control);
                foreach (Control control in surfaceTools) surfaceActions.Children.Add(control);
                views.Children.Add(_renderDocCapture);
                views.Children.Add(viewMenu);
                views.Children.Add(surfaceMenu);
            }
            else
            {
                _snapSettingsButton.Classes.Set("workspace-menu-item", true);
                _snapSettingsButton.Content = "Snap settings  ›";
                _snapSettingsButton.MinWidth = 0;
                _snapSettingsButton.MinHeight = 28;
                _snapSettingsButton.Padding = new Thickness(8, 3);
                _snapSettingsButton.HorizontalAlignment = HorizontalAlignment.Stretch;
                _snapSettingsButton.HorizontalContentAlignment = HorizontalAlignment.Left;
                if (_snapSettingsFlyout is not null) _snapSettingsFlyout.Placement = PlacementMode.RightEdgeAlignedTop;

                _boxSelect.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceLabel(EditorVisuals.BoxSelect, "Box Select"));
                _boxSelect.HorizontalAlignment = HorizontalAlignment.Stretch;
                _boxSelect.HorizontalContentAlignment = HorizontalAlignment.Left;

                _renderDocCapture.Classes.Set("workspace-menu-item", true);
                _renderDocCapture.MinWidth = 0;
                _renderDocCapture.MinHeight = 28;
                _renderDocCapture.Padding = new Thickness(8, 3);
                _renderDocCapture.HorizontalAlignment = HorizontalAlignment.Stretch;
                _renderDocCapture.HorizontalContentAlignment = HorizontalAlignment.Left;
                foreach (Control control in viewTools) moreActions.Children.Add(control);
                moreActions.Children.Add(new Separator());
                foreach (Control control in surfaceTools) moreActions.Children.Add(control);
                moreActions.Children.Add(new Separator());
                moreActions.Children.Add(_snapSettingsButton);
                moreActions.Children.Add(_boxSelect);
                moreActions.Children.Add(_renderDocCapture);
                views.Children.Add(moreMenu);
            }
            foreach (Control control in tools.Children.Concat(views.Children))
                control.Margin = new Thickness(0, 0, 4, 0);
            SyncGizmoSegments();
            UpdateRenderDocButton();
            if (restoreMenuFocus && !hadMenuOrigin)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (FocusManager?.GetFocusedElement() is not TextBox)
                        (layout == 0 ? viewMenu : moreMenu).Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        foreach (Button button in surfaceTools.OfType<Button>().Append(_viewBookmarks))
            button.Click += (_, _) => Dispatcher.UIThread.Post(CloseWorkspaceMenus, DispatcherPriority.Input);
        Reflow(800);
        bar.SizeChanged += (_, e) =>
        {
            Reflow(e.NewSize.Width);
            CloseWorkspaceMenus();
        };
        return bar;
    }

    private void SyncGizmoSegments()
    {
        int mode = _gizmoMode.SelectedIndex;
        int space = _gizmoSpace.SelectedIndex;
        bool compact = _viewportBarCompact;
        bool group = _singleGizmoSettings.HasValue;
        string scaleLabel = group ? "Uniform scale" : "Scale";
        _modeMove.Classes.Set("seg-active", mode == 0);
        _modeRotate.Classes.Set("seg-active", mode == 1);
        _modeScale.Classes.Set("seg-active", mode == 2);
        _modeMove.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceIcon(EditorVisuals.Move, null, 14.5));
        _modeRotate.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceIcon(EditorVisuals.Rotate, null, 14.5));
        _modeScale.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceIcon(EditorVisuals.Scale, null, 14.5));

        _spaceWorld.Classes.Set("seg-active", space == 0);
        _spaceLocal.Classes.Set("seg-active", space == 1);
        _spaceWorld.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Globe, !compact ? "World" : "", null, 13.5, 11.5));
        _spaceLocal.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.LocalAxes, !compact ? "Local" : "", null, 13.5, 11.5));

        _snapToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceIcon(EditorVisuals.Magnet, null, 14.5));
        if (_snapToggle.IsChecked != _gizmoSnap.IsChecked)
        {
            bool prior = _syncingGizmoSettings;
            _syncingGizmoSettings = true;
            try { _snapToggle.IsChecked = _gizmoSnap.IsChecked; }
            finally { _syncingGizmoSettings = prior; }
        }

        string? modeTip = ToolTip.GetTip(_gizmoMode)?.ToString();
        _modeMove.IsEnabled = _modeRotate.IsEnabled = _modeScale.IsEnabled = _gizmoMode.IsEnabled;
        ToolTip.SetTip(_modeMove, modeTip ?? "Move (W)");
        ToolTip.SetTip(_modeRotate, modeTip ?? "Rotate (E)");
        ToolTip.SetTip(_modeScale, modeTip ?? scaleLabel + " (R)");
        AutomationProperties.SetName(_modeScale, scaleLabel);
        _spaceWorld.IsEnabled = _spaceLocal.IsEnabled = _gizmoSpace.IsEnabled;
        ToolTip.SetTip(_spaceWorld, "World space (X)");
        ToolTip.SetTip(_spaceLocal, "Local space (X)");
        _snapToggle.IsEnabled = _gizmoSnap.IsEnabled;
        string snapSummary = _snapSettings.FormatSummary();
        ToolTip.SetTip(_snapToggle, ToolTip.GetTip(_gizmoSnap) ?? "Snap (V) · " + snapSummary);
        _snapSettingsButton.IsEnabled = _gizmoSnap.IsEnabled;
        ToolTip.SetTip(_snapSettingsButton, "Snap increments · " + snapSummary);
    }

    private Border BuildViewportContextStrip()
    {
        _viewportNavFeedback.FontSize = 12;
        _viewportNavFeedback.Foreground = EditorVisuals.Muted;
        _viewportNavFeedback.VerticalAlignment = VerticalAlignment.Center;
        _viewportNavFeedback.Height = double.NaN;
        _viewportPlacementFeedback.FontSize = 12;
        _viewportPlacementFeedback.Foreground = EditorVisuals.Accent;
        _viewportPlacementFeedback.VerticalAlignment = VerticalAlignment.Center;
        _visibilityNotice.FontSize = 12;
        _visibilityNotice.Foreground = EditorVisuals.Muted;
        _visibilityNotice.TextWrapping = TextWrapping.NoWrap;
        _visibilityNotice.TextTrimming = TextTrimming.CharacterEllipsis;
        _visibilityNotice.VerticalAlignment = VerticalAlignment.Center;
        var textLayer = new Grid { Children = { _viewportNavFeedback, _viewportPlacementFeedback, _visibilityNotice } };
        var actions = WorkspaceRow(_marqueeCancel, _restoreViewport);
        actions.Margin = new Thickness(8, 0, 0, 0);
        _viewportContextStrip.Child = EditorVisuals.Columns("Auto,*,Auto", _viewportContextIconHost, textLayer, actions);
        UpdateViewportContextStrip();
        return _viewportContextStrip;
    }

    private void UpdateViewportContextStrip()
    {
        bool placement = _viewportPlacementFeedback.IsVisible && !string.IsNullOrWhiteSpace(_viewportPlacementFeedback.Text);
        bool playing = PlaytestActive;
        bool marquee = _marqueeArmed;
        bool visibilityActive = _viewportVisibility?.Policy is not null || _visibilityUnknown ||
            !string.IsNullOrWhiteSpace(_visibilityNotice.Text);
        bool navFeedback = !string.IsNullOrWhiteSpace(_viewportNavFeedback.Text);
        bool show = placement || playing || marquee || visibilityActive || navFeedback;

        _viewportContextStrip.IsVisible = show;
        if (!show) return;

        bool showVisibility = !placement && !playing && !marquee && visibilityActive;
        _viewportPlacementFeedback.IsVisible = placement;
        _visibilityNotice.IsVisible = showVisibility;
        _viewportNavFeedback.IsVisible = !placement && !showVisibility;
        _marqueeCancel.IsVisible = marquee && !placement && !playing;
        _restoreViewport.IsVisible = (_viewportVisibility?.Policy is not null || _visibilityUnknown) && !playing;

        if (playing)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Play, EditorVisuals.Success, 13);
        else if (marquee || placement)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Info, EditorVisuals.Accent, 14);
        else if (visibilityActive)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Isolate, EditorVisuals.Warning, 14);
        else
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Info, EditorVisuals.Subtle, 14);
    }

    private void WireViewportWindow(ViewportWindow window)
    {
        _worker?.SetViewportExtent(window.Width, window.Height);
        _log.Write("viewport host window 0x" + window.Handle.ToString("x") + " " + window.Width + "x" + window.Height);
        window.Resized += (w, h) =>
        {
            if (!ReferenceEquals(_viewport.Window, window) || _shuttingDown) return;
            CancelMarquee();
            RetireViewportOleTarget(expireRelease: true);
            _worker?.SetViewportExtent(w, h);
            ReleasePlaytestInput();
            OnBistroDrawableChanged();
            ++_pickRequest;
            CancelGizmoGesture();
            CancelGroupGesture();
            _log.Write("viewport resized " + w + "x" + h);
            CorrectViewportSize();
            UpdateStatus();
        };
        window.Pointer += pointer =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) OnPlaytestPointer(window, pointer);
            else OnPointer(pointer);
        };
        window.CaptureLost += () =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) { OnPlaytestCaptureChanged(window); return; }
            CancelViewportNavigation();
            if (_marqueeAnchor is not null) CancelMarquee("Box selection canceled.");
            if (HasActiveSingleGizmo) CancelGizmoGesture();
            if (_groupGrab is not null) CancelGroupGesture();
        };
        window.Wheel += (delta, ticks) =>
        {
            if (!PlaytestActive && !_leaveInProgress && ReferenceEquals(_viewport.Window, window)) OnWheel(delta, ticks);
        };
        window.Key += (key, down, _) =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) { OnPlaytestNativeKey(key, down); return; }
            EditorShortcutKey shortcutKey = EditorShortcuts.FromWin32VirtualKey(key);
            ViewportFlyKeys flyKey = EditorShortcuts.ToFlyKey(shortcutKey);
            if (flyKey != ViewportFlyKeys.None && _viewportNav.SetFlyKey(flyKey, down)) return;
            if (down)
            {
                EditorShortcutCommand command = EditorShortcuts.Resolve(
                    shortcutKey, ViewportWindow.CurrentModifiers(), CurrentShortcutContext());
                if (command != EditorShortcutCommand.None && ExecuteEditorShortcut(command)) return;
            }
            _inputLine = "forwarded key 0x" + key.ToString("x2", CultureInfo.InvariantCulture) + (down ? " down" : " up");
            UpdateStatus();
        };
    }

    private void OnViewportWindow(ViewportWindow window)
    {
        WireViewportWindow(window);
        if (_runtime is not null || _worker is not null) return;  // a re-created host window: the Runtime went with the old one
        if (_options.AttachSession is string attach)
        {
            // Plan 0066 M1's control: an unembedded Runtime, already running, attached over the wire only.
            OnSession(null, SessionFile.Read(attach), 0.0, attach);
            return;
        }
        ulong parent = (ulong)window.Handle.ToInt64();
        var launch = new RuntimeLaunch(_options.RuntimePath, _options.Scene, parent, _workDirectory)
        {
            CatalogPath = _options.CatalogPath,
            SceneGuid = _options.SceneGuid,
            CatalogSourcePath = _options.CatalogSourcePath,
            AssetsRoot = _options.AssetsRoot,
            RenderPath = _options.RenderPath,
            DiffuseGiMode = _options.DiffuseGiMode,
            SpecularGiMode = _options.SpecularGiMode,
            GiQualityTier = _options.GiQualityTier,
            AssetBuildProfile = _options.AssetBuildProfile, AssetGeneration = _options.AssetGeneration,
            AllowSceneSaveAs = _options.AllowSceneSaveAs,
            AllowPrefabRegistration = _options.AllowPrefabRegistration,
            ProjectAssets = _options.ProjectAssets,
            EnableRenderDoc = _renderDocEnabled,
        };
        Task.Run(() =>
        {
            RuntimeProcess runtime = RuntimeProcess.Start(launch);
            Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) runtime.Dispose();
                else _runtime = runtime;
            });
            long started = Stopwatch.GetTimestamp();
            SessionInfo session = runtime.WaitForSession(TimeSpan.FromSeconds(120));
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Dispatcher.UIThread.Post(() => OnSession(runtime, session, ms, runtime.SessionPath));
        }).ContinueWith(task =>
        {
            if (task.Exception is null) return;
            string message = task.Exception.GetBaseException().Message;
            Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) return;
                _log.Write("runtime start failed: " + message);
                ShowDocumentState(new(DocumentAvailability.Unavailable, Diagnostic: message));
                _runtimeLine = "Runtime failed: " + message;
                UpdateStatus();
            });
        }, TaskScheduler.Default);
    }

    private void StartOverlayMeasurement()
    {
        if (_options.ViewportSize is { } size)
        {
            _sizeBox.Text = size.Width + "x" + size.Height;
            ApplyViewportSize();
        }
        else
        {
            WindowState = WindowState.Maximized;
        }
        _measureLine = "measuring the overlay in " + _options.SettleSeconds + " s...";
        UpdateStatus();
        DispatcherTimer.RunOnce(() =>
        {
            ViewportWindow? window = _viewport.Window;
            if (window is null || _worker is null || _scene?.ScenePose is not CameraPose pose) return;
            CameraMatrices? matrices = CameraConvention.Matrices(pose, (float)window.Width / window.Height);
            if (matrices is null) return;
            PickRay ray = CameraConvention.RayThroughNdc(matrices, _options.PickNdc.X, _options.PickNdc.Y);
            var request = new OverlayMeasureRequest(pose, ray, _options.OverlayEntity, _options.OverlaySends, _options.OverlayPhasePairs,
                                                    _options.OverlayPhaseSeconds);
            string label = string.Format(CultureInfo.InvariantCulture, "{0} viewport {1}x{2} {3}", _sceneDisplayName, window.Width, window.Height,
                                         _options.OverlayEntity is EntityGuid e
                                             ? "entity " + e
                                             : string.Format(CultureInfo.InvariantCulture, "pick ndc {0:F2},{1:F2}", _options.PickNdc.X, _options.PickNdc.Y));
            _log.Write("overlay measurement: " + label);
            _worker.MeasureOverlay(request, label, report =>
            {
                string path = OverlayReportFile.Write(_workDirectory, report);
                _log.Write("overlay report written to " + path);
                _measureLine = report.ToString();
                UpdateStatus();
                if (_options.ExitAfterDrive) Close();
            });
        }, TimeSpan.FromSeconds(_options.SettleSeconds));
    }

    // Plan 0066 M1: the protocol's drags, replayed with real OS input once the scene has settled.
    private void StartDriver()
    {
        if (_driving || _viewport.Window is null) return;
        _driving = true;
        _measureLine = "driving " + _options.DriveDrags + " drags in " + _options.SettleSeconds + " s (the mouse is taken over)...";
        UpdateStatus();
        Topmost = true;  // the injected input lands on this window, never on a Runtime window beside it (the control)
        DispatcherTimer.RunOnce(() =>
        {
            Activate();
            ViewportWindow window = _viewport.Window!;
            InputDriver.Run(window.ScreenRect, _options.DriveDrags, _log.Write, () => Dispatcher.UIThread.Post(OnDriveFinished));
        }, TimeSpan.FromSeconds(_options.SettleSeconds));
    }

    private void OnDriveFinished()
    {
        WriteDragReport();
        if (_options.ExitAfterDrive) Close();
    }

    private void WriteDragReport()
    {
        if (_recorder is null || _recorder.Drags == 0) return;
        DragReport report = _recorder.Report(_sceneDisplayName + (_options.AttachSession is null ? " embedded" : " control"));
        string path = DragReportFile.Write(_workDirectory, report);
        _log.Write("drag report " + report);
        _log.Write("drag report written to " + path);
        _measureLine = report.ToString();
        UpdateStatus();
    }

    // P5 U1: frame times are compared at equal pixel sizes. Resizes the window so the Viewport pane is the
    // requested size in pixels (a couple of corrections absorb rounding at fractional DPI scales).
    private void ApplyViewportSize()
    {
        string[] parts = (_sizeBox.Text ?? "").Trim().ToLowerInvariant().Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int h) || w < 64 || h < 64)
        {
            _measureLine = "viewport size: expected WxH";
            UpdateStatus();
            return;
        }
        WindowState = WindowState.Normal;
        _targetSize = (w, h);
        _sizeCorrections = 0;
        CorrectViewportSize();
    }

    private void CorrectViewportSize()
    {
        ViewportWindow? window = _viewport.Window;
        if (_targetSize is not { } target || window is null) return;
        int dw = target.Width - window.Width;
        int dh = target.Height - window.Height;
        if ((dw == 0 && dh == 0) || ++_sizeCorrections > 4)
        {
            _measureLine = "viewport " + window.Width + "x" + window.Height + (dw == 0 && dh == 0 ? " (as requested)" : " (closest reached)");
            _targetSize = null;
            UpdateStatus();
            return;
        }
        double scale = RenderScaling;
        Width += dw / scale;
        Height += dh / scale;
    }

    private void ResetToSceneCamera() => NavigateViewport();

    private void NavigateViewport(IReadOnlyList<EntityGuid>? focus = null, ViewDirection? direction = null)
    {
        if (_worker is not { } worker || !_cameraInitialized || HasActiveSingleGizmo || _groupGrab is not null) return;
        LeaveBistroView();
        RetireViewportOleTarget(expireRelease: true);
        _navigationPending = true;
        ++_pickRequest;
        ShowNavigationMessage("Updating viewport camera…");
        _viewportCameraIntent = worker.Navigate(focus, _hierarchyRows, _selection.Generation, direction,
            revealed: focus is { Count: 1 } && _revealedHierarchy is { } reveal &&
                reveal.Selection == _selection.Generation && reveal.Location.Target.Node == focus[0] ? reveal.Location : null);
    }

    private void ShowNavigationMessage(string? message)
    {
        _navigationFeedback = message;
        UpdateViewportFeedback();
    }

    private void UpdateViewportNavigationActions()
    {
        bool camera = _cameraInitialized && _worker is not null && !HasActiveSingleGizmo && _groupGrab is null;
        _resetCamera.IsEnabled = camera;
        _navigationSpeed.IsEnabled = camera;
        _focusSelection.IsEnabled = camera && _navigationSupported &&
            _selection.Nodes.Count is > 0 and <= ViewportNavigation.MaxTargets;
        _viewDirection.IsEnabled = camera && _navigationSupported;
        _viewportGuides.IsEnabled = _worker is not null && _reparentDocumentOpen && !_referenceSessionFailed;
        UpdateBistroActions(camera);
        _locateSurfaceMaterial.IsEnabled = camera && _options.AttachSession is null && _reparentDocumentOpen &&
            !_referenceSessionFailed && _navigationReady && !_navigationPending;
        if (!_locateSurfaceMaterial.IsEnabled) _materialPickArmed = false;
        UpdateGlassDiagnosticAction(camera);
        UpdateAlignmentControls();
        UpdateRenderDocButton();
        string? tip = camera && !_navigationSupported ? "Focus and direction views require an updated Runtime." : null;
        ToolTip.SetTip(_focusSelection, tip ?? (_selection.Nodes.Count > ViewportNavigation.MaxTargets
            ? "Focus supports up to 64 selected nodes." : "Focus selection (F)"));
        ToolTip.SetTip(_viewDirection, tip);
    }

    private void ShowGuideFeedback(string? message)
    {
        _guideFeedback = message;
        UpdateViewportFeedback();
    }

    private void UpdateViewportFeedback()
    {
        string? guide = _viewportGuides.IsChecked == true
            ? (_guideFeedback is null ? "Authoring guides" : "Authoring guides · " + _guideFeedback)
            : null;
        string? text = guide is null || _navigationFeedback is null
            ? guide ?? _navigationFeedback : guide + " · " + _navigationFeedback;
        _viewportNavFeedback.Text = text;
        ToolTip.SetTip(_viewportNavFeedback, text);
        UpdateViewportContextStrip();
    }

    private bool MovingFocusToNavigation()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (_menuFocus is not null || _navigationToolbarPointer || _workspaceMenus.Any(menu => menu.Popup.IsOpen ||
            IsNavigationTarget(menu.Trigger))) return true;
        if (focused is Button copy && copy.Classes.Contains("workspace-copy")) return true;
        if (_hierarchyResultPopup?.IsOpen == true || HierarchyResultButton(focused) is not null ||
            _entities.GetVisualDescendants().OfType<Button>().Any(button => button.IsPointerOver && IsHierarchyResultButton(button)))
            return true;
        return IsNavigationTarget(_boxSelect) || IsNavigationTarget(_isolateViewport) ||
            IsNavigationTarget(_restoreViewport) || IsNavigationTarget(_marqueeCancel) ||
            IsNavigationTarget(_selectionBack) || IsNavigationTarget(_selectionForward) ||
            IsNavigationTarget(_resetCamera) || IsNavigationTarget(_focusSelection) ||
            IsNavigationTarget(_viewDirection) || IsNavigationTarget(_navigationSpeed) || IsNavigationTarget(_viewportGuides) ||
            IsNavigationTarget(_bistroViews) || IsNavigationTarget(_viewBookmarks) || IsNavigationTarget(_locateSurfaceMaterial) ||
            IsNavigationTarget(_locateGlass);

        bool IsNavigationTarget(Control control) =>
            control.IsPointerOver || control.IsKeyboardFocusWithin || ReferenceEquals(focused, control) ||
            (focused is Visual child && child.GetVisualAncestors().Contains(control));
    }

    private CameraMatrices? ViewportProjection(ViewportWindow window) =>
        !_navigationReady || _navigationPending || !BistroProjectionReady(window) ? null :
            NavigationFraming.Projection(_sceneProjection ?? _camera.Pose(), window.Width, window.Height);

    private float NavigationSpeed => _navigationSpeed.SelectedIndex switch { 0 => 0.5f, 2 => 2f, _ => 1f };

    private void MoveViewport(ViewportMotion motion, long arrivalTicks, bool keepFeedback = false)
    {
        if (_worker is not { } worker || _viewport.Window is not { } window) return;
        LeaveBistroView();
        RetireViewportOleTarget(expireRelease: true);
        if (_navigationPending)
        {
            ++_pickRequest;
            _viewportCameraIntent = worker.QueueCameraMotion(motion);
            return;
        }
        EditorCamera camera = _camera.Copy();
        motion.Apply(camera);
        if (NavigationFraming.Projection(camera.Pose(), window.Width, window.Height) is null) return;
        _camera = camera;
        _sceneProjection = null;
        ++_pickRequest;
        _viewportCameraIntent = worker.SetCamera(camera, arrivalTicks);
        if (!keepFeedback) ShowNavigationMessage(null);
    }

    private bool CancelViewportNavigation()
    {
        _viewport.Window?.EndNavigationCapture();
        return _viewportNav.Cancel();
    }

    private static EditorShortcutKey ToShortcutKey(Key key) => key switch
    {
        Key.W => EditorShortcutKey.W,
        Key.A => EditorShortcutKey.A,
        Key.S => EditorShortcutKey.S,
        Key.D => EditorShortcutKey.D,
        Key.Q => EditorShortcutKey.Q,
        Key.E => EditorShortcutKey.E,
        Key.R => EditorShortcutKey.R,
        Key.X => EditorShortcutKey.X,
        Key.V => EditorShortcutKey.V,
        Key.F => EditorShortcutKey.F,
        Key.K => EditorShortcutKey.K,
        Key.Z => EditorShortcutKey.Z,
        Key.Y => EditorShortcutKey.Y,
        Key.Delete => EditorShortcutKey.Delete,
        Key.F2 => EditorShortcutKey.F2,
        Key.End => EditorShortcutKey.End,
        Key.Escape => EditorShortcutKey.Escape,
        Key.LeftShift or Key.RightShift => EditorShortcutKey.Shift,
        _ => EditorShortcutKey.None,
    };

    private static EditorShortcutModifiers ToShortcutModifiers(KeyModifiers modifiers)
    {
        var result = EditorShortcutModifiers.None;
        if ((modifiers & KeyModifiers.Control) != 0) result |= EditorShortcutModifiers.Control;
        if ((modifiers & KeyModifiers.Shift) != 0) result |= EditorShortcutModifiers.Shift;
        if ((modifiers & KeyModifiers.Alt) != 0) result |= EditorShortcutModifiers.Alt;
        return result;
    }

    private EditorShortcutContext CurrentShortcutContext() => new(
        PlaytestActive: PlaytestActive,
        ModalOrLeaveActive: SyncOperations().IsModalOrLeaveActive() || _commandPaletteOpen,
        MenuOpen: _activeWorkspaceMenu is not null || _hierarchyContextMenuOpen ||
                  _snapSettingsFlyout?.IsOpen == true ||
                  _activeInspectorFlyout?.IsOpen == true ||
                  _workspaceMenus.Any(menu => menu.Popup.IsOpen),
        TextInputFocused: FocusManager?.GetFocusedElement() is TextBox,
        ActiveEditGesture: HasActiveSingleGizmo || _groupGrab is not null || _marqueeAnchor is not null ||
                           _alignmentId is not null || _assetDrag is not null || _hierarchyDrag is not null ||
                           _axisScrub is { Scrub.IsDragging: true },
        FlyNavigationActive: _viewportNav.IsFlyActive);

    private bool ExecuteEditorShortcut(EditorShortcutCommand command)
    {
        switch (command)
        {
            case EditorShortcutCommand.GizmoMove:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 0;
                return true;
            case EditorShortcutCommand.GizmoRotate:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 1;
                return true;
            case EditorShortcutCommand.GizmoScale:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 2;
                return true;
            case EditorShortcutCommand.ToggleGizmoSpace:
                if (!_gizmoSpace.IsEnabled) return false;
                _gizmoSpace.SelectedIndex = _gizmoSpace.SelectedIndex == 1 ? 0 : 1;
                return true;
            case EditorShortcutCommand.ToggleGizmoSnap:
                if (!_gizmoSnap.IsEnabled) return false;
                _gizmoSnap.IsChecked = _gizmoSnap.IsChecked != true;
                return true;
            case EditorShortcutCommand.FocusSelection:
                if (!_focusSelection.IsEffectivelyEnabled) return false;
                NavigateViewport(_selection.Nodes);
                return true;
            case EditorShortcutCommand.Save:
                if (!_save.IsEffectivelyEnabled) return false;
                _save.Focus();
                SaveWorkspaceDocument();
                return true;
            case EditorShortcutCommand.Duplicate:
                if (!_duplicate.IsEffectivelyEnabled) return false;
                DuplicateSelectedSubtree();
                return true;
            case EditorShortcutCommand.Delete:
                return DestroySelectedSubtrees();
            case EditorShortcutCommand.DropToSurface:
                return DropSelectedToSurface();
            case EditorShortcutCommand.Rename:
                if (_selection.Nodes.Count == 1 && _nameBox is { IsReadOnly: false } nameBox)
                {
                    if (_assetTabs.SelectedIndex != 0) _assetTabs.SelectedIndex = 0;
                    nameBox.Focus();
                    nameBox.SelectAll();
                    return true;
                }
                if (_selection.Nodes.Count >= 2 && _batchRename.IsEffectivelyEnabled)
                {
                    OpenBatchRename();
                    return true;
                }
                return false;
            case EditorShortcutCommand.Undo:
                if (!_undo.IsEffectivelyEnabled) return false;
                ExecuteWorkspaceUndo();
                return true;
            case EditorShortcutCommand.Redo:
                if (!_redo.IsEffectivelyEnabled) return false;
                ExecuteWorkspaceRedo();
                return true;
            case EditorShortcutCommand.Cancel:
                return CancelAxisScrub() || CancelScalarScrub() || CancelGizmoGesture() || CancelMarquee() || CancelAlignment() || CancelGroupGesture() || CancelViewportNavigation();
            case EditorShortcutCommand.CommandPalette:
                OpenCommandPalette();
                return true;
            default:
                return false;
        }
    }

    private void OnPointer(ViewportPointerEvent e)
    {
        if (_commandPaletteOpen)
        {
            if (e.Kind is ViewportPointer.LeftDown or ViewportPointer.RightDown or ViewportPointer.MiddleDown)
                CloseCommandPalette();
            return;
        }
        if (MarqueePointer(e)) return;
        if (SyncOperations().BlocksViewportInput()) return;
        if (_recorder is not null && MeasureDrag(e)) return;
        if (!_glassPickArmed && _alignmentId is null && ViewportVisibilityReady &&
            (_viewportMembership is null || _selection.Nodes.All(_viewportMembership.Pickable)))
        {
            if (GroupGizmoPointer(e)) return;
            if (GizmoPointer(e)) return;
        }
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown:
            case ViewportPointer.MiddleDown:
            case ViewportPointer.RightDown:
            {
                if (FocusManager?.GetFocusedElement() is TextBox && CurrentSceneInput() is null && _batchDraft is null)
                    FocusManager.Focus(null);
                ViewportButton button = e.Kind switch
                {
                    ViewportPointer.MiddleDown => ViewportButton.Middle,
                    ViewportPointer.RightDown => ViewportButton.Right,
                    _ => ViewportButton.Left,
                };
                ViewportGestureStart start = _viewportNav.BeginPointer(button, e.X, e.Y, e.Alt, e.Control, e.Shift);
                if (start.CancelAltMenu) _menuAltPressed = false;
                if (start.Capture) _viewport.Window?.BeginNavigationCapture();
                if (_viewportNav.IsFlyActive) _lastFlyTick = e.ArrivalTicks;
                break;
            }
            case ViewportPointer.Move when _viewportNav.IsActive:
            {
                float height = _viewport.Window?.Height ?? 0;
                (ViewportMotion? motion, bool startCapture) = _viewportNav.MovePointer(e.X, e.Y, NavigationSpeed, height);
                if (startCapture) _viewport.Window?.BeginNavigationCapture();
                if (motion is ViewportMotion m && (_navigationReady || _navigationPending))
                    MoveViewport(m, e.ArrivalTicks);
                break;
            }
            case ViewportPointer.LeftUp:
            case ViewportPointer.MiddleUp:
            case ViewportPointer.RightUp:
            {
                ViewportButton button = e.Kind switch
                {
                    ViewportPointer.MiddleUp => ViewportButton.Middle,
                    ViewportPointer.RightUp => ViewportButton.Right,
                    _ => ViewportButton.Left,
                };
                ViewportPointerEnd end = _viewportNav.EndPointer(button);
                if (end.ReleaseCapture) _viewport.Window?.EndNavigationCapture();
                if (end.TriggerPick) Pick(e.X, e.Y, e.ArrivalTicks, toggle: end.TogglePick);
                break;
            }
        }
        _inputLine = "forwarded " + e.Kind + " at " + e.X + "," + e.Y;
    }

    // Plan 0066 M1: Shift + left drag on the selected entity is the measurement drag (any left drag in a driven run,
    // whose injected input cannot rely on keyboard focus). Returns whether it took the event.
    private bool MeasureDrag(ViewportPointerEvent e)
    {
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown when (e.Shift || _options.DriveDrags > 0) && _worker is not null && _cameraInitialized &&
                                               _selection.Node is EntityGuid selected && _viewport.Window is { } window:
                _dragPress = (e.X, e.Y);
                _recorder!.Press(e.ArrivalTicks);
                _log.Write("ui press at " + e.X + "," + e.Y);
                _worker.BeginDrag(selected, _camera.Pose(), window.Height);
                _inputLine = "measurement drag of " + selected.Value.ToString("N")[..8];
                return true;
            case ViewportPointer.Move when _dragPress is { } press:
                _worker?.DragTo(e.X - press.X, e.Y - press.Y, e.ArrivalTicks);
                return true;
            case ViewportPointer.LeftUp when _dragPress is { } press:
                _worker?.EndDrag(e.X - press.X, e.Y - press.Y, e.ArrivalTicks);
                _recorder!.Release(e.ArrivalTicks);
                _log.Write("ui release at " + e.X + "," + e.Y);
                _dragPress = null;
                return true;
            default:
                return false;
        }
    }

    private void OnWheel(int delta, long arrivalTicks)
    {
        if (_marqueeArmed && CancelMarquee("Box selection canceled.")) return;
        CancelMarquee();
        if (SyncOperations().BlocksViewportInput()) return;
        if (_groupGrab is not null || HasActiveSingleGizmo || !(_navigationReady || _navigationPending)) return;
        ViewportWheelResult wheel = _viewportNav.Wheel(delta / 120.0f, NavigationSpeed);
        MoveViewport(wheel.Motion, arrivalTicks, keepFeedback: wheel.IsFlySpeed);
        if (wheel.IsFlySpeed)
            ShowNavigationMessage(string.Format(CultureInfo.InvariantCulture, "Fly speed · {0:0.##} u/s", _camera.FlySpeed));
        _inputLine = "forwarded wheel " + delta;
    }

    private void Pick(int x, int y, long arrivalTicks, bool toggle = false)
    {
        ViewportWindow? window = _viewport.Window;
        if (window is null || _worker is null || window.Width <= 0 || window.Height <= 0) return;
        if (!ViewportVisibilityReady)
        {
            CheckViewportVisibility();
            return;
        }
        CameraMatrices? matrices = ViewportProjection(window);
        if (matrices is null) return;
        if (_alignmentId is not null)
        {
            PickAlignmentFace(window,matrices,x,y);
            return;
        }
        if (_glassPickArmed)
        {
            _glassPickArmed = false;
            LocateGlassAt(window, x, y);
            return;
        }
        if (_materialPickArmed)
        {
            _materialPickArmed = false;
            LocateSurfaceMaterial(window, matrices, x, y);
            return;
        }
        ulong request = ++_pickRequest;
        ulong selectionGen = _selection.Generation;
        // E1's order: a light or camera marker under the pointer wins, else the geometry pick (the Runtime's raycast).
        var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
        var markers = _viewportMembership is { } membership
            ? _markers.Where(marker => membership.Pickable(marker.Entity)).ToArray() : _markers;
        if (Picking.PickMarker(markers, matrices, rect, x, y) is EntityGuid marker)
        {
            var worker = _worker;
            long camera = _viewportCameraIntent;
            void SelectMarker()
            {
                if (request != _pickRequest || !ReferenceEquals(worker, _worker) || camera != _viewportCameraIntent ||
                    !ViewportVisibilityReady || _viewportMembership?.Pickable(marker) == false ||
                    (toggle && _selection.Generation != selectionGen)) return;
                ApplyViewportPick(marker, toggle, scroll: !toggle, explicitVisit: true);
                _pickLine = "pick: marker " + marker.Value.ToString("N")[..8];
                UpdateStatus();
            }
            if (_viewportVisibility is null) SelectMarker();
            else worker.ConfirmViewportMarker(marker, worker.VisibilityIntent, SelectMarker);
            return;
        }
        float ndcX = (float)x / window.Width * 2.0f - 1.0f;
        float ndcY = (float)y / window.Height * 2.0f - 1.0f;
        _worker.Raycast(CameraConvention.RayThroughNdc(matrices, ndcX, ndcY), arrivalTicks, request,
            _viewportCameraIntent, toggle, selectionGen);
    }

    private void LocateSurfaceMaterial(ViewportWindow window, CameraMatrices matrices, int x, int y)
    {
        if (_worker is not { } worker || BistroLocatorProtected() || !_locateSurfaceMaterial.IsEnabled ||
            x < 0 || x >= window.Width || y < 0 || y >= window.Height)
        { ShowNavigationMessage("Finish the current edit and pick a current viewport pixel."); return; }
        if (!BistroVisibilityAllowed)
        { ShowNavigationMessage("Restore viewport visibility before locating a material."); return; }
        var ray = CameraConvention.RayThroughNdc(matrices, (float)x / window.Width * 2 - 1, (float)y / window.Height * 2 - 1);
        var lens = (_sceneProjection ?? _camera.Pose()).Lens;
        float dot = Vector3.Dot(ray.Direction, -new Vector3(matrices.View[2], matrices.View[6], matrices.View[10]));
        if (!float.IsFinite(dot) || dot <= 0) return;
        ulong request = ++_pickRequest;
        ulong selection = _selection.Generation;
        ShowNavigationMessage("Checking the material binding and its known uses…");
        worker.LocateMaterialBinding(new Ray(ray.Origin, ray.Direction), lens.NearZ / dot, lens.FarZ / dot,
            selection, _viewportCameraIntent, (binding, error) =>
        {
            if (request != _pickRequest || !ReferenceEquals(_worker, worker) || _shuttingDown) return;
            if (binding is null || selection != _selection.Generation || BistroLocatorProtected() ||
                !worker.MaterialBindingCurrent(binding) ||
                _hierarchyRows.FirstOrDefault(row => row.Node == binding.Hit.Entity) is not { } row ||
                !ReferenceEquals(row.Incarnation, binding.Target.NodeIdentity))
            { ShowNavigationMessage(error ?? "Material location expired. Pick again."); return; }
            CloseMaterialDiagnostic();
            _locatedMaterial = binding;
            _locateMaterialFocus = binding.Target.Address;
            if (!_hierarchyProjection.Rows.Any(item => item.Node == row.Node)) ClearHierarchyFilters();
            SetSelection(row.Node, scroll: true);
            ShowNavigationMessage("Located the verified Material slot.");
            if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();
            QueryMaterial();
        });
    }

    private bool CanUseLocatedMaterial(LocatedMaterialBinding binding) =>
        ReferenceEquals(_locatedMaterial, binding) && _selection.Node == binding.Hit.Entity &&
        !BistroLocatorProtected() && _worker?.MaterialBindingCurrent(binding) == true;

    private Control BuildLocatedMaterial(LocatedMaterialBinding binding)
    {
        var status = EditorVisuals.Secondary(binding.Complete ? "Complete for the current document"
            : "Check incomplete · showing known direct uses");
        status.TextWrapping = TextWrapping.Wrap;
        var edit = new Button { Content = "Edit shared material" };
        var duplicate = new Button { Content = "Duplicate for this binding" };
        var replace = new Button { Content = "Replace this binding with copy" };
        var copyNote = new Button { Content = "Copy published review note" };
        var diagnose = new Button { Content = "Compare Base Color" };
        diagnose.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing base color.";
        }, RoutingStrategies.Tunnel);
        diagnose.Click += (_, _) => CompareMaterialDiagnostic(binding, diagnose);
        var normalRoughness = new Button { Content = "Compare Normal & Roughness" };
        normalRoughness.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing material inputs.";
        }, RoutingStrategies.Tunnel);
        normalRoughness.Click += (_, _) => CompareMaterialDiagnostic(binding, normalRoughness, MaterialDiagnosticMode.NormalRoughness);
        var metallic = new Button { Content = "Compare Metallic & Environment Reflection" };
        metallic.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing material inputs.";
        }, RoutingStrategies.Tunnel);
        metallic.Click += (_, _) => CompareMaterialDiagnostic(binding, metallic, MaterialDiagnosticMode.MetallicEnvironment);
        copyNote.Click += async (_, _) =>
        {
            if (_publishedMaterialCopy is not { } review || review.Scene != binding.Scene ||
                review.Node != binding.Hit.Entity || review.Original != binding.Hit.Material || Clipboard is not { } clipboard)
            { _editLine.Text = "No verified published copy is recorded for this binding."; return; }
            await clipboard.SetTextAsync(review.ToString());
            _editLine.Text = "Review note copied.";
        };
        var note = new TextBox { PlaceholderText = "Paste the published copy review note", MaxLength = 512 };
        edit.Click += (_, _) => OpenLocatedMaterial(MaterialMode.Edit, binding, edit);
        duplicate.Click += (_, _) => OpenLocatedMaterial(MaterialMode.Copy, binding, duplicate);
        replace.Click += (_, _) =>
        {
            if (!CanUseLocatedMaterial(binding) || MaterialBindingReview.Parse(note.Text ?? "") is not { } review ||
                review.Scene != binding.Scene || review.Node != binding.Hit.Entity || review.Mesh != binding.Hit.Mesh ||
                review.Original != binding.Hit.Material)
            { _editLine.Text = "The review note does not match the current binding. Locate the original surface again."; return; }
            var field = _inspectorShown?.Fields.FirstOrDefault(item => item.Path == MaterialBindingPick.Slot);
            if (field is null) return;
            note.Clear();
            BeginAssetReference(field, replace, binding.Hit.Entity, binding, review.Copy);
        };
        return EditorVisuals.Group(EditorVisuals.Heading("Located material"), EditorVisuals.Stack(5,
            EditorVisuals.Secondary(binding.Name), EditorVisuals.Details(binding.Hit.Material.ToString()),
            EditorVisuals.Secondary(MaterialBindingPick.Slot), status,
            EditorVisuals.Disclosure($"{binding.KnownUses.Count} other known uses", new ScrollViewer
            {
                MaxHeight = 132,
                Content = EditorVisuals.Details(string.Join("\n", binding.KnownUses))
            }),
            EditorVisuals.Secondary("A shared edit affects every use after activation, including uses outside this document."),
            diagnose, normalRoughness, metallic, EditorVisuals.Actions(edit, duplicate), copyNote, note, replace));
    }

    private void OpenLocatedMaterial(MaterialMode mode, LocatedMaterialBinding binding, Button origin)
    {
        if (!CanUseLocatedMaterial(binding) || _worker is not { } worker || _materialWindow is not null ||
            !_materialCanWrite || _materialSettlement.BlocksSave)
        { _editLine.Text = "The binding or material workspace is unavailable. Locate the surface again."; return; }
        worker.RecheckMaterialBinding(binding, current =>
        {
            if (!current || !CanUseLocatedMaterial(binding))
            { _editLine.Text = "The binding changed. Locate the surface again."; return; }
            worker.ReadMaterial(binding.Hit.Material, (result, legacy, packed, occlusion, combined) =>
            {
                if (!ReferenceEquals(_worker, worker) || !CanUseLocatedMaterial(binding) || !result.IsOk ||
                    result.Value.Material != binding.Hit.Material || (mode == MaterialMode.Edit && !result.Value.Editable))
                { _editLine.Text = "This material cannot be edited in the current workspace or the binding expired."; return; }
                ShowMaterialEditor(mode, origin, result.Value, binding.Name, legacy, packed, occlusion, combined, binding);
            });
        });
    }

    private void OnPicked(PickResult pick)
    {
        if (pick.Request != 0 && pick.Request != _pickRequest) return;
        if (pick.Toggle && pick.SelectionGeneration != _selection.Generation) return;
        if (pick.Result.Error is ControlError error)
        {
            _pickLine = "pick: " + error;
        }
        else if (pick.Result.Hit is RayHit hit)
        {
            if (!ViewportVisibilityReady || _viewportMembership?.Pickable(hit.Entity) == false) return;
            ApplyViewportPick(hit.Entity, pick.Toggle, scroll: !pick.Toggle, explicitVisit: pick.Request != 0);
            _pickLine = string.Format(CultureInfo.InvariantCulture, "pick: {0} at {1:F3} ({2:F1} ms)", hit.Entity, hit.Distance,
                                      pick.InputToAnswerMs);
        }
        else
        {
            ApplyViewportPick(null, pick.Toggle, scroll: true, explicitVisit: false);
            _pickLine = string.Format(CultureInfo.InvariantCulture, "pick: no hit ({0:F1} ms)", pick.InputToAnswerMs);
        }
        UpdateStatus();
    }

}
