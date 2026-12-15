using Avalonia.Controls;

namespace Atlantis.Editor.Panes;

/// <summary>
/// Spec 0199 R2 / ADR 0240 D2: reusable Avalonia UserControl hosting the
/// Hierarchy pane (header, structural actions, filter bar, root drop zone,
/// reparent status, scene files drawer, and entity list).
/// </summary>
internal sealed class HierarchyPaneControl : UserControl
{
    public HierarchyPaneControl(
        Control header,
        Control headerCount,
        Control structuralDrawer,
        Control filterBar,
        Control rootDropZone,
        Control reparentState,
        Control sceneFooter,
        Control entityTreeHost)
    {
        var dock = new DockPanel { Background = EditorVisuals.Pane };
        dock.SizeChanged += (_, e) => headerCount.IsVisible = e.NewSize.Width >= 220;

        AddDocked(dock, header, Dock.Top);
        AddDocked(dock, structuralDrawer, Dock.Top);
        AddDocked(dock, filterBar, Dock.Top);
        AddDocked(dock, rootDropZone, Dock.Top);
        AddDocked(dock, reparentState, Dock.Top);
        AddDocked(dock, sceneFooter, Dock.Bottom);
        dock.Children.Add(entityTreeHost);
        Content = dock;
    }

    private static void AddDocked(DockPanel parent, Control child, Dock side)
    {
        DockPanel.SetDock(child, side);
        parent.Children.Add(child);
    }
}
