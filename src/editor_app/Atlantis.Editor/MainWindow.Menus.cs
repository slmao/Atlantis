using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private sealed record MenuFocus(Control Origin, ulong Selection, long Lifetime, int Caret, int Start, int End);

    private MenuFocus? _menuFocus;
    private Button[] _mainMenuTriggers = [];
    private bool _menuAltPressed;
    private bool _menuSwitching;
    private Flyout? _activeWorkspaceMenu;
    private readonly TextBlock _workspaceSceneLabel = EditorVisuals.Ellipsis("");
    private readonly Ellipse _titleDirtyDot = EditorVisuals.StatusDot(EditorVisuals.Warning, 7);

    private Control BuildMainMenuBar(Expander sceneFiles, ToggleButton tasks, ToggleButton diagnostics)
    {
        Panel MenuBody()
        {
            var body = EditorVisuals.Stack(2);
            body.MinWidth = 196;
            return body;
        }

        bool Connected() => _worker is not null && !_referenceSessionFailed && !_leaveInProgress && !_recoveryDecision;
        TabItem? Tab(WorkspaceTab role) => _assetTabs.Items.OfType<TabItem>().FirstOrDefault(tab => Equals(tab.Tag, role));
        void SceneForm(TextBox input)
        {
            sceneFiles.IsExpanded = true;
            Dispatcher.UIThread.Post(() => { input.BringIntoView(); input.Focus(); }, DispatcherPriority.Loaded);
        }
        void AddTab(Panel body, string label, WorkspaceTab role) => AddMenuAction(body, label,
            () => Tab(role) is { IsEffectivelyEnabled: true }, () =>
            {
                if (Tab(role) is not TabItem tab) return;
                tab.Focus();
                _assetTabs.SelectedItem = tab;
                CommitWorkspaceTab(tab);
            });
        void AddToggle(Panel body, string label, ToggleButton source)
        {
            var item = AddMenuAction(body, label, () => source.IsEffectivelyEnabled,
                () => source.IsChecked = source.IsChecked != true, preserveFocus: true, source: source);
            void Sync() => item.Content = (source.IsChecked == true ? "✓  " : "     ") + label;
            source.IsCheckedChanged += (_, _) => Sync();
            Sync();
        }

        var file = MenuBody();
        AddMenuAction(file, "New scene", () => Connected() && _options.AllowSceneSaveAs && _newSceneSessionReady && _newScenePendingName is null,
            () => SceneForm(_newSceneName));
        AddTab(file, "Saved Scenes", WorkspaceTab.SavedScenes);
        AddMenuAction(file, "Open Here", CanOpenSelectedHere, () => _ = OpenHere(), preserveFocus: true);
        file.Children.Add(new Separator());
        var saveItem = AddMenuAction(file, "Save", () => _save.IsEffectivelyEnabled,
            () => { _save.Focus(); SaveWorkspaceDocument(); }, source: _save);
        ToolTip.SetTip(saveItem, "Ctrl+S");
        AddMenuAction(file, "Save As…", () => Connected() && _canAddMeshToDocument && !_saveAsPending,
            () => SceneForm(_saveAsName));

        var edit = MenuBody();
        var undoItem = AddMenuAction(edit, "Undo", () => _undo.IsEffectivelyEnabled,
            () => { _undo.Focus(); _worker?.Undo(); }, source: _undo);
        var redoItem = AddMenuAction(edit, "Redo", () => _redo.IsEffectivelyEnabled,
            () => { _redo.Focus(); _worker?.Redo(); }, source: _redo);
        ToolTip.SetTip(undoItem, "Ctrl+Z");
        ToolTip.SetTip(redoItem, "Ctrl+Y / Ctrl+Shift+Z");
        edit.Children.Add(new Separator());
        var duplicateItem = AddMenuAction(edit, "Duplicate", () => _duplicate.IsEffectivelyEnabled,
            DuplicateSelectedSubtree, preserveFocus: true, source: _duplicate);
        var deleteItem = AddMenuAction(edit, "Delete",
            () => _destroy.IsEffectivelyEnabled && !_hierarchyFilter.Active && SelectedReparentRow() is not null,
            () =>
            {
                if (!_hierarchyFilter.Active && SelectedReparentRow() is { } row) _worker?.DestroySubtree(row.Node, row);
            }, preserveFocus: true, source: _destroy);
        ToolTip.SetTip(duplicateItem, "Ctrl+D");
        ToolTip.SetTip(deleteItem, "Delete");

        var scene = MenuBody();
        AddMenuAction(scene, "Use selected Camera as Play Start",
            () => Connected() && !PlaytestActive && SelectedPlaytestCamera() is not null,
            ChoosePlaytestStart, preserveFocus: true);
        AddMenuAction(scene, "Use active camera as Play Start",
            () => Connected() && !PlaytestActive && _playtestStartCamera is not null,
            UseActivePlaytestCamera, preserveFocus: true);
        var runtime = new Button { Content = "Runtime  ›" };
        StyleMenuItem(runtime);
        var transport = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop };
        runtime.Flyout = transport;
        foreach (var (label, action) in new (string, Action)[]
        {
            ("Resume frames", () => _worker?.Play()),
            ("Pause frames", () => _worker?.Pause()),
            ("Step one frame", () => _worker?.StepFrame()),
        })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => { if (Connected() && !PlaytestActive) action(); };
            transport.Items.Add(item);
        }
        scene.Children.Add(runtime);
        AddMenuAction(scene, "Create node", () => _create.IsEffectivelyEnabled && SceneObjectMenuUnavailable() is null,
            () => _create.Flyout?.ShowAt(_create), source: _create);
        AddMenuAction(scene, "Scene files", () => sceneFiles.IsEffectivelyEnabled,
            () => { sceneFiles.IsExpanded = true; sceneFiles.Focus(); });
        scene.Children.Add(new Separator());
        _sceneStatisticsButton.Focusable = true;
        StyleMenuItem(_sceneStatisticsButton);
        _sceneStatisticsButton.Click += (_, _) => CloseWorkspaceMenus();
        scene.Children.Add(_sceneStatisticsButton);

        var view = MenuBody();
        var focusItem = AddMenuAction(view, "Focus selection", () => _focusSelection.IsEffectivelyEnabled, () =>
            NavigateViewport(_selection.Nodes), preserveFocus: true, source: _focusSelection);
        ToolTip.SetTip(focusItem, "F");
        AddMenuAction(view, "Scene camera", () => _resetCamera.IsEffectivelyEnabled, ResetToSceneCamera,
            preserveFocus: true, source: _resetCamera);
        var direction = new Button { Content = "View direction  ›" };
        AutomationProperties.SetName(direction, "View direction");
        StyleMenuItem(direction);
        var directions = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop };
        direction.Flyout = directions;
        foreach (var (name, index) in _viewDirection.Items.OfType<string>().Select((name, index) => (name, index)).Skip(1))
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                if (!ReferenceEquals(_activeWorkspaceMenu?.Content, view) || !_viewDirection.IsEffectivelyEnabled ||
                    !MenuTargetCurrent()) return;
                _viewDirection.SelectedIndex = index;
                CloseWorkspaceMenus();
            };
            directions.Items.Add(item);
        }
        direction.Bind(IsEnabledProperty, _viewDirection.GetObservable(IsEffectivelyEnabledProperty));
        view.Children.Add(direction);
        AddMenuAction(view, "View Bookmarks", () => _viewBookmarks.IsEffectivelyEnabled && !BistroLocatorProtected(),
            ShowViewBookmarks, source: _viewBookmarks);
        view.Children.Add(new Separator());
        AddToggle(view, "Viewport guides", _viewportGuides);

        var window = MenuBody();
        AddMenuAction(window, "Hierarchy", () => _entities.IsEffectivelyEnabled, () => _entities.Focus());
        AddTab(window, "Inspector", WorkspaceTab.Inspector);
        AddTab(window, "Assets", WorkspaceTab.Assets);
        AddTab(window, "Saved Scenes", WorkspaceTab.SavedScenes);
        window.Children.Add(new Separator());
        AddToggle(window, "Tasks & Issues", tasks);
        AddToggle(window, "Diagnostics", diagnostics);
        window.Children.Add(new Separator());
        _resetWorkspaceLayout.IsVisible = _workspaceStore is not null;
        _resetWorkspaceLayout.Click += (_, _) => CloseWorkspaceMenus();
        ToolTip.SetShowOnDisabled(_resetWorkspaceLayout, true);
        StyleMenuItem(_resetWorkspaceLayout);
        window.Children.Add(_resetWorkspaceLayout);
        _workspaceLayoutFeedback.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _workspaceLayoutFeedback.MaxWidth = 220;
        _workspaceLayoutFeedback.IsVisible = !string.IsNullOrEmpty(_workspaceLayoutFeedback.Text);
        window.Children.Add(_workspaceLayoutFeedback);

        _mainMenuTriggers = [CreateWorkspaceMenu("File", file, main: true), CreateWorkspaceMenu("Edit", edit, main: true),
            CreateWorkspaceMenu("Scene", scene, main: true), CreateWorkspaceMenu("View", view, main: true),
            CreateWorkspaceMenu("Window", window, main: true)];
        foreach (Button trigger in _mainMenuTriggers)
        {
            trigger.MinHeight = 26;
            trigger.Padding = new Thickness(8, 2);
            WindowDecorationProperties.SetElementRole(trigger, WindowDecorationsElementRole.User);
        }
        var brandMark = EditorVisuals.FilledIcon(EditorVisuals.AtlantisMark, EditorVisuals.BrandBlue, 16);
        var brandText = EditorVisuals.Heading("Atlantis");
        brandText.Margin = new Thickness(6, 0, 10, 0);
        var brand = WorkspaceRow(brandMark, brandText);
        WindowDecorationProperties.SetElementRole(brand, WindowDecorationsElementRole.TitleBar);
        var leftRow = WorkspaceRow([brand, .. _mainMenuTriggers]);
        leftRow.HorizontalAlignment = HorizontalAlignment.Left;
        leftRow.Margin = new Thickness(10, 0, 0, 0);

        ShowWorkspaceSceneName(_options.Scene == "bistro" ? "Bistro" : _options.Scene);
        _workspaceSceneLabel.FontWeight = FontWeight.SemiBold;
        _workspaceSceneLabel.FontSize = 12.5;
        _workspaceSceneLabel.Foreground = EditorVisuals.Ink;
        _workspaceSceneLabel.Margin = new Thickness(5, 0, 0, 0);
        _titleDirtyDot.IsVisible = false;
        _titleDirtyDot.Margin = new Thickness(6, 0, 0, 0);
        ToolTip.SetTip(_titleDirtyDot, "Unsaved changes");
        AutomationProperties.SetName(_titleDirtyDot, "Unsaved changes");
        var pillContent = EditorVisuals.Columns("Auto,*,Auto",
            EditorVisuals.WorkspaceIcon(EditorVisuals.File, EditorVisuals.Subtle, 13),
            _workspaceSceneLabel, _titleDirtyDot);
        var pill = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 3),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = pillContent,
        };
        WindowDecorationProperties.SetElementRole(pill, WindowDecorationsElementRole.TitleBar);

        var dragSurface = new Border { Background = Brushes.Transparent };
        WindowDecorationProperties.SetElementRole(dragSurface, WindowDecorationsElementRole.TitleBar);
        var bar = new Grid { Height = 36, Background = EditorVisuals.Canvas };
        bar.Children.Add(dragSurface);
        bar.Children.Add(leftRow);
        bar.Children.Add(pill);
        bar.SizeChanged += (_, e) =>
        {
            double leftReserve = (leftRow.Bounds.Width > 0 ? leftRow.Bounds.Width : 340) + 24;
            double sideMax = Math.Max(leftReserve, 152);
            double pillBudget = Math.Max(0, e.NewSize.Width - 2 * sideMax);
            pill.IsVisible = pillBudget >= 72;
            if (pillBudget >= 72) pill.MaxWidth = pillBudget;
        };
        return bar;
    }

    private void ShowWorkspaceSceneName(string scene)
    {
        _workspaceSceneLabel.Text = scene;
        ToolTip.SetTip(_workspaceSceneLabel, scene);
        AutomationProperties.SetName(_workspaceSceneLabel, scene);
    }

    private void UpdateTitleDirtyIndicator(bool dirty) => _titleDirtyDot.IsVisible = dirty;

    private void CommitWorkspaceTab(TabItem tab)
    {
        if (!ReferenceEquals(_assetTabs.SelectedItem, tab) || tab.Tag is not WorkspaceTab choice || _workspaceStore is null) return;
        _workspaceLayout = _workspaceLayout with { Tab = choice };
        WriteWorkspaceLayout(store => store.SetTab(choice), "Tab changed for this window. Settings could not be saved.");
    }

    private void SaveWorkspaceDocument()
    {
        SettleInspectorBlur();
        _worker?.Save();
    }

    private static void StyleMenuItem(Button item)
    {
        item.Classes.Add("workspace-menu-item");
        item.Classes.Add("workspace-command");
        item.HorizontalAlignment = HorizontalAlignment.Stretch;
        item.HorizontalContentAlignment = HorizontalAlignment.Left;
    }

    private Button AddMenuAction(Panel body, string label, Func<bool> available, Action run,
        bool preserveFocus = false, Control? source = null)
    {
        var item = new Button { Content = label, IsEnabled = available() };
        AutomationProperties.SetName(item, label);
        StyleMenuItem(item);
        body.Children.Add(item);
        // Refresh on open even if eligibility is based on several live predicates.
        item.Tag = (Action)(() => item.IsEnabled = available());
        if (source is not null)
        {
            source.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsEffectivelyEnabledProperty) item.IsEnabled = available();
            };
        }
        item.Click += (_, _) =>
        {
            if (!ReferenceEquals(_activeWorkspaceMenu?.Content, body) || !available() || !MenuTargetCurrent()) return;
            if (!preserveFocus)
            {
                var prior = _menuFocus;
                _menuFocus = null;
                CloseWorkspaceMenus();
                if (prior is { } focus && CanRestoreMenuFocus(focus)) focus.Origin.Focus();
            }
            else CloseWorkspaceMenus();
            run();
        };
        return item;
    }

    private bool MenuTargetCurrent() => _menuFocus is not { } saved ||
        saved.Selection == _selection.Generation && saved.Lifetime == _meshDocumentLifetime &&
        saved.Lifetime == (_worker?.MeshDocumentLifetime ?? _meshDocumentLifetime);

    private bool CanRestoreMenuFocus(MenuFocus prior) =>
        prior.Selection == _selection.Generation && prior.Lifetime == _meshDocumentLifetime &&
        TopLevel.GetTopLevel(prior.Origin) == this && prior.Origin.IsEffectivelyVisible &&
        prior.Origin.IsEffectivelyEnabled && !ReferenceEquals(prior.Origin, _invalidatedInput);

    private void RetireMenuNavigation()
    {
        _menuAltPressed = false;
        _menuFocus = null;
        CloseWorkspaceMenus();
    }

    private void CaptureMenuFocus()
    {
        if (_menuFocus is not null || FocusManager?.GetFocusedElement() is not Control origin ||
            TopLevel.GetTopLevel(origin) != this) return;
        var box = origin as TextBox;
        _menuFocus = new(origin, _selection.Generation, _meshDocumentLifetime,
            box?.CaretIndex ?? 0, box?.SelectionStart ?? 0, box?.SelectionEnd ?? 0);
    }

    private void RestoreMenuFocus(Button fallback)
    {
        var saved = _menuFocus;
        _menuFocus = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shuttingDown || !IsActive || _activeWorkspaceMenu is not null) return;
            var current = FocusManager?.GetFocusedElement() as Control;
            if (current is not null && TopLevel.GetTopLevel(current) == this && !ReferenceEquals(current, fallback) &&
                !ReferenceEquals(current, saved?.Origin)) return;
            if (saved is { } prior && CanRestoreMenuFocus(prior))
            {
                prior.Origin.Focus();
                if (prior.Origin is TextBox box)
                {
                    box.CaretIndex = prior.Caret;
                    box.SelectionStart = prior.Start;
                    box.SelectionEnd = prior.End;
                }
            }
            else if (VisibleMenuTrigger(fallback)) fallback.Focus();
            else _workspaceMenus.Select(item => item.Trigger).FirstOrDefault(VisibleMenuTrigger)?.Focus();
        }, DispatcherPriority.Input);
    }

    private bool VisibleMenuTrigger(Button trigger) => TopLevel.GetTopLevel(trigger) == this &&
        trigger.IsEffectivelyVisible && trigger.IsEffectivelyEnabled;

    private void WireWorkspaceMenu(Button trigger, Flyout popup, Panel contents)
    {
        Control[] Items() => contents.Children.Where(item =>
            item.Focusable && item.IsEffectivelyVisible && item.IsEffectivelyEnabled).ToArray();

        trigger.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(trigger).Properties.IsLeftButtonPressed) CaptureMenuFocus();
        }, RoutingStrategies.Tunnel);
        trigger.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Enter or Key.Space) || e.KeyModifiers != KeyModifiers.None) return;
            CaptureMenuFocus();
            popup.ShowAt(trigger);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        popup.Opening += (_, _) =>
        {
            CaptureMenuFocus();
            foreach (var item in contents.Children)
                if (item.Tag is Action refresh) refresh();
            trigger.Classes.Set("workspace-menu-open", true);
        };
        popup.Opened += (_, _) =>
        {
            _activeWorkspaceMenu = popup;
            Dispatcher.UIThread.Post(() =>
            {
                if (popup.IsOpen) Items().FirstOrDefault()?.Focus(NavigationMethod.Directional);
            }, DispatcherPriority.Input);
        };
        popup.Closed += (_, _) =>
        {
            trigger.Classes.Set("workspace-menu-open", false);
            if (ReferenceEquals(_activeWorkspaceMenu, popup)) _activeWorkspaceMenu = null;
            if (!_menuSwitching && _menuFocus is not null) RestoreMenuFocus(trigger);
        };
        contents.AddHandler(KeyDownEvent, (_, e) => HandleWorkspacePopupKey(trigger, popup, contents, e), RoutingStrategies.Tunnel);
    }

    private void HandleWorkspacePopupKey(Button trigger, Flyout popup, Panel contents, KeyEventArgs e)
    {
        if (e.Handled || contents.Children.OfType<ComboBox>().Any(combo => combo.IsDropDownOpen) ||
            contents.Children.OfType<Button>().Any(item => item.Flyout is PopupFlyoutBase { IsOpen: true })) return;
        if (e.Key == Key.Escape)
        {
            popup.Hide();
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down)
        {
            var rows = contents.Children.Where(item =>
                item.Focusable && item.IsEffectivelyVisible && item.IsEffectivelyEnabled).ToArray();
            if (rows.Length == 0) return;
            int current = Array.FindIndex(rows, item => item.IsKeyboardFocusWithin);
            int step = e.Key == Key.Down ? 1 : -1;
            int next = current < 0 ? (step == 1 ? 0 : rows.Length - 1) : (current + step + rows.Length) % rows.Length;
            rows[next].Focus(NavigationMethod.Directional);
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right && MoveMainMenu(trigger, e.Key, open: true))
            e.Handled = true;
    }

    private bool MoveMainMenu(Button trigger, Key key, bool open)
    {
        int index = Array.IndexOf(_mainMenuTriggers, trigger);
        if (index < 0) return false;
        int delta = key == Key.Right ? 1 : -1;
        var next = _mainMenuTriggers[(index + delta + _mainMenuTriggers.Length) % _mainMenuTriggers.Length];
        _menuSwitching = true;
        try
        {
            CloseWorkspaceMenus();
            next.Focus();
            if (open) next.Flyout?.ShowAt(next);
        }
        finally { _menuSwitching = false; }
        return true;
    }

    private bool HandleMainMenuKey(KeyEventArgs e)
    {
        if (e.Key == Key.LeftAlt)
        {
            _menuAltPressed = e.KeyModifiers == KeyModifiers.Alt && _activeWorkspaceMenu is null;
            return false;
        }
        _menuAltPressed = false;
        if (_activeWorkspaceMenu is { Content: Panel contents } popup)
        {
            var open = _workspaceMenus.FirstOrDefault(menu => ReferenceEquals(menu.Popup, popup));
            if (open.Trigger is not null)
                HandleWorkspacePopupKey(open.Trigger, popup, contents, e);
            return e.Handled;
        }
        if (FocusManager?.GetFocusedElement() is not Button trigger || !_mainMenuTriggers.Contains(trigger)) return false;
        if (e.Key == Key.Escape && _activeWorkspaceMenu is null && _menuFocus is not null)
        {
            RestoreMenuFocus(trigger);
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right && e.KeyModifiers == KeyModifiers.None)
            e.Handled = MoveMainMenu(trigger, e.Key, open: false);
        return e.Handled;
    }

    private void EnterMainMenuFromAlt(KeyEventArgs e)
    {
        if (e.Key != Key.LeftAlt || !_menuAltPressed || _mainMenuTriggers.Length == 0 ||
            _leaveInProgress || _recoveryDecision) return;
        _menuAltPressed = false;
        CaptureMenuFocus();
        _mainMenuTriggers[0].Focus();
        e.Handled = true;
    }
}
