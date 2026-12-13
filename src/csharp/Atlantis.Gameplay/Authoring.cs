// Plan 0065 P6 (Spec 0065 R11, Q5 S-a, Q8 G-b; ADR-0130 D1, D3): the
// authoring document's value types in C# -- the counterparts of the C++
// connection::authoring values (atlantis/connection/authoring_connection.h),
// as atlantis.remote/1 carries them (remote_protocol.md section 6.8). The
// session is reflective only: components and fields are addressed by the ids
// the authoring schema gives, values are the SDK's PropertyValue, and no
// typed bindings of the scene components exist. Plain immutable values.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Atlantis.Gameplay.Authoring;

/// <summary>Where the open document came from.</summary>
public enum Provenance
{
    HandAuthored,  // its committed source file; Save writes it back
    Imported,      // the build's generated source; editable and applyable, never saved
}

/// <summary>The open document's identity: its scene, provenance, source path and node count.</summary>
public sealed record DocumentInfo(AssetGuid Scene, Provenance Provenance, string SourcePath, ulong NodeCount)
{
    public bool SupportsPrefabOrigin { get; init; }
    public bool SupportsPrefabRegistration { get; init; }
    public bool SupportsPrefabSync { get; init; }
    public bool SupportsGuardedPropertyTransactions { get; init; }
    public bool SupportsGuardedTransformTransactions { get; init; }
    /// <summary>The current document supports revision-guarded duplicate transactions.</summary>
    public bool SupportsGuardedDuplicateTransactions { get; init; }
    /// <summary>The current hand-authored document supports guarded name transactions.</summary>
    public bool SupportsGuardedNameTransactions { get; init; }
    public bool SupportsGuardedRenderLookTransactions { get; init; }
}

/// <summary>One node, in the document's order, with its parent (null at the root).</summary>
public readonly record struct NodeSummary(EntityGuid Node, EntityGuid? Parent, string Name = "", AssetGuid? PrefabOrigin = null,
    string? PrefabBaseline = null);

/// <summary>Spec 0069's authoring label domain; names never identify a node.</summary>
public static class NodeNames
{
    public const int MaxUtf8Bytes = 255;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool IsValid(string? name)
    {
        if (!IsWellFormed(name)) return false;
        if (Utf8.GetByteCount(name!) > MaxUtf8Bytes) return false;
        foreach (char c in name!)
            if (c <= '\u001f' || c is >= '\u007f' and <= '\u009f' || c is '\u2028' or '\u2029') return false;
        return true;
    }

    internal static bool IsWellFormed(string? name)
    {
        if (name is null) return false;
        try { _ = Utf8.GetByteCount(name); return true; }
        catch (EncoderFallbackException) { return false; }
    }
}

/// <summary>One property of one node: the scene component and the leaf field (ids from the authoring schema).</summary>
public readonly record struct SceneAddress(EntityGuid Node, TypeId Component, FieldId Field);

/// <summary>An authoring command: applied when submitted, or refused and reported by ticket.</summary>
public abstract record Command
{
    private protected Command() { }
}

public sealed record SetProperty(SceneAddress Address, PropertyValue Value) : Command;

/// <summary>
/// A node at <paramref name="Position"/> in the node order, with
/// <paramref name="Components"/> besides its Transform; <paramref name="Node"/>
/// null has the session mint its GUID.
/// </summary>
public sealed record CreateNode(EntityGuid? Node, ulong Position, IReadOnlyList<TypeId> Components) : Command
{
    public bool Equals(CreateNode? other) =>
        other is not null && Node == other.Node && Position == other.Position && Components.SequenceEqual(other.Components);

    public override int GetHashCode() => HashCode.Combine(Node, Position, Components.Count);
}

public sealed record DestroyNode(EntityGuid Node) : Command;
public sealed record AddComponent(EntityGuid Node, TypeId Component) : Command;
public sealed record RemoveComponent(EntityGuid Node, TypeId Component) : Command;

/// <summary>Reparents <paramref name="Node"/>; a null parent makes it a root.</summary>
public sealed record SetParent(EntityGuid Node, EntityGuid? Parent) : Command;

public enum SiblingDirection { Up, Down }

/// <summary>Swaps the two global slots of adjacent siblings in the expected document revision.</summary>
public sealed record SwapAdjacentSiblings(EntityGuid Node, EntityGuid Sibling, EntityGuid? Parent,
    SiblingDirection Direction, ulong ExpectedRevision) : Command;

public enum SiblingPlacement { Before, After }

public sealed record MoveSiblingRelative(EntityGuid Node, EntityGuid Anchor, EntityGuid? Parent,
    SiblingPlacement Placement, ulong ExpectedRevision) : Command;

/// <summary>First command of a guarded batch of writes to one field on distinct nodes (ADR-0162).</summary>
public sealed record RequireDocumentRevision(ulong ExpectedRevision) : Command
{
    public const int MaxWrites = 64;
}

/// <summary>First command of a guarded transaction of Transform leaves (ADR-0163).</summary>
public sealed record RequireTransformBatchRevision(ulong ExpectedRevision) : Command
{
    public const int MaxNodes = 64;
    public const int MaxWrites = 3 * MaxNodes;
}

/// <summary>First command of a guarded append or suffix removal (ADR-0164).</summary>
public sealed record RequireDuplicateBatchRevision(ulong ExpectedRevision) : Command
{
    public const int MaxNodes = 64;
}

/// <summary>First command of a guarded, names-only transaction (ADR-0189).</summary>
public sealed record RequireNameBatchDocument(DocumentToken ExpectedDocument) : Command
{
    public const int MaxWrites = 64;
}

public sealed record RenderLookBasis(EntityGuid ActiveCamera, IReadOnlyList<EntityGuid> LightRoster,
    string PlacementSignature);

/// <summary>First command of a guarded transaction of direct-light and active-camera leaves (ADR-0191).</summary>
public sealed record RequireRenderLookDocument(DocumentToken ExpectedDocument, RenderLookBasis Basis) : Command
{
    public const int MaxLights = 65;
    public const int MaxPlacementBytes = 128 * 1024;
    public const int MaxWrites = 8 + 3 * MaxLights;
}

/// <summary>Sets the active camera; null clears it.</summary>
public sealed record SetActiveCamera(EntityGuid? Camera) : Command;

/// <summary>Sets an authoring label; empty clears it. The Runtime validates its domain.</summary>
public sealed record SetNodeName(EntityGuid Node, string Name) : Command;
public sealed record SetPrefabOrigin(EntityGuid Node, AssetGuid Prefab) : Command;

/// <summary>Event kinds; a set of them is a filter's <see cref="EventFilter.Kinds"/>.</summary>
[Flags]
public enum EventKind
{
    None = 0,
    PropertyChanged = 1,
    NodeCreated = 2,
    NodeDestroyed = 4,
    ComponentAdded = 8,
    ComponentRemoved = 16,
    ParentChanged = 32,
    ActiveCameraChanged = 64,
    DocumentReopened = 128,
    Applied = 256,
    NodeNameChanged = 512,
    All = PropertyChanged | NodeCreated | NodeDestroyed | ComponentAdded | ComponentRemoved | ParentChanged |
          ActiveCameraChanged | DocumentReopened | Applied | NodeNameChanged,
    NodeOrderChanged = 1024,
    AllWithSiblingOrder = All | NodeOrderChanged,
    NodeMovedInSiblingOrder = 2048,
    AllWithSiblingMove = AllWithSiblingOrder | NodeMovedInSiblingOrder,
}

/// <summary>A change to the document, in the order applied (or the Runtime's reload of it: Applied).</summary>
public abstract record Event
{
    private protected Event() { }

    public abstract EventKind Kind { get; }
}

public sealed record PropertyChanged(SceneAddress Address, PropertyValue Value) : Event
{
    public override EventKind Kind => EventKind.PropertyChanged;
}

/// <summary>A node created at <paramref name="Position"/>; one ComponentAdded per initial component follows.</summary>
public sealed record NodeCreated(EntityGuid Node, ulong Position, AssetGuid? PrefabOrigin = null) : Event
{
    public override EventKind Kind => EventKind.NodeCreated;
}

public sealed record NodeDestroyed(EntityGuid Node) : Event
{
    public override EventKind Kind => EventKind.NodeDestroyed;
}

public sealed record ComponentAdded(EntityGuid Node, TypeId Component) : Event
{
    public override EventKind Kind => EventKind.ComponentAdded;
}

public sealed record ComponentRemoved(EntityGuid Node, TypeId Component) : Event
{
    public override EventKind Kind => EventKind.ComponentRemoved;
}

public sealed record ParentChanged(EntityGuid Node, EntityGuid? Parent) : Event
{
    public override EventKind Kind => EventKind.ParentChanged;
}

public sealed record ActiveCameraChanged(EntityGuid? Camera) : Event
{
    public override EventKind Kind => EventKind.ActiveCameraChanged;
}

/// <summary>The document was (re)read from its source by an Open.</summary>
public sealed record DocumentReopened(AssetGuid Scene) : Event
{
    public override EventKind Kind => EventKind.DocumentReopened;
}

/// <summary>The Runtime swapped in an applied document; its new RuntimeStatus.SceneGeneration.</summary>
public sealed record Applied(ulong Generation) : Event
{
    public override EventKind Kind => EventKind.Applied;
}

public sealed record NodeNameChanged(EntityGuid Node, string Name) : Event
{
    public override EventKind Kind => EventKind.NodeNameChanged;
}

/// <summary>The final global slots after the swap, and the committed document revision.</summary>
public sealed record NodeOrderChanged(EntityGuid Node, EntityGuid Sibling, ulong Position, ulong SiblingPosition,
    ulong Revision) : Event
{
    public override EventKind Kind => EventKind.NodeOrderChanged;
}

public sealed record NodeMovedInSiblingOrder(EntityGuid Node, EntityGuid? Parent, ulong FromPosition, ulong Position,
    ulong Revision) : Event
{
    public override EventKind Kind => EventKind.NodeMovedInSiblingOrder;
}

/// <summary>
/// Which events a subscription delivers: those of a listed kind, and -- when
/// set -- of that node and that component. ActiveCameraChanged,
/// DocumentReopened and Applied carry no node; only PropertyChanged,
/// ComponentAdded and ComponentRemoved carry a component.
/// </summary>
public sealed record EventFilter(EventKind Kinds = EventKind.All, EntityGuid? Node = null, TypeId? Component = null);

/// <summary>Why a query or a submission was refused (the wire names): addressing, then the scene schema's constraints.</summary>
public enum AuthoringError
{
    NoDocument,
    UnknownNode,
    UnknownComponentType,
    ComponentMissing,
    ComponentAlreadyPresent,
    ComponentRequired,
    UnknownField,
    KindMismatch,
    EnumValueOutOfRange,
    NodePositionOutOfRange,
    FieldOutOfDomain,
    NonEmptyDocument,
    NodeGuidNonNil,
    NodeGuidUnique,
    ParentExists,
    ParentAcyclic,
    ActiveCameraExists,
    ActiveCameraHasCamera,
    ComponentExclusivity,
    LightRangeMatchesKind,
    MaxDirectionalLights,
    MaxPointLights,
    CookRefused,
    NotRepresentableInSource,
    InvalidNodeName,
    SiblingOrderStaleRevision,
    SiblingOrderRequiresHandAuthored,
    InvalidSiblingSwap,
    InvalidSiblingMove,
    InvalidGuardedPropertyBatch,
    PropertyBatchStaleRevision,
    InvalidGuardedDuplicateBatch,
    DuplicateBatchStaleRevision,
    InvalidGuardedNameBatch,
    NameBatchStaleDocument,
    InvalidGuardedRenderLook,
    RenderLookStaleDocument,
    RenderLookTargetChanged,
    InvalidSceneEnvironment,
    SceneEnvironmentStaleDocument,
    SceneEnvironmentUnavailable,
    InvalidLocalShadowSelection,
}

/// <summary>
/// A refused submission, reported to the session that submitted it. An
/// addressing refusal names the refused command; a validity refusal names the
/// transaction's first command. A refused transaction changes nothing.
/// </summary>
public readonly record struct CommandFailure(CommandTicket Ticket, AuthoringError Error);

/// <summary>Why Open failed.</summary>
public enum OpenError
{
    SourceUnreadable,
    SourceParseFailed,
    SourceInvalid,
}

/// <summary>Why Save failed.</summary>
public enum SaveAsError
{
    Unavailable, InvalidName, NoDocument, ImportedSceneNotSavable, UnsafeTarget,
    Busy, NameConflict, IdentityConflict, WriteFailed, Unsupported, StaleDocument, UnsupportedSubtree, StaleSource, UnknownOutcome,
}

public sealed record SavedScene(AssetGuid Scene, string Source, ulong DocumentRevision);
public sealed record PrefabRegistration(AssetGuid Prefab, string Source, ulong DocumentRevision);
public sealed record PrefabUpdate(PrefabRegistration Registration, string PreviousRevision, string Revision, bool Changed);
public sealed record PrefabSubtree(string Source, EntityGuid? Parent, IReadOnlyList<ulong> Slots, string Order)
{
    public bool Matches(PrefabSubtree other) =>
        Source == other.Source && Parent == other.Parent && Order == other.Order && Slots.SequenceEqual(other.Slots);
}
public sealed record PrefabEdit(DocumentToken Document, PrefabSubtree Before, PrefabSubtree After, bool Changed,
    bool AffectsProjection);
public enum PrefabEditError
{
    Unsupported, NoDocument, StaleDocument, StaleSource, InvalidInstance, LocalConflict, BaselineUnavailable, ReplayConflict,
}
public readonly record struct DocumentToken(EntityGuid DocumentId, ulong DocumentRevision);
public readonly record struct SceneEnvironmentChoice(AssetGuid? Asset);
public sealed record SetSceneSkyBackground(DocumentToken ExpectedDocument, bool Black) : Command;
public sealed record SetSceneEnvironment(DocumentToken ExpectedDocument, SceneEnvironmentChoice Choice) : Command;
public sealed record DocumentState(DocumentToken Token, AssetGuid Scene, string Source, Provenance Provenance,
    ulong LastPersistedRevision, bool Dirty)
{
    public SceneEnvironmentChoice? Environment { get; init; }
    public bool? BlackSkyBackground { get; init; }
    public string? SourceFingerprint { get; init; }
}
public enum DocumentError
{
    NoDocument, StaleDocument, ImportedSceneNotSavable, WriteFailed,
    SourceUnreadable, SourceParseFailed, SourceInvalid, Unsupported, NoAuthoring, InvalidRequest
}

public enum RecoveryCapture { Idle, Writing, Failed, Unavailable }
public enum RecoverySource { Matches, Changed, Unreadable, AlreadySaved, DirtyDocument }
public enum RecoveryError
{
    Unsupported, NoDocument, NoAuthoring, Busy, Unavailable, StaleDocument, StaleCopy, DirtyDocument,
    SourceChanged, SourceUnreadable, InvalidCopy, IoFailed, InvalidRequest,
}
public sealed record RecoveryCopy(EntityGuid Id, ulong Revision, ulong CapturedUnixSeconds, bool Pending);
public sealed record RecoveryPreview(RecoverySource Source, ulong CopyNodes, ulong? SourceNodes,
    IReadOnlyList<string> SourceLines, IReadOnlyList<string> CopyLines, bool Truncated);
public sealed record RecoveryStatus(RecoveryCapture Capture, ulong? ProtectedRevision, RecoveryCopy? Copy, RecoveryPreview? Preview);
public sealed record RecoveryReceipt(EntityGuid CopyId, DocumentState Document);

public enum CreateSceneError
{
    Unavailable, InvalidName, UnsafeTarget, Busy, NameConflict, IdentityConflict, WriteFailed, Unsupported, NoAuthoring,
}

public sealed record CreatedScene(AssetGuid Scene, string Source);

public enum SaveError
{
    NoDocument,
    ImportedSceneNotSavable,
    WriteFailed,
}

/// <summary>Why Apply was not accepted.</summary>
public enum ApplyError
{
    NoDocument,
    NoSceneSink,
    CookFailed,
    DecodeFailed,
    ReloadRefused,
}

/// <summary>Opaque apply identity; distinct from an asset/entity GUID. Default is invalid nil.</summary>
public readonly record struct ApplyId(Guid Value)
{
    public bool IsNil => Value == Guid.Empty;
    public static ApplyId Parse(string text) => TryParse(text, out ApplyId id) ? id : throw new FormatException("invalid apply id");
    public static bool TryParse(string? text, out ApplyId id)
    {
        bool ok = AssetGuid.TryParse(text, out AssetGuid guid) && guid.Value != Guid.Empty;
        id = ok ? new ApplyId(guid.Value) : default;
        return ok;
    }
    public override string ToString() => new AssetGuid(Value).ToString();
}
public sealed record ApplyReceipt(ApplyId Id, ulong DocumentRevision);
public enum ApplyState { Pending, Applied, Failed, Superseded }
public enum ReloadError { ScenePreparationFailed, RenderPreparationFailed, RuntimeStopped }
public enum ApplyLookupError { UnknownApply }
public sealed record ApplyRecord(ApplyReceipt Receipt, ApplyState State, ulong? Generation = null,
    ReloadError? Error = null, ApplyId? SupersededBy = null)
{
    public SceneEnvironmentApplyDetail? EnvironmentDetail { get; init; }
}
public enum SceneEnvironmentFailure { Unavailable, BuildOpenRequired, PreparationFailed }
public sealed record SceneEnvironmentApplyDetail(SceneEnvironmentChoice Requested, SceneEnvironmentFailure Reason);
public sealed record ApplyProjection(ApplyReceipt Receipt, ulong Generation);
/// <summary>Owned bounded observation. Projection is origin, not equality with disposable World writes.</summary>
public sealed record ApplySnapshot(ulong? CurrentDocumentRevision, ApplyRecord? Request, ApplyProjection? Projection);
