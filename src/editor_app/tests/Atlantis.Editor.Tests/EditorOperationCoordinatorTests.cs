using System.Collections.Generic;
using Atlantis.Editor.Model;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void EditorOperationCoordinatorChecks()
    {
        var coord = new EditorOperationCoordinator();
        var observed = new List<EditorOperation>();
        coord.Changed += state => observed.Add(state);

        Check(coord.Active == EditorOperation.None, "coordinator starts idle");
        Check(coord.CanOpenSavedSceneHere(sessionReady: true), "idle coordinator allows opening saved scene");
        Check(!coord.CanOpenSavedSceneHere(sessionReady: false), "unready session blocks opening saved scene");
        Check(coord.CanTriggerRenderDocCapture(sessionReady: true), "idle coordinator allows RenderDoc capture");
        Check(coord.CanResetWorkspace(), "idle coordinator allows workspace reset");
        Check(coord.CanStartSurfaceAlignment(sessionReady: true), "idle coordinator allows surface alignment");
        Check(!coord.IsModalOrLeaveActive(), "idle coordinator has no modal or leave active");
        Check(!coord.BlocksViewportInput(), "idle coordinator does not block viewport input");
        Check(!coord.BlocksSceneWrites(), "idle coordinator does not block scene writes");
        Check(coord.ActiveSceneEditRefusal() is null, "idle coordinator has no scene edit refusal");

        // Lease acquisition, mutual exclusion, and idempotent Dispose().
        var lease = coord.TryBegin(EditorOperation.AddMesh, EditorOperation.Duplicate);
        Check(lease is not null && coord.IsActive(EditorOperation.AddMesh), "TryBegin activates operation");
        Check(coord.TryBegin(EditorOperation.AddMesh) is null, "TryBegin rejects re-entrant same operation");
        Check(coord.TryBegin(EditorOperation.Duplicate, EditorOperation.AddMesh) is null,
            "TryBegin rejects operation blocked by active blocker");
        Check(!coord.CanOpenSavedSceneHere(sessionReady: true), "AddMesh blocks opening saved scene");
        Check(coord.BlocksSceneWrites(), "AddMesh blocks concurrent scene writes");
        Check(coord.ActiveSceneEditRefusal() == "Finish the current scene edit first.",
            "AddMesh produces canonical scene edit refusal");
        lease!.Dispose();
        lease.Dispose(); // idempotent
        Check(!coord.IsActive(EditorOperation.AddMesh), "Dispose clears operation idempotently");
        Check(observed.Count == 2, "Changed fires only on actual state transitions");

        // Verify previously-missed guard-drift gaps are now closed in CanOpenSavedSceneHere (Spec 0199 R1).
        foreach (var op in new[]
                 {
                     EditorOperation.SiblingMove,
                     EditorOperation.SurfaceAlignment,
                     EditorOperation.AlignmentBusy,
                     EditorOperation.VisibilityBusy,
                     EditorOperation.PostProcessingPending,
                     EditorOperation.PlanarReflectionPending,
                     EditorOperation.RenderDocCapture,
                     EditorOperation.RenderDocRestart,
                     EditorOperation.ImportRunning,
                     EditorOperation.RebuildPending,
                 })
        {
            coord.Set(op, true);
            Check(!coord.CanOpenSavedSceneHere(sessionReady: true), $"CanOpenSavedSceneHere blocks {op}");
            coord.Set(op, false);
        }

        // Verify previously-missed guard-drift gaps in CanStartSurfaceAlignment.
        foreach (var op in new[]
                 {
                     EditorOperation.Duplicate,
                     EditorOperation.Reparent,
                     EditorOperation.RenderDocCapture,
                     EditorOperation.ImportRunning,
                     EditorOperation.SingleGizmo,
                     EditorOperation.BatchDraft,
                 })
        {
            coord.Set(op, true);
            Check(!coord.CanStartSurfaceAlignment(sessionReady: true), $"CanStartSurfaceAlignment blocks {op}");
            coord.Set(op, false);
        }

        // Verify RenderDoc capture gating & Gizmo refusal priority.
        coord.Set(EditorOperation.Playtest, true);
        Check(!coord.CanTriggerRenderDocCapture(sessionReady: true), "Playtest blocks RenderDoc capture");
        coord.Set(EditorOperation.Playtest, false);

        coord.Set(EditorOperation.AddMesh | EditorOperation.SingleGizmo, true);
        Check(coord.ActiveSceneEditRefusal() == "Finish the Gizmo gesture first.",
            "Gizmo gesture refusal takes priority over scene edit refusal");
        coord.Clear(EditorOperation.AddMesh | EditorOperation.SingleGizmo);

        // Verify CanResetWorkspace extra parameters + coordinator bits.
        Check(!coord.CanResetWorkspace(targetSizePending: true), "pending target size blocks reset workspace");
        Check(!coord.CanResetWorkspace(savedAttemptBusy: true), "busy saved attempt blocks reset workspace");
        coord.Set(EditorOperation.WorkspaceSplitterDrag, true);
        Check(!coord.CanResetWorkspace(), "splitter drag blocks reset workspace");
        coord.Set(EditorOperation.WorkspaceSplitterDrag, false);

        // Verify ClearOnDisconnect preserves window-level lifecycle gates while clearing session-scoped ops.
        coord.Set(
            EditorOperation.ShuttingDown |
            EditorOperation.SceneSwitch |
            EditorOperation.RenderDocRestart |
            EditorOperation.AddMesh |
            EditorOperation.Duplicate |
            EditorOperation.ImportRunning |
            EditorOperation.SingleGizmo |
            EditorOperation.Playtest |
            EditorOperation.SelectionHistoryPending,
            true);
        coord.ClearOnDisconnect();
        Check(coord.IsActive(EditorOperation.ShuttingDown), "ClearOnDisconnect preserves ShuttingDown");
        Check(coord.IsActive(EditorOperation.SceneSwitch), "ClearOnDisconnect preserves SceneSwitch");
        Check(coord.IsActive(EditorOperation.RenderDocRestart), "ClearOnDisconnect preserves RenderDocRestart");
        Check(!coord.AnyActive(EditorOperation.AddMesh | EditorOperation.Duplicate | EditorOperation.ImportRunning |
                               EditorOperation.SingleGizmo | EditorOperation.Playtest |
                               EditorOperation.SelectionHistoryPending),
            "ClearOnDisconnect clears session-scoped async/gesture operations");

        // Verify ClearOnSceneReopen also clears BistroReferenceView and BatchDraft.
        coord.Set(EditorOperation.BistroReferenceView | EditorOperation.BatchDraft | EditorOperation.Reparent, true);
        coord.ClearOnSceneReopen();
        Check(!coord.AnyActive(EditorOperation.BistroReferenceView | EditorOperation.BatchDraft | EditorOperation.Reparent),
            "ClearOnSceneReopen clears document-scoped modes and drafts");
        Check(coord.IsActive(EditorOperation.ShuttingDown), "ClearOnSceneReopen preserves ShuttingDown");
    }
}
