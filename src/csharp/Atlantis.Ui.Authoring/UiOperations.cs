using System;
using System.Collections.Generic;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Ui.Authoring;

public enum UiOpKind
{
    Insert,
    Move,
    Reorder,
    Delete,
    SetProperty,
    ClearOverride,
    BindData,
    BindAction,
    Unbind,
    SetLock,
    UpgradeComponent,
    SetController,
    RemoveController,
    SetAnimation,
    RemoveAnimation,
    SetTransition,
    RemoveTransition,
    SetTheme,
}

public enum UiActorKind
{
    Human,
    Ai,
    System,
}

public enum UiLockScope
{
    Position,
    Content,
    Style,
    Subtree,
}

public sealed record UiOperation
{
    public UiOpKind Op { get; init; }
    public string? Parent { get; init; }
    public string? Target { get; init; }
    public string? Slot { get; init; }
    public int? Index { get; init; }
    public string? NodeType { get; init; }
    public string? Component { get; init; }
    public string? Digest { get; init; }
    public string? Ref { get; init; }
    public string? ExplicitId { get; init; }
    public string? PartId { get; init; }
    public string? Property { get; init; }
    public UiPropValue? Value { get; init; }
    public string? Port { get; init; }
    public string? Source { get; init; }
    public string? Event { get; init; }
    public string? Action { get; init; }
    public string? UnbindKind { get; init; }
    public string? UnbindKey { get; init; }
    public UiLockScope? LockScope { get; init; }
    public bool? Locked { get; init; }
    public string? ControllerName { get; init; }
    public UiControllerDefinition? Controller { get; init; }
    public string? AnimationName { get; init; }
    public UiAnimationDefinition? Animation { get; init; }
    public string? TransitionName { get; init; }
    public UiTransitionDefinition? Transition { get; init; }
    public string? Theme { get; init; }
    public IReadOnlyDictionary<string, UiPropValue>? Props { get; init; }
    public IReadOnlyDictionary<string, string>? Bindings { get; init; }
    public IReadOnlyDictionary<string, string>? Events { get; init; }
    internal UiNode? RestoreSnapshot { get; init; }
}

public sealed record UiDiffEntry(string Kind, string NodeId, string? Detail = null);

public sealed record UiCommitRequest(
    string DocumentId,
    ulong ExpectedRevision,
    string RequestId,
    IReadOnlyList<UiOperation> Operations,
    UiActorKind Actor = UiActorKind.Human,
    string? Summary = null,
    UiEditScope? Scope = null);

public sealed record UiProposalResult(
    bool Ok,
    ulong BaseRevision,
    ulong ProjectedRevision,
    IReadOnlyList<UiDiffEntry> Diff,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    IReadOnlyDictionary<string, string> MintedRefs);

public sealed record UiCommitReceipt(
    bool Ok,
    string DocumentId,
    string RequestId,
    ulong Revision,
    bool ReplayedFromCache,
    IReadOnlyList<UiDiffEntry> Diff,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    IReadOnlyDictionary<string, string> MintedRefs);

public sealed record UiSaveResult(
    bool Ok,
    string DocumentId,
    ulong Revision,
    string? Path,
    string? Sha256,
    IReadOnlyList<UiDiagnostic> Diagnostics);
