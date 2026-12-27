using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Editor.Model;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Atlantis.Editor;

// Ctrl+K Quick Command Palette modal + transient status feedback for Scene Editor (Spec 0337 R4).
public sealed partial class MainWindow
{
    private Border? _commandPaletteModal;
    private readonly TextBox _commandPaletteSearch = new() { PlaceholderText = "Type a command, object, or tool… (Ctrl+K)" };
    private readonly ListBox _commandPaletteList = new() { MaxHeight = 320 };
    private readonly TextBlock _statusEditToast = EditorVisuals.Ellipsis("");
    private IReadOnlyList<CommandPaletteItem> _paletteAll = Array.Empty<CommandPaletteItem>();
    private bool _commandPaletteOpen;

    private Control BuildCommandPaletteOverlay()
    {
        _commandPaletteSearch.Classes.Add("workspace-search-inner");
        AutomationProperties.SetName(_commandPaletteSearch, "Command palette search");
        AutomationProperties.SetName(_commandPaletteList, "Command palette results");
        _commandPaletteList.Background = EditorVisuals.Pane;
        _commandPaletteList.BorderThickness = new Thickness(0);
        _commandPaletteList.ItemTemplate = new FuncDataTemplate<CommandPaletteItem>((item, _) =>
        {
            if (item is null) return new TextBlock();
            var title = new TextBlock
            {
                Text = item.Title, FontSize = 12.5,
                Foreground = item.Enabled ? EditorVisuals.Ink : EditorVisuals.Subtle,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var cat = new TextBlock
            {
                Text = item.Category, FontSize = 10.5, Foreground = EditorVisuals.Subtle,
                Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            };
            Control right = string.IsNullOrEmpty(item.Shortcut)
                ? new Border()
                : new Border
                {
                    Background = EditorVisuals.Inset,
                    BorderBrush = EditorVisuals.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(5, 1),
                    Child = new TextBlock
                    {
                        Text = item.Shortcut, FontFamily = EditorVisuals.MonoFont,
                        FontSize = 10.5, Foreground = EditorVisuals.Muted,
                    },
                };
            return EditorVisuals.Columns("*,Auto,Auto", title, cat, right);
        });

        _commandPaletteSearch.TextChanged += (_, _) => FilterCommandPalette();
        _commandPaletteSearch.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { CloseCommandPalette(); e.Handled = true; }
            else if (e.Key == Key.Down && _commandPaletteList.ItemCount > 0)
            {
                int next = Math.Min(_commandPaletteList.ItemCount - 1, _commandPaletteList.SelectedIndex + 1);
                _commandPaletteList.SelectedIndex = next;
                _commandPaletteList.ScrollIntoView(_commandPaletteList.SelectedItem!);
                e.Handled = true;
            }
            else if (e.Key == Key.Up && _commandPaletteList.ItemCount > 0)
            {
                int prev = Math.Max(0, _commandPaletteList.SelectedIndex - 1);
                _commandPaletteList.SelectedIndex = prev;
                _commandPaletteList.ScrollIntoView(_commandPaletteList.SelectedItem!);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                RunSelectedPaletteCommand();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        _commandPaletteList.DoubleTapped += (_, _) => RunSelectedPaletteCommand();

        var searchWrap = new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = EditorVisuals.Columns("Auto,*",
                EditorVisuals.WorkspaceIcon(EditorVisuals.Search, EditorVisuals.Accent, 15),
                _commandPaletteSearch),
        };
        var hint = new Border
        {
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 5),
            Child = EditorVisuals.Secondary("↑↓ Navigate  ·  Enter Run  ·  Esc Close"),
        };
        var card = new Border
        {
            Width = 480,
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 72, 0, 0),
            Child = EditorVisuals.Stack(0, searchWrap, _commandPaletteList, hint),
        };

        _commandPaletteModal = new Border
        {
            Background = new SolidColorBrush(Color.FromUInt32(0x7A000000)),
            Opacity = 0,
            IsHitTestVisible = false,
            ZIndex = 60,
            Child = card,
        };
        _commandPaletteModal.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _commandPaletteModal)) CloseCommandPalette();
        };
        return _commandPaletteModal;
    }

    internal void OpenCommandPalette()
    {
        if (_commandPaletteModal is null || PlaytestActive || _leaveInProgress || _recoveryDecision) return;
        CloseWorkspaceMenus();
        _paletteAll = BuildPaletteCommands();
        _commandPaletteOpen = true;
        _commandPaletteSearch.Text = "";
        FilterCommandPalette();
        _commandPaletteModal.Opacity = 1;
        _commandPaletteModal.IsHitTestVisible = true;
        Dispatcher.UIThread.Post(() => { _commandPaletteSearch.Focus(); _commandPaletteSearch.SelectAll(); }, DispatcherPriority.Loaded);
    }

    internal void CloseCommandPalette()
    {
        if (_commandPaletteModal is null || !_commandPaletteOpen) return;
        _commandPaletteOpen = false;
        _commandPaletteModal.Opacity = 0;
        _commandPaletteModal.IsHitTestVisible = false;
    }

    private void FilterCommandPalette()
    {
        var matches = EditorCommandPalette.Filter(_paletteAll, _commandPaletteSearch.Text);
        _commandPaletteList.ItemsSource = matches;
        _commandPaletteList.SelectedIndex = matches.Count > 0 ? 0 : -1;
    }

    private void RunSelectedPaletteCommand()
    {
        if (_commandPaletteList.SelectedItem is not CommandPaletteItem item || !item.Enabled) return;
        CloseCommandPalette();
        item.Execute();
    }

    private IReadOnlyList<CommandPaletteItem> BuildPaletteCommands()
    {
        bool connected = _worker is not null && !_referenceSessionFailed;
        var list = new List<CommandPaletteItem>
        {
            new("mat.studio", "Open Material Studio", "Material", null, true, () => OpenMaterialStudioWindow(createNew: false), "shader texture pbr alpha"),
            new("mat.new", "New Material", "Material", null, ResolveMaterialWorkspaceRoot() is not null, () => OpenMaterialStudioWindow(createNew: true), "create pbr material"),
            new("mat.import", "Import Texture Image…", "Material", null, ResolveMaterialWorkspaceRoot() is not null, () => _ = QuickImportTextureToProjectAsync(), "png jpg dds image"),
            new("scene.env", "Scene Environment & Sky…", "Scene", null, connected, ShowSceneEnvironment, "ibl sky hdri lighting"),
            new("scene.render", "Rendering & Post Processing", "Scene", null, connected, OpenRenderingAndPostProcessing, "ssao ssgi taa bloom fog dof"),
            new("scene.stats", "Scene Statistics", "Scene", null, true, OpenSceneStatistics, "triangles memory"),
            new("edit.save", "Save Scene", "File", "Ctrl+S", _save.IsEffectivelyEnabled, SaveWorkspaceDocument),
            new("edit.undo", "Undo", "Edit", "Ctrl+Z", _undo.IsEffectivelyEnabled, ExecuteWorkspaceUndo),
            new("edit.redo", "Redo", "Edit", "Ctrl+Y", _redo.IsEffectivelyEnabled, ExecuteWorkspaceRedo),
            new("edit.dup", "Duplicate Selection", "Edit", "Ctrl+D", _duplicate.IsEffectivelyEnabled, DuplicateSelectedSubtree),
            new("edit.del", "Delete Selection", "Edit", "Del", _destroy.IsEffectivelyEnabled && SelectedDestroyRows() is not null, () => DestroySelectedSubtrees()),
            new("edit.drop", "Drop Selection to Surface", "Edit", "End", SelectedDropRows() is not null, () => DropSelectedToSurface()),
            new("view.focus", "Focus Selection", "View", "F", _focusSelection.IsEffectivelyEnabled, () => NavigateViewport(_selection.Nodes)),
            new("view.cam", "Reset to Scene Camera", "View", null, _resetCamera.IsEffectivelyEnabled, ResetToSceneCamera),
            new("view.guides", "Toggle Viewport Guides", "View", null, _viewportGuides.IsEffectivelyEnabled, () => _viewportGuides.IsChecked = _viewportGuides.IsChecked != true),
            new("hier.collapse", "Collapse All Hierarchy", "Hierarchy", null, _hierarchyRows.Count > 0, CollapseAllHierarchy),
            new("hier.expand", "Expand All Hierarchy", "Hierarchy", null, _hierarchyFold.CollapsedCount > 0, ExpandAllHierarchy),
            new("panel.inspector", "Show Inspector Tab", "Window", null, true, () => _assetTabs.SelectedIndex = 0),
            new("panel.assets", "Show Assets Tab", "Window", null, true, () => _assetTabs.SelectedIndex = 1),
            new("studio.ui", "Open UI Editor", "Studio", null, true, OpenUiEditorWindow),
            new("studio.anim", "Open Animation Editor", "Studio", null, true, OpenAnimationEditorWindow),
            new("studio.vfx", "Open VFX Editor", "Studio", null, true, OpenVfxEditorWindow),
        };

        foreach (SceneObjectPreset preset in new[]
        {
            SceneObjectPreset.Empty, SceneObjectPreset.Camera, SceneObjectPreset.DirectionalLight,
            SceneObjectPreset.PointLight, SceneObjectPreset.Cube, SceneObjectPreset.Sphere, SceneObjectPreset.Plane,
        })
        {
            SceneObjectPreset p = preset;
            bool en = _createItems.TryGetValue(p, out var mi) && mi.IsEnabled;
            list.Add(new("create." + p, "Create " + SceneObjectPresets.Label(p), "Create", null, en, () => CreateSceneObject(p)));
        }
        return list;
    }
}
