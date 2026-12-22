using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Animation.Authoring;

public enum AnimActorKind
{
    Human = 0,
    Ai = 1,
}

public enum AnimPolicyMode
{
    ReadOnly = 0,
    ProposeOnly = 1,
    ScopedAutoApply = 2,
}

public enum AnimErrorCode
{
    None = 0,
    DocumentNotFound = 1,
    ValidationFailed = 2,
    StaleRevision = 3,
    RequestIdConflict = 4,
    ScopeDenied = 5,
    TargetLocked = 6,
    PreconditionMismatch = 7,
    ObjectNotFound = 8,
    DuplicateId = 9,
    UndoConflict = 10,
    UndoDependencyBlocked = 11,
    NothingToUndo = 12,
    NothingToRedo = 13,
    DiskModifiedExternally = 14,
    IoError = 15,
}

// Structured repairable diagnostic shared across Editor, CLI, and MCP (Spec 0271 R7).
public sealed record AnimDiagnostic(
    AnimErrorCode Code,
    string ObjectId = "",
    string Field = "",
    ulong? Tick = null,
    string? Expected = null,
    string? Actual = null,
    string? Suggestion = null,
    string Message = "");

public sealed record AnimDiffEntry(
    string ObjectId,
    string Aspect,
    string Field,
    string? OldValue,
    string? NewValue);

// Caller-supplied scope can only narrow host-granted policy (Spec 0271 R7).
public sealed class AnimScope
{
    public IReadOnlyList<string>? ParameterIds { get; init; }
    public IReadOnlyList<string>? StateIds { get; init; }
    public IReadOnlyList<string>? TransitionIds { get; init; }
    public IReadOnlyList<string>? EventIds { get; init; }
    public IReadOnlyList<string>? MaskIds { get; init; }
    public IReadOnlyList<string>? SocketIds { get; init; }
    public IReadOnlyList<string>? Fields { get; init; }

    public static AnimScope Unrestricted { get; } = new();

    public bool Allows(string aspect, string objectId, string field)
    {
        if (Fields is not null && !Fields.Contains(field, StringComparer.Ordinal)) return false;
        IReadOnlyList<string>? allowedIds = aspect switch
        {
            "parameter" => ParameterIds,
            "state" => StateIds,
            "transition" => TransitionIds,
            "event" => EventIds,
            "mask" => MaskIds,
            "socket" => SocketIds,
            _ => null,
        };
        if (allowedIds is not null && !allowedIds.Contains(objectId, StringComparer.Ordinal)) return false;

        // If caller explicitly scoped to transitions only (and not states/events), deny edits to other aspects.
        bool anyAspectFilter = ParameterIds is not null || StateIds is not null || TransitionIds is not null ||
            EventIds is not null || MaskIds is not null || SocketIds is not null;
        if (anyAspectFilter && allowedIds is null && aspect is "parameter" or "state" or "transition" or "event" or "mask" or "socket")
            return false;
        return true;
    }

    public static AnimScope Intersect(AnimScope? hostCeiling, AnimScope? requested)
    {
        if (hostCeiling is null) return requested ?? Unrestricted;
        if (requested is null) return hostCeiling;
        return new AnimScope
        {
            ParameterIds = IntersectList(hostCeiling.ParameterIds, requested.ParameterIds),
            StateIds = IntersectList(hostCeiling.StateIds, requested.StateIds),
            TransitionIds = IntersectList(hostCeiling.TransitionIds, requested.TransitionIds),
            EventIds = IntersectList(hostCeiling.EventIds, requested.EventIds),
            MaskIds = IntersectList(hostCeiling.MaskIds, requested.MaskIds),
            SocketIds = IntersectList(hostCeiling.SocketIds, requested.SocketIds),
            Fields = IntersectList(hostCeiling.Fields, requested.Fields),
        };
    }

    private static IReadOnlyList<string>? IntersectList(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return a.Intersect(b, StringComparer.Ordinal).ToArray();
    }
}

public sealed class AnimSessionPolicy
{
    public AnimPolicyMode Mode { get; init; } = AnimPolicyMode.ScopedAutoApply;
    public AnimScope? AllowedScope { get; init; }
    public bool AllowAiDiskSave { get; init; }
}

public enum AnimOperationKind
{
    AddParameter = 0,
    RemoveParameter = 1,
    SetParameterField = 2,
    AddState = 3,
    RemoveState = 4,
    SetStateField = 5,
    AddTransition = 6,
    RemoveTransition = 7,
    SetTransitionField = 8,
    AddStateEvent = 9,
    RemoveStateEvent = 10,
    SetStateEventField = 11,
    SetLock = 12,
    SetDefaultState = 13,
    SetNodeLayout = 14,
    AddBlendChild = 15,
    RemoveBlendChild = 16,
    SetBlendChildField = 17,
    SetBoneMask = 18,
    RemoveBoneMask = 19,
    SetSocket = 20,
    RemoveSocket = 21,
    SetOverlaySlot = 22,
}

public sealed class AnimOperation
{
    public AnimOperationKind Kind { get; init; }
    public string TargetId { get; init; } = string.Empty;
    public string ParentId { get; init; } = string.Empty;
    public string Field { get; init; } = string.Empty;
    public string? ExpectedValue { get; init; }
    public string? Value { get; init; }
    public AnimParameterDoc? Parameter { get; init; }
    public AnimStateDoc? State { get; init; }
    public AnimTransitionDoc? Transition { get; init; }
    public AnimStateEventDoc? StateEvent { get; init; }
    public AnimBlend1DChildDoc? BlendChild { get; init; }
    public AnimBoneMaskDoc? BoneMask { get; init; }
    public AnimBoneSocketDoc? Socket { get; init; }
    public AnimOverlaySlotDoc? OverlaySlot { get; init; }
    public AnimLockEntry? Lock { get; init; }
    public bool Unlock { get; init; }
    public float LayoutX { get; init; }
    public float LayoutY { get; init; }

    public static AnimOperation AddParameter(AnimParameterDoc parameter) =>
        new() { Kind = AnimOperationKind.AddParameter, TargetId = parameter.Id, Parameter = parameter.Clone() };

    public static AnimOperation RemoveParameter(string paramId) =>
        new() { Kind = AnimOperationKind.RemoveParameter, TargetId = paramId };

    public static AnimOperation SetParameterField(string paramId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetParameterField, TargetId = paramId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimOperation AddState(AnimStateDoc state) =>
        new() { Kind = AnimOperationKind.AddState, TargetId = state.Id, State = state.Clone() };

    public static AnimOperation RemoveState(string stateId) =>
        new() { Kind = AnimOperationKind.RemoveState, TargetId = stateId };

    public static AnimOperation SetStateField(string stateId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetStateField, TargetId = stateId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimOperation AddTransition(AnimTransitionDoc transition) =>
        new() { Kind = AnimOperationKind.AddTransition, TargetId = transition.Id, Transition = transition.Clone() };

    public static AnimOperation RemoveTransition(string transitionId) =>
        new() { Kind = AnimOperationKind.RemoveTransition, TargetId = transitionId };

    public static AnimOperation SetTransitionField(string transitionId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetTransitionField, TargetId = transitionId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimOperation AddStateEvent(string stateId, AnimStateEventDoc ev) =>
        new() { Kind = AnimOperationKind.AddStateEvent, ParentId = stateId, TargetId = ev.Id, StateEvent = ev.Clone() };

    public static AnimOperation RemoveStateEvent(string stateId, string eventId) =>
        new() { Kind = AnimOperationKind.RemoveStateEvent, ParentId = stateId, TargetId = eventId };

    public static AnimOperation SetStateEventField(string stateId, string eventId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetStateEventField, ParentId = stateId, TargetId = eventId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimOperation SetLock(AnimLockEntry entry, bool unlock = false) =>
        new() { Kind = AnimOperationKind.SetLock, TargetId = entry.TargetId, Lock = entry.Clone(), Unlock = unlock };

    public static AnimOperation SetDefaultState(string stateId, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetDefaultState, TargetId = stateId, Field = "defaultStateId", Value = stateId, ExpectedValue = expectedValue };

    public static AnimOperation SetNodeLayout(string stateId, float x, float y) =>
        new() { Kind = AnimOperationKind.SetNodeLayout, TargetId = stateId, Field = "layout", LayoutX = x, LayoutY = y };

    public static AnimOperation AddBlendChild(string stateId, AnimBlend1DChildDoc child) =>
        new() { Kind = AnimOperationKind.AddBlendChild, ParentId = stateId, TargetId = child.Id, BlendChild = child.Clone() };

    public static AnimOperation RemoveBlendChild(string stateId, string childId) =>
        new() { Kind = AnimOperationKind.RemoveBlendChild, ParentId = stateId, TargetId = childId };

    public static AnimOperation SetBlendChildField(string stateId, string childId, string field, string value, string? expectedValue = null) =>
        new() { Kind = AnimOperationKind.SetBlendChildField, ParentId = stateId, TargetId = childId, Field = field, Value = value, ExpectedValue = expectedValue };

    public static AnimOperation SetBoneMask(AnimBoneMaskDoc mask) =>
        new() { Kind = AnimOperationKind.SetBoneMask, TargetId = mask.Id, BoneMask = mask.Clone() };

    public static AnimOperation RemoveBoneMask(string maskId) =>
        new() { Kind = AnimOperationKind.RemoveBoneMask, TargetId = maskId };

    public static AnimOperation SetSocket(AnimBoneSocketDoc socket) =>
        new() { Kind = AnimOperationKind.SetSocket, TargetId = socket.Id, Socket = socket.Clone() };

    public static AnimOperation RemoveSocket(string socketId) =>
        new() { Kind = AnimOperationKind.RemoveSocket, TargetId = socketId };

    public static AnimOperation SetOverlaySlot(AnimOverlaySlotDoc? slot) =>
        new() { Kind = AnimOperationKind.SetOverlaySlot, TargetId = slot?.Name ?? "UpperBody", OverlaySlot = slot?.Clone() };
}
