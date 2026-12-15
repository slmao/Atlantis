using System;

namespace Atlantis.Editor.Model;

/// <summary>
/// Spec 0199 / ADR 0240 D1: orthogonal bitmask of active exclusive, modal, gesture,
/// document-mutating, and asset-pipeline operations in Atlantis Editor App.
/// Pure UI-free model (zero Avalonia dependency).
/// </summary>
[Flags]
public enum EditorOperation : ulong
{
    None = 0,

    // Session / Lifecycle exclusive gates
    ShuttingDown = 1UL << 0,
    LeaveInProgress = 1UL << 1,
    LeaveArmed = 1UL << 2,
    RecoveryDecision = 1UL << 3,
    SceneSwitch = 1UL << 4,
    RenderDocRestart = 1UL << 5,
    ReferenceSessionFailed = 1UL << 6,

    // Modal dialogs & interactive pick/review modes
    RecoveryWindow = 1UL << 7,
    LeaveDialog = 1UL << 8,
    MaterialWindow = 1UL << 9,
    ReferenceWindow = 1UL << 10,
    StaticGroupReviewWindow = 1UL << 11,
    RenderDocConfirmWindow = 1UL << 12,
    Playtest = 1UL << 13,
    SurfaceAlignment = 1UL << 14,
    AlignmentConfirm = 1UL << 15,
    BistroReferenceView = 1UL << 16,
    MarqueeArmed = 1UL << 17,

    // Active gestures & uncommitted input
    SingleGizmo = 1UL << 18,
    GroupGizmo = 1UL << 19,
    AxisScrub = 1UL << 20,
    HierarchyDrag = 1UL << 21,
    AssetDrag = 1UL << 22,
    AssetDragSourceRunning = 1UL << 23,
    WorkspaceSplitterDrag = 1UL << 24,
    InspectorBlurPending = 1UL << 25,
    SceneFieldEditPending = 1UL << 26,
    BatchDraft = 1UL << 27,
    SceneInputFocused = 1UL << 28,

    // Document-mutating async operations
    AddMesh = 1UL << 29,
    CreateObject = 1UL << 30,
    Duplicate = 1UL << 31,
    SavePrefab = 1UL << 32,
    Reparent = 1UL << 33,
    SiblingMove = 1UL << 34,
    AssetDrop = 1UL << 35,
    SaveAs = 1UL << 36,
    NewScene = 1UL << 37,
    PostProcessingPending = 1UL << 38,
    PlanarReflectionPending = 1UL << 39,
    VisibilityBusy = 1UL << 40,
    ReferenceBusy = 1UL << 41,
    AlignmentBusy = 1UL << 42,

    // Asset-pipeline & diagnostic async operations
    ImportPending = 1UL << 43,
    ImportRunning = 1UL << 44,
    RebuildPending = 1UL << 45,
    RebuildRunning = 1UL << 46,
    TextureImportWrite = 1UL << 47,
    RenderDocCapture = 1UL << 48,
    SelectionHistoryPending = 1UL << 49,
}

public sealed class EditorOperationLease : IDisposable
{
    private readonly EditorOperationCoordinator _owner;
    private readonly EditorOperation _operation;
    private bool _disposed;

    internal EditorOperationLease(EditorOperationCoordinator owner, EditorOperation operation)
    {
        _owner = owner;
        _operation = operation;
    }

    public EditorOperation Operation => _operation;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _owner.Set(_operation, false);
    }
}

/// <summary>
/// Single source of truth for editor mutual-exclusion, modal, gesture, and async
/// operation gating (Spec 0199 R1 / ADR 0240 D1).
/// </summary>
public sealed class EditorOperationCoordinator
{
    public const EditorOperation ModalOrLeaveMask =
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision |
        EditorOperation.RecoveryWindow |
        EditorOperation.LeaveDialog |
        EditorOperation.MaterialWindow |
        EditorOperation.ReferenceWindow;

    public const EditorOperation GizmoGestureMask =
        EditorOperation.SingleGizmo |
        EditorOperation.GroupGizmo;

    public const EditorOperation UncommittedInputMask =
        EditorOperation.InspectorBlurPending |
        EditorOperation.SceneFieldEditPending |
        EditorOperation.SceneInputFocused;

    public const EditorOperation DocumentMutationMask =
        EditorOperation.AddMesh |
        EditorOperation.CreateObject |
        EditorOperation.Duplicate |
        EditorOperation.SavePrefab |
        EditorOperation.Reparent |
        EditorOperation.SiblingMove |
        EditorOperation.AssetDrop |
        EditorOperation.SaveAs |
        EditorOperation.NewScene |
        EditorOperation.PostProcessingPending |
        EditorOperation.PlanarReflectionPending |
        EditorOperation.VisibilityBusy |
        EditorOperation.AlignmentBusy;

    public const EditorOperation AssetPipelineWriteMask =
        EditorOperation.ImportPending |
        EditorOperation.ImportRunning |
        EditorOperation.RebuildPending |
        EditorOperation.RebuildRunning |
        EditorOperation.TextureImportWrite;

    public const EditorOperation OpenSavedSceneBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.LeaveInProgress |
        EditorOperation.ReferenceSessionFailed |
        EditorOperation.RecoveryDecision |
        EditorOperation.ReferenceBusy |
        EditorOperation.SceneSwitch |
        EditorOperation.RenderDocCapture |
        EditorOperation.RenderDocRestart |
        EditorOperation.AssetDragSourceRunning |
        EditorOperation.MaterialWindow |
        EditorOperation.StaticGroupReviewWindow |
        EditorOperation.SurfaceAlignment |
        EditorOperation.AlignmentConfirm |
        DocumentMutationMask |
        AssetPipelineWriteMask;

    public const EditorOperation RenderDocCaptureBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.ReferenceSessionFailed |
        EditorOperation.Playtest |
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision |
        EditorOperation.RenderDocCapture |
        EditorOperation.RenderDocRestart |
        EditorOperation.RenderDocConfirmWindow |
        GizmoGestureMask |
        EditorOperation.AxisScrub |
        EditorOperation.SurfaceAlignment;

    public const EditorOperation ResetWorkspaceBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.WorkspaceSplitterDrag |
        EditorOperation.LeaveArmed |
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision |
        EditorOperation.SceneSwitch |
        UncommittedInputMask |
        GizmoGestureMask |
        EditorOperation.HierarchyDrag |
        EditorOperation.AssetDrag |
        EditorOperation.AssetDrop;

    public const EditorOperation SurfaceAlignmentBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.ReferenceSessionFailed |
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision |
        UncommittedInputMask |
        EditorOperation.BatchDraft |
        EditorOperation.ReferenceWindow |
        EditorOperation.ReferenceBusy |
        EditorOperation.MaterialWindow |
        GizmoGestureMask |
        EditorOperation.HierarchyDrag |
        EditorOperation.AssetDrag |
        EditorOperation.AssetDrop |
        EditorOperation.AddMesh |
        EditorOperation.CreateObject |
        EditorOperation.Duplicate |
        EditorOperation.Reparent |
        EditorOperation.SiblingMove |
        EditorOperation.BistroReferenceView |
        EditorOperation.RenderDocCapture |
        EditorOperation.RenderDocRestart |
        EditorOperation.ImportRunning |
        EditorOperation.RebuildRunning;

    public const EditorOperation ViewportInputBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision;

    public const EditorOperation SceneWriteBlockers =
        EditorOperation.ShuttingDown |
        EditorOperation.LeaveInProgress |
        EditorOperation.RecoveryDecision |
        EditorOperation.SceneSwitch |
        EditorOperation.RenderDocRestart |
        DocumentMutationMask |
        AssetPipelineWriteMask;

    public const EditorOperation DisconnectClearedMask =
        EditorOperation.AddMesh |
        EditorOperation.CreateObject |
        EditorOperation.Duplicate |
        EditorOperation.SavePrefab |
        EditorOperation.Reparent |
        EditorOperation.SiblingMove |
        EditorOperation.AssetDrop |
        EditorOperation.AssetDrag |
        EditorOperation.AssetDragSourceRunning |
        EditorOperation.SaveAs |
        EditorOperation.NewScene |
        EditorOperation.PostProcessingPending |
        EditorOperation.PlanarReflectionPending |
        EditorOperation.VisibilityBusy |
        EditorOperation.AlignmentBusy |
        EditorOperation.AlignmentConfirm |
        EditorOperation.SurfaceAlignment |
        EditorOperation.ReferenceBusy |
        EditorOperation.ImportPending |
        EditorOperation.ImportRunning |
        EditorOperation.RebuildPending |
        EditorOperation.RebuildRunning |
        EditorOperation.RenderDocCapture |
        EditorOperation.SelectionHistoryPending |
        EditorOperation.SingleGizmo |
        EditorOperation.GroupGizmo |
        EditorOperation.AxisScrub |
        EditorOperation.HierarchyDrag |
        EditorOperation.MarqueeArmed |
        EditorOperation.Playtest;

    public const EditorOperation SceneReopenClearedMask =
        DisconnectClearedMask |
        EditorOperation.BistroReferenceView |
        EditorOperation.BatchDraft;

    public EditorOperation Active { get; private set; }

    public event Action<EditorOperation>? Changed;

    public bool IsActive(EditorOperation operation) =>
        operation != EditorOperation.None && (Active & operation) == operation;

    public bool AnyActive(EditorOperation mask) =>
        (Active & mask) != EditorOperation.None;

    public void Set(EditorOperation operation, bool active)
    {
        if (operation == EditorOperation.None) return;
        EditorOperation next = active ? (Active | operation) : (Active & ~operation);
        if (next == Active) return;
        Active = next;
        Changed?.Invoke(Active);
    }

    public void Clear(EditorOperation mask)
    {
        if (mask == EditorOperation.None) return;
        EditorOperation next = Active & ~mask;
        if (next == Active) return;
        Active = next;
        Changed?.Invoke(Active);
    }

    public EditorOperationLease? TryBegin(EditorOperation operation, EditorOperation blockedBy = EditorOperation.None)
    {
        if (operation == EditorOperation.None) return null;
        if (AnyActive(operation | blockedBy)) return null;
        Set(operation, true);
        return new EditorOperationLease(this, operation);
    }

    public void ClearOnDisconnect() => Clear(DisconnectClearedMask);

    public void ClearOnSceneReopen() => Clear(SceneReopenClearedMask);

    public bool CanOpenSavedSceneHere(bool sessionReady) =>
        sessionReady && !AnyActive(OpenSavedSceneBlockers);

    public bool CanTriggerRenderDocCapture(bool sessionReady) =>
        sessionReady && !AnyActive(RenderDocCaptureBlockers);

    public bool CanResetWorkspace(bool targetSizePending = false, bool savedAttemptBusy = false) =>
        !targetSizePending && !savedAttemptBusy && !AnyActive(ResetWorkspaceBlockers);

    public bool CanStartSurfaceAlignment(bool sessionReady) =>
        sessionReady && !AnyActive(SurfaceAlignmentBlockers);

    public bool IsModalOrLeaveActive() => AnyActive(ModalOrLeaveMask);

    public bool BlocksViewportInput() => AnyActive(ViewportInputBlockers);

    public bool BlocksSceneWrites() => AnyActive(SceneWriteBlockers);

    public string? ActiveSceneEditRefusal()
    {
        if (AnyActive(GizmoGestureMask)) return "Finish the Gizmo gesture first.";
        if (AnyActive(EditorOperation.Reparent | EditorOperation.SiblingMove | EditorOperation.Duplicate |
                      EditorOperation.AddMesh | EditorOperation.HierarchyDrag | EditorOperation.CreateObject |
                      EditorOperation.SavePrefab | EditorOperation.AssetDrop))
            return "Finish the current scene edit first.";
        return null;
    }
}
