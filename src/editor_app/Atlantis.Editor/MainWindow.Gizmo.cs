using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private GizmoMode ModeUi => _gizmoMode.SelectedIndex switch { 1 => GizmoMode.Rotate, 2 => GizmoMode.Scale, _ => GizmoMode.Translate };

    private GizmoSpace SpaceUi => _gizmoSpace.SelectedIndex == 1 ? GizmoSpace.Local : GizmoSpace.World;

    private void SendGizmoSettings()
    {
        if (_syncingGizmoSettings) return;
        if (_selection.Nodes.Count > 1) CancelGroupGesture();
        _worker?.SetGizmo(ModeUi, SpaceUi, _gizmoSnap.IsChecked == true, _snapSettings);
    }

    private void SetGroupControls(bool group)
    {
        if (group == _singleGizmoSettings.HasValue) return;
        _syncingGizmoSettings = true;
        try
        {
            var settings = _singleGizmoSettings ?? (_gizmoMode.SelectedIndex, _gizmoSpace.SelectedIndex, _gizmoSnap.IsChecked);
            _singleGizmoSettings = group ? settings : null;
            _gizmoMode.ItemsSource = group ? new[] { "Move", "Rotate", "Uniform scale" } : new[] { "Move", "Rotate", "Scale" };
            _gizmoMode.SelectedIndex = settings.Mode;
            _gizmoSpace.SelectedIndex = group ? 0 : settings.Space;
            _gizmoSnap.IsChecked = settings.Snap;
        }
        finally { _syncingGizmoSettings = false; }
        SyncGizmoSegments();
        SendGizmoSettings();
    }

    private bool CancelGizmoGesture()
    {
        if (!HasActiveSingleGizmo) return false;
        _gizmoGrab = null;
        _gizmoPlaneGrab = null;
        _worker?.CancelGizmoDrag();
        UpdateAddMeshButton();
        UpdateHierarchyActions();
        CancelViewportNavigation();
        _editLine.Text = "Gizmo canceled.";
        return true;
    }

    private bool CancelGroupGesture()
    {
        bool wasGrabbed = _groupGrab is not null;
        bool canceled = _worker?.CancelGroupGizmo() == true;
        _groupGrab = null;
        if (wasGrabbed) UpdateViewportNavigationActions();
        if (wasGrabbed || canceled) CancelViewportNavigation();
        if (wasGrabbed && _editLine.Text?.StartsWith("Group Gizmo", StringComparison.Ordinal) == true)
            _editLine.Text = "Group Gizmo canceled.";
        return wasGrabbed || canceled;
    }

    private bool GroupGizmoPointer(ViewportPointerEvent e)
    {
        if (_groupGrab is { } active)
        {
            if (e.Kind == ViewportPointer.RightDown)
            {
                CancelGroupGesture();
                return true;
            }
            if (e.Kind is ViewportPointer.Move or ViewportPointer.LeftUp)
            {
                var point = new Vector2(e.X, e.Y);
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                bool inside = _viewport.Window is { } w && e.X >= 0 && e.X < w.Width && e.Y >= 0 && e.Y < w.Height;
                if (active.Plane is GizmoPlaneGrab planeGrab)
                {
                    Vector2? delta = GizmoPlanar.DragDelta(planeGrab, point);
                    if (e.Kind == ViewportPointer.Move)
                    {
                        if (delta is Vector2 uv) _worker?.MoveGroupPlaneGizmo(active.Id, uv, effectiveSnap);
                    }
                    else
                    {
                        if (inside && delta is Vector2 uv) _worker?.EndGroupPlaneGizmo(active.Id, uv, effectiveSnap);
                        else _worker?.CancelGroupGizmo(active.Id);
                        _groupGrab = null;
                        UpdateViewportNavigationActions();
                    }
                }
                else if (active.Handle is GizmoGrab handle)
                {
                    float amount = Gizmo.DragAmount(active.Mode, handle, point);
                    if (e.Kind == ViewportPointer.Move) _worker?.MoveGroupGizmo(active.Id, amount, effectiveSnap);
                    else
                    {
                        if (inside) _worker?.EndGroupGizmo(active.Id, amount, effectiveSnap);
                        else _worker?.CancelGroupGizmo(active.Id);
                        _groupGrab = null;
                        UpdateViewportNavigationActions();
                    }
                }
            }
            return true;
        }
        if (e.Kind != ViewportPointer.LeftDown || _selection.Nodes.Count < 2 || HasHiddenSelection() || !_cameraInitialized ||
            _worker is not { } worker || _viewport.Window is not { Width: > 0, Height: > 0 } window ||
            _gizmoShown?.Group is not { } shown || shown.Selection != _selection.Generation ||
            shown.Mode != ModeUi || shown.Snap != (_gizmoSnap.IsChecked == true)) return false;
        if (ViewportProjection(window) is not CameraMatrices camera) return false;
        var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
        var pointer = new Vector2(e.X, e.Y);
        Vector3 pivot = shown.Placement.Pivot;
        if (shown.Mode == GizmoMode.Scale)
        {
            if (Picking.PixelOf(camera, rect, pivot) is not Vector2 center ||
                Vector2.Distance(center, pointer) > Gizmo.PickPixels) return false;
            var handle = new GizmoGrab(GizmoAxis.X, pointer,
                new GizmoHandle(center, Vector2.UnitX, center, 1), 0, false);
            CancelViewportNavigation();
            if (worker.BeginGroupGizmo(shown, handle.Axis) is long scaleId)
            {
                _groupGrab = (scaleId, shown.Mode, handle, null);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · Uniform scale";
            }
            return true;
        }
        Vector3[] axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        GizmoHandle?[]? handles = Gizmo.Handles(camera, rect, pivot, axes);
        if (handles is not null && Gizmo.Grab(handles, axes, camera, shown.Mode, pointer) is GizmoGrab grabbed)
        {
            CancelViewportNavigation();
            if (worker.BeginGroupGizmo(shown, grabbed.Axis) is long axisId)
            {
                _groupGrab = (axisId, shown.Mode, grabbed, null);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · " + shown.Mode;
            }
            return true;
        }
        if (shown.Mode == GizmoMode.Translate &&
            GizmoPlanar.Grab(camera, rect, pivot, axes, pointer) is GizmoPlaneGrab plane)
        {
            CancelViewportNavigation();
            if (worker.BeginGroupPlaneGizmo(shown, plane.Plane) is long planeId)
            {
                _groupGrab = (planeId, shown.Mode, null, plane);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · Move " + plane.Plane;
            }
            return true;
        }
        return false;
    }

    // Plan 0068 M4 (Spec 0068 R5): a press on a handle of the selected node's Gizmo grabs it -- E1's handle layout and its
    // 8-pixel pick (gizmo.h's math, ported and held by vectors) -- a move drags it (previews on the Runtime World, one
    // coalesced batch per worker turn), the release commits. Spec 0189 extends Move with XY/XZ/YZ planar handles, live
    // Ctrl snap inversion, and right-click/Esc cancellation. Returns whether it took the event.
    private bool GizmoPointer(ViewportPointerEvent e)
    {
        if (!_allowGizmoPreview) return false;
        ViewportWindow? window = _viewport.Window;
        if (e.Kind == ViewportPointer.RightDown && HasActiveSingleGizmo)
        {
            CancelGizmoGesture();
            return true;
        }
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown when _gizmoShown is { World: { } world, Availability: { } availability } && _worker is not null &&
                                               _cameraInitialized && window is { Width: > 0, Height: > 0 }:
            {
                CameraMatrices? camera = ViewportProjection(window);
                if (camera is null) return false;
                GizmoMode mode = GizmoLayout.EffectiveMode(availability, ModeUi);
                GizmoSpace space = GizmoLayout.EffectiveSpace(world, SpaceUi);
                Vector3[] directions = GizmoLayout.Directions(world, mode, space);
                var origin = new Vector3(world[12], world[13], world[14]);
                var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
                var pointer = new Vector2(e.X, e.Y);
                GizmoHandle?[]? handles = Gizmo.Handles(camera, rect, origin, directions);
                if (handles is not null && Gizmo.Grab(handles, directions, camera, mode, pointer) is GizmoGrab grab)
                {
                    _gizmoGrab = grab;
                    _gizmoPlaneGrab = null;
                    UpdateAddMeshButton();
                    UpdateHierarchyActions();
                    _gizmoGrabMode = mode;
                    CancelViewportNavigation();
                    _worker.BeginGizmoDrag(grab.Axis);
                    _inputLine = "gizmo " + mode + " " + grab.Axis;
                    return true;
                }
                if (mode == GizmoMode.Translate &&
                    GizmoPlanar.Grab(camera, rect, origin, directions, pointer) is GizmoPlaneGrab planeGrab)
                {
                    _gizmoGrab = null;
                    _gizmoPlaneGrab = planeGrab;
                    UpdateAddMeshButton();
                    UpdateHierarchyActions();
                    _gizmoGrabMode = GizmoMode.Translate;
                    CancelViewportNavigation();
                    _worker.BeginGizmoPlaneDrag(planeGrab.Plane);
                    _inputLine = "gizmo Translate " + planeGrab.Plane;
                    return true;
                }
                return false;
            }
            case ViewportPointer.Move when _gizmoPlaneGrab is { } planeGrab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                if (GizmoPlanar.DragDelta(planeGrab, new Vector2(e.X, e.Y)) is Vector2 uv)
                    _worker?.GizmoPlaneDragTo(uv, effectiveSnap, e.ArrivalTicks);
                return true;
            }
            case ViewportPointer.LeftUp when _gizmoPlaneGrab is { } planeGrab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.EndGizmoPlaneDrag(GizmoPlanar.DragDelta(planeGrab, new Vector2(e.X, e.Y)), effectiveSnap, e.ArrivalTicks);
                _gizmoPlaneGrab = null;
                UpdateAddMeshButton();
                UpdateHierarchyActions();
                return true;
            }
            case ViewportPointer.Move when _gizmoGrab is { } grab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.GizmoDragTo(Gizmo.DragAmount(_gizmoGrabMode, grab, new Vector2(e.X, e.Y)), e.ArrivalTicks, effectiveSnap);
                return true;
            }
            case ViewportPointer.LeftUp when _gizmoGrab is { } grab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.EndGizmoDrag(Gizmo.DragAmount(_gizmoGrabMode, grab, new Vector2(e.X, e.Y)), e.ArrivalTicks, effectiveSnap);
                _gizmoGrab = null;
                UpdateAddMeshButton();
                UpdateHierarchyActions();
                return true;
            }
            default:
                return false;
        }
    }

    private HierarchyRow[]? SelectedDropRows()
    {
        if (_worker is null || _referenceSessionFailed || !_reparentDocumentOpen || !_allowGizmoPreview ||
            PlaytestActive || _leaveInProgress || _recoveryDecision ||
            CurrentSceneInput() is not null || _batchDraft is not null || _axisScrub is not null ||
            HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ||
            _assetDrag is not null || _marqueeAnchor is not null || _alignmentId is not null ||
            _duplicating || _reparentPending || _siblingMovePending ||
            _selection.Nodes.Count == 0 || _selection.Nodes.Count > Doc.RequireTransformBatchRevision.MaxNodes ||
            HasHiddenSelection())
            return null;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        return rows.Length == _selection.Nodes.Count ? rows : null;
    }

    private bool DropSelectedToSurface(Action<string>? settled = null)
    {
        if (_worker is not { } worker || SelectedDropRows() is not { } rows) return false;
        worker.DropSelectionToSurface(rows, _selection.Generation, _meshDocumentLifetime, settled);
        return true;
    }

    private bool CancelAxisScrub(bool restorePreview = true)
    {
        if (_axisScrub is not { } active) return false;
        _axisScrub = null;
        bool wasDragging = active.Scrub.IsDragging;
        active.Scrub.Cancel();
        active.Pointer?.Capture(null);
        active.Display(active.Scrub.StartVector);
        if (wasDragging) _worker?.CancelLocalTransformPreview(restore: restorePreview);
        if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
        return wasDragging;
    }

    private static LocalTransform? CurrentInspectorTransform(InspectorSnapshot? snapshot)
    {
        if (snapshot is null) return null;
        Vector3? Read(string path) => snapshot.Fields.FirstOrDefault(f => f.Path == path)?.Value is PropertyValue v &&
            v.TryGetVec3(out Vector3 vec) && float.IsFinite(vec.X) && float.IsFinite(vec.Y) && float.IsFinite(vec.Z)
            ? vec : null;
        return Read(TransformAxisScrub.PositionPath) is Vector3 pos &&
               Read(TransformAxisScrub.RotationPath) is Vector3 rot &&
               Read(TransformAxisScrub.ScalePath) is Vector3 scale
            ? new LocalTransform(pos, rot, scale) : null;
    }

}
