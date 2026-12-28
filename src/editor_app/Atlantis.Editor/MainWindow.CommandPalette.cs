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
using Avalonia.VisualTree;

namespace Atlantis.Editor;

// Ctrl+K Quick Command Palette (owned top-level Window to float above Win32 Vulkan HWND) + status toast (Spec 0337 R4).
public sealed partial class MainWindow
{
    private const double CommandPaletteWidth = 500;
    private const double CommandPaletteTopOffset = 72;

    private Window? _commandPaletteWindow;
    private readonly TextBlock _statusEditToast = EditorVisuals.Ellipsis("");
    private bool _commandPaletteOpen;
    private bool _commandPaletteOpening;

    internal void OpenCommandPalette()
    {
        if (PlaytestActive || _leaveInProgress || _recoveryDecision) return;
        if (_commandPaletteOpen)
        {
            CloseCommandPalette();
            return;
        }
        RetireMenuNavigation();

        IReadOnlyList<CommandPaletteItem> all = BuildPaletteCommands();
        var search = new TextBox { PlaceholderText = "Type a command, object, or tool… (Ctrl+K)" };
        search.Classes.Add("workspace-search-inner");
        AutomationProperties.SetName(search, "Command palette search");

        var list = new ListBox
        {
            MaxHeight = 320,
            Background = EditorVisuals.Pane,
            BorderThickness = new Thickness(0),
            ItemTemplate = BuildCommandPaletteItemTemplate(),
        };
        AutomationProperties.SetName(list, "Command palette results");

        void Filter()
        {
            var matches = EditorCommandPalette.Filter(all, search.Text);
            list.ItemsSource = matches;
            list.SelectedIndex = matches.Count > 0 ? 0 : -1;
        }

        void RunSelected()
        {
            if (list.SelectedItem is not CommandPaletteItem item || !item.Enabled) return;
            CloseCommandPalette();
            item.Execute();
        }

        search.TextChanged += (_, _) => Filter();
        list.DoubleTapped += (_, _) => RunSelected();
        list.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>() is { DataContext: CommandPaletteItem { Enabled: true } item })
            {
                list.SelectedItem = item;
                RunSelected();
            }
        };

        var searchWrap = new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = EditorVisuals.Columns("Auto,*",
                EditorVisuals.WorkspaceIcon(EditorVisuals.Search, EditorVisuals.Accent, 15),
                search),
        };
        var hint = new Border
        {
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 5),
            Child = EditorVisuals.Secondary("↑↓ Navigate  ·  Enter / Click Run  ·  Esc Close"),
        };
        var card = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = EditorVisuals.Stack(0, searchWrap, list, hint),
        };

        // Owned borderless Window renders in its own HWND above the embedded Vulkan child HWND.
        var win = new Window
        {
            Title = "Quick Command Palette",
            Width = CommandPaletteWidth,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowDecorations = WindowDecorations.None,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = EditorVisuals.Pane,
            Content = card,
        };
        AutomationProperties.SetName(win, "Quick Command Palette");

        win.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape || (e.Key == Key.K && e.KeyModifiers.HasFlag(KeyModifiers.Control)))
            {
                CloseCommandPalette();
                e.Handled = true;
            }
            else if (e.Key == Key.Down && list.ItemCount > 0)
            {
                int next = Math.Min(list.ItemCount - 1, list.SelectedIndex + 1);
                list.SelectedIndex = next;
                list.ScrollIntoView(list.SelectedItem!);
                e.Handled = true;
            }
            else if (e.Key == Key.Up && list.ItemCount > 0)
            {
                int prev = Math.Max(0, list.SelectedIndex - 1);
                list.SelectedIndex = prev;
                list.ScrollIntoView(list.SelectedItem!);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                RunSelected();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        bool dismissArmed = false;
        win.Opened += (_, _) => Dispatcher.UIThread.Post(() => dismissArmed = true, DispatcherPriority.Input);
        win.Deactivated += (_, _) => { if (dismissArmed) CloseCommandPalette(); };
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_commandPaletteWindow, win))
            {
                _commandPaletteWindow = null;
                _commandPaletteOpen = false;
            }
        };

        Filter();
        double x = Math.Max(16, (Bounds.Width - CommandPaletteWidth) * 0.5);
        PixelPoint targetPos = this.PointToScreen(new Point(x, CommandPaletteTopOffset));
        win.Position = targetPos;

        _commandPaletteWindow = win;
        _commandPaletteOpen = true;
        _commandPaletteOpening = true;
        try
        {
            win.Show(this);
            win.Position = targetPos;
            win.Activate();
        }
        finally
        {
            _commandPaletteOpening = false;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_commandPaletteWindow, win)) return;
            search.Focus();
            search.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    internal void CloseCommandPalette()
    {
        if (_commandPaletteWindow is not { } win) return;
        _commandPaletteWindow = null;
        _commandPaletteOpen = false;
        win.Close();
    }

    // MainWindow.Deactivated fires when the palette window itself activates; avoid self-closing during handoff.
    private void CloseCommandPaletteIfInactive()
    {
        if (_commandPaletteOpening || _commandPaletteWindow is not { } win || win.IsActive) return;
        CloseCommandPalette();
    }

    private static IDataTemplate BuildCommandPaletteItemTemplate() => new FuncDataTemplate<CommandPaletteItem>((item, _) =>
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
            new("studio.experiment_review", "Open Experiment Review", "Studio", null, true, OpenExperimentReviewWindow, "candidate protection rollback web"),
        };

        foreach (SceneObjectPreset preset in new[]
        {
            SceneObjectPreset.Empty, SceneObjectPreset.Camera, SceneObjectPreset.DirectionalLight,
            SceneObjectPreset.PointLight, SceneObjectPreset.AreaLight, SceneObjectPreset.EmissiveCard,
            SceneObjectPreset.Cube, SceneObjectPreset.Sphere, SceneObjectPreset.Plane,
        })
        {
            SceneObjectPreset p = preset;
            bool en = _createItems.TryGetValue(p, out var mi) && mi.IsEnabled;
            list.Add(new("create." + p, "Create " + SceneObjectPresets.Label(p), "Create", null, en, () => CreateSceneObject(p)));
        }
        return list;
    }
}
