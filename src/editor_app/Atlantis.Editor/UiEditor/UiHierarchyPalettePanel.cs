using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;

namespace Atlantis.Editor.UiEditor;

// Left dock pane hosting base widget palette buttons and the interactive node hierarchy tree.
public sealed class UiHierarchyPalettePanel : DockPanel
{
    private static readonly string[] PaletteTypes = { "Panel", "Stack", "Text", "Button", "Image", "ProgressBar", "ScrollView" };

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly ListBox _hierarchyList = new() { Margin = new Thickness(4) };
    private IReadOnlyList<UiHierarchyItem> _items = Array.Empty<UiHierarchyItem>();
    private bool _syncing;

    public UiHierarchyPalettePanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Width = 240;

        var paletteWrap = new WrapPanel { Margin = new Thickness(4) };
        foreach (string wType in PaletteTypes)
        {
            string captured = wType;
            var btn = new Button { Content = "+ " + captured, Margin = new Thickness(2), Padding = new Thickness(6, 2), FontSize = 11 };
            btn.Click += (_, _) =>
            {
                string parentId = ResolveInsertParentId();
                _workspace.InsertWidget(parentId, captured);
            };
            paletteWrap.Children.Add(btn);
        }

        var paletteHeader = new TextBlock { Text = "Widget Palette", FontWeight = FontWeight.SemiBold, Margin = new Thickness(6, 6, 6, 2) };
        var hierarchyHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(6, 6, 6, 2) };
        var upBtn = new Button { Content = "Up", Padding = new Thickness(6, 1), FontSize = 11 };
        var downBtn = new Button { Content = "Down", Padding = new Thickness(6, 1), FontSize = 11 };
        var delBtn = new Button { Content = "Del", Padding = new Thickness(6, 1), FontSize = 11 };
        upBtn.Click += (_, _) => MoveSelected(-1);
        downBtn.Click += (_, _) => MoveSelected(1);
        delBtn.Click += (_, _) => { if (_workspace.SelectedNodeId is { } id && id != _workspace.Document?.Root.Id) _workspace.DeleteNode(id); };
        hierarchyHeader.Children.Add(new TextBlock { Text = "Hierarchy", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        hierarchyHeader.Children.Add(upBtn);
        hierarchyHeader.Children.Add(downBtn);
        hierarchyHeader.Children.Add(delBtn);

        var top = new StackPanel();
        top.Children.Add(paletteHeader);
        top.Children.Add(paletteWrap);
        top.Children.Add(new Separator());
        top.Children.Add(hierarchyHeader);
        SetDock(top, Dock.Top);
        Children.Add(top);

        _hierarchyList.SelectionChanged += (_, _) =>
        {
            if (_syncing || _hierarchyList.SelectedIndex < 0 || _hierarchyList.SelectedIndex >= _items.Count) return;
            _workspace.SelectNode(_items[_hierarchyList.SelectedIndex].NodeId);
        };
        Children.Add(_hierarchyList);

        _workspace.StateChanged += OnWorkspaceStateChanged;
        Refresh();
    }

    private void OnWorkspaceStateChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Refresh();
        else Dispatcher.UIThread.Post(Refresh);
    }

    public void Refresh()
    {
        _syncing = true;
        _items = _workspace.GetHierarchy();
        var display = new List<string>(_items.Count);
        int selectedIdx = -1;
        for (int i = 0; i < _items.Count; ++i)
        {
            UiHierarchyItem it = _items[i];
            string indent = new(' ', it.Depth * 2);
            string badges = (it.IsLocked ? " [L]" : "") + (it.IsHidden ? " [H]" : "") + (it.HasDiagnostics ? " [!]" : "");
            display.Add($"{indent}{it.Label}{badges}");
            if (string.Equals(it.NodeId, _workspace.SelectedNodeId, StringComparison.Ordinal)) selectedIdx = i;
        }
        _hierarchyList.ItemsSource = display;
        _hierarchyList.SelectedIndex = selectedIdx;
        _syncing = false;
    }

    private string ResolveInsertParentId()
    {
        if (_workspace.Document is null) return "root";
        if (_workspace.SelectedNodeId is { } id && _workspace.Document.Root.FindNode(id) is { } sel &&
            sel.Type is not null && _workspace.Session.Catalog.TryGetWidget(sel.Type, out var schema) && schema is { AllowsChildren: true })
            return id;
        return _workspace.Document.Root.Id;
    }

    private void MoveSelected(int delta)
    {
        int idx = _hierarchyList.SelectedIndex;
        if (idx < 0 || idx >= _items.Count) return;
        UiHierarchyItem it = _items[idx];
        int target = Math.Clamp(it.ChildIndex + delta, 0, Math.Max(0, it.SiblingCount - 1));
        if (target != it.ChildIndex) _workspace.ReorderNode(it.NodeId, target);
    }
}
