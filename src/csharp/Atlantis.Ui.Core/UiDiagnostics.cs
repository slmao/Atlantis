namespace Atlantis.Ui.Core;

public enum UiDiagnosticSeverity
{
    Error,
    Warning,
    Info,
}

public enum UiErrorCode
{
    MalformedJson,
    UnsupportedSchemaVersion,
    InvalidDocument,
    InvalidNodeId,
    DuplicateNodeId,
    NodeNotFound,
    UnknownWidgetType,
    UnknownComponent,
    UnknownProperty,
    InvalidPropertyType,
    PropertyOutOfRange,
    LayoutControlledProperty,
    SlotNotFound,
    SlotOccupied,
    SlotTypeMismatch,
    InvalidHierarchy,
    MissingBinding,
    UnknownPort,
    StaleRevision,
    RequestIdConflict,
    LockedTarget,
    ScopeViolation,
    UndoUnavailable,
    RedoUnavailable,
    UndoDependencyConflict,
    ExternalFileModified,
    ReadOnlyDocument,
    MissingGlyph,
    CyclicComponentReference,
    ComponentDigestMismatch,
    MissingComponent,
    MissingThemeToken,
    UpgradePartRemoved,
    UpgradePropTypeChanged,
    UpgradeSlotRemoved,
    MissingAsset,
    RedoConflict,
    AuthorizationRequired,
    SessionRequired,
    LayoutConflict,
}

public sealed record UiDiagnostic(
    UiErrorCode Code,
    UiDiagnosticSeverity Severity,
    string Message,
    string? NodeId = null,
    string? PartId = null,
    string? Property = null,
    string? Slot = null,
    ulong? CurrentRevision = null,
    string? Suggestion = null)
{
    public static UiDiagnostic Error(
        UiErrorCode code,
        string message,
        string? nodeId = null,
        string? partId = null,
        string? property = null,
        string? slot = null,
        ulong? currentRevision = null,
        string? suggestion = null) =>
        new(code, UiDiagnosticSeverity.Error, message, nodeId, partId, property, slot, currentRevision, suggestion);

    public static UiDiagnostic Warning(
        UiErrorCode code,
        string message,
        string? nodeId = null,
        string? partId = null,
        string? property = null,
        string? slot = null,
        ulong? currentRevision = null,
        string? suggestion = null) =>
        new(code, UiDiagnosticSeverity.Warning, message, nodeId, partId, property, slot, currentRevision, suggestion);
}
