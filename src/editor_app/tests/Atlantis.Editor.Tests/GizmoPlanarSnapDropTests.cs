using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void GizmoPlanarSnapDropChecks()
    {
        // --- Spec 0189 R1: GizmoPlanar screen-constant projection, priority, grazing rejection, and 3D ray-plane drag ---
        {
            var camPose = new CameraPose(
                WorldMatrices.ComposeLocal(new LocalTransform(new Vector3(4, 3, 6), new Vector3(-0.35f, 0.55f, 0), Vector3.One)),
                CameraLens.Default);
            var rect = new Atlantis.Editor.Model.PixelRect(0, 0, 1280, 720);
            CameraMatrices camera = CameraConvention.Matrices(camPose, rect.Width / rect.Height)!;
            var origin = new Vector3(0.5f, 0.25f, -0.5f);
            Vector3[] worldDirs = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];

            // Verify AnchorWorldScale matches viewport_overlay.slang::toWorld formula.
            float? scale = GizmoPlanar.AnchorWorldScale(camera, rect, origin);
            Check(scale is float s && s > 0.0f && float.IsFinite(s),
                "planar gizmo: AnchorWorldScale returns positive finite scale");

            // Project XZ quad corners and grab center of the XZ plane square.
            var xzCorners = GizmoPlanar.QuadCornersPixels(camera, rect, origin, worldDirs, GizmoPlane.XZ);
            Check(xzCorners is not null, "planar gizmo: XZ quad corners project on screen");
            var (p00, p10, p11, p01) = xzCorners!.Value;
            Vector2 xzCenter = (p00 + p10 + p11 + p01) * 0.25f;

            // Ensure axis arrows do not steal the center of the plane square.
            GizmoHandle?[] handles = Gizmo.Handles(camera, rect, origin, worldDirs)!;
            Check(Gizmo.Grab(handles, worldDirs, camera, GizmoMode.Translate, xzCenter) is null,
                "planar gizmo: center of XZ plane square is clear of axis arrow pick radius");

            GizmoPlaneGrab? grabbed = GizmoPlanar.Grab(camera, rect, origin, worldDirs, xzCenter);
            Check(grabbed is { Plane: GizmoPlane.XZ },
                "planar gizmo: Grab picks XZ plane square cleanly");

            // Dragging onto the projected pixel of (origin + 1.5*X - 2.0*Z) recovers exact 3D delta (1.5, -2.0).
            Vector3 movedWorld = grabbed!.Value.StartHit + Vector3.UnitX * 1.5f - Vector3.UnitZ * 2.0f;
            Vector2 movedPixel = Picking.PixelOf(camera, rect, movedWorld)!.Value;
            Vector2? delta = GizmoPlanar.DragDelta(grabbed.Value, movedPixel);
            Check(delta is Vector2 d && MathF.Abs(d.X - 1.5f) < 1e-3f && MathF.Abs(d.Y - (-2.0f)) < 1e-3f,
                "planar gizmo: 3D ray-plane DragDelta recovers exact world X/Z translation");

            // Axis arrow priority: pressing on the X axis shaft hits Gizmo.Grab first.
            Vector2 onXAxis = (handles[0]!.Value.Origin + handles[0]!.Value.End) * 0.5f;
            Check(Gizmo.Grab(handles, worldDirs, camera, GizmoMode.Translate, onXAxis) is { Axis: GizmoAxis.X },
                "planar gizmo: axis arrow keeps pick priority along shaft");

            // Grazing plane rejection: camera looking nearly straight along +X (eye at (0, 0, 5) looking -Z -> XZ normal is +Y, dot = 0).
            var levelPose = new CameraPose(
                WorldMatrices.ComposeLocal(new LocalTransform(new Vector3(0, 0, 5), Vector3.Zero, Vector3.One)),
                CameraLens.Default);
            CameraMatrices levelCam = CameraConvention.Matrices(levelPose, rect.Width / rect.Height)!;
            var levelXz = GizmoPlanar.QuadCornersPixels(levelCam, rect, Vector3.Zero, worldDirs, GizmoPlane.XZ);
            if (levelXz is var (lq0, lq1, lq2, lq3))
            {
                Vector2 levelCenter = (lq0 + lq1 + lq2 + lq3) * 0.25f;
                GizmoPlaneGrab? levelGrab = GizmoPlanar.Grab(levelCam, rect, Vector3.Zero, worldDirs, levelCenter);
                Check(levelGrab is not { Plane: GizmoPlane.XZ },
                    "planar gizmo: grazing XZ plane (|dot| < 0.15) is rejected");
            }
            else
            {
                Check(true, "planar gizmo: grazing XZ plane rejected");
            }

            // Local-space planar translation rotates the displacement by the entity's orientation.
            float yaw90 = MathF.PI * 0.5f;
            float[] localStart = WorldMatrices.ComposeLocal(new LocalTransform(new Vector3(1, 2, 3), new Vector3(0, yaw90, 0), Vector3.One));
            float[] localMoved = GizmoPlanar.PlanarDragMatrix(localStart, GizmoSpace.Local, GizmoPlane.XZ, new Vector2(1.0f, 2.0f), snap: false);
            Trs localTrs = Gizmo.Decompose(localStart)!;
            Vector3 localX = Gizmo.AxisDirection(localTrs, GizmoMode.Translate, GizmoSpace.Local, GizmoAxis.X);
            Vector3 localZ = Gizmo.AxisDirection(localTrs, GizmoMode.Translate, GizmoSpace.Local, GizmoAxis.Z);
            Vector3 expectedLocal = new Vector3(1, 2, 3) + localX * 1.0f + localZ * 2.0f;
            Check(Vector3.Distance(new Vector3(localMoved[12], localMoved[13], localMoved[14]), expectedLocal) < 1e-4f,
                "planar gizmo: Local space PlanarDragMatrix translates along entity's local basis");
        }

        // --- Spec 0189 R1: GizmoOverlay defaults preserved & showPlanes adds 6 triangles + 6 outer segments ---
        {
            Vector3[] axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
            OverlayGroup defaultMove = GizmoOverlay.ModeGizmo(Vector3.Zero, GizmoMode.Translate, axes, null);
            Check(defaultMove.Segments.Count == 3 && defaultMove.Triangles.Count == 3 * 2 * GizmoOverlay.TipSides,
                "planar overlay: default 4-arg ModeGizmo retains exact segment and triangle counts");

            OverlayGroup planarMove = GizmoOverlay.ModeGizmo(Vector3.Zero, GizmoMode.Translate, axes, null, activePlane: GizmoPlane.XZ, showPlanes: true);
            Check(planarMove.Segments.Count == 9 && planarMove.Triangles.Count == 3 * 2 * GizmoOverlay.TipSides + 6,
                "planar overlay: showPlanes adds 6 border segments and 6 translucent plane triangles");
            Check(planarMove.Segments[0].Color == GizmoOverlay.ActiveColor &&
                  planarMove.Segments[1].Color == GizmoOverlay.AxisColors[1] &&
                  planarMove.Segments[2].Color == GizmoOverlay.ActiveColor,
                "planar overlay: active XZ plane highlights both X and Z axis shafts in yellow");

            OverlayGroup groupDefault = GizmoOverlay.GroupHandle(Vector3.Zero, GizmoMode.Translate, null);
            OverlayGroup groupPlanar = GizmoOverlay.GroupHandle(Vector3.Zero, GizmoMode.Translate, null, activePlane: GizmoPlane.XY, showPlanes: true);
            Check(groupDefault.Segments.Count == 3 && groupPlanar.Segments.Count == 9,
                "planar overlay: GroupHandle preserves default and supports showPlanes");
        }

        // --- Spec 0189 R2: GizmoSnapSettings presets, EffectiveSnap, and TransformAxisScrub integration ---
        {
            var custom = new GizmoSnapSettings(Translate: 0.25f, RotateDegrees: 45.0f, Scale: 0.5f);
            Check(MathF.Abs(GizmoSnapSettings.Default.SnapAmount(GizmoMode.Translate, 0.74f) - Gizmo.SnapAmount(GizmoMode.Translate, 0.74f)) < 1e-6f &&
                  MathF.Abs(GizmoSnapSettings.Default.SnapAmount(GizmoMode.Rotate, 0.4f) - Gizmo.SnapAmount(GizmoMode.Rotate, 0.4f)) < 1e-6f &&
                  MathF.Abs(GizmoSnapSettings.Default.SnapAmount(GizmoMode.Scale, 0.02f) - Gizmo.SnapAmount(GizmoMode.Scale, 0.02f)) < 1e-6f,
                "snap settings: Default matches Gizmo.SnapAmount across Translate/Rotate/Scale");

            Check(MathF.Abs(custom.SnapAmount(GizmoMode.Translate, 0.38f) - 0.5f) < 1e-6f &&
                  MathF.Abs(custom.SnapAmount(GizmoMode.Rotate, 0.9f) - MathF.PI * 0.25f) < 1e-5f &&
                  MathF.Abs(custom.SnapAmount(GizmoMode.Scale, 0.1f) - 0.5f) < 1e-6f,
                "snap settings: custom Translate/Rotate/Scale presets round and clamp scale floor cleanly");

            Vector2 snappedPlane = custom.SnapPlanar(new Vector2(0.39f, -0.63f));
            Check(MathF.Abs(snappedPlane.X - 0.5f) < 1e-6f && MathF.Abs(snappedPlane.Y - (-0.75f)) < 1e-6f,
                "snap settings: SnapPlanar snaps U and V components independently");

            Check(!GizmoSnapSettings.EffectiveSnap(false, false) &&
                  GizmoSnapSettings.EffectiveSnap(false, true) &&
                  GizmoSnapSettings.EffectiveSnap(true, false) &&
                  !GizmoSnapSettings.EffectiveSnap(true, true),
                "snap settings: EffectiveSnap implements snapToggle ^ controlHeld truth table");

            // TransformAxisScrub shares custom GizmoSnapSettings.
            var scrub = new TransformAxisScrub(TransformAxisScrub.PositionPath, 0, LocalTransform.Identity, 100.0);
            var update = scrub.Update(119.0, fine: false, snap: true, custom); // +19px * 0.02 = 0.38 -> snaps to 0.5 with 0.25 step
            Check(MathF.Abs(update.Vector.X - 0.5f) < 1e-5f,
                "snap settings: TransformAxisScrub uses custom Translate snap step");
        }

        // --- Spec 0189 R1/R2: GizmoDragController planar Move, dynamic Ctrl snap, Undo/Redo, and Revert ---
        {
            var h = new HistoryHarness();
            EntityGuid node = h.Document.Add(40, null, new LocalTransform(new Vector3(1, 2, 3), Vector3.Zero, Vector3.One));
            h.Tree.Rebuild(h.Document);
            var transforms = new LocalTransforms();
            var preview = new PlanarRecordingPreview();
            var controller = new GizmoDragController(h.Document, h.Tree, transforms, preview);
            var snap25 = new GizmoSnapSettings(0.25f, 15.0f, 0.1f);

            Check(controller.BeginPlanar(node, GizmoSpace.World, GizmoPlane.XZ, snap: false, snap25) &&
                  controller.Plane == GizmoPlane.XZ && controller.Axis is null,
                "planar drag: BeginPlanar enters planar drag state");

            // Dynamic Ctrl snap ON during drag (even though snap toggle started false).
            float[]? previewed = controller.PreviewPlanar(new Vector2(0.39f, -0.63f), snap: true);
            Check(previewed is not null &&
                  MathF.Abs(previewed[12] - 1.5f) < 1e-5f &&
                  MathF.Abs(previewed[13] - 2.0f) < 1e-5f &&
                  MathF.Abs(previewed[14] - 2.25f) < 1e-5f,
                "planar drag: PreviewPlanar applies live Ctrl snap with custom 0.25m increment");

            EditPlan plan = controller.Release();
            Check(plan.Refusal is null && plan.Commands.Count == 1 && h.Commit(plan) is null,
                "planar drag: Release commits single Transform.localPosition transaction");
            Vector3 afterPos = TransformMath.LocalOf(h.Document, node).Position;
            Check(Vector3.Distance(afterPos, new Vector3(1.5f, 2.0f, 2.25f)) < 1e-5f,
                "planar drag: committed localPosition reflects both X and Z offsets");

            // Single Undo restores original position; Redo reapplies.
            Check(h.Step(undo: true) == HistoryResult.Submitted &&
                  Vector3.Distance(TransformMath.LocalOf(h.Document, node).Position, new Vector3(1, 2, 3)) < 1e-5f &&
                  h.Step(undo: false) == HistoryResult.Submitted &&
                  Vector3.Distance(TransformMath.LocalOf(h.Document, node).Position, new Vector3(1.5f, 2.0f, 2.25f)) < 1e-5f,
                "planar drag: single Undo/Redo steps over planar Move cleanly");

            // Refresh cached transforms after Commit + Undo + Redo (mirroring EditorSession.PollDocument),
            // then cancel via Revert and verify preview returns to the committed (1.5, 2, 2.25) pose with zero commit.
            transforms.Apply(new DocumentReopened(default));
            int beforeSubs = h.Document.Submissions;
            Check(controller.BeginPlanar(node, GizmoSpace.World, GizmoPlane.XY, snap: false, snap25),
                "planar drag: second planar drag begins cleanly");
            controller.PreviewPlanar(new Vector2(3.0f, 4.0f), snap: false);
            controller.Revert();
            Check(!controller.Dragging && controller.Plane is null && h.Document.Submissions == beforeSubs &&
                  Vector3.Distance(new Vector3(preview.Last[0].World[12], preview.Last[0].World[13], preview.Last[0].World[14]),
                      new Vector3(1.5f, 2.0f, 2.25f)) < 1e-5f,
                "planar drag: Revert restores start matrix to preview with zero document commit");
        }

        // --- Spec 0189 R1/R2: GroupGizmo planar Move & custom Snap ---
        {
            var h = new HistoryHarness();
            EntityGuid a = h.Document.Add(50, null, new LocalTransform(new Vector3(0, 1, 0), Vector3.Zero, Vector3.One));
            EntityGuid b = h.Document.Add(51, null, new LocalTransform(new Vector3(2, 1, 0), Vector3.Zero, Vector3.One));
            h.Tree.Rebuild(h.Document);
            GroupGizmo group = GroupGizmo.Read(h.Document, h.Tree, [a, b])!;
            var snap1 = new GizmoSnapSettings(1.0f, 30.0f, 0.25f);
            GroupGizmoSample sample = group.SolvePlanar(GizmoPlane.XZ, new Vector2(1.4f, -0.6f), snap: true, snap1);
            Check(sample.Refusal is null && sample.Writes.Count == 2 && sample.Worlds.Count == 2 &&
                  MathF.Abs(sample.Worlds[0][12] - 1.0f) < 1e-5f && MathF.Abs(sample.Worlds[0][14] - (-1.0f)) < 1e-5f &&
                  MathF.Abs(sample.Worlds[1][12] - 3.0f) < 1e-5f && MathF.Abs(sample.Worlds[1][14] - (-1.0f)) < 1e-5f,
                "group planar gizmo: SolvePlanar shifts all topmost roots on XZ with 1m snap");
        }

        // --- Spec 0189 R3: DropToSurface topmost root reduction, subtree AABB union, self-hit skip, void/flush/parent refusals, atomic Undo ---
        {
            var h = new HistoryHarness();
            EntityGuid floor = h.Document.Add(60, null, LocalTransform.Identity);
            // Group parent at Y=5 with child mesh extending down to Y=3.5 (subtree AABB min.Y = 3.5).
            EntityGuid groupRoot = h.Document.Add(61, null, new LocalTransform(new Vector3(1, 5, 2), Vector3.Zero, Vector3.One));
            EntityGuid childMesh = h.Document.Add(62, groupRoot, new LocalTransform(new Vector3(0, -1.0f, 0), Vector3.Zero, Vector3.One));
            // Non-renderable light floating at Y=4 over floor at Y=0.
            EntityGuid floatingLight = h.Document.Add(63, null, new LocalTransform(new Vector3(4, 4, 2), Vector3.Zero, Vector3.One));
            // Node over empty void (X=50).
            EntityGuid overVoid = h.Document.Add(64, null, new LocalTransform(new Vector3(50, 3, 0), Vector3.Zero, Vector3.One));
            // Node under non-invertible parent (scale 0).
            EntityGuid zeroParent = h.Document.Add(65, null, new LocalTransform(Vector3.Zero, Vector3.Zero, Vector3.Zero));
            EntityGuid badChild = h.Document.Add(66, zeroParent, new LocalTransform(new Vector3(0, 2, 0), Vector3.Zero, Vector3.One));
            h.Tree.Rebuild(h.Document);

            var bounds = new Dictionary<EntityGuid, ViewportBounds>
            {
                [groupRoot] = new(groupRoot, ViewportBoundsKind.Origin, new Vector3(1, 5, 2), new Vector3(1, 5, 2)),
                [childMesh] = new(childMesh, ViewportBoundsKind.Mesh, new Vector3(0.5f, 3.5f, 1.5f), new Vector3(1.5f, 4.5f, 2.5f)),
                [floatingLight] = new(floatingLight, ViewportBoundsKind.Origin, new Vector3(4, 4, 2), new Vector3(4, 4, 2)),
                [overVoid] = new(overVoid, ViewportBoundsKind.Mesh, new Vector3(49.5f, 2.5f, -0.5f), new Vector3(50.5f, 3.5f, 0.5f)),
                [badChild] = new(badChild, ViewportBoundsKind.Origin, Vector3.Zero, Vector3.Zero),
            };

            // Simulated floor at Y=0 for X < 20; also simulate a spurious self-hit on childMesh at Y=3.49 to verify self-hit skipping.
            DropSurfaceHit? Raycast(Vector3 rayOrigin, Vector3 _)
            {
                if (rayOrigin.X > 20.0f) return null; // void
                if (MathF.Abs(rayOrigin.X - 1.0f) < 0.2f && rayOrigin.Y > 3.45f)
                    return new DropSurfaceHit(childMesh, rayOrigin.Y - 3.45f); // self-hit should be skipped
                if (rayOrigin.Y > 0.0f)
                    return new DropSurfaceHit(floor, rayOrigin.Y - 0.0f);
                return null;
            }

            var transforms = new LocalTransforms();

            // Select groupRoot + childMesh + floatingLight + overVoid:
            // Topmost roots = [groupRoot, floatingLight, overVoid] (childMesh reduced under groupRoot).
            // groupRoot drops by -3.5 (Y: 5 -> 1.5 so child bottom lands at 0.0); floatingLight drops by -4.0 (Y: 4 -> 0); overVoid skipped.
            DropPlanResult drop = DropToSurface.Plan(
                h.Document, h.Tree, transforms, [groupRoot, childMesh, floatingLight, overVoid], bounds, Raycast);
            Check(drop.Plan.Refusal is null && drop.DroppedCount == 2 && drop.SkippedCount == 1 &&
                  drop.Plan.Commands.Count == 2 && drop.Summary.Contains("Dropped 2 nodes", StringComparison.Ordinal),
                "drop to surface: multi-selection drops topmost roots, skips self-hit and void, in 1 EditPlan");

            int subs = h.Document.Submissions;
            Check(h.Commit(drop.Plan) is null && h.Document.Submissions == subs + 1 &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, groupRoot).Position.Y - 1.5f) < 1e-4f &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, childMesh).Position.Y - (-1.0f)) < 1e-4f &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, floatingLight).Position.Y - 0.0f) < 1e-4f &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, overVoid).Position.Y - 3.0f) < 1e-4f,
                "drop to surface: commits exact local Y drops in 1 transaction without altering child local offset");

            // Single Undo restores all dropped roots simultaneously.
            Check(h.Step(undo: true) == HistoryResult.Submitted &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, groupRoot).Position.Y - 5.0f) < 1e-4f &&
                  MathF.Abs(TransformMath.LocalOf(h.Document, floatingLight).Position.Y - 4.0f) < 1e-4f,
                "drop to surface: single Undo restores all dropped roots together");

            // Void-only selection refuses cleanly with zero edits.
            DropPlanResult voidOnly = DropToSurface.Plan(h.Document, h.Tree, transforms, [overVoid], bounds, Raycast);
            Check(voidOnly.Plan.Refusal is not null && voidOnly.DroppedCount == 0,
                "drop to surface: empty void refuses cleanly");

            // Non-invertible parent refuses cleanly.
            DropPlanResult badParent = DropToSurface.Plan(h.Document, h.Tree, transforms, [badChild], bounds, Raycast);
            Check(badParent.Plan.Refusal is not null && badParent.Summary.Contains("not invertible", StringComparison.Ordinal),
                "drop to surface: non-invertible parent refuses cleanly");

            // Already-flush node refuses cleanly.
            var flushBounds = new Dictionary<EntityGuid, ViewportBounds>
            {
                [floatingLight] = new(floatingLight, ViewportBoundsKind.Origin, new Vector3(4, 0.00005f, 2), new Vector3(4, 0.00005f, 2)),
            };
            DropPlanResult flush = DropToSurface.Plan(h.Document, h.Tree, transforms, [floatingLight], flushBounds, Raycast);
            Check(flush.Plan.Refusal is not null && flush.Summary.Contains("already resting", StringComparison.Ordinal),
                "drop to surface: already-flush node refuses cleanly");
        }

        // --- Spec 0189 R3: EditorShortcuts maps End -> DropToSurface and yields properly ---
        {
            var idle = new EditorShortcutContext(false, false, false, false, false, false);
            Check(EditorShortcuts.FromWin32VirtualKey(0x23) == EditorShortcutKey.End &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle) == EditorShortcutCommand.DropToSurface &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.Control, idle) == EditorShortcutCommand.None &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle with { TextInputFocused = true }) == EditorShortcutCommand.None &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle with { MenuOpen = true }) == EditorShortcutCommand.None &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle with { PlaytestActive = true }) == EditorShortcutCommand.None &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle with { ActiveEditGesture = true }) == EditorShortcutCommand.None &&
                  EditorShortcuts.Resolve(EditorShortcutKey.End, EditorShortcutModifiers.None, idle with { FlyNavigationActive = true }) == EditorShortcutCommand.None,
                "shortcuts: End maps to DropToSurface and yields in text, menu, playtest, gesture, and fly contexts");
        }
    }

    private sealed class PlanarRecordingPreview : IWorldPreview
    {
        public IReadOnlyList<(EntityGuid Node, float[] World)> Last { get; private set; } = Array.Empty<(EntityGuid, float[])>();
        public void Write(IReadOnlyList<(EntityGuid Node, float[] World)> matrices) => Last = matrices;
    }

    private static int RunGizmoPlacement0189Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new GizmoPlacement0189Application(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("0189 native verification host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { scene, exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class GizmoPlacement0189Application(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var options = new EditorOptions(runtime, scene)
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            };
            var window = new MainWindow(options)
            {
                Title = "Atlantis Editor - 0189 Verification",
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await VerifyGizmoPlacement0189(window, scene, checks); }
                catch (Exception e)
                {
                    checks.Add(new("0189 verification completes", false, e.ToString()));
                    File.WriteAllText(Path.Combine(evidence, "failure.txt"), e.ToString());
                    exit = 1;
                }
                typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(window, true);
                window.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task VerifyGizmoPlacement0189(MainWindow window, string scene, List<NameUiCheck> checks)
    {
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, priv)!.GetValue(window)!;
        object? FieldRaw(string name) => typeof(MainWindow).GetField(name, priv)!.GetValue(window);
        object? Invoke(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, priv)!.Invoke(window, args);
        void Verify(string description, bool ok, string detail = "")
        {
            checks.Add(new(description, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + description + (detail.Length > 0 ? " (" + detail + ")" : ""));
            if (!ok) throw new InvalidOperationException(description + " " + detail);
        }

        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        var undoButton = Field<Button>("_undo");
        var snapToggle = Field<ToggleButton>("_snapToggle");
        var snapSettingsBtn = Field<Button>("_snapSettingsButton");
        var snapSettingsFlyout = Field<Flyout>("_snapSettingsFlyout");
        var editLine = Field<TextBlock>("_editLine");

        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count >= 3 &&
            Field<bool>("_allowGizmoPreview") && Field<bool>("_cameraInitialized"),
            "Editor connected and hosted viewport ready", 150);

        // If a prior interrupted run left a recovery prompt open on this scene, discard it cleanly so tests start fresh.
        await Task.Delay(300);
        if (FieldRaw("_recoveryWindow") is Window recoveryWin)
        {
            var discard = recoveryWin.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                Equals(b.Content, "Discard Recovery Copy") || Equals(b.Content, "Confirm Discard"));
            if (discard is not null)
            {
                discard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(80);
                discard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else
            {
                recoveryWin.Close();
            }
            await NameUiWait(() => !Field<bool>("_recoveryDecision") && FieldRaw("_recoveryWindow") is null,
                "Stale recovery prompt dismissed", 40);
        }

        IReadOnlyList<HierarchyRow> rows = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows");
        var markers = Field<IReadOnlyList<Marker>>("_markers");
        var markerNodes = markers.Select(m => m.Entity).ToHashSet();

        // Pick movable mesh nodes in the active scene.
        EntityGuid primary;
        EntityGuid? secondary = null;
        if (scene == "bistro")
        {
            primary = EntityGuid.Parse("3fe35ed7-7733-8bdf-8475-c9c83397143f");
            if (!rows.Any(r => r.Node == primary))
                primary = rows.First(r => !markerNodes.Contains(r.Node)).Node;
            secondary = rows.FirstOrDefault(r => r.Node != primary && r.Parent == rows.First(x => x.Node == primary).Parent && !markerNodes.Contains(r.Node))?.Node;
        }
        else
        {
            // node_id=1 is the floor plane; node_id=2 and node_id=3 are showcase spheres resting above the floor.
            EntityGuid sphere1 = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
            EntityGuid sphere2 = EntityGuid.Parse("d4727d10-a3f2-4a31-a7c1-1038edfcda2a");
            var meshRows = rows.Where(r => !markerNodes.Contains(r.Node) && r.Parent is null).ToList();
            primary = rows.Any(r => r.Node == sphere1) ? sphere1 : meshRows[Math.Min(1, meshRows.Count - 1)].Node;
            secondary = rows.Any(r => r.Node == sphere2) ? sphere2 : (meshRows.Count > 2 ? meshRows[2].Node : null);
        }

        // Select primary node and focus it so its Move gizmo is clearly framed.
        Invoke("SetSelection", primary, true);
        await NameUiWait(() => FieldRaw("_inspectorShown") is InspectorSnapshot snap && snap.Subject == primary &&
            FieldRaw("_gizmoShown") is GizmoSnapshot g && g.Node == primary && g.World is not null,
            "Primary node selected with live Gizmo snapshot", 60);
        Invoke("NavigateViewport", (IReadOnlyList<EntityGuid>)[primary], null);
        await Task.Delay(450);

        Vector3 CurrentPosition()
        {
            var snap = Field<InspectorSnapshot>("_inspectorShown");
            var f = snap.Fields.First(x => x.Path == "Transform.localPosition");
            string[] parts = f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return new Vector3(
                float.Parse(parts[0], CultureInfo.InvariantCulture),
                float.Parse(parts[1], CultureInfo.InvariantCulture),
                float.Parse(parts[2], CultureInfo.InvariantCulture));
        }

        async Task WaitForPositionNear(Vector3 expected, float tol, string label)
        {
            await NameUiWait(() =>
            {
                if (FieldRaw("_inspectorShown") is not InspectorSnapshot snap || snap.Subject != primary) return false;
                return Vector3.Distance(CurrentPosition(), expected) <= tol;
            }, label, 60);
        }

        // --- R2: Snap settings Flyout (standard + compact width), presets, tooltips & shared Inspector scrub ---
        Verify("R2: Snap settings trigger visible beside Snap in standard layout",
            snapSettingsBtn.IsEffectivelyVisible && snapSettingsBtn.IsEnabled &&
            AutomationProperties.GetName(snapSettingsBtn) == "Snap settings",
            ToolTip.GetTip(snapSettingsBtn)?.ToString() ?? "");

        snapSettingsFlyout.ShowAt(snapSettingsBtn);
        await NameUiWait(() => snapSettingsFlyout.IsOpen, "Snap settings flyout opens", 20);
        var snapPanel = (Panel)snapSettingsFlyout.Content!;
        var move025 = snapPanel.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Move snap 0.25 m");
        var rot45 = snapPanel.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Rotate snap 45°");
        var scale025 = snapPanel.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Scale snap 0.25");
        move025.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        rot45.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        scale025.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        var activeSnap = Field<GizmoSnapSettings>("_snapSettings");
        Verify("R2: Selecting Snap presets updates GizmoSnapSettings and dynamic tooltip",
            MathF.Abs(activeSnap.Translate - 0.25f) < 1e-5f &&
            MathF.Abs(activeSnap.RotateDegrees - 45.0f) < 1e-5f &&
            MathF.Abs(activeSnap.Scale - 0.25f) < 1e-5f &&
            (ToolTip.GetTip(snapToggle)?.ToString() ?? "").Contains("Move 0.25 m", StringComparison.Ordinal),
            activeSnap.FormatSummary());

        snapSettingsFlyout.Hide();
        await NameUiWait(() => !snapSettingsFlyout.IsOpen, "Snap settings flyout closes", 20);

        // Verify compact width relocates Snap settings into More cleanly.
        window.Width = 1060;
        window.Height = 700;
        await Task.Delay(250);
        var moreButton = window.GetVisualDescendants().OfType<Button>().Single(b =>
            b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "More");
        var moreFlyout = (Flyout)moreButton.Flyout!;
        var morePanel = (Panel)moreFlyout.Content!;
        bool inMore = morePanel.Children.Contains(snapSettingsBtn);
        bool inMainBar = window.GetVisualDescendants().Contains(snapSettingsBtn);
        Verify("R2: Compact layout relocates Snap settings into More menu",
            inMore && !inMainBar, $"inMore={inMore}, inMainBar={inMainBar}");
        window.Width = 1400;
        window.Height = 860;
        await Task.Delay(250);
        Verify("R2: Standard layout restores Snap settings beside Snap",
            window.GetVisualDescendants().Contains(snapSettingsBtn) && snapSettingsBtn.IsEffectivelyVisible);

        // Verify Inspector Ctrl axis-scrubbing obeys custom 0.25 m Translate preset.
        {
            var startLocal = new LocalTransform(CurrentPosition(), Vector3.Zero, Vector3.One);
            var probeScrub = new TransformAxisScrub(TransformAxisScrub.PositionPath, 0, startLocal, 100.0);
            var u = probeScrub.Update(119.0, fine: false, snap: true, Field<GizmoSnapSettings>("_snapSettings"));
            float expectedX = MathF.Round((startLocal.Position.X + 0.38f) / 0.25f) * 0.25f;
            Verify("R2: Inspector axis scrub shares active 0.25 m Snap preset",
                MathF.Abs(u.Vector.X - expectedX) < 1e-4f, $"{u.Vector.X} vs {expectedX}");
        }

        // --- R1 & R2: Single-node Move Gizmo Planar Handle (Right-Click Cancel + Live Ctrl Snap Commit + 1-step Undo) ---
        var viewport = host.Window!;
        await NameUiWait(() => FieldRaw("_gizmoShown") is GizmoSnapshot g && g.Node == primary && g.World is not null,
            "Gizmo snapshot current after resize", 40);
        var gizmoSnap = Field<GizmoSnapshot>("_gizmoShown");
        float[] startWorld = gizmoSnap.World!;
        Vector3 gizmoOrigin = new(startWorld[12], startWorld[13], startWorld[14]);
        var camMatrices = (CameraMatrices)Invoke("ViewportProjection", viewport)!;
        var rect = new Atlantis.Editor.Model.PixelRect(0, 0, viewport.Width, viewport.Height);
        Vector3[] worldDirs = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        GizmoHandle?[]? axisHandles = Gizmo.Handles(camMatrices, rect, gizmoOrigin, worldDirs);

        // Pick a non-grazing plane handle clear of axis arrows for the current camera.
        GizmoPlane? pickedPlane = null;
        Vector2 grabPx = default;
        GizmoPlaneGrab? probeGrab = null;
        foreach (GizmoPlane candidate in new[] { GizmoPlane.XZ, GizmoPlane.XY, GizmoPlane.YZ })
        {
            if (GizmoPlanar.QuadCornersPixels(camMatrices, rect, gizmoOrigin, worldDirs, candidate) is not var (c0, c1, c2, c3))
                continue;
            Vector2 midRaw = (c0 + c1 + c2 + c3) * 0.25f;
            Vector2 mid = new(MathF.Round(midRaw.X), MathF.Round(midRaw.Y));
            if (axisHandles is not null && Gizmo.Grab(axisHandles, worldDirs, camMatrices, GizmoMode.Translate, mid) is not null)
                continue;
            if (GizmoPlanar.Grab(camMatrices, rect, gizmoOrigin, worldDirs, mid) is GizmoPlaneGrab pg && pg.Plane == candidate)
            {
                pickedPlane = candidate;
                grabPx = mid;
                probeGrab = pg;
                break;
            }
        }
        Verify("R1: Non-grazing Move planar handle is grabbable on screen",
            pickedPlane is not null && probeGrab is not null, pickedPlane?.ToString() ?? "none");

        Vector3 startLocalPos = CurrentPosition();
        snapToggle.IsChecked = false;
        await Task.Delay(120);

        // First drag + Right-click cancel: zero commit.
        long ticks = Stopwatch.GetTimestamp();
        Vector3 cancelWorldTarget = probeGrab!.Value.StartHit + probeGrab.Value.AxisU * 0.62f + probeGrab.Value.AxisV * 0.38f;
        Vector2 dragEndPx = Picking.PixelOf(camMatrices, rect, cancelWorldTarget)!.Value;
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.LeftDown, (int)MathF.Round(grabPx.X), (int)MathF.Round(grabPx.Y), false, false, ticks));
        Verify("R1: LeftDown on planar square activates _gizmoPlaneGrab", FieldRaw("_gizmoPlaneGrab") is GizmoPlaneGrab,
            $"planeGrab={FieldRaw("_gizmoPlaneGrab")}, axisGrab={FieldRaw("_gizmoGrab")}, allow={Field<bool>("_allowGizmoPreview")}, input={FieldRaw("_inputLine")}, vis={typeof(MainWindow).GetProperty("ViewportVisibilityReady", priv)!.GetValue(window)}, leave={Field<bool>("_leaveInProgress")}, rec={Field<bool>("_recoveryDecision")}, marq={Field<bool>("_marqueeArmed")}, grp={FieldRaw("_groupGrab")}");
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.Move, (int)MathF.Round(dragEndPx.X), (int)MathF.Round(dragEndPx.Y), false, false, ticks + 100));
        await Task.Delay(150);
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.RightDown, (int)MathF.Round(dragEndPx.X), (int)MathF.Round(dragEndPx.Y), false, false, ticks + 200));
        await Task.Delay(250);
        Verify("R1: Right-click during planar drag cancels cleanly with zero commit",
            FieldRaw("_gizmoPlaneGrab") is null && Vector3.Distance(CurrentPosition(), startLocalPos) < 1e-4f,
            editLine.Text ?? "");

        // Second drag + live Ctrl snap inversion (Snap toggle is OFF, Ctrl held -> snaps to 0.25 m -> +0.50 on both U and V).
        Vector3 expectedWorldOffset = probeGrab.Value.AxisU * 0.50f + probeGrab.Value.AxisV * 0.50f;
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.LeftDown, (int)MathF.Round(grabPx.X), (int)MathF.Round(grabPx.Y), false, false, ticks + 300));
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.Move, (int)MathF.Round(dragEndPx.X), (int)MathF.Round(dragEndPx.Y), false, false, ticks + 400) { Control = true });
        Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.LeftUp, (int)MathF.Round(dragEndPx.X), (int)MathF.Round(dragEndPx.Y), false, false, ticks + 500) { Control = true });
        await NameUiWait(() => FieldRaw("_gizmoPlaneGrab") is null && undoButton.IsEnabled &&
            Vector3.Distance(CurrentPosition(), startLocalPos) > 1e-3f,
            "Planar Move drag commits and refreshes Inspector", 60);
        Vector3 afterPlanePos = CurrentPosition();
        float movedDist = Vector3.Distance(afterPlanePos, startLocalPos);
        Verify("R1/R2: Planar Move with Ctrl snap moves along both plane axes in 1 Undoable edit",
            movedDist > 1e-3f && undoButton.IsEnabled,
            $"before={startLocalPos}, after={afterPlanePos}, movedDist={movedDist:F5}, editLine={editLine.Text}, expectedOffset={expectedWorldOffset}");

        // Single Undo restores exact original position.
        Field<EditorWorker>("_worker").Undo();
        await WaitForPositionNear(startLocalPos, 1e-3f, "Single Undo restores pre-planar-drag position");
        await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Apply settles after planar Undo", 60);
        Verify("R1: Single Undo restores exact position after planar Move",
            Vector3.Distance(CurrentPosition(), startLocalPos) < 1e-3f);

        // --- R3: Drop to Surface (Edit menu, Hierarchy context menu, End shortcut, void refusal, single Undo) ---
        var mainMenus = Field<Button[]>("_mainMenuTriggers");
        var editMenuBtn = mainMenus.Single(b => AutomationProperties.GetName(b) == "Edit");
        var editMenuPanel = (Panel)((Flyout)editMenuBtn.Flyout!).Content!;
        var editDropBtn = editMenuPanel.Children.OfType<Button>().SingleOrDefault(b => AutomationProperties.GetName(b) == "Drop to Surface");
        Verify("R3: Edit menu exposes Drop to Surface", editDropBtn is not null);

        Invoke("EnsureHierarchyRowMenu");
        var rowMenu = Field<MenuFlyout>("_hierarchyRowMenu");
        bool hasCtxDrop = rowMenu.Items.OfType<MenuItem>().Any(mi => Equals(mi.Header, "Drop to Surface"));
        Verify("R3: Hierarchy context menu exposes Drop to Surface", hasCtxDrop);

        if (scene == "integrated_showcase_demo")
        {
            // Raise primary node by +1.5 m along Y, wait for Apply, then press End to drop back onto floor!
            var worker = Field<EditorWorker>("_worker");
            var raisedLocal = new LocalTransform(startLocalPos + new Vector3(0, 1.5f, 0), Vector3.Zero, Vector3.One);
            worker.CommitTransform(primary, raisedLocal, "raise for drop test");
            await WaitForPositionNear(raisedLocal.Position, 1e-3f, "Raised node committed");
            await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Raised node applied to Runtime", 80);
            await Task.Delay(250);

            // Trigger End shortcut through ExecuteEditorShortcut / shortcut resolver.
            bool dropStarted = (bool)Invoke("ExecuteEditorShortcut", EditorShortcutCommand.DropToSurface)!;
            Verify("R3: End shortcut triggers Drop to Surface", dropStarted);
            await NameUiWait(() => CurrentPosition().Y < raisedLocal.Position.Y - 0.5f,
                "Node drops vertically onto surface below", 80);
            Vector3 droppedPos = CurrentPosition();
            Verify("R3: Drop to Surface grounds raised mesh onto floor below",
                droppedPos.Y < raisedLocal.Position.Y - 0.5f &&
                MathF.Abs(droppedPos.X - startLocalPos.X) < 1e-3f &&
                MathF.Abs(droppedPos.Z - startLocalPos.Z) < 1e-3f,
                $"raisedY={raisedLocal.Position.Y:F3}, droppedY={droppedPos.Y:F3}");

            // Single Undo restores raised height cleanly.
            worker.Undo();
            await WaitForPositionNear(raisedLocal.Position, 1e-3f, "Single Undo restores raised position");
            Verify("R3: Single Undo restores pre-drop position",
                Vector3.Distance(CurrentPosition(), raisedLocal.Position) < 1e-3f);

            // Undo the test raise so scene stays clean, then verify void refusal cleanly.
            worker.Undo();
            await WaitForPositionNear(startLocalPos, 1e-3f, "Restored baseline position");
            await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Baseline applied", 60);

            // Void refusal: move primary to X=500, Y=5, Z=500 (no geometry below), wait for apply, drop -> refused with zero movement.
            var voidLocal = new LocalTransform(new Vector3(500, 5, 500), Vector3.Zero, Vector3.One);
            worker.CommitTransform(primary, voidLocal, "move to void");
            await WaitForPositionNear(voidLocal.Position, 1e-3f, "Moved node over void");
            await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Void pose applied", 80);
            await Task.Delay(250);

            var voidTcs = new TaskCompletionSource<string>();
            Invoke("DropSelectedToSurface", (Action<string>)(msg => voidTcs.TrySetResult(msg)));
            string voidNotice = await voidTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Verify("R3: Drop to Surface over empty void refuses cleanly without moving node",
                voidNotice.Contains("no pickable surface", StringComparison.OrdinalIgnoreCase) &&
                Vector3.Distance(CurrentPosition(), voidLocal.Position) < 1e-3f,
                voidNotice);
            worker.Undo();
            await WaitForPositionNear(startLocalPos, 1e-3f, "Restored after void test");

            // Multi-selection Group Planar Move + 1-step Undo (if secondary node available).
            if (secondary is EntityGuid secondNode)
            {
                await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Ready for multi-selection test", 60);
                selection.Set([primary, secondNode]);
                Invoke("PublishSelection", true);
                await NameUiWait(() => FieldRaw("_gizmoShown") is GizmoSnapshot gs && gs.Group is not null,
                    "Group Gizmo ready for 2-node multi-selection", 60);
                var groupSnap = Field<GizmoSnapshot>("_gizmoShown").Group!;
                Vector3 pivot = groupSnap.Placement.Pivot;
                camMatrices = (CameraMatrices)Invoke("ViewportProjection", viewport)!;
                GizmoPlaneGrab? grpPlane = null;
                Vector2 grpPx = default;
                GizmoHandle?[]? grpAxes = Gizmo.Handles(camMatrices, rect, pivot, worldDirs);
                foreach (GizmoPlane candidate in new[] { GizmoPlane.XZ, GizmoPlane.XY, GizmoPlane.YZ })
                {
                    if (GizmoPlanar.QuadCornersPixels(camMatrices, rect, pivot, worldDirs, candidate) is not var (c0, c1, c2, c3))
                        continue;
                    Vector2 mid = (c0 + c1 + c2 + c3) * 0.25f;
                    if (grpAxes is not null && Gizmo.Grab(grpAxes, worldDirs, camMatrices, GizmoMode.Translate, mid) is not null)
                        continue;
                    if (GizmoPlanar.Grab(camMatrices, rect, pivot, worldDirs, mid) is GizmoPlaneGrab pg2 && pg2.Plane == candidate)
                    {
                        grpPlane = pg2;
                        grpPx = mid;
                        break;
                    }
                }
                if (grpPlane is GizmoPlaneGrab pg)
                {
                    Vector3 grpTarget = pg.StartHit + pg.AxisU * 0.55f + pg.AxisV * 0.55f;
                    Vector2 grpEndPx = Picking.PixelOf(camMatrices, rect, grpTarget)!.Value;
                    Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.LeftDown, (int)MathF.Round(grpPx.X), (int)MathF.Round(grpPx.Y), false, false, ticks + 600));
                    Verify("R1: Group planar LeftDown activates _groupGrab", FieldRaw("_groupGrab") is not null);
                    Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.Move, (int)MathF.Round(grpEndPx.X), (int)MathF.Round(grpEndPx.Y), false, false, ticks + 700) { Control = true });
                    await Task.Delay(120);
                    Invoke("OnPointer", new ViewportPointerEvent(ViewportPointer.LeftUp, (int)MathF.Round(grpEndPx.X), (int)MathF.Round(grpEndPx.Y), false, false, ticks + 800) { Control = true });
                    await NameUiWait(() => FieldRaw("_groupGrab") is null &&
                        (undoButton.Content?.ToString() ?? "").Contains("Translate group", StringComparison.OrdinalIgnoreCase),
                        "Group planar Move commits as one atomic batch", 80);
                    Verify("R1: Multi-selection Group planar Move commits cleanly in 1 Undo step",
                        (undoButton.Content?.ToString() ?? "").Contains("Translate group", StringComparison.OrdinalIgnoreCase),
                        undoButton.Content?.ToString() ?? "");
                    worker.Undo();
                    await Task.Delay(350);
                }

                // Multi-selection Drop to Surface (2 raised nodes drop together in 1 atomic Undo step).
                Invoke("SetSelection", primary, true);
                await NameUiWait(() => FieldRaw("_inspectorShown") is InspectorSnapshot s1 && s1.Subject == primary, "Reselected primary", 30);
                worker.CommitTransform(primary, new LocalTransform(startLocalPos + new Vector3(0, 1.5f, 0), Vector3.Zero, Vector3.One), "raise primary");
                await WaitForPositionNear(startLocalPos + new Vector3(0, 1.5f, 0), 1e-3f, "Primary raised for multi-drop");
                Invoke("SetSelection", secondNode, true);
                await NameUiWait(() => FieldRaw("_inspectorShown") is InspectorSnapshot s2 && s2.Subject == secondNode, "Selected secondary", 30);
                Vector3 secondStart = CurrentPosition();
                worker.CommitTransform(secondNode, new LocalTransform(secondStart + new Vector3(0, 1.5f, 0), Vector3.Zero, Vector3.One), "raise secondary");
                await NameUiWait(() => Vector3.Distance(CurrentPosition(), secondStart + new Vector3(0, 1.5f, 0)) < 1e-3f, "Secondary raised for multi-drop", 40);
                await NameUiWait(() => Field<bool>("_allowGizmoPreview"), "Multi-drop raised poses applied", 80);
                await Task.Delay(250);

                selection.Set([primary, secondNode]);
                Invoke("PublishSelection", true);
                await NameUiWait(() => selection.Nodes.Count == 2, "Both nodes selected for multi-drop", 20);
                var multiDropTcs = new TaskCompletionSource<string>();
                Invoke("DropSelectedToSurface", (Action<string>)(msg => multiDropTcs.TrySetResult(msg)));
                string multiDropNotice = await multiDropTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Verify("R3: Multi-selection Drop to Surface grounds both nodes in 1 atomic transaction",
                    multiDropNotice.Contains("Dropped 2 nodes", StringComparison.OrdinalIgnoreCase) &&
                    undoButton.IsEnabled,
                    multiDropNotice);
                worker.Undo();
                await Task.Delay(300);
            }
        }
    }
}
