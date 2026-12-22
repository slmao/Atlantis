using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Components;

namespace Atlantis.Editor.UiEditor;

// Right studio dock hosting grouped schema-driven cards: Hero+Locks, 3x3 Anchor Layout, Appearance/Swatches, and Bindings/Events (Spec 0250 R5).
public sealed class UiInspectorPanel : Border
{
    private static readonly string[] AnchorGridNames =
    {
        "topLeft", "topCenter", "topRight",
        "centerLeft", "center", "centerRight",
        "bottomLeft", "bottomCenter", "bottomRight",
    };

    private static readonly HashSet<string> LayoutProps = new(StringComparer.Ordinal)
    {
        "anchor", "inset", "size", "widthMode", "heightMode", "minSize", "maxSize", "margin", "grow",
        "direction", "gap", "columnGap", "rowGap", "columns", "autoColumns", "minCellWidth", "maxColumns",
        "cellSize", "itemHeight", "padding", "alignItems", "justifyContent", "align", "justify",
        "clipContent", "visible", "open", "opacity", "zIndex", "layer", "placement", "anchorTarget", "offset",
        "headerHeight", "closable", "focusScope", "trapFocus", "blockBehind", "dismissOnBackdrop", "dismissOnOutsideClick", "dismissOnEscape",
    };

    private static readonly HashSet<string> AppearanceProps = new(StringComparer.Ordinal)
    {
        "text", "label", "title", "labelKey", "textKey", "titleKey", "placeholder", "placeholderKey", "fontSize", "font", "wrap", "textAlign",
        "color", "textColor", "titleColor", "headerColor", "backdropColor", "placeholderColor", "caretColor", "backgroundColor", "popupBackgroundColor",
        "borderColor", "borderWidth", "cornerRadius", "onColor", "offColor", "knobColor", "thumbColor",
        "fillColor", "trackColor", "checked", "value", "min", "max", "step", "options", "selectedIndex",
        "maxLength", "readOnly", "disabled", "itemTemplate", "dataSource", "selectedKey", "source", "sliceMargins",
    };

    private static readonly HashSet<string> InteractionProps = new(StringComparer.Ordinal)
    {
        "interactable", "focusable", "draggable", "dragPayloadType", "dropAcceptTypes", "dragThreshold", "dragPreviewNode",
        "selectionMode", "touchScrollArbitration", "navUp", "navDown", "navLeft", "navRight",
    };

    private readonly UiEditorWorkspaceModel _workspace;
    private readonly TextBlock _revTag = new() { FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.AccentLight, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _content = new() { Spacing = 10, Margin = new Thickness(10) };

    public UiInspectorPanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Background = UiEditorTheme.DockBg;
        BorderBrush = UiEditorTheme.Line;
        BorderThickness = new Thickness(1, 0, 0, 0);

        var dock = new DockPanel();
        Control head = UiEditorTheme.CreatePaneHeader("INSPECTOR", _revTag);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        dock.Children.Add(new ScrollViewer { Content = _content });
        Child = dock;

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
        _revTag.Text = $"r{_workspace.Revision}";
        _content.Children.Clear();

        if (_workspace.SelectedNodeIds.Count > 1 && _workspace.GetBatchInspector() is { } batchSnap)
        {
            BuildBatchInspector(batchSnap);
            return;
        }

        UiInspectorSnapshot? snap = _workspace.GetSelectedInspector();
        if (snap is null)
        {
            _content.Children.Add(new TextBlock { Text = "No node selected.", Foreground = UiEditorTheme.Subtle, Margin = new Thickness(4) });
            return;
        }

        _content.Children.Add(BuildHeroCard(snap));

        if (snap.IsComponentInstance)
        {
            if (snap.Properties.Count > 0)
                _content.Children.Add(BuildComponentParamsCard(snap));
            if (snap.Slots is { Count: > 0 })
                _content.Children.Add(BuildSlotsCard(snap));
            if (snap.PartOverrides is { Count: > 0 })
                _content.Children.Add(BuildPartOverridesCard(snap));
            if (snap.Controllers is { Count: > 0 })
                _content.Children.Add(BuildControllersCard(snap));
            if (snap.UpgradePreviews is { Count: > 0 } || snap.ComponentDigest is not null)
                _content.Children.Add(BuildUpgradeCard(snap));
        }
        else
        {
            var layoutFields = snap.Properties.Where(static f => LayoutProps.Contains(f.Name)).ToList();
            if (layoutFields.Count > 0)
                _content.Children.Add(BuildLayoutCard(snap, layoutFields));

            var appearFields = snap.Properties.Where(static f => AppearanceProps.Contains(f.Name)).ToList();
            var interFields = snap.Properties.Where(static f => InteractionProps.Contains(f.Name)).ToList();
            var otherFields = snap.Properties.Where(static f => !LayoutProps.Contains(f.Name) && !AppearanceProps.Contains(f.Name) && !InteractionProps.Contains(f.Name)).ToList();
            if (appearFields.Count > 0 || otherFields.Count > 0)
                _content.Children.Add(BuildAppearanceCard(snap, appearFields, otherFields));

            if (interFields.Count > 0)
                _content.Children.Add(BuildInteractionCard(snap, interFields));

            if (snap.Controllers is { Count: > 0 })
                _content.Children.Add(BuildControllersCard(snap));
        }

        _content.Children.Add(BuildBindingsEventsCard(snap));
    }

    // Renders multi-select batch editing cards: align/distribute, mixed values, batch bind, and component replace (Spec 0275 R1).
    private void BuildBatchInspector(UiBatchInspectorSnapshot batch)
    {
        var heroStack = new StackPanel { Spacing = 6 };
        var top = new DockPanel();
        var countPill = UiEditorTheme.CreatePill($"{batch.NodeIds.Count} SELECTED", UiEditorTheme.CyanSoft, UiEditorTheme.CyanBorder, UiEditorTheme.CyanText, 10.5);
        DockPanel.SetDock(countPill, Dock.Right);
        top.Children.Add(countPill);
        top.Children.Add(new TextBlock
        {
            Text = "Multi-Selection Batch",
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
        });
        heroStack.Children.Add(top);
        heroStack.Children.Add(new TextBlock
        {
            Text = string.Join(", ", batch.NodeIds.Take(6)) + (batch.NodeIds.Count > 6 ? $" +{batch.NodeIds.Count - 6} more" : ""),
            FontSize = 10.5,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = UiEditorTheme.Subtle,
            TextWrapping = TextWrapping.Wrap,
        });
        heroStack.Children.Add(new TextBlock
        {
            Text = "Types: " + string.Join(" · ", batch.TypesOrComponents),
            FontSize = 10.5,
            Foreground = UiEditorTheme.Muted,
            TextWrapping = TextWrapping.Wrap,
        });
        _content.Children.Add(new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.CyanBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = heroStack,
        });

        var errDiags = _workspace.Diagnostics.Where(static d => d.Severity == UiDiagnosticSeverity.Error).ToList();
        if (errDiags.Count > 0)
        {
            var errStack = new StackPanel { Spacing = 3 };
            foreach (UiDiagnostic d in errDiags.Take(4))
                errStack.Children.Add(new TextBlock { Text = $"{d.Code}: {d.Message}", FontSize = 10.5, Foreground = UiEditorTheme.ErrorText, TextWrapping = TextWrapping.Wrap });
            _content.Children.Add(new Border
            {
                Background = UiEditorTheme.ErrorSoft,
                BorderBrush = UiEditorTheme.ErrorBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5),
                Child = errStack,
            });
        }

        // Align & Distribute action card.
        var alignGrid = new UniformGrid { Columns = 3 };
        Button MakeBatchBtn(string label, string tip, Action onClick, bool enabled = true)
        {
            var b = new Button
            {
                Content = label,
                Height = 24,
                MinHeight = 24,
                Margin = new Thickness(2),
                Padding = new Thickness(4, 0),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsEnabled = enabled,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                Foreground = UiEditorTheme.Ink,
                CornerRadius = new CornerRadius(5),
            };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => onClick();
            return b;
        }
        alignGrid.Children.Add(MakeBatchBtn("Align L", "Align Left (Ctrl+Shift+L)", () => _workspace.AlignSelected(UiAlignMode.Left)));
        alignGrid.Children.Add(MakeBatchBtn("Align CX", "Align Center X", () => _workspace.AlignSelected(UiAlignMode.CenterX)));
        alignGrid.Children.Add(MakeBatchBtn("Align R", "Align Right (Ctrl+Shift+R)", () => _workspace.AlignSelected(UiAlignMode.Right)));
        alignGrid.Children.Add(MakeBatchBtn("Align T", "Align Top (Ctrl+Shift+T)", () => _workspace.AlignSelected(UiAlignMode.Top)));
        alignGrid.Children.Add(MakeBatchBtn("Align CY", "Align Center Y", () => _workspace.AlignSelected(UiAlignMode.CenterY)));
        alignGrid.Children.Add(MakeBatchBtn("Align B", "Align Bottom (Ctrl+Shift+B)", () => _workspace.AlignSelected(UiAlignMode.Bottom)));

        var distGrid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) };
        bool canDist = batch.NodeIds.Count >= 3;
        distGrid.Children.Add(MakeBatchBtn("Distribute H", "Distribute Horizontally (3+ nodes)", () => _workspace.DistributeSelected(UiDistributeAxis.Horizontal), canDist));
        distGrid.Children.Add(MakeBatchBtn("Distribute V", "Distribute Vertically (3+ nodes)", () => _workspace.DistributeSelected(UiDistributeAxis.Vertical), canDist));

        var alignBody = new StackPanel { Spacing = 2 };
        alignBody.Children.Add(alignGrid);
        alignBody.Children.Add(distGrid);
        _content.Children.Add(UiEditorTheme.CreateCard("ALIGN & DISTRIBUTE", "1 Undo", UiEditorTheme.CyanText, alignBody));

        // Common Properties card with mixed-value indicator, batch edit, and batch override reset.
        var propBody = new StackPanel { Spacing = 6 };
        if (batch.CommonProperties.Count == 0)
            propBody.Children.Add(new TextBlock { Text = "No shared editable properties.", FontSize = 11, Foreground = UiEditorTheme.Dim });
        foreach (UiBatchInspectorFieldRow field in batch.CommonProperties)
            propBody.Children.Add(BuildBatchPropertyRow(field));
        _content.Children.Add(UiEditorTheme.CreateCard("COMMON PROPERTIES", $"{batch.CommonProperties.Count}", UiEditorTheme.AccentLight, propBody));

        // Batch Bindings card.
        var bindBody = new StackPanel { Spacing = 6 };
        foreach (var kv in batch.CommonBindings)
            bindBody.Children.Add(BuildChipRow(kv.Key, "←", kv.Value ?? "— mixed —", kv.Value is null ? UiEditorTheme.WarningText : UiEditorTheme.SuccessText));
        if (batch.CommonBindings.Count == 0)
            bindBody.Children.Add(new TextBlock { Text = "No shared data bindings", FontSize = 11, Foreground = UiEditorTheme.Dim });
        bindBody.Children.Add(BuildAddPairRow("Batch Bind", "port", "source", (k, v) => _workspace.BatchBindData(k, v)));
        _content.Children.Add(UiEditorTheme.CreateCard("BATCH BINDINGS", $"{batch.CommonBindings.Count}B", UiEditorTheme.Subtle, bindBody));

        // Batch Component Replace card when all or some selected nodes are component instances.
        if (batch.ComponentInstanceCount > 0 && _workspace.ProjectCatalog is { Components.Components.Count: > 0 } cat)
        {
            var specs = cat.Components.Components.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
            var combo = new ComboBox { ItemsSource = specs, SelectedIndex = 0, FontSize = 11, Height = 25, MinHeight = 25, HorizontalAlignment = HorizontalAlignment.Stretch };
            var repBtn = new Button
            {
                Content = $"Replace ({batch.ComponentInstanceCount})",
                Height = 25,
                MinHeight = 25,
                Padding = new Thickness(10, 0),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = UiEditorTheme.ComponentSoft,
                BorderBrush = UiEditorTheme.ComponentBorder,
                Foreground = UiEditorTheme.ComponentText,
                CornerRadius = new CornerRadius(5),
            };
            repBtn.Click += (_, _) =>
            {
                if (combo.SelectedItem is string targetSpec)
                    _workspace.BatchReplaceComponent(targetSpec);
            };
            var repBody = new StackPanel { Spacing = 6 };
            repBody.Children.Add(combo);
            repBody.Children.Add(repBtn);
            _content.Children.Add(UiEditorTheme.CreateCard("BATCH REPLACE COMPONENT", $"{batch.ComponentInstanceCount} inst", UiEditorTheme.ComponentText, repBody));
        }
    }

    private Control BuildBatchPropertyRow(UiBatchInspectorFieldRow field)
    {
        var row = new DockPanel { LastChildFill = true };
        string suffix = field.IsMixed ? " ~" : (field.OverrideCount > 0 ? " *" : "");
        var label = new TextBlock
        {
            Text = field.Name + suffix,
            Width = 88,
            FontSize = 11.5,
            FontWeight = field.OverrideCount > 0 || field.IsMixed ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = field.IsMixed ? UiEditorTheme.WarningText : (field.OverrideCount > 0 ? UiEditorTheme.AccentLight : UiEditorTheme.Muted),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);

        if (field.OverrideCount > 0)
        {
            string propName = field.Name;
            var resetBtn = new Button
            {
                Content = "↺",
                Width = 22,
                Height = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 11,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(resetBtn, "Batch reset override");
            resetBtn.Click += (_, _) => _workspace.BatchResetProperty(propName);
            DockPanel.SetDock(resetBtn, Dock.Right);
            row.Children.Add(resetBtn);
        }

        if (field.IsLockedAny || field.IsLayoutControlledAny)
        {
            var badge = UiEditorTheme.CreatePill(field.IsLockedAny ? "L" : "P", UiEditorTheme.WarningSoft, UiEditorTheme.WarningBorder, UiEditorTheme.WarningText, 9.5);
            badge.Margin = new Thickness(4, 0, 0, 0);
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);
        }

        if (field.Kind == UiPropKind.Bool)
        {
            var cb = new CheckBox
            {
                IsThreeState = field.IsMixed,
                IsChecked = field.IsMixed ? null : field.CommonValue?.AsBool(),
                Content = field.IsMixed ? "— mixed —" : "",
                FontSize = 11,
                Foreground = UiEditorTheme.WarningText,
            };
            cb.Click += (_, _) => _workspace.BatchSetProperty(field.Name, UiPropValue.FromBool(cb.IsChecked == true));
            row.Children.Add(cb);
            return row;
        }

        string initial = !field.IsMixed && field.CommonValue is not null ? FormatValue(field.CommonValue) : "";
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = field.IsMixed ? "— mixed —" : "",
            FontSize = 11.5,
            FontFamily = field.Kind is UiPropKind.Int or UiPropKind.Double or UiPropKind.Vec2 or UiPropKind.Vec4 ? UiEditorTheme.MonoFont : UiEditorTheme.UiFont,
            MinHeight = 25,
            Height = 25,
            Padding = new Thickness(6, 2),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = field.IsMixed ? UiEditorTheme.WarningBorder : UiEditorTheme.Line,
            CornerRadius = new CornerRadius(5),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        void CommitBatchText()
        {
            string raw = box.Text ?? "";
            if (field.IsMixed && string.IsNullOrEmpty(raw)) return;
            if (TryParseValue(field.Kind, raw, out UiPropValue? parsed) && parsed is not null &&
                (field.IsMixed || !parsed.Equals(field.CommonValue)))
                _workspace.BatchSetProperty(field.Name, parsed);
        }
        box.LostFocus += (_, _) => CommitBatchText();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitBatchText(); e.Handled = true; } };
        row.Children.Add(box);
        return row;
    }

    private Border BuildHeroCard(UiInspectorSnapshot snap)
    {
        var stack = new StackPanel { Spacing = 8 };
        var top = new DockPanel();
        var typePill = UiEditorTheme.CreatePill(snap.TypeOrComponent, UiEditorTheme.ComponentSoft, UiEditorTheme.ComponentBorder, UiEditorTheme.ComponentText, 10.5);
        DockPanel.SetDock(typePill, Dock.Right);
        top.Children.Add(typePill);
        top.Children.Add(new TextBlock
        {
            Text = snap.NodeId,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        stack.Children.Add(top);
        if (snap.TargetInstanceId is not null && snap.TargetPartId is not null)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"Override: {snap.TargetInstanceId}.{snap.TargetPartId} (template preserved)",
                FontSize = 10.5,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.CyanText,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var lockGrid = new UniformGrid { Columns = 4 };
        foreach (UiLockScope scope in new[] { UiLockScope.Position, UiLockScope.Content, UiLockScope.Style, UiLockScope.Subtree })
        {
            UiLockScope captured = scope;
            bool isOn = snap.ActiveLocks.Contains(captured);
            var btn = new Button
            {
                Content = captured.ToString(),
                Height = 24,
                MinHeight = 24,
                Margin = new Thickness(2, 0),
                Padding = new Thickness(4, 0),
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = isOn ? UiEditorTheme.WarningSoft : UiEditorTheme.TitleBarBg,
                BorderBrush = isOn ? UiEditorTheme.WarningBorder : UiEditorTheme.LineStrong,
                Foreground = isOn ? UiEditorTheme.WarningText : UiEditorTheme.Subtle,
                CornerRadius = new CornerRadius(5),
            };
            btn.Click += (_, _) => _workspace.SetLock(snap.NodeId, captured, !isOn);
            lockGrid.Children.Add(btn);
        }
        stack.Children.Add(lockGrid);

        return new Border
        {
            Background = UiEditorTheme.ToolbarBg,
            BorderBrush = UiEditorTheme.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = stack,
        };
    }

    private Border BuildLayoutCard(UiInspectorSnapshot snap, List<UiInspectorFieldRow> layoutFields)
    {
        var body = new StackPanel { Spacing = 8 };
        UiInspectorFieldRow? anchorField = layoutFields.FirstOrDefault(static f => f.Name == "anchor");
        UiInspectorFieldRow? insetField = layoutFields.FirstOrDefault(static f => f.Name == "inset");
        UiInspectorFieldRow? sizeField = layoutFields.FirstOrDefault(static f => f.Name == "size");

        UiInspectorFieldRow? controlledRow = layoutFields.FirstOrDefault(static f => f.IsLayoutControlled);
        if (controlledRow is not null)
        {
            body.Children.Add(new Border
            {
                Background = UiEditorTheme.WarningSoft,
                BorderBrush = UiEditorTheme.WarningBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5),
                Child = new TextBlock
                {
                    Text = $"Controlled by {controlledRow.ConstraintOwner} (read-only)",
                    FontSize = 11,
                    Foreground = UiEditorTheme.WarningText,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        // Display live per-axis size source & conflict summary from Core layout solver (Spec 0258 R4).
        if (_workspace.GetSelectedLayoutSummary() is { Length: > 0 } layoutSummary)
        {
            bool conflict = _workspace.GetSelectedLayoutInfo()?.HasConflict == true;
            body.Children.Add(new Border
            {
                Background = conflict ? UiEditorTheme.ErrorSoft : UiEditorTheme.InsetBg,
                BorderBrush = conflict ? UiEditorTheme.Error : UiEditorTheme.LineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5),
                Child = new TextBlock
                {
                    Text = layoutSummary,
                    FontSize = 10.5,
                    FontFamily = UiEditorTheme.MonoFont,
                    Foreground = conflict ? UiEditorTheme.Error : UiEditorTheme.CyanText,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        if (anchorField is not null || insetField is not null || sizeField is not null)
        {
            var topGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("74,10,*"),
            };

            // 3x3 Visual Anchor Picker.
            string curAnchor = anchorField?.Value.Kind == UiPropKind.String ? anchorField.Value.AsString() : "topLeft";
            bool anchorEditable = anchorField is not null && !anchorField.IsLocked && !anchorField.IsLayoutControlled;
            var pickerGrid = new UniformGrid { Columns = 3, Rows = 3 };
            foreach (string anchorName in AnchorGridNames)
            {
                string capturedAnchor = anchorName;
                bool active = string.Equals(curAnchor, capturedAnchor, StringComparison.OrdinalIgnoreCase);
                var cell = new Button
                {
                    Width = 18,
                    Height = 18,
                    MinHeight = 18,
                    Margin = new Thickness(2),
                    Padding = new Thickness(0),
                    IsEnabled = anchorEditable,
                    Background = active ? UiEditorTheme.Primary : UiEditorTheme.CardHeaderBg,
                    BorderBrush = active ? UiEditorTheme.AccentLight : UiEditorTheme.LineStrong,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                };
                ToolTip.SetTip(cell, $"anchor: {capturedAnchor}");
                cell.Click += (_, _) => _workspace.SetProperty(snap.NodeId, "anchor", UiPropValue.FromString(capturedAnchor));
                pickerGrid.Children.Add(cell);
            }
            var pickerBorder = new Border
            {
                Width = 74,
                Height = 74,
                Padding = new Thickness(4),
                Background = UiEditorTheme.InsetBg,
                BorderBrush = UiEditorTheme.LineStrong,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Child = pickerGrid,
            };
            Grid.SetColumn(pickerBorder, 0);
            topGrid.Children.Add(pickerBorder);

            // Color-coded X / Y and W / H Vec2 axis fields.
            var xywh = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (insetField is not null) xywh.Children.Add(BuildVec2AxisRow(snap.NodeId, insetField, "X", UiEditorTheme.AxisX, "Y", UiEditorTheme.AxisY));
            if (sizeField is not null) xywh.Children.Add(BuildVec2AxisRow(snap.NodeId, sizeField, "W", UiEditorTheme.AxisW, "H", UiEditorTheme.AxisH));
            if (anchorField is not null && anchorField.AllowedEnums is { Count: > 0 })
                xywh.Children.Add(BuildEnumCompact(snap.NodeId, anchorField));
            Grid.SetColumn(xywh, 2);
            topGrid.Children.Add(xywh);
            body.Children.Add(topGrid);
        }

        foreach (UiInspectorFieldRow field in layoutFields)
        {
            if (field.Name is "anchor" or "inset" or "size") continue;
            body.Children.Add(BuildPropertyRow(snap.NodeId, field));
        }

        string rightBadge = anchorField?.Value.Kind == UiPropKind.String ? anchorField.Value.AsString() : "layout";
        return UiEditorTheme.CreateCard("LAYOUT & TRANSFORM", rightBadge, UiEditorTheme.CyanText, body);
    }

    private Border BuildAppearanceCard(UiInspectorSnapshot snap, List<UiInspectorFieldRow> appear, List<UiInspectorFieldRow> other)
    {
        var body = new StackPanel { Spacing = 7 };
        foreach (UiInspectorFieldRow field in appear) body.Children.Add(BuildPropertyRow(snap.NodeId, field));
        foreach (UiInspectorFieldRow field in other) body.Children.Add(BuildPropertyRow(snap.NodeId, field));

        // Inline bilingual EN/zh-CN string editor when textKey or labelKey is authored (Scenario A).
        UiInspectorFieldRow? locKeyField = appear.FirstOrDefault(static f => f.Name is "textKey" or "labelKey" && f.Value.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(f.Value.AsString()));
        if (locKeyField is not null)
        {
            string key = locKeyField.Value.AsString();
            string curEn = _workspace.ProjectCatalog?.ResolveLocalizedText("en", key) ?? "";
            string curZh = _workspace.ProjectCatalog?.ResolveLocalizedText("zh-CN", key) ?? "";
            if (curEn == key) curEn = "";
            if (curZh == key) curZh = "";

            body.Children.Add(new Border { Height = 1, Background = UiEditorTheme.LineSubtle, Margin = new Thickness(0, 2) });
            body.Children.Add(new TextBlock { Text = $"i18n · {key}", FontSize = 10.5, FontFamily = UiEditorTheme.MonoFont, Foreground = UiEditorTheme.CyanText });
            var enBox = new TextBox { Text = curEn, PlaceholderText = "English (en)", FontSize = 11, MinHeight = 24, Height = 24, Padding = new Thickness(6, 2), Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
            var zhBox = new TextBox { Text = curZh, PlaceholderText = "中文 (zh-CN)", FontSize = 11, MinHeight = 24, Height = 24, Padding = new Thickness(6, 2), Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
            var saveLoc = new Button
            {
                Content = "Save EN / 中文",
                Height = 24,
                MinHeight = 24,
                Padding = new Thickness(8, 0),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                CornerRadius = new CornerRadius(5),
            };
            saveLoc.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(enBox.Text)) _workspace.SetCatalogLocalizationEntry("en", key, enBox.Text.Trim(), out _);
                if (!string.IsNullOrWhiteSpace(zhBox.Text)) _workspace.SetCatalogLocalizationEntry("zh-CN", key, zhBox.Text.Trim(), out _);
            };
            body.Children.Add(enBox);
            body.Children.Add(zhBox);
            body.Children.Add(saveLoc);
        }

        string themeTag = _workspace.Document?.Theme?.Specifier ?? "Theme";
        return UiEditorTheme.CreateCard("APPEARANCE & TYPOGRAPHY", themeTag, UiEditorTheme.SuccessText, body);
    }

    private Border BuildBindingsEventsCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 6 };

        foreach (var kv in snap.Bindings)
            body.Children.Add(BuildChipRow(kv.Key, "←", kv.Value, UiEditorTheme.SuccessText));
        if (snap.Bindings.Count == 0)
            body.Children.Add(new TextBlock { Text = "No data bindings", FontSize = 11, Foreground = UiEditorTheme.Dim });
        body.Children.Add(BuildAddPairRow("Bind", "port", "source", (k, v) => _workspace.SetBinding(snap.NodeId, k, v)));

        body.Children.Add(new Border { Height = 1, Background = UiEditorTheme.LineSubtle, Margin = new Thickness(0, 3) });

        foreach (var kv in snap.Events)
            body.Children.Add(BuildChipRow("on " + kv.Key, "→", kv.Value, UiEditorTheme.WarningText));
        if (snap.Events.Count == 0)
            body.Children.Add(new TextBlock { Text = "No action events", FontSize = 11, Foreground = UiEditorTheme.Dim });
        body.Children.Add(BuildAddPairRow("Action", "click", "actionId", (k, v) => _workspace.SetAction(snap.NodeId, k, v)));

        return UiEditorTheme.CreateCard("BINDINGS & EVENTS", $"{snap.Bindings.Count}B · {snap.Events.Count}E", UiEditorTheme.Subtle, body);
    }

    private Border BuildComponentParamsCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 7 };
        foreach (UiInspectorFieldRow field in snap.Properties) body.Children.Add(BuildPropertyRow(snap.NodeId, field));
        return UiEditorTheme.CreateCard("COMPONENT PARAMETERS", $"{snap.Properties.Count} param", UiEditorTheme.ComponentText, body);
    }

    private Border BuildSlotsCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 6 };
        foreach (UiInspectorSlotInfo sl in snap.Slots!)
        {
            string cap = sl.MaxCount == int.MaxValue ? "∞" : sl.MaxCount.ToString(CultureInfo.InvariantCulture);
            string slotName = sl.Name;
            string insertType = sl.AllowedTypes is { Count: > 0 } ? sl.AllowedTypes[0] : "Text";
            var row = new DockPanel();
            var addBtn = new Button
            {
                Content = $"+ {insertType}",
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(7, 0),
                FontSize = 10.5,
                IsEnabled = sl.ChildIds.Count < sl.MaxCount,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                CornerRadius = new CornerRadius(4),
            };
            addBtn.Click += (_, _) => _workspace.InsertIntoSlot(snap.NodeId, slotName, insertType);
            DockPanel.SetDock(addBtn, Dock.Right);
            row.Children.Add(addBtn);
            row.Children.Add(new TextBlock
            {
                Text = $"{sl.Name} ({sl.ChildIds.Count}/{cap})" + (sl.ChildIds.Count > 0 ? $" · {string.Join(", ", sl.ChildIds)}" : ""),
                FontSize = 11,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Ink,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            body.Children.Add(row);
        }
        return UiEditorTheme.CreateCard("SLOTS", $"{snap.Slots.Count}", UiEditorTheme.CyanText, body);
    }

    private Border BuildPartOverridesCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 5 };
        foreach (UiInspectorPartOverrideInfo ov in snap.PartOverrides!)
        {
            string partId = ov.PartId;
            string prop = ov.Property;
            var row = new DockPanel();
            var reset = new Button
            {
                Content = "↺",
                Width = 22,
                Height = 22,
                MinHeight = 22,
                Padding = new Thickness(0),
                FontSize = 11,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(reset, $"Reset {partId}.{prop} override");
            reset.Click += (_, _) => _workspace.ResetProperty(snap.NodeId, prop, partId);
            DockPanel.SetDock(reset, Dock.Right);
            row.Children.Add(reset);
            row.Children.Add(new TextBlock
            {
                Text = $"{partId}.{prop} = {FormatValue(ov.Value)}",
                FontSize = 11,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.AccentLight,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            body.Children.Add(row);
        }
        return UiEditorTheme.CreateCard("INSTANCE OVERRIDES", $"{snap.PartOverrides.Count}", UiEditorTheme.AccentLight, body);
    }

    private Border BuildControllersCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 7 };
        foreach (UiInspectorControllerInfo ctrl in snap.Controllers!)
        {
            string fullName = ctrl.FullName;
            body.Children.Add(new TextBlock
            {
                Text = $"{ctrl.DisplayName} ({ctrl.GearCount} gears)",
                FontSize = 11,
                FontFamily = UiEditorTheme.MonoFont,
                Foreground = UiEditorTheme.Subtle,
            });
            var pills = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (string page in ctrl.Pages)
            {
                string pg = page;
                bool active = string.Equals(pg, ctrl.ActivePage, StringComparison.Ordinal);
                var btn = new Button
                {
                    Content = pg,
                    Height = 23,
                    MinHeight = 23,
                    Margin = new Thickness(0, 0, 4, 4),
                    Padding = new Thickness(8, 0),
                    FontSize = 10.5,
                    Background = active ? UiEditorTheme.Primary : UiEditorTheme.TitleBarBg,
                    BorderBrush = active ? UiEditorTheme.AccentLight : UiEditorTheme.LineStrong,
                    Foreground = active ? Brushes.White : UiEditorTheme.Ink,
                    CornerRadius = new CornerRadius(5),
                };
                btn.Click += (_, _) => _workspace.SetPreviewControllerPage(fullName, pg);
                pills.Children.Add(btn);
            }
            body.Children.Add(pills);
        }
        return UiEditorTheme.CreateCard("STATE CONTROLLERS", $"{snap.Controllers.Count}", UiEditorTheme.SuccessText, body);
    }

    private Border BuildUpgradeCard(UiInspectorSnapshot snap)
    {
        var body = new StackPanel { Spacing = 6 };
        string shortDig = snap.ComponentDigest is { Length: > 16 } ? snap.ComponentDigest.Substring(0, 16) + "…" : (snap.ComponentDigest ?? "unpinned");
        body.Children.Add(new TextBlock
        {
            Text = $"Pinned: {snap.ComponentSpecifier} ({shortDig})",
            FontSize = 10.5,
            FontFamily = UiEditorTheme.MonoFont,
            Foreground = UiEditorTheme.Subtle,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (snap.UpgradePreviews is not null)
        {
            foreach (UiUpgradeReport rep in snap.UpgradePreviews)
            {
                string targetSpec = rep.ToSpecifier;
                var box = new StackPanel { Spacing = 4 };
                string statusText = rep.CanUpgrade
                    ? $"Safe -> {rep.ToSpecifier} (preserves {rep.PreservedOverrides.Count} override(s), {rep.PreservedParameters?.Count ?? 0} param(s))"
                    : $"Breaking -> {rep.ToSpecifier} ({rep.Conflicts.Count} conflict(s); keeps {rep.FromSpecifier})";
                box.Children.Add(new TextBlock
                {
                    Text = statusText,
                    FontSize = 10.5,
                    Foreground = rep.CanUpgrade ? UiEditorTheme.SuccessText : UiEditorTheme.ErrorText,
                    TextWrapping = TextWrapping.Wrap,
                });
                foreach (UiDiagnostic c in rep.Conflicts)
                    box.Children.Add(new TextBlock { Text = $"• {c.Code}: {c.Message}", FontSize = 10, Foreground = UiEditorTheme.ErrorText, TextWrapping = TextWrapping.Wrap });
                if (rep.CanUpgrade)
                {
                    var upBtn = new Button
                    {
                        Content = $"Upgrade -> {targetSpec}",
                        Height = 24,
                        MinHeight = 24,
                        Padding = new Thickness(8, 0),
                        FontSize = 10.5,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Background = UiEditorTheme.SuccessSoft,
                        BorderBrush = UiEditorTheme.SuccessBorder,
                        Foreground = UiEditorTheme.SuccessText,
                        CornerRadius = new CornerRadius(5),
                    };
                    upBtn.Click += (_, _) => _workspace.UpgradeComponentInstance(snap.NodeId, targetSpec, rep.ToDigest);
                    box.Children.Add(upBtn);
                }
                body.Children.Add(new Border
                {
                    Background = UiEditorTheme.InsetBg,
                    BorderBrush = rep.CanUpgrade ? UiEditorTheme.SuccessBorder : UiEditorTheme.ErrorBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 5),
                    Child = box,
                });
            }
        }
        return UiEditorTheme.CreateCard("COMPONENT UPGRADE", snap.ComponentSpecifier ?? "component", UiEditorTheme.ComponentText, body);
    }

    private Grid BuildVec2AxisRow(string nodeId, UiInspectorFieldRow field, string tagA, IBrush brushA, string tagB, IBrush brushB)
    {
        double v0 = field.Value.Kind == UiPropKind.Vec2 ? field.Value.AsVec2()[0] : 0;
        double v1 = field.Value.Kind == UiPropKind.Vec2 ? field.Value.AsVec2()[1] : 0;
        bool enabled = !field.IsLocked && !field.IsLayoutControlled;

        var boxA = new TextBox { Text = v0.ToString("G", CultureInfo.InvariantCulture), IsEnabled = enabled };
        var boxB = new TextBox { Text = v1.ToString("G", CultureInfo.InvariantCulture), IsEnabled = enabled };
        void Commit()
        {
            if (double.TryParse((boxA.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double nx) &&
                double.TryParse((boxB.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ny) &&
                (Math.Abs(nx - v0) > 1e-6 || Math.Abs(ny - v1) > 1e-6))
            {
                _workspace.SetProperty(nodeId, field.Name, UiPropValue.FromVec2(nx, ny));
            }
        }
        boxA.LostFocus += (_, _) => Commit();
        boxB.LostFocus += (_, _) => Commit();

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,5,*") };
        Control fa = UiEditorTheme.CreateAxisField(tagA, brushA, boxA);
        Control fb = UiEditorTheme.CreateAxisField(tagB, brushB, boxB);
        Grid.SetColumn(fa, 0);
        Grid.SetColumn(fb, 2);
        grid.Children.Add(fa);
        grid.Children.Add(fb);
        return grid;
    }

    private Control BuildEnumCompact(string nodeId, UiInspectorFieldRow field)
    {
        string current = field.Value.Kind == UiPropKind.String ? field.Value.AsString() : FormatValue(field.Value);
        var combo = new ComboBox
        {
            ItemsSource = field.AllowedEnums,
            SelectedItem = current,
            FontSize = 11,
            MinHeight = 24,
            Height = 24,
            Padding = new Thickness(6, 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !field.IsLocked && !field.IsLayoutControlled,
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is string s && !string.Equals(s, current, StringComparison.Ordinal))
                _workspace.SetProperty(nodeId, field.Name, UiPropValue.FromString(s));
        };
        return combo;
    }

    private Border BuildInteractionCard(UiInspectorSnapshot snap, List<UiInspectorFieldRow> interFields)
    {
        var body = new StackPanel { Spacing = 6 };
        foreach (UiInspectorFieldRow field in interFields)
            body.Children.Add(BuildPropertyRow(snap.NodeId, field));
        return UiEditorTheme.CreateCard("Interaction & Nav", null, null, body);
    }

    private Control BuildPropertyRow(string nodeId, UiInspectorFieldRow field)
    {
        var row = new DockPanel { LastChildFill = true };
        var label = new TextBlock
        {
            Text = field.Name + (field.IsLocalOverride ? " *" : ""),
            Width = 88,
            FontSize = 11.5,
            FontWeight = field.IsLocalOverride ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = field.IsLocalOverride ? UiEditorTheme.AccentLight : UiEditorTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);

        if (field.IsLocalOverride && !field.IsLocked && !field.IsLayoutControlled)
        {
            string propName = field.Name;
            var resetBtn = new Button
            {
                Content = "↺",
                Width = 22,
                Height = 24,
                MinHeight = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 11,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = UiEditorTheme.RaisedBg,
                BorderBrush = UiEditorTheme.LineStrong,
                CornerRadius = new CornerRadius(4),
            };
            ToolTip.SetTip(resetBtn, "Reset local override");
            resetBtn.Click += (_, _) => _workspace.ResetProperty(nodeId, propName);
            DockPanel.SetDock(resetBtn, Dock.Right);
            row.Children.Add(resetBtn);
        }

        Control editor = BuildPropertyEditor(nodeId, field);
        editor.IsEnabled = !field.IsLayoutControlled && !field.IsLocked;
        if (field.IsLayoutControlled) ToolTip.SetTip(editor, $"Controlled by {field.ConstraintOwner}");
        row.Children.Add(editor);
        return row;
    }

    private Control BuildPropertyEditor(string nodeId, UiInspectorFieldRow field)
    {
        if (field.Kind == UiPropKind.Bool && field.Value.Kind == UiPropKind.Bool)
        {
            var cb = new CheckBox { IsChecked = field.Value.AsBool() };
            cb.IsCheckedChanged += (_, _) => _workspace.SetProperty(nodeId, field.Name, UiPropValue.FromBool(cb.IsChecked == true));
            return cb;
        }
        if (field.AllowedEnums is { Count: > 0 })
            return BuildEnumCompact(nodeId, field);

        string formatted = FormatValue(field.Value);
        var box = new TextBox
        {
            Text = formatted,
            FontSize = 11.5,
            FontFamily = field.Kind is UiPropKind.Int or UiPropKind.Double or UiPropKind.Vec2 or UiPropKind.Vec4 ? UiEditorTheme.MonoFont : UiEditorTheme.UiFont,
            MinHeight = 25,
            Height = 25,
            Padding = new Thickness(6, 2),
            Background = UiEditorTheme.InsetBg,
            BorderBrush = UiEditorTheme.Line,
            CornerRadius = new CornerRadius(5),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        box.LostFocus += (_, _) =>
        {
            if (TryParseValue(field.Kind, box.Text ?? "", out UiPropValue? parsed) && parsed is not null && !parsed.Equals(field.Value))
                _workspace.SetProperty(nodeId, field.Name, parsed);
        };

        IBrush? swatchBrush = null;
        if (field.Value.Kind == UiPropKind.String && UiEditorTheme.TryResolveSwatch(formatted, out IBrush strBrush))
            swatchBrush = strBrush;
        else if (field.Value.Kind == UiPropKind.Vec4 && field.Name.Contains("Color", StringComparison.OrdinalIgnoreCase))
        {
            var v4 = field.Value.AsVec4();
            byte r = (byte)Math.Clamp((int)Math.Round(v4[0] * 255.0), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(v4[1] * 255.0), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round(v4[2] * 255.0), 0, 255);
            byte a = (byte)Math.Clamp((int)Math.Round(v4[3] * 255.0), 0, 255);
            swatchBrush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        }

        if (swatchBrush is not null)
        {
            var dock = new DockPanel { LastChildFill = true };
            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Background = swatchBrush,
                BorderBrush = UiEditorTheme.Edge,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(swatch, Dock.Left);
            dock.Children.Add(swatch);
            if (formatted.StartsWith("$token:", StringComparison.Ordinal))
                box.Foreground = UiEditorTheme.CyanText;
            dock.Children.Add(box);
            return dock;
        }

        return box;
    }

    private static Border BuildChipRow(string left, string arrow, string right, IBrush rightBrush)
    {
        var dock = new DockPanel();
        var rText = new TextBlock { Text = right, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, Foreground = rightBrush, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(rText, Dock.Right);
        dock.Children.Add(rText);

        var leftGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        leftGroup.Children.Add(new TextBlock { Text = left, FontSize = 11, FontFamily = UiEditorTheme.MonoFont, FontWeight = FontWeight.SemiBold, Foreground = UiEditorTheme.AccentLight });
        leftGroup.Children.Add(new TextBlock { Text = arrow, FontSize = 11, Foreground = UiEditorTheme.Dim });
        dock.Children.Add(leftGroup);

        return new Border
        {
            Background = UiEditorTheme.ChipDarkBg,
            BorderBrush = UiEditorTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5),
            Child = dock,
        };
    }

    private static Control BuildAddPairRow(string btnLabel, string keyHint, string valHint, Action<string, string> onApply)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,4,*,4,Auto"), Margin = new Thickness(0, 2, 0, 0) };
        var kBox = new TextBox { PlaceholderText = keyHint, FontSize = 11, MinHeight = 25, Height = 25, Padding = new Thickness(6, 2), Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
        var vBox = new TextBox { PlaceholderText = valHint, FontSize = 11, MinHeight = 25, Height = 25, Padding = new Thickness(6, 2), Background = UiEditorTheme.InsetBg, BorderBrush = UiEditorTheme.Line };
        var btn = new Button
        {
            Content = btnLabel,
            Height = 25,
            MinHeight = 25,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            Background = UiEditorTheme.RaisedBg,
            BorderBrush = UiEditorTheme.LineStrong,
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(kBox.Text) && !string.IsNullOrWhiteSpace(vBox.Text))
                onApply(kBox.Text.Trim(), vBox.Text.Trim());
        };
        Grid.SetColumn(kBox, 0);
        Grid.SetColumn(vBox, 2);
        Grid.SetColumn(btn, 4);
        grid.Children.Add(kBox);
        grid.Children.Add(vBox);
        grid.Children.Add(btn);
        return grid;
    }

    private static string FormatValue(UiPropValue v) => v.Kind switch
    {
        UiPropKind.Int => v.AsInt().ToString(CultureInfo.InvariantCulture),
        UiPropKind.Double => v.AsDouble().ToString("G", CultureInfo.InvariantCulture),
        UiPropKind.String => v.AsString(),
        UiPropKind.Vec2 => $"{v.AsVec2()[0].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec2()[1].ToString("G", CultureInfo.InvariantCulture)}",
        UiPropKind.Vec4 => $"{v.AsVec4()[0].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[1].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[2].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[3].ToString("G", CultureInfo.InvariantCulture)}",
        UiPropKind.StringList => string.Join(", ", v.AsStringList()),
        _ => v.ToString() ?? "",
    };

    private static bool TryParseValue(UiPropKind kind, string raw, out UiPropValue? result)
    {
        result = null;
        if (raw.Trim().StartsWith("$token:", StringComparison.Ordinal))
        {
            result = UiPropValue.FromString(raw.Trim());
            return true;
        }
        switch (kind)
        {
            case UiPropKind.String:
                result = UiPropValue.FromString(raw);
                return true;
            case UiPropKind.Int when long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv):
                result = UiPropValue.FromInt(iv);
                return true;
            case UiPropKind.Double when double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv):
                result = UiPropValue.FromDouble(dv);
                return true;
            case UiPropKind.Vec2:
            {
                string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                {
                    result = UiPropValue.FromVec2(x, y);
                    return true;
                }
                return false;
            }
            case UiPropKind.Vec4:
            {
                string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 4 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
                    double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double w))
                {
                    result = UiPropValue.FromVec4(x, y, z, w);
                    return true;
                }
                return false;
            }
            case UiPropKind.StringList:
            {
                string[] items = raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                result = UiPropValue.FromStringList(items);
                return true;
            }
            default:
                return false;
        }
    }
}
