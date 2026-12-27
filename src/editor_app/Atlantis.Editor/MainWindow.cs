// Spec 0064 Phase 1 (Plan 0064 P4): the editor shell -- two panes, the
// entity list and the embedded Viewport, and a status line. The Viewport's
// host window is handed to atlantis_runtime as --parent-window; the Runtime's
// forwarded input orbits and dollies the editor camera (SetViewportCamera)
// and a click ray-casts (Raycast) and highlights the hit in the list -- and,
// Plan 0066 M5 (Spec 0066 R7), outlines it in the Viewport with a translate
// Gizmo (SetViewportOverlay; a miss clears both, a camera change sends
// nothing). The
// status line and editor.log carry the Phase 1 measurements (P5).
//
// Plan 0066 M1 (Spec 0066 R8): with MeasureDrag, a Shift + left drag on the
// selected entity is the input investigation's measurement drag (no orbit, no
// pick), recorded by a DragRecorder with the UI thread's tick gaps; with
// AttachSession, the editor drives an already running, unembedded Runtime (the
// no-attachment control), taking input in its own Viewport pane; with
// DriveDrags, the protocol's drags are replayed with real OS input
// (InputDriver), and drag-report.json is written when they end.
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
using Atlantis.Editor.Panes;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed record EditorOptions(string RuntimePath, string? Scene)
{
    public string? CatalogPath { get; init; }
    public string? SceneGuid { get; init; }
    public string? CatalogSourcePath { get; init; }
    public string? AssetsRoot { get; init; }
    public StandaloneProjectManifest? ProjectManifest { get; init; }
    public string? ProjectCliPath { get; init; }
    public string? RenderPath { get; init; }
    public string? DiffuseGiMode { get; init; }
    public string? SpecularGiMode { get; init; }
    public string? GiQualityTier { get; init; }
    public string? AssetBuildProfile { get; init; }
    public string? AssetGeneration { get; init; }
    public bool AllowSceneSaveAs { get; init; }
    public bool AllowPrefabRegistration { get; init; }
    public bool ProjectAssets { get; init; }
    public bool EnableRenderDoc { get; init; }
    public string? SavedSceneCheckout { get; init; }
    public string? SavedSceneCMake { get; init; }
    public string? SavedSceneAppHost { get; init; }
    internal WorkspaceLayoutStore? WorkspaceSettings { get; init; }
    internal bool DisableWorkspaceSettings { get; init; }
    internal Func<string, nint, int, int, bool>? ViewportOleProbe { get; init; }
    // Plan 0066 M1: the input investigation's options (measurement-only).
    public bool MeasureDrag { get; init; }
    public string? AttachSession { get; init; }
    public int DriveDrags { get; init; }
    public bool ExitAfterDrive { get; init; }
    public int SettleSeconds { get; init; } = 5;
    // Plan 0066 M6: the overlay measurement's options (measurement-only).
    public bool MeasureOverlay { get; init; }
    public int OverlaySends { get; init; } = 50;
    public int OverlayPhasePairs { get; init; } = 3;
    public double OverlayPhaseSeconds { get; init; } = 15.0;
    public (float X, float Y) PickNdc { get; init; }
    public EntityGuid? OverlayEntity { get; init; }
    public (int Width, int Height)? ViewportSize { get; init; }
}

public sealed partial class MainWindow : Window
{
    private const float DragThresholdPixels = ViewportNavigationSession.DragThresholdPixels;

    private readonly EditorOptions _options;
    private string _sceneDisplayName;
    private readonly string _workDirectory = RuntimeProcess.NewWorkDirectory();
    private readonly EditorLog _log;
    private readonly WorkspaceLayoutStore? _workspaceStore;
    private readonly Button _resetWorkspaceLayout = new() { Content = "Reset Workspace Layout" };
    private readonly Button _toolbarResetLayout = new() { Content = "Reset Workspace Layout" };
    private readonly Button _toolbarStats = new() { Content = "Scene statistics" };
    private Action? _resetWorkspaceAction;
    private readonly TextBlock _workspaceLayoutFeedback = EditorVisuals.Secondary("");
    private WorkspaceLayout _workspaceLayout;
    private long _workspaceIntentEpoch;
    // Spec 0199 R1 / ADR 0240 D1: single source of truth for exclusive, modal,
    // gesture, document-mutating, and asset-pipeline operations.
    private readonly EditorOperationCoordinator _operations = new();
    private bool _workspaceSplitterDragging
    {
        get => _operations.IsActive(EditorOperation.WorkspaceSplitterDrag);
        set => _operations.Set(EditorOperation.WorkspaceSplitterDrag, value);
    }
    private bool _creatingObject
    {
        get => _operations.IsActive(EditorOperation.CreateObject);
        set => _operations.Set(EditorOperation.CreateObject, value);
    }
    private bool _savingPrefab
    {
        get => _operations.IsActive(EditorOperation.SavePrefab);
        set => _operations.Set(EditorOperation.SavePrefab, value);
    }
    private bool _leaveArmed
    {
        get => _operations.IsActive(EditorOperation.LeaveArmed);
        set => _operations.Set(EditorOperation.LeaveArmed, value);
    }
    private bool _shuttingDown
    {
        get => _operations.IsActive(EditorOperation.ShuttingDown);
        set => _operations.Set(EditorOperation.ShuttingDown, value);
    }
    private bool _saveAsPending
    {
        get => _operations.IsActive(EditorOperation.SaveAs);
        set => _operations.Set(EditorOperation.SaveAs, value);
    }
    private bool _reparentPending
    {
        get => _operations.IsActive(EditorOperation.Reparent);
        set => _operations.Set(EditorOperation.Reparent, value);
    }
    private bool _siblingMovePending
    {
        get => _operations.IsActive(EditorOperation.SiblingMove);
        set => _operations.Set(EditorOperation.SiblingMove, value);
    }
    private bool _assetDragSourceRunning
    {
        get => _operations.IsActive(EditorOperation.AssetDragSourceRunning);
        set => _operations.Set(EditorOperation.AssetDragSourceRunning, value);
    }
    private bool _addingMesh
    {
        get => _operations.IsActive(EditorOperation.AddMesh);
        set => _operations.Set(EditorOperation.AddMesh, value);
    }
    private bool _importPending
    {
        get => _operations.IsActive(EditorOperation.ImportPending);
        set => _operations.Set(EditorOperation.ImportPending, value);
    }
    private bool _importRunning
    {
        get => _operations.IsActive(EditorOperation.ImportRunning);
        set => _operations.Set(EditorOperation.ImportRunning, value);
    }
    private bool _rebuildPending
    {
        get => _operations.IsActive(EditorOperation.RebuildPending);
        set => _operations.Set(EditorOperation.RebuildPending, value);
    }
    private bool _rebuildRunning
    {
        get => _operations.IsActive(EditorOperation.RebuildRunning);
        set => _operations.Set(EditorOperation.RebuildRunning, value);
    }
    private bool _referenceSessionFailed
    {
        get => _operations.IsActive(EditorOperation.ReferenceSessionFailed);
        set => _operations.Set(EditorOperation.ReferenceSessionFailed, value);
    }
    private bool _renderDocBusy
    {
        get => _operations.IsActive(EditorOperation.RenderDocCapture);
        set => _operations.Set(EditorOperation.RenderDocCapture, value);
    }
    private bool _renderDocRestarting
    {
        get => _operations.IsActive(EditorOperation.RenderDocRestart);
        set => _operations.Set(EditorOperation.RenderDocRestart, value);
    }
    private bool _alignmentBusy
    {
        get => _operations.IsActive(EditorOperation.AlignmentBusy);
        set => _operations.Set(EditorOperation.AlignmentBusy, value);
    }
    private bool _alignmentConfirming
    {
        get => _operations.IsActive(EditorOperation.AlignmentConfirm);
        set => _operations.Set(EditorOperation.AlignmentConfirm, value);
    }
    private bool _visibilityBusy
    {
        get => _operations.IsActive(EditorOperation.VisibilityBusy);
        set => _operations.Set(EditorOperation.VisibilityBusy, value);
    }
    // Reflected by Atlantis.Editor.Tests via Field<bool>(...) -- synchronized into _operations by SyncOperations().
    private bool _duplicating;
    private bool _planarReflectionPending;
    private bool _marqueeArmed;

    private EditorOperationCoordinator SyncOperations()
    {
        _operations.Set(EditorOperation.Duplicate, _duplicating);
        _operations.Set(EditorOperation.PlanarReflectionPending, _planarReflectionPending);
        _operations.Set(EditorOperation.MarqueeArmed, _marqueeArmed);
        _operations.Set(EditorOperation.LeaveInProgress, _leaveInProgress);
        _operations.Set(EditorOperation.RecoveryDecision, _recoveryDecision);
        _operations.Set(EditorOperation.SceneSwitch, _sceneSwitchCancellation is not null);
        _operations.Set(EditorOperation.RecoveryWindow, _recoveryWindow is not null);
        _operations.Set(EditorOperation.LeaveDialog, _leaveDialog is not null);
        _operations.Set(EditorOperation.MaterialWindow, _materialWindow is not null);
        _operations.Set(EditorOperation.ReferenceWindow, _referenceWindow is not null);
        _operations.Set(EditorOperation.StaticGroupReviewWindow, _staticGroupReviewWindow is not null);
        _operations.Set(EditorOperation.RenderDocConfirmWindow, _renderDocConfirmWindow is not null);
        _operations.Set(EditorOperation.Playtest, PlaytestActive);
        _operations.Set(EditorOperation.SurfaceAlignment, _alignmentId is not null);
        _operations.Set(EditorOperation.BistroReferenceView, _bistroView is not null);
        _operations.Set(EditorOperation.SingleGizmo, HasActiveSingleGizmo);
        _operations.Set(EditorOperation.GroupGizmo, _groupGrab is not null);
        _operations.Set(EditorOperation.AxisScrub, _axisScrub is not null);
        _operations.Set(EditorOperation.HierarchyDrag, _hierarchyDrag is not null);
        _operations.Set(EditorOperation.AssetDrag, _assetDrag is not null);
        _operations.Set(EditorOperation.InspectorBlurPending, _pendingInspectorBlur is not null);
        _operations.Set(EditorOperation.SceneFieldEditPending, _pendingSceneFieldEdits != 0);
        _operations.Set(EditorOperation.BatchDraft, _batchDraft is not null);
        _operations.Set(EditorOperation.SceneInputFocused, CurrentSceneInput() is not null);
        _operations.Set(EditorOperation.AssetDrop, _assetDropPending);
        _operations.Set(EditorOperation.NewScene, _newScenePendingName is not null);
        _operations.Set(EditorOperation.PostProcessingPending, _postProcessingPending is not null);
        _operations.Set(EditorOperation.ReferenceBusy, _referenceBusy);
        _operations.Set(EditorOperation.TextureImportWrite, _textureImports.Any(item => item.BlocksOtherWrites));
        _operations.Set(EditorOperation.SelectionHistoryPending, _selectionHistoryPending);
        return _operations;
    }
    private readonly SavedSceneAttempts _savedAttempts = new();
    private SavedSceneBuild? _savedFresh;
    private System.Threading.CancellationTokenSource? _savedCheck;
    private readonly SavedSceneWorkspace? _savedWorkspace;
    private readonly ListBox _savedList = new() { Height = 140, SelectionMode = SelectionMode.Single };
    private readonly ListBox _savedRecent = new() { Height = 100, SelectionMode = SelectionMode.Single, IsVisible = false };
    private readonly Button _savedRecentRemove = new() { Content = "Remove from Recent", IsEnabled = false };
    private readonly TextBlock _savedRecentStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _savedRecentFeedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _savedActiveTarget = new() { TextWrapping = TextWrapping.Wrap };
    private long _savedRecentRead;
    private bool _savedRecentRemoving, _savedRecentVerified, _savedSyncSelection;
    private readonly Button _savedRefresh = new() { Content = "Refresh" };
    private readonly Button _savedCleanup = new() { Content = "Clean Up Builds…" };
    private readonly Button _savedBuild = new() { Content = "Build", IsEnabled = false };
    private readonly Button _savedOpen = new() { Content = "Open", IsEnabled = false };
    private readonly TextBox _savedManaged = new() { PlaceholderText = "Absolute committed managed import root (optional)" };
    private readonly TextBlock _savedDiscovery = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _savedHint = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBox _savedBuildResult = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _savedOpenResult = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _savedBuildSummary = new() { TextWrapping = TextWrapping.Wrap };

    // Plan 0068 M2: the Hierarchy over the authoring document, the one shared selection, and the edit controls.
    private readonly ListBox _entities = new();
    private HashSet<EntityGuid> _hierarchyBranches = new();
    private Dictionary<EntityGuid, HierarchyRow> _hierarchyPathRows = new();
    private readonly TextBox _hierarchySearch = new() { PlaceholderText = "Search hierarchy" };
    private readonly ComboBox _hierarchyComponent = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _hierarchyLight = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _selectMatchingLights = new() { Content = "Select matching lights", Focusable = false };
    private readonly TextBlock _hierarchyLightNote = EditorVisuals.Secondary("Sky and image-based lighting are set at Runtime launch.");
    private readonly Button _clearHierarchyFilter = new() { Content = "Clear filters" };
    private readonly Button _locateHierarchySelection = new() { Content = "Locate selection" };
    private readonly TextBlock _hierarchyFilterStatus = EditorVisuals.Secondary("");
    private readonly TextBlock _hierarchyHeaderCount = new()
    {
        FontSize = 10.5, Foreground = EditorVisuals.Subtle, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 2, 0),
    };
    private Border? _hierarchyHeader;
    private Border? _statusApplyDivider;
    private readonly Avalonia.Controls.Shapes.Ellipse _hierarchyFilterDot = EditorVisuals.StatusDot(EditorVisuals.AccentFill, 6);
    private Button? _hierarchyFilterButton;
    private readonly WrapPanel _hierarchyChips = new() { Margin = new Thickness(8, 0, 8, 6), IsVisible = false };
    private Border? _rootDropZone;
    private readonly HashSet<string> _collapsedComponents = new(StringComparer.Ordinal);
    private readonly TextBlock _hiddenBatchStatus = EditorVisuals.Secondary("Selected nodes are hidden. Locate selection to edit them.");
    private readonly List<Action> _batchButtons = new();
    private readonly List<Button> _inspectorStructureButtons = new();
    private static readonly HierarchyComponent AllHierarchyComponents = new(null, "All components");
    private const string FilteredStructureReason = "Clear filters to change scene structure.";
    private const string HiddenBatchReason = "Selected nodes are hidden. Locate selection to edit them.";
    private HierarchyFilter _hierarchyFilter = HierarchyFilter.Empty;
    private HierarchyProjection _hierarchyProjection = HierarchyFilter.Empty.Project(Array.Empty<HierarchyRow>());
    private readonly HierarchyFoldState _hierarchyFold = new();
    private HierarchyScrollAnchor? _hierarchyBeforeFilter;
    private ulong? _hierarchyViewGeneration;
    private ulong _hierarchyViewLightRevision;
    private bool _hierarchyHasLightMetadata;
    private long _lightSelectionRequest;
    private sealed record LightFilterChoice(HierarchyLightKind? Kind, string Label)
    {
        public override string ToString() => Label;
    }
    private long _hierarchyScrollIntent;
    private bool _updatingHierarchyControls;
    private readonly Selection _selection = new();
    private readonly Button _create = new() { Content = "Create" };
    private readonly Dictionary<SceneObjectPreset, MenuItem> _createItems = new();
    private long _createRequest;
    private readonly Button _duplicate = new() { Content = "Duplicate subtree", IsEnabled = false };
    private readonly TextBox _prefabName = new() { PlaceholderText = "Prefab name", MinWidth = 116, MaxLength = 48 };
    private readonly Button _savePrefab = new() { Content = "Save as Prefab", Focusable = false, IsEnabled = false };
    private readonly Button _destroy = new() { Content = "Destroy subtree" };
    private readonly TextBlock _duplicateState = EditorVisuals.Secondary("");
    private long _duplicateRequest;
    private readonly Button _toRoot = new() { Content = "Move to root" };
    private readonly Button _moveUp = new() { Content = "Move up", IsEnabled = false };
    private readonly Button _moveDown = new() { Content = "Move down", IsEnabled = false };
    private readonly Button _pickUp = new() { Content = "Pick up" };
    private readonly Button _moveHere = new() { Content = "Move under selection", IsEnabled = false };
    // Plan 0068 M5: the history's Undo and Redo, labelled with the edit they would step over.
    private readonly Button _undo = new() { Content = "Undo", IsEnabled = false };
    private readonly Button _redo = new() { Content = "Redo", IsEnabled = false };
    // Plan 0068 M6 (Spec 0068 R9): the document's save and the Runtime's transport. The Runtime starts playing, so
    // Pause is the enabled action until the first play state says otherwise.
    private readonly Button _save = new() { Content = "Save" };
    private readonly Button _reopen = new() { Content = "Reopen from Source", IsEnabled = false };
    private readonly TextBlock _documentLine = EditorVisuals.Secondary("Document is opening");
    private DocumentObservation _documentState = new(DocumentAvailability.Starting);
    private readonly Button _reviewRecovery = new() { Content = "Review Recovery Copy", IsVisible = false };
    private readonly TextBlock _recoveryLine = EditorVisuals.Secondary("");
    private RecoveryObservation? _recoveryView;
    private SceneRecoveryWindow? _recoveryWindow;
    private (EntityGuid Document, EntityGuid Copy)? _offeredRecovery;
    private bool _recoveryDecision, _recoveryUnknown;

    private sealed record SceneInput(TextBox Box, DocumentDraft Draft, int Caret, int Start, int End);
    private readonly DocumentDraftProtection _draftProtection = new();
    private SceneInput? _sceneInput;
    private SceneInput? _leaveInput;
    private TextBox? _invalidatedInput;
    private DocumentLeaveWindow? _leaveDialog;
    private Action? _pendingInspectorBlur;
    private bool _leaveInputStale, _leaveInProgress, _leaveCloseApproved;
    private readonly Button _saveAs = new() { Content = "Save As", IsEnabled = false };
    private readonly TextBox _saveAsName = new() { PlaceholderText = "Copy name", Width = 115, MaxLength = 48 };
    private readonly TextBlock _saveAsState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private long _saveAsRequest;
    private readonly Button _newScene = new() { Content = "New Scene", IsEnabled = false };
    private readonly TextBox _newSceneName = new() { PlaceholderText = "New scene name", Width = 135, MaxLength = 48 };
    private readonly TextBlock _newSceneState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private long _newSceneRequest;
    private string? _newScenePendingName;
    private bool _newSceneSessionReady;
    private readonly TaskIssues _taskIssues = new();
    private TaskIssuesPanel? _tasksPanel;
    private long _importTask, _rebuildTask, _materialTask;
    private readonly Button _retryApply = new() { Content = "Apply current document / Retry", IsEnabled = false };
    private readonly Button _statusRetryApply = new() { Content = "Retry Apply", IsEnabled = false, IsVisible = false };
    private readonly Button _statusDetailsInline = new() { Content = "Details", IsVisible = false };
    private ApplyStatus _lastApplyStatus = ApplyStatus.Idle;
    private bool _allowGizmoPreview;
    private readonly Button _play = new() { Content = "Play", IsEnabled = false };
    private readonly Button _pause = new() { Content = "Pause" };
    private readonly Button _step = new() { Content = "Step", IsEnabled = false };
    private readonly TextBlock _applyLine = EditorVisuals.Ellipsis("authoring: connecting...");
    private readonly TextBlock _applySummary = EditorVisuals.Ellipsis("Connecting");
    private readonly Border _applyBand = new() { CornerRadius = new CornerRadius(4) };
    private readonly PathIcon _applyWarning = EditorVisuals.WorkspaceIcon(EditorVisuals.WarningMark, EditorVisuals.Error, 14);
    private readonly PathIcon _applyOkIcon = EditorVisuals.WorkspaceIcon(EditorVisuals.Check, EditorVisuals.Success, 14);
    private readonly TextBlock _transportState = EditorVisuals.Secondary("Connecting");
    private readonly Avalonia.Controls.Shapes.Ellipse _transportDot = EditorVisuals.StatusDot(EditorVisuals.Subtle, 7);
    private bool _transportCompact;
    private readonly Avalonia.Controls.Shapes.Ellipse _connectionDot = EditorVisuals.StatusDot(EditorVisuals.Warning, 7);
    private readonly TextBlock _connectionShort = EditorVisuals.Secondary("Connecting");
    private readonly Avalonia.Controls.Shapes.Ellipse _statusDirtyDot = EditorVisuals.StatusDot(EditorVisuals.Warning, 7);
    private Button? _connectionBadge;
    private readonly List<(Button Trigger, Flyout Popup)> _workspaceMenus = new();
    private readonly TextBlock _editLine = EditorVisuals.Ellipsis("");
    private readonly TextBlock _connectionLine = EditorVisuals.Ellipsis("");
    private readonly TextBlock _assetTitle = EditorVisuals.Ellipsis("Selected asset");
    private IReadOnlyList<HierarchyRow> _hierarchyRows = Array.Empty<HierarchyRow>();
    private EntityGuid? _hierarchyAnchor;
    private EntityGuid? _hierarchyFocusNode;
    private IReadOnlyList<Marker> _markers = Array.Empty<Marker>();
    private ReparentSource? _pickedUp;
    private bool _reparentDocumentOpen;
    private long _reparentRequest;
    private readonly TextBlock _reparentState = EditorVisuals.Secondary("");
    private (HierarchyRow Row, PointerPressedEventArgs Event, Point Position)? _hierarchyPress;
    private (ReparentSource Source, string Token, bool Relative)? _hierarchyDrag;
    private (HierarchyRow Row, SiblingPlacement? Placement)? _advertisedHierarchyDrop;
    private Point? _hierarchyDropPointer;
    private readonly Canvas _hierarchyDropFeedback = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Border _hierarchyDropLine = new() { Height = 2, Background = EditorVisuals.Focus, IsVisible = false };
    private readonly Border _hierarchyDropLabel = new() { Background = EditorVisuals.Pane, Padding = new Thickness(6, 2), IsVisible = false };
    private ListBoxItem? _reparentTargetRow;
    private static readonly DataFormat<string> ReparentDragFormat = DataFormat.CreateStringApplicationFormat("atlantis-reparent");
    private bool _syncingSelection;
    private ulong _pickRequest;
    private BatchInspectorSnapshot? _batchView;
    private (BatchInspectorSnapshot View, CommonInspectorField Field, string Text)? _batchDraft;
    private readonly Dictionary<string, TextBox> _batchInputs = new();
    private bool _resettingBatchInput;
    // Plan 0068 M4: the Gizmo's settings, the selected node's matrix and availability, and the grab in progress.
    private readonly ComboBox _gizmoMode = new() { ItemsSource = new[] { "Move", "Rotate", "Scale" }, SelectedIndex = 0, MinWidth = 80 };
    private readonly ComboBox _gizmoSpace = new() { ItemsSource = new[] { "World", "Local" }, SelectedIndex = 0, MinWidth = 80 };
    private readonly CheckBox _gizmoSnap = new() { Content = "Snap" };
    private readonly Button _modeMove = new() { Content = "Move" };
    private readonly Button _modeRotate = new() { Content = "Rotate" };
    private readonly Button _modeScale = new() { Content = "Scale" };
    private readonly Button _spaceWorld = new() { Content = "World" };
    private readonly Button _spaceLocal = new() { Content = "Local" };
    private readonly ToggleButton _snapToggle = new() { Content = "Snap" };
    private readonly Button _snapSettingsButton = new();
    private Flyout? _snapSettingsFlyout;
    private Action? _refreshSnapSettingsUi;
    private GizmoSnapSettings _snapSettings = GizmoSnapSettings.Default;
    private bool _viewportBarCompact;
    private readonly Border _viewportContextStrip = new()
    {
        Background = EditorVisuals.Header,
        BorderBrush = EditorVisuals.Line,
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(10, 0),
        Height = 30,
        IsVisible = false,
    };
    private readonly Border _viewportContextIconHost = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Border _viewportPlayFrame = new() { BorderBrush = EditorVisuals.Success, BorderThickness = new Thickness(0) };
    private GizmoSnapshot? _gizmoShown;
    private GizmoGrab? _gizmoGrab;
    private GizmoPlaneGrab? _gizmoPlaneGrab;
    private bool HasActiveSingleGizmo => _gizmoGrab is not null || _gizmoPlaneGrab is not null;
    private GizmoMode _gizmoGrabMode;
    private (long Id, GizmoMode Mode, GizmoGrab? Handle, GizmoPlaneGrab? Plane)? _groupGrab;
    private (int Mode, int Space, bool? Snap)? _singleGizmoSettings;
    private bool _syncingGizmoSettings;
    // Plan 0068 M3: the Inspector panel, rebuilt from the worker's snapshots (not while a field is being typed in).
    private readonly StackPanel _inspectorPanel = new() { Spacing = 8, Margin = new Thickness(10, 10, 10, 16) };
    private InspectorSnapshot? _inspectorShown;
    private InspectorSnapshot? _inspectorDeferred;
    private LocalTransform? _copiedTransform;
    private sealed record ActiveAxisScrub(
        EntityGuid Subject,
        TransformAxisScrub Scrub,
        Control TagControl,
        IPointer? Pointer,
        Action<Vector3> Display,
        Action CommitText);
    private ActiveAxisScrub? _axisScrub;
    private Flyout? _activeInspectorFlyout;
    private BatchInspectorSnapshot? _leaveBatchDeferred;
    private readonly List<Action> _refreshReferenceLabels = new();
    private readonly AssetBrowser _assetBrowser = new();
    private const string ColorTextureLabel = "sRGB color";
    private readonly ComboBox _textureKind = new() { ItemsSource = new[] { ColorTextureLabel, "Normal map", "Metallic-roughness", "Occlusion map" }, SelectedIndex = 0 };
    private readonly SelectableTextBlock _textureFormat = EditorVisuals.Details("");
    private readonly TextBox _textureName = new() { PlaceholderText = "Inbox texture name" };
    private readonly Button _textureRegister = new() { Content = "Register", IsEnabled = false };
    private readonly Button _textureResume = new() { Content = "Resume", IsEnabled = false };
    private readonly Button _textureRefresh = new() { Content = "Refresh", IsEnabled = false };
    private readonly SelectableTextBlock _textureState = EditorVisuals.Details("");
    private readonly DispatcherTimer _texturePoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private sealed class TextureImportView(TextureImportKind kind)
    {
        public TextureImportKind Mode { get; } = kind;
        public string Kind => Mode switch
        {
            TextureImportKind.MetallicRoughness => "Metallic-roughness map",
            TextureImportKind.Occlusion => "Occlusion map",
            TextureImportKind.Normal => "Normal map",
            _ => ColorTextureLabel
        };
        public TextureImportJob? Job;
        public long Task;
        public (string Name, ImportMode Mode)? Target;
        public bool Admission, Polling, Unknown, Writable;
        public ImportError? Error;
        public bool Committed => Job?.Failure?.Registration == RegistrationState.Committed;
        public bool Running => Job?.State == RebuildState.Running;
        public bool BlocksOtherWrites => Admission || Unknown || Running || Committed ||
            Job?.State == RebuildState.Succeeded;
    }
    private readonly TextureImportView[] _textureImports =
        [new(TextureImportKind.Color), new(TextureImportKind.Normal), new(TextureImportKind.MetallicRoughness), new(TextureImportKind.Occlusion)];
    private TextureImportView SelectedTextureImport => _textureImports[Math.Max(0, _textureKind.SelectedIndex)];
    private bool _textureRepair;
    private readonly ListBox _assetsList = new() { Height = 224 };
    private static readonly DataFormat<byte[]> AssetDragFormat = DataFormat.CreateBytesPlatformFormat(ViewportOleDropTarget.TokenFormat);
    private ViewportOleDropTarget? _viewportOleDrop;
    private MeshPlacementGesture? _viewportPlacement;
    private MeshPlacementHit? _viewportPlacementHit;
    private PlacementRay? _viewportPlacementRead;
    private readonly DispatcherTimer _viewportPlacementTimer = new() { Interval = TimeSpan.FromMilliseconds(67) };
    private readonly TextBlock _viewportPlacementFeedback = new() { TextTrimming = TextTrimming.CharacterEllipsis, IsVisible = false };
    private static string? AssetDragToken(DragEventArgs e) =>
        e.DataTransfer.TryGetValue(AssetDragFormat) is { Length: 16 } token ? Convert.ToHexStringLower(token) : null;
    private (AssetGuid Guid, PointerPressedEventArgs Event, Point Position)? _assetPress;
    private AssetDragIntent? _assetDrag;
    private bool _assetDropPending;
    private int _pendingSceneFieldEdits;
    private ulong _assetDropRequest, _assetDropInteraction;
    private Border? _assetDropHighlight;
    private readonly Dictionary<SceneAddress, AssetDropField> _assetDropFields = new();
    private (Control Surface, AssetDropField? Field)? _advertisedAssetDrop;
    private readonly TextBlock _rootDropLabel = EditorVisuals.Secondary("Drop mesh to add at scene root");
    private readonly TextBox _assetSearch = new() { PlaceholderText = "Search name, path or GUID" };
    private readonly ComboBox _assetTypes = new() { ItemsSource = new[] { "All types", "Mesh", "Texture", "Material", "Scene", "Environment" }, SelectedIndex = 0 };
    private readonly ComboBox _assetSort = new() { ItemsSource = new[] { "Name A–Z", "Name Z–A" }, SelectedIndex = 0 };
    private readonly ComboBox _assetGroup = new() { ItemsSource = new[] { "No grouping", "By type", "By source" }, SelectedIndex = 0 };
    private readonly Button _assetClearFilters = new() { Content = "Clear filters" };
    private readonly TextBlock _assetsState = new();
    private readonly AssetPreviewRequests _previewRequests = new();
    private readonly Button _previewMesh = new() { Content = "Preview geometry", IsEnabled = false };
    private readonly ComboBox _previewMaterial = new() { PlaceholderText = "Select a material", IsVisible = false };
    private readonly Button _previewPair = new() { Content = "Preview with material", IsEnabled = false, IsVisible = false };
    private readonly TextBlock _previewState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Image _previewImage = new() { Height = 192, Stretch = Stretch.Uniform, IsVisible = false };
    private IReadOnlyList<AssetSummary>? _previewCatalog;
    private SessionInfo? _previewSession;
    private bool _previewRetry, _previewUnavailable, _previewWithMaterial;
    private readonly Button _newMaterial = new() { Content = "New material", IsEnabled = false };
    private readonly Button _copyMaterial = new() { Content = "Duplicate", IsEnabled = false };
    private readonly Button _editMaterial = new() { Content = "Edit material", IsEnabled = false };
    private readonly Button _materialRefresh = new() { Content = "Refresh material status", IsEnabled = false };
    private readonly Button _materialResume = new() { Content = "Resume publication", IsVisible = false };
    private readonly SelectableTextBlock _materialState = EditorVisuals.Details("");
    private readonly DispatcherTimer _materialPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private MaterialSettlement _materialSettlement = new();
    private MaterialEditorWindow? _materialWindow;
    private readonly Button _locateSurfaceMaterial = new() { Content = "Locate Material" };
    private bool _materialPickArmed;
    private LocatedMaterialBinding? _locatedMaterial;
    private LocatedMaterialBinding? _materialCopyOrigin;
    private MaterialBindingReview? _publishedMaterialCopy;
    private SceneAddress? _locateMaterialFocus;
    private MaterialRead? _selectedMaterial;
    private AssetGuid? _materialReadTarget;
    private bool _materialPolling, _materialCanWrite, _materialSupported, _materialLegacy;
    private bool? _materialSupportsMetallicRoughness;
    private bool _materialResumeWithMetallicRoughness;
    private bool? _materialSupportsOcclusion;
    private bool _materialResumeWithOcclusion;
    private bool? _materialSupportsCombinedMaps;
    private bool _materialResumeWithCombinedMaps;
    private long _materialReadEpoch, _materialSurface;
    private readonly TextBlock _rebuildState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _renameTexture = new() { Content = "Rename…", IsVisible = false };
    private readonly Button _renamePublish = new() { Content = "Publish rename" };
    private readonly Button _renameCancel = new() { Content = "Cancel" };
    private readonly TextBox _renameLabel = new() { PlaceholderText = "Display name", MaxLength = 48 };
    private readonly SelectableTextBlock _renamePath = EditorVisuals.Details("");
    private StackPanel? _renameEditor;
    private GenerationId? _renameDraftGeneration;
    private string? _renameRequestContext;
    private bool _renameUnknown;
    private string _assetWriteLabel = "Rename";
    private readonly Button _moveTexture = new() { Content = "Move…", IsVisible = false };
    private readonly Button _movePublish = new() { Content = "Publish move" };
    private readonly Button _moveCancel = new() { Content = "Cancel" };
    private readonly TextBox _moveDestination = new() { PlaceholderText = "textures/folder/name.png", MaxLength = 257 };
    private readonly SelectableTextBlock _movePaths = EditorVisuals.Details("");
    private StackPanel? _moveEditor;
    private GenerationId? _moveDraftGeneration;
    private readonly Button _removeRegistration = new() { Content = "Remove registration…", IsVisible = false };
    private readonly Button _confirmRemoval = new() { Content = "Confirm removal", IsVisible = false };
    private readonly Button _cancelRemoval = new() { Content = "Cancel check", IsVisible = false };
    private readonly TextBlock _removalState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly DispatcherTimer _removalPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private TextureRemovalCheck? _removalReceipt;
    private bool _removalQueryPending;

    private readonly Button _rebuildStart = new() { Content = "Rebuild selected", IsEnabled = false };
    private readonly TextBlock _reimportInput = EditorVisuals.Secondary("");
    private readonly Button _viewReferences = new() { Content = "View References", IsVisible = false };
    private readonly Button _cancelReferences = new() { Content = "Cancel", IsVisible = false };
    private readonly ListBox _referenceResults = new() { MaxHeight = 170, IsVisible = false };
    private readonly SelectableTextBlock _referenceStatus = EditorVisuals.Details("");
    private readonly TextBlock _referenceScope = EditorVisuals.Secondary("Current Runtime catalog · direct material references");
    private readonly StackPanel _locatedSlots = EditorVisuals.Stack(4);
    private LocatedAssetReference? _shownReference;
    private bool _revealAssetFilters;
    private readonly Button _rebuildRefresh = new() { Content = "Refresh rebuild status", IsEnabled = false };
    private readonly TextBox _importName = new() { PlaceholderText = "Inbox name (without .gltf)" };
    private readonly Button _importRegister = new() { Content = "Register and publish", IsEnabled = false };
    private readonly Button _importResume = new() { Content = "Resume publication", IsEnabled = false };
    private readonly Button _importRefresh = new() { Content = "Refresh import status", IsEnabled = false };
    private readonly TextBlock _importState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _addMesh = new() { Content = "Add to Scene", IsEnabled = false };
    private readonly Button _updatePrefab = new() { Content = "Update from Selected Subtree…", IsVisible = false, Focusable = false };
    private StaticGroupIntent? _pendingPrefabUpdate;
    private StaticGroupIntent? _pendingPrefabSync;
    private bool _prefabSyncSupported;
    private readonly Button _reviewStaticGroupButton = new() { Content = "Review model update", IsVisible = false };
    private StaticGroupReimportWindow? _staticGroupReviewWindow;
    private StaticGroupIntent? _staticGroupReviewIntent;
    private object? _staticGroupReviewCatalog;

    private readonly Button _addGroup = new() { Content = "Add Group to Scene", IsVisible = false, Focusable = false };
    private StaticGroupIntent? _pendingGroupRead, _pendingGroupAdd;
    private bool _staticGroupAvailable;
    private readonly TextBlock _addMeshState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private bool _canAddMeshToDocument;
    private long _meshRequest, _meshDocumentLifetime;
    private readonly DispatcherTimer _importPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private ImportId? _importJob;
    private readonly DispatcherTimer _rebuildPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private RebuildId? _rebuildJob;
    private GenerationId? _activeAssetGeneration;
    private readonly StackPanel _assetDetails = new() { Spacing = 4 };
    private bool _assetsSync;
    private Button? _assetCopyGuid;
    private readonly TabControl _assetTabs = new();
    private TextBox? _nameBox;
    private AssetReferencePickerWindow? _referenceWindow;
    private bool _referenceBusy;
    private long _referenceLaunch;
    private Button? _referenceFocus;
    private readonly ViewportHost _viewport = new();
    private readonly TextBox _status = new();
    private readonly TextBox _notes = new();
    private readonly CheckBox _measureLatency = new() { Content = "Measure input latency (one more frame per update)" };
    private readonly Button _measureFrames = new() { Content = "Measure 600 frames" };
    private readonly Button _resetCamera = new() { Content = "Scene camera" };
    private readonly Button _focusSelection = new() { Content = "Focus selection" };
    private readonly ToggleButton _viewportGuides = new() { Content = "Guides", IsEnabled = false };
    private string? _navigationFeedback, _guideFeedback;
    private readonly ComboBox _viewDirection = new()
    {
        ItemsSource = new[] { "View direction", "Front", "Back", "Left", "Right", "Top", "Bottom" }, SelectedIndex = 0,
    };
    private readonly ComboBox _navigationSpeed = new()
    {
        ItemsSource = new[] { "Slow 0.5×", "Normal 1×", "Fast 2×" }, SelectedIndex = 1,
    };
    private readonly TextBlock _viewportNavFeedback = new() { TextTrimming = TextTrimming.CharacterEllipsis, Height = 18 };
    private readonly TextBox _sizeBox = new() { PlaceholderText = "WxH, e.g. 1280x720", Width = 150 };
    private readonly Button _applySize = new() { Content = "Set viewport size" };
    private (int Width, int Height)? _targetSize;
    private int _sizeCorrections;
    private EditorCamera _camera = new();
    private readonly DispatcherTimer _uiTicker = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly List<double> _uiGaps = new();
    private long _lastUiTick = Stopwatch.GetTimestamp();
    private long _uiWindowStart = Stopwatch.GetTimestamp();

    private RuntimeProcess? _runtime;
    private EditorWorker? _worker;
    private SceneSnapshot? _scene;
    private bool _cameraInitialized;
    private bool _navigationSupported, _navigationReady, _navigationPending, _navigationToolbarPointer;
    private long _viewportCameraIntent;
    private CameraPose? _sceneProjection;
    private readonly ViewportNavigationSession _viewportNav = new();
    private long _lastFlyTick;
    private string _runtimeLine = "starting the Runtime...";
    private string _pickLine = "";
    private string _cameraLine = "";
    private string _inputLine = "";
    private string _uiLine = "";
    private string _measureLine = "";
    // Plan 0066 M1.
    private readonly DragRecorder? _recorder;
    private (int X, int Y)? _dragPress;
    private bool _driving;

    public MainWindow(EditorOptions options)
    {
        _options = options;
        _sceneDisplayName = InitialSceneDisplayName(options);
        _renderDocEnabled = options.EnableRenderDoc;
        if (!options.DisableWorkspaceSettings && !options.MeasureDrag && !options.MeasureOverlay && options.ViewportSize is null)
            _workspaceStore = options.WorkspaceSettings ?? WorkspaceLayoutStore.CurrentUser();
        if (options.SavedSceneCheckout is { } checkout && options.SavedSceneCMake is { } cmake &&
            options.SavedSceneAppHost is not null &&
            options.Scene != "saved_scene" && options.CatalogPath is null && options.AttachSession is null &&
            !options.MeasureDrag && !options.MeasureOverlay)
            _savedWorkspace = new(checkout, cmake, _workDirectory, retainForWindow: true);
        _activeWorkspaceScene.Text = "Current scene: " + _sceneDisplayName;
        _log = new EditorLog(Path.Combine(_workDirectory, "editor.log"));
        _log.Write("editor: runtime " + options.RuntimePath + ", scene " +
            (options.SceneGuid is not null ? options.SceneGuid + (options.CatalogPath is not null ? " catalog " + options.CatalogPath : "") : _sceneDisplayName));
        Title = options.ProjectManifest is { } pm
            ? "Atlantis Editor · " + pm.Name
            : "Atlantis Editor · " + _sceneDisplayName;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 36;
        if (options.MeasureDrag)
        {
            _recorder = new DragRecorder();
            if (options.AttachSession is null)
            {
                WindowState = WindowState.Maximized;  // Phase 1 measured maximized (Viewport 2374x1320 on the reference machine)
            }
            else
            {
                // The control: the left half of the screen, leaving the Runtime's own window visible beside it.
                Opened += (_, _) =>
                {
                    if (Screens.Primary is not { } screen) return;
                    PixelRect area = screen.WorkingArea;
                    Position = area.Position;
                    Width = area.Width / 2.0 / RenderScaling;
                    Height = area.Height / RenderScaling;
                };
            }
            Title +=options.AttachSession is null ? " - measure drag (embedded)" : " - measure drag (control, unembedded)";
            _log.Write("measure drag: " + (options.AttachSession is null ? "embedded" : "attached to " + options.AttachSession));
        }
        Width = 1400;
        Height = 890;

        _status.IsReadOnly = true;
        _status.AcceptsReturn = true;
        _status.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _status.Height = 96;
        _notes.PlaceholderText = "Type here (keyboard focus check)";
        _entities.SelectionMode = SelectionMode.Multiple;
        _entities.AddHandler(KeyDownEvent, OnHierarchyKeyDown, RoutingStrategies.Tunnel);
        _entities.BorderThickness = new Thickness(0);
        _entities.Background = EditorVisuals.Pane;
        _entities.ContainerPrepared += (_, e) =>
        {
            var item = e.Container;
            item.Classes.Add("workspace-hierarchy-row");
            var row = (HierarchyRow)_entities.Items[e.Index]!;
            var display = FormatHierarchyRowDisplay(row);
            AutomationProperties.SetName(item, display.VisibleText);
            AutomationProperties.SetHelpText(item, display.HelpText);
        };
        _entities.ItemTemplate = new FuncDataTemplate<HierarchyRow>((row, _) => BuildHierarchyRow(row));
        _entities.SelectionChanged += (_, _) => OnHierarchySelected();
        _entities.AddHandler(PointerPressedEvent, OnHierarchyPointerPressed, RoutingStrategies.Tunnel);
        _entities.AddHandler(PointerMovedEvent, OnHierarchyPointerMoved, RoutingStrategies.Tunnel);
        _entities.AddHandler(PointerReleasedEvent, (_, _) => _hierarchyPress = null, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(_entities, true);
        DragDrop.AddDragOverHandler(_entities, OnHierarchyDragOver);
        DragDrop.AddDragLeaveHandler(_entities, (_, _) => ClearHierarchyDropFeedback());
        DragDrop.AddDropHandler(_entities, OnHierarchyDrop);

        _sceneStatisticsButton.Click += (_, _) => OpenSceneStatistics();
        Content = BuildWorkspace();

        _viewport.WindowCreated += OnViewportWindowForProject;
        _viewport.WindowDestroyed += () =>
        {
            CancelViewportNavigation();
            RetireViewportOleTarget(expireRelease: true);
            _worker?.SetViewportExtent(0, 0);
            ++_pickRequest;
            _log.Write("viewport host window destroyed");
        };
        Deactivated += (_, _) => CancelViewportNavigation();
        _measureFrames.Click += (_, _) =>
        {
            _measureLine = "measuring 600 frames...";
            UpdateStatus();
            _worker?.Measure(600);
        };
        _resetCamera.Click += (_, _) => ResetToSceneCamera();
        _focusSelection.Click += (_, _) => NavigateViewport(_selection.Nodes);
        _viewportGuides.IsCheckedChanged += (_, _) =>
        {
            ShowGuideFeedback(null);
            _worker?.SetGuidesEnabled(_viewportGuides.IsChecked == true);
        };
        InitializeBistroViews();
        InitializeBookmarks();
        InitializeGlassDiagnostic();
        InitializeRenderLooks();
        InitializeSceneEnvironment();
        _locateSurfaceMaterial.Click += (_, _) =>
        {
            if (BistroLocatorProtected())
            { ShowNavigationMessage("Finish the current draft or gesture before locating a material."); return; }
            _glassPickArmed = false;
            _materialPickArmed = !_materialPickArmed;
            ShowNavigationMessage(_materialPickArmed ? "Click an opaque surface to locate its material." : "Material location canceled.");
        };
        foreach (Control control in new Control[] { _resetCamera, _focusSelection, _viewDirection, _navigationSpeed, _viewportGuides, _bistroViews, _viewBookmarks, _locateSurfaceMaterial, _locateGlass })
            control.AddHandler(PointerPressedEvent, (_, _) =>
            {
                _navigationToolbarPointer = true;
                Dispatcher.UIThread.Post(() => _navigationToolbarPointer = false, DispatcherPriority.Input);
            }, RoutingStrategies.Tunnel);
        _viewDirection.SelectionChanged += (_, _) =>
        {
            int selected = _viewDirection.SelectedIndex;
            if (selected <= 0) return;
            _viewDirection.SelectedIndex = 0;
            NavigateViewport(direction: (ViewDirection)(selected - 1));
        };
        UpdateViewportNavigationActions();
        _gizmoMode.SelectionChanged += (_, _) => { SyncGizmoSegments(); SendGizmoSettings(); };
        _gizmoSpace.SelectionChanged += (_, _) => { SyncGizmoSegments(); SendGizmoSettings(); };
        _gizmoSnap.IsCheckedChanged += (_, _) => { SyncGizmoSegments(); SendGizmoSettings(); };
        SetupSceneObjectMenu();
        _duplicate.Click += (_, _) => DuplicateSelectedSubtree();
        _prefabName.TextChanged += (_, _) => UpdateSavePrefab();
        _savePrefab.Click += (_, _) => SaveSelectedPrefab();
        ToolTip.SetShowOnDisabled(_duplicate, true);
        _undo.Click += (_, _) => ExecuteWorkspaceUndo();
        _redo.Click += (_, _) => ExecuteWorkspaceRedo();
        _save.Click += (_, _) => SaveWorkspaceDocument();
        _reopen.AddHandler(PointerPressedEvent, (_, _) => _leaveArmed = true, RoutingStrategies.Tunnel);
        _reopen.AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(() => _leaveArmed = false),
            RoutingStrategies.Tunnel);
        _reopen.Click += async (_, _) => await AskToLeave(reopen: true);
        _reviewRecovery.Click += async (_, _) =>
        {
            if (_recoveryUnknown && _worker is { } worker)
            {
                var checkedState = await worker.CheckOriginalRecovery();
                if (!ReferenceEquals(worker, _worker) || _shuttingDown) return;
                _recoveryLine.Text = checkedState.Diagnostic ?? (checkedState.Status?.Copy?.Pending == true
                    ? "The original Runtime still has a pending copy. Review it again from a live Editor connection."
                    : "No pending recovery copy was observed on the original Runtime. Inspect the current document.");
                return;
            }
            await ReviewRecovery();
        };
        _saveAsName.TextChanged += (_, _) => UpdateSaveAsButton();
        _saveAs.Click += (_, _) => SaveSceneCopy();
        _newSceneName.TextChanged += (_, _) => UpdateNewSceneButton();
        _newScene.Click += (_, _) => CreateScene();
        _retryApply.Click += (_, _) => TriggerRetryApply();
        _statusRetryApply.Click += (_, _) => TriggerRetryApply();
        WirePlaytest();
        _pause.Click += (_, _) => _worker?.Pause();
        _step.Click += (_, _) => _worker?.StepFrame();
        Deactivated += (_, _) => CancelAxisScrub();
        Deactivated += (_, _) => CancelScalarScrub();
        Deactivated += (_, _) => CancelGizmoGesture();
        Deactivated += (_, _) => CancelMarquee();
        Deactivated += (_, _) => CancelGroupGesture();
        Deactivated += (_, _) => CancelAlignment();
        Deactivated += (_, _) => RetireMenuNavigation();
        Deactivated += (_, _) => RetireViewportOleTarget(expireRelease: true);
        ScalingChanged += (_, _) => CancelMarquee();
        ScalingChanged += (_, _) => RetireViewportOleTarget(expireRelease: true);
        PositionChanged += (_, _) => RetireViewportOleTarget(expireRelease: true);
        _viewportPlacementTimer.Tick += (_, _) => PreviewViewportPlacement();
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.Source is not Control next || TopLevel.GetTopLevel(next) != this) return;
            if (_activeWorkspaceMenu is null && _menuFocus is not null && !_menuSwitching &&
                !_workspaceMenus.Any(menu => ReferenceEquals(menu.Trigger, next)))
                _menuFocus = null;
            if (!ReferenceEquals(next, _boxSelect) && !ReferenceEquals(next, _reopen) && !ReferenceEquals(next, _resetWorkspaceLayout) &&
                !ReferenceEquals(next, _toolbarResetLayout) && !ReferenceEquals(next, _selectionBack) && !ReferenceEquals(next, _selectionForward) &&
                !ReferenceEquals(next, _savedOpenHere) && !ReferenceEquals(next, _play))
                SettleInspectorBlur();
        }, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (PlaytestActive)
            {
                if (e.Key == Key.Escape) { ReleasePlaytestInput(); e.Handled = true; }
                else if (!ReferenceEquals(FocusManager?.GetFocusedElement(), _play)) e.Handled = true;
                return;
            }
            if (HandleMainMenuKey(e)) return;
            if (e.Key == Key.R && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && _reopen.IsEnabled)
            {
                e.Handled = true;
                _ = AskToLeave(reopen: true);
                return;
            }
            EditorShortcutKey shortcutKey = ToShortcutKey(e.Key);
            if (_viewportNav.IsFlyActive &&
                EditorShortcuts.ToFlyKey(shortcutKey) is var flyKey && flyKey != ViewportFlyKeys.None)
            {
                _viewportNav.SetFlyKey(flyKey, down: true);
                e.Handled = true;
                return;
            }
            EditorShortcutCommand command = EditorShortcuts.Resolve(
                shortcutKey, ToShortcutModifiers(e.KeyModifiers), CurrentShortcutContext());
            if (command != EditorShortcutCommand.None && ExecuteEditorShortcut(command))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            ViewportFlyKeys flyKey = EditorShortcuts.ToFlyKey(ToShortcutKey(e.Key));
            if (flyKey != ViewportFlyKeys.None) _viewportNav.SetFlyKey(flyKey, down: false);
            if (!PlaytestActive) EnterMainMenuFromAlt(e);
        }, RoutingStrategies.Tunnel);
        _destroy.Click += (_, _) => DestroySelectedSubtrees();
        _toRoot.Click += (_, _) =>
        {
            if (CaptureSelectedReparent() is { } source) SubmitReparent(source, null, drag: false);
        };
        _moveUp.Click += (_, _) => MoveSelectedSibling(SiblingDirection.Up);
        _moveDown.Click += (_, _) => MoveSelectedSibling(SiblingDirection.Down);
        _pickUp.Click += (_, _) =>
        {
            _pickedUp = CaptureSelectedReparent();
            if (_pickedUp is { } source) ShowReparentState($"Picked up {source.Node}. Select its new parent.");
            UpdateHierarchyActions();
        };
        _moveHere.Click += (_, _) =>
        {
            if (_pickedUp is { } source && SelectedReparentRow() is { } target)
            {
                _pickedUp = null;
                SubmitReparent(source, target, drag: false);
            }
        };
        _applySize.Click += (_, _) => ApplyViewportSize();
        _measureLatency.IsCheckedChanged += (_, _) =>
        {
            if (_worker is not null) _worker.MeasureLatency = _measureLatency.IsChecked == true;
        };
        _uiTicker.Tick += (_, _) => OnUiTick();
        _uiTicker.Start();
        Closing += (_, e) =>
        {
            if (_leaveCloseApproved)
            {
                _leaveCloseApproved = false;
                _shuttingDown = true;
                RetireAssetDrop();
                Shutdown();
                return;
            }
            e.Cancel = true;
            if (PlaytestActive)
            {
                RequestPlaytestStop(() => _ = AskToLeave(reopen: false));
                return;
            }
            if (_sceneSwitchCancellation is not null)
            {
                if (_stagedRuntime is not null) _sceneSwitchCancellation.Cancel();
                return;
            }
            if (_savedAttempts.Busy)
            {
                _savedOpenResult.Text = "Wait for the saved scene operation to finish, then close again.";
                _assetTabs.SelectedIndex = 2;
                return;
            }
            _ = AskToLeave(reopen: false);
        };
        UpdateStatus();
    }

    private Control BuildWorkspace()
    {
        bool diagnosticMode = _options.MeasureDrag || _options.MeasureOverlay;
        EditorVisuals.WorkspaceGlyph(_create, EditorVisuals.Plus, "");
        _create.MinHeight = 22;
        _create.MinWidth = 22;
        _create.Width = 22;
        _create.Height = 22;
        _create.Padding = new Thickness(2);
        AutomationProperties.SetName(_create, "Create node");
        ToolTip.SetTip(_create, "Create node");
        var commands = new WorkspaceChromeControl(BuildWorkspaceCommandBar());

        var sceneFiles = EditorVisuals.Scroll(EditorVisuals.Stack(4,
            EditorVisuals.Actions(_reopen, _reviewRecovery), _recoveryLine));
        sceneFiles.MaxHeight = 112;
        _newSceneState.Text = NewSceneHint();
        var sceneSection = EditorVisuals.Disclosure("Scene files", sceneFiles);
        sceneSection.Classes.Add("inspector-disclosure");
        sceneSection.Resources["ExpanderMinHeight"] = 24.0;
        sceneSection.Resources["ExpanderHeaderBackground"] = EditorVisuals.Pane;
        sceneSection.Resources["ExpanderHeaderBackgroundPointerOver"] = EditorVisuals.Header;
        sceneSection.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        sceneSection.FontSize = 11.5;
        sceneSection.Foreground = EditorVisuals.Subtle;
        sceneSection.Padding = new Thickness(6, 0);
        var sceneFooter = new Border
        {
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = EditorVisuals.Pane,
            Child = sceneSection,
        };

        // Spec 0201 R4 / ADR 0242 D3: centered in-window overlay modal hosting _newSceneName and _saveAsName
        // so File -> New scene / Save As… never squeezes the Hierarchy tree, while keeping fields directly focusable.
        _sceneFileModalTitle = EditorVisuals.Heading("New Scene", 13.5);
        var modalClose = new Button { Content = "Close", MinWidth = 24, MinHeight = 24, Width = 24, Height = 24, Padding = new Thickness(2) };
        EditorVisuals.WorkspaceGlyph(modalClose, EditorVisuals.Clear, "");
        AutomationProperties.SetName(modalClose, "Close scene file dialog");
        modalClose.Click += (_, _) => CloseSceneFileModal();
        var modalHeader = new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10),
            Child = EditorVisuals.Columns("*,Auto", _sceneFileModalTitle, modalClose),
        };
        _newSceneName.HorizontalAlignment = HorizontalAlignment.Stretch;
        _newSceneName.MinWidth = 220;
        _newSceneName.Margin = new Thickness(0, 0, 6, 0);
        _saveAsName.HorizontalAlignment = HorizontalAlignment.Stretch;
        _saveAsName.MinWidth = 220;
        _saveAsName.Margin = new Thickness(0, 0, 6, 0);
        _newScene.Classes.Add("editor-primary");
        _saveAs.Classes.Add("editor-primary");
        var newSection = EditorVisuals.Stack(8,
            EditorVisuals.Secondary("Enter a name for the new starter scene:"),
            EditorVisuals.Columns("*,Auto", _newSceneName, _newScene),
            _newSceneState);
        var saveAsSection = EditorVisuals.Stack(8,
            EditorVisuals.Secondary("Enter a name for the saved scene copy:"),
            EditorVisuals.Columns("*,Auto", _saveAsName, _saveAs),
            _saveAsState);
        _sceneFileNewSection = newSection;
        _sceneFileSaveAsSection = saveAsSection;
        var modalCard = new Border
        {
            Width = 420,
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = EditorVisuals.Stack(0, modalHeader, new Border
            {
                Padding = new Thickness(14, 12),
                Child = EditorVisuals.Stack(8, newSection, saveAsSection),
            }),
        };
        modalCard.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                CloseSceneFileModal();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _sceneFileModal = new Border
        {
            Background = new SolidColorBrush(Color.FromUInt32(0x88000000)),
            Opacity = 0,
            IsHitTestVisible = false,
            ZIndex = 50,
            Child = modalCard,
        };
        _sceneFileModal.PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, _sceneFileModal)) CloseSceneFileModal();
        };
        _duplicateState.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        _duplicateState.IsVisible = false;
        var structuralButtons = EditorVisuals.Scroll(EditorVisuals.Actions(
            _duplicate, _destroy, _toRoot, _pickUp, _moveHere, _moveUp, _moveDown));
        structuralButtons.MaxHeight = 130;
        _batchRename.Click += (_, _) => OpenBatchRename();
        var structural = new Border
        {
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6),
            IsVisible = false,
            Child = EditorVisuals.Stack(4, BuildNamedSelectionAction(), structuralButtons, _batchRename,
                BuildVisibilityHierarchyActions(),
                EditorVisuals.Actions(_prefabName, _savePrefab), _duplicateState),
        };
        var actions = _hierarchyActions;
        EditorVisuals.WorkspaceGlyph(actions, EditorVisuals.More, "");
        actions.MinHeight = 22;
        actions.MinWidth = 22;
        actions.Width = 22;
        actions.Height = 22;
        actions.Padding = new Thickness(2);
        AutomationProperties.SetName(actions, "Hierarchy actions");
        ToolTip.SetTip(actions, "Actions");
        actions.IsCheckedChanged += (_, _) => structural.IsVisible = actions.IsChecked == true;

        var historyButtons = BuildSelectionHistoryButtons();
        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { historyButtons, _create, actions },
        };
        _hierarchyHeaderCount.FontFamily = EditorVisuals.MonoFont;
        _hierarchyHeaderCount.FontSize = 10.5;
        _hierarchyHeaderCount.Foreground = EditorVisuals.Subtle;
        _hierarchyHeaderCount.VerticalAlignment = VerticalAlignment.Center;
        var countPill = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(5, 1),
            Margin = new Thickness(5, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _hierarchyHeaderCount,
        };
        _hierarchyHeader = new Border
        {
            Height = 36,
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 0, 4, 0),
            Child = EditorVisuals.Columns("Auto,*,Auto", EditorVisuals.SectionTitle("Hierarchy"), countPill, headerRight),
        };
        _rootDropZone = new Border
        {
            Background = EditorVisuals.AccentSoft,
            BorderBrush = EditorVisuals.AccentLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(8, 0, 8, 6),
            Padding = new Thickness(8, 8),
            IsVisible = false,
            Child = WorkspaceRow(EditorVisuals.WorkspaceIcon(EditorVisuals.Plus, EditorVisuals.Accent, 14), _rootDropLabel),
        };
        _rootDropLabel.TextWrapping = TextWrapping.NoWrap;
        _rootDropLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _rootDropLabel.Foreground = EditorVisuals.Accent;
        _rootDropLabel.Margin = new Thickness(6, 0, 0, 0);
        ConfigureAssetDropTarget(_rootDropZone, _rootDropZone, null);

        _reparentState.TextWrapping = TextWrapping.Wrap;
        _reparentState.Margin = new Thickness(8, 0, 8, 4);
        ShowReparentState("");
        _hierarchyDropFeedback.Children.Add(_hierarchyDropLine);
        _hierarchyDropFeedback.Children.Add(_hierarchyDropLabel);
        var hierarchy = new HierarchyPaneControl(
            _hierarchyHeader,
            countPill,
            structural,
            BuildHierarchyFilters(),
            _rootDropZone,
            _reparentState,
            sceneFooter,
            new Grid { Children = { _entities, _hierarchyDropFeedback } });
        AutomationProperties.SetName(_entities, "Scene hierarchy");

        ConfigureVisibilityControls();
        var viewportBar = new ViewportCommandBarControl(
            BuildViewportCommandBar(), BuildViewportContextStrip(), BuildAlignmentControls());
        var view = new DockPanel { Background = EditorVisuals.Inset };
        AddDocked(view, viewportBar, Avalonia.Controls.Dock.Top);
        _bistroViewportArea.Children.Add(_viewport);
        _viewportPlayFrame.Child = _bistroViewportArea;
        view.Children.Add(_viewportPlayFrame);
        AutomationProperties.SetName(_gizmoMode, "Transform mode");
        AutomationProperties.SetName(_gizmoSpace, "Coordinate space");
        AutomationProperties.SetName(_resetCamera, "Reset to scene camera");
        AutomationProperties.SetName(_focusSelection, "Focus selection");
        AutomationProperties.SetName(_viewDirection, "View direction");
        AutomationProperties.SetName(_navigationSpeed, "Navigation speed");
        AutomationProperties.SetName(_viewportGuides, "Authoring camera and light guides");
        ToolTip.SetTip(_viewportGuides, "Show read-only authoring camera and light guides for one selected node.");

        var tabs = new List<TabItem>
        {
            new() { Header = "Inspector", Tag = WorkspaceTab.Inspector, HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Sliders),
                    Content = new InspectorPaneControl(BuildInspectorModes()) },
            new() { Header = "Assets", Tag = WorkspaceTab.Assets, HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Catalog),
                    Content = new AssetsPaneControl(BuildAssetsPanel()) }
        };
        // Assets and Inspector share this pane. A valid local drag can reveal
        // Inspector via its header without making the tab itself a drop target.
        DragDrop.SetAllowDrop(tabs[0], true);
        DragDrop.AddDragOverHandler(tabs[0], (_, e) =>
        {
            if (_assetDrag is not { } drag || !drag.Matches(AssetDragToken(e))) return;
            _assetTabs.SelectedIndex = 0;
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        });
        if (_savedWorkspace is not null)
            tabs.Add(new TabItem { Header = "Saved Scenes", Tag = WorkspaceTab.SavedScenes, HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.File),
                Content = new SavedScenesPaneControl(BuildSavedScenePanel()) });
        _assetTabs.Background = EditorVisuals.Pane;
        _assetTabs.Classes.Add("workspace-tabs");
        _assetTabs.ItemsSource = tabs;
        _assetTabs.SelectionChanged += (_, e) =>
        {
            // Lists and the type filters also raise SelectionChanged.
            if (!ReferenceEquals(e.Source, _assetTabs)) return;
            _postProcessingMode.IsVisible = _assetTabs.SelectedIndex == 0;
            UpdateProjectInspectorModeButtons();
            SyncPreviewSelection();
            if (_assetTabs.SelectedIndex == 1)
            {
                if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();
                RefreshGroupAsset();
                QueryMaterial();
                foreach (var state in _textureImports) QueryTexture(state);
            }
            else
            {
                RetireGroupAsset();
                _assetBrowser.CancelPendingDependents();
                _assetBrowser.CancelRename();
                _assetBrowser.CancelMove();
                _assetBrowser.CancelRemoval();
                UpdateRebuildButtons();
            }
            if (_assetTabs.SelectedIndex != 1) ++_projectIntent;
            else if (_projectVisible && _projectScan is null) RefreshProject();
            if (_assetTabs.SelectedIndex == 2) RefreshSavedScenes();
        };
        var rightHeaderBg = new Border
        {
            Height = 36,
            Background = EditorVisuals.Header,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        var rightPane = new Grid { Background = EditorVisuals.Pane, Children = { rightHeaderBg, _assetTabs, _gameplaySchemaMode, _postProcessingMode } };
        bool compactTabs = false;
        rightPane.SizeChanged += (_, e) =>
        {
            bool next = e.NewSize.Width < 360;
            if (next == compactTabs) return;
            compactTabs = next;
            tabs[0].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Sliders, showIcon: !next);
            tabs[1].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Catalog, showIcon: !next);
            if (tabs.Count > 2) tabs[2].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.File, showIcon: !next);
            UpdateRenderingTogglePresentation(next);
        };

        var grid = EditorVisuals.Columns("220,5,*,5,368", hierarchy,
            new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = EditorVisuals.Canvas },
            view,
            new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = EditorVisuals.Canvas }, rightPane);
        if (!diagnosticMode)
        {
            MinWidth = 960;
            MinHeight = 600;
            grid.ColumnDefinitions[0].MinWidth = WorkspaceLayout.MinimumHierarchy;
            grid.ColumnDefinitions[2].MinWidth = WorkspaceLayout.MinimumViewport;
            grid.ColumnDefinitions[4].MinWidth = WorkspaceLayout.MinimumRight;
            SetupWorkspaceLayout(grid, tabs);
        }
        _postProcessingMode.IsVisible = _assetTabs.SelectedIndex == 0;
        UpdateProjectInspectorModeButtons();

        _retryApply.Content = "Apply";
        AutomationProperties.SetName(_retryApply, "Apply current document or retry");
        var statusToggle = new ToggleButton { Content = "Status details" };
        var diagnosticsToggle = new ToggleButton { Content = "Diagnostics", IsChecked = diagnosticMode };
        var applyDetail = EditorVisuals.Details("");
        applyDetail.Bind(TextBlock.TextProperty, _applyLine.GetObservable(TextBlock.TextProperty));
        var editDetail = EditorVisuals.Details("");
        editDetail.Bind(TextBlock.TextProperty, _editLine.GetObservable(TextBlock.TextProperty));
        var runtimeDetail = EditorVisuals.Details("");
        runtimeDetail.Bind(TextBlock.TextProperty, _connectionLine.GetObservable(TextBlock.TextProperty));
        var statusDetails = EditorVisuals.Scroll(EditorVisuals.Stack(3, runtimeDetail, editDetail, applyDetail));
        statusDetails.MaxHeight = 130;
        statusDetails.IsVisible = false;
        statusToggle.IsCheckedChanged += (_, _) => statusDetails.IsVisible = statusToggle.IsChecked == true;

        _status.MaxHeight = 105;
        var diagnosticPanel = EditorVisuals.Scroll(EditorVisuals.Stack(4,
            EditorVisuals.Actions(_notes, _measureLatency, _measureFrames, _sizeBox, _applySize), _status));
        diagnosticPanel.MaxHeight = 162;
        diagnosticPanel.IsVisible = diagnosticMode;
        diagnosticsToggle.IsCheckedChanged += (_, _) => diagnosticPanel.IsVisible = diagnosticsToggle.IsChecked == true;
        var tasksToggle = new ToggleButton { Content = "Tasks & Issues" };
        _tasksPanel = new TaskIssuesPanel(_taskIssues, CanLocateTask, LocateTask);
        tasksToggle.IsCheckedChanged += (_, _) =>
        {
            _tasksPanel.IsVisible = tasksToggle.IsChecked == true;
            _tasksPanel.Refresh();
        };
        Control? projectIssues = BuildProjectIssuesControl(out ToggleButton? projectIssuesToggle);
        var mainMenu = BuildMainMenuBar(sceneSection, tasksToggle, diagnosticsToggle, projectIssuesToggle);
        var status = new WorkspaceChromeControl(BuildWorkspaceStatus(tasksToggle, statusToggle, diagnosticsToggle));
        var rows = new List<Control> { mainMenu, commands, grid, status, _tasksPanel, statusDetails, diagnosticPanel };
        if (projectIssues is not null) rows.Add(projectIssues);
        var root = new Grid { RowDefinitions = new RowDefinitions(projectIssues is not null ? "Auto,Auto,*,Auto,Auto,Auto,Auto,Auto" : "Auto,Auto,*,Auto,Auto,Auto,Auto") };
        foreach (Control control in rows)
        {
            Grid.SetRow(control, root.Children.Count);
            root.Children.Add(control);
        }
        Grid.SetRow(_sceneFileModal, 1);
        Grid.SetRowSpan(_sceneFileModal, rows.Count - 1);
        root.Children.Add(_sceneFileModal);
        Control paletteOverlay = BuildCommandPaletteOverlay();
        Grid.SetRow(paletteOverlay, 1);
        Grid.SetRowSpan(paletteOverlay, rows.Count - 1);
        root.Children.Add(paletteOverlay);
        return root;
    }

    private void UpdateStatus()
    {
        UpdateWorkspaceReset();
        string size = _viewport.Window is { } w ? "viewport " + w.Width + "x" + w.Height + " px   " : "";
        _connectionLine.Text = _runtimeLine;
        bool failed = _referenceSessionFailed || _runtimeLine.StartsWith("session failed", StringComparison.OrdinalIgnoreCase);
        bool connected = !failed && _worker is not null &&
            (_runtimeLine.StartsWith("Runtime ", StringComparison.OrdinalIgnoreCase) ||
             _runtimeLine.StartsWith("Attached ", StringComparison.OrdinalIgnoreCase));
        _connectionShort.Text = failed ? "Disconnected" : connected ? "Connected" : "Connecting";
        _connectionDot.Fill = failed ? EditorVisuals.Error : connected ? EditorVisuals.Success : EditorVisuals.Warning;
        if (_connectionBadge is not null) ToolTip.SetTip(_connectionBadge, _runtimeLine);
        _status.Text = string.Join("\n", new[] { _runtimeLine, _pickLine + "   " + _cameraLine, size + _inputLine + "   " + _uiLine, _measureLine }
                                         .Where(line => !string.IsNullOrWhiteSpace(line)));
    }

    private void Shutdown()
    {
        ShutdownStandaloneProjectWorkflow();
        _bistroLayoutTimer.Stop();
        _bistroCompare?.Close();
        _assetBrowser.CancelPendingDependents();
        EndPreviewSession();
        _uiTicker.Stop();
        _texturePoll.Stop();
        _materialPoll.Stop(); _materialWindow?.Close(); _materialWindow = null;
        _materialStudioWindow?.Close(); _materialStudioWindow = null;
        _importPoll.Stop();
        _rebuildPoll.Stop();
        ++_referenceLaunch; _referenceWindow?.Close(); _referenceWindow = null;
        if (!_driving) WriteDragReport();  // a manual run's report (a driven run writes its own)
        ResetReparent(null);
        _worker?.Dispose();
        _worker = null;
        if (_runtime is not null)
        {
            // Destroying the host window destroys the Runtime's child: the Runtime sees its parent go and exits.
            long start = Stopwatch.GetTimestamp();
            _viewport.Window?.Dispose();
            int? code = _runtime.WaitForExit(TimeSpan.FromSeconds(10));
            _log.Write(string.Format(CultureInfo.InvariantCulture, "runtime {0} after {1:F0} ms",
                                     code is int c ? "exited with " + c : "did not exit: killed",
                                     Stopwatch.GetElapsedTime(start).TotalMilliseconds));
            _runtime.Dispose();
            _runtime = null;
        }
        _activeBuildPin?.Dispose();
        _activeBuildPin = null;
        _savedWorkspace?.CloseWindowReuse();
        if (_bistroUnknownPath is string capture) DeleteBistroOutput(capture);
        _log.Dispose();
    }
}
