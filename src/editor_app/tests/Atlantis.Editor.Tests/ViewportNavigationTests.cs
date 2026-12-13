using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void ViewportNavigationChecks()
    {
        EditorCamera camera = new();
        var boundsLow = new Vector3(-3, -1, -0.5f);
        var boundsHigh = new Vector3(5, 1, 0.5f);
        var pivot = (boundsLow + boundsHigh) / 2;
        foreach ((int width, int height) in new[] { (1220, 680), (320, 640) })
        {
            EditorCamera? focus = NavigationFraming.Focus(camera, boundsLow, boundsHigh, width, height);
            Check(focus is not null && Vector3.Distance(focus.Pivot(), pivot) < 0.001f, "focus centers the mixed selection");
            Check(focus is not null && NavigationFraming.Projection(focus.Pose(), width, height) is CameraMatrices m &&
                CameraConvention.ProjectToNdc(m, boundsLow) is Vector2 low && MathF.Abs(low.X) < 1 &&
                CameraConvention.ProjectToNdc(m, boundsHigh) is Vector2 high && MathF.Abs(high.X) < 1,
                "both corners fit the actual aspect");
        }
        Vector3[] expected = [-Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitX, -Vector3.UnitX,
            new(0, -MathF.Sin(EditorCamera.MaxPitchRadians), -MathF.Cos(EditorCamera.MaxPitchRadians)),
            new(0, MathF.Sin(EditorCamera.MaxPitchRadians), -MathF.Cos(EditorCamera.MaxPitchRadians))];
        foreach (ViewDirection direction in Enum.GetValues<ViewDirection>())
        {
            EditorCamera? view = NavigationFraming.Direction(camera, direction, 800, 600);
            Check(view is not null && Vector3.Distance(view.Forward(), expected[(int)direction]) < 0.001f &&
                Vector3.Distance(view.Pivot(), camera.Pivot()) < 0.001f, "direction preserves pivot and canonical forward " + direction);
            view?.Orbit(4, 1);
            Check(view is not null && NavigationFraming.Projection(view.Pose(), 800, 600) is not null, "orbit after " + direction);
        }
        var point = new Vector3(15, 2, 1);
        Check(NavigationFraming.Focus(camera, point, point, 700, 400) is not null, "off-origin coincident selection");
        Check(NavigationFraming.Focus(camera, boundsLow, boundsHigh, 0, 600) is null, "collapsed viewport refused");
        Check(NavigationFraming.Focus(camera, new Vector3(-1e20f), new Vector3(1e20f), 800, 600) is null, "finite extreme clip failure");
        var extreme = new Vector3(1e20f);
        Check(NavigationFraming.Focus(camera, extreme, extreme, 800, 600) is null, "finite eye whose eye-plus-forward collapses");
        ViewportMotionAndSessionChecks();
        ViewportPickSelectionChecks();
        CameraMotionDuringClear().GetAwaiter().GetResult();
    }

    private static void ViewportMotionAndSessionChecks()
    {
        // All 7 ViewportMotion kinds match EditorCamera directly.
        static bool SameCamera(EditorCamera a, EditorCamera b) =>
            a.Pose().WorldMatrix.SequenceEqual(b.Pose().WorldMatrix) &&
            MathF.Abs(a.FlySpeed - b.FlySpeed) < 1e-6f &&
            MathF.Abs(a.PivotDistance - b.PivotDistance) < 1e-6f;

        var startPose = new CameraPose(new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 2, 3, 12, 1 }, CameraLens.Default);
        var motions = new (string Name, ViewportMotion Motion, Action<EditorCamera> Direct)[]
        {
            ("orbit", ViewportMotion.Orbit(14, -7), c => c.Orbit(14, -7)),
            ("look", ViewportMotion.Look(-9, 5), c => c.Look(-9, 5)),
            ("pan", ViewportMotion.Pan(18, -12, 720), c => c.Pan(18, -12, 720)),
            ("dolly", ViewportMotion.Dolly(2.5f), c => c.Dolly(2.5f)),
            ("dolly-drag", ViewportMotion.DollyDrag(30), c => c.DollyDrag(30)),
            ("fly", ViewportMotion.Fly(new Vector3(0.5f, -0.5f, 0.70710677f), 0.05f, true), c => c.Fly(new Vector3(0.5f, -0.5f, 0.70710677f), 0.05f, true)),
            ("fly-speed", ViewportMotion.ScaleFlySpeed(3), c => c.ScaleFlySpeed(3)),
        };
        foreach (var (name, motion, direct) in motions)
        {
            var viaMotion = new EditorCamera();
            viaMotion.SeedNavigation(startPose);
            var viaDirect = viaMotion.Copy();
            motion.Apply(viaMotion);
            direct(viaDirect);
            Check(SameCamera(viaMotion, viaDirect), "ViewportMotion." + name + " matches EditorCamera");
        }

        // ViewportNavigationSession: Left click vs drag, Alt+Left Orbit, Middle Pan, Alt+Right DollyDrag, Right Look+Fly.
        var nav = new ViewportNavigationSession();

        // Plain left click within 3px threshold triggers plain pick.
        var leftClick = nav.BeginPointer(ViewportButton.Left, 100, 100, alt: false, control: false);
        Check(leftClick.Gesture == ViewportGestureKind.LeftOrbit && !leftClick.Capture && !leftClick.CancelAltMenu, "plain left press awaits drag threshold");
        var smallMove = nav.MovePointer(102, 103, 1f, 600);
        Check(smallMove.Motion is null && !smallMove.StartCapture && !nav.IsDragging, "left move within 3px stays click");
        var leftEnd = nav.EndPointer(ViewportButton.Left);
        Check(leftEnd.TriggerPick && !leftEnd.TogglePick && !leftEnd.ReleaseCapture, "plain left release triggers single pick");

        // Ctrl+Left click within threshold triggers toggle pick.
        nav.BeginPointer(ViewportButton.Left, 50, 50, alt: false, control: true);
        var ctrlEnd = nav.EndPointer(ViewportButton.Left);
        Check(ctrlEnd.TriggerPick && ctrlEnd.TogglePick, "Ctrl+Left click triggers toggle pick");

        // Left drag beyond threshold starts capture and orbits, never picks.
        nav.BeginPointer(ViewportButton.Left, 100, 100, alt: false, control: true);
        var orbitMove = nav.MovePointer(106, 98, 2f, 600);
        Check(orbitMove.StartCapture && orbitMove.Motion is { Kind: ViewportMotionKind.Orbit, X: 12f, Y: -4f }, "left drag past threshold orbits with speed");
        var orbitEnd = nav.EndPointer(ViewportButton.Left);
        Check(orbitEnd.ReleaseCapture && !orbitEnd.TriggerPick && !orbitEnd.TogglePick, "left drag release does not pick");

        // Alt+Left immediately orbits, captures, cancels Alt menu, and does not pick even without moving.
        var altLeft = nav.BeginPointer(ViewportButton.Left, 20, 20, alt: true, control: false);
        Check(altLeft.Gesture == ViewportGestureKind.AltLeftOrbit && altLeft.Capture && altLeft.CancelAltMenu, "Alt+Left enters immediate orbit and cancels Alt menu");
        var altLeftEnd = nav.EndPointer(ViewportButton.Left);
        Check(altLeftEnd.ReleaseCapture && !altLeftEnd.TriggerPick, "Alt+Left release never triggers pick");

        // Middle drag pans using viewport height.
        var midStart = nav.BeginPointer(ViewportButton.Middle, 10, 10, alt: false, control: false);
        Check(midStart.Gesture == ViewportGestureKind.MiddlePan && midStart.Capture, "Middle press starts Pan");
        var panMove = nav.MovePointer(20, 4, 1.5f, 800);
        Check(panMove.Motion is { Kind: ViewportMotionKind.Pan, X: 15f, Y: -9f, Scalar: 800f }, "Middle move produces Pan motion");
        Check(nav.EndPointer(ViewportButton.Middle).ReleaseCapture, "Middle release ends Pan");

        // Alt+Right dollies vertically and cancels Alt menu.
        var altRight = nav.BeginPointer(ViewportButton.Right, 10, 10, alt: true, control: false);
        Check(altRight.Gesture == ViewportGestureKind.AltRightDolly && altRight.Capture && altRight.CancelAltMenu && !nav.IsFlyActive,
            "Alt+Right starts DollyDrag (not Fly)");
        var dollyDrag = nav.MovePointer(14, 22, 1f, 600);
        Check(dollyDrag.Motion is { Kind: ViewportMotionKind.DollyDrag, Y: 12f }, "Alt+Right move produces DollyDrag");
        Check(nav.EndPointer(ViewportButton.Right).ReleaseCapture, "Alt+Right release ends DollyDrag");

        // Wheel outside Fly dollies.
        var wheelDolly = nav.Wheel(2f, 0.5f);
        Check(!wheelDolly.IsFlySpeed && wheelDolly.Motion is { Kind: ViewportMotionKind.Dolly, X: 1f }, "wheel outside Fly dollies");

        // Plain Right hold enters Look+Fly; wheel scales fly speed; WASD/QE fly with clamped dt and normalized diagonal.
        Check(!nav.SetFlyKey(ViewportFlyKeys.Forward, true), "fly key down ignored when not flying");
        var rightStart = nav.BeginPointer(ViewportButton.Right, 100, 100, alt: false, control: false, shift: true);
        Check(rightStart.Gesture == ViewportGestureKind.RightLookFly && rightStart.Capture && nav.IsFlyActive, "plain Right starts Look+Fly");
        var lookMove = nav.MovePointer(108, 95, 1f, 600);
        Check(lookMove.Motion is { Kind: ViewportMotionKind.Look, X: 8f, Y: -5f }, "Right move produces Look");
        var wheelSpeed = nav.Wheel(1f, 2f);
        Check(wheelSpeed.IsFlySpeed && wheelSpeed.Motion is { Kind: ViewportMotionKind.ScaleFlySpeed, X: 1f }, "wheel during Fly scales fly speed");

        Check(nav.SetFlyKey(ViewportFlyKeys.Forward, true) && nav.SetFlyKey(ViewportFlyKeys.Right, true), "W+D recorded while flying");
        var flyDiag = nav.FlyTick(0.5, 2f); // 0.5s clamps to 0.1s * 2 = 0.2s
        Check(flyDiag is { Kind: ViewportMotionKind.Fly, Flag: true } &&
              MathF.Abs(flyDiag.Value.Scalar - 0.2f) < 1e-5f &&
              MathF.Abs(new Vector3(flyDiag.Value.X, flyDiag.Value.Y, flyDiag.Value.Z).Length() - 1f) < 1e-5f,
            "FlyTick clamps dt, normalizes diagonal direction, and preserves Shift fast flag");
        nav.SetFlyKey(ViewportFlyKeys.Forward, false);
        nav.SetFlyKey(ViewportFlyKeys.Right, false);
        Check(nav.FlyTick(0.016, 1f) is null, "releasing all fly keys yields no fly motion");

        // Cancel clears gesture and all held keys unconditionally.
        nav.SetFlyKey(ViewportFlyKeys.Up, true);
        Check(nav.Cancel() && !nav.IsActive && !nav.IsFlyActive && nav.HeldFlyKeys == ViewportFlyKeys.None,
            "Cancel resets active gesture and clears held fly keys");
    }

    private static void ViewportPickSelectionChecks()
    {
        var selection = new Selection();
        var a = new EntityGuid(Guid.Parse("11111111-1111-4111-8111-111111111111"));
        var b = new EntityGuid(Guid.Parse("22222222-2222-4222-8222-222222222222"));

        Check(ViewportPickSelection.Apply(selection, a, toggle: false) == ViewportPickOutcome.Selected && selection.Node == a,
            "plain pick selects hit");
        Check(ViewportPickSelection.Apply(selection, b, toggle: true) == ViewportPickOutcome.Toggled &&
              selection.Nodes.SequenceEqual([a, b]),
            "Ctrl+pick adds second entity");
        Check(ViewportPickSelection.Apply(selection, null, toggle: true) == ViewportPickOutcome.PreservedOnMiss &&
              selection.Nodes.SequenceEqual([a, b]),
            "Ctrl+pick miss preserves multi-selection");
        Check(ViewportPickSelection.Apply(selection, a, toggle: true) == ViewportPickOutcome.Toggled && selection.Node == b,
            "Ctrl+pick on selected entity removes it");
        Check(ViewportPickSelection.Apply(selection, null, toggle: false) == ViewportPickOutcome.Cleared && selection.Nodes.Count == 0,
            "plain pick miss clears selection");

        // 64-node cap refusal leaves existing selection intact.
        var maxNodes = Enumerable.Range(1, Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites)
            .Select(i => new EntityGuid(Guid.Parse($"00000000-0000-4000-8000-{i:x12}"))).ToArray();
        Check(selection.Set(maxNodes), "fill selection to MaxWrites");
        var extra = new EntityGuid(Guid.Parse("ffffffff-ffff-4fff-8fff-ffffffffffff"));
        ulong beforeGen = selection.Generation;
        Check(ViewportPickSelection.Apply(selection, extra, toggle: true) == ViewportPickOutcome.LimitReached &&
              selection.Nodes.Count == maxNodes.Length && selection.Generation == beforeGen,
            "Ctrl+pick beyond 64-node limit refuses without mutating selection");
    }

    private static async Task CameraMotionDuringClear()
    {
        var oldScene = new ViewportCamera(new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 15, 1 }, 1, 0.1f, 100);
        var newScene = oldScene with { WorldMatrix = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 24, 1 } };
        var clearHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var motionHeld = new TaskCompletionSource<ViewportCamera>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMotion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = Channel.CreateUnbounded<ViewportNavigationState>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var scene = AssetGuid.Parse("01090109-0010-4109-8109-000000000001");
        var info = new SessionInfo((ushort)((IPEndPoint)listener.LocalEndpoint).Port, "navigation-fixture", 1, scene);
        using var log = new EditorLog(Path.Combine(RuntimeProcess.NewWorkDirectory(), "navigation-pending.log"));
        using var worker = new EditorWorker(info, action => action(), log);
        worker.SetViewportExtent(800, 600);
        worker.NavigationChanged += state => changes.Writer.TryWrite(state);
        worker.Failed += message => changes.Writer.TryComplete(new InvalidOperationException(message));
        Task peer = Serve();
        worker.Start();
        try
        {
            await WaitState(0);
            var right = await WaitState(worker.Navigate(null, Array.Empty<HierarchyRow>(), 0, ViewDirection.Right));
            Check(right.EditorCamera is { } before && before.Forward().X < -0.99f, "establish previous Right camera");
            worker.Navigate(null, Array.Empty<HierarchyRow>(), 0, null);
            await clearHeld.Task.WaitAsync(token);

            var wheel = ViewportMotion.Dolly(1);
            var orbit = ViewportMotion.Orbit(6, -3);
            var pan = ViewportMotion.Pan(12, -4, 600);
            var look = ViewportMotion.Look(5, 2);
            var fly = ViewportMotion.Fly(Vector3.UnitZ, 0.05f, false);
            worker.QueueCameraMotion(wheel);
            worker.QueueCameraMotion(orbit);
            worker.QueueCameraMotion(pan);
            worker.QueueCameraMotion(look);
            long intent = worker.QueueCameraMotion(fly);
            releaseClear.SetResult();

            var expected = new EditorCamera();
            expected.SeedNavigation(new CameraPose(newScene.WorldMatrix.ToArray(),
                new CameraLens(newScene.FovYRadians, newScene.NearZ, newScene.FarZ)));
            wheel.Apply(expected);
            orbit.Apply(expected);
            pan.Apply(expected);
            look.Apply(expected);
            fly.Apply(expected);
            ViewportCamera sent = await motionHeld.Task.WaitAsync(token);
            Check(sent.WorldMatrix.SequenceEqual(expected.Pose().WorldMatrix),
                "wheel and orbit after delayed clear use the fresh scene camera in input order");
            Check(!changes.Reader.TryRead(out _), "motion projection stays unsettled while the next frame boundary is held");
            releaseMotion.SetResult();
            var settled = await WaitState(intent);
            Check(settled.ProjectionReady && settled.EditorCamera is { } camera &&
                  camera.Pose().WorldMatrix.SequenceEqual(expected.Pose().WorldMatrix),
                "only the settled replacement camera is published for picking");
        }
        finally
        {
            worker.Stop();
            deadline.Cancel();
            try { await peer; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task<ViewportNavigationState> WaitState(long intent)
        {
            while (true)
            {
                var state = await changes.Reader.ReadAsync(token);
                if (state.Intent == intent) return state;
            }
        }

        async Task Serve()
        {
            using var connection = await listener.AcceptTcpClientAsync(token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\n" };
            bool cleared = false;
            ViewportCamera? motion = null;
            while (await reader.ReadLineAsync(token) is string line)
            {
                JsonValue request = Json.Parse(line);
                JsonValue result;
                switch (request.Find("method")!.AsString)
                {
                    case "hello": result = JsonValue.NewObject().Set("scene", Codec.Encode(scene)); break;
                    case "connection.schema":
                    case "connection.listEntities": result = JsonValue.NewArray(); break;
                    case "authoring.applyStatus": result = Codec.Err(JsonValue.String("UnknownApply")); break;
                    case "authoring.documentState":
                        var unsupported = JsonValue.NewObject().Set("id", request.Find("id")!).Set("error",
                            JsonValue.NewObject().Set("code", JsonValue.String("BadRequest"))
                                .Set("message", JsonValue.String("unknown method authoring.documentState")));
                        await writer.WriteLineAsync(Json.Write(unsupported).AsMemory(), token);
                        continue;
                    case "authoring.document": result = JsonValue.Null(); break;
                    case "control.viewportNavigation":
                        result = Codec.Ok(Codec.Encode(new ViewportNavigation(0, cleared ? newScene : oldScene, Array.Empty<ViewportBounds>())));
                        break;
                    case "control.setViewportCamera":
                        JsonValue pose = request.Find("params")!.Find("camera")!;
                        if (pose.IsNull)
                        {
                            cleared = true;
                            clearHeld.SetResult();
                            await releaseClear.Task.WaitAsync(token);
                        }
                        else if (cleared)
                            motion = Codec.DecodeViewportCamera(pose) ?? throw new InvalidOperationException("Invalid motion pose");
                        result = JsonValue.Null();
                        break;
                    case "control.status":
                        if (motion is not null && motionHeld.TrySetResult(motion))
                            await releaseMotion.Task.WaitAsync(token);
                        result = JsonValue.NewObject().Set("paused", JsonValue.Bool(false)).Set("frame", JsonValue.Number(1UL))
                            .Set("scene", Codec.Encode(scene)).Set("sceneGeneration", JsonValue.Number(0UL));
                        break;
                    default: throw new InvalidOperationException("Unexpected navigation request " + line);
                }
                var reply = JsonValue.NewObject().Set("id", request.Find("id")!).Set("result", result);
                await writer.WriteLineAsync(Json.Write(reply).AsMemory(), token);
            }
        }
    }
}
