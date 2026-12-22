using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;

namespace Atlantis.Editor.UiEditor;

// Left studio dock hosting 2-column color-coded widget palette, project components, and searchable rich hierarchy (Spec 0250 R4).
public sealed class UiHierarchyPalettePanel : Border
{
    private static readonly string[] PaletteTypes =
    {
        "Panel", "Stack", "Text", "Button", "Image", "ProgressBar", "ScrollView",
        "Toggle", "Slider", "Dropdown", "InputField", "List", "Grid",
        "Window", "Popup", "Modal", "Tooltip",
    };

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly TextBlock _catalogBadge = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _componentsSection = new() { Spacing = 4, Margin = new Thickness(0, 8, 0, 0) };
    private string? _selectedSlot;
    private readonly TextBox _searchBox = new()
    {
        PlaceholderText = "Filter node ID / type / slot...",
        FontSize = 11.5,
        MinHeight = 26,
        Height = 26,
        Padding = new Thickness(8, 3),
        Background = UiEditorTheme.InsetBg,
        BorderBrush = UiEditorTheme.Line,
        CornerRadius = new CornerRadius(6),
    };
    private readonly StackPanel _treeRows = new() { Spacing = 2, Margin = new Thickness(6, 5) };
    private readonly TextBlock _selCountBadge = new() { FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.CyanText, VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private IReadOnlyList<UiHierarchyItem> _allItems = Array.Empty<UiHierarchyItem>();
    private readonly List<string> _visibleIds = new();

    public UiHierarchyPalettePanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Background = UiEditorTheme.DockBg;
        BorderBrush = UiEditorTheme.Line;
        BorderThickness = new Thickness(0, 0, 1, 0);

        var root = new DockPanel();

        // Top palette + dynamic project components block.
        var topBlock = new StackPanel();
        topBlock.Children.Add(UiEditorTheme.CreatePaneHeader("WIDGETS & COMPONENTS", _catalogBadge));

        var paletteWrap = new Border
        {
            Padding = new Thickness(10, 8, 10, 10),
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var paletteStack = new StackPanel();
        var grid = new UniformGrid { Columns = 2 };
        foreach (string wType in PaletteTypes)
        {
            string captured = wType;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(UiEditorTheme.CreateDot(UiEditorTheme.WidgetAccent(captured)));
            row.Children.Add(new TextBlock { Text = captured, FontSize = 11.5, Foreground = UiEditorTheme.Ink, VerticalAlignment = VerticalAlignment.Center });
            var btn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 28,
                MinHeight = 28,
                Margin = new Thickness(2.5),
                Padding = new Thickness(8, 0),
                Background = UiEditorTheme.ToolbarBg,
                BorderBrush = UiEditorTheme.Line,
                CornerRadius = new CornerRadius(6),
            };
            btn.Click += (_, _) => _workspace.InsertWidget(ResolveInsertParentId(), captured);
            grid.Children.Add(btn);
        }
        paletteStack.Children.Add(grid);
        paletteStack.Children.Add(_componentsSection);
        paletteWrap.Child = paletteStack;
        topBlock.Children.Add(paletteWrap);

        // Hierarchy header with compact extract-component, reorder, and delete actions (Spec 0252 R4).
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        actions.Children.Add(_selCountBadge);
        actions.Children.Add(MakeMiniTool("+C", "Extract selected node to reusable component", ExtractSelectedToComponent));
        actions.Children.Add(MakeMiniTool("↑", "Move node up", () => MoveSelected(-1)));
        actions.Children.Add(MakeMiniTool("↓", "Move node down", () => MoveSelected(1)));
        actions.Children.Add(MakeMiniTool("✕", "Delete selected node", () =>
        {
            if (_workspace.SelectedNodeId is { } id && id != _workspace.Document?.Root.Id && !id.Contains('/'))
                _workspace.DeleteNode(id);
        }, danger: true));
        topBlock.Children.Add(UiEditorTheme.CreatePaneHeader("HIERARCHY", actions));

        var searchWrap = new Border
        {
            Padding = new Thickness(10, 7),
            BorderBrush = UiEditorTheme.LineSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = _searchBox,
        };
        _searchBox.TextChanged += (_, _) => RebuildTreeRows();
        topBlock.Children.Add(searchWrap);

        DockPanel.SetDock(topBlock, Dock.Top);
        root.Children.Add(topBlock);

        root.Children.Add(new ScrollViewer { Content = _treeRows });
        Child = root;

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
        bool hasCatalog = _workspace.ProjectCatalog is not null;
        _catalogBadge.Text = hasCatalog ? "ui_catalog ✓" : "standalone";
        _catalogBadge.Foreground = hasCatalog ? UiEditorTheme.SuccessText : UiEditorTheme.Dim;

        RebuildProjectComponents();
        _allItems = _workspace.GetHierarchy();
        RebuildTreeRows();
    }

    private void RebuildProjectComponents()
    {
        _componentsSection.Children.Clear();
        if (_workspace.ProjectCatalog is not { } cat || cat.Components.Components.Count == 0)
        {
            _componentsSection.IsVisible = false;
            return;
        }
        _componentsSection.IsVisible = true;

        var subHead = new DockPanel { Margin = new Thickness(2, 0, 2, 2) };
        string themeText = _workspace.Document?.Theme?.Specifier ?? "";
        if (!string.IsNullOrEmpty(themeText))
        {
            var tLbl = new TextBlock { Text = themeText, FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.Dim };
            DockPanel.SetDock(tLbl, Dock.Right);
            subHead.Children.Add(tLbl);
        }
        subHead.Children.Add(new TextBlock { Text = "PROJECT COMPONENTS", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.Dim });
        _componentsSection.Children.Add(subHead);

        // Slot selector when the target parent exposes named slots (e.g., RaceHUD.stats per Spec 0252 R4).
        IReadOnlyList<string> availSlots = _workspace.GetAvailableSlots(ResolveComponentParentId());
        if (availSlots.Count > 0)
        {
            if (_selectedSlot is null || !availSlots.Contains(_selectedSlot, StringComparer.Ordinal))
                _selectedSlot = availSlots[0];
            var slotRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            var lbl = new TextBlock { Text = "Target Slot:", FontSize = 10.5, Foreground = UiEditorTheme.Subtle, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0) };
            DockPanel.SetDock(lbl, Dock.Left);
            slotRow.Children.Add(lbl);
            var slotCombo = new ComboBox
            {
                ItemsSource = availSlots,
                SelectedItem = _selectedSlot,
                Height = 22,
                MinHeight = 22,
                FontSize = 10.5,
                FontFamily = UiEditorTheme.MonoFont,
                Background = UiEditorTheme.InsetBg,
                BorderBrush = UiEditorTheme.Line,
                Padding = new Thickness(6, 1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            slotCombo.SelectionChanged += (_, _) => { if (slotCombo.SelectedItem is string s) _selectedSlot = s; };
            slotRow.Children.Add(slotCombo);
            _componentsSection.Children.Add(slotRow);
        }
        else
        {
            _selectedSlot = null;
        }

        foreach (UiComponentDefinition comp in cat.Components.Components.Values.OrderBy(static c => c.Id, StringComparer.Ordinal))
        {
            string spec = $"{comp.Id}@{comp.Version}";
            var row = new DockPanel { LastChildFill = true };
            var ver = new Border
            {
                Background = UiEditorTheme.InsetBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Child = new TextBlock { Text = "@" + comp.Version, FontSize = 10, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.ComponentAccent },
            };
            DockPanel.SetDock(ver, Dock.Right);
            row.Children.Add(ver);
            row.Children.Add(new TextBlock { Text = "+ " + comp.Id, FontSize = 11.5, Foreground = UiEditorTheme.ComponentText, VerticalAlignment = VerticalAlignment.Center });

            var btn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 26,
                MinHeight = 26,
                Padding = new Thickness(8, 0),
                Background = UiEditorTheme.ComponentSoft,
                BorderBrush = UiEditorTheme.ComponentBorder,
                CornerRadius = new CornerRadius(6),
            };
            btn.Click += async (_, _) => await InsertComponentWithBindingPickerAsync(spec);
            _componentsSection.Children.Add(btn);
        }
    }

    private void RebuildTreeRows()
    {
        _treeRows.Children.Clear();
        _visibleIds.Clear();
        string filter = (_searchBox.Text ?? "").Trim();
        var selectedSet = new HashSet<string>(_workspace.SelectedNodeIds, StringComparer.Ordinal);
        _selCountBadge.IsVisible = selectedSet.Count > 1;
        if (selectedSet.Count > 1) _selCountBadge.Text = $"{selectedSet.Count} sel";

        foreach (UiHierarchyItem item in _allItems)
        {
            if (filter.Length > 0 &&
                !item.NodeId.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !item.TypeOrComponent.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !(item.SlotName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                continue;

            _visibleIds.Add(item.NodeId);
            bool isPrimary = string.Equals(item.NodeId, _workspace.SelectedNodeId, StringComparison.Ordinal);
            bool isSelected = isPrimary || selectedSet.Contains(item.NodeId);
            var rowDock = new DockPanel { LastChildFill = true };

            // Right badges: lock/diag + muted mono type.
            var rightBadges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            if (item.HasDiagnostics)
                rightBadges.Children.Add(UiEditorTheme.CreatePill("!", UiEditorTheme.ErrorSoft, UiEditorTheme.ErrorBorder, UiEditorTheme.ErrorText, 9.5));
            if (item.IsLocked)
                rightBadges.Children.Add(UiEditorTheme.CreatePill("L", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, 9.5));
            if (item.IsHidden)
                rightBadges.Children.Add(UiEditorTheme.CreatePill("H", UiEditorTheme.RaisedBg, UiEditorTheme.LineStrong, UiEditorTheme.Subtle, 9.5));
            rightBadges.Children.Add(new TextBlock
            {
                Text = item.TypeOrComponent,
                FontSize = 10,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = isSelected ? UiEditorTheme.AccentLight : UiEditorTheme.Dim,
                MaxWidth = 88,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            DockPanel.SetDock(rightBadges, Dock.Right);
            rowDock.Children.Add(rightBadges);

            // Left indented dot + optional [slot] + ellipsis-trimmed node ID (DockPanel prevents right-badge overlap).
            var leftContent = new DockPanel
            {
                LastChildFill = true,
                Margin = new Thickness(item.Depth * 14, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Border dot = UiEditorTheme.CreateDot(UiEditorTheme.WidgetAccent(item.TypeOrComponent));
            dot.Margin = new Thickness(0, 0, 6, 0);
            DockPanel.SetDock(dot, Dock.Left);
            leftContent.Children.Add(dot);
            if (!string.IsNullOrEmpty(item.SlotName))
            {
                Border slotPill = item.IsComponentPart
                    ? UiEditorTheme.CreatePill("part", UiEditorTheme.ComponentSoft, UiEditorTheme.ComponentBorder, UiEditorTheme.ComponentText, 9.5)
                    : UiEditorTheme.CreatePill($"[{item.SlotName}]", UiEditorTheme.CyanSoft, UiEditorTheme.CyanBorder, UiEditorTheme.CyanText, 9.5);
                slotPill.Margin = new Thickness(0, 0, 5, 0);
                DockPanel.SetDock(slotPill, Dock.Left);
                leftContent.Children.Add(slotPill);
            }
            string displayName = item.IsComponentPart && item.NodeId.Contains('/')
                ? item.NodeId.Substring(item.NodeId.IndexOf('/') + 1)
                : item.NodeId;
            leftContent.Children.Add(new TextBlock
            {
                Text = displayName,
                FontSize = 12,
                FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = isSelected ? Brushes.White : (item.IsComponentPart ? UiEditorTheme.Muted : UiEditorTheme.Ink),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            rowDock.Children.Add(leftContent);

            string capturedId = item.NodeId;
            var btn = new Button
            {
                Content = rowDock,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 27,
                MinHeight = 27,
                Padding = new Thickness(7, 0),
                Background = isPrimary ? UiEditorTheme.AccentSoft : (isSelected ? UiEditorTheme.CyanSoft : Brushes.Transparent),
                BorderBrush = isPrimary ? UiEditorTheme.AccentBorder : (isSelected ? UiEditorTheme.CyanBorder : Brushes.Transparent),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Tag = capturedId,
            };
            btn.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                if (!e.GetCurrentPoint(btn).Properties.IsLeftButtonPressed) return;
                HandleRowSelect(capturedId, e.KeyModifiers);
                e.Handled = true;
            }, RoutingStrategies.Tunnel);
            btn.Click += (_, _) => HandleRowSelect(capturedId, KeyModifiers.None);
            _treeRows.Children.Add(btn);
        }
    }

    // Dispatches plain, Ctrl (toggle), or Shift (visible range) hierarchy selection (Spec 0275 R1).
    internal void HandleRowSelect(string nodeId, KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Control))
            _workspace.ToggleSelectNode(nodeId);
        else if (modifiers.HasFlag(KeyModifiers.Shift))
            _workspace.SelectNodeRange(_visibleIds, nodeId);
        else
            _workspace.SelectNode(nodeId);
    }

    private static Button MakeMiniTool(string glyph, string tip, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            Content = glyph,
            Width = 22,
            Height = 22,
            MinHeight = 22,
            Padding = new Thickness(0),
            FontSize = 11,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            Foreground = danger ? UiEditorTheme.ErrorText : UiEditorTheme.Subtle,
            CornerRadius = new CornerRadius(4),
        };
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private string ResolveInsertParentId()
    {
        if (_workspace.Document is null) return "root";
        if (_workspace.SelectedNodeId is { } id && _workspace.Document.Root.FindNode(id) is { } sel &&
            sel.Type is not null && _workspace.Session.Catalog.TryGetWidget(sel.Type, out var schema) && schema is { AllowsChildren: true })
            return id;
        return _workspace.Document.Root.Id;
    }

    private string ResolveComponentParentId()
    {
        if (_workspace.Document is null) return "root";
        if (_workspace.SelectedNodeId is { } id)
        {
            string baseId = id.Contains('/') ? id.Substring(0, id.IndexOf('/')) : id;
            if (_workspace.Document.Root.FindNode(baseId) is { } sel &&
                (sel.IsComponentInstance || (sel.Type is not null && _workspace.Session.Catalog.TryGetWidget(sel.Type, out var schema) && schema is { AllowsChildren: true })))
                return baseId;
        }
        return _workspace.Document.Root.Id;
    }

    // Prompts for explicit required bindings when multiple compatible ports exist; Cancel leaves document unchanged (Spec 0254 R3).
    private async Task InsertComponentWithBindingPickerAsync(string componentSpecifier)
    {
        string parentId = ResolveComponentParentId();
        IReadOnlyList<UiRequiredBindingCandidate> candidates = _workspace.GetRequiredBindingCandidates(componentSpecifier);
        bool needsPicker = candidates.Any(static c => string.IsNullOrEmpty(c.UniqueDefaultPort));
        if (!needsPicker)
        {
            _workspace.InsertComponent(parentId, componentSpecifier, slot: _selectedSlot);
            return;
        }

        Window? owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
        {
            _workspace.InsertComponent(parentId, componentSpecifier, slot: _selectedSlot);
            return;
        }

        var dlg = new Window
        {
            Title = $"Bind Required Ports — {componentSpecifier}",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = UiEditorTheme.CardBg,
            Foreground = UiEditorTheme.Ink,
            FontFamily = UiEditorTheme.UiFont,
        };

        var root = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            Text = $"Select data sources for required bindings on '{componentSpecifier}':",
            FontSize = 12,
            Foreground = UiEditorTheme.Ink,
            TextWrapping = TextWrapping.Wrap,
        });

        var pickers = new List<(string Port, Func<string?> ReadChoice)>();
        Button? insertBtn = null;
        void UpdateInsertEnabled()
        {
            if (insertBtn is null) return;
            insertBtn.IsEnabled = pickers.All(static p => !string.IsNullOrEmpty(p.ReadChoice()));
        }

        foreach (UiRequiredBindingCandidate cand in candidates)
        {
            root.Children.Add(new TextBlock
            {
                Text = $"{cand.BindingPort} ({cand.Semantic})",
                FontSize = 11.5,
                FontFamily = UiEditorTheme.MonoFont,
                FontWeight = FontWeight.SemiBold,
                Foreground = UiEditorTheme.AccentLight,
            });
            if (cand.CompatiblePorts.Count > 0)
            {
                var items = cand.CompatiblePorts
                    .Select(static p =>
                    {
                        string meta = p.SampleValue is not null ? $"{p.Kind} · {p.SampleValue}" : p.Kind.ToString();
                        return !string.IsNullOrWhiteSpace(p.Description) ? $"{p.Name} ({meta} — {p.Description})" : $"{p.Name} ({meta})";
                    })
                    .ToList();
                // Leave ambiguous multi-candidate ports unselected until user picks explicitly (Spec 0269 R4).
                int initialIdx = cand.UniqueDefaultPort is not null
                    ? cand.CompatiblePorts.ToList().FindIndex(p => string.Equals(p.Name, cand.UniqueDefaultPort, StringComparison.Ordinal))
                    : -1;
                var combo = new ComboBox
                {
                    ItemsSource = items,
                    SelectedIndex = initialIdx,
                    PlaceholderText = "Select compatible data port...",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    FontSize = 11.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.LineStrong,
                };
                var portsRef = cand.CompatiblePorts;
                pickers.Add((cand.BindingPort, () => combo.SelectedIndex >= 0 && combo.SelectedIndex < portsRef.Count ? portsRef[combo.SelectedIndex].Name : null));
                combo.SelectionChanged += (_, _) => UpdateInsertEnabled();
                root.Children.Add(combo);
            }
            else
            {
                var manual = new TextBox
                {
                    PlaceholderText = "Enter compatible data port name",
                    FontSize = 11.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = UiEditorTheme.LineStrong,
                };
                pickers.Add((cand.BindingPort, () => string.IsNullOrWhiteSpace(manual.Text) ? null : manual.Text.Trim()));
                manual.TextChanged += (_, _) => UpdateInsertEnabled();
                root.Children.Add(manual);
            }
        }

        Dictionary<string, string>? chosen = null;
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        var cancelBtn = new Button { Content = "Cancel", Height = 28, MinHeight = 28, Padding = new Thickness(12, 0), Background = UiEditorTheme.RaisedBg, BorderBrush = UiEditorTheme.LineStrong, CornerRadius = new CornerRadius(6) };
        cancelBtn.Click += (_, _) => dlg.Close();
        insertBtn = new Button { Content = "Insert", Height = 28, MinHeight = 28, Padding = new Thickness(12, 0), Background = UiEditorTheme.Primary, BorderBrush = UiEditorTheme.PrimaryBorder, Foreground = Brushes.White, CornerRadius = new CornerRadius(6) };
        UpdateInsertEnabled();
        insertBtn.Click += (_, _) =>
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (port, read) in pickers)
            {
                string? src = read();
                if (string.IsNullOrEmpty(src)) return;
                map[port] = src;
            }
            chosen = map;
            dlg.Close();
        };
        btnRow.Children.Add(cancelBtn);
        btnRow.Children.Add(insertBtn);
        root.Children.Add(btnRow);
        dlg.Content = root;

        await dlg.ShowDialog(owner);
        if (chosen is not null)
            _workspace.InsertComponent(parentId, componentSpecifier, slot: _selectedSlot, bindings: chosen);
    }

    private void ExtractSelectedToComponent()
    {
        if (_workspace.SelectedNodeId is not { } selId || selId.Contains('/')) return;
        string compId = _workspace.SuggestUniqueComponentId(selId);
        _workspace.ExtractSelectionToComponent(selId, compId, "1.0.0", replaceWithInstance: true, out _, out _);
    }

    private void MoveSelected(int delta)
    {
        if (_workspace.SelectedNodeId is not { } selId || selId.Contains('/')) return;
        UiHierarchyItem? it = _allItems.FirstOrDefault(x => string.Equals(x.NodeId, selId, StringComparison.Ordinal));
        if (it is null || it.IsComponentPart) return;
        int target = Math.Clamp(it.ChildIndex + delta, 0, Math.Max(0, it.SiblingCount - 1));
        if (target != it.ChildIndex) _workspace.ReorderNode(it.NodeId, target);
    }
}
