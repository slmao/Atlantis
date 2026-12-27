using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.MaterialEditor;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;

namespace Atlantis.Editor.MaterialEditor;

// Modular dark-studio Inspector panel for Material Studio: Shading/Render State, Surface PBR, Lobes, and 5 Texture Slots.
internal sealed class MaterialStudioInspectorPanel : UserControl
{
    private readonly MaterialStudioWorkspaceModel _model;
    private readonly Func<IStorageProvider?> _storage;
    private readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(12, 10, 14, 16) };
    private readonly Dictionary<MaterialTextureSlotKind, SlotUi> _slots = new();
    private readonly List<Action> _syncers = [];
    private bool _syncing;

    private sealed record SlotUi(
        Border Card,
        Image Thumb,
        Border Placeholder,
        ComboBox Picker,
        Button ImportBtn,
        Button ClearBtn,
        TextBlock PathLabel);

    internal MaterialStudioInspectorPanel(MaterialStudioWorkspaceModel model, Func<IStorageProvider?> storage)
    {
        _model = model;
        _storage = storage;
        BuildUi();
        Content = EditorVisuals.Scroll(_root);
        SyncFromModel();
    }

    internal void SyncFromModel()
    {
        _syncing = true;
        try
        {
            foreach (Action sync in _syncers) sync();
        }
        finally { _syncing = false; }
    }

    private void BuildUi()
    {
        _root.Children.Add(BuildPresetsBar());
        _root.Children.Add(BuildRenderStateCard());
        _root.Children.Add(BuildSurfaceCard());
        _root.Children.Add(BuildLobeCard());
        _root.Children.Add(BuildTextureMapsCard());
    }

    private Control BuildPresetsBar()
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (MaterialPreset preset in MaterialPresets.All)
        {
            var btn = new Button
            {
                Content = preset.Name,
                MinHeight = 24,
                Padding = new Thickness(8, 2),
                Margin = new Thickness(0, 0, 5, 5),
            };
            btn.Classes.Add("workspace-command");
            ToolTip.SetTip(btn, preset.Description);
            btn.Click += (_, _) => _model.ApplyPreset(preset);
            _syncers.Add(() => btn.IsEnabled = !_model.IsReadOnlySource);
            wrap.Children.Add(btn);
        }
        return Card("Quick Presets", EditorVisuals.Sparkles, EditorVisuals.Accent, wrap);
    }

    private Control BuildRenderStateCard()
    {
        var kinds = new (MaterialShadingKind Kind, string Label)[]
        {
            (MaterialShadingKind.PbrDirectLit, "PBR Standard"),
            (MaterialShadingKind.PbrClearcoat, "PBR Clearcoat"),
            (MaterialShadingKind.PbrSheen, "PBR Sheen"),
            (MaterialShadingKind.PbrAnisotropic, "PBR Anisotropic"),
            (MaterialShadingKind.LitTextured, "Lit Textured"),
            (MaterialShadingKind.UnlitTextured, "Unlit Textured"),
        };
        var kindCombo = new ComboBox
        {
            ItemsSource = kinds.Select(k => k.Label).ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(kindCombo, "Material shading kind");
        kindCombo.SelectionChanged += (_, _) =>
        {
            if (_syncing || kindCombo.SelectedIndex < 0 || kindCombo.SelectedIndex >= kinds.Length) return;
            _model.ApplyEdit(d => d.WithKind(kinds[kindCombo.SelectedIndex].Kind));
        };
        _syncers.Add(() =>
        {
            int idx = Array.FindIndex(kinds, k => k.Kind == _model.Document.Kind);
            kindCombo.SelectedIndex = idx;
            kindCombo.IsEnabled = !_model.IsReadOnlySource;
        });

        Control alphaRow = BuildSegmentRow("Alpha Mode",
            [(MaterialAlphaState.Opaque, "Opaque"), (MaterialAlphaState.Mask, "Mask"),
             (MaterialAlphaState.Blend, "Blend"), (MaterialAlphaState.Additive, "Additive")],
            () => _model.Document.AlphaMode,
            v => _model.ApplyEdit(d => d.WithAlphaMode(v)),
            () => !_model.IsReadOnlySource && _model.Document.IsPbr);

        var cutoffRow = BuildSliderRow("Alpha Cutoff", 0f, 1f, 0.01f,
            () => _model.Document.AlphaCutoff,
            v => _model.ApplyEdit(d => d with { AlphaCutoff = v }),
            () => !_model.IsReadOnlySource && _model.Document.AlphaMode == MaterialAlphaState.Mask);
        _syncers.Add(() => cutoffRow.IsVisible = _model.Document.AlphaMode == MaterialAlphaState.Mask);

        var mirrorCheck = new CheckBox { HorizontalAlignment = HorizontalAlignment.Right };
        mirrorCheck.Classes.Add("editor-switch");
        AutomationProperties.SetName(mirrorCheck, "Mirror backface normal");
        mirrorCheck.Click += (_, _) =>
        {
            if (_syncing) return;
            bool on = mirrorCheck.IsChecked == true;
            _model.ApplyEdit(d => d with { MirrorBackfaceNormal = on });
        };
        var mirrorHint = EditorVisuals.Secondary("");
        mirrorHint.FontSize = 11;
        _syncers.Add(() =>
        {
            mirrorCheck.IsChecked = _model.Document.MirrorBackfaceNormal;
            mirrorCheck.IsEnabled = !_model.IsReadOnlySource && _model.Document.SupportsMirrorBackface;
            mirrorHint.Text = _model.Document.SupportsMirrorBackface
                ? "Double-sided tangent-space normal flip for masked foliage/fences."
                : "Requires PBR Standard + Mask alpha mode + Normal map.";
        });

        Control filterRow = BuildSegmentRow("Sampler Filter",
            [(MaterialFilterMode.Linear, "Linear"), (MaterialFilterMode.Nearest, "Nearest")],
            () => _model.Document.Filter,
            v => _model.ApplyEdit(d => d with { Filter = v }),
            () => !_model.IsReadOnlySource);

        Control wrapRow = BuildSegmentRow("Texture Wrap",
            [(MaterialAddressState.Repeat, "Repeat"), (MaterialAddressState.ClampToEdge, "Clamp")],
            () => _model.Document.AddressMode,
            v => _model.ApplyEdit(d => d with { AddressMode = v }),
            () => !_model.IsReadOnlySource);

        var body = EditorVisuals.Stack(8,
            Field("Shading Kind", kindCombo),
            alphaRow,
            cutoffRow,
            Field("Double-Sided Normal", mirrorCheck),
            mirrorHint,
            new Separator(),
            filterRow,
            wrapRow);
        return Card("Shading & Render State", EditorVisuals.Sliders, EditorVisuals.TypeMaterial, body);
    }

    private Control BuildSurfaceCard()
    {
        Control baseColorRow = BuildColorRow("Base Color",
            () => new Vector3(_model.Document.BaseColorR, _model.Document.BaseColorG, _model.Document.BaseColorB),
            c => _model.ApplyEdit(d => d with { BaseColorR = c.X, BaseColorG = c.Y, BaseColorB = c.Z }),
            () => !_model.IsReadOnlySource);

        Control alphaRow = BuildSliderRow("Opacity (Alpha)", 0f, 1f, 0.01f,
            () => _model.Document.BaseColorA,
            v => _model.ApplyEdit(d => d with { BaseColorA = v }),
            () => !_model.IsReadOnlySource);

        Control metallicRow = BuildSliderRow("Metallic", 0f, 1f, 0.01f,
            () => _model.Document.Metallic,
            v => _model.ApplyEdit(d => d with { Metallic = v }),
            () => !_model.IsReadOnlySource && _model.Document.IsPbr);

        Control roughnessRow = BuildSliderRow("Roughness", 0f, 1f, 0.01f,
            () => _model.Document.Roughness,
            v => _model.ApplyEdit(d => d with { Roughness = v }),
            () => !_model.IsReadOnlySource && _model.Document.IsPbr);

        Control emissiveColorRow = BuildColorRow("Emissive Color",
            () => EmissiveColorUnit(_model.Document),
            c => _model.ApplyEdit(d =>
            {
                float gain = EmissiveGain(d);
                if (gain <= 0f) gain = 1f;
                return d with { EmissiveR = c.X * gain, EmissiveG = c.Y * gain, EmissiveB = c.Z * gain };
            }),
            () => !_model.IsReadOnlySource && _model.Document.IsPbr);

        Control emissiveIntensityRow = BuildSliderRow("Emissive Intensity", 0f, 20f, 0.05f,
            () => EmissiveGain(_model.Document),
            gain => _model.ApplyEdit(d =>
            {
                Vector3 unit = EmissiveColorUnit(d);
                if (unit == Vector3.Zero) unit = Vector3.One;
                return d with
                {
                    EmissiveR = Math.Clamp(unit.X * gain, 0f, MaterialSourceDocument.MaxEmissiveComponent),
                    EmissiveG = Math.Clamp(unit.Y * gain, 0f, MaterialSourceDocument.MaxEmissiveComponent),
                    EmissiveB = Math.Clamp(unit.Z * gain, 0f, MaterialSourceDocument.MaxEmissiveComponent),
                };
            }),
            () => !_model.IsReadOnlySource && _model.Document.IsPbr,
            maxInput: MaterialSourceDocument.MaxEmissiveComponent);

        var pbrSection = EditorVisuals.Stack(8, metallicRow, roughnessRow, new Separator(), emissiveColorRow, emissiveIntensityRow);
        _syncers.Add(() => pbrSection.IsVisible = _model.Document.IsPbr);

        return Card("Surface & PBR", EditorVisuals.Material, EditorVisuals.TypeMesh,
            EditorVisuals.Stack(8, baseColorRow, alphaRow, pbrSection));
    }

    private Control BuildLobeCard()
    {
        var ccBody = EditorVisuals.Stack(8,
            BuildSliderRow("Clearcoat Factor", 0f, 1f, 0.01f,
                () => _model.Document.ClearcoatFactor,
                v => _model.ApplyEdit(d => d with { ClearcoatFactor = v }),
                () => !_model.IsReadOnlySource),
            BuildSliderRow("Clearcoat Roughness", 0f, 1f, 0.01f,
                () => _model.Document.ClearcoatRoughness,
                v => _model.ApplyEdit(d => d with { ClearcoatRoughness = v }),
                () => !_model.IsReadOnlySource));

        var sheenBody = EditorVisuals.Stack(8,
            BuildColorRow("Sheen Color",
                () => new Vector3(_model.Document.SheenColorR, _model.Document.SheenColorG, _model.Document.SheenColorB),
                c => _model.ApplyEdit(d => d with { SheenColorR = c.X, SheenColorG = c.Y, SheenColorB = c.Z }),
                () => !_model.IsReadOnlySource),
            BuildSliderRow("Sheen Roughness", 0f, 1f, 0.01f,
                () => _model.Document.SheenRoughness,
                v => _model.ApplyEdit(d => d with { SheenRoughness = v }),
                () => !_model.IsReadOnlySource));

        var anisoBody = EditorVisuals.Stack(8,
            BuildSliderRow("Anisotropy Factor", -1f, 1f, 0.02f,
                () => _model.Document.AnisotropyFactor,
                v => _model.ApplyEdit(d => d with { AnisotropyFactor = v }),
                () => !_model.IsReadOnlySource),
            BuildSliderRow("Rotation (deg)", 0f, 360f, 1f,
                () => _model.Document.AnisotropyRotation * (180f / MathF.PI),
                deg => _model.ApplyEdit(d => d with { AnisotropyRotation = deg * (MathF.PI / 180f) }),
                () => !_model.IsReadOnlySource,
                maxInput: 3600f));

        var host = new StackPanel { Spacing = 0, Children = { ccBody, sheenBody, anisoBody } };
        var card = Card("Extended PBR Lobe", EditorVisuals.Sparkles, EditorVisuals.TypeCamera, host);
        _syncers.Add(() =>
        {
            var k = _model.Document.Kind;
            ccBody.IsVisible = k == MaterialShadingKind.PbrClearcoat;
            sheenBody.IsVisible = k == MaterialShadingKind.PbrSheen;
            anisoBody.IsVisible = k == MaterialShadingKind.PbrAnisotropic;
            card.IsVisible = ccBody.IsVisible || sheenBody.IsVisible || anisoBody.IsVisible;
        });
        return card;
    }

    private Control BuildTextureMapsCard()
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(BuildTextureSlot(MaterialTextureSlotKind.BaseColor, "Base Color", "sRGB · Required", optional: false));
        stack.Children.Add(BuildTextureSlot(MaterialTextureSlotKind.Normal, "Normal Map", "Linear UNORM · +Y", optional: true));
        stack.Children.Add(BuildTextureSlot(MaterialTextureSlotKind.MetallicRoughness, "Metallic-Roughness", "Linear · G=Rough B=Metal", optional: true));
        stack.Children.Add(BuildTextureSlot(MaterialTextureSlotKind.Occlusion, "Ambient Occlusion", "Linear · R=AO (shares ARM)", optional: true));
        stack.Children.Add(BuildTextureSlot(MaterialTextureSlotKind.Emissive, "Emissive Map", "sRGB · Self-lit color", optional: true));
        return Card("Texture Maps", EditorVisuals.Texture, EditorVisuals.TypeTexture, stack);
    }

    private Control BuildTextureSlot(MaterialTextureSlotKind slot, string title, string badgeText, bool optional)
    {
        var thumb = new Image { Width = 40, Height = 40, Stretch = Stretch.UniformToFill, IsVisible = false };
        var placeholder = new Border
        {
            Width = 40, Height = 40,
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Texture, EditorVisuals.Subtle, 16),
        };
        var thumbBox = new Border
        {
            Width = 40, Height = 40,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            BorderBrush = EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { placeholder, thumb } },
        };

        bool isLinear = MaterialTextureImporter.IsDataSlot(slot);
        var badge = new Border
        {
            Background = isLinear ? EditorVisuals.TypeMeshSoft : EditorVisuals.TypeTextureSoft,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(6, 1),
            Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = isLinear ? EditorVisuals.TypeMesh : EditorVisuals.TypeTexture,
            },
        };

        var picker = new ComboBox
        {
            PlaceholderText = "Select texture…",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<MaterialTextureChoice>((item, _) =>
            {
                if (item is null) return new TextBlock();
                var name = EditorVisuals.Ellipsis(item.DisplayName);
                var tag = EditorVisuals.Secondary(item.IsLinearHint ? "UNORM" : "sRGB");
                tag.FontSize = 10;
                return EditorVisuals.Columns("*,Auto", name, tag);
            }),
        };
        AutomationProperties.SetName(picker, title + " texture");
        picker.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            AssetGuid? chosen = (picker.SelectedItem as MaterialTextureChoice)?.Guid;
            _model.ApplyEdit(d => d.WithTexture(slot, chosen));
        };

        var importBtn = new Button { Content = "Import…", MinHeight = 26, Padding = new Thickness(8, 2) };
        importBtn.Classes.Add("workspace-command");
        AutomationProperties.SetName(importBtn, "Import image for " + title);
        ToolTip.SetTip(importBtn, "Browse local PNG/JPG/DDS image, copy into assets/textures/, and bind to " + title);
        importBtn.Click += async (_, _) => await BrowseAndImportAsync(slot);

        var clearBtn = new Button { Content = "Clear", MinHeight = 26, Padding = new Thickness(6, 2), IsVisible = optional };
        clearBtn.Classes.Add("workspace-command");
        AutomationProperties.SetName(clearBtn, "Clear " + title);
        clearBtn.Click += (_, _) => _model.ApplyEdit(d => d.WithTexture(slot, null));

        var pathLabel = EditorVisuals.Secondary("");
        pathLabel.FontFamily = EditorVisuals.MonoFont;
        pathLabel.FontSize = 10.5;
        pathLabel.TextTrimming = TextTrimming.CharacterEllipsis;

        var header = EditorVisuals.Columns("*,Auto",
            new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
            badge);
        var controls = optional
            ? EditorVisuals.Columns("*,Auto,Auto", picker, importBtn, clearBtn)
            : EditorVisuals.Columns("*,Auto", picker, importBtn);
        controls.ColumnSpacing = 4;

        var rightCol = EditorVisuals.Stack(4, header, controls, pathLabel);
        var inner = EditorVisuals.Columns("Auto,*", thumbBox, rightCol);
        inner.ColumnSpacing = 10;

        var card = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 7),
            Child = inner,
        };

        var ui = new SlotUi(card, thumb, placeholder, picker, importBtn, clearBtn, pathLabel);
        _slots[slot] = ui;

        _syncers.Add(() =>
        {
            bool visible = slot switch
            {
                MaterialTextureSlotKind.BaseColor => true,
                MaterialTextureSlotKind.Normal or MaterialTextureSlotKind.Emissive => _model.Document.IsPbr,
                MaterialTextureSlotKind.MetallicRoughness or MaterialTextureSlotKind.Occlusion => _model.Document.SupportsPackedMaps,
                _ => false,
            };
            card.IsVisible = visible;
            if (!visible) return;

            var choices = _model.Textures;
            picker.ItemsSource = choices;
            AssetGuid? current = _model.Document.GetTexture(slot);
            MaterialTextureChoice? match = current is { IsNil: false } g ? choices.FirstOrDefault(t => t.Guid == g) : null;
            picker.SelectedItem = match;

            bool editable = !_model.IsReadOnlySource;
            picker.IsEnabled = editable;
            importBtn.IsEnabled = editable && _model.WorkspaceRoot is not null;
            clearBtn.IsEnabled = editable && current is { IsNil: false };
            pathLabel.Text = match is not null ? match.LogicalPath
                : current is { IsNil: false } raw ? raw.ToString()
                : "Unassigned";

            var prev = thumb.Source as Bitmap;
            Bitmap? nextThumb = MaterialPreviewRenderer.TryLoadThumbnail(match?.LocalImagePath, 48);
            thumb.Source = nextThumb;
            thumb.IsVisible = nextThumb is not null;
            placeholder.IsVisible = nextThumb is null;
            prev?.Dispose();
        });
        return card;
    }

    private async Task BrowseAndImportAsync(MaterialTextureSlotKind slot)
    {
        if (_storage() is not { } provider) return;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Select image for {slot}",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Textures (PNG, JPG, DDS)") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.dds"] },
            ],
        });
        string? picked = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(picked))
            _model.ImportTextureForSlot(picked, slot);
    }

    private Control BuildSegmentRow<T>(
        string label,
        (T Value, string Text)[] options,
        Func<T> read,
        Action<T> write,
        Func<bool> enabled) where T : struct, Enum
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (val, text) in options)
        {
            T captured = val;
            var btn = new Button { Content = text, Padding = new Thickness(8, 2) };
            btn.Classes.Add("seg-button");
            AutomationProperties.SetName(btn, $"{label} {text}");
            btn.Click += (_, _) => { if (!_syncing) write(captured); };
            _syncers.Add(() =>
            {
                btn.IsEnabled = enabled();
                btn.Classes.Set("seg-active", EqualityComparer<T>.Default.Equals(read(), captured));
            });
            panel.Children.Add(btn);
        }
        var well = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = panel,
        };
        return Field(label, well);
    }

    private Control BuildSliderRow(
        string label, float min, float max, float step,
        Func<float> read, Action<float> write, Func<bool> enabled, float? maxInput = null)
    {
        var slider = new Slider
        {
            Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5f,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(slider, label + " slider");
        var box = new TextBox { Width = 62, MinWidth = 62, TextAlignment = TextAlignment.Right };
        box.Classes.Add("workspace-input");
        box.Classes.Add("mono-input");
        AutomationProperties.SetName(box, label);

        slider.PropertyChanged += (_, e) =>
        {
            if (_syncing || e.Property != RangeBase.ValueProperty) return;
            write((float)slider.Value);
        };
        box.LostFocus += (_, _) =>
        {
            if (_syncing) return;
            if (float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
                write(Math.Clamp(v, min, maxInput ?? max));
            else SyncFromModel();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter)
            {
                if (float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
                    write(Math.Clamp(v, min, maxInput ?? max));
                e.Handled = true;
            }
        };

        _syncers.Add(() =>
        {
            float val = read();
            bool en = enabled();
            slider.IsEnabled = en;
            box.IsReadOnly = !en;
            slider.Value = Math.Clamp(val, min, max);
            if (!box.IsFocused) box.Text = val.ToString("0.###", CultureInfo.InvariantCulture);
        });

        var row = EditorVisuals.Columns("*,Auto", slider, box);
        row.ColumnSpacing = 8;
        return Field(label, row);
    }

    private Control BuildColorRow(string label, Func<Vector3> read, Action<Vector3> write, Func<bool> enabled)
    {
        var swatch = new Button
        {
            Width = 34, MinWidth = 34, Height = 24, MinHeight = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = EditorVisuals.LineStrong,
        };
        AutomationProperties.SetName(swatch, label + " swatch");
        var hexBox = new TextBox { Width = 86, MinWidth = 86, MaxLength = 7 };
        hexBox.Classes.Add("workspace-input");
        hexBox.Classes.Add("mono-input");
        AutomationProperties.SetName(hexBox, label + " hex");
        var rgbText = EditorVisuals.Secondary("");
        rgbText.FontFamily = EditorVisuals.MonoFont;
        rgbText.FontSize = 11;
        rgbText.VerticalAlignment = VerticalAlignment.Center;

        Slider MakeCh(string ch) => new() { Minimum = 0, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1 };
        Slider sr = MakeCh("R"), sg = MakeCh("G"), sb = MakeCh("B");
        var flyoutBody = EditorVisuals.Stack(6,
            EditorVisuals.Columns("16,*", EditorVisuals.Secondary("R"), sr),
            EditorVisuals.Columns("16,*", EditorVisuals.Secondary("G"), sg),
            EditorVisuals.Columns("16,*", EditorVisuals.Secondary("B"), sb));
        flyoutBody.Width = 210;
        var flyout = new Flyout { Content = flyoutBody, Placement = PlacementMode.BottomEdgeAlignedLeft };
        swatch.Flyout = flyout;

        void PushSliders()
        {
            if (_syncing) return;
            write(new Vector3((float)sr.Value, (float)sg.Value, (float)sb.Value));
        }
        sr.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) PushSliders(); };
        sg.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) PushSliders(); };
        sb.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) PushSliders(); };
        hexBox.LostFocus += (_, _) =>
        {
            if (!_syncing && InspectorColor.TryParseHex(hexBox.Text, out Vector3 parsed)) write(parsed);
        };
        hexBox.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && InspectorColor.TryParseHex(hexBox.Text, out Vector3 parsed))
            {
                write(parsed);
                e.Handled = true;
            }
        };

        _syncers.Add(() =>
        {
            Vector3 c = read();
            bool en = enabled();
            swatch.IsEnabled = en;
            hexBox.IsReadOnly = !en;
            var (r, g, b) = InspectorColor.ToPreviewSrgb(c);
            swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
            if (!hexBox.IsFocused) hexBox.Text = InspectorColor.ToHex(c);
            rgbText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.00}, {1:0.00}, {2:0.00}", c.X, c.Y, c.Z);
            sr.Value = Math.Clamp(c.X, 0, 1);
            sg.Value = Math.Clamp(c.Y, 0, 1);
            sb.Value = Math.Clamp(c.Z, 0, 1);
        });

        var cols = EditorVisuals.Columns("Auto,Auto,*", swatch, hexBox, rgbText);
        cols.ColumnSpacing = 8;
        return Field(label, cols);
    }

    private static Grid Field(string label, Control editor)
    {
        var lbl = EditorVisuals.Secondary(label);
        lbl.VerticalAlignment = VerticalAlignment.Center;
        var grid = EditorVisuals.Columns("120,*", lbl, editor);
        grid.ColumnSpacing = 8;
        return grid;
    }

    private static Border Card(string title, string icon, IBrush tint, Control body)
    {
        var header = new Border
        {
            Height = 32,
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0),
            Child = EditorVisuals.Columns("Auto,*",
                EditorVisuals.WorkspaceIcon(icon, tint, 13.5),
                new TextBlock
                {
                    Text = title, FontSize = 12, FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                }),
        };
        var content = new Border { Background = EditorVisuals.Card, Padding = new Thickness(10, 9), Child = body };
        return new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = EditorVisuals.Stack(0, header, content),
        };
    }

    private static float EmissiveGain(MaterialSourceDocument d) =>
        MathF.Max(d.EmissiveR, MathF.Max(d.EmissiveG, d.EmissiveB));

    private static Vector3 EmissiveColorUnit(MaterialSourceDocument d)
    {
        float g = EmissiveGain(d);
        return g > 1e-5f ? new Vector3(d.EmissiveR / g, d.EmissiveG / g, d.EmissiveB / g) : Vector3.Zero;
    }
}
