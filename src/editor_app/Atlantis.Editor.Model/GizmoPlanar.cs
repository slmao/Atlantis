using System;
using System.Globalization;
using System.Numerics;

namespace Atlantis.Editor.Model;

/// <summary>Planar Move handle between two Gizmo axes, named by its spanning pair (Spec 0189 R1).</summary>
public enum GizmoPlane
{
    XY,
    XZ,
    YZ,
}

/// <summary>An active planar Move grab in world space with its initial ray-plane intersection.</summary>
public readonly record struct GizmoPlaneGrab(
    GizmoPlane Plane,
    Vector3 Origin,
    Vector3 AxisU,
    Vector3 AxisV,
    Vector3 Normal,
    Vector3 StartHit,
    CameraMatrices Camera,
    PixelRect Rect);

/// <summary>
/// Configurable session-scoped Snap increment presets shared by Viewport Gizmos, Group Gizmo, and Inspector
/// Transform axis drag-scrubbing (Spec 0189 R2). Defaults match <see cref="Gizmo"/>'s conformance constants.
/// </summary>
public readonly record struct GizmoSnapSettings(float Translate, float RotateDegrees, float Scale)
{
    public static readonly float[] TranslatePresets = [0.1f, 0.25f, 0.5f, 1.0f, 2.0f];
    public static readonly float[] RotateDegreesPresets = [5.0f, 15.0f, 30.0f, 45.0f, 90.0f];
    public static readonly float[] ScalePresets = [0.05f, 0.1f, 0.25f, 0.5f];

    public static readonly GizmoSnapSettings Default = new(Gizmo.TranslateSnap, 15.0f, Gizmo.ScaleSnap);

    public float RotateRadians =>
        RotateDegrees == 15.0f ? Gizmo.RotateSnapRadians : RotateDegrees * (MathF.PI / 180.0f);

    public float StepFor(GizmoMode mode) => mode switch
    {
        GizmoMode.Translate => Translate > 0.0f && float.IsFinite(Translate) ? Translate : Gizmo.TranslateSnap,
        GizmoMode.Rotate => RotateDegrees > 0.0f && float.IsFinite(RotateDegrees) ? RotateRadians : Gizmo.RotateSnapRadians,
        _ => Scale > 0.0f && float.IsFinite(Scale) ? Scale : Gizmo.ScaleSnap,
    };

    public float SnapAmount(GizmoMode mode, float amount)
    {
        float step = StepFor(mode);
        float snapped = MathF.Round(amount / step, MidpointRounding.AwayFromZero) * step;
        return mode == GizmoMode.Scale ? MathF.Max(snapped, step) : snapped;
    }

    public Vector2 SnapPlanar(Vector2 deltaUV)
    {
        float step = StepFor(GizmoMode.Translate);
        return new Vector2(
            MathF.Round(deltaUV.X / step, MidpointRounding.AwayFromZero) * step,
            MathF.Round(deltaUV.Y / step, MidpointRounding.AwayFromZero) * step);
    }

    /// <summary>Holding Ctrl during a Gizmo drag temporarily inverts the persistent Snap toggle.</summary>
    public static bool EffectiveSnap(bool toggleEnabled, bool controlHeld) => toggleEnabled ^ controlHeld;

    public string FormatSummary() => string.Create(
        CultureInfo.InvariantCulture,
        $"Move {Translate:0.##} m · Rotate {RotateDegrees:0.##}° · Scale {Scale:0.##}");
}

/// <summary>
/// UI-free Move Gizmo planar handle geometry, screen-constant projection matching viewport_overlay.slang,
/// 2D quad picking with grazing rejection, and 3D ray-plane drag solver (Spec 0189 R1).
/// </summary>
public static class GizmoPlanar
{
    public const float PlaneHandleMin = 0.22f;
    public const float PlaneHandleMax = 0.48f;
    public const float MinPlaneViewDot = 0.15f;
    public const float MinRayPlaneDot = 1e-3f;
    public const float MaxPlanarDeltaUnits = 10000.0f;

    public static readonly GizmoPlane[] AllPlanes = [GizmoPlane.XY, GizmoPlane.XZ, GizmoPlane.YZ];

    public static (GizmoAxis AxisU, GizmoAxis AxisV, GizmoAxis NormalAxis) AxesOf(GizmoPlane plane) => plane switch
    {
        GizmoPlane.XY => (GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z),
        GizmoPlane.XZ => (GizmoAxis.X, GizmoAxis.Z, GizmoAxis.Y),
        _ => (GizmoAxis.Y, GizmoAxis.Z, GizmoAxis.X),
    };

    /// <summary>
    /// World units per 1.0 anchor-local unit for an <c>OverlayAnchor(origin, Gizmo.HandlePixels)</c>, matching
    /// <c>shaders/viewport_overlay/viewport_overlay.slang::toWorld</c> exactly.
    /// </summary>
    public static float? AnchorWorldScale(CameraMatrices camera, PixelRect rect, Vector3 origin)
    {
        if (!(rect.Height > 0.0f) || !(rect.Width > 0.0f)) return null;
        float[] v = camera.View, p = camera.Projection;
        float vx = v[0] * origin.X + v[4] * origin.Y + v[8] * origin.Z + v[12];
        float vy = v[1] * origin.X + v[5] * origin.Y + v[9] * origin.Z + v[13];
        float vz = v[2] * origin.X + v[6] * origin.Y + v[10] * origin.Z + v[14];
        float vw = v[3] * origin.X + v[7] * origin.Y + v[11] * origin.Z + v[15];
        float clipW = p[3] * vx + p[7] * vy + p[11] * vz + p[15] * vw;
        if (!(clipW > 1e-6f) || !float.IsFinite(clipW)) return null;
        float projY = MathF.Abs(p[5]);
        if (!(projY > 1e-6f) || !float.IsFinite(projY)) return null;
        float scale = Gizmo.HandlePixels * (2.0f * MathF.Max(clipW, 1e-5f) / (projY * rect.Height));
        return float.IsFinite(scale) && scale > 0.0f ? scale : null;
    }

    public static (Vector3 P00, Vector3 P10, Vector3 P11, Vector3 P01)? QuadCornersWorld(
        CameraMatrices camera, PixelRect rect, Vector3 origin, Vector3[] directions, GizmoPlane plane)
    {
        if (AnchorWorldScale(camera, rect, origin) is not float scale) return null;
        var (uAxis, vAxis, _) = AxesOf(plane);
        Vector3 u = directions[(int)uAxis];
        Vector3 v = directions[(int)vAxis];
        float min = PlaneHandleMin * scale;
        float max = PlaneHandleMax * scale;
        return (
            origin + u * min + v * min,
            origin + u * max + v * min,
            origin + u * max + v * max,
            origin + u * min + v * max);
    }

    public static (Vector2 P00, Vector2 P10, Vector2 P11, Vector2 P01)? QuadCornersPixels(
        CameraMatrices camera, PixelRect rect, Vector3 origin, Vector3[] directions, GizmoPlane plane)
    {
        if (QuadCornersWorld(camera, rect, origin, directions, plane) is not var (w00, w10, w11, w01))
            return null;
        if (Picking.PixelOf(camera, rect, w00) is not Vector2 p00 ||
            Picking.PixelOf(camera, rect, w10) is not Vector2 p10 ||
            Picking.PixelOf(camera, rect, w11) is not Vector2 p11 ||
            Picking.PixelOf(camera, rect, w01) is not Vector2 p01)
            return null;
        return (p00, p10, p11, p01);
    }

    public static Vector3? IntersectRayPlane(PickRay ray, Vector3 planeOrigin, Vector3 planeNormal)
    {
        float denom = Vector3.Dot(ray.Direction, planeNormal);
        if (MathF.Abs(denom) < MinRayPlaneDot || !float.IsFinite(denom)) return null;
        float t = Vector3.Dot(planeOrigin - ray.Origin, planeNormal) / denom;
        if (!(t >= 0.0f) || !float.IsFinite(t)) return null;
        Vector3 hit = ray.Origin + ray.Direction * t;
        return IsFinite(hit) ? hit : null;
    }

    /// <summary>
    /// Hit-tests the three Move planar squares at <paramref name="origin"/>. Callers must test axis arrows via
    /// <see cref="Gizmo.Grab"/> first so axis handles retain priority within <see cref="Gizmo.PickPixels"/>.
    /// </summary>
    public static GizmoPlaneGrab? Grab(
        CameraMatrices camera, PixelRect rect, Vector3 origin, Vector3[] directions, Vector2 pointer)
    {
        if (Picking.PixelOf(camera, rect, origin) is not Vector2 center) return null;
        PickRay centerRay = Picking.RayThroughPixel(camera, rect, center.X, center.Y);
        PickRay pointerRay = Picking.RayThroughPixel(camera, rect, pointer.X, pointer.Y);

        GizmoPlaneGrab? best = null;
        float bestDepth = float.PositiveInfinity;
        foreach (GizmoPlane plane in AllPlanes)
        {
            var (uAxis, vAxis, _) = AxesOf(plane);
            Vector3 u = directions[(int)uAxis];
            Vector3 v = directions[(int)vAxis];
            float uLen = u.Length(), vLen = v.Length();
            if (!(uLen > 1e-6f) || !(vLen > 1e-6f)) continue;
            u /= uLen;
            v /= vLen;
            Vector3 normal = Vector3.Cross(u, v);
            float nLen = normal.Length();
            if (!(nLen > 1e-6f)) continue;
            normal /= nLen;

            // Skip grazing planes nearly edge-on to the camera.
            if (MathF.Abs(Vector3.Dot(normal, centerRay.Direction)) < MinPlaneViewDot) continue;

            if (QuadCornersWorld(camera, rect, origin, directions, plane) is not var (w00, w10, w11, w01))
                continue;
            if (Picking.PixelOf(camera, rect, w00) is not Vector2 p00 ||
                Picking.PixelOf(camera, rect, w10) is not Vector2 p10 ||
                Picking.PixelOf(camera, rect, w11) is not Vector2 p11 ||
                Picking.PixelOf(camera, rect, w01) is not Vector2 p01)
                continue;
            if (!PointInQuad(pointer, p00, p10, p11, p01)) continue;
            if (IntersectRayPlane(pointerRay, origin, normal) is not Vector3 startHit) continue;

            float depth = CameraConvention.ViewDepth(camera, (w00 + w11) * 0.5f);
            if (!(depth > 0.0f) || !float.IsFinite(depth)) continue;
            if (depth < bestDepth)
            {
                bestDepth = depth;
                best = new GizmoPlaneGrab(plane, origin, u, v, normal, startHit, camera, rect);
            }
        }
        return best;
    }

    /// <summary>Solves the 2D planar drag offset along <c>(AxisU, AxisV)</c> from <paramref name="grab"/> to <paramref name="pointer"/>.</summary>
    public static Vector2? DragDelta(GizmoPlaneGrab grab, Vector2 pointer)
    {
        PickRay ray = Picking.RayThroughPixel(grab.Camera, grab.Rect, pointer.X, pointer.Y);
        if (IntersectRayPlane(ray, grab.Origin, grab.Normal) is not Vector3 hit) return null;
        Vector3 delta = hit - grab.StartHit;
        float du = Vector3.Dot(delta, grab.AxisU);
        float dv = Vector3.Dot(delta, grab.AxisV);
        if (!float.IsFinite(du) || !float.IsFinite(dv) ||
            MathF.Abs(du) > MaxPlanarDeltaUnits || MathF.Abs(dv) > MaxPlanarDeltaUnits)
            return null;
        return new Vector2(du, dv);
    }

    /// <summary>Applies a planar translation <paramref name="deltaUV"/> to <paramref name="start"/> in World or Local space.</summary>
    public static float[] PlanarDragMatrix(
        float[] start, GizmoSpace space, GizmoPlane plane, Vector2 deltaUV, bool snap,
        GizmoSnapSettings? snapSettings = null)
    {
        GizmoSnapSettings settings = snapSettings ?? GizmoSnapSettings.Default;
        Vector2 d = snap ? settings.SnapPlanar(deltaUV) : deltaUV;
        var (uAxis, vAxis, _) = AxesOf(plane);
        Vector3 uDir, vDir;
        if (space == GizmoSpace.Local && Gizmo.Decompose(start) is Trs trs)
        {
            uDir = Gizmo.AxisDirection(trs, GizmoMode.Translate, GizmoSpace.Local, uAxis);
            vDir = Gizmo.AxisDirection(trs, GizmoMode.Translate, GizmoSpace.Local, vAxis);
        }
        else
        {
            uDir = WorldAxis(uAxis);
            vDir = WorldAxis(vAxis);
        }
        Vector3 offset = uDir * d.X + vDir * d.Y;
        var moved = (float[])start.Clone();
        moved[12] = start[12] + offset.X;
        moved[13] = start[13] + offset.Y;
        moved[14] = start[14] + offset.Z;
        return moved;
    }

    public static Vector3 WorldAxis(GizmoAxis axis) => axis switch
    {
        GizmoAxis.X => Vector3.UnitX,
        GizmoAxis.Y => Vector3.UnitY,
        _ => Vector3.UnitZ,
    };

    private static bool PointInQuad(Vector2 p, Vector2 a, Vector2 b, Vector2 c, Vector2 d) =>
        PointInTriangle(p, a, b, c) || PointInTriangle(p, a, c, d);

    private static bool PointInTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float d1 = Cross2(p - b, a - b);
        float d2 = Cross2(p - c, b - c);
        float d3 = Cross2(p - a, c - a);
        bool hasNeg = d1 < 0.0f || d2 < 0.0f || d3 < 0.0f;
        bool hasPos = d1 > 0.0f || d2 > 0.0f || d3 > 0.0f;
        return !(hasNeg && hasPos);
    }

    private static float Cross2(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
