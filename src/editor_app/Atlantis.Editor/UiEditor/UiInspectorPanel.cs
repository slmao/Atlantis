using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Editor.UiEditor;

// Schema-driven right inspector panel displaying locks, properties with reset, bindings, and action events.
public sealed class UiInspectorPanel : ScrollViewer
{
    private readonly UiEditorWorkspaceModel _workspace;
    private readonly StackPanel _content = new() { Spacing = 6, Margin = new Thickness(8) };

    public UiInspectorPanel(UiEditorWorkspaceModel workspace)
    {
        _workspace = workspace;
        Width = 310;
        Content = _content;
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
        _content.Children.Clear();
        UiInspectorSnapshot? snap = _workspace.GetSelectedInspector();
        if (snap is null)
        {
            _content.Children.Add(new TextBlock { Text = "No node selected.", Opacity = 0.7 });
            return;
        }

        _content.Children.Add(new TextBlock { Text = $"{snap.NodeId} · {snap.TypeOrComponent}", FontWeight = FontWeight.Bold });

        // Lock toggles.
        var lockRow = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (UiLockScope scope in new[] { UiLockScope.Position, UiLockScope.Content, UiLockScope.Style, UiLockScope.Subtree })
        {
            UiLockScope captured = scope;
            bool isOn = snap.ActiveLocks.Contains(captured);
            var cb = new CheckBox { Content = captured.ToString(), IsChecked = isOn, Margin = new Thickness(0, 0, 8, 0), FontSize = 11 };
            cb.IsCheckedChanged += (_, _) => _workspace.SetLock(snap.NodeId, captured, cb.IsChecked == true);
            lockRow.Children.Add(cb);
        }
        _content.Children.Add(lockRow);
        _content.Children.Add(new Separator());

        // Properties generated from UiWidgetCatalog schema.
        foreach (UiInspectorFieldRow field in snap.Properties)
        {
            var row = new DockPanel { Margin = new Thickness(0, 1) };
            var label = new TextBlock
            {
                Text = field.Name + (field.IsLocalOverride ? " *" : ""),
                Width = 96,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11,
            };
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);

            if (field.IsLocalOverride && !field.IsLocked && !field.IsLayoutControlled)
            {
                string propName = field.Name;
                var resetBtn = new Button { Content = "↺", Padding = new Thickness(4, 1), Margin = new Thickness(4, 0, 0, 0), FontSize = 11 };
                ToolTip.SetTip(resetBtn, "Reset local value to default");
                resetBtn.Click += (_, _) => _workspace.ResetProperty(snap.NodeId, propName);
                DockPanel.SetDock(resetBtn, Dock.Right);
                row.Children.Add(resetBtn);
            }

            Control editor = BuildPropertyEditor(snap.NodeId, field);
            editor.IsEnabled = !field.IsLayoutControlled && !field.IsLocked;
            if (field.IsLayoutControlled) ToolTip.SetTip(editor, $"Controlled by {field.ConstraintOwner}");
            row.Children.Add(editor);
            _content.Children.Add(row);
        }

        _content.Children.Add(new Separator());
        _content.Children.Add(new TextBlock { Text = "Bindings & Events", FontWeight = FontWeight.SemiBold, FontSize = 12 });
        AddKeyValueEditor("Bind", "port", "source", (k, v) => _workspace.SetBinding(snap.NodeId, k, v));
        foreach (var kv in snap.Bindings)
            _content.Children.Add(new TextBlock { Text = $"  {kv.Key} ← {kv.Value}", FontSize = 11, Opacity = 0.85 });

        AddKeyValueEditor("Action", "click", "actionId", (k, v) => _workspace.SetAction(snap.NodeId, k, v));
        foreach (var kv in snap.Events)
            _content.Children.Add(new TextBlock { Text = $"  on {kv.Key} → {kv.Value}", FontSize = 11, Opacity = 0.85 });
    }

    private Control BuildPropertyEditor(string nodeId, UiInspectorFieldRow field)
    {
        if (field.Kind == UiPropKind.Bool)
        {
            var cb = new CheckBox { IsChecked = field.Value.AsBool() };
            cb.IsCheckedChanged += (_, _) => _workspace.SetProperty(nodeId, field.Name, UiPropValue.FromBool(cb.IsChecked == true));
            return cb;
        }
        if (field.AllowedEnums is { Count: > 0 } enums)
        {
            var combo = new ComboBox { ItemsSource = enums, SelectedItem = field.Value.AsString(), FontSize = 11 };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string s) _workspace.SetProperty(nodeId, field.Name, UiPropValue.FromString(s));
            };
            return combo;
        }

        var box = new TextBox { Text = FormatValue(field.Value), FontSize = 11, Padding = new Thickness(4, 2) };
        box.LostFocus += (_, _) =>
        {
            if (TryParseValue(field.Kind, box.Text ?? "", out UiPropValue? parsed) && parsed is not null && !parsed.Equals(field.Value))
                _workspace.SetProperty(nodeId, field.Name, parsed);
        };
        return box;
    }

    private void AddKeyValueEditor(string btnLabel, string keyHint, string valHint, Action<string, string> onApply)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var kBox = new TextBox { PlaceholderText = keyHint, Width = 78, FontSize = 11 };
        var vBox = new TextBox { PlaceholderText = valHint, Width = 128, FontSize = 11 };
        var btn = new Button { Content = btnLabel, Padding = new Thickness(6, 2), FontSize = 11 };
        btn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(kBox.Text) && !string.IsNullOrWhiteSpace(vBox.Text))
                onApply(kBox.Text.Trim(), vBox.Text.Trim());
        };
        panel.Children.Add(kBox);
        panel.Children.Add(vBox);
        panel.Children.Add(btn);
        _content.Children.Add(panel);
    }

    private static string FormatValue(UiPropValue v) => v.Kind switch
    {
        UiPropKind.Int => v.AsInt().ToString(CultureInfo.InvariantCulture),
        UiPropKind.Double => v.AsDouble().ToString("G", CultureInfo.InvariantCulture),
        UiPropKind.String => v.AsString(),
        UiPropKind.Vec2 => $"{v.AsVec2()[0].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec2()[1].ToString("G", CultureInfo.InvariantCulture)}",
        UiPropKind.Vec4 => $"{v.AsVec4()[0].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[1].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[2].ToString("G", CultureInfo.InvariantCulture)}, {v.AsVec4()[3].ToString("G", CultureInfo.InvariantCulture)}",
        _ => v.ToString() ?? "",
    };

    private static bool TryParseValue(UiPropKind kind, string raw, out UiPropValue? result)
    {
        result = null;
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
            default:
                return false;
        }
    }
}
