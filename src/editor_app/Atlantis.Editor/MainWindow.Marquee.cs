using System;
using System.Linq;
using System.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Avalonia.Automation;
using Avalonia.Controls;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private readonly Button _boxSelect = new() { Content = "Box Select" };
    private readonly Button _marqueeCancel = new() { Content = "Cancel", IsVisible = false };
    private bool _marqueeArmed;
    private bool _marqueeSuppressLeft;
    private (int X, int Y)? _marqueeAnchor;
    private ViewportMarqueePreview? _marqueePreview;
    private MarqueeIntent? _marqueeIntent;
    private CancellationTokenSource? _marqueePending;
    private bool _marqueeApplyUnsettled;

    private void BindMarquee()
    {
        _boxSelect.Classes.Add("workspace-command");
        AutomationProperties.SetName(_boxSelect, "Box Select");
        ToolTip.SetTip(_boxSelect, "Box Select · mesh centers · includes occluded objects");
        _marqueeCancel.Classes.Add("workspace-command");
        _marqueeCancel.MinHeight = 22;
        _marqueeCancel.Height = 22;
        _marqueeCancel.Padding = new Avalonia.Thickness(8, 0);
        _marqueeCancel.Background = EditorVisuals.Raised;
        AutomationProperties.SetName(_marqueeCancel, "Cancel box select");
        _marqueeCancel.Click += (_, _) => CancelMarquee("Box selection canceled.");
        _boxSelect.Click += (_, _) =>
        {
            CloseWorkspaceMenus();
            if (CancelMarquee()) return;
            if (_worker?.SupportsMarquee != true)
            {
                ShowNavigationMessage("Box Select requires a Runtime with hosted rectangle picking.");
                return;
            }
            if (!CanUseMarquee(out var viewport) || CaptureMarqueeBasis(viewport) is not { } intent)
            {
                ShowNavigationMessage("A settled viewport with no active draft or edit gesture is required.");
                return;
            }
            _marqueeIntent = intent;
            _marqueeArmed = true;
            _boxSelect.Classes.Set("workspace-menu-open", true);
            ShowNavigationMessage("Drag a box around mesh centers. Occluded meshes can match.");
            UpdateViewportContextStrip();
        };
    }

    private bool CanUseMarquee(out ViewportWindow viewport)
    {
        viewport = _viewport.Window!;
        return _worker?.SupportsMarquee == true && !_referenceSessionFailed && _reparentDocumentOpen &&
            !_marqueeApplyUnsettled && _viewportVisibility is { Presented: true, Owner: not ViewportOwner.Other } &&
            !HierarchyNavigationProtected() && !_viewportNav.IsActive && !_glassPickArmed && !_materialPickArmed &&
            ViewportVisibilityReady && viewport is { Width: > 0, Height: > 0 } &&
            viewport.RuntimeChildHasExtent(viewport.Width, viewport.Height) && ViewportProjection(viewport) is not null;
    }

    private MarqueeIntent? CaptureMarqueeBasis(ViewportWindow viewport)
    {
        if (_worker is not { } worker || _viewportVisibility is not { } visibility) return null;
        var basis = new ViewportRectangleRequest(visibility.Stamp,
            SceneReader.ToViewportCamera(_sceneProjection ?? _camera.Pose()), (uint)viewport.Width, (uint)viewport.Height, default);
        return worker.CaptureMarqueeIntent(basis, _viewportCameraIntent, _selection.Generation);
    }

    private bool CancelMarquee(string? reason = null)
    {
        if (!_marqueeArmed && _marqueeAnchor is null && _marqueePending is null) return false;
        _marqueePending?.Cancel();
        _marqueePending?.Dispose();
        _marqueePending = null;
        _marqueeSuppressLeft |= _marqueeAnchor is not null;
        ResetMarquee();
        ShowNavigationMessage(reason);
        return true;
    }

    private void ResetMarquee()
    {
        _marqueeArmed = false;
        _marqueeIntent = null;
        _marqueeAnchor = null;
        _marqueePreview?.Dispose();
        _marqueePreview = null;
        _boxSelect.Classes.Set("workspace-menu-open", false);
        UpdateViewportContextStrip();
    }

    private bool MarqueePointer(ViewportPointerEvent input)
    {
        if (input.Kind == ViewportPointer.LeftDown) _marqueeSuppressLeft = false;
        if (_marqueeSuppressLeft && input.Kind is ViewportPointer.Move or ViewportPointer.LeftUp)
        {
            if (input.Kind == ViewportPointer.LeftUp) _marqueeSuppressLeft = false;
            return true;
        }
        if (!_marqueeArmed)
        {
            if (input.Kind is ViewportPointer.LeftDown or ViewportPointer.RightDown or ViewportPointer.MiddleDown)
                CancelMarquee();
            return false;
        }
        if (input.Kind is ViewportPointer.MiddleDown or ViewportPointer.RightDown)
            return CancelMarquee("Box selection canceled.");

        if (input.Kind == ViewportPointer.LeftDown)
        {
            if (input.Alt || input.Shift || input.Control || !CanUseMarquee(out var viewport) ||
                _marqueeIntent is not { } press || _worker?.MarqueeCurrent(press) != true ||
                !ViewportMarquee.ContainsPixel(viewport.Width, viewport.Height, input.X, input.Y))
            {
                CancelMarquee("Box selection canceled.");
                _marqueeSuppressLeft = true;
                return true;
            }
            _marqueeAnchor = (input.X, input.Y);
            ++_pickRequest;
            return true;
        }
        if (_marqueeAnchor is not { } anchor || input.Kind is not (ViewportPointer.Move or ViewportPointer.LeftUp))
            return false;

        if (!CanUseMarquee(out var window) || _marqueeIntent is not { } intent || _worker?.MarqueeCurrent(intent) != true)
        {
            CancelMarquee("The viewport changed. Arm Box Select again.");
            return true;
        }

        var box = ViewportMarquee.Clip(window.Width, window.Height, anchor.X, anchor.Y, input.X, input.Y);
        bool reached = box.HasArea && Math.Max(box.Right - box.Left, box.Bottom - box.Top) > DragThresholdPixels;
        if (input.Kind == ViewportPointer.LeftUp)
        {
            ResetMarquee();
            if (reached && ViewportMarquee.ContainsPixel(window.Width, window.Height, input.X, input.Y))
                SubmitMarquee(window, box, intent);
            else ShowNavigationMessage("Box selection canceled.");
            return true;
        }

        if (reached || _marqueePreview is not null)
        {
            if (!box.HasArea)
            {
                _marqueePreview?.Dispose();
                _marqueePreview = null;
                return true;
            }
            _marqueePreview ??= new ViewportMarqueePreview();
            if (!_marqueePreview.Show(TryGetPlatformHandle()?.Handle ?? 0, window, box))
                CancelMarquee("Could not show box preview. Arm Box Select again.");
        }
        return true;
    }

    private void SubmitMarquee(ViewportWindow viewport, ViewportMarquee box, MarqueeIntent intent)
    {
        if (_worker is not { } worker) return;
        const string expired = "The scene or viewport changed. Arm Box Select again.";
        ulong pick = _pickRequest;
        var pending = _marqueePending = new();
        var view = intent.View with { Rectangle = new((uint)box.Left, (uint)box.Top, (uint)box.Right, (uint)box.Bottom) };
        intent = intent with { View = view };
        ShowNavigationMessage("Reading mesh centers…");
        worker.PickMarquee(intent, pending.Token, (rows, error) =>
        {
            if (!ReferenceEquals(pending, _marqueePending)) return;
            _marqueePending = null;
            pending.Dispose();
            if (!ReferenceEquals(_worker, worker) || _pickRequest != pick) return;
            if (!CanUseMarquee(out var current) || !ReferenceEquals(current, viewport) ||
                !worker.MarqueeCurrent(intent) || rows is null ||
                rows.Any(row => !_hierarchyPathRows.TryGetValue(row.Node, out var known) ||
                    !ReferenceEquals(row.Identity, known.Incarnation)))
            {
                ShowNavigationMessage(error ?? expired);
                return;
            }
            ++_pickRequest;
            _selection.Set(rows.Select(row => row.Node));
            PublishSelection(scroll: false);
            ShowNavigationMessage(rows.Count == 0 ? "No mesh centers matched." : $"Selected {rows.Count} mesh nodes.");
        });
    }
}
