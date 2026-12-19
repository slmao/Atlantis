using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

internal sealed record SceneEntityChoice(EntityGuid Guid, string DisplayName)
{
    public override string ToString() => DisplayName;
}

// Inspector UI section rendering attached Gameplay Components with typed editors and diagnostics (Spec 0222 R4).
internal sealed class GameplayComponentsInspectorControl : StackPanel
{
    private readonly EntityGuid _subject;
    private readonly GameplayComponentsSession _session;
    private readonly IReadOnlyList<SceneEntityChoice> _sceneEntities;
    private readonly IReadOnlyDictionary<EntityGuid, string> _entityNames;
    private readonly bool _readOnlyUi;
    private readonly Action<string> _onAddComponent;
    private readonly Action<string> _onRemoveComponent;
    private readonly Action<string, string, GameplayFieldValue> _onSetField;
    private readonly Action _onRemoveOrphans;
    private readonly Action<EntityGuid> _onSelectEntity;
    private readonly Action<string> _onCopyText;

    public GameplayComponentsInspectorControl(
        EntityGuid subject,
        GameplayComponentsSession session,
        IReadOnlyList<SceneEntityChoice> sceneEntities,
        bool readOnlyUi,
        Action<string> onAddComponent,
        Action<string> onRemoveComponent,
        Action<string, string, GameplayFieldValue> onSetField,
        Action onRemoveOrphans,
        Action<EntityGuid> onSelectEntity,
        Action<string> onCopyText)
    {
        _subject = subject;
        _session = session;
        _sceneEntities = sceneEntities;
        _entityNames = sceneEntities.ToDictionary(e => e.Guid, e => e.DisplayName);
        _readOnlyUi = readOnlyUi;
        _onAddComponent = onAddComponent;
        _onRemoveComponent = onRemoveComponent;
        _onSetField = onSetField;
        _onRemoveOrphans = onRemoveOrphans;
        _onSelectEntity = onSelectEntity;
        _onCopyText = onCopyText;

        Spacing = 8;
        Margin = new Thickness(0, 8, 0, 0);
        Build();
    }

    private void Build()
    {
        var liveSet = new HashSet<EntityGuid>(_sceneEntities.Select(e => e.Guid));
        IReadOnlyList<GameplayComponentData> attached = _session.GetComponents(_subject);
        IReadOnlyList<GameplayComponentValidationDiagnostic> allDiags = _session.Validate(liveSet);
        string subjectStr = _subject.ToString();

        // Section divider + header.
        Children.Add(new Separator { Margin = new Thickness(0, 2, 0, 2) });
        var title = EditorVisuals.Heading("Gameplay Components", 13);
        var countText = new TextBlock
        {
            Text = attached.Count == 1 ? "1 attached" : $"{attached.Count} attached",
            FontFamily = EditorVisuals.MonoFont,
            FontSize = 11,
            Foreground = _session.IsDirty ? EditorVisuals.Warning : EditorVisuals.Subtle,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Children.Add(EditorVisuals.Columns("*,Auto", title, countText));

        if (_session.ReadOnlyError)
        {
            Children.Add(BuildBanner(
                "Read-Only Sidecar Error (file preserved untouched): " + (_session.ReadOnlyErrorSummary ?? "Invalid JSON."),
                isError: true));
            return;
        }

        if (_session.EffectiveSchema.Status == GameplaySchemaStatus.AssemblyNotBuilt)
        {
            Children.Add(BuildBanner(
                "Built-in physics components ready. Build Project to edit custom [AtlantisComponent] types.",
                isError: false));
        }
        else if (_session.EffectiveSchema.Status == GameplaySchemaStatus.Error)
        {
            Children.Add(BuildBanner("Gameplay Schema error: " + (_session.EffectiveSchema.Diagnostic ?? "unknown"), isError: true));
        }

        int orphanCount = allDiags.Count(d => d.Code == "GSC002" && d.Component is null);
        if (orphanCount > 0 && !_readOnlyUi)
        {
            var cleanBtn = new Button { Content = $"Remove {orphanCount} Orphan{(orphanCount == 1 ? "" : "s")}", Focusable = false };
            cleanBtn.Classes.Add("workspace-command");
            cleanBtn.Click += (_, _) => _onRemoveOrphans();
            var orphanRow = EditorVisuals.Columns("*,Auto",
                EditorVisuals.Secondary($"{orphanCount} component entit{(orphanCount == 1 ? "y" : "ies")} no longer exist in scene."),
                cleanBtn);
            Children.Add(new Border
            {
                Background = EditorVisuals.ApplyFailure,
                BorderBrush = EditorVisuals.ApplyFailureBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 6),
                Child = orphanRow,
            });
        }

        foreach (GameplayComponentData comp in attached)
        {
            var compDiags = allDiags
                .Where(d => string.Equals(d.Entity, subjectStr, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(d.Component, comp.TypeName, StringComparison.Ordinal))
                .ToList();
            Children.Add(BuildComponentCard(comp, compDiags));
        }

        IReadOnlyList<GameplayComponentSchema> addable = _session.GetAttachableSchemas(_subject);
        if (!_readOnlyUi && addable.Count > 0)
            Children.Add(BuildAddComponentButton(addable));
    }

    private Border BuildComponentCard(GameplayComponentData comp, IReadOnlyList<GameplayComponentValidationDiagnostic> diags)
    {
        bool expanded = true;
        string shortName = GameplayComponentsSession.ShortName(comp.TypeName);
        var chevron = EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, EditorVisuals.Subtle, 11);
        var label = new TextBlock
        {
            Text = shortName,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(6, 0, 0, 0),
        };
        var badge = EditorVisuals.WorkspaceIcon(EditorVisuals.Sliders, EditorVisuals.Accent, 13);
        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { chevron, badge, label },
        };
        var toggleBtn = new Button
        {
            Content = headerLeft,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 5),
            Focusable = false,
        };
        ToolTip.SetTip(toggleBtn, comp.TypeName);

        var header = new DockPanel { LastChildFill = true };
        if (!_readOnlyUi)
        {
            var removeBtn = new Button { Content = "Remove" };
            removeBtn.Classes.Add("workspace-menu-item");
            removeBtn.Classes.Add("workspace-command");
            removeBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            removeBtn.HorizontalContentAlignment = HorizontalAlignment.Left;
            removeBtn.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.MenuRow(EditorVisuals.Trash, "Remove", null, EditorVisuals.Error));
            AutomationProperties.SetName(removeBtn, "Remove " + shortName + " gameplay component");

            var menuPanel = EditorVisuals.Stack(2, removeBtn);
            menuPanel.MinWidth = 140;
            var flyout = new Flyout { Content = menuPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
            removeBtn.Click += (_, _) =>
            {
                flyout.Hide();
                _onRemoveComponent(comp.TypeName);
            };
            var moreBtn = new Button
            {
                Content = "⋯",
                Flyout = flyout,
                MinHeight = 24, MinWidth = 24, Width = 26, Height = 26,
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 4, 0),
                Focusable = false,
            };
            EditorVisuals.WorkspaceGlyph(moreBtn, EditorVisuals.More, "");
            AutomationProperties.SetName(moreBtn, shortName + " gameplay component actions");
            DockPanel.SetDock(moreBtn, Dock.Right);
            header.Children.Add(moreBtn);
        }
        header.Children.Add(toggleBtn);

        var body = new StackPanel { Spacing = 6 };
        if (!_session.SchemaByName.TryGetValue(comp.TypeName, out GameplayComponentSchema? schema))
        {
            body.Children.Add(BuildBanner($"Unknown component type '{comp.TypeName}' (rebuild project).", isError: true));
        }
        else
        {
            foreach (GameplayFieldSchema fs in schema.Fields)
            {
                if (!comp.Fields.TryGetValue(fs.Name, out GameplayFieldValue val)) continue;
                var fieldDiag = diags.FirstOrDefault(d => string.Equals(d.Field, fs.Name, StringComparison.Ordinal));
                body.Children.Add(BuildFieldEditor(comp.TypeName, fs, val, fieldDiag));
            }
        }

        foreach (GameplayComponentValidationDiagnostic d in diags.Where(d => d.Field is null))
            body.Children.Add(BuildInlineError($"{d.Code}: {d.Message}"));

        var bodyWrap = new Border
        {
            Background = EditorVisuals.Card,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(8, 8),
            Child = body,
        };
        toggleBtn.Click += (_, _) =>
        {
            expanded = !expanded;
            bodyWrap.IsVisible = expanded;
            chevron.Data = Geometry.Parse(expanded ? EditorVisuals.Branch : EditorVisuals.ChevronRight);
        };

        return new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = diags.Count > 0 ? EditorVisuals.ApplyFailureBorder : EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = EditorVisuals.Stack(0, header, bodyWrap),
        };
    }

    private Control BuildFieldEditor(
        string typeName, GameplayFieldSchema fs, GameplayFieldValue value, GameplayComponentValidationDiagnostic? diag)
    {
        var container = new StackPanel { Spacing = 2 };
        Control editorControl;
        if (GameplayComponentsCodec.IsBuiltInPhysicsFlag(typeName, fs.Name) && value.Kind == GameplayFieldKind.UInt8)
        {
            editorControl = BuildFlagCheckBox(typeName, fs.Name, value);
        }
        else if (value.Kind is GameplayFieldKind.Vector2 or GameplayFieldKind.Vector3 or GameplayFieldKind.Vector4 or GameplayFieldKind.Quaternion)
        {
            editorControl = BuildVectorEditor(typeName, fs.Name, value);
        }
        else if (value.Kind == GameplayFieldKind.EntityGuid)
        {
            editorControl = BuildEntityGuidPicker(typeName, fs.Name, value);
        }
        else
        {
            editorControl = BuildScalarEditor(typeName, fs.Name, value);
        }

        var label = EditorVisuals.Ellipsis(fs.Name);
        label.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(label, $"{fs.Name} : {fs.Kind}");
        var row = EditorVisuals.Columns("108,*", label, editorControl);
        row.ColumnSpacing = 6;
        container.Children.Add(row);

        if (diag is not null) container.Children.Add(BuildInlineError($"{diag.Code}: {diag.Message}"));
        return container;
    }

    private Control BuildFlagCheckBox(string typeName, string fieldName, GameplayFieldValue value)
    {
        var cb = new CheckBox
        {
            IsChecked = value.UIntValue != 0,
            IsEnabled = !_readOnlyUi,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(cb, $"{typeName}.{fieldName}");
        cb.IsCheckedChanged += (_, _) =>
        {
            if (_readOnlyUi) return;
            ulong next = cb.IsChecked == true ? 1UL : 0UL;
            if (next != value.UIntValue)
                _onSetField(typeName, fieldName, GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, next));
        };
        return cb;
    }

    private Control BuildScalarEditor(string typeName, string fieldName, GameplayFieldValue value)
    {
        string baseline = GameplayComponentsCodec.FormatScalarText(value);
        var box = new TextBox
        {
            Text = baseline,
            IsReadOnly = _readOnlyUi,
            Height = 26,
            MinHeight = 26,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        box.Classes.Add("workspace-input");
        box.Classes.Add("mono-input");
        AutomationProperties.SetName(box, $"{typeName}.{fieldName}");

        var errLine = BuildInlineError("");
        errLine.IsVisible = false;

        void TryCommit()
        {
            if (_readOnlyUi) return;
            string txt = box.Text ?? "";
            if (txt == baseline) { errLine.IsVisible = false; return; }
            if (GameplayComponentsCodec.TryParseScalarInput(value.Kind, txt, out GameplayFieldValue parsed, out string? err))
            {
                errLine.IsVisible = false;
                if (!parsed.Equals(value)) _onSetField(typeName, fieldName, parsed);
            }
            else
            {
                errLine.Text = err ?? "Invalid value.";
                errLine.IsVisible = true;
            }
        }

        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { TryCommit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { box.Text = baseline; errLine.IsVisible = false; e.Handled = true; }
        };
        box.LostFocus += (_, _) => TryCommit();

        if (value.Kind == GameplayFieldKind.AssetGuid)
        {
            var copyBtn = new Button { Content = "Copy", Padding = new Thickness(6, 2), Height = 26, Focusable = false };
            copyBtn.Classes.Add("workspace-command");
            copyBtn.Click += (_, _) => { if (!value.AssetGuidValue.IsNil) _onCopyText(value.AssetGuidValue.ToString()); };
            var grid = EditorVisuals.Columns("*,Auto", box, copyBtn);
            grid.ColumnSpacing = 4;
            return EditorVisuals.Stack(2, grid, errLine);
        }
        return EditorVisuals.Stack(2, box, errLine);
    }

    private Control BuildVectorEditor(string typeName, string fieldName, GameplayFieldValue value)
    {
        int count = value.Kind switch
        {
            GameplayFieldKind.Vector2 => 2,
            GameplayFieldKind.Vector3 => 3,
            _ => 4,
        };
        string[] axes = ["X", "Y", "Z", "W"];
        float[] current = [value.VectorValue.X, value.VectorValue.Y, value.VectorValue.Z, value.VectorValue.W];
        var boxes = new TextBox[count];
        var grid = new Grid { ColumnSpacing = 4 };
        var errLine = BuildInlineError("");
        errLine.IsVisible = false;

        void TryCommit()
        {
            if (_readOnlyUi) return;
            float[] parsed = new float[4];
            for (int i = 0; i < count; ++i)
            {
                if (!float.TryParse((boxes[i].Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float f) || !float.IsFinite(f))
                {
                    errLine.Text = $"Axis {axes[i]} must be a finite number.";
                    errLine.IsVisible = true;
                    return;
                }
                parsed[i] = f == 0.0f ? 0.0f : f;
            }
            errLine.IsVisible = false;
            var next = GameplayFieldValue.FromVector(value.Kind, new Vector4(parsed[0], parsed[1], parsed[2], parsed[3]));
            if (!next.Equals(value)) _onSetField(typeName, fieldName, next);
        }

        for (int i = 0; i < count; ++i)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            int axisIdx = i;
            var box = new TextBox
            {
                Text = (current[i] == 0.0f ? 0.0f : current[i]).ToString("G", CultureInfo.InvariantCulture),
                PlaceholderText = axes[i],
                IsReadOnly = _readOnlyUi,
                Height = 26,
                MinHeight = 26,
                Padding = new Thickness(4, 2),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            box.Classes.Add("workspace-input");
            box.Classes.Add("mono-input");
            AutomationProperties.SetName(box, $"{typeName}.{fieldName}.{axes[i]}");
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { TryCommit(); e.Handled = true; }
                else if (e.Key == Key.Escape)
                {
                    box.Text = (current[axisIdx] == 0.0f ? 0.0f : current[axisIdx]).ToString("G", CultureInfo.InvariantCulture);
                    errLine.IsVisible = false;
                    e.Handled = true;
                }
            };
            box.LostFocus += (_, _) => TryCommit();
            boxes[i] = box;
            Grid.SetColumn(box, i);
            grid.Children.Add(box);
        }

        return EditorVisuals.Stack(2, grid, errLine);
    }

    private Control BuildEntityGuidPicker(string typeName, string fieldName, GameplayFieldValue value)
    {
        var choices = new List<SceneEntityChoice>(_sceneEntities);
        SceneEntityChoice? selected = choices.FirstOrDefault(c => c.Guid == value.EntityGuidValue);
        if (selected is null && !value.EntityGuidValue.IsNil)
        {
            selected = new SceneEntityChoice(value.EntityGuidValue, $"Missing ({ShortGuid(value.EntityGuidValue)})");
            choices.Insert(0, selected);
        }

        var combo = new ComboBox
        {
            ItemsSource = choices,
            SelectedItem = selected,
            IsEnabled = !_readOnlyUi,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 26,
            MinHeight = 26,
        };
        AutomationProperties.SetName(combo, $"{typeName}.{fieldName}");
        combo.SelectionChanged += (_, _) =>
        {
            if (_readOnlyUi || combo.SelectedItem is not SceneEntityChoice picked || picked.Guid == value.EntityGuidValue) return;
            _onSetField(typeName, fieldName, GameplayFieldValue.FromEntityGuid(picked.Guid));
        };

        var jumpBtn = new Button
        {
            Content = "Go",
            Padding = new Thickness(6, 2),
            Height = 26,
            Focusable = false,
            IsEnabled = !value.EntityGuidValue.IsNil && _entityNames.ContainsKey(value.EntityGuidValue),
        };
        jumpBtn.Classes.Add("workspace-command");
        ToolTip.SetTip(jumpBtn, "Select referenced entity in Hierarchy");
        jumpBtn.Click += (_, _) => { if (!value.EntityGuidValue.IsNil) _onSelectEntity(value.EntityGuidValue); };

        var copyBtn = new Button
        {
            Content = "Copy",
            Padding = new Thickness(6, 2),
            Height = 26,
            Focusable = false,
            IsEnabled = !value.EntityGuidValue.IsNil,
        };
        copyBtn.Classes.Add("workspace-command");
        ToolTip.SetTip(copyBtn, "Copy EntityGuid");
        copyBtn.Click += (_, _) => { if (!value.EntityGuidValue.IsNil) _onCopyText(value.EntityGuidValue.ToString()); };

        var row = EditorVisuals.Columns("*,Auto,Auto", combo, jumpBtn, copyBtn);
        row.ColumnSpacing = 4;
        return row;
    }

    private Button BuildAddComponentButton(IReadOnlyList<GameplayComponentSchema> addable)
    {
        var search = new TextBox { PlaceholderText = "Filter gameplay components" };
        search.Classes.Add("editor-search");
        var listPanel = EditorVisuals.Stack(2);
        var flyoutBody = EditorVisuals.Stack(6, search, EditorVisuals.Scroll(listPanel));
        flyoutBody.MinWidth = 240;
        flyoutBody.MaxHeight = 280;
        var flyout = new Flyout { Content = flyoutBody, Placement = PlacementMode.BottomEdgeAlignedLeft };

        void Populate()
        {
            listPanel.Children.Clear();
            string q = (search.Text ?? "").Trim();
            foreach (GameplayComponentSchema schema in addable)
            {
                if (q.Length > 0 && !schema.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                string fullType = schema.Name;
                string shortName = GameplayComponentsSession.ShortName(fullType);
                var item = new Button { Content = shortName };
                item.Classes.Add("workspace-menu-item");
                item.Classes.Add("workspace-command");
                item.HorizontalAlignment = HorizontalAlignment.Stretch;
                item.HorizontalContentAlignment = HorizontalAlignment.Left;
                item.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.MenuRow(EditorVisuals.Sliders, shortName, null, EditorVisuals.Accent));
                ToolTip.SetTip(item, fullType);
                AutomationProperties.SetName(item, "Add " + fullType + " gameplay component");
                item.Click += (_, _) =>
                {
                    flyout.Hide();
                    _onAddComponent(fullType);
                };
                listPanel.Children.Add(item);
            }
            if (listPanel.Children.Count == 0)
                listPanel.Children.Add(EditorVisuals.Secondary("No matching components."));
        }

        search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Populate(); };
        flyout.Opening += (_, _) => { search.Text = ""; Populate(); };

        var addBtn = new Button
        {
            Content = "Add Gameplay Component",
            Flyout = flyout,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ContentTemplate = new FuncDataTemplate<string>((_, _) => new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    EditorVisuals.WorkspaceIcon(EditorVisuals.Plus, EditorVisuals.Accent, 13.5),
                    new TextBlock { Text = "Add Gameplay Component", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                },
            }),
        };
        addBtn.Classes.Add("inspector-add-component");
        AutomationProperties.SetName(addBtn, "Add Gameplay Component");
        return addBtn;
    }

    private static Border BuildBanner(string text, bool isError) => new()
    {
        Background = isError ? EditorVisuals.ApplyFailure : EditorVisuals.Inset,
        BorderBrush = isError ? EditorVisuals.ApplyFailureBorder : EditorVisuals.Line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(5),
        Padding = new Thickness(8, 6),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = isError ? EditorVisuals.ErrorText : EditorVisuals.Subtle,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    private static TextBlock BuildInlineError(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = EditorVisuals.ErrorText,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 1, 0, 0),
    };

    private static string ShortGuid(EntityGuid g)
    {
        string s = g.ToString();
        return s.Length >= 8 ? s[..8] : s;
    }
}
