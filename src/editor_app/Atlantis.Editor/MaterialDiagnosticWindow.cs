using System;
using System.IO;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private Window? _materialDiagnosticWindow;
    private long _materialDiagnosticIntent;

    private void CloseMaterialDiagnostic()
    {
        ++_materialDiagnosticIntent;
        _materialDiagnosticWindow?.Close();
    }

    private void CompareMaterialDiagnostic(LocatedMaterialBinding binding, Button action, bool normalRoughness = false)
    {
        if (!CanUseLocatedMaterial(binding) || _worker is not { } worker || _activeBookmark is not { } bookmark ||
            !_bistroReady || !BookmarkProjectionCurrent || _bookmarkProjection != binding.Request.SceneGeneration ||
            _documentState.State is not { } document || !BookmarkStillSaved(document, bookmark))
        {
            _editLine.Text = "Return to a settled bookmark, then use Locate Material again.";
            return;
        }

        CloseMaterialDiagnostic();
        long ticket = _materialDiagnosticIntent;
        long viewRevision = _bistroRevision;
        bool Current() => !_shuttingDown && ReferenceEquals(worker, _worker) &&
            ticket == _materialDiagnosticIntent && viewRevision == _bistroRevision && _activeBookmark == bookmark &&
            _documentState.State?.Token == document.Token &&
            CanUseLocatedMaterial(binding) && _bistroReady && BookmarkProjectionCurrent;

        string stem = Path.Combine(_workDirectory, "material-diagnostic-" + Guid.NewGuid().ToString("N"));
        string[] paths = normalRoughness
            ? [stem + "-shaded.png", stem + "-shading-normal.png", stem + "-roughness.png"]
            : [stem + "-normal.png", stem + "-base-color.png"];
        action.IsEnabled = false;
        _editLine.Text = "Capturing the settled material binding…";
        if (normalRoughness)
            worker.CaptureNormalRoughnessDiagnostic(binding, bookmark.View, paths[0], paths[1], paths[2], (set, message) =>
                Show(set is null ? null : images => BuildNormalRoughnessDiagnostic(binding, bookmark.View, set, images), message));
        else
            worker.CaptureMaterialDiagnostic(binding, bookmark.View, paths[0], paths[1], (pair, message) =>
                Show(pair is null ? null : images => BuildMaterialDiagnostic(binding, bookmark.View, pair, images[0], images[1]), message));

        void Show(Func<Bitmap[], Window>? build, string message)
        {
            var images = new Bitmap[paths.Length];
            bool handedOff = false;
            try
            {
                if (!Current() || !BookmarkStillSaved(document, bookmark))
                {
                    if (ticket == _materialDiagnosticIntent && !_shuttingDown)
                        _editLine.Text = "The binding or projection changed. Return to the bookmark and pick again.";
                    return;
                }
                if (build is null) { _editLine.Text = message; return; }
                for (int i = 0; i < paths.Length; ++i)
                    images[i] = BookmarkComparisonWindow.ReadImage(paths[i], bookmark.View.Extent, reference: false);
                if (!Current() || !BookmarkStillSaved(document, bookmark))
                {
                    _editLine.Text = "The diagnostic expired. Return to the bookmark and pick again.";
                    return;
                }
                var dialog = build(images);
                _materialDiagnosticWindow = dialog;
                dialog.Closed += (_, _) => _materialDiagnosticWindow = null;
                dialog.Show(this);
                handedOff = true;
                _editLine.Text = "Material diagnostic captured.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            { _editLine.Text = "Material diagnostic unavailable. " + error.Message; }
            finally
            {
                if (!handedOff)
                    foreach (Bitmap? image in images) image?.Dispose();
                if (!message.Contains("outcome unknown", StringComparison.OrdinalIgnoreCase))
                    foreach (string path in paths) DeleteBistroOutput(path);
                action.IsEnabled = true;
            }
        }
    }

    private static Window BuildMaterialDiagnostic(LocatedMaterialBinding binding, ViewportObservation view,
        MaterialDiagnosticPair pair, Bitmap normal, Bitmap color)
    {
        var identity = EditorVisuals.Secondary($"{binding.Name} · {MaterialBindingPick.Slot} · {pair.Target.Material}");
        identity.TextWrapping = TextWrapping.Wrap;
        var texture = EditorVisuals.Secondary($"Node {pair.Target.Entity} · Texture {pair.Texture}");
        texture.TextWrapping = TextWrapping.Wrap;
        var conditions = EditorVisuals.Secondary(FormattableString.Invariant(
            $"Linear RGB factor {pair.Factor.X:G4}, {pair.Factor.Y:G4}, {pair.Factor.Z:G4} · Projection {pair.Generation} · {view.Extent.Width} × {view.Extent.Height}"));
        var treatment = EditorVisuals.Secondary(
            $"Normal shading uses scene lights and camera effects, exposure {pair.Normal.Data.ExposureCompensationEv?.ToString("G") ?? "unknown"} EV. " +
            "Base color omits lighting and camera effects. Other objects do not occlude it.");
        treatment.TextWrapping = TextWrapping.Wrap;
        var summary = EditorVisuals.Stack(6, identity, texture, conditions, treatment);
        return BuildDiagnosticComparison("Material Diagnostic", "Base color · isolated surface", summary, normal, color);
    }

    private static Window BuildNormalRoughnessDiagnostic(LocatedMaterialBinding binding, ViewportObservation view,
        NormalRoughnessDiagnosticTriplet set, Bitmap[] images)
    {
        var identity = EditorVisuals.Secondary($"{binding.Name} · {MaterialBindingPick.Slot} · {set.Target.Material}");
        var maps = EditorVisuals.Secondary($"Node {set.Target.Entity} · Mesh {set.Target.Mesh}\n" +
            $"Normal map {set.NormalMap?.ToString() ?? "None"} · Packed map {set.PackedMap?.ToString() ?? "None"}");
        var conditions = EditorVisuals.Secondary(FormattableString.Invariant(
            $"Roughness factor {set.RoughnessFactor:G4} · Revision {set.Document.DocumentRevision} · Projection {set.Generation} · {view.Extent.Width} × {view.Extent.Height}"));
        var treatment = EditorVisuals.Secondary(
            "Normal axes X/R, Y/G, Z/B. Midgray is zero. Roughness runs from black (0) to white (1). " +
            "Both diagnostic views isolate this surface and omit lighting and camera effects.");
        foreach (var block in new[] { identity, maps, conditions, treatment }) block.TextWrapping = TextWrapping.Wrap;
        return BuildDiagnosticComparison("Normal and Roughness Diagnostic", EditorVisuals.Stack(6, identity, maps, conditions, treatment),
            ["Normal shading", "Shading normal · world XYZ", "Roughness · linear 0–1"], images);
    }

    private static Window BuildDiagnosticComparison(string title, string controlLabel, StackPanel summary,
        Bitmap normal, Bitmap control) =>
        BuildDiagnosticComparison(title, summary, ["Normal shading", controlLabel], [normal, control]);

    private static Window BuildDiagnosticComparison(string title, StackPanel summary, string[] labels, Bitmap[] images)
    {
        var views = images.Select(bitmap => new Image { Source = bitmap, Stretch = Stretch.Uniform, Height = 350 }).ToArray();
        var cells = views.Select((view, i) => EditorVisuals.Stack(6, EditorVisuals.Heading(labels[i]),
            new Border { Background = Brushes.DimGray, Child = view })).ToArray();
        var columns = EditorVisuals.Columns(string.Join(",", labels.Select(_ => "*")), cells);
        columns.ColumnSpacing = 12;
        summary.Children.Add(columns);
        summary.Margin = new Thickness(14);
        var window = new Window
        {
            Title = title, Width = images.Length == 3 ? 1380 : 1100, Height = images.Length == 3 ? 565 : 540, MinWidth = 650,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = summary }
        };
        window.Closed += (_, _) =>
        {
            foreach (Image view in views) view.Source = null;
            foreach (Bitmap image in images) image.Dispose();
        };
        return window;
    }
}
