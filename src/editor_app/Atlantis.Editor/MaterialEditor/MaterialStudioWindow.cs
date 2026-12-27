using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Atlantis.Editor.Model.MaterialEditor;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Atlantis.Editor.MaterialEditor;

// Dark-studio Material Studio window supporting full .material.txt authoring, image import, and live preview (Spec 0337 R3).
internal sealed class MaterialStudioWindow : Window
{
    private readonly MaterialStudioWorkspaceModel _model;
    private readonly Func<MaterialSaveOutcome, Task<string>>? _onSaveAndApply;
    private readonly MaterialPreviewRenderer _renderer = new();
    private readonly MaterialStudioInspectorPanel _inspector;

    private readonly TextBox _nameBox = new() { Width = 220, PlaceholderText = "material_name" };
    private readonly Button _duplicateBtn = new() { Content = "Duplicate as Editable", IsVisible = false };
    private readonly Button _undoBtn = new() { Content = "Undo" };
    private readonly Button _redoBtn = new() { Content = "Redo" };
    private readonly Button _saveSourceBtn = new() { Content = "Save Source" };
    private readonly Button _saveApplyBtn = new() { Content = "Save & Apply" };
    private readonly Border _readOnlyBanner = new() { IsVisible = false };
    private readonly TextBlock _readOnlyText = EditorVisuals.Secondary("");

    private readonly Image _previewImage = new() { Width = 260, Height = 260, Stretch = Stretch.Uniform };
    private readonly Button[] _shapeButtons = new Button[3];
    private readonly StackPanel _issuesList = new() { Spacing = 4 };
    private readonly TextBox _sourcePreview = new()
    {
        IsReadOnly = true, AcceptsReturn = true, FontFamily = EditorVisuals.MonoFont,
        FontSize = 11, Height = 150, TextWrapping = TextWrapping.NoWrap,
    };
    private readonly TextBlock _statusText = EditorVisuals.Secondary("");
    private readonly TextBlock _pathText = EditorVisuals.Secondary("");

    private MaterialPreviewShape _shape = MaterialPreviewShape.Sphere;
    private float _lightYaw = 0.65f, _lightPitch = 0.55f;
    private Point? _dragStart;
    private bool _busy;
    private bool _syncing;

    internal MaterialStudioWindow(
        MaterialStudioWorkspaceModel model,
        Func<MaterialSaveOutcome, Task<string>>? onSaveAndApply = null)
    {
        _model = model;
        _onSaveAndApply = onSaveAndApply;
        Title = "Atlantis Material Studio";
        Width = 1040;
        Height = 720;
        MinWidth = 780;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _inspector = new MaterialStudioInspectorPanel(_model, () => StorageProvider);
        Content = BuildLayout();

        _model.Changed += Refresh;
        Closed += (_, _) =>
        {
            _model.Changed -= Refresh;
            (_previewImage.Source as Bitmap)?.Dispose();
            _previewImage.Source = null;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control && _model.Undo()) e.Handled = true;
            else if ((e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Control ||
                      e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) && _model.Redo()) e.Handled = true;
            else if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Control && _saveSourceBtn.IsEnabled)
            {
                _ = SaveAsync(applyToViewport: false);
                e.Handled = true;
            }
        };
        Refresh();
    }

    private Control BuildLayout()
    {
        AutomationProperties.SetName(_nameBox, "Material name");
        _nameBox.Classes.Add("workspace-input");
        _nameBox.Classes.Add("mono-input");
        _nameBox.TextChanged += (_, _) => { if (!_syncing) _model.SetMaterialName(_nameBox.Text ?? ""); };

        _duplicateBtn.Classes.Add("editor-primary");
        _duplicateBtn.Click += (_, _) => _model.DuplicateAsEditable();

        EditorVisuals.WorkspaceGlyph(_undoBtn, EditorVisuals.Undo, "Undo");
        EditorVisuals.WorkspaceGlyph(_redoBtn, EditorVisuals.Redo, "Redo");
        _undoBtn.Click += (_, _) => _model.Undo();
        _redoBtn.Click += (_, _) => _model.Redo();

        _saveSourceBtn.Classes.Add("workspace-command");
        _saveSourceBtn.Click += async (_, _) => await SaveAsync(applyToViewport: false);

        _saveApplyBtn.Classes.Add("editor-primary");
        _saveApplyBtn.Click += async (_, _) => await SaveAsync(applyToViewport: true);

        var titleBadge = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                EditorVisuals.WorkspaceIcon(EditorVisuals.Material, EditorVisuals.TypeMaterial, 16),
                EditorVisuals.Heading("Material Studio", 13.5),
                _nameBox,
                _duplicateBtn,
            },
        };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { _undoBtn, _redoBtn, EditorVisuals.Divider(18), _saveSourceBtn, _saveApplyBtn },
        };
        var topBar = new Border
        {
            Height = 44,
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0),
            Child = EditorVisuals.Columns("*,Auto", titleBadge, actions),
        };

        _readOnlyText.Foreground = EditorVisuals.Warning;
        _readOnlyText.TextWrapping = TextWrapping.Wrap;
        _readOnlyBanner.Background = EditorVisuals.Raised;
        _readOnlyBanner.BorderBrush = EditorVisuals.Warning;
        _readOnlyBanner.BorderThickness = new Thickness(0, 0, 0, 1);
        _readOnlyBanner.Padding = new Thickness(12, 6);
        _readOnlyBanner.Child = _readOnlyText;

        var leftColumn = BuildPreviewColumn();
        var body = EditorVisuals.Columns("330,1,*", leftColumn, new Border { Background = EditorVisuals.Line }, _inspector);

        _pathText.FontFamily = EditorVisuals.MonoFont;
        _pathText.FontSize = 11;
        _statusText.FontSize = 11.5;
        var footer = new Border
        {
            Height = 28,
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 0),
            Child = EditorVisuals.Columns("*,Auto", _statusText, _pathText),
        };

        var root = new DockPanel { Background = EditorVisuals.Pane };
        DockPanel.SetDock(topBar, Dock.Top);
        DockPanel.SetDock(_readOnlyBanner, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(topBar);
        root.Children.Add(_readOnlyBanner);
        root.Children.Add(footer);
        root.Children.Add(body);
        return root;
    }

    private Control BuildPreviewColumn()
    {
        var shapeNames = new[] { "Sphere", "Cube", "Plane" };
        var shapePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        for (int i = 0; i < 3; ++i)
        {
            int idx = i;
            var btn = new Button { Content = shapeNames[i], Padding = new Thickness(9, 2) };
            btn.Classes.Add("seg-button");
            btn.Click += (_, _) => { _shape = (MaterialPreviewShape)idx; RefreshPreview(); };
            _shapeButtons[i] = btn;
            shapePanel.Children.Add(btn);
        }
        var shapeBar = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = shapePanel,
        };

        var previewWell = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = _previewImage,
        };
        ToolTip.SetTip(previewWell, "Drag to orbit preview lighting");
        previewWell.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(previewWell).Properties.IsLeftButtonPressed)
                _dragStart = e.GetPosition(previewWell);
        };
        previewWell.PointerMoved += (_, e) =>
        {
            if (_dragStart is not { } start || !e.GetCurrentPoint(previewWell).Properties.IsLeftButtonPressed) return;
            Point cur = e.GetPosition(previewWell);
            _lightYaw += (float)(cur.X - start.X) * 0.015f;
            _lightPitch = Math.Clamp(_lightPitch - (float)(cur.Y - start.Y) * 0.015f, -1.2f, 1.3f);
            _dragStart = cur;
            RefreshPreview();
        };
        previewWell.PointerReleased += (_, _) => _dragStart = null;

        var sourceExpander = EditorVisuals.Disclosure("Generated .material.txt", _sourcePreview, expanded: false);
        var stack = EditorVisuals.Stack(10,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Live Preview", 12.5), shapeBar),
            previewWell,
            EditorVisuals.Secondary("Drag preview to rotate light · real-time PBR estimate"),
            _issuesList,
            sourceExpander);
        stack.Margin = new Thickness(12, 10, 12, 12);
        return EditorVisuals.Scroll(stack);
    }

    private void Refresh()
    {
        _syncing = true;
        try
        {
            if (!_nameBox.IsFocused) _nameBox.Text = _model.MaterialName;
            _nameBox.IsReadOnly = !_model.IsNewMaterial || _model.IsReadOnlySource;
            _duplicateBtn.IsVisible = _model.IsReadOnlySource || !_model.IsNewMaterial;
            _duplicateBtn.IsEnabled = !_busy && _model.WorkspaceRoot is not null;
            _readOnlyBanner.IsVisible = _model.IsReadOnlySource;
            _readOnlyText.Text = _model.ReadOnlyReason ?? "";

            _undoBtn.IsEnabled = !_busy && _model.CanUndo;
            _redoBtn.IsEnabled = !_busy && _model.CanRedo;
            _saveSourceBtn.IsEnabled = !_busy && _model.CanSave;
            bool canApply = _onSaveAndApply is not null && (_model.WorkspaceRoot?.CanAutoCook == true);
            _saveApplyBtn.IsVisible = canApply;
            _saveApplyBtn.IsEnabled = !_busy && canApply && _model.CanSave;

            Title = $"Atlantis Material Studio · {_model.MaterialName}{(_model.IsDirty ? " *" : "")}";
            _statusText.Text = _model.StatusMessage;
            _pathText.Text = (_model.RelativePath ?? "Unsaved") +
                (_model.MaterialGuid is AssetGuid g ? $" · {g}" : "");

            _issuesList.Children.Clear();
            foreach (var issue in _model.Issues)
            {
                bool err = issue.Severity == MaterialIssueSeverity.Error;
                var text = EditorVisuals.Secondary((err ? "Error: " : "Note: ") + issue.Message);
                text.Foreground = err ? EditorVisuals.Error : EditorVisuals.Warning;
                text.TextWrapping = TextWrapping.Wrap;
                _issuesList.Children.Add(text);
            }

            if (!_model.Document.IsReadOnlyKind && !_model.Document.TextureAsset.IsNil)
                _sourcePreview.Text = MaterialSourceCodec.Serialize(_model.Document);
            else
                _sourcePreview.Text = _model.Document.IsReadOnlyKind
                    ? "// v16 PbrTerrainSplat (read-only)"
                    : "// Select a Base Color texture to serialize.";
        }
        finally { _syncing = false; }

        _inspector.SyncFromModel();
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        for (int i = 0; i < 3; ++i)
            _shapeButtons[i].Classes.Set("seg-active", (int)_shape == i);

        AssetGuid texGuid = _model.Document.TextureAsset;
        string? texPath = !texGuid.IsNil
            ? _model.Textures.FirstOrDefault(t => t.Guid == texGuid)?.LocalImagePath
            : null;
        var prev = _previewImage.Source as Bitmap;
        _previewImage.Source = _renderer.Render(_model.Document, _shape, _lightYaw, _lightPitch, texPath);
        prev?.Dispose();
    }

    private async Task SaveAsync(bool applyToViewport)
    {
        if (_busy) return;
        _busy = true;
        Refresh();
        try
        {
            MaterialSaveOutcome outcome = _model.Save();
            if (!outcome.Succeeded)
            {
                _statusText.Text = outcome.Message;
                return;
            }
            if (applyToViewport && _onSaveAndApply is not null)
            {
                _statusText.Text = "Cooking & reloading Viewport…";
                string result = await _onSaveAndApply(outcome);
                _statusText.Text = result;
            }
        }
        finally
        {
            _busy = false;
            Refresh();
        }
    }
}
