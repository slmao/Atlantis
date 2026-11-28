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
    private readonly Button _locateGlass = new() { Content = "Locate Glass", IsEnabled = false };
    private bool _glassPickArmed;
    private Window? _materialDiagnosticWindow;
    private long _materialDiagnosticIntent;

    private void InitializeGlassDiagnostic()
    {
        ToolTip.SetTip(_locateGlass, "Return to a settled, saved bookmark to locate the front glass material.");
        _locateGlass.Click += (_, _) =>
        {
            if (BistroLocatorProtected())
            {
                ShowNavigationMessage("Finish the current draft or gesture before locating glass.");
                return;
            }
            _materialPickArmed = false;
            _glassPickArmed = !_glassPickArmed;
            ShowNavigationMessage(_glassPickArmed
                ? "Click the glass pane in the saved view."
                : "Glass location canceled.");
        };
    }

    private void UpdateGlassDiagnosticAction(bool navigation)
    {
        _locateGlass.IsEnabled = navigation && BookmarkAllowed && _activeBookmark is not null &&
            _bistroReady && BookmarkProjectionCurrent && BistroVisibilityAllowed && !_navigationPending &&
            !_bistroCapturing && !_bistroApplyBlocked && !_play.IsEnabled;
        if (!_locateGlass.IsEnabled) _glassPickArmed = false;
    }

    private void LocateGlassAt(ViewportWindow window, int x, int y)
    {
        if (!_locateGlass.IsEnabled || BistroLocatorProtected() || _worker is not { } worker ||
            _documentState.State is not { } document || _activeBookmark is not { } bookmark ||
            _bookmarkProjection is not ulong generation || !BistroFixedDrawable(window, bookmark.View) ||
            x < 0 || x >= window.Width || y < 0 || y >= window.Height || !BookmarkStillSaved(document, bookmark))
        {
            ShowNavigationMessage("Return to a settled bookmark and click inside the viewport image to locate glass.");
            return;
        }

        CloseMaterialDiagnostic();
        long ticket = _materialDiagnosticIntent;
        long revision = _bistroRevision;
        long camera = _viewportCameraIntent;
        ulong pickRequest = ++_pickRequest;
        bool SameView() => !_shuttingDown && ReferenceEquals(worker, _worker) && _activeBookmark == bookmark &&
            _bistroRevision == revision && _viewportCameraIntent == camera;
        bool Current() => SameView() && ticket == _materialDiagnosticIntent && pickRequest == _pickRequest &&
            _documentState.State?.Token == document.Token && _bistroReady && _bookmarkProjection == generation &&
            BookmarkProjectionCurrent && BistroVisibilityAllowed && !BistroLocatorProtected() &&
            ReferenceEquals(_viewport.Window, window) && BistroFixedDrawable(window, bookmark.View);

        string stem = Path.Combine(_workDirectory, "glass-diagnostic-" + Guid.NewGuid().ToString("N"));
        string normalPath = stem + "-normal.png", alphaPath = stem + "-alpha.png";
        _bistroCapturing = true;
        ShowNavigationMessage("Checking the front glass binding…");
        UpdateViewportNavigationActions();
        worker.CaptureGlassAtBookmark(bookmark.View, (uint)x, (uint)y, camera, document.Token, generation, normalPath, alphaPath,
            (pair, name, message) =>
        {
            Bitmap? normal = null, alpha = null;
            try
            {
                if (!SameView() || ticket != _materialDiagnosticIntent) return;
                if (!Current() || !BookmarkStillSaved(document, bookmark))
                {
                    ShowNavigationMessage("The glass observation expired. Return to the bookmark and pick again.");
                    return;
                }
                if (pair is null) { ShowNavigationMessage(message); return; }
                normal = BookmarkComparisonWindow.ReadImage(normalPath, bookmark.View.Extent, reference: false);
                alpha = BookmarkComparisonWindow.ReadImage(alphaPath, bookmark.View.Extent, reference: false);
                if (!Current() || !BookmarkStillSaved(document, bookmark)) return;
                var dialog = BuildGlassDiagnostic(name, pair, normal, alpha);
                _materialDiagnosticWindow = dialog;
                dialog.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_materialDiagnosticWindow, dialog)) _materialDiagnosticWindow = null;
                };
                dialog.Show(this);
                normal = alpha = null;
                ShowNavigationMessage(message);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            { ShowNavigationMessage("Glass comparison unavailable. " + error.Message); }
            finally
            {
                normal?.Dispose();
                alpha?.Dispose();
                if (!message.Contains("outcome unknown", StringComparison.OrdinalIgnoreCase))
                {
                    DeleteBistroOutput(normalPath);
                    DeleteBistroOutput(alphaPath);
                }
                if (SameView()) { _bistroCapturing = false; UpdateViewportNavigationActions(); }
            }
        });
    }

    private static Window BuildGlassDiagnostic(string? nodeName, GlassDiagnosticPair pair, Bitmap normal, Bitmap alpha)
    {
        var identity = EditorVisuals.Secondary($"{nodeName ?? "Node"} · {MaterialBindingPick.Slot} · {pair.Target.Entity}");
        var assets = EditorVisuals.Secondary($"Mesh {pair.Target.Mesh} · Material {pair.Target.Material} · " +
            $"Base-color texture {pair.BaseColorTexture}");
        var basis = pair.Observation;
        var conditions = EditorVisuals.Secondary(FormattableString.Invariant(
            $"Blend · Factor Alpha {pair.FactorAlpha:G6} · Revision {basis.Document.DocumentRevision} · Projection {basis.Generation} · Pixel ({basis.X}, {basis.Y}) · {basis.Extent.Width} × {basis.Extent.Height}"));
        var legend = EditorVisuals.Secondary("Blend Alpha is the source weight. Black is 0, white is 1, and the checker " +
            "shows pixels outside the target. Reflections and overlapping layers are only visible in normal shading.");
        foreach (var block in new[] { identity, assets, conditions, legend }) block.TextWrapping = TextWrapping.Wrap;
        return BuildDiagnosticComparison("Glass Material Diagnostic", EditorVisuals.Stack(6, identity, assets, conditions, legend),
            ["Normal shading", "Blend Alpha · linear 0–1"], [normal, alpha], CheckerBackground());
    }

    private static IBrush CheckerBackground() => new DrawingBrush
    {
        TileMode = TileMode.Tile,
        DestinationRect = new RelativeRect(new Rect(0, 0, 16, 16), RelativeUnit.Absolute),
        Drawing = new DrawingGroup
        {
            Children =
            {
                new GeometryDrawing { Brush = Brushes.Gray, Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16)) },
                new GeometryDrawing { Brush = Brushes.DimGray, Geometry = new RectangleGeometry(new Rect(0, 0, 8, 8)) },
                new GeometryDrawing { Brush = Brushes.DimGray, Geometry = new RectangleGeometry(new Rect(8, 8, 8, 8)) }
            }
        }
    };

    private void CloseMaterialDiagnostic()
    {
        _glassPickArmed = false;
        ++_materialDiagnosticIntent;
        _materialDiagnosticWindow?.Close();
    }

    private enum MaterialDiagnosticMode { BaseColor, NormalRoughness, MetallicEnvironment }

    private void CompareMaterialDiagnostic(LocatedMaterialBinding binding, Button action,
        MaterialDiagnosticMode mode = MaterialDiagnosticMode.BaseColor)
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
        string[] paths = mode switch
        {
            MaterialDiagnosticMode.NormalRoughness => [stem + "-shaded.png", stem + "-shading-normal.png", stem + "-roughness.png"],
            MaterialDiagnosticMode.MetallicEnvironment => [stem + "-normal.png", stem + "-without-specular.png", stem + "-metallic.png"],
            _ => [stem + "-normal.png", stem + "-base-color.png"]
        };
        action.IsEnabled = false;
        _editLine.Text = "Capturing the settled material binding…";
        if (mode == MaterialDiagnosticMode.MetallicEnvironment)
            worker.CaptureMetallicEnvironmentDiagnostic(binding, bookmark.View, paths[0], paths[1], paths[2], (set, message) =>
                Show(set is null ? null : images => BuildMetallicEnvironmentDiagnostic(binding, bookmark.View, set, images), message));
        else if (mode == MaterialDiagnosticMode.NormalRoughness)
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

    private static Window BuildMetallicEnvironmentDiagnostic(LocatedMaterialBinding binding, ViewportObservation view,
        MetallicEnvironmentDiagnosticTriplet set, Bitmap[] images)
    {
        var identity = EditorVisuals.Secondary($"{binding.Name} · {MaterialBindingPick.Slot} · {set.Target.Material}");
        var bindingIds = EditorVisuals.Secondary($"Node {set.Target.Entity} · Mesh {set.Target.Mesh}");
        var inputs = EditorVisuals.Secondary(FormattableString.Invariant(
            $"Metallic factor {set.MetallicFactor:G4} · {(set.PackedMap is { } map ? "Linear B × factor · " + map : "Factor only")}"));
        var state = set.UsesEnvironmentSpecular
            ? $"Environment specular active · {set.EnvironmentAsset}"
            : $"No active environment specular for this slot. Shaded images match. Environment {set.EnvironmentAsset?.ToString() ?? "None"}.";
        var conditions = EditorVisuals.Secondary(
            $"Revision {set.Document.DocumentRevision} · Projection {set.Generation} · {view.Extent.Width} × {view.Extent.Height}\n{state}");
        var treatment = EditorVisuals.Secondary(
            "The shaded pair keeps direct highlights, diffuse lighting and camera effects. Bloom may spread a change beyond the surface. " +
            "Metallic is linear grayscale. The checkerboard marks pixels outside the isolated surface.");
        foreach (var block in new[] { identity, bindingIds, inputs, conditions, treatment }) block.TextWrapping = TextWrapping.Wrap;
        return BuildDiagnosticComparison("Metallic and Environment Specular Diagnostic",
            EditorVisuals.Stack(6, identity, bindingIds, inputs, conditions, treatment),
            ["Normal shading", "Without target environment specular", "Metallic · linear 0–1"], images,
            CheckerBackground(), diagnosticIndex: 2);
    }

    private static Window BuildDiagnosticComparison(string title, string controlLabel, StackPanel summary,
        Bitmap normal, Bitmap control) =>
        BuildDiagnosticComparison(title, summary, ["Normal shading", controlLabel], [normal, control]);

    private static Window BuildDiagnosticComparison(string title, StackPanel summary, string[] labels, Bitmap[] images,
        IBrush? diagnosticBackground = null, int diagnosticIndex = 1)
    {
        var views = images.Select(bitmap => new Image { Source = bitmap, Stretch = Stretch.Uniform, Height = 350 }).ToArray();
        var cells = views.Select((view, i) => EditorVisuals.Stack(6, EditorVisuals.Heading(labels[i]),
            new Border { Background = i == diagnosticIndex ? diagnosticBackground ?? Brushes.DimGray : Brushes.DimGray, Child = view })).ToArray();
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
