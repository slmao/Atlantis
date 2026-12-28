using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Authoring;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private sealed record MenuFocus(Control Origin, ulong Selection, long Lifetime, int Caret, int Start, int End);

    private MenuFocus? _menuFocus;
    private Button[] _mainMenuTriggers = [];
    private bool _menuAltPressed;
    private bool _menuSwitching;
    private Flyout? _activeWorkspaceMenu;
    private MenuFlyout? _hierarchyRowMenu;
    private MenuFlyout? _hierarchyEmptyMenu;
    private Action? _refreshHierarchyRowMenu;
    private Action? _refreshHierarchyEmptyMenu;
    private bool _hierarchyContextMenuOpen;
    private readonly TextBlock _workspaceSceneLabel = EditorVisuals.Ellipsis("");
    private readonly Ellipse _titleDirtyDot = EditorVisuals.StatusDot(EditorVisuals.Warning, 7);
    private readonly Ellipse _saveDirtyDot = EditorVisuals.StatusDot(EditorVisuals.Warning, 6);
    private Border? _sceneFileModal;
    private Control? _sceneFileNewSection, _sceneFileSaveAsSection;
    private TextBlock? _sceneFileModalTitle;
    private bool _sceneFileModalOpen;

    internal void OpenSceneFileModal(bool saveAs)
    {
        if (_sceneFileModal is null) return;
        _sceneFileModalOpen = true;
        if (_sceneFileModalTitle is not null)
            _sceneFileModalTitle.Text = saveAs ? "Save Scene As…" : "New Scene";
        if (_sceneFileNewSection is not null) _sceneFileNewSection.IsVisible = !saveAs;
        if (_sceneFileSaveAsSection is not null) _sceneFileSaveAsSection.IsVisible = saveAs;
        _sceneFileModal.Opacity = 1;
        _sceneFileModal.IsHitTestVisible = true;
        TextBox target = saveAs ? _saveAsName : _newSceneName;
        Dispatcher.UIThread.Post(() => { target.Focus(); target.SelectAll(); }, DispatcherPriority.Loaded);
    }

    internal void CloseSceneFileModal()
    {
        if (_sceneFileModal is null || !_sceneFileModalOpen) return;
        _sceneFileModalOpen = false;
        _sceneFileModal.Opacity = 0;
        _sceneFileModal.IsHitTestVisible = false;
    }

    private Control BuildMainMenuBar(Expander sceneFiles, ToggleButton tasks, ToggleButton diagnostics, ToggleButton? projectIssues = null)
    {
        Panel MenuBody()
        {
            var body = EditorVisuals.Stack(2);
            body.MinWidth = 224;
            return body;
        }

        bool Connected() => _worker is not null && !_referenceSessionFailed && !_leaveInProgress && !_recoveryDecision;
        TabItem? Tab(WorkspaceTab role) => _assetTabs.Items.OfType<TabItem>().FirstOrDefault(tab => Equals(tab.Tag, role));
        void AddTab(Panel body, string label, WorkspaceTab role, string? icon = null) => AddMenuAction(body, label,
            () => Tab(role) is { IsEffectivelyEnabled: true }, () =>
            {
                if (Tab(role) is not TabItem tab) return;
                tab.Focus();
                _assetTabs.SelectedItem = tab;
                CommitWorkspaceTab(tab);
            }, icon: icon);
        void AddToggle(Panel body, string label, ToggleButton source, string? icon = null)
        {
            var item = AddMenuAction(body, label, () => source.IsEffectivelyEnabled,
                () => source.IsChecked = source.IsChecked != true, preserveFocus: true, source: source, icon: icon);
            void Sync() => item.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.MenuRow(source.IsChecked == true ? EditorVisuals.Check : icon, label, null,
                    source.IsChecked == true ? EditorVisuals.Accent : EditorVisuals.Muted));
            source.IsCheckedChanged += (_, _) => Sync();
            Sync();
        }

        var file = MenuBody();
        AddMenuAction(file, "New scene", () => Connected() && _options.AllowSceneSaveAs && _newSceneSessionReady && _newScenePendingName is null,
            () => OpenSceneFileModal(saveAs: false), icon: EditorVisuals.NewFile);
        AddTab(file, "Saved Scenes", WorkspaceTab.SavedScenes, EditorVisuals.Folder);
        AddMenuAction(file, "Open Here", CanOpenSelectedHere, () => _ = OpenHere(), preserveFocus: true, icon: EditorVisuals.FolderOpen);
        file.Children.Add(new Separator());
        var saveItem = AddMenuAction(file, "Save", () => _save.IsEffectivelyEnabled,
            () => { _save.Focus(); SaveWorkspaceDocument(); }, source: _save, icon: EditorVisuals.Save, shortcut: "Ctrl+S");
        ToolTip.SetTip(saveItem, "Ctrl+S");
        AddMenuAction(file, "Save As…", () => Connected() && _canAddMeshToDocument && !_saveAsPending,
            () => OpenSceneFileModal(saveAs: true), icon: EditorVisuals.SaveAs);

        var edit = MenuBody();
        var undoItem = AddMenuAction(edit, "Undo", () => _undo.IsEffectivelyEnabled,
            () => { _undo.Focus(); ExecuteWorkspaceUndo(); }, source: _undo, icon: EditorVisuals.Undo, shortcut: "Ctrl+Z");
        var redoItem = AddMenuAction(edit, "Redo", () => _redo.IsEffectivelyEnabled,
            () => { _redo.Focus(); ExecuteWorkspaceRedo(); }, source: _redo, icon: EditorVisuals.Redo, shortcut: "Ctrl+Y");
        ToolTip.SetTip(undoItem, "Ctrl+Z");
        ToolTip.SetTip(redoItem, "Ctrl+Y / Ctrl+Shift+Z");
        edit.Children.Add(new Separator());
        var duplicateItem = AddMenuAction(edit, "Duplicate", () => _duplicate.IsEffectivelyEnabled,
            DuplicateSelectedSubtree, preserveFocus: true, source: _duplicate, icon: EditorVisuals.Duplicate, shortcut: "Ctrl+D");
        var deleteItem = AddMenuAction(edit, "Delete",
            () => _destroy.IsEffectivelyEnabled && SelectedDestroyRows() is not null,
            () => DestroySelectedSubtrees(), preserveFocus: true, source: _destroy, icon: EditorVisuals.Trash, shortcut: "Del",
            iconForeground: EditorVisuals.Error);
        ToolTip.SetTip(duplicateItem, "Ctrl+D");
        ToolTip.SetTip(deleteItem, "Delete");
        edit.Children.Add(new Separator());
        var dropItem = AddMenuAction(edit, "Drop to Surface",
            () => SelectedDropRows() is not null,
            () => DropSelectedToSurface(), preserveFocus: true, icon: EditorVisuals.DropToSurface, shortcut: "End");
        ToolTip.SetTip(dropItem, "Drop selection onto surface below (End)");

        var scene = MenuBody();
        AddMenuAction(scene, "Rendering & Post Processing",
            () => Connected() && !PlaytestActive,
            OpenRenderingAndPostProcessing, preserveFocus: true, icon: EditorVisuals.Sparkles, iconForeground: EditorVisuals.Accent);
        AddMenuAction(scene, "Scene Environment…",
            () => Connected() && !PlaytestActive,
            ShowSceneEnvironment, preserveFocus: true, icon: EditorVisuals.Environment, iconForeground: EditorVisuals.TypeEnvironment);
        scene.Children.Add(new Separator());
        AddMenuAction(scene, "Use selected Camera as Play Start",
            () => Connected() && !PlaytestActive && SelectedPlaytestCamera() is not null,
            ChoosePlaytestStart, preserveFocus: true, icon: EditorVisuals.Camera);
        AddMenuAction(scene, "Use active camera as Play Start",
            () => Connected() && !PlaytestActive && _playtestStartCamera is not null,
            UseActivePlaytestCamera, preserveFocus: true, icon: EditorVisuals.Play);
        var runtime = new Button { Content = "Runtime  ›" };
        runtime.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Play, "Runtime", "›"));
        StyleMenuItem(runtime);
        var transport = new MenuFlyout { Placement = PlacementMode.RightEdgeAlignedTop };
        runtime.Flyout = transport;
        foreach (var (label, action, icon) in new (string, Action, string)[]
        {
            ("Resume frames", () => _worker?.Play(), EditorVisuals.Play),
            ("Pause frames", () => _worker?.Pause(), EditorVisuals.Pause),
            ("Step one frame", () => _worker?.StepFrame(), EditorVisuals.Step),
        })
        {
            var item = new MenuItem { Header = label, Icon = EditorVisuals.WorkspaceIcon(icon, EditorVisuals.Muted, 14) };
            item.Click += (_, _) => { if (Connected() && !PlaytestActive) action(); };
            transport.Items.Add(item);
        }
        scene.Children.Add(runtime);
        AddMenuAction(scene, "Create node", () => _create.IsEffectivelyEnabled && SceneObjectMenuUnavailable() is null,
            () => _create.Flyout?.ShowAt(_create), source: _create, icon: EditorVisuals.Plus, iconForeground: EditorVisuals.Accent);
        AddMenuAction(scene, "Scene files", () => sceneFiles.IsEffectivelyEnabled,
            () => { sceneFiles.IsExpanded = true; sceneFiles.Focus(); }, icon: EditorVisuals.File);
        scene.Children.Add(new Separator());
        _sceneStatisticsButton.Focusable = true;
        _sceneStatisticsButton.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Chart, "Scene statistics"));
        StyleMenuItem(_sceneStatisticsButton);
        _sceneStatisticsButton.Click += (_, _) => CloseWorkspaceMenus();
        scene.Children.Add(_sceneStatisticsButton);

        var view = MenuBody();
        var focusItem = AddMenuAction(view, "Focus selection", () => _focusSelection.IsEffectivelyEnabled, () =>
            NavigateViewport(_selection.Nodes), preserveFocus: true, source: _focusSelection, icon: EditorVisuals.FocusSelection, shortcut: "F");
        ToolTip.SetTip(focusItem, "F");
        AddMenuAction(view, "Scene camera", () => _resetCamera.IsEffectivelyEnabled, ResetToSceneCamera,
            preserveFocus: true, source: _resetCamera, icon: EditorVisuals.Camera);
        var direction = new Button { Content = "View direction  ›" };
        direction.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Compass, "View direction", "›"));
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
            ShowViewBookmarks, source: _viewBookmarks, icon: EditorVisuals.Bookmark);
        view.Children.Add(new Separator());
        AddToggle(view, "Viewport guides", _viewportGuides, EditorVisuals.Compass);
        view.Children.Add(new Separator());
        AddMenuAction(view, "Command Palette…", () => !PlaytestActive && !_leaveInProgress && !_recoveryDecision,
            OpenCommandPalette, preserveFocus: true, icon: EditorVisuals.Search, shortcut: "Ctrl+K", iconForeground: EditorVisuals.Accent);
        view.Children.Add(new Separator());
        AddMenuAction(view, "Capture RenderDoc Frame", CanTriggerRenderDocCapture, TriggerRenderDocCapture,
            preserveFocus: true, source: _renderDocCapture, icon: EditorVisuals.RenderDocCapture, shortcut: "Ctrl+Shift+C",
            iconForeground: EditorVisuals.Success);

        var window = MenuBody();
        AddMenuAction(window, "Hierarchy", () => _entities.IsEffectivelyEnabled, () => _entities.Focus(), icon: EditorVisuals.Folder);
        AddTab(window, "Inspector", WorkspaceTab.Inspector, EditorVisuals.Sliders);
        AddTab(window, "Assets", WorkspaceTab.Assets, EditorVisuals.Catalog);
        AddTab(window, "Saved Scenes", WorkspaceTab.SavedScenes, EditorVisuals.File);
        AddMenuAction(window, "Material Studio", () => !_leaveInProgress && !_shuttingDown,
            () => OpenMaterialStudioWindow(createNew: false), icon: EditorVisuals.Material, iconForeground: EditorVisuals.TypeMaterial);
        AddMenuAction(window, "UI Editor", () => !_leaveInProgress && !_shuttingDown, OpenUiEditorWindow, icon: EditorVisuals.Layout);
        AddMenuAction(window, "Animation Editor", () => !_leaveInProgress && !_shuttingDown, OpenAnimationEditorWindow, icon: EditorVisuals.Sparkles);
        AddMenuAction(window, "VFX Editor", () => !_leaveInProgress && !_shuttingDown, OpenVfxEditorWindow, icon: EditorVisuals.Sparkles);
        AddMenuAction(window, "Experiment Review", () => !_leaveInProgress && !_shuttingDown, OpenExperimentReviewWindow, icon: EditorVisuals.Tasks);
        window.Children.Add(new Separator());
        AddToggle(window, "Tasks & Issues", tasks, EditorVisuals.Tasks);
        AddToggle(window, "Diagnostics", diagnostics, EditorVisuals.Terminal);
        window.Children.Add(new Separator());
        _resetWorkspaceLayout.IsVisible = _workspaceStore is not null;
        _resetWorkspaceLayout.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.MenuRow(EditorVisuals.Layout, "Reset Workspace Layout"));
        _resetWorkspaceLayout.Click += (_, _) => CloseWorkspaceMenus();
        ToolTip.SetShowOnDisabled(_resetWorkspaceLayout, true);
        StyleMenuItem(_resetWorkspaceLayout);
        window.Children.Add(_resetWorkspaceLayout);
        _workspaceLayoutFeedback.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _workspaceLayoutFeedback.MaxWidth = 220;
        _workspaceLayoutFeedback.IsVisible = !string.IsNullOrEmpty(_workspaceLayoutFeedback.Text);
        window.Children.Add(_workspaceLayoutFeedback);

        var menuTriggers = new List<Button>
        {
            CreateWorkspaceMenu("File", file, main: true),
            CreateWorkspaceMenu("Edit", edit, main: true),
            CreateWorkspaceMenu("Scene", scene, main: true),
            CreateWorkspaceMenu("View", view, main: true),
            CreateWorkspaceMenu("Window", window, main: true),
        };
        if (HasStandaloneProject)
        {
            var project = MenuBody();
            AddMenuAction(project, "Build Project", () => !_projectWorkflowBusy && !PlaytestActive,
                () => _ = RunStandaloneProjectBuildAsync(), icon: EditorVisuals.Sparkles);
            AddMenuAction(project, "Check References", () => !_projectWorkflowBusy,
                () => _ = RunStandaloneProjectCheckAsync(null), icon: EditorVisuals.Tasks);
            AddMenuAction(project, "Import glTF…", () => !_projectWorkflowBusy && !PlaytestActive,
                () => _ = PromptAndImportGltfAsync(reimport: false), icon: EditorVisuals.Plus);
            AddMenuAction(project, "Reimport glTF…", () => !_projectWorkflowBusy && !PlaytestActive,
                () => _ = PromptAndImportGltfAsync(reimport: true), icon: EditorVisuals.Catalog);
            project.Children.Add(new Separator());
            AddMenuAction(project, "Gameplay Schema", () => !_leaveInProgress, ToggleGameplaySchemaMode, icon: EditorVisuals.Sliders);
            if (projectIssues is not null) AddToggle(project, "Project Issues", projectIssues, EditorVisuals.Tasks);
            project.Children.Add(new Separator());
            AddMenuAction(project, "Playtest Standalone Game", () => _play.IsEffectivelyEnabled, TogglePlaytest, icon: EditorVisuals.Camera);
            menuTriggers.Add(CreateWorkspaceMenu("Project", project, main: true));
        }
        _mainMenuTriggers = menuTriggers.ToArray();
        foreach (Button trigger in _mainMenuTriggers)
        {
            trigger.MinHeight = 26;
            trigger.FontSize = 12;
            trigger.Foreground = EditorVisuals.Muted;
            trigger.Padding = new Thickness(8, 2);
            WindowDecorationProperties.SetElementRole(trigger, WindowDecorationsElementRole.User);
        }
        var brandMark = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            Background = EditorVisuals.AccentFill,
            VerticalAlignment = VerticalAlignment.Center,
            Child = EditorVisuals.FilledIcon(EditorVisuals.AtlantisMark, Brushes.White, 10),
        };
        var brandText = EditorVisuals.Heading("Atlantis", 13);
        brandText.Margin = new Thickness(7, 0, 10, 0);
        var brand = WorkspaceRow(brandMark, brandText);
        WindowDecorationProperties.SetElementRole(brand, WindowDecorationsElementRole.TitleBar);
        var leftRow = WorkspaceRow([brand, .. _mainMenuTriggers]);
        leftRow.HorizontalAlignment = HorizontalAlignment.Left;
        leftRow.Margin = new Thickness(10, 0, 0, 0);

        ShowWorkspaceSceneName(_sceneDisplayName == "bistro" ? "Bistro" : _sceneDisplayName);
        _workspaceSceneLabel.FontWeight = FontWeight.SemiBold;
        _workspaceSceneLabel.FontSize = 12;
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

    private void UpdateTitleDirtyIndicator(bool dirty)
    {
        _titleDirtyDot.IsVisible = dirty;
        _saveDirtyDot.IsVisible = dirty;
    }

    private void CommitWorkspaceTab(TabItem tab)
    {
        if (!ReferenceEquals(_assetTabs.SelectedItem, tab) || tab.Tag is not WorkspaceTab choice || _workspaceStore is null) return;
        _workspaceLayout = _workspaceLayout with { Tab = choice };
        WriteWorkspaceLayout(store => store.SetTab(choice), "Tab changed for this window. Settings could not be saved.");
    }

    private void SaveWorkspaceDocument()
    {
        SettleInspectorBlur();
        if (!TrySaveGameplayComponentsIfDirty(out _)) return;
        if (!HasStandaloneProject || _documentState.State?.Dirty == true || _gameplayComponentsSession is null)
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
        bool preserveFocus = false, Control? source = null, string? icon = null, string? shortcut = null,
        IBrush? iconForeground = null)
    {
        var item = new Button { Content = label, IsEnabled = available() };
        item.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.MenuRow(icon, text ?? label, shortcut, iconForeground));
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

    private void CloseHierarchyContextMenu()
    {
        if (_hierarchyRowMenu?.IsOpen == true) _hierarchyRowMenu.Hide();
        if (_hierarchyEmptyMenu?.IsOpen == true) _hierarchyEmptyMenu.Hide();
        _hierarchyContextMenuOpen = false;
    }

    private void EnsureHierarchyRowMenu()
    {
        if (_hierarchyRowMenu is not null) return;
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        var refreshers = new List<Action>();

        void AddItem(Func<string> header, Func<bool> enabled, Func<string?> tip, Action run, string? icon = null, IBrush? tint = null)
        {
            var item = new MenuItem
            {
                Header = header(),
                Icon = icon is not null ? EditorVisuals.WorkspaceIcon(icon, tint ?? EditorVisuals.Muted, 14) : null,
            };
            ToolTip.SetShowOnDisabled(item, true);
            item.Click += (_, _) =>
            {
                CloseHierarchyContextMenu();
                if (enabled()) run();
            };
            menu.Items.Add(item);
            refreshers.Add(() =>
            {
                item.Header = header();
                item.IsEnabled = enabled();
                ToolTip.SetTip(item, tip());
            });
        }

        AddItem(
            () => "Focus selection",
            () => _focusSelection.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_focusSelection)?.ToString() ?? "Focus selection (F)",
            () => NavigateViewport(_selection.Nodes),
            EditorVisuals.FocusSelection);
        AddItem(
            () => _selection.Nodes.Count >= 2 ? "Batch Rename…" : "Rename…",
            () => (_selection.Nodes.Count == 1 && _nameBox is { IsReadOnly: false }) ||
                  (_selection.Nodes.Count >= 2 && _batchRename.IsEffectivelyEnabled),
            () => _selection.Nodes.Count >= 2 ? "Batch rename (F2)" : "Rename node (F2)",
            () => ExecuteEditorShortcut(EditorShortcutCommand.Rename),
            EditorVisuals.Edit);
        AddItem(
            () => "Drop to Surface",
            () => SelectedDropRows() is not null,
            () => "Drop selection onto surface below (End)",
            () => DropSelectedToSurface(),
            EditorVisuals.DropToSurface);
        menu.Items.Add(new Separator());
        AddItem(
            () => _duplicate.Content?.ToString() ?? "Duplicate subtree",
            () => _duplicate.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_duplicate)?.ToString() ?? "Duplicate (Ctrl+D)",
            DuplicateSelectedSubtree,
            EditorVisuals.Duplicate);
        AddItem(
            () => _selection.Nodes.Count > 1 ? "Delete subtrees" : "Delete subtree",
            () => _destroy.IsEffectivelyEnabled && SelectedDestroyRows() is not null,
            () => ToolTip.GetTip(_destroy)?.ToString() ?? "Delete (Delete)",
            () => DestroySelectedSubtrees(),
            EditorVisuals.Trash,
            EditorVisuals.Error);
        menu.Items.Add(new Separator());
        AddItem(
            () => "Create Empty Child",
            () => _createItems.TryGetValue(SceneObjectPreset.EmptyChild, out var child) && child.IsEnabled,
            () => _createItems.TryGetValue(SceneObjectPreset.EmptyChild, out var child) ? ToolTip.GetTip(child)?.ToString() : null,
            () => CreateSceneObject(SceneObjectPreset.EmptyChild),
            EditorVisuals.Plus,
            EditorVisuals.Accent);
        AddItem(
            () => "Move to Root",
            () => _toRoot.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_toRoot)?.ToString(),
            () => { if (CaptureSelectedReparent() is { } source) SubmitReparent(source, null, drag: false); },
            EditorVisuals.Folder);
        AddItem(
            () => "Move Up",
            () => _moveUp.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_moveUp)?.ToString(),
            () => MoveSelectedSibling(SiblingDirection.Up));
        AddItem(
            () => "Move Down",
            () => _moveDown.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_moveDown)?.ToString(),
            () => MoveSelectedSibling(SiblingDirection.Down));
        AddItem(
            () => "Pick Up for Reparent",
            () => _pickUp.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_pickUp)?.ToString(),
            () =>
            {
                _pickedUp = CaptureSelectedReparent();
                if (_pickedUp is { } source) ShowReparentState($"Picked up {source.Node}. Select its new parent.");
                UpdateHierarchyActions();
            });
        AddItem(
            () => "Move Picked Node Here",
            () => _moveHere.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_moveHere)?.ToString(),
            () =>
            {
                if (_pickedUp is { } source && SelectedReparentRow() is { } target)
                {
                    _pickedUp = null;
                    SubmitReparent(source, target, drag: false);
                }
            });
        menu.Items.Add(new Separator());
        AddItem(
            () => "Hide node",
            () => _hideViewportNode.IsEffectivelyEnabled,
            () => null,
            () => ChangeVisibility(VisibilityAction.HideNode),
            EditorVisuals.EyeOff);
        AddItem(
            () => "Hide subtree",
            () => _hideViewportSubtree.IsEffectivelyEnabled,
            () => null,
            () => ChangeVisibility(VisibilityAction.HideSubtree),
            EditorVisuals.EyeOff);
        AddItem(
            () => "Lock viewport pick",
            () => _lockViewportPick.IsEffectivelyEnabled,
            () => null,
            () => ChangeVisibility(VisibilityAction.LockPick));
        AddItem(
            () => _viewportVisibility?.Policy?.Isolated is null ? "Isolate selection" : "Exit isolation",
            () => _isolateViewport.IsEffectivelyEnabled,
            () => ToolTip.GetTip(_isolateViewport)?.ToString(),
            () => ChangeVisibility(_viewportVisibility?.Policy?.Isolated is null
                ? VisibilityAction.Isolate : VisibilityAction.ExitIsolation),
            EditorVisuals.Isolate);
        AddItem(
            () => "Restore all visibility",
            () => _restoreViewport.IsEffectivelyEnabled,
            () => null,
            () => { if (_visibilityUnknown) CheckViewportVisibility(); else ChangeVisibility(VisibilityAction.Restore); },
            EditorVisuals.Eye);
        menu.Items.Add(new Separator());
        AddItem(() => "Collapse all", () => _hierarchyRows.Count > 0, () => null, CollapseAllHierarchy, EditorVisuals.ChevronRight);
        AddItem(() => "Expand all", () => _hierarchyFold.CollapsedCount > 0, () => null, ExpandAllHierarchy, EditorVisuals.Branch);

        _refreshHierarchyRowMenu = () =>
        {
            UpdateHierarchyActions();
            UpdateSceneObjectMenu();
            foreach (Action refresh in refreshers) refresh();
        };
        menu.Opening += (_, _) => _refreshHierarchyRowMenu();
        menu.Opened += (_, _) => _hierarchyContextMenuOpen = true;
        menu.Closed += (_, _) => _hierarchyContextMenuOpen = false;
        _hierarchyRowMenu = menu;
    }

    private void EnsureHierarchyEmptyMenu()
    {
        if (_hierarchyEmptyMenu is not null) return;
        var menu = new MenuFlyout { Placement = PlacementMode.Pointer };
        var refreshers = new List<Action>();

        void AddPresetGroup(params SceneObjectPreset[] presets)
        {
            if (menu.Items.Count != 0) menu.Items.Add(new Separator());
            foreach (SceneObjectPreset preset in presets)
            {
                var item = new MenuItem { Header = SceneObjectPresets.Label(preset) };
                ToolTip.SetShowOnDisabled(item, true);
                item.Click += (_, _) =>
                {
                    CloseHierarchyContextMenu();
                    CreateSceneObject(preset);
                };
                menu.Items.Add(item);
                refreshers.Add(() =>
                {
                    bool enabled = _createItems.TryGetValue(preset, out var source) && source.IsEnabled;
                    item.IsEnabled = enabled;
                    ToolTip.SetTip(item, source is not null ? ToolTip.GetTip(source)?.ToString() : null);
                });
            }
        }

        AddPresetGroup(SceneObjectPreset.Empty, SceneObjectPreset.Camera);
        AddPresetGroup(SceneObjectPreset.DirectionalLight, SceneObjectPreset.PointLight);
        AddPresetGroup(SceneObjectPreset.Cube, SceneObjectPreset.Sphere, SceneObjectPreset.Plane);
        menu.Items.Add(new Separator());
        var restoreItem = new MenuItem { Header = "Restore all visibility" };
        ToolTip.SetShowOnDisabled(restoreItem, true);
        restoreItem.Click += (_, _) =>
        {
            CloseHierarchyContextMenu();
            if (_visibilityUnknown) CheckViewportVisibility();
            else ChangeVisibility(VisibilityAction.Restore);
        };
        menu.Items.Add(restoreItem);
        refreshers.Add(() => restoreItem.IsEnabled = _restoreViewport.IsEffectivelyEnabled);
        var collapseAllItem = new MenuItem { Header = "Collapse all" };
        collapseAllItem.Click += (_, _) => { CloseHierarchyContextMenu(); CollapseAllHierarchy(); };
        var expandAllItem = new MenuItem { Header = "Expand all" };
        expandAllItem.Click += (_, _) => { CloseHierarchyContextMenu(); ExpandAllHierarchy(); };
        menu.Items.Add(new Separator());
        menu.Items.Add(collapseAllItem);
        menu.Items.Add(expandAllItem);
        refreshers.Add(() => { collapseAllItem.IsEnabled = _hierarchyRows.Count > 0; expandAllItem.IsEnabled = _hierarchyFold.CollapsedCount > 0; });

        _refreshHierarchyEmptyMenu = () =>
        {
            UpdateHierarchyActions();
            UpdateSceneObjectMenu();
            foreach (Action refresh in refreshers) refresh();
        };
        menu.Opening += (_, _) => _refreshHierarchyEmptyMenu();
        menu.Opened += (_, _) => _hierarchyContextMenuOpen = true;
        menu.Closed += (_, _) => _hierarchyContextMenuOpen = false;
        _hierarchyEmptyMenu = menu;
    }

    private void ShowHierarchyContextMenu(Control anchor, HierarchyRow? row)
    {
        if (PlaytestActive || _leaveInProgress || _recoveryDecision ||
            _recoveryWindow is not null || _leaveDialog is not null ||
            _hierarchyDrag is not null || _assetDrag is not null)
            return;
        CloseWorkspaceMenus();
        if (row is not null)
        {
            EnsureHierarchyRowMenu();
            _refreshHierarchyRowMenu?.Invoke();
            _hierarchyRowMenu!.ShowAt(anchor, showAtPointer: true);
        }
        else
        {
            EnsureHierarchyEmptyMenu();
            _refreshHierarchyEmptyMenu?.Invoke();
            _hierarchyEmptyMenu!.ShowAt(anchor, showAtPointer: true);
        }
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
