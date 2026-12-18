using System;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

// Right-pane Inspector view displaying zero-load PE Gameplay Schema layouts (Spec 0210 R2).
internal sealed class GameplaySchemaPanel : DockPanel
{
    private readonly TextBlock _status = EditorVisuals.Secondary("Zero-load PE inspection (Assembly.Load never called).");
    private readonly SelectableTextBlock _assemblyInfo = EditorVisuals.Details("");
    private readonly TextBox _search = new() { PlaceholderText = "Filter components or fields" };
    private readonly Button _refresh = new() { Content = "Refresh", Focusable = false };
    private readonly Button _build = new() { Content = "Build Project", Focusable = false };
    private readonly Button _copy = new() { Content = "Copy Schema", Focusable = false };
    private readonly TextBlock _notice = EditorVisuals.Secondary("");
    private readonly StackPanel _cards = new() { Spacing = 8, Margin = new Thickness(12, 6, 12, 12) };
    private GameplaySchemaSnapshot? _snapshot;

    public GameplaySchemaPanel(Action onRefresh, Action onBuild)
    {
        IsVisible = false;
        _search.Classes.Add("editor-search");
        AutomationProperties.SetName(_search, "Filter gameplay schema components");
        AutomationProperties.SetName(_refresh, "Refresh gameplay schema");
        AutomationProperties.SetName(_build, "Build standalone project");
        AutomationProperties.SetName(_copy, "Copy gameplay schema summary");
        _status.TextWrapping = TextWrapping.Wrap;
        _assemblyInfo.TextWrapping = TextWrapping.Wrap;
        _notice.TextWrapping = TextWrapping.Wrap;

        _refresh.Click += (_, _) => onRefresh();
        _build.Click += (_, _) => onBuild();
        _copy.Click += async (_, _) =>
        {
            if (_snapshot is null) return;
            try
            {
                IClipboard? clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is null) return;
                await clipboard.SetTextAsync(_snapshot.FormatSummary());
                _notice.Text = "Gameplay schema copied.";
            }
            catch (Exception)
            {
                _notice.Text = "Could not copy gameplay schema.";
            }
        };
        _search.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty) RenderCards();
        };

        var header = EditorVisuals.Stack(5,
            EditorVisuals.Heading("Gameplay Schema (Zero-Load PE)", 14),
            _status,
            _assemblyInfo,
            EditorVisuals.Actions(_refresh, _build, _copy),
            _search,
            _notice);
        header.Margin = new Thickness(12, 8, 12, 6);
        DockPanel.SetDock(header, Dock.Top);
        Children.Add(header);
        Children.Add(EditorVisuals.Scroll(_cards));
    }

    public void SetBusy(bool busy, string? message = null)
    {
        _refresh.IsEnabled = !busy;
        _build.IsEnabled = !busy;
        if (message is not null) _notice.Text = message;
    }

    public void Show(GameplaySchemaSnapshot snapshot, string? notice = null)
    {
        _snapshot = snapshot;
        _status.Text = snapshot.Status switch
        {
            GameplaySchemaStatus.Loaded =>
                $"Loaded {snapshot.Components.Count} component(s) via BCL PEReader (zero Assembly.Load, zero file lock).",
            GameplaySchemaStatus.AssemblyNotBuilt => snapshot.Diagnostic ?? "Build Project to inspect Gameplay Schema.",
            GameplaySchemaStatus.NoSchemaMetadata => snapshot.Diagnostic ?? "No [AtlantisComponent] metadata found.",
            GameplaySchemaStatus.Error => "Schema error: " + (snapshot.Diagnostic ?? "unknown"),
            _ => snapshot.Diagnostic ?? "Open a --project workspace to inspect Gameplay Schema.",
        };
        string ts = snapshot.AssemblyTimestampUtc is DateTime dt
            ? " · built " + dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : "";
        _assemblyInfo.Text = string.IsNullOrWhiteSpace(snapshot.AssemblyPath) ? "" : snapshot.AssemblyPath + ts;
        _assemblyInfo.IsVisible = !string.IsNullOrWhiteSpace(_assemblyInfo.Text);
        _copy.IsEnabled = snapshot.Status == GameplaySchemaStatus.Loaded;
        if (notice is not null) _notice.Text = notice;
        RenderCards();
    }

    private void RenderCards()
    {
        _cards.Children.Clear();
        if (_snapshot is null || _snapshot.Status != GameplaySchemaStatus.Loaded) return;

        var filtered = _snapshot.Filter(_search.Text);
        if (filtered.Count == 0)
        {
            _cards.Children.Add(EditorVisuals.Secondary("No components match the current filter."));
            return;
        }
        foreach (GameplayComponentSchema comp in filtered)
        {
            var body = EditorVisuals.Stack(3,
                EditorVisuals.Heading(comp.Name, 13),
                EditorVisuals.Secondary(FormattableString.Invariant(
                    $"TypeId {comp.TypeIdHex} · {comp.SizeBytes} B · align {comp.AlignmentBytes} B")));
            foreach (GameplayFieldSchema field in comp.Fields)
            {
                var row = EditorVisuals.Columns("*,Auto",
                    EditorVisuals.Ellipsis($"{field.Name} : {field.Kind}"),
                    EditorVisuals.Secondary(FormattableString.Invariant(
                        $"+{field.OffsetBytes} ({field.SizeBytes}B)")));
                body.Children.Add(row);
            }
            _cards.Children.Add(new Border
            {
                Background = EditorVisuals.Card,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = body,
            });
        }
    }
}
