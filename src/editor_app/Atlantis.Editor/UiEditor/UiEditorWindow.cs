using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;

namespace Atlantis.Editor.UiEditor;

// Dedicated Avalonia UI Editor workspace window reusable standalone (--ui) or docked from MainWindow.
public sealed class UiEditorWindow : Window
{
    private readonly UiEditorWorkspaceModel _workspace;
    private readonly Action<UiEditorWorkspaceModel>? _onTogglePlaytest;
    private readonly TextBlock _statusLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
    private readonly Button _undoBtn = new() { Content = "Undo", Padding = new Thickness(8, 3) };
    private readonly Button _redoBtn = new() { Content = "Redo", Padding = new Thickness(8, 3) };
    private readonly ToggleButton _previewToggle = new() { Content = "Preview", Padding = new Thickness(8, 3) };
    private readonly Button _playtestBtn = new() { Content = "Playtest", Padding = new Thickness(8, 3) };

    public UiEditorWindow(
        UiEditorWorkspaceModel workspace,
        Action<UiEditorWorkspaceModel>? onTogglePlaytest = null)
    {
        _workspace = workspace;
        _onTogglePlaytest = onTogglePlaytest;
        Title = "Atlantis UI Editor";
        Width = 1280;
        Height = 820;

        var root = new DockPanel();
        Control toolbar = BuildToolbar();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);

        var bottom = new UiBottomDrawerPanel(_workspace);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        var left = new UiHierarchyPalettePanel(_workspace);
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);

        var right = new UiInspectorPanel(_workspace);
        DockPanel.SetDock(right, Dock.Right);
        root.Children.Add(right);

        var canvas = new UiCanvasControl(_workspace);
        root.Children.Add(canvas);
        Content = root;

        KeyDown += OnShortcutKeyDown;
        // Marshal background loopback syncs onto the Avalonia UI thread without coupling Model to Avalonia (Spec 0249 R2).
        _workspace.SetUiThreadDispatcher(PostToUi);
        _workspace.StateChanged += OnWorkspaceStateChanged;
        Closed += (_, _) =>
        {
            _workspace.StateChanged -= OnWorkspaceStateChanged;
            _workspace.SetUiThreadDispatcher(null);
        };
        RefreshChrome();
    }

    private void OnWorkspaceStateChanged() => PostToUi(RefreshChrome);

    private static void PostToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public UiEditorWorkspaceModel Workspace => _workspace;

    private Control BuildToolbar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(6) };

        var newBtn = new Button { Content = "New", Padding = new Thickness(8, 3) };
        newBtn.Click += (_, _) => _workspace.NewDocument("untitled-ui");

        var openBtn = new Button { Content = "Open…", Padding = new Thickness(8, 3) };
        openBtn.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open UI Document", AllowMultiple = false });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) _workspace.OpenFile(path, out _);
        };

        var saveBtn = new Button { Content = "Save", Padding = new Thickness(8, 3) };
        saveBtn.Click += async (_, _) => await SaveDocumentAsync();

        _undoBtn.Click += (_, _) => _workspace.Undo(out _);
        _redoBtn.Click += (_, _) => _workspace.Redo(out _);

        var presetCombo = new ComboBox
        {
            ItemsSource = UiViewportPreset.BuiltIn.Select(static p => p.Name).ToList(),
            SelectedIndex = 0,
            Width = 140,
        };
        presetCombo.SelectionChanged += (_, _) =>
        {
            int idx = presetCombo.SelectedIndex;
            if (idx >= 0 && idx < UiViewportPreset.BuiltIn.Count) _workspace.SetViewportPreset(UiViewportPreset.BuiltIn[idx]);
        };

        var safeToggle = new ToggleButton { Content = "Safe Area", IsChecked = _workspace.ShowSafeAreaOverlay, Padding = new Thickness(8, 3) };
        safeToggle.IsCheckedChanged += (_, _) => _workspace.SetShowSafeAreaOverlay(safeToggle.IsChecked == true);

        var snapToggle = new ToggleButton { Content = "Snap", IsChecked = _workspace.SnapEnabled, Padding = new Thickness(8, 3) };
        snapToggle.IsCheckedChanged += (_, _) => _workspace.SetSnapEnabled(snapToggle.IsChecked == true);

        _previewToggle.IsCheckedChanged += (_, _) =>
            _workspace.SetMode(_previewToggle.IsChecked == true ? UiEditorMode.InteractivePreview : UiEditorMode.Edit);

        _playtestBtn.IsVisible = _onTogglePlaytest is not null;
        _playtestBtn.Click += (_, _) => _onTogglePlaytest?.Invoke(_workspace);

        bar.Children.Add(newBtn);
        bar.Children.Add(openBtn);
        bar.Children.Add(saveBtn);
        bar.Children.Add(_undoBtn);
        bar.Children.Add(_redoBtn);
        bar.Children.Add(presetCombo);
        bar.Children.Add(safeToggle);
        bar.Children.Add(snapToggle);
        bar.Children.Add(_previewToggle);
        bar.Children.Add(_playtestBtn);
        bar.Children.Add(_statusLabel);
        return bar;
    }

    private async System.Threading.Tasks.Task SaveDocumentAsync()
    {
        if (!string.IsNullOrWhiteSpace(_workspace.BackingPath))
        {
            _workspace.Save();
            return;
        }
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save UI Document",
            SuggestedFileName = (_workspace.DocumentId ?? "ui") + ".ui.json",
        });
        if (file?.TryGetLocalPath() is { } path) _workspace.Save(path);
    }

    private void OnShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.Z) { _workspace.Undo(out _); e.Handled = true; }
        else if (e.Key == Key.Y) { _workspace.Redo(out _); e.Handled = true; }
        else if (e.Key == Key.S) { _ = SaveDocumentAsync(); e.Handled = true; }
    }

    private void RefreshChrome()
    {
        string dirty = _workspace.HasUnsavedChanges ? " *" : "";
        Title = $"Atlantis UI Editor — {_workspace.DocumentId ?? "(empty)"}{dirty} (r{_workspace.Revision})";
        _undoBtn.IsEnabled = _workspace.CanUndo;
        _redoBtn.IsEnabled = _workspace.CanRedo;
        _previewToggle.IsChecked = _workspace.Mode == UiEditorMode.InteractivePreview;
        _playtestBtn.Content = _workspace.IsPlaytestActive ? "Stop Playtest" : "Playtest";
        _statusLabel.Text = $"{_workspace.Mode} · {_workspace.ViewportPreset.Name} · r{_workspace.Revision}";
    }
}
