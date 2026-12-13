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
    public string? RenderPath { get; init; }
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
    private bool _workspaceSplitterDragging;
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
    private bool _creatingObject;
    private readonly Button _duplicate = new() { Content = "Duplicate subtree", IsEnabled = false };
    private readonly TextBox _prefabName = new() { PlaceholderText = "Prefab name", MinWidth = 116, MaxLength = 48 };
    private readonly Button _savePrefab = new() { Content = "Save as Prefab", Focusable = false, IsEnabled = false };
    private bool _savingPrefab;
    private readonly Button _destroy = new() { Content = "Destroy subtree" };
    private readonly TextBlock _duplicateState = EditorVisuals.Secondary("");
    private bool _duplicating;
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
    private bool _leaveInputStale, _leaveInProgress, _leaveArmed, _leaveCloseApproved, _shuttingDown;
    private readonly Button _saveAs = new() { Content = "Save As", IsEnabled = false };
    private readonly TextBox _saveAsName = new() { PlaceholderText = "Copy name", Width = 115, MaxLength = 48 };
    private readonly TextBlock _saveAsState = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private long _saveAsRequest;
    private bool _saveAsPending;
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
    private bool _reparentPending;
    private bool _siblingMovePending;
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
    private bool _assetDragSourceRunning;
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
    private bool _canAddMeshToDocument, _addingMesh;
    private long _meshRequest, _meshDocumentLifetime;
    private readonly DispatcherTimer _importPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private ImportId? _importJob;
    private bool _importPending, _importRunning;
    private readonly DispatcherTimer _rebuildPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private RebuildId? _rebuildJob;
    private GenerationId? _activeAssetGeneration;
    private bool _rebuildPending, _rebuildRunning;
    private readonly StackPanel _assetDetails = new() { Spacing = 4 };
    private bool _assetsSync;
    private Button? _assetCopyGuid;
    private readonly TabControl _assetTabs = new();
    private TextBox? _nameBox;
    private AssetReferencePickerWindow? _referenceWindow;
    private bool _referenceBusy, _referenceSessionFailed;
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
        Title = "Atlantis Editor · " + _sceneDisplayName;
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

        _viewport.WindowCreated += OnViewportWindow;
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
        _undo.Click += (_, _) => _worker?.Undo();
        _redo.Click += (_, _) => _worker?.Redo();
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
        var commands = BuildWorkspaceCommandBar();

        var sceneFiles = EditorVisuals.Scroll(EditorVisuals.Stack(4,
            EditorVisuals.Actions(_reopen, _reviewRecovery), _recoveryLine,
            EditorVisuals.Actions(_newSceneName, _newScene), _newSceneState,
            EditorVisuals.Actions(_saveAsName, _saveAs), _saveAsState));
        sceneFiles.MaxHeight = 164;
        _newSceneState.Text = NewSceneHint();
        var sceneSection = EditorVisuals.Disclosure("Scene files", sceneFiles);
        sceneSection.Classes.Add("inspector-disclosure");
        sceneSection.Resources["ExpanderMinHeight"] = 32.0;
        sceneSection.Resources["ExpanderHeaderBackground"] = EditorVisuals.Pane;
        sceneSection.Resources["ExpanderHeaderBackgroundPointerOver"] = EditorVisuals.Header;
        sceneSection.Resources["ExpanderHeaderBorderThickness"] = new Thickness(0);
        sceneSection.Padding = new Thickness(6, 0);
        var sceneFooter = new Border
        {
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = EditorVisuals.Pane,
            Child = sceneSection,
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
        _hierarchyHeader = new Border
        {
            Height = 36,
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 0, 4, 0),
            Child = EditorVisuals.Columns("Auto,*,Auto", EditorVisuals.SectionTitle("Hierarchy"), _hierarchyHeaderCount, headerRight),
        };
        var hierarchy = new DockPanel { Background = EditorVisuals.Pane };
        hierarchy.SizeChanged += (_, e) => _hierarchyHeaderCount.IsVisible = e.NewSize.Width >= 220;
        AddDocked(hierarchy, _hierarchyHeader, Avalonia.Controls.Dock.Top);
        AddDocked(hierarchy, structural, Avalonia.Controls.Dock.Top);
        AddDocked(hierarchy, BuildHierarchyFilters(), Dock.Top);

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
        AddDocked(hierarchy, _rootDropZone, Dock.Top);

        _reparentState.TextWrapping = TextWrapping.Wrap;
        _reparentState.Margin = new Thickness(8, 0, 8, 4);
        ShowReparentState("");
        AddDocked(hierarchy, _reparentState, Avalonia.Controls.Dock.Top);
        AddDocked(hierarchy, sceneFooter, Avalonia.Controls.Dock.Bottom);
        _hierarchyDropFeedback.Children.Add(_hierarchyDropLine);
        _hierarchyDropFeedback.Children.Add(_hierarchyDropLabel);
        hierarchy.Children.Add(new Grid { Children = { _entities, _hierarchyDropFeedback } });
        AutomationProperties.SetName(_entities, "Scene hierarchy");

        ConfigureVisibilityControls();
        var viewHeader = BuildViewportCommandBar();
        var view = new DockPanel { Background = EditorVisuals.Inset };
        AddDocked(view, viewHeader, Avalonia.Controls.Dock.Top);
        AddDocked(view, BuildViewportContextStrip(), Avalonia.Controls.Dock.Top);
        AddDocked(view, BuildAlignmentControls(), Dock.Top);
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
                    Content = BuildInspectorModes() },
            new() { Header = "Assets", Tag = WorkspaceTab.Assets, HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Catalog),
                    Content = BuildAssetsPanel() }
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
                Content = BuildSavedScenePanel() });
        _assetTabs.Background = EditorVisuals.Pane;
        _assetTabs.Classes.Add("workspace-tabs");
        _assetTabs.ItemsSource = tabs;
        _assetTabs.SelectionChanged += (_, e) =>
        {
            // Lists and the type filters also raise SelectionChanged.
            if (!ReferenceEquals(e.Source, _assetTabs)) return;
            _postProcessingMode.IsVisible = _assetTabs.SelectedIndex == 0;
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
        var tabDivider = new Border
        {
            Height = 1,
            Background = EditorVisuals.Line,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 35, 0, 0),
            IsHitTestVisible = false,
            ZIndex = 1,
        };
        var rightPane = new Grid { Background = EditorVisuals.Pane, Children = { _assetTabs, tabDivider, _postProcessingMode } };
        bool compactTabs = false;
        rightPane.SizeChanged += (_, e) =>
        {
            bool next = e.NewSize.Width < 330;
            if (next == compactTabs) return;
            compactTabs = next;
            tabs[0].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Sliders, showIcon: !next);
            tabs[1].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.Catalog, showIcon: !next);
            if (tabs.Count > 2) tabs[2].HeaderTemplate = EditorVisuals.LabelTemplate(EditorVisuals.File, showIcon: !next);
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
        var mainMenu = BuildMainMenuBar(sceneSection, tasksToggle, diagnosticsToggle);
        var status = BuildWorkspaceStatus(tasksToggle, statusToggle, diagnosticsToggle);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto,Auto") };
        foreach (Control control in new Control[] { mainMenu, commands, grid, status, _tasksPanel, statusDetails, diagnosticPanel })
        {
            Grid.SetRow(control, root.Children.Count);
            root.Children.Add(control);
        }
        return root;
    }

    private Border BuildWorkspaceCommandBar()
    {
        EditorVisuals.WorkspaceGlyph(_save, EditorVisuals.Save);
        EditorVisuals.WorkspaceGlyph(_undo, EditorVisuals.Undo, "");
        EditorVisuals.WorkspaceGlyph(_redo, EditorVisuals.Redo, "");
        EditorVisuals.WorkspaceGlyph(_toolbarStats, EditorVisuals.Chart, "");
        EditorVisuals.WorkspaceGlyph(_toolbarResetLayout, EditorVisuals.Layout, "");
        _toolbarStats.Click += (_, _) => OpenSceneStatistics();
        _toolbarResetLayout.IsVisible = _workspaceStore is not null;
        _toolbarResetLayout.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanResetWorkspace())
            {
                UpdateWorkspaceReset();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _toolbarResetLayout.Click += (_, _) => _resetWorkspaceAction?.Invoke();
        ToolTip.SetShowOnDisabled(_toolbarResetLayout, true);
        AutomationProperties.SetName(_toolbarStats, "Scene statistics");
        ToolTip.SetTip(_toolbarStats, "Scene statistics");
        AutomationProperties.SetName(_toolbarResetLayout, "Reset Workspace Layout");

        _retryApply.Content = "Apply";
        _retryApply.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Upload, text ?? "Apply"));
        _retryApply.Padding = new Thickness(11, 4);
        AutomationProperties.SetName(_retryApply, "Apply current document or retry");
        ToolTip.SetTip(_retryApply, "Apply current document to Runtime");
        ToolTip.SetShowOnDisabled(_retryApply, true);

        foreach (Button button in new[] { _save, _undo, _redo, _play, _pause, _step })
        {
            AutomationProperties.SetName(button, button.Content?.ToString());
            ToolTip.SetTip(button, ReferenceEquals(button, _save) ? "Save (Ctrl+S)" : button.Content);
            ToolTip.SetShowOnDisabled(button, true);
            button.Classes.Add("workspace-command");
        }
        foreach (Button button in new[] { _play, _pause, _step }) button.MinHeight = 26;
        UpdateTransportPresentation();

        var transport = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(3, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_play, _pause, _step)
        };
        var center = new Grid { Children = { transport } };

        _transportState.FontSize = 12;
        _transportState.VerticalAlignment = VerticalAlignment.Center;
        _transportState.Margin = new Thickness(6, 0, 0, 0);
        var transportPill = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(9, 3),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_transportDot, _transportState),
        };

        var rightUtilities = WorkspaceRow(_toolbarStats, _toolbarResetLayout, EditorVisuals.Divider(20), _retryApply);
        rightUtilities.HorizontalAlignment = HorizontalAlignment.Right;
        var right = EditorVisuals.Columns("Auto,*,Auto", transportPill, new Border(), rightUtilities);
        var left = WorkspaceRow(_save, EditorVisuals.Divider(20), _undo, _redo);
        var bar = new Border
        {
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0),
            Height = 42,
            Child = EditorVisuals.Columns("*,Auto,*", left, center, right),
        };
        bar.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 1140;
            if (compact == _transportCompact) return;
            _transportCompact = compact;
            UpdateTransportPresentation();
        };
        return bar;
    }

    private void UpdateTransportPresentation()
    {
        bool labels = !_transportCompact;
        _play.ContentTemplate = new FuncDataTemplate<string>((text, _) =>
            EditorVisuals.WorkspaceLabel(PlaytestActive ? EditorVisuals.StopSquare : EditorVisuals.Play,
                PlaytestActive ? "Stop" : (labels ? "Play" : "")));
        _pause.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Pause, labels ? "Pause" : ""));
        _step.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Step, labels ? "Step" : ""));
        foreach (Button button in new[] { _play, _pause, _step })
        {
            button.MinWidth = labels ? 36 : 30;
            button.Padding = labels ? new Thickness(10, 3) : new Thickness(6, 3);
        }
        UpdateTransportIndicator();
    }

    private void UpdateTransportIndicator()
    {
        if (PlaytestActive)
        {
            _transportState.Text = "Playing";
            _transportState.Foreground = EditorVisuals.Success;
            _transportDot.Fill = EditorVisuals.Success;
            return;
        }
        string state = _transportState.Text ?? "";
        if (state == "Playing") state = _lastTransportRunning ? "Running" : "Paused";
        _transportState.Text = state;
        _transportState.Foreground = EditorVisuals.Muted;
        _transportDot.Fill = state switch
        {
            "Running" => EditorVisuals.Success,
            "Paused" => EditorVisuals.Warning,
            "Disconnected" => EditorVisuals.Error,
            _ => EditorVisuals.Subtle,
        };
    }

    private static StackPanel WorkspaceRow(params Control[] controls)
    {
        var row = EditorVisuals.Stack(3, controls);
        row.Orientation = Orientation.Horizontal;
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    private Button CreateWorkspaceMenu(string title, Panel contents, bool main = false)
    {
        var popup = new Flyout
        {
            Content = contents,
            Placement = title == "More" ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.BottomEdgeAlignedLeft,
        };
        var trigger = new Button
        {
            Content = main ? title : EditorVisuals.Columns("Auto,Auto",
                new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) },
                EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, null, 13)),
            Flyout = popup,
        };
        trigger.Classes.Add("workspace-command");
        if (!main && title is "View" or "Surface") title = "Viewport " + title;
        AutomationProperties.SetName(trigger, title);
        _workspaceMenus.Add((trigger, popup));
        WireWorkspaceMenu(trigger, popup, contents);
        return trigger;
    }

    private void CloseWorkspaceMenus()
    {
        foreach (var (_, popup) in _workspaceMenus)
            if (popup.IsOpen) popup.Hide();
        if (_snapSettingsFlyout?.IsOpen == true) _snapSettingsFlyout.Hide();
        if (_activeInspectorFlyout?.IsOpen == true) _activeInspectorFlyout.Hide();
        _activeInspectorFlyout = null;
        CloseHierarchyContextMenu();
    }

    private Border BuildViewportCommandBar()
    {
        foreach (Button button in new[] { _modeMove, _modeRotate, _modeScale, _spaceWorld, _spaceLocal })
        {
            button.Classes.Add("seg-button");
            ToolTip.SetShowOnDisabled(button, true);
        }
        AutomationProperties.SetName(_modeMove, "Move");
        AutomationProperties.SetName(_modeRotate, "Rotate");
        AutomationProperties.SetName(_modeScale, "Scale");
        AutomationProperties.SetName(_spaceWorld, "World");
        AutomationProperties.SetName(_spaceLocal, "Local");
        _modeMove.Click += (_, _) => _gizmoMode.SelectedIndex = 0;
        _modeRotate.Click += (_, _) => _gizmoMode.SelectedIndex = 1;
        _modeScale.Click += (_, _) => _gizmoMode.SelectedIndex = 2;
        _spaceWorld.Click += (_, _) => _gizmoSpace.SelectedIndex = 0;
        _spaceLocal.Click += (_, _) => _gizmoSpace.SelectedIndex = 1;

        var modeSegment = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_modeMove, _modeRotate, _modeScale),
        };
        AutomationProperties.SetName(modeSegment, "Transform mode");

        var spaceSegment = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = WorkspaceRow(_spaceWorld, _spaceLocal),
        };
        AutomationProperties.SetName(spaceSegment, "Coordinate space");

        _snapToggle.Classes.Add("workspace-command");
        _snapToggle.MinWidth = 28;
        AutomationProperties.SetName(_snapToggle, "Snap");
        ToolTip.SetTip(_snapToggle, "Snap (V) · " + _snapSettings.FormatSummary());
        ToolTip.SetShowOnDisabled(_snapToggle, true);
        _snapToggle.IsCheckedChanged += (_, _) =>
        {
            if (_syncingGizmoSettings) return;
            _gizmoSnap.IsChecked = _snapToggle.IsChecked;
        };

        var snapPanel = EditorVisuals.Stack(8);
        snapPanel.MinWidth = 248;
        var snapHeader = EditorVisuals.SectionTitle("Snap increments");
        snapPanel.Children.Add(snapHeader);
        var snapRefreshers = new List<Action>();
        void AddSnapPresetRow(string heading, string prefix, float[] presets, Func<float, string> format,
            Func<float> read, Action<float> write)
        {
            var row = EditorVisuals.Stack(4);
            row.Children.Add(EditorVisuals.Secondary(heading));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            foreach (float preset in presets)
            {
                string label = format(preset);
                var btn = new Button { Content = label, MinWidth = 38, Padding = new Thickness(6, 3) };
                btn.Classes.Add("seg-button");
                AutomationProperties.SetName(btn, $"{prefix} snap {label}");
                btn.Click += (_, _) =>
                {
                    write(preset);
                    _refreshSnapSettingsUi?.Invoke();
                    SyncGizmoSegments();
                    SendGizmoSettings();
                };
                snapRefreshers.Add(() => btn.Classes.Set("seg-active", MathF.Abs(read() - preset) < 1e-5f));
                buttons.Children.Add(btn);
            }
            row.Children.Add(new Border
            {
                Background = EditorVisuals.Inset,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2),
                Child = buttons,
            });
            snapPanel.Children.Add(row);
        }
        AddSnapPresetRow("Move (m)", "Move", GizmoSnapSettings.TranslatePresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##} m"),
            () => _snapSettings.Translate, v => _snapSettings = _snapSettings with { Translate = v });
        AddSnapPresetRow("Rotate (deg)", "Rotate", GizmoSnapSettings.RotateDegreesPresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##}°"),
            () => _snapSettings.RotateDegrees, v => _snapSettings = _snapSettings with { RotateDegrees = v });
        AddSnapPresetRow("Scale", "Scale", GizmoSnapSettings.ScalePresets,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0.##}"),
            () => _snapSettings.Scale, v => _snapSettings = _snapSettings with { Scale = v });
        var snapHint = EditorVisuals.Secondary("Hold Ctrl while dragging a gizmo to temporarily invert Snap.");
        snapHint.TextWrapping = TextWrapping.Wrap;
        snapHint.MaxWidth = 248;
        snapPanel.Children.Add(snapHint);
        _refreshSnapSettingsUi = () => { foreach (Action refresh in snapRefreshers) refresh(); };
        _refreshSnapSettingsUi();

        _snapSettingsFlyout = new Flyout
        {
            Content = snapPanel,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
        };
        _snapSettingsFlyout.Opening += (_, _) => _refreshSnapSettingsUi?.Invoke();
        snapPanel.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                _snapSettingsFlyout.Hide();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);

        _snapSettingsButton.Flyout = _snapSettingsFlyout;
        _snapSettingsButton.Classes.Add("workspace-command");
        AutomationProperties.SetName(_snapSettingsButton, "Snap settings");
        ToolTip.SetTip(_snapSettingsButton, "Snap increments · " + _snapSettings.FormatSummary());
        ToolTip.SetShowOnDisabled(_snapSettingsButton, true);

        EditorVisuals.WorkspaceGlyph(_focusSelection, EditorVisuals.FocusSelection, "");
        _focusSelection.MinWidth = 28;
        EditorVisuals.WorkspaceGlyph(_resetCamera, EditorVisuals.Camera);
        ConfigureRenderDocButton();
        var viewActions = EditorVisuals.Stack(3);
        var surfaceActions = EditorVisuals.Stack(3);
        var moreActions = EditorVisuals.Stack(3);
        var viewMenu = CreateWorkspaceMenu("View", viewActions);
        var surfaceMenu = CreateWorkspaceMenu("Surface", surfaceActions);
        var moreMenu = CreateWorkspaceMenu("More", moreActions);
        AutomationProperties.SetHelpText(moreMenu, "Additional viewport commands");
        var viewTools = new Control[] { _viewDirection, _viewportGuides, _navigationSpeed, _bistroViews, _viewBookmarks };
        _alignSurfaces.Focusable = true;
        ToolTip.SetTip(_navigationSpeed, "Navigation speed");
        moreActions.MinWidth = 192;
        var surfaceTools = new Control[] { _alignSurfaces, _locateSurfaceMaterial, _locateGlass };
        _viewportGuides.Content = "Viewport guides";
        _viewDirection.HorizontalAlignment = HorizontalAlignment.Stretch;
        _navigationSpeed.HorizontalAlignment = HorizontalAlignment.Stretch;
        foreach (Control item in viewTools.Concat(surfaceTools))
        {
            if (item is Button menuAction)
            {
                menuAction.Classes.Add("workspace-command");
                menuAction.Classes.Add("workspace-menu-item");
                menuAction.HorizontalAlignment = HorizontalAlignment.Stretch;
                menuAction.HorizontalContentAlignment = HorizontalAlignment.Left;
                menuAction.MinHeight = 28;
                menuAction.Padding = new Thickness(8, 3);
            }
            else if (item is ToggleButton toggleAction)
            {
                toggleAction.Classes.Add("workspace-command");
                toggleAction.Classes.Add("workspace-menu-item");
                toggleAction.HorizontalAlignment = HorizontalAlignment.Stretch;
                toggleAction.HorizontalContentAlignment = HorizontalAlignment.Left;
                toggleAction.MinHeight = 28;
                toggleAction.Padding = new Thickness(8, 3);
            }
        }
        BindMarquee();

        var divider = EditorVisuals.Divider(18);
        var tools = new WrapPanel { VerticalAlignment = VerticalAlignment.Center,
            Children = { modeSegment, spaceSegment, _snapToggle, divider, _focusSelection, _isolateViewport } };
        var views = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Children = { _resetCamera } };
        var bar = new Border
        {
            Background = EditorVisuals.Pane,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 4),
            MinHeight = 38,
            Child = EditorVisuals.Columns("*,Auto", tools, views),
        };
        int layout = -1;
        void Reflow(double width)
        {
            int next = width >= 660 ? 0 : 1;
            if (next == layout) return;
            bool restoreMenuFocus = new[] { viewMenu, surfaceMenu, moreMenu }.Any(button =>
                button.IsKeyboardFocusWithin || button.Flyout is Flyout { IsOpen: true }) || _viewDirection.IsKeyboardFocusWithin;
            bool hadMenuOrigin = _menuFocus is not null;
            CloseWorkspaceMenus();
            layout = next;
            _viewportBarCompact = next != 0;
            tools.Children.Remove(_boxSelect);
            tools.Children.Remove(_snapSettingsButton);
            views.Children.Remove(_renderDocCapture);
            views.Children.Remove(viewMenu);
            views.Children.Remove(surfaceMenu);
            views.Children.Remove(moreMenu);
            viewActions.Children.Clear();
            surfaceActions.Children.Clear();
            moreActions.Children.Clear();

            _resetCamera.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Camera, next == 0 ? "Scene camera" : ""));
            ToolTip.SetTip(_focusSelection, "Focus selection (F)");
            ToolTip.SetTip(_resetCamera, "Reset to scene camera");
            if (next == 0)
            {
                _snapSettingsButton.Classes.Set("workspace-menu-item", false);
                _snapSettingsButton.Content = EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, null, 12);
                _snapSettingsButton.MinWidth = 22;
                _snapSettingsButton.MinHeight = 28;
                _snapSettingsButton.Padding = new Thickness(4, 2);
                _snapSettingsButton.HorizontalAlignment = HorizontalAlignment.Left;
                _snapSettingsButton.HorizontalContentAlignment = HorizontalAlignment.Center;
                if (_snapSettingsFlyout is not null) _snapSettingsFlyout.Placement = PlacementMode.BottomEdgeAlignedLeft;
                int snapIndex = tools.Children.IndexOf(_snapToggle);
                tools.Children.Insert(snapIndex >= 0 ? snapIndex + 1 : tools.Children.Count, _snapSettingsButton);

                _boxSelect.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceIcon(EditorVisuals.BoxSelect));
                _boxSelect.MinWidth = 28;
                _boxSelect.HorizontalAlignment = HorizontalAlignment.Left;
                _boxSelect.HorizontalContentAlignment = HorizontalAlignment.Center;
                int isolateIndex = tools.Children.IndexOf(_isolateViewport);
                tools.Children.Insert(isolateIndex >= 0 ? isolateIndex : tools.Children.Count, _boxSelect);

                _renderDocCapture.Classes.Set("workspace-menu-item", false);
                _renderDocCapture.MinWidth = 28;
                _renderDocCapture.MinHeight = 28;
                _renderDocCapture.Padding = new Thickness(6, 3);
                _renderDocCapture.HorizontalAlignment = HorizontalAlignment.Left;
                _renderDocCapture.HorizontalContentAlignment = HorizontalAlignment.Center;
                foreach (Control control in viewTools) viewActions.Children.Add(control);
                foreach (Control control in surfaceTools) surfaceActions.Children.Add(control);
                views.Children.Add(_renderDocCapture);
                views.Children.Add(viewMenu);
                views.Children.Add(surfaceMenu);
            }
            else
            {
                _snapSettingsButton.Classes.Set("workspace-menu-item", true);
                _snapSettingsButton.Content = "Snap settings  ›";
                _snapSettingsButton.MinWidth = 0;
                _snapSettingsButton.MinHeight = 28;
                _snapSettingsButton.Padding = new Thickness(8, 3);
                _snapSettingsButton.HorizontalAlignment = HorizontalAlignment.Stretch;
                _snapSettingsButton.HorizontalContentAlignment = HorizontalAlignment.Left;
                if (_snapSettingsFlyout is not null) _snapSettingsFlyout.Placement = PlacementMode.RightEdgeAlignedTop;

                _boxSelect.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceLabel(EditorVisuals.BoxSelect, "Box Select"));
                _boxSelect.HorizontalAlignment = HorizontalAlignment.Stretch;
                _boxSelect.HorizontalContentAlignment = HorizontalAlignment.Left;

                _renderDocCapture.Classes.Set("workspace-menu-item", true);
                _renderDocCapture.MinWidth = 0;
                _renderDocCapture.MinHeight = 28;
                _renderDocCapture.Padding = new Thickness(8, 3);
                _renderDocCapture.HorizontalAlignment = HorizontalAlignment.Stretch;
                _renderDocCapture.HorizontalContentAlignment = HorizontalAlignment.Left;
                foreach (Control control in viewTools) moreActions.Children.Add(control);
                moreActions.Children.Add(new Separator());
                foreach (Control control in surfaceTools) moreActions.Children.Add(control);
                moreActions.Children.Add(new Separator());
                moreActions.Children.Add(_snapSettingsButton);
                moreActions.Children.Add(_boxSelect);
                moreActions.Children.Add(_renderDocCapture);
                views.Children.Add(moreMenu);
            }
            foreach (Control control in tools.Children.Concat(views.Children))
                control.Margin = new Thickness(0, 0, 4, 0);
            SyncGizmoSegments();
            UpdateRenderDocButton();
            if (restoreMenuFocus && !hadMenuOrigin)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (FocusManager?.GetFocusedElement() is not TextBox)
                        (layout == 0 ? viewMenu : moreMenu).Focus();
                }, DispatcherPriority.Loaded);
            }
        }
        foreach (Button button in surfaceTools.OfType<Button>().Append(_viewBookmarks))
            button.Click += (_, _) => Dispatcher.UIThread.Post(CloseWorkspaceMenus, DispatcherPriority.Input);
        Reflow(800);
        bar.SizeChanged += (_, e) =>
        {
            Reflow(e.NewSize.Width);
            CloseWorkspaceMenus();
        };
        return bar;
    }

    private void SyncGizmoSegments()
    {
        int mode = _gizmoMode.SelectedIndex;
        int space = _gizmoSpace.SelectedIndex;
        bool compact = _viewportBarCompact;
        bool group = _singleGizmoSettings.HasValue;
        string scaleLabel = group ? "Uniform scale" : "Scale";
        _modeMove.Classes.Set("seg-active", mode == 0);
        _modeRotate.Classes.Set("seg-active", mode == 1);
        _modeScale.Classes.Set("seg-active", mode == 2);
        _modeMove.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Move, !compact && mode == 0 ? "Move" : ""));
        _modeRotate.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Rotate, !compact && mode == 1 ? "Rotate" : ""));
        _modeScale.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Scale, !compact && mode == 2 ? scaleLabel : ""));

        _spaceWorld.Classes.Set("seg-active", space == 0);
        _spaceLocal.Classes.Set("seg-active", space == 1);
        _spaceWorld.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Globe, !compact ? "World" : ""));
        _spaceLocal.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.LocalAxes, !compact ? "Local" : ""));

        _snapToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
            EditorVisuals.WorkspaceLabel(EditorVisuals.Magnet, !compact ? "Snap" : ""));
        if (_snapToggle.IsChecked != _gizmoSnap.IsChecked)
        {
            bool prior = _syncingGizmoSettings;
            _syncingGizmoSettings = true;
            try { _snapToggle.IsChecked = _gizmoSnap.IsChecked; }
            finally { _syncingGizmoSettings = prior; }
        }

        string? modeTip = ToolTip.GetTip(_gizmoMode)?.ToString();
        _modeMove.IsEnabled = _modeRotate.IsEnabled = _modeScale.IsEnabled = _gizmoMode.IsEnabled;
        ToolTip.SetTip(_modeMove, modeTip ?? "Move (W)");
        ToolTip.SetTip(_modeRotate, modeTip ?? "Rotate (E)");
        ToolTip.SetTip(_modeScale, modeTip ?? scaleLabel + " (R)");
        AutomationProperties.SetName(_modeScale, scaleLabel);
        _spaceWorld.IsEnabled = _spaceLocal.IsEnabled = _gizmoSpace.IsEnabled;
        ToolTip.SetTip(_spaceWorld, "World space (X)");
        ToolTip.SetTip(_spaceLocal, "Local space (X)");
        _snapToggle.IsEnabled = _gizmoSnap.IsEnabled;
        string snapSummary = _snapSettings.FormatSummary();
        ToolTip.SetTip(_snapToggle, ToolTip.GetTip(_gizmoSnap) ?? "Snap (V) · " + snapSummary);
        _snapSettingsButton.IsEnabled = _gizmoSnap.IsEnabled;
        ToolTip.SetTip(_snapSettingsButton, "Snap increments · " + snapSummary);
    }

    private Border BuildViewportContextStrip()
    {
        _viewportNavFeedback.FontSize = 12;
        _viewportNavFeedback.Foreground = EditorVisuals.Muted;
        _viewportNavFeedback.VerticalAlignment = VerticalAlignment.Center;
        _viewportNavFeedback.Height = double.NaN;
        _viewportPlacementFeedback.FontSize = 12;
        _viewportPlacementFeedback.Foreground = EditorVisuals.Accent;
        _viewportPlacementFeedback.VerticalAlignment = VerticalAlignment.Center;
        _visibilityNotice.FontSize = 12;
        _visibilityNotice.Foreground = EditorVisuals.Muted;
        _visibilityNotice.TextWrapping = TextWrapping.NoWrap;
        _visibilityNotice.TextTrimming = TextTrimming.CharacterEllipsis;
        _visibilityNotice.VerticalAlignment = VerticalAlignment.Center;
        var textLayer = new Grid { Children = { _viewportNavFeedback, _viewportPlacementFeedback, _visibilityNotice } };
        var actions = WorkspaceRow(_marqueeCancel, _restoreViewport);
        actions.Margin = new Thickness(8, 0, 0, 0);
        _viewportContextStrip.Child = EditorVisuals.Columns("Auto,*,Auto", _viewportContextIconHost, textLayer, actions);
        UpdateViewportContextStrip();
        return _viewportContextStrip;
    }

    private void UpdateViewportContextStrip()
    {
        bool placement = _viewportPlacementFeedback.IsVisible && !string.IsNullOrWhiteSpace(_viewportPlacementFeedback.Text);
        bool playing = PlaytestActive;
        bool marquee = _marqueeArmed;
        bool visibilityActive = _viewportVisibility?.Policy is not null || _visibilityUnknown ||
            !string.IsNullOrWhiteSpace(_visibilityNotice.Text);
        bool navFeedback = !string.IsNullOrWhiteSpace(_viewportNavFeedback.Text);
        bool show = placement || playing || marquee || visibilityActive || navFeedback;

        _viewportContextStrip.IsVisible = show;
        if (!show) return;

        bool showVisibility = !placement && !playing && !marquee && visibilityActive;
        _viewportPlacementFeedback.IsVisible = placement;
        _visibilityNotice.IsVisible = showVisibility;
        _viewportNavFeedback.IsVisible = !placement && !showVisibility;
        _marqueeCancel.IsVisible = marquee && !placement && !playing;
        _restoreViewport.IsVisible = (_viewportVisibility?.Policy is not null || _visibilityUnknown) && !playing;

        if (playing)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Play, EditorVisuals.Success, 13);
        else if (marquee || placement)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Info, EditorVisuals.Accent, 14);
        else if (visibilityActive)
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Isolate, EditorVisuals.Warning, 14);
        else
            _viewportContextIconHost.Child = EditorVisuals.WorkspaceIcon(EditorVisuals.Info, EditorVisuals.Subtle, 14);
    }

    private void TriggerRetryApply()
    {
        if (!_retryApply.IsEnabled || _worker is not EditorWorker worker) return;
        SetApplyEnabled(false);
        worker.RetryApply();
    }

    private void SetApplyEnabled(bool enabled)
    {
        _retryApply.IsEnabled = enabled;
        _statusRetryApply.IsEnabled = enabled;
        UpdateApplyEmphasis();
    }

    private void UpdateApplyEmphasis()
    {
        bool emphasized = WorkspacePresentation.ShouldEmphasizeApply(_lastApplyStatus, _retryApply.IsEnabled);
        _retryApply.Classes.Set("editor-primary", emphasized);
    }

    private Border BuildWorkspaceStatus(ToggleButton tasksToggle, ToggleButton statusToggle, ToggleButton diagnosticsToggle)
    {
        _connectionShort.FontSize = 12;
        _connectionShort.VerticalAlignment = VerticalAlignment.Center;
        _connectionShort.Margin = new Thickness(6, 0, 0, 0);
        _connectionBadge = new Button
        {
            Content = WorkspaceRow(_connectionDot, _connectionShort),
            MinHeight = 22, Height = 22, Padding = new Thickness(6, 0),
        };
        _connectionBadge.Classes.Add("workspace-command");
        AutomationProperties.SetName(_connectionBadge, "Connection status and details");
        _connectionBadge.Click += (_, _) => statusToggle.IsChecked = statusToggle.IsChecked != true;

        _statusDirtyDot.IsVisible = false;
        _statusDirtyDot.Margin = new Thickness(0, 0, 6, 0);
        _documentLine.FontSize = 12;
        _documentLine.TextWrapping = TextWrapping.NoWrap;
        _documentLine.TextTrimming = TextTrimming.CharacterEllipsis;
        _documentLine.VerticalAlignment = VerticalAlignment.Center;
        var docGroup = WorkspaceRow(_statusDirtyDot, _documentLine);

        _applySummary.FontSize = 12;
        _applySummary.VerticalAlignment = VerticalAlignment.Center;
        _applySummary.Margin = new Thickness(5, 0);
        _applyWarning.IsVisible = false;
        _applyOkIcon.IsVisible = false;
        _statusRetryApply.Classes.Add("status-error-action");
        AutomationProperties.SetName(_statusRetryApply, "Retry apply");
        _statusDetailsInline.Classes.Add("status-error-action");
        _statusDetailsInline.Margin = new Thickness(4, 0, 0, 0);
        AutomationProperties.SetName(_statusDetailsInline, "Status details");
        _statusDetailsInline.Click += (_, _) => statusToggle.IsChecked = statusToggle.IsChecked != true;

        _applyBand.Height = 22;
        _applyBand.Padding = new Thickness(6, 0);
        _applyBand.VerticalAlignment = VerticalAlignment.Center;
        var applyIcons = new Grid { Children = { _applyWarning, _applyOkIcon } };
        _applyBand.Child = EditorVisuals.Columns("Auto,*,Auto,Auto", applyIcons, _applySummary, _statusRetryApply, _statusDetailsInline);

        foreach (ToggleButton toggle in new[] { tasksToggle, diagnosticsToggle })
        {
            toggle.Classes.Add("workspace-command");
            toggle.MinHeight = 22;
            toggle.Height = 22;
            toggle.Padding = new Thickness(7, 0);
            AutomationProperties.SetName(toggle, toggle.Content?.ToString());
            ToolTip.SetTip(toggle, toggle.Content);
        }
        bool compactStatus = false;
        void UpdateStatusActions(bool compact)
        {
            tasksToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Tasks, compact ? "" : "Tasks & Issues", null, 14));
            diagnosticsToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Terminal, compact ? "" : "Diagnostics", null, 14));
        }
        UpdateStatusActions(false);

        _statusApplyDivider = EditorVisuals.Divider(14);
        var left = EditorVisuals.Columns("Auto,Auto,Auto,Auto,*",
            _connectionBadge, EditorVisuals.Divider(14), docGroup, _statusApplyDivider, _applyBand);
        var right = WorkspaceRow(tasksToggle, diagnosticsToggle);
        right.Margin = new Thickness(8, 0, 0, 0);
        var rail = EditorVisuals.Columns("*,Auto", left, right);
        var status = new Border
        {
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(6, 0),
            Height = 28,
            Child = rail,
        };
        status.SizeChanged += (_, e) =>
        {
            bool next = e.NewSize.Width < 1160;
            if (next != compactStatus)
            {
                compactStatus = next;
                UpdateStatusActions(next);
            }
            _documentLine.MaxWidth = next ? 170 : 280;
            _applyBand.MaxWidth = Math.Max(160, e.NewSize.Width - right.Bounds.Width - (next ? 290 : 410));
        };
        return status;
    }

    private void PresentApply(ApplyStatus status, string text)
    {
        _lastApplyStatus = status;
        _marqueeApplyUnsettled = status is not (ApplyStatus.Idle or ApplyStatus.Applied);
        if (_marqueeApplyUnsettled) CancelMarquee();
        bool failed = status == ApplyStatus.Failed;
        bool applied = status == ApplyStatus.Applied;
        _applyWarning.IsVisible = failed;
        _applyOkIcon.IsVisible = applied;
        _statusRetryApply.IsVisible = failed;
        _statusDetailsInline.IsVisible = failed;
        _applyBand.Background = failed ? EditorVisuals.ApplyFailure : Brushes.Transparent;
        _applyBand.BorderBrush = failed ? EditorVisuals.ApplyFailureBorder : Brushes.Transparent;
        _applyBand.BorderThickness = new Thickness(failed ? 1 : 0);
        _applyBand.Padding = failed ? new Thickness(8, 0, 4, 0) : new Thickness(4, 0);
        _applySummary.Foreground = failed ? EditorVisuals.ErrorText : (applied ? EditorVisuals.Muted : _applyLine.Foreground);
        string cleaned = text.Trim();
        if (cleaned.StartsWith("apply: ", StringComparison.Ordinal)) cleaned = cleaned[7..];
        string firstClause = cleaned.Split(';', 2)[0].Split('·', 2)[0].Trim();
        _applySummary.Text = status switch
        {
            ApplyStatus.Failed => "Apply failed · " + (firstClause.StartsWith("failed: ", StringComparison.Ordinal)
                ? firstClause[8..] : firstClause),
            ApplyStatus.Applied => "Applied",
            ApplyStatus.Applying => "Applying…",
            ApplyStatus.PendingPaused => "Pending (paused)",
            ApplyStatus.NeedsApply => string.IsNullOrEmpty(firstClause) ? "Needs apply" : firstClause,
            ApplyStatus.Superseded => "Apply superseded",
            ApplyStatus.Unknown => "Apply status unknown",
            _ => "",
        };
        bool showApplyBand = failed || applied || !string.IsNullOrEmpty(_applySummary.Text);
        _applyBand.IsVisible = showApplyBand;
        if (_statusApplyDivider is not null) _statusApplyDivider.IsVisible = showApplyBand;
        ToolTip.SetTip(_applyBand, text);
        _retryApply.Content = failed ? "Retry Apply" : "Apply";
        UpdateApplyEmphasis();
    }

    private (string Icon, IBrush Tint) NodeTypeGlyph(EntityGuid node, HierarchyRow? row = null)
    {
        row ??= _hierarchyPathRows.GetValueOrDefault(node);
        if (row?.LightKind is not null) return (EditorVisuals.Light, EditorVisuals.TypeLight);
        if (_markers.Any(marker => marker.Entity == node && marker.Kind == MarkerKind.Camera))
            return (EditorVisuals.Camera, EditorVisuals.TypeCamera);
        if (_hierarchyBranches.Contains(node)) return (EditorVisuals.Folder, EditorVisuals.TypeFolder);
        return (EditorVisuals.Cube, EditorVisuals.TypeMesh);
    }

    private Control BuildHierarchyRow(HierarchyRow? row)
    {
        if (row is null) return new Border();
        var display = FormatHierarchyRowDisplay(row);
        var label = EditorVisuals.Ellipsis(display.VisibleText);
        label.Classes.Add("hierarchy-row-name");
        if (display.IsUnnamed)
        {
            label.Foreground = EditorVisuals.Muted;
            label.FontStyle = FontStyle.Italic;
        }
        bool hidden = _viewportMembership is { } m && !m.Visible(row.Node);
        if (hidden) label.Opacity = 0.55;

        var branch = EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, EditorVisuals.Subtle, 12);
        branch.Opacity = _hierarchyBranches.Contains(row.Node) ? 1 : 0;
        var (iconPath, tint) = NodeTypeGlyph(row.Node, row);
        var typeIcon = EditorVisuals.WorkspaceIcon(iconPath, tint, 15);
        if (hidden) typeIcon.Opacity = 0.55;

        int visualDepth = Math.Min(row.Depth, 5);
        var rowCols = EditorVisuals.Columns("16,20,*", branch, typeIcon, label);
        rowCols.Margin = new Thickness(visualDepth * 12, 0, 0, 0);

        var body = new Grid();
        for (int level = 0; level < visualDepth; ++level)
        {
            body.Children.Add(new Border
            {
                Width = 1,
                Background = EditorVisuals.Line,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(level * 12 + 8, -2, 0, -2),
                IsHitTestVisible = false,
            });
        }
        body.Children.Add(rowCols);
        ToolTip.SetTip(body, display.Tooltip);
        return BuildSearchResult(row, body);
    }

    private void SetupWorkspaceLayout(Grid grid, IReadOnlyList<TabItem> tabs)
    {
        if (_workspaceStore is not null)
        {
            try { _workspaceLayout = _workspaceStore.Read(); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
            { SetWorkspaceFeedback("Layout settings unavailable. Using defaults.", e); }
        }

        WorkspaceSideWidths ActualSides() => new(grid.ColumnDefinitions[0].ActualWidth, grid.ColumnDefinitions[4].ActualWidth);
        void Reflow()
        {
            if (_workspaceSplitterDragging || _targetSize is not null || _workspaceLayout.Project(grid.Bounds.Width) is not { } layout) return;
            grid.ColumnDefinitions[0].Width = new(layout.Hierarchy);
            grid.ColumnDefinitions[2].Width = new(1, GridUnitType.Star);
            grid.ColumnDefinitions[4].Width = new(layout.Right);
        }
        void CommitWidths(WorkspaceSideWidths prior)
        {
            var actual = ActualSides();
            if (actual == prior || !actual.IsValid || _targetSize is not null) { Reflow(); return; }
            _workspaceLayout = _workspaceLayout with { Preferred = actual };
            Reflow();
            WriteWorkspaceLayout(store => store.SetWidths(actual), "Layout changed for this window. Settings could not be saved.");
        }
        grid.SizeChanged += (_, _) => Reflow();
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(Reflow, DispatcherPriority.Loaded);

        WorkspaceSideWidths? dragStart = null;
        foreach (var splitter in grid.Children.OfType<GridSplitter>())
        {
            splitter.Focusable = true;
            splitter.AddHandler(Thumb.DragStartedEvent, (_, _) =>
            {
                dragStart = ActualSides();
                _workspaceSplitterDragging = true;
                UpdateWorkspaceReset();
            }, handledEventsToo: true);
            splitter.AddHandler(Thumb.DragCompletedEvent, (_, _) =>
            {
                _workspaceSplitterDragging = false;
                if (dragStart is { } prior) AfterWorkspaceInput(() => CommitWidths(prior));
                dragStart = null;
                UpdateWorkspaceReset();
            }, handledEventsToo: true);
            splitter.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key is not (Key.Left or Key.Right) || _workspaceSplitterDragging) return;
                var prior = ActualSides();
                AfterWorkspaceInput(() => CommitWidths(prior));
            }, RoutingStrategies.Tunnel);
        }

        if (_workspaceStore is null) return;
        WorkspaceTab desiredTab = _workspaceLayout.AvailableTab(_savedWorkspace is not null);
        _assetTabs.SelectedItem = tabs.First(tab => Equals(tab.Tag, desiredTab));

        foreach (var tab in tabs)
        {
            tab.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed)
                    AfterWorkspaceInput(() => CommitWorkspaceTab(tab));
            }, RoutingStrategies.Tunnel);
        }
        _assetTabs.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!ReferenceEquals(e.Source, _assetTabs) && (e.Source is not TabItem tab || !tabs.Contains(tab))) return;
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.Space)) return;
            var prior = _assetTabs.SelectedItem;
            var source = e.Source;
            bool activation = e.Key is Key.Enter or Key.Space;
            AfterWorkspaceInput(() =>
            {
                if (_assetTabs.SelectedItem is TabItem chosen && (!ReferenceEquals(chosen, prior) ||
                    (activation && ReferenceEquals(chosen, source)))) CommitWorkspaceTab(chosen);
            });
        }, RoutingStrategies.Tunnel);

        // Refuse before Button takes focus. A late click check cannot undo an
        // Inspector blur that has already settled the user's draft.
        _resetWorkspaceLayout.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanResetWorkspace())
            {
                UpdateWorkspaceReset();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _resetWorkspaceAction = () =>
        {
            if (!CanResetWorkspace()) { UpdateWorkspaceReset(); return; }
            ++_workspaceIntentEpoch;
            _workspaceLayout = default;
            Reflow();
            _assetTabs.SelectedItem = tabs[0];
            WriteWorkspaceLayout(store => store.Reset(), "Layout reset for this window. Settings could not be saved.");
        };
        _resetWorkspaceLayout.Click += (_, _) => _resetWorkspaceAction();
        UpdateWorkspaceReset();
    }

    private void AfterWorkspaceInput(Action apply)
    {
        long epoch = _workspaceIntentEpoch;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_shuttingDown && epoch == _workspaceIntentEpoch) apply();
        }, DispatcherPriority.Loaded);
    }

    private bool CanResetWorkspace() => !_shuttingDown && !_workspaceSplitterDragging && _targetSize is null &&
        !_leaveArmed && !_leaveInProgress && !_recoveryDecision && !_savedAttempts.Busy &&
        _pendingInspectorBlur is null && _pendingSceneFieldEdits == 0 && CurrentSceneInput() is null &&
        !HasActiveSingleGizmo && _groupGrab is null && _hierarchyDrag is null && _assetDrag is null && !_assetDropPending &&
        _referenceWindow is null && _materialWindow is null &&
        _assetBrowser.RenameIntent is null && _assetBrowser.MoveIntent is null && _assetBrowser.RemovalIntent is null;

    private void UpdateWorkspaceReset()
    {
        if (_workspaceStore is null) return;
        bool canReset = CanResetWorkspace();
        string tip = canReset ?
            "Restore the default pane widths and Inspector tab." : "Finish the current edit or gesture before resetting the layout.";
        _resetWorkspaceLayout.IsEnabled = canReset;
        ToolTip.SetTip(_resetWorkspaceLayout, tip);
        _toolbarResetLayout.IsEnabled = canReset;
        ToolTip.SetTip(_toolbarResetLayout, tip);
    }

    private void WriteWorkspaceLayout(Action<WorkspaceLayoutStore> write, string failure)
    {
        if (_workspaceStore is not { } store) return;
        try { write(store); SetWorkspaceFeedback(""); }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { SetWorkspaceFeedback(failure, e); }
    }

    private void SetWorkspaceFeedback(string message, Exception? error = null)
    {
        _workspaceLayoutFeedback.Text = message;
        _workspaceLayoutFeedback.IsVisible = message.Length != 0;
        if (error is not null) _log.Write("workspace layout: " + error.Message);
    }

    private static void AddDocked(DockPanel parent, Control child, Avalonia.Controls.Dock side)
    {
        DockPanel.SetDock(child, side);
        parent.Children.Add(child);
    }

    private void WireViewportWindow(ViewportWindow window)
    {
        _worker?.SetViewportExtent(window.Width, window.Height);
        _log.Write("viewport host window 0x" + window.Handle.ToString("x") + " " + window.Width + "x" + window.Height);
        window.Resized += (w, h) =>
        {
            if (!ReferenceEquals(_viewport.Window, window) || _shuttingDown) return;
            CancelMarquee();
            RetireViewportOleTarget(expireRelease: true);
            _worker?.SetViewportExtent(w, h);
            ReleasePlaytestInput();
            OnBistroDrawableChanged();
            ++_pickRequest;
            CancelGizmoGesture();
            CancelGroupGesture();
            _log.Write("viewport resized " + w + "x" + h);
            CorrectViewportSize();
            UpdateStatus();
        };
        window.Pointer += pointer =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) OnPlaytestPointer(window, pointer);
            else OnPointer(pointer);
        };
        window.CaptureLost += () =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) { OnPlaytestCaptureChanged(window); return; }
            CancelViewportNavigation();
            if (_marqueeAnchor is not null) CancelMarquee("Box selection canceled.");
            if (HasActiveSingleGizmo) CancelGizmoGesture();
            if (_groupGrab is not null) CancelGroupGesture();
        };
        window.Wheel += (delta, ticks) =>
        {
            if (!PlaytestActive && !_leaveInProgress && ReferenceEquals(_viewport.Window, window)) OnWheel(delta, ticks);
        };
        window.Key += (key, down, _) =>
        {
            if (_leaveInProgress || !ReferenceEquals(_viewport.Window, window)) return;
            if (PlaytestActive) { OnPlaytestNativeKey(key, down); return; }
            EditorShortcutKey shortcutKey = EditorShortcuts.FromWin32VirtualKey(key);
            ViewportFlyKeys flyKey = EditorShortcuts.ToFlyKey(shortcutKey);
            if (flyKey != ViewportFlyKeys.None && _viewportNav.SetFlyKey(flyKey, down)) return;
            if (down)
            {
                EditorShortcutCommand command = EditorShortcuts.Resolve(
                    shortcutKey, ViewportWindow.CurrentModifiers(), CurrentShortcutContext());
                if (command != EditorShortcutCommand.None && ExecuteEditorShortcut(command)) return;
            }
            _inputLine = "forwarded key 0x" + key.ToString("x2", CultureInfo.InvariantCulture) + (down ? " down" : " up");
            UpdateStatus();
        };
    }

    private void OnViewportWindow(ViewportWindow window)
    {
        WireViewportWindow(window);
        if (_runtime is not null || _worker is not null) return;  // a re-created host window: the Runtime went with the old one
        if (_options.AttachSession is string attach)
        {
            // Plan 0066 M1's control: an unembedded Runtime, already running, attached over the wire only.
            OnSession(null, SessionFile.Read(attach), 0.0, attach);
            return;
        }
        ulong parent = (ulong)window.Handle.ToInt64();
        var launch = new RuntimeLaunch(_options.RuntimePath, _options.Scene, parent, _workDirectory)
        {
            CatalogPath = _options.CatalogPath,
            SceneGuid = _options.SceneGuid,
            CatalogSourcePath = _options.CatalogSourcePath,
            AssetsRoot = _options.AssetsRoot,
            RenderPath = _options.RenderPath,
            AssetBuildProfile = _options.AssetBuildProfile, AssetGeneration = _options.AssetGeneration,
            AllowSceneSaveAs = _options.AllowSceneSaveAs,
            AllowPrefabRegistration = _options.AllowPrefabRegistration,
            ProjectAssets = _options.ProjectAssets,
            EnableRenderDoc = _renderDocEnabled,
        };
        Task.Run(() =>
        {
            RuntimeProcess runtime = RuntimeProcess.Start(launch);
            Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) runtime.Dispose();
                else _runtime = runtime;
            });
            long started = Stopwatch.GetTimestamp();
            SessionInfo session = runtime.WaitForSession(TimeSpan.FromSeconds(120));
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Dispatcher.UIThread.Post(() => OnSession(runtime, session, ms, runtime.SessionPath));
        }).ContinueWith(task =>
        {
            if (task.Exception is null) return;
            string message = task.Exception.GetBaseException().Message;
            Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) return;
                _log.Write("runtime start failed: " + message);
                ShowDocumentState(new(DocumentAvailability.Unavailable, Diagnostic: message));
                _runtimeLine = "Runtime failed: " + message;
                UpdateStatus();
            });
        }, TaskScheduler.Default);
    }

    private void OnSession(RuntimeProcess? runtime, SessionInfo session, double startMs, string? sessionPath,
        EditorWorker? prepared = null)
    {
        if (_shuttingDown) return;
        _recoveryWindow?.Close();
        CancelAxisScrub(restorePreview: false);
        CloseWorkspaceMenus();
        _recoveryView = null;
        _offeredRecovery = null;
        _recoveryUnknown = false;
        _reviewRecovery.IsVisible = false;
        _recoveryLine.Text = "";
        _taskIssues.Reset();
        _importTask = _rebuildTask = _materialTask = 0;
        foreach (var texture in _textureImports) texture.Task = 0;
        EndPreviewSession();
        LoseTextureConnection();
        _materialPoll.Stop(); _materialWindow?.Close(); _materialWindow = null;
        _locatedMaterial = _materialCopyOrigin = null;
        _publishedMaterialCopy = null;
        _materialPickArmed = false;
        _materialSettlement.LoseReceipt();
        _materialPolling = _materialCanWrite = _materialSupported = _materialLegacy = false; _materialSupportsMetallicRoughness = null; _materialSupportsOcclusion = null; _materialSupportsCombinedMaps = null;
        _materialReadTarget = null; _selectedMaterial = null; ++_materialReadEpoch;
        ResetReparent("");
        _reparentDocumentOpen = false;
        RetireAssetDrop();
        _worker?.Stop();
        _postProcessingPending = null;
        ShowPostProcessing(null, "Authoring session changed.");
        _renderDocAttached = false;
        _renderDocBusy = false;
        _renderDocRestarting = false;
        UpdateRenderDocButton();
        _viewportCameraIntent = 0;
        _cameraInitialized = _navigationSupported = _navigationReady = _navigationPending = false;
        _sceneProjection = null;
        ShowNavigationMessage(null);
        _selection.Select(null);
        ResetHierarchyView();
        ++_pickRequest;
        ClearBatchInspector();
        ++_saveAsRequest;
        _saveAsPending = false;
        _saveAs.IsEnabled = false;
        _saveAsState.Text = "";
        ++_newSceneRequest;
        _newScenePendingName = null;
        _newScene.IsEnabled = false;
        _newSceneState.Text = NewSceneHint();
        ++_meshRequest;
        _meshDocumentLifetime = 0;
        _canAddMeshToDocument = _addingMesh = false;
        _addMeshState.Text = "";
        ++_createRequest;
        _creatingObject = false;
        ++_duplicateRequest;
        _duplicating = false;
        _savingPrefab = false;
        ShowDuplicateState("");
        UpdateHierarchyActions();
        ++_referenceLaunch;
        _referenceWindow?.Close(); _referenceWindow = null;
        _referenceBusy = false; _referenceSessionFailed = false;
        _importPoll.Stop(); _importJob = null; _importPending = _importRunning = false;
        _importState.Text = "";
        UpdateImportButtons();
        _rebuildPoll.Stop(); _rebuildJob = null;
        _activeAssetGeneration = runtime?.Launch.AssetGeneration is { } named ? new GenerationId(AssetGuid.Parse(named)) : null;
        _renameDraftGeneration = null; _renameRequestContext = null; _renameUnknown = false;
        _rebuildPending = _rebuildRunning = false; _rebuildState.Text = "";
        _assetBrowser.Disconnect();
        ResetProjectScan();
        RenderAssets();
        ViewportWindow? window = _viewport.Window;
        if (runtime is not null && window is not null && session.Window is ulong child)
        {
            _ = window.BindOwnedRuntimeChild(child, runtime.Pid);
        }
        bool hosted = window?.RuntimeChildIsHosted() ?? false;
        _runtimeLine = runtime is null
            ? string.Format(CultureInfo.InvariantCulture, "attached to port {0} (unembedded control); logs in {1}", session.Port,
                            _workDirectory)
            : string.Format(CultureInfo.InvariantCulture,
                            "Runtime pid {0}, port {1}, child 0x{2:x} {3} ({4:F0} ms to listen); logs in {5}",
                            runtime.Pid, session.Port, session.Window ?? 0, hosted ? "hosted" : "NOT hosted",
                            startMs, _workDirectory);
        _log.Write(_runtimeLine);
        var posts = new SceneWorkerPosts(this);
        var worker = prepared ?? new EditorWorker(session, posts.Post, _log)
        {
            MeasureLatency = _measureLatency.IsChecked == true,
            SessionPath = sessionPath,
            Recorder = _recorder,
        };
        if (window is not null) worker.SetViewportExtent(window.Width, window.Height);
        worker.HostedVisibilityChanged += (state, unknown, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _shuttingDown) return;
            PublishViewportVisibility(state, unknown, notice);
            if ((BistroTuningView || _activeBookmark is not null) && !BistroVisibilityAllowed)
                LeaveBistroView("Viewport settings changed. Restore them to return to the reference view.");
        };
        worker.PersistenceChanged += state =>
        {
            if (ReferenceEquals(_worker, worker) && !_shuttingDown) ShowDocumentState(state);
        };
        worker.RecoveryChanged += view =>
        {
            if (ReferenceEquals(_worker, worker) && !_shuttingDown) ShowRecovery(view);
        };
        worker.LeaveDocumentEvents += events =>
        {
            if (ReferenceEquals(_worker, worker)) ObserveDraftChanges(events);
        };
        worker.PostProcessingChanged += (view, notice) =>
        {
            if (ReferenceEquals(_worker, worker) && _postProcessingVisible && !_referenceSessionFailed && !_shuttingDown)
                ShowPostProcessing(view, notice);
        };
        if (_postProcessingVisible) worker.ShowPostProcessing(true);
        ShowGuideFeedback(null);
        worker.SetGuidesEnabled(_viewportGuides.IsChecked == true);
        worker.GuideFeedback += message =>
        {
            if (ReferenceEquals(_worker, worker) && !_referenceSessionFailed) ShowGuideFeedback(message);
        };
        if (window is not null) worker.SetViewportExtent(window.Width, window.Height);
        worker.NavigationChanged += state =>
        {
            if (!ReferenceEquals(_worker, worker) || state.Intent != _viewportCameraIntent) return;
            RetireViewportOleTarget(expireRelease: true);
            _navigationPending = false;
            _navigationSupported = state.Supported;
            _navigationReady = state.ProjectionReady;
            _sceneProjection = state.EditorCamera is null ? state.SceneCamera : null;
            if (state.EditorCamera is EditorCamera current) _camera = current;
            else if (_sceneProjection is CameraPose scenePose) _camera.SeedNavigation(scenePose);
            ++_pickRequest;
            ShowNavigationMessage(state.Message);
            ObserveBistroNavigation(state);
            UpdateViewportNavigationActions();
        };
        worker.Connected += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _previewSession = session;
            _bistroBuiltIn = session.Scene.ToString() == BistroReferenceView.BistroScene;
            _renderDocAttached = worker.RenderDocAttached;
            OnConnected(snapshot);
            UpdatePlaytestControls();
            UpdateRenderDocButton();
            SyncPreviewSelection();
            _newSceneSessionReady = true;
            UpdateNewSceneButton();
            UpdateRebuildButtons();
            if (_assetTabs.SelectedIndex == 1)
            {
                QueryMaterial();
                QueryTexture();
                LoadAssets();
                if (_projectVisible) RefreshProject();
            }
        };
        worker.PlaytestChanged += (intent, status, message) =>
        {
            if (ReferenceEquals(_worker, worker)) OnPlaytestChanged(intent, status, message);
        };
        worker.Failed += message =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (PlaytestActive) FinishPlaytest("Playtest connection lost. Verify the current session.", false);
            _postProcessingPending = null;
            ShowPostProcessing(null, "Authoring session unavailable.");
            _renderDocAttached = false;
            _renderDocBusy = false;
            _renderDocRestarting = false;
            UpdateRenderDocButton();
            LeaveBistroView();
            ShowDocumentState(new(DocumentAvailability.Unavailable, Diagnostic: message));
            _cameraInitialized = _navigationReady = _navigationPending = false;
            ShowNavigationMessage(message);
            UpdateViewportNavigationActions();
            EndPreviewSession();
            _referenceSessionFailed = true;
            ResetSelectionHistory();
            PublishViewportVisibility(null, false, "Temporary viewport settings cleared on disconnect.");
            CancelAlignment("Alignment connection closed. Inspect the document before retrying a sent confirmation.");
            UpdateAlignmentControls();
            _taskIssues.Disconnect();
            ++_hierarchyScrollIntent;
            ShowGuideFeedback("Session unavailable.");
            ResetReparent(_reparentPending ? "Reparent interrupted. Inspect the document before retrying." : null);
            _reparentDocumentOpen = false;
            LoseTextureConnection();
            _materialSettlement.LoseReceipt();
            _materialPolling = _materialCanWrite = _materialSupported = _materialLegacy = false; _materialSupportsMetallicRoughness = null; _materialSupportsOcclusion = null; _materialSupportsCombinedMaps = null; _materialPoll.Stop();
            ShowMaterialState();
            if (_newScenePendingName is not null)
            {
                _newSceneState.Text = "New Scene was not sent: the authoring session disconnected.";
                _newScenePendingName = null;
            }
            UpdateNewSceneButton();
            if (_saveAsPending) _saveAsState.Text = "Save As interrupted. Inspect the destination and confirm settlement before retrying.";
            _saveAsPending = false;
            ++_saveAsRequest;
            UpdateSaveAsButton();
            if (_addingMesh) _addMeshState.Text = "Add interrupted. Inspect the document on reconnect before retrying.";
            RetireAssetDrop();
            _addingMesh = false;
            ++_meshRequest;
            if (_duplicating) ShowDuplicateState("Duplicate interrupted. Inspect the document on reconnect before retrying.");
            _duplicating = false;
            ++_duplicateRequest;
            UpdateHierarchyActions();
            _importPoll.Stop();
            if (_importPending || _importRunning)
                _importState.Text = _importJob is ImportId importId ? $"Import {importId} outcome unknown." : "Import admission unknown.";
            _importPending = _importRunning = false;
            UpdateImportButtons();
            _rebuildPoll.Stop();
            if (_rebuildPending || _rebuildRunning)
            {
                _renameUnknown = _renameRequestContext is not null;
                _rebuildState.Text = _renameRequestContext is string target
                    ? (_rebuildJob is RebuildId renameJob
                        ? $"{_assetWriteLabel} {target}, job {renameJob}: outcome unknown. Retain the ID and query after reconnecting."
                        : $"{_assetWriteLabel} {target}: outcome unknown. Inspect the workspace and generations; confirm settlement before retrying.")
                    : _rebuildJob is RebuildId job
                        ? $"Rebuild {job} outcome unknown. Check its status before retrying."
                        : "Rebuild admission unknown. Inspect the latest job before retrying; it may belong to another client.";
            }
            _rebuildPending = _rebuildRunning = false;
            _assetBrowser.CancelRemoval();
            UpdateRebuildButtons();
            SetApplyEnabled(false); _allowGizmoPreview = false; _gizmoGrab = null; _gizmoPlaneGrab = null;
            _groupGrab = null;
            _gizmoShown = null;
            SetGroupControls(false);
            _referenceWindow?.Invalidate("the session failed");
            _referenceBusy = false; ++_referenceLaunch; UpdateReferenceButtons();
            _selection.Select(null);
            ++_pickRequest;
            SyncHierarchySelection(scroll: false);
            ClearBatchInspector();
            _inspectorPanel.Children.Clear();
            if (!_assetBrowser.InterruptReferences()) _assetBrowser.Disconnect();
            ResetProjectScan();
            RenderAssets();
            _transportState.Text = "Disconnected";
            UpdateTransportIndicator();
            _runtimeLine = "session failed: " + message;
            UpdateStatus();
        };
        worker.Picked += pick => { if (ReferenceEquals(_worker, worker)) OnPicked(pick); };
        worker.HierarchyChanged += snapshot =>
        {
            if (ReferenceEquals(_worker, worker) && !_referenceSessionFailed &&
                snapshot.Lifetime == worker.MeshDocumentLifetime) OnHierarchyChanged(snapshot);
        };
        worker.InspectorChanged += snapshot =>
        {
            if (ReferenceEquals(_worker, worker)) OnInspectorChanged(snapshot);
        };
        worker.AssetReferenceInvalidated += (request, reason) =>
        {
            if (ReferenceEquals(_worker, worker) && _referenceWindow?.Target.Request == request)
                _referenceWindow.Invalidate(reason);
        };
        worker.BatchInspectorChanged += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (_leaveInProgress && _leaveInput is not null && !_leaveInputStale)
                _leaveBatchDeferred = snapshot;
            else OnBatchInspectorChanged(snapshot);
        };
        worker.HistoryChanged += history =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _undo.IsEnabled = history.CanUndo;
            _redo.IsEnabled = history.CanRedo;
            _undo.Content = history.CanUndo ? "Undo " + history.UndoLabel : "Undo";
            _redo.Content = history.CanRedo ? "Redo " + history.RedoLabel : "Redo";
            AutomationProperties.SetName(_undo, _undo.Content?.ToString());
            AutomationProperties.SetName(_redo, _redo.Content?.ToString());
            ToolTip.SetTip(_undo, _undo.Content);
            ToolTip.SetTip(_redo, _redo.Content);
        };
        worker.GizmoChanged += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            _gizmoShown = snapshot;
            UpdateHierarchyActions();
        };
        worker.GroupGrabEnded += id =>
        {
            if (!ReferenceEquals(_worker, worker) || _groupGrab is not { } grab || grab.Id != id) return;
            _groupGrab = null;
            CancelViewportNavigation();
        };
        worker.CommitApplied += (ms, state) => _editLine.Text = string.Format(CultureInfo.InvariantCulture, "{0} -- committed, applied in {1:F0} ms", _editLine.Text, ms);
        worker.ApplyTaskObserved += (lifetime, target, update) =>
        {
            if (ReferenceEquals(_worker, worker))
                _taskIssues.ObserveApply(lifetime, target?.SourcePath ?? "Current authoring document", target?.Scene, update);
        };
        worker.MeshDocumentReopened += lifetime =>
        {
            if (ReferenceEquals(_worker, worker)) _taskIssues.RetireDocuments(lifetime);
        };
        worker.ApplyStateChanged += (status, text) =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _bistroApplyBlocked = status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown;
            UpdateViewportNavigationActions();
            _applyLine.Text = "apply: " + text;
            _applyLine.Foreground = status switch
            {
                ApplyStatus.Applied => EditorVisuals.Success,
                ApplyStatus.Failed => EditorVisuals.Error,
                ApplyStatus.Superseded or ApplyStatus.Unknown or ApplyStatus.NeedsApply => EditorVisuals.Warning,
                _ => EditorVisuals.Muted,
            };
            PresentApply(status, text);
        };
        worker.ApplyControlsChanged += (canApply, canPreview) =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            SetApplyEnabled(canApply); _allowGizmoPreview = canPreview;
            if (!canPreview)
            {
                _gizmoGrab = null;
                _gizmoPlaneGrab = null;
                if (_selection.Nodes.Count < 2) _gizmoShown = null;
            }
            UpdateAddMeshButton();
            UpdateHierarchyActions();
        };
        // Plan 0068 M6 (Spec 0068 R9): the transport follows the play state -- Step runs a frame while paused.
        worker.PlayStateChanged += playing =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _transportState.Text = playing ? "Running" : "Paused";
            _lastTransportRunning = playing;
            UpdatePlaytestControls();
            UpdateTransportIndicator();
            UpdateViewportNavigationActions();
        };
        worker.EditNotice += text => _editLine.Text = text;
        worker.DocumentOpened += info =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _playtestStartCamera = null;
            _reparentDocumentOpen = info is not null;
            _viewportGuides.IsEnabled = _reparentDocumentOpen;
            _prefabSyncSupported = info?.SupportsPrefabSync == true;
            _canAddMeshToDocument = info?.Provenance == Atlantis.Gameplay.Authoring.Provenance.HandAuthored;
            UpdateAlignmentControls();
            UpdateAddMeshButton();
            UpdateHierarchyActions();
            UpdateSaveAsButton();
            _applyLine.Text = info is null ? "authoring: no document" :
                "authoring: " + info.NodeCount + " nodes (" + info.Provenance + (info.Provenance == Atlantis.Gameplay.Authoring.Provenance.Imported ? ", edits apply but cannot be saved" : "") + ")";
            _applyLine.Foreground = EditorVisuals.Muted;
            PresentApply(ApplyStatus.Idle, info is null ? "No document" : "");
        };
        worker.MeshDocumentReopened += lifetime =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _bistroOptIn = null;
            if (_bistroView is not null) LeaveBistroView("Document changed. Select a reference view again.");
            if (_creatingObject) _editLine.Text = "Scene reopened. Inspect the document before retrying creation.";
            ++_createRequest;
            _creatingObject = false;
            ++_meshRequest;
            _meshDocumentLifetime = lifetime;
            CloseWorkspaceMenus();
            CancelAlignment("Document reopened.");
            ++_pickRequest;
            ClearBatchInspector();
            if (_selection.Nodes.Count > 0) SetSelection(null, false);
            ResetHierarchyView();
            ResetReparent(_reparentPending || _siblingMovePending || _pickedUp is not null || _hierarchyDrag is not null
                ? "Scene reopened. Inspect the document before retrying the move." : null);
            if (_saveAsPending)
            {
                ++_saveAsRequest;
                _saveAsPending = false;
                _saveAsState.Text = "Document reopened. Inspect the destination if the copy was already sent.";
                UpdateSaveAsButton();
            }
            RetireAssetDrop();
            _addingMesh = false;
            _addMeshState.Text = "Scene reopened.";
            UpdateAddMeshButton();
            if (_duplicating) ShowDuplicateState("Scene reopened. Inspect the document before retrying.");
            ++_duplicateRequest;
            _duplicating = false;
            UpdateHierarchyActions();
        };
        worker.NodesDestroyed += nodes =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (_selection.Nodes.Any(nodes.Contains))
            {
                _selection.Set(_selection.Nodes.Where(node => !nodes.Contains(node)));
                PublishSelection(scroll: false);
            }
            if (!_reparentPending && (_pickedUp ?? _hierarchyDrag?.Source) is { } source && nodes.Contains(source.Node))
            {
                ResetReparent("Reparent cancelled: the source was deleted.");
                UpdateHierarchyActions();
            }
        };
        worker.NodeCreatedByEditor += node => SetSelection(node, true);
        worker.CameraAcked += ack =>
        {
            _cameraLine = string.Format(CultureInfo.InvariantCulture, "camera: input->ack {0:F1} ms{1} ({2} coalesced)",
                                        ack.InputToAckMs,
                                        ack.InputToFrameMs is double f ? string.Format(CultureInfo.InvariantCulture, ", input->frame {0:F1} ms", f) : "",
                                        ack.Coalesced);
            UpdateStatus();
        };
        worker.Measured += times =>
        {
            _measureLine = "frame times: " + times;
            UpdateStatus();
        };
        _worker = worker;
        PublishViewportVisibility(null, false, null);
        if (hosted)
        {
            _visibilityBusy = true;
            worker.ProbeHostedVisibility();
        }
        if (prepared is null)
        {
            posts.Publish(worker);
            worker.Start();
        }
        UpdateStatus();
    }

    private void OnConnected(SceneSnapshot scene)
    {
        _scene = scene;
        _transportState.Text = _pause.IsEnabled ? "Running" : "Paused";
        UpdateTransportIndicator();
        if (scene.ScenePose is CameraPose pose) _camera.Reset(pose);
        else _camera.Reset(new CameraPose(new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 2, 10, 1 }, CameraLens.Default));
        _cameraInitialized = true;
        UpdateViewportNavigationActions();
        if (_recorder is not null && _selection.Node is null && scene.FirstRenderable is EntityGuid first)
        {
            SetSelection(first, true);  // the drag's default subject
        }
        if (_options.DriveDrags > 0) StartDriver();
        if (_options.MeasureOverlay) StartOverlayMeasurement();
        UpdateStatus();
    }

    // Plan 0066 M6: the Viewport sized (--viewport, else maximized), then, once the scene has settled, the overlay
    // measurement of the entity under PickNdc from the scene camera.
    private void StartOverlayMeasurement()
    {
        if (_options.ViewportSize is { } size)
        {
            _sizeBox.Text = size.Width + "x" + size.Height;
            ApplyViewportSize();
        }
        else
        {
            WindowState = WindowState.Maximized;
        }
        _measureLine = "measuring the overlay in " + _options.SettleSeconds + " s...";
        UpdateStatus();
        DispatcherTimer.RunOnce(() =>
        {
            ViewportWindow? window = _viewport.Window;
            if (window is null || _worker is null || _scene?.ScenePose is not CameraPose pose) return;
            CameraMatrices? matrices = CameraConvention.Matrices(pose, (float)window.Width / window.Height);
            if (matrices is null) return;
            PickRay ray = CameraConvention.RayThroughNdc(matrices, _options.PickNdc.X, _options.PickNdc.Y);
            var request = new OverlayMeasureRequest(pose, ray, _options.OverlayEntity, _options.OverlaySends, _options.OverlayPhasePairs,
                                                    _options.OverlayPhaseSeconds);
            string label = string.Format(CultureInfo.InvariantCulture, "{0} viewport {1}x{2} {3}", _sceneDisplayName, window.Width, window.Height,
                                         _options.OverlayEntity is EntityGuid e
                                             ? "entity " + e
                                             : string.Format(CultureInfo.InvariantCulture, "pick ndc {0:F2},{1:F2}", _options.PickNdc.X, _options.PickNdc.Y));
            _log.Write("overlay measurement: " + label);
            _worker.MeasureOverlay(request, label, report =>
            {
                string path = OverlayReportFile.Write(_workDirectory, report);
                _log.Write("overlay report written to " + path);
                _measureLine = report.ToString();
                UpdateStatus();
                if (_options.ExitAfterDrive) Close();
            });
        }, TimeSpan.FromSeconds(_options.SettleSeconds));
    }

    // Plan 0066 M1: the protocol's drags, replayed with real OS input once the scene has settled.
    private void StartDriver()
    {
        if (_driving || _viewport.Window is null) return;
        _driving = true;
        _measureLine = "driving " + _options.DriveDrags + " drags in " + _options.SettleSeconds + " s (the mouse is taken over)...";
        UpdateStatus();
        Topmost = true;  // the injected input lands on this window, never on a Runtime window beside it (the control)
        DispatcherTimer.RunOnce(() =>
        {
            Activate();
            ViewportWindow window = _viewport.Window!;
            InputDriver.Run(window.ScreenRect, _options.DriveDrags, _log.Write, () => Dispatcher.UIThread.Post(OnDriveFinished));
        }, TimeSpan.FromSeconds(_options.SettleSeconds));
    }

    private void OnDriveFinished()
    {
        WriteDragReport();
        if (_options.ExitAfterDrive) Close();
    }

    private void WriteDragReport()
    {
        if (_recorder is null || _recorder.Drags == 0) return;
        DragReport report = _recorder.Report(_sceneDisplayName + (_options.AttachSession is null ? " embedded" : " control"));
        string path = DragReportFile.Write(_workDirectory, report);
        _log.Write("drag report " + report);
        _log.Write("drag report written to " + path);
        _measureLine = report.ToString();
        UpdateStatus();
    }

    // P5 U1: frame times are compared at equal pixel sizes. Resizes the window so the Viewport pane is the
    // requested size in pixels (a couple of corrections absorb rounding at fractional DPI scales).
    private void ApplyViewportSize()
    {
        string[] parts = (_sizeBox.Text ?? "").Trim().ToLowerInvariant().Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int h) || w < 64 || h < 64)
        {
            _measureLine = "viewport size: expected WxH";
            UpdateStatus();
            return;
        }
        WindowState = WindowState.Normal;
        _targetSize = (w, h);
        _sizeCorrections = 0;
        CorrectViewportSize();
    }

    private void CorrectViewportSize()
    {
        ViewportWindow? window = _viewport.Window;
        if (_targetSize is not { } target || window is null) return;
        int dw = target.Width - window.Width;
        int dh = target.Height - window.Height;
        if ((dw == 0 && dh == 0) || ++_sizeCorrections > 4)
        {
            _measureLine = "viewport " + window.Width + "x" + window.Height + (dw == 0 && dh == 0 ? " (as requested)" : " (closest reached)");
            _targetSize = null;
            UpdateStatus();
            return;
        }
        double scale = RenderScaling;
        Width += dw / scale;
        Height += dh / scale;
    }

    private void ResetToSceneCamera() => NavigateViewport();

    private void NavigateViewport(IReadOnlyList<EntityGuid>? focus = null, ViewDirection? direction = null)
    {
        if (_worker is not { } worker || !_cameraInitialized || HasActiveSingleGizmo || _groupGrab is not null) return;
        LeaveBistroView();
        RetireViewportOleTarget(expireRelease: true);
        _navigationPending = true;
        ++_pickRequest;
        ShowNavigationMessage("Updating viewport camera…");
        _viewportCameraIntent = worker.Navigate(focus, _hierarchyRows, _selection.Generation, direction,
            revealed: focus is { Count: 1 } && _revealedHierarchy is { } reveal &&
                reveal.Selection == _selection.Generation && reveal.Location.Target.Node == focus[0] ? reveal.Location : null);
    }

    private void ShowNavigationMessage(string? message)
    {
        _navigationFeedback = message;
        UpdateViewportFeedback();
    }

    private void UpdateViewportNavigationActions()
    {
        bool camera = _cameraInitialized && _worker is not null && !HasActiveSingleGizmo && _groupGrab is null;
        _resetCamera.IsEnabled = camera;
        _navigationSpeed.IsEnabled = camera;
        _focusSelection.IsEnabled = camera && _navigationSupported &&
            _selection.Nodes.Count is > 0 and <= ViewportNavigation.MaxTargets;
        _viewDirection.IsEnabled = camera && _navigationSupported;
        _viewportGuides.IsEnabled = _worker is not null && _reparentDocumentOpen && !_referenceSessionFailed;
        UpdateBistroActions(camera);
        _locateSurfaceMaterial.IsEnabled = camera && _options.AttachSession is null && _reparentDocumentOpen &&
            !_referenceSessionFailed && _navigationReady && !_navigationPending;
        if (!_locateSurfaceMaterial.IsEnabled) _materialPickArmed = false;
        UpdateGlassDiagnosticAction(camera);
        UpdateAlignmentControls();
        UpdateRenderDocButton();
        string? tip = camera && !_navigationSupported ? "Focus and direction views require an updated Runtime." : null;
        ToolTip.SetTip(_focusSelection, tip ?? (_selection.Nodes.Count > ViewportNavigation.MaxTargets
            ? "Focus supports up to 64 selected nodes." : "Focus selection (F)"));
        ToolTip.SetTip(_viewDirection, tip);
    }

    private void ShowGuideFeedback(string? message)
    {
        _guideFeedback = message;
        UpdateViewportFeedback();
    }

    private void UpdateViewportFeedback()
    {
        string? guide = _viewportGuides.IsChecked == true
            ? (_guideFeedback is null ? "Authoring guides" : "Authoring guides · " + _guideFeedback)
            : null;
        string? text = guide is null || _navigationFeedback is null
            ? guide ?? _navigationFeedback : guide + " · " + _navigationFeedback;
        _viewportNavFeedback.Text = text;
        ToolTip.SetTip(_viewportNavFeedback, text);
        UpdateViewportContextStrip();
    }

    private bool MovingFocusToNavigation()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (_menuFocus is not null || _navigationToolbarPointer || _workspaceMenus.Any(menu => menu.Popup.IsOpen ||
            IsNavigationTarget(menu.Trigger))) return true;
        if (focused is Button copy && copy.Classes.Contains("workspace-copy")) return true;
        if (_hierarchyResultPopup?.IsOpen == true || HierarchyResultButton(focused) is not null ||
            _entities.GetVisualDescendants().OfType<Button>().Any(button => button.IsPointerOver && IsHierarchyResultButton(button)))
            return true;
        return IsNavigationTarget(_boxSelect) || IsNavigationTarget(_isolateViewport) ||
            IsNavigationTarget(_restoreViewport) || IsNavigationTarget(_marqueeCancel) ||
            IsNavigationTarget(_selectionBack) || IsNavigationTarget(_selectionForward) ||
            IsNavigationTarget(_resetCamera) || IsNavigationTarget(_focusSelection) ||
            IsNavigationTarget(_viewDirection) || IsNavigationTarget(_navigationSpeed) || IsNavigationTarget(_viewportGuides) ||
            IsNavigationTarget(_bistroViews) || IsNavigationTarget(_viewBookmarks) || IsNavigationTarget(_locateSurfaceMaterial) ||
            IsNavigationTarget(_locateGlass);

        bool IsNavigationTarget(Control control) =>
            control.IsPointerOver || control.IsKeyboardFocusWithin || ReferenceEquals(focused, control) ||
            (focused is Visual child && child.GetVisualAncestors().Contains(control));
    }

    private CameraMatrices? ViewportProjection(ViewportWindow window) =>
        !_navigationReady || _navigationPending || !BistroProjectionReady(window) ? null :
            NavigationFraming.Projection(_sceneProjection ?? _camera.Pose(), window.Width, window.Height);

    private float NavigationSpeed => _navigationSpeed.SelectedIndex switch { 0 => 0.5f, 2 => 2f, _ => 1f };

    private void MoveViewport(ViewportMotion motion, long arrivalTicks, bool keepFeedback = false)
    {
        if (_worker is not { } worker || _viewport.Window is not { } window) return;
        LeaveBistroView();
        RetireViewportOleTarget(expireRelease: true);
        if (_navigationPending)
        {
            ++_pickRequest;
            _viewportCameraIntent = worker.QueueCameraMotion(motion);
            return;
        }
        EditorCamera camera = _camera.Copy();
        motion.Apply(camera);
        if (NavigationFraming.Projection(camera.Pose(), window.Width, window.Height) is null) return;
        _camera = camera;
        _sceneProjection = null;
        ++_pickRequest;
        _viewportCameraIntent = worker.SetCamera(camera, arrivalTicks);
        if (!keepFeedback) ShowNavigationMessage(null);
    }

    private bool CancelViewportNavigation()
    {
        _viewport.Window?.EndNavigationCapture();
        return _viewportNav.Cancel();
    }

    private static EditorShortcutKey ToShortcutKey(Key key) => key switch
    {
        Key.W => EditorShortcutKey.W,
        Key.A => EditorShortcutKey.A,
        Key.S => EditorShortcutKey.S,
        Key.D => EditorShortcutKey.D,
        Key.Q => EditorShortcutKey.Q,
        Key.E => EditorShortcutKey.E,
        Key.R => EditorShortcutKey.R,
        Key.X => EditorShortcutKey.X,
        Key.V => EditorShortcutKey.V,
        Key.F => EditorShortcutKey.F,
        Key.Z => EditorShortcutKey.Z,
        Key.Y => EditorShortcutKey.Y,
        Key.Delete => EditorShortcutKey.Delete,
        Key.F2 => EditorShortcutKey.F2,
        Key.End => EditorShortcutKey.End,
        Key.Escape => EditorShortcutKey.Escape,
        Key.LeftShift or Key.RightShift => EditorShortcutKey.Shift,
        _ => EditorShortcutKey.None,
    };

    private static EditorShortcutModifiers ToShortcutModifiers(KeyModifiers modifiers)
    {
        var result = EditorShortcutModifiers.None;
        if ((modifiers & KeyModifiers.Control) != 0) result |= EditorShortcutModifiers.Control;
        if ((modifiers & KeyModifiers.Shift) != 0) result |= EditorShortcutModifiers.Shift;
        if ((modifiers & KeyModifiers.Alt) != 0) result |= EditorShortcutModifiers.Alt;
        return result;
    }

    private EditorShortcutContext CurrentShortcutContext() => new(
        PlaytestActive: PlaytestActive,
        ModalOrLeaveActive: _leaveInProgress || _recoveryDecision || _recoveryWindow is not null ||
                            _leaveDialog is not null || _materialWindow is not null || _referenceWindow is not null,
        MenuOpen: _activeWorkspaceMenu is not null || _hierarchyContextMenuOpen ||
                  _snapSettingsFlyout?.IsOpen == true ||
                  _activeInspectorFlyout?.IsOpen == true ||
                  _workspaceMenus.Any(menu => menu.Popup.IsOpen),
        TextInputFocused: FocusManager?.GetFocusedElement() is TextBox,
        ActiveEditGesture: HasActiveSingleGizmo || _groupGrab is not null || _marqueeAnchor is not null ||
                           _alignmentId is not null || _assetDrag is not null || _hierarchyDrag is not null ||
                           _axisScrub is { Scrub.IsDragging: true },
        FlyNavigationActive: _viewportNav.IsFlyActive);

    private bool ExecuteEditorShortcut(EditorShortcutCommand command)
    {
        switch (command)
        {
            case EditorShortcutCommand.GizmoMove:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 0;
                return true;
            case EditorShortcutCommand.GizmoRotate:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 1;
                return true;
            case EditorShortcutCommand.GizmoScale:
                if (!_gizmoMode.IsEnabled) return false;
                _gizmoMode.SelectedIndex = 2;
                return true;
            case EditorShortcutCommand.ToggleGizmoSpace:
                if (!_gizmoSpace.IsEnabled) return false;
                _gizmoSpace.SelectedIndex = _gizmoSpace.SelectedIndex == 1 ? 0 : 1;
                return true;
            case EditorShortcutCommand.ToggleGizmoSnap:
                if (!_gizmoSnap.IsEnabled) return false;
                _gizmoSnap.IsChecked = _gizmoSnap.IsChecked != true;
                return true;
            case EditorShortcutCommand.FocusSelection:
                if (!_focusSelection.IsEffectivelyEnabled) return false;
                NavigateViewport(_selection.Nodes);
                return true;
            case EditorShortcutCommand.Save:
                if (!_save.IsEffectivelyEnabled) return false;
                _save.Focus();
                SaveWorkspaceDocument();
                return true;
            case EditorShortcutCommand.Duplicate:
                if (!_duplicate.IsEffectivelyEnabled) return false;
                DuplicateSelectedSubtree();
                return true;
            case EditorShortcutCommand.Delete:
                return DestroySelectedSubtrees();
            case EditorShortcutCommand.DropToSurface:
                return DropSelectedToSurface();
            case EditorShortcutCommand.Rename:
                if (_selection.Nodes.Count == 1 && _nameBox is { IsReadOnly: false } nameBox)
                {
                    if (_assetTabs.SelectedIndex != 0) _assetTabs.SelectedIndex = 0;
                    nameBox.Focus();
                    nameBox.SelectAll();
                    return true;
                }
                if (_selection.Nodes.Count >= 2 && _batchRename.IsEffectivelyEnabled)
                {
                    OpenBatchRename();
                    return true;
                }
                return false;
            case EditorShortcutCommand.Undo:
                if (!_undo.IsEffectivelyEnabled) return false;
                _worker?.Undo();
                return true;
            case EditorShortcutCommand.Redo:
                if (!_redo.IsEffectivelyEnabled) return false;
                _worker?.Redo();
                return true;
            case EditorShortcutCommand.Cancel:
                return CancelAxisScrub() || CancelGizmoGesture() || CancelMarquee() || CancelAlignment() || CancelGroupGesture() || CancelViewportNavigation();
            default:
                return false;
        }
    }

    private GizmoMode ModeUi => _gizmoMode.SelectedIndex switch { 1 => GizmoMode.Rotate, 2 => GizmoMode.Scale, _ => GizmoMode.Translate };

    private GizmoSpace SpaceUi => _gizmoSpace.SelectedIndex == 1 ? GizmoSpace.Local : GizmoSpace.World;

    private void SendGizmoSettings()
    {
        if (_syncingGizmoSettings) return;
        if (_selection.Nodes.Count > 1) CancelGroupGesture();
        _worker?.SetGizmo(ModeUi, SpaceUi, _gizmoSnap.IsChecked == true, _snapSettings);
    }

    private void SetGroupControls(bool group)
    {
        if (group == _singleGizmoSettings.HasValue) return;
        _syncingGizmoSettings = true;
        try
        {
            var settings = _singleGizmoSettings ?? (_gizmoMode.SelectedIndex, _gizmoSpace.SelectedIndex, _gizmoSnap.IsChecked);
            _singleGizmoSettings = group ? settings : null;
            _gizmoMode.ItemsSource = group ? new[] { "Move", "Rotate", "Uniform scale" } : new[] { "Move", "Rotate", "Scale" };
            _gizmoMode.SelectedIndex = settings.Mode;
            _gizmoSpace.SelectedIndex = group ? 0 : settings.Space;
            _gizmoSnap.IsChecked = settings.Snap;
        }
        finally { _syncingGizmoSettings = false; }
        SyncGizmoSegments();
        SendGizmoSettings();
    }

    private bool CancelGizmoGesture()
    {
        if (!HasActiveSingleGizmo) return false;
        _gizmoGrab = null;
        _gizmoPlaneGrab = null;
        _worker?.CancelGizmoDrag();
        UpdateAddMeshButton();
        UpdateHierarchyActions();
        CancelViewportNavigation();
        _editLine.Text = "Gizmo canceled.";
        return true;
    }

    private bool CancelGroupGesture()
    {
        bool wasGrabbed = _groupGrab is not null;
        bool canceled = _worker?.CancelGroupGizmo() == true;
        _groupGrab = null;
        if (wasGrabbed) UpdateViewportNavigationActions();
        if (wasGrabbed || canceled) CancelViewportNavigation();
        if (wasGrabbed && _editLine.Text?.StartsWith("Group Gizmo", StringComparison.Ordinal) == true)
            _editLine.Text = "Group Gizmo canceled.";
        return wasGrabbed || canceled;
    }

    private bool GroupGizmoPointer(ViewportPointerEvent e)
    {
        if (_groupGrab is { } active)
        {
            if (e.Kind == ViewportPointer.RightDown)
            {
                CancelGroupGesture();
                return true;
            }
            if (e.Kind is ViewportPointer.Move or ViewportPointer.LeftUp)
            {
                var point = new Vector2(e.X, e.Y);
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                bool inside = _viewport.Window is { } w && e.X >= 0 && e.X < w.Width && e.Y >= 0 && e.Y < w.Height;
                if (active.Plane is GizmoPlaneGrab planeGrab)
                {
                    Vector2? delta = GizmoPlanar.DragDelta(planeGrab, point);
                    if (e.Kind == ViewportPointer.Move)
                    {
                        if (delta is Vector2 uv) _worker?.MoveGroupPlaneGizmo(active.Id, uv, effectiveSnap);
                    }
                    else
                    {
                        if (inside && delta is Vector2 uv) _worker?.EndGroupPlaneGizmo(active.Id, uv, effectiveSnap);
                        else _worker?.CancelGroupGizmo(active.Id);
                        _groupGrab = null;
                        UpdateViewportNavigationActions();
                    }
                }
                else if (active.Handle is GizmoGrab handle)
                {
                    float amount = Gizmo.DragAmount(active.Mode, handle, point);
                    if (e.Kind == ViewportPointer.Move) _worker?.MoveGroupGizmo(active.Id, amount, effectiveSnap);
                    else
                    {
                        if (inside) _worker?.EndGroupGizmo(active.Id, amount, effectiveSnap);
                        else _worker?.CancelGroupGizmo(active.Id);
                        _groupGrab = null;
                        UpdateViewportNavigationActions();
                    }
                }
            }
            return true;
        }
        if (e.Kind != ViewportPointer.LeftDown || _selection.Nodes.Count < 2 || HasHiddenSelection() || !_cameraInitialized ||
            _worker is not { } worker || _viewport.Window is not { Width: > 0, Height: > 0 } window ||
            _gizmoShown?.Group is not { } shown || shown.Selection != _selection.Generation ||
            shown.Mode != ModeUi || shown.Snap != (_gizmoSnap.IsChecked == true)) return false;
        if (ViewportProjection(window) is not CameraMatrices camera) return false;
        var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
        var pointer = new Vector2(e.X, e.Y);
        Vector3 pivot = shown.Placement.Pivot;
        if (shown.Mode == GizmoMode.Scale)
        {
            if (Picking.PixelOf(camera, rect, pivot) is not Vector2 center ||
                Vector2.Distance(center, pointer) > Gizmo.PickPixels) return false;
            var handle = new GizmoGrab(GizmoAxis.X, pointer,
                new GizmoHandle(center, Vector2.UnitX, center, 1), 0, false);
            CancelViewportNavigation();
            if (worker.BeginGroupGizmo(shown, handle.Axis) is long scaleId)
            {
                _groupGrab = (scaleId, shown.Mode, handle, null);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · Uniform scale";
            }
            return true;
        }
        Vector3[] axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
        GizmoHandle?[]? handles = Gizmo.Handles(camera, rect, pivot, axes);
        if (handles is not null && Gizmo.Grab(handles, axes, camera, shown.Mode, pointer) is GizmoGrab grabbed)
        {
            CancelViewportNavigation();
            if (worker.BeginGroupGizmo(shown, grabbed.Axis) is long axisId)
            {
                _groupGrab = (axisId, shown.Mode, grabbed, null);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · " + shown.Mode;
            }
            return true;
        }
        if (shown.Mode == GizmoMode.Translate &&
            GizmoPlanar.Grab(camera, rect, pivot, axes, pointer) is GizmoPlaneGrab plane)
        {
            CancelViewportNavigation();
            if (worker.BeginGroupPlaneGizmo(shown, plane.Plane) is long planeId)
            {
                _groupGrab = (planeId, shown.Mode, null, plane);
                UpdateViewportNavigationActions();
                _editLine.Text = "Group Gizmo · World · Move " + plane.Plane;
            }
            return true;
        }
        return false;
    }

    // Plan 0068 M4 (Spec 0068 R5): a press on a handle of the selected node's Gizmo grabs it -- E1's handle layout and its
    // 8-pixel pick (gizmo.h's math, ported and held by vectors) -- a move drags it (previews on the Runtime World, one
    // coalesced batch per worker turn), the release commits. Spec 0189 extends Move with XY/XZ/YZ planar handles, live
    // Ctrl snap inversion, and right-click/Esc cancellation. Returns whether it took the event.
    private bool GizmoPointer(ViewportPointerEvent e)
    {
        if (!_allowGizmoPreview) return false;
        ViewportWindow? window = _viewport.Window;
        if (e.Kind == ViewportPointer.RightDown && HasActiveSingleGizmo)
        {
            CancelGizmoGesture();
            return true;
        }
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown when _gizmoShown is { World: { } world, Availability: { } availability } && _worker is not null &&
                                               _cameraInitialized && window is { Width: > 0, Height: > 0 }:
            {
                CameraMatrices? camera = ViewportProjection(window);
                if (camera is null) return false;
                GizmoMode mode = GizmoLayout.EffectiveMode(availability, ModeUi);
                GizmoSpace space = GizmoLayout.EffectiveSpace(world, SpaceUi);
                Vector3[] directions = GizmoLayout.Directions(world, mode, space);
                var origin = new Vector3(world[12], world[13], world[14]);
                var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
                var pointer = new Vector2(e.X, e.Y);
                GizmoHandle?[]? handles = Gizmo.Handles(camera, rect, origin, directions);
                if (handles is not null && Gizmo.Grab(handles, directions, camera, mode, pointer) is GizmoGrab grab)
                {
                    _gizmoGrab = grab;
                    _gizmoPlaneGrab = null;
                    UpdateAddMeshButton();
                    UpdateHierarchyActions();
                    _gizmoGrabMode = mode;
                    CancelViewportNavigation();
                    _worker.BeginGizmoDrag(grab.Axis);
                    _inputLine = "gizmo " + mode + " " + grab.Axis;
                    return true;
                }
                if (mode == GizmoMode.Translate &&
                    GizmoPlanar.Grab(camera, rect, origin, directions, pointer) is GizmoPlaneGrab planeGrab)
                {
                    _gizmoGrab = null;
                    _gizmoPlaneGrab = planeGrab;
                    UpdateAddMeshButton();
                    UpdateHierarchyActions();
                    _gizmoGrabMode = GizmoMode.Translate;
                    CancelViewportNavigation();
                    _worker.BeginGizmoPlaneDrag(planeGrab.Plane);
                    _inputLine = "gizmo Translate " + planeGrab.Plane;
                    return true;
                }
                return false;
            }
            case ViewportPointer.Move when _gizmoPlaneGrab is { } planeGrab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                if (GizmoPlanar.DragDelta(planeGrab, new Vector2(e.X, e.Y)) is Vector2 uv)
                    _worker?.GizmoPlaneDragTo(uv, effectiveSnap, e.ArrivalTicks);
                return true;
            }
            case ViewportPointer.LeftUp when _gizmoPlaneGrab is { } planeGrab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.EndGizmoPlaneDrag(GizmoPlanar.DragDelta(planeGrab, new Vector2(e.X, e.Y)), effectiveSnap, e.ArrivalTicks);
                _gizmoPlaneGrab = null;
                UpdateAddMeshButton();
                UpdateHierarchyActions();
                return true;
            }
            case ViewportPointer.Move when _gizmoGrab is { } grab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.GizmoDragTo(Gizmo.DragAmount(_gizmoGrabMode, grab, new Vector2(e.X, e.Y)), e.ArrivalTicks, effectiveSnap);
                return true;
            }
            case ViewportPointer.LeftUp when _gizmoGrab is { } grab:
            {
                bool effectiveSnap = GizmoSnapSettings.EffectiveSnap(_gizmoSnap.IsChecked == true, e.Control);
                _worker?.EndGizmoDrag(Gizmo.DragAmount(_gizmoGrabMode, grab, new Vector2(e.X, e.Y)), e.ArrivalTicks, effectiveSnap);
                _gizmoGrab = null;
                UpdateAddMeshButton();
                UpdateHierarchyActions();
                return true;
            }
            default:
                return false;
        }
    }

    private void OnPointer(ViewportPointerEvent e)
    {
        if (MarqueePointer(e)) return;
        if (_leaveInProgress || _recoveryDecision) return;
        if (_recorder is not null && MeasureDrag(e)) return;
        if (!_glassPickArmed && _alignmentId is null && ViewportVisibilityReady &&
            (_viewportMembership is null || _selection.Nodes.All(_viewportMembership.Pickable)))
        {
            if (GroupGizmoPointer(e)) return;
            if (GizmoPointer(e)) return;
        }
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown:
            case ViewportPointer.MiddleDown:
            case ViewportPointer.RightDown:
            {
                if (FocusManager?.GetFocusedElement() is TextBox && CurrentSceneInput() is null && _batchDraft is null)
                    FocusManager.Focus(null);
                ViewportButton button = e.Kind switch
                {
                    ViewportPointer.MiddleDown => ViewportButton.Middle,
                    ViewportPointer.RightDown => ViewportButton.Right,
                    _ => ViewportButton.Left,
                };
                ViewportGestureStart start = _viewportNav.BeginPointer(button, e.X, e.Y, e.Alt, e.Control, e.Shift);
                if (start.CancelAltMenu) _menuAltPressed = false;
                if (start.Capture) _viewport.Window?.BeginNavigationCapture();
                if (_viewportNav.IsFlyActive) _lastFlyTick = e.ArrivalTicks;
                break;
            }
            case ViewportPointer.Move when _viewportNav.IsActive:
            {
                float height = _viewport.Window?.Height ?? 0;
                (ViewportMotion? motion, bool startCapture) = _viewportNav.MovePointer(e.X, e.Y, NavigationSpeed, height);
                if (startCapture) _viewport.Window?.BeginNavigationCapture();
                if (motion is ViewportMotion m && (_navigationReady || _navigationPending))
                    MoveViewport(m, e.ArrivalTicks);
                break;
            }
            case ViewportPointer.LeftUp:
            case ViewportPointer.MiddleUp:
            case ViewportPointer.RightUp:
            {
                ViewportButton button = e.Kind switch
                {
                    ViewportPointer.MiddleUp => ViewportButton.Middle,
                    ViewportPointer.RightUp => ViewportButton.Right,
                    _ => ViewportButton.Left,
                };
                ViewportPointerEnd end = _viewportNav.EndPointer(button);
                if (end.ReleaseCapture) _viewport.Window?.EndNavigationCapture();
                if (end.TriggerPick) Pick(e.X, e.Y, e.ArrivalTicks, toggle: end.TogglePick);
                break;
            }
        }
        _inputLine = "forwarded " + e.Kind + " at " + e.X + "," + e.Y;
    }

    // Plan 0066 M1: Shift + left drag on the selected entity is the measurement drag (any left drag in a driven run,
    // whose injected input cannot rely on keyboard focus). Returns whether it took the event.
    private bool MeasureDrag(ViewportPointerEvent e)
    {
        switch (e.Kind)
        {
            case ViewportPointer.LeftDown when (e.Shift || _options.DriveDrags > 0) && _worker is not null && _cameraInitialized &&
                                               _selection.Node is EntityGuid selected && _viewport.Window is { } window:
                _dragPress = (e.X, e.Y);
                _recorder!.Press(e.ArrivalTicks);
                _log.Write("ui press at " + e.X + "," + e.Y);
                _worker.BeginDrag(selected, _camera.Pose(), window.Height);
                _inputLine = "measurement drag of " + selected.Value.ToString("N")[..8];
                return true;
            case ViewportPointer.Move when _dragPress is { } press:
                _worker?.DragTo(e.X - press.X, e.Y - press.Y, e.ArrivalTicks);
                return true;
            case ViewportPointer.LeftUp when _dragPress is { } press:
                _worker?.EndDrag(e.X - press.X, e.Y - press.Y, e.ArrivalTicks);
                _recorder!.Release(e.ArrivalTicks);
                _log.Write("ui release at " + e.X + "," + e.Y);
                _dragPress = null;
                return true;
            default:
                return false;
        }
    }

    private void OnWheel(int delta, long arrivalTicks)
    {
        if (_marqueeArmed && CancelMarquee("Box selection canceled.")) return;
        CancelMarquee();
        if (_leaveInProgress || _recoveryDecision) return;
        if (_groupGrab is not null || HasActiveSingleGizmo || !(_navigationReady || _navigationPending)) return;
        ViewportWheelResult wheel = _viewportNav.Wheel(delta / 120.0f, NavigationSpeed);
        MoveViewport(wheel.Motion, arrivalTicks, keepFeedback: wheel.IsFlySpeed);
        if (wheel.IsFlySpeed)
            ShowNavigationMessage(string.Format(CultureInfo.InvariantCulture, "Fly speed · {0:0.##} u/s", _camera.FlySpeed));
        _inputLine = "forwarded wheel " + delta;
    }

    private void Pick(int x, int y, long arrivalTicks, bool toggle = false)
    {
        ViewportWindow? window = _viewport.Window;
        if (window is null || _worker is null || window.Width <= 0 || window.Height <= 0) return;
        if (!ViewportVisibilityReady)
        {
            CheckViewportVisibility();
            return;
        }
        CameraMatrices? matrices = ViewportProjection(window);
        if (matrices is null) return;
        if (_alignmentId is not null)
        {
            PickAlignmentFace(window,matrices,x,y);
            return;
        }
        if (_glassPickArmed)
        {
            _glassPickArmed = false;
            LocateGlassAt(window, x, y);
            return;
        }
        if (_materialPickArmed)
        {
            _materialPickArmed = false;
            LocateSurfaceMaterial(window, matrices, x, y);
            return;
        }
        ulong request = ++_pickRequest;
        ulong selectionGen = _selection.Generation;
        // E1's order: a light or camera marker under the pointer wins, else the geometry pick (the Runtime's raycast).
        var rect = new Atlantis.Editor.Model.PixelRect(0, 0, window.Width, window.Height);
        var markers = _viewportMembership is { } membership
            ? _markers.Where(marker => membership.Pickable(marker.Entity)).ToArray() : _markers;
        if (Picking.PickMarker(markers, matrices, rect, x, y) is EntityGuid marker)
        {
            var worker = _worker;
            long camera = _viewportCameraIntent;
            void SelectMarker()
            {
                if (request != _pickRequest || !ReferenceEquals(worker, _worker) || camera != _viewportCameraIntent ||
                    !ViewportVisibilityReady || _viewportMembership?.Pickable(marker) == false ||
                    (toggle && _selection.Generation != selectionGen)) return;
                ApplyViewportPick(marker, toggle, scroll: !toggle, explicitVisit: true);
                _pickLine = "pick: marker " + marker.Value.ToString("N")[..8];
                UpdateStatus();
            }
            if (_viewportVisibility is null) SelectMarker();
            else worker.ConfirmViewportMarker(marker, worker.VisibilityIntent, SelectMarker);
            return;
        }
        float ndcX = (float)x / window.Width * 2.0f - 1.0f;
        float ndcY = (float)y / window.Height * 2.0f - 1.0f;
        _worker.Raycast(CameraConvention.RayThroughNdc(matrices, ndcX, ndcY), arrivalTicks, request,
            _viewportCameraIntent, toggle, selectionGen);
    }

    private void LocateSurfaceMaterial(ViewportWindow window, CameraMatrices matrices, int x, int y)
    {
        if (_worker is not { } worker || BistroLocatorProtected() || !_locateSurfaceMaterial.IsEnabled ||
            x < 0 || x >= window.Width || y < 0 || y >= window.Height)
        { ShowNavigationMessage("Finish the current edit and pick a current viewport pixel."); return; }
        if (!BistroVisibilityAllowed)
        { ShowNavigationMessage("Restore viewport visibility before locating a material."); return; }
        var ray = CameraConvention.RayThroughNdc(matrices, (float)x / window.Width * 2 - 1, (float)y / window.Height * 2 - 1);
        var lens = (_sceneProjection ?? _camera.Pose()).Lens;
        float dot = Vector3.Dot(ray.Direction, -new Vector3(matrices.View[2], matrices.View[6], matrices.View[10]));
        if (!float.IsFinite(dot) || dot <= 0) return;
        ulong request = ++_pickRequest;
        ulong selection = _selection.Generation;
        ShowNavigationMessage("Checking the material binding and its known uses…");
        worker.LocateMaterialBinding(new Ray(ray.Origin, ray.Direction), lens.NearZ / dot, lens.FarZ / dot,
            selection, _viewportCameraIntent, (binding, error) =>
        {
            if (request != _pickRequest || !ReferenceEquals(_worker, worker) || _shuttingDown) return;
            if (binding is null || selection != _selection.Generation || BistroLocatorProtected() ||
                !worker.MaterialBindingCurrent(binding) ||
                _hierarchyRows.FirstOrDefault(row => row.Node == binding.Hit.Entity) is not { } row ||
                !ReferenceEquals(row.Incarnation, binding.Target.NodeIdentity))
            { ShowNavigationMessage(error ?? "Material location expired. Pick again."); return; }
            CloseMaterialDiagnostic();
            _locatedMaterial = binding;
            _locateMaterialFocus = binding.Target.Address;
            if (!_hierarchyProjection.Rows.Any(item => item.Node == row.Node)) ClearHierarchyFilters();
            SetSelection(row.Node, scroll: true);
            ShowNavigationMessage("Located the verified Material slot.");
            if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();
            QueryMaterial();
        });
    }

    private bool CanUseLocatedMaterial(LocatedMaterialBinding binding) =>
        ReferenceEquals(_locatedMaterial, binding) && _selection.Node == binding.Hit.Entity &&
        !BistroLocatorProtected() && _worker?.MaterialBindingCurrent(binding) == true;

    private Control BuildLocatedMaterial(LocatedMaterialBinding binding)
    {
        var status = EditorVisuals.Secondary(binding.Complete ? "Complete for the current document"
            : "Check incomplete · showing known direct uses");
        status.TextWrapping = TextWrapping.Wrap;
        var edit = new Button { Content = "Edit shared material" };
        var duplicate = new Button { Content = "Duplicate for this binding" };
        var replace = new Button { Content = "Replace this binding with copy" };
        var copyNote = new Button { Content = "Copy published review note" };
        var diagnose = new Button { Content = "Compare Base Color" };
        diagnose.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing base color.";
        }, RoutingStrategies.Tunnel);
        diagnose.Click += (_, _) => CompareMaterialDiagnostic(binding, diagnose);
        var normalRoughness = new Button { Content = "Compare Normal & Roughness" };
        normalRoughness.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing material inputs.";
        }, RoutingStrategies.Tunnel);
        normalRoughness.Click += (_, _) => CompareMaterialDiagnostic(binding, normalRoughness, MaterialDiagnosticMode.NormalRoughness);
        var metallic = new Button { Content = "Compare Metallic & Environment Reflection" };
        metallic.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!BistroLocatorProtected()) return;
            e.Handled = true;
            _editLine.Text = "Finish the current draft or gesture before comparing material inputs.";
        }, RoutingStrategies.Tunnel);
        metallic.Click += (_, _) => CompareMaterialDiagnostic(binding, metallic, MaterialDiagnosticMode.MetallicEnvironment);
        copyNote.Click += async (_, _) =>
        {
            if (_publishedMaterialCopy is not { } review || review.Scene != binding.Scene ||
                review.Node != binding.Hit.Entity || review.Original != binding.Hit.Material || Clipboard is not { } clipboard)
            { _editLine.Text = "No verified published copy is recorded for this binding."; return; }
            await clipboard.SetTextAsync(review.ToString());
            _editLine.Text = "Review note copied.";
        };
        var note = new TextBox { PlaceholderText = "Paste the published copy review note", MaxLength = 512 };
        edit.Click += (_, _) => OpenLocatedMaterial(MaterialMode.Edit, binding, edit);
        duplicate.Click += (_, _) => OpenLocatedMaterial(MaterialMode.Copy, binding, duplicate);
        replace.Click += (_, _) =>
        {
            if (!CanUseLocatedMaterial(binding) || MaterialBindingReview.Parse(note.Text ?? "") is not { } review ||
                review.Scene != binding.Scene || review.Node != binding.Hit.Entity || review.Mesh != binding.Hit.Mesh ||
                review.Original != binding.Hit.Material)
            { _editLine.Text = "The review note does not match the current binding. Locate the original surface again."; return; }
            var field = _inspectorShown?.Fields.FirstOrDefault(item => item.Path == MaterialBindingPick.Slot);
            if (field is null) return;
            note.Clear();
            BeginAssetReference(field, replace, binding.Hit.Entity, binding, review.Copy);
        };
        return EditorVisuals.Group(EditorVisuals.Heading("Located material"), EditorVisuals.Stack(5,
            EditorVisuals.Secondary(binding.Name), EditorVisuals.Details(binding.Hit.Material.ToString()),
            EditorVisuals.Secondary(MaterialBindingPick.Slot), status,
            EditorVisuals.Disclosure($"{binding.KnownUses.Count} other known uses", new ScrollViewer
            {
                MaxHeight = 132,
                Content = EditorVisuals.Details(string.Join("\n", binding.KnownUses))
            }),
            EditorVisuals.Secondary("A shared edit affects every use after activation, including uses outside this document."),
            diagnose, normalRoughness, metallic, EditorVisuals.Actions(edit, duplicate), copyNote, note, replace));
    }

    private void OpenLocatedMaterial(MaterialMode mode, LocatedMaterialBinding binding, Button origin)
    {
        if (!CanUseLocatedMaterial(binding) || _worker is not { } worker || _materialWindow is not null ||
            !_materialCanWrite || _materialSettlement.BlocksSave)
        { _editLine.Text = "The binding or material workspace is unavailable. Locate the surface again."; return; }
        worker.RecheckMaterialBinding(binding, current =>
        {
            if (!current || !CanUseLocatedMaterial(binding))
            { _editLine.Text = "The binding changed. Locate the surface again."; return; }
            worker.ReadMaterial(binding.Hit.Material, (result, legacy, packed, occlusion, combined) =>
            {
                if (!ReferenceEquals(_worker, worker) || !CanUseLocatedMaterial(binding) || !result.IsOk ||
                    result.Value.Material != binding.Hit.Material || (mode == MaterialMode.Edit && !result.Value.Editable))
                { _editLine.Text = "This material cannot be edited in the current workspace or the binding expired."; return; }
                ShowMaterialEditor(mode, origin, result.Value, binding.Name, legacy, packed, occlusion, combined, binding);
            });
        });
    }

    private void OnPicked(PickResult pick)
    {
        if (pick.Request != 0 && pick.Request != _pickRequest) return;
        if (pick.Toggle && pick.SelectionGeneration != _selection.Generation) return;
        if (pick.Result.Error is ControlError error)
        {
            _pickLine = "pick: " + error;
        }
        else if (pick.Result.Hit is RayHit hit)
        {
            if (!ViewportVisibilityReady || _viewportMembership?.Pickable(hit.Entity) == false) return;
            ApplyViewportPick(hit.Entity, pick.Toggle, scroll: !pick.Toggle, explicitVisit: pick.Request != 0);
            _pickLine = string.Format(CultureInfo.InvariantCulture, "pick: {0} at {1:F3} ({2:F1} ms)", hit.Entity, hit.Distance,
                                      pick.InputToAnswerMs);
        }
        else
        {
            ApplyViewportPick(null, pick.Toggle, scroll: true, explicitVisit: false);
            _pickLine = string.Format(CultureInfo.InvariantCulture, "pick: no hit ({0:F1} ms)", pick.InputToAnswerMs);
        }
        UpdateStatus();
    }

    private void ApplyViewportPick(EntityGuid? hit, bool toggle, bool scroll, bool explicitVisit)
    {
        ViewportPickOutcome outcome = ViewportPickSelection.Apply(_selection, hit, toggle);
        if (outcome == ViewportPickOutcome.PreservedOnMiss) return;
        if (outcome == ViewportPickOutcome.LimitReached)
        {
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
            return;
        }
        ++_pickRequest;
        if (explicitVisit) RecordExplicitSelection();
        PublishSelection(scroll);
    }

    private void SetSelection(EntityGuid? node, bool scroll) => ApplySelection(node, scroll, explicitVisit: false);

    private void ApplySelection(EntityGuid? node, bool scroll, bool explicitVisit)
    {
        ++_pickRequest;
        _selection.Select(node);
        _hierarchyAnchor = node;
        _hierarchyFocusNode = node;
        if (explicitVisit) RecordExplicitSelection();
        PublishSelection(scroll);
    }

    private void SyncHierarchySelection(bool scroll)
    {
        bool wasSyncing = _syncingSelection;
        _syncingSelection = true;
        try
        {
            var selected = _entities.SelectedItems!;
            selected.Clear();
            foreach (HierarchyRow row in _hierarchyProjection.Rows.Where(row => _selection.Nodes.Contains(row.Node)))
                selected.Add(row);
            if (scroll && selected.Count == 1 && selected[0] is object item) _entities.ScrollIntoView(item);
        }
        finally { _syncingSelection = wasSyncing; }
    }

    private void PublishSelection(bool scroll)
    {
        CancelAxisScrub();
        CloseWorkspaceMenus();
        ObserveSceneStatistics();
        if (_locatedMaterial is { } located && _selection.Node != located.Hit.Entity) _locatedMaterial = null;
        if (_alignmentId is not null && _alignmentSelection != _selection.Generation) CancelAlignment("Selection changed.");
        UpdateAlignmentControls();
        if (_advertisedAssetDrop?.Field is { } field && field.Selection != _selection.Generation)
            ClearAssetDropFeedback();
        if (_gizmoShown?.Group?.Selection != _selection.Generation) CancelGroupGesture();
        SetGroupControls(_selection.Nodes.Count > 1);
        if (_batchView?.SelectionGeneration != _selection.Generation) ClearBatchInspector();
        SyncHierarchySelection(scroll);
        if (_selection.Nodes.Count > 1)
        {
            _gizmoGrab = null;
            _gizmoPlaneGrab = null;
            _gizmoShown = null;
            _dragPress = null;
            if (_pickedUp is not null || _hierarchyDrag is not null) ResetReparent(null);
            if (_batchView is null)
            {
                _inspectorPanel.Children.Clear();
                _inspectorPanel.Children.Add(EditorVisuals.Secondary($"Reading {_selection.Nodes.Count} selected nodes…"));
            }
        }
        CancelMarquee();
        _worker?.ShowSelection(_selection.Nodes, _selection.Generation);
        UpdateHierarchyActions();
    }

    private void OnHierarchySelected()
    {
        if (_syncingSelection) return;
        var nodes = _entities.SelectedItems!.OfType<HierarchyRow>().Select(row => row.Node).ToArray();
        ++_pickRequest;
        if (_selection.Set(nodes))
        {
            if (nodes.Length == 1)
            {
                _hierarchyAnchor = nodes[0];
                _hierarchyFocusNode = nodes[0];
            }
            RecordExplicitSelection();
            PublishSelection(scroll: false);
        }
        else
        {
            SyncHierarchySelection(scroll: false);
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
        }
    }

    private void ToggleHierarchyRow(HierarchyRow row)
    {
        if (!_hierarchyProjection.Rows.Any(item => ReferenceEquals(item, row))) return;
        ++_pickRequest;
        if (_selection.Toggle(row.Node))
        {
            _hierarchyAnchor = row.Node;
            _hierarchyFocusNode = row.Node;
            RecordExplicitSelection();
            PublishSelection(scroll: false);
        }
        else _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
    }

    private void ApplyHierarchyRangeResult(RangeSelectionResult result, bool scrollFocus)
    {
        if (result.Outcome == RangeSelectionOutcome.LimitReached)
        {
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
            return;
        }
        if (result.Outcome == RangeSelectionOutcome.NotVisible) return;
        _hierarchyAnchor = result.Anchor;
        _hierarchyFocusNode = result.Focus;
        if (result.Outcome == RangeSelectionOutcome.Applied)
        {
            ++_pickRequest;
            if (_selection.Set(result.Nodes))
            {
                if (result.Nodes.Count == 1) RecordExplicitSelection();
                PublishSelection(scroll: false);
            }
        }
        if (scrollFocus && result.Focus is EntityGuid focusId &&
            _hierarchyProjection.Rows.FirstOrDefault(r => r.Node == focusId) is { } focusRow)
        {
            _entities.ScrollIntoView(focusRow);
            if (_entities.ContainerFromItem(focusRow) is ListBoxItem focusItem) focusItem.Focus();
        }
    }

    private void OnHierarchyKeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & KeyModifiers.Control) != 0 && e.Key == Key.Space &&
            HierarchyResultButton(e.Source) is null && HierarchyItem(e.Source)?.DataContext is HierarchyRow row)
        {
            ToggleHierarchyRow(row);
            e.Handled = true;
        }
        else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 && e.Key is Key.Up or Key.Down)
        {
            var displayed = _hierarchyProjection.Rows.Select(r => r.Node).ToArray();
            int delta = e.Key == Key.Up ? -1 : 1;
            var result = HierarchyRangeSelection.StepFocus(
                displayed, _selection.Nodes, _hierarchyAnchor, _hierarchyFocusNode, delta);
            ApplyHierarchyRangeResult(result, scrollFocus: true);
            e.Handled = true;
        }
    }

    private void SetupSceneObjectMenu()
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(params SceneObjectPreset[] presets)
        {
            if (flyout.Items.Count != 0) flyout.Items.Add(new Separator());
            foreach (SceneObjectPreset preset in presets)
            {
                var item = new MenuItem { Header = SceneObjectPresets.Label(preset) };
                ToolTip.SetShowOnDisabled(item, true);
                item.Click += (_, _) => CreateSceneObject(preset);
                _createItems.Add(preset, item);
                flyout.Items.Add(item);
            }
        }
        Add(SceneObjectPreset.Empty, SceneObjectPreset.Camera, SceneObjectPreset.UnnamedRoot, SceneObjectPreset.EmptyChild);
        Add(SceneObjectPreset.DirectionalLight, SceneObjectPreset.PointLight);
        Add(SceneObjectPreset.Cube, SceneObjectPreset.Sphere, SceneObjectPreset.Plane);
        flyout.Opening += (_, _) => UpdateSceneObjectMenu();
        _create.Flyout = flyout;
        ToolTip.SetShowOnDisabled(_create, true);
    }

    private string? SceneObjectMenuUnavailable() => _worker is null || _referenceSessionFailed || !_reparentDocumentOpen
        ? "Open an authoring document."
        : _creatingObject ? "Creation is settling."
        : HasActiveSingleGizmo || _groupGrab is not null ? "Finish the Gizmo gesture first."
        : _reparentPending || _siblingMovePending || _duplicating || _addingMesh || _hierarchyDrag is not null
            ? "Finish the current scene edit first." : null;

    private void UpdateSceneObjectMenu()
    {
        string? reason = SceneObjectMenuUnavailable();
        _create.IsEnabled = reason is null;
        ToolTip.SetTip(_create, reason);
        foreach (var (preset, item) in _createItems)
        {
            bool allowed = SceneObjectPresets.Available(preset, _canAddMeshToDocument, _selection.Nodes.Count) &&
                (preset != SceneObjectPreset.EmptyChild || (!_hierarchyFilter.Active && SelectedReparentRow() is not null));
            item.IsEnabled = reason is null && allowed;
            ToolTip.SetTip(item, item.IsEnabled ? null : reason ?? (preset switch
            {
                SceneObjectPreset.EmptyChild => _hierarchyFilter.Active ? FilteredStructureReason : "Select exactly one live Hierarchy row.",
                SceneObjectPreset.UnnamedRoot => "Clear the Hierarchy selection.",
                _ => "Open a hand-authored scene to use named presets."
            }));
        }
    }

    private void CreateSceneObject(SceneObjectPreset preset)
    {
        UpdateSceneObjectMenu();
        if (!_createItems[preset].IsEnabled || _worker is not { } worker) return;
        long request = _createRequest + 1, lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        HierarchyRow? parent = preset == SceneObjectPreset.EmptyChild ? SelectedReparentRow() : null;
        bool Current() => ReferenceEquals(_worker, worker) && request == _createRequest &&
            !_referenceSessionFailed && lifetime == worker.MeshDocumentLifetime;
        bool accepted = worker.CreateSceneObject(preset, parent, lifetime, selection, notice =>
        {
            if (Current()) _editLine.Text = notice;
        }, created =>
        {
            if (Current() && _selection.Generation == selection && _hierarchyRows.Any(row => row.Node == created))
                SetSelection(created, true);
        }, () =>
        {
            if (!Current()) return;
            _creatingObject = false;
            UpdateHierarchyActions();
        });
        if (accepted)
        {
            _createRequest = request;
            _creatingObject = true;
        }
        _editLine.Text = accepted ? $"Creating {SceneObjectPresets.Label(preset)}…" : "Create refused. Refresh and try again.";
        UpdateHierarchyActions();
    }

    private void UpdateHierarchyActions()
    {
        UpdateVisibilityActions();
        UpdateBatchRename();
        UpdateSavePrefab();
        if (GroupEditRefusal() is not null || _selection.Nodes.Count != 1 || _hierarchyFilter.Active)
        {
            _pendingPrefabSync?.Cancel();
            _pendingPrefabUpdate?.Cancel();
        }
        UpdateWorkspaceReset();
        UpdateViewportNavigationActions();
        UpdateHierarchyFilterStatus();
        UpdateSelectionHistoryControls();
        bool multiple = _selection.Nodes.Count > 1;
        _duplicate.Content = multiple ? "Duplicate subtrees" : "Duplicate subtree";
        string? reason = _worker is null || _referenceSessionFailed ? "Connect to an authoring session."
            : _hierarchyFilter.Active ? FilteredStructureReason
            : !_canAddMeshToDocument ? "Open a hand-authored scene to duplicate nodes."
            : _duplicating ? "A duplicate is settling."
            : HasActiveSingleGizmo || _groupGrab is not null ? "Finish the active Gizmo gesture."
            : multiple && _worker.DuplicateBatchAvailable != true ? "The open document does not support guarded duplicate."
            : _selection.Nodes.Count == 0 || _selection.Nodes.Any(node => !_hierarchyRows.Any(row => row.Node == node))
                ? "Select live nodes in the Hierarchy."
                : null;
        _duplicate.IsEnabled = reason is null;
        UpdateSceneObjectMenu();
        _destroy.Content = multiple ? "Destroy subtrees" : "Destroy subtree";
        string? destroyReason = DestroyUnavailableReason();
        _destroy.IsEnabled = destroyReason is null;
        bool gizmoTools = _allowGizmoPreview && _selection.Nodes.Count < 2;
        bool groupTools = _selection.Nodes.Count > 1 && !HasHiddenSelection() && _gizmoShown?.Group is { } group &&
            group.Selection == _selection.Generation;
        _gizmoMode.IsEnabled = _gizmoSnap.IsEnabled = gizmoTools || groupTools;
        _gizmoSpace.IsEnabled = gizmoTools;
        foreach (Control control in new Control[] { _gizmoMode, _gizmoSnap })
            ToolTip.SetTip(control, multiple && !groupTools ? HasHiddenSelection() ? HiddenBatchReason :
                "Group placement requires a current editable selection and guarded Transform support." : null);
        SyncGizmoSegments();
        ToolTip.SetTip(_duplicate, reason ?? "Duplicate (Ctrl+D)");
        bool canCapture = CanCaptureReparent(drag: false) && SelectedReparentRow() is not null;
        _pickUp.IsEnabled = canCapture;
        _toRoot.IsEnabled = canCapture && SelectedReparentRow()?.Parent is not null;
        _moveHere.IsEnabled = canCapture && _pickedUp is { } pickup && _selection.Node != pickup.Node;
        bool canReorder = _worker?.SiblingOrderAvailable == true && _canAddMeshToDocument && canCapture &&
            _pickedUp is null && _hierarchyDrag is null;
        _moveUp.IsEnabled = canReorder && DisplayedSibling(SiblingDirection.Up) is not null;
        _moveDown.IsEnabled = canReorder && DisplayedSibling(SiblingDirection.Down) is not null;
        foreach (Button button in new[] { _destroy, _pickUp, _moveHere, _toRoot, _moveUp, _moveDown }.Concat(_inspectorStructureButtons))
        {
            if (_inspectorStructureButtons.Contains(button)) button.IsEnabled = !_hierarchyFilter.Active;
            ToolTip.SetTip(button, ReferenceEquals(button, _destroy)
                ? (destroyReason ?? (multiple ? "Destroy subtrees (Delete)" : "Destroy subtree (Delete)"))
                : _hierarchyFilter.Active ? FilteredStructureReason : null);
        }
        foreach (Action update in _batchButtons) update();
        _hiddenBatchStatus.IsVisible = multiple && HasHiddenSelection();
    }

    private HierarchyRow? DisplayedSibling(SiblingDirection direction)
    {
        if (SelectedReparentRow() is not { } row) return null;
        var siblings = _hierarchyRows.Where(r => r.Parent == row.Parent).ToList();
        int index = siblings.FindIndex(candidate => ReferenceEquals(candidate, row));
        int adjacent = index + (direction == SiblingDirection.Up ? -1 : 1);
        return index >= 0 && adjacent >= 0 && adjacent < siblings.Count ? siblings[adjacent] : null;
    }

    private void MoveSelectedSibling(SiblingDirection direction)
    {
        Button button = direction == SiblingDirection.Up ? _moveUp : _moveDown;
        if (!button.IsEnabled || _worker is not { } worker || SelectedReparentRow() is not { } row ||
            DisplayedSibling(direction) is not { } sibling) return;
        long lifetime = _meshDocumentLifetime;
        _siblingMovePending = worker.MoveSibling(row, sibling, direction, lifetime, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || lifetime != worker.MeshDocumentLifetime) return;
            _siblingMovePending = false;
            ShowReparentState(notice);
            UpdateHierarchyActions();
        });
        ShowReparentState(_siblingMovePending ? "Moving sibling…" : "Sibling swap refused. Refresh before retrying.");
        UpdateHierarchyActions();
    }

    private void ShowDuplicateState(string notice)
    {
        _duplicateState.Text = notice;
        _duplicateState.IsVisible = notice.Length > 0;
    }

    private string? PrefabRegistrationRefusal() => !_options.AllowPrefabRegistration
        ? "Launch the Editor with --allow-prefab-registration to register a Prefab."
        : _documentState.State?.Provenance != Atlantis.Gameplay.Authoring.Provenance.HandAuthored ||
          _referenceSessionFailed || _worker is null
            ? "Open an editable hand-authored scene."
        : _hierarchyFilter.Active || _selection.Nodes.Count != 1 || SelectedReparentRow() is null
            ? "Select one visible subtree with the Hierarchy filter cleared."
        : GroupEditRefusal();

    private void UpdateSavePrefab()
    {
        string? refusal = PrefabRegistrationRefusal();
        _savePrefab.IsEnabled = !_savingPrefab && refusal is null && Codec.ValidSaveAsName(_prefabName.Text);
        ToolTip.SetTip(_savePrefab, refusal ?? "Use lowercase letters, numbers or underscores, starting with a letter.");
    }

    private void SaveSelectedPrefab()
    {
        if (_savingPrefab || PrefabRegistrationRefusal() is not null || _worker is not { } worker ||
            SelectedReparentRow() is not { } row || _documentState.State is not { } document ||
            _prefabName.Text is not string name || !Codec.ValidSaveAsName(name)) return;
        _savingPrefab = true;
        UpdateSavePrefab();
        long lifetime = _meshDocumentLifetime;
        ShowDuplicateState("Registering Prefab…");
        worker.SavePrefab(name, row, document.Token, lifetime, _selection.Generation, notice =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            _savingPrefab = false;
            ShowDuplicateState(notice);
            UpdateSavePrefab();
        });
    }

    private void DuplicateSelectedSubtree()
    {
        if (!_duplicate.IsEnabled || _worker is not { } worker) return;
        if (_selection.Nodes.Count > 1)
        {
            DuplicateSelectedSubtrees(worker);
            return;
        }
        if (SelectedReparentRow() is not { } sourceRow) return;
        EntityGuid source = sourceRow.Node;
        long request = ++_duplicateRequest;
        long lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        _duplicating = true;
        ShowDuplicateState("Duplicating subtree…");
        UpdateHierarchyActions();
        worker.DuplicateSubtree(source, lifetime, (node, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _duplicateRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _duplicating = false;
            ShowDuplicateState(notice);
            if (_selection.Generation == selection && node is EntityGuid created &&
                _hierarchyRows.Any(row => row.Node == created))
                SetSelection(created, true);
            UpdateHierarchyActions();
        }, sourceRow);
    }

    private void DuplicateSelectedSubtrees(EditorWorker worker)
    {
        long request = ++_duplicateRequest;
        long lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        ulong pick = _pickRequest;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        _duplicating = worker.DuplicateSubtrees(rows, lifetime, selection, (roots, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _duplicateRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _duplicating = false;
            ShowDuplicateState(notice);
            if (roots is not null && _selection.Generation == selection && _pickRequest == pick)
            {
                ++_pickRequest;
                _selection.Set(roots);
                PublishSelection(scroll: true);
            }
            UpdateHierarchyActions();
        });
        ShowDuplicateState(_duplicating ? "Duplicating subtrees…" : "Duplicate refused. Refresh the selection and retry.");
        UpdateHierarchyActions();
    }

    private HierarchyRow[]? SelectedDestroyRows()
    {
        if (_worker is null || _referenceSessionFailed || !_reparentDocumentOpen ||
            _hierarchyFilter.Active || _selection.Nodes.Count == 0 || HasHiddenSelection() ||
            HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ||
            _duplicating || _reparentPending || _siblingMovePending)
            return null;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        return rows.Length == _selection.Nodes.Count ? rows : null;
    }

    private HierarchyRow[]? SelectedDropRows()
    {
        if (_worker is null || _referenceSessionFailed || !_reparentDocumentOpen || !_allowGizmoPreview ||
            PlaytestActive || _leaveInProgress || _recoveryDecision ||
            CurrentSceneInput() is not null || _batchDraft is not null || _axisScrub is not null ||
            HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ||
            _assetDrag is not null || _marqueeAnchor is not null || _alignmentId is not null ||
            _duplicating || _reparentPending || _siblingMovePending ||
            _selection.Nodes.Count == 0 || _selection.Nodes.Count > Doc.RequireTransformBatchRevision.MaxNodes ||
            HasHiddenSelection())
            return null;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        return rows.Length == _selection.Nodes.Count ? rows : null;
    }

    private bool DropSelectedToSurface(Action<string>? settled = null)
    {
        if (_worker is not { } worker || SelectedDropRows() is not { } rows) return false;
        worker.DropSelectionToSurface(rows, _selection.Generation, _meshDocumentLifetime, settled);
        return true;
    }

    private string? DestroyUnavailableReason() => _worker is null || _referenceSessionFailed || !_reparentDocumentOpen
        ? "Connect to an authoring session."
        : _hierarchyFilter.Active ? FilteredStructureReason
        : _duplicating || _reparentPending || _siblingMovePending ? "Finish the current scene edit first."
        : HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ? "Finish the active gesture first."
        : _selection.Nodes.Count == 0 || HasHiddenSelection() ||
          _selection.Nodes.Any(node => !_hierarchyRows.Any(row => row.Node == node))
            ? "Select live visible nodes in the Hierarchy."
            : null;

    private bool DestroySelectedSubtrees()
    {
        if (!_destroy.IsEffectivelyEnabled || _worker is not { } worker || SelectedDestroyRows() is not { } rows)
            return false;
        worker.DestroySubtrees(rows);
        return true;
    }

    private bool CanCaptureReparent(bool drag) =>
        !_hierarchyFilter.Active && _worker is not null && !_referenceSessionFailed && _reparentDocumentOpen && _selection.Nodes.Count == 1 &&
        (!drag || _canAddMeshToDocument) && !_reparentPending && !_siblingMovePending && !HasActiveSingleGizmo;

    private HierarchyRow? SelectedReparentRow() =>
        _entities.SelectedItem is HierarchyRow row && row.Node == _selection.Node ? row : null;

    private ReparentSource? CaptureSelectedReparent()
    {
        if (!CanCaptureReparent(drag: false) || SelectedReparentRow() is not { } row) return null;
        _pickedUp = null;
        return _worker?.CaptureReparent(row, _meshDocumentLifetime);
    }

    private static ListBoxItem? HierarchyItem(object? source) =>
        source is ListBoxItem item ? item : (source as Visual)?.FindAncestorOfType<ListBoxItem>();

    private void OnHierarchyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _hierarchyPress = null;
        var props = e.GetCurrentPoint(_entities).Properties;
        if (props.IsRightButtonPressed)
        {
            if (HierarchyResultButton(e.Source) is not null) return;
            if (PlaytestActive || _leaveInProgress || _recoveryDecision ||
                _hierarchyDrag is not null || _assetDrag is not null)
                return;
            if (HierarchyItem(e.Source) is { DataContext: HierarchyRow rightRow } rightItem)
            {
                if (!_selection.Nodes.Contains(rightRow.Node))
                    ApplySelection(rightRow.Node, scroll: false, explicitVisit: true);
                rightItem.Focus();
                ShowHierarchyContextMenu(rightItem, rightRow);
            }
            else
            {
                ShowHierarchyContextMenu(_entities, null);
            }
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed ||
            HierarchyItem(e.Source) is not { DataContext: HierarchyRow row } item) return;
        if (HierarchyResultButton(e.Source) is not null) return;
        if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            bool additive = (e.KeyModifiers & KeyModifiers.Control) != 0;
            var displayed = _hierarchyProjection.Rows.Select(r => r.Node).ToArray();
            var result = HierarchyRangeSelection.ApplyRange(displayed, _selection.Nodes, _hierarchyAnchor, row.Node, additive);
            ApplyHierarchyRangeResult(result, scrollFocus: false);
        }
        else if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            ToggleHierarchyRow(row);
        }
        else
        {
            ApplySelection(row.Node, scroll: false, explicitVisit: true);
            if (e.ClickCount == 2 && (e.KeyModifiers & KeyModifiers.Alt) == 0)
            {
                if (!PlaytestActive && !_leaveInProgress && !_recoveryDecision && _focusSelection.IsEffectivelyEnabled)
                    NavigateViewport(_selection.Nodes);
            }
            else if (e.ClickCount == 1 && CanCaptureReparent(drag: true))
            {
                _hierarchyPress = (row, e, e.GetPosition(_entities));
            }
        }
        item.Focus();
        e.Handled = true;
    }

    private async void OnHierarchyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_hierarchyPress is not { } press) return;
        if (e.Pointer != press.Event.Pointer || !e.GetCurrentPoint(_entities).Properties.IsLeftButtonPressed)
        {
            _hierarchyPress = null;
            return;
        }
        var displacement = e.GetPosition(_entities) - press.Position;
        if (Math.Max(Math.Abs(displacement.X), Math.Abs(displacement.Y)) < 5) return;
        _hierarchyPress = null;
        if (!CanCaptureReparent(drag: true) || !Equals(SelectedReparentRow(), press.Row) || _worker is not { } worker ||
            worker.CaptureReparent(press.Row, _meshDocumentLifetime) is not { } source) return;

        _pickedUp = null;
        string token = Guid.NewGuid().ToString("N");
        _hierarchyDropPointer = null;
        _hierarchyDrag = (source, token, worker.SiblingMoveSupported);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(ReparentDragFormat, token));
        try
        {
            await DragDrop.DoDragDropAsync(press.Event, data, DragDropEffects.Move);
        }
        finally
        {
            worker.CancelReparent(source);
            if (_hierarchyDrag?.Source == source)
            {
                _hierarchyDrag = null;
                _hierarchyDropPointer = null;
                ClearHierarchyDropFeedback();
                UpdateHierarchyActions();
            }
        }
    }

    private (ListBoxItem Item, HierarchyRow Row, SiblingPlacement? Placement)? HierarchyDropTarget(DragEventArgs e)
    {
        if (_hierarchyDrag is not { } drag || !CanCaptureReparent(drag: true) ||
            _worker is not { } worker || drag.Source.Lifetime != worker.MeshDocumentLifetime ||
            drag.Relative != worker.SiblingMoveSupported ||
            e.DataTransfer.TryGetValue(ReparentDragFormat) != drag.Token ||
            HierarchyItem(e.Source) is not { DataContext: HierarchyRow target } item ||
            !_hierarchyRows.Any(row => row.Node == drag.Source.Node))
            return null;

        double height = item.Bounds.Height;
        double pointer = e.GetPosition(item).Y;
        if (drag.Relative && height > 0 && (pointer < height / 4 || pointer >= 3 * height / 4))
        {
            SiblingPlacement placement = pointer < height / 4 ? SiblingPlacement.Before : SiblingPlacement.After;
            if (!worker.SiblingOrderAvailable || target.Node == drag.Source.Node || target.Parent != drag.Source.Parent)
                return null;
            var interval = DisplayedDropInterval(drag.Source, target);
            bool noChange = interval.Count == 2 && (interval[0].Node == drag.Source.Node) == (placement == SiblingPlacement.Before);
            return interval.Count < 2 || noChange ? null : (item, target, placement);
        }

        if (target.Node == drag.Source.Parent) return null;
        for (HierarchyRow? current = target; current is not null;)
        {
            if (current.Node == drag.Source.Node) return null;
            current = current.Parent is EntityGuid parent ? _hierarchyRows.FirstOrDefault(row => row.Node == parent) : null;
        }
        return (item, target, null);
    }

    private IReadOnlyList<HierarchyRow> DisplayedDropInterval(ReparentSource source, HierarchyRow anchor)
    {
        var siblings = _hierarchyRows.Where(row => row.Parent == source.Parent).ToList();
        int from = siblings.FindIndex(row => row.Node == source.Node);
        int to = siblings.FindIndex(row => ReferenceEquals(row, anchor));
        return from < 0 || to < 0 ? Array.Empty<HierarchyRow>() :
            siblings.GetRange(Math.Min(from, to), Math.Abs(from - to) + 1);
    }

    private void ClearHierarchyDropFeedback()
    {
        _advertisedHierarchyDrop = null;
        _hierarchyDropLine.IsVisible = false;
        _hierarchyDropLabel.IsVisible = false;
        HighlightReparentTarget(null);
    }

    private void ShowHierarchyInsertion(ListBoxItem item, HierarchyRow anchor, SiblingPlacement placement)
    {
        ListBoxItem? endpoint = item;
        if (placement == SiblingPlacement.After)
        {
            int index = _hierarchyRows.ToList().FindIndex(row => ReferenceEquals(row, anchor));
            if (index >= 0)
            {
                while (index + 1 < _hierarchyRows.Count && _hierarchyRows[index + 1].Depth > anchor.Depth) ++index;
                endpoint = _entities.GetVisualDescendants().OfType<ListBoxItem>()
                    .FirstOrDefault(row => ReferenceEquals(row.DataContext, _hierarchyRows[index]));
            }
        }
        double y = placement == SiblingPlacement.Before ? 0 : endpoint?.Bounds.Height ?? 0;
        var point = endpoint?.TranslatePoint(new Point(0, y), _hierarchyDropFeedback);
        if (point is { } screen && screen.Y >= 1 && screen.Y < _hierarchyDropFeedback.Bounds.Height)
        {
            _hierarchyDropLine.Width = Math.Max(0, item.Bounds.Width - 8);
            Canvas.SetLeft(_hierarchyDropLine, screen.X + 4);
            Canvas.SetTop(_hierarchyDropLine, screen.Y - 1);
            _hierarchyDropLine.IsVisible = true;
            return;
        }
        _hierarchyDropLabel.Child = EditorVisuals.Ellipsis($"{placement} {anchor.Label}");
        _hierarchyDropLabel.MaxWidth = _hierarchyDropFeedback.Bounds.Width;
        Canvas.SetLeft(_hierarchyDropLabel, 4);
        Canvas.SetTop(_hierarchyDropLabel, 2);
        _hierarchyDropLabel.IsVisible = true;
    }

    private void HighlightReparentTarget(ListBoxItem? item)
    {
        if (ReferenceEquals(_reparentTargetRow, item)) return;
        _reparentTargetRow?.ClearValue(TemplatedControl.BackgroundProperty);
        _reparentTargetRow?.ClearValue(TemplatedControl.BorderBrushProperty);
        _reparentTargetRow?.ClearValue(TemplatedControl.BorderThicknessProperty);
        _reparentTargetRow = item;
        if (item is null) return;
        item.Background = EditorVisuals.Selected;
        item.BorderBrush = EditorVisuals.Focus;
        item.BorderThickness = new Thickness(1);
    }

    private bool IsAdvertisedHierarchyDrop(HierarchyRow row, SiblingPlacement? placement) =>
        _advertisedHierarchyDrop is { } advertised && advertised.Placement == placement &&
        _worker?.SameHierarchyIncarnation(advertised.Row, row) == true;

    private void OnHierarchyDragOver(object? sender, DragEventArgs e)
    {
        var target = HierarchyDropTarget(e);
        Point pointer = e.GetPosition(_entities);
        // The native drag loop can send a final DragOver at release even when the pointer stayed still.
        // After a row refresh, require pointer movement before advertising the changed target.
        if (_hierarchyDrag is { Relative: true } && _hierarchyDropPointer == pointer &&
            target is { } stationary && !IsAdvertisedHierarchyDrop(stationary.Row, stationary.Placement))
            target = null;
        _hierarchyDropPointer = pointer;
        ClearHierarchyDropFeedback();
        if (target is { } drop)
        {
            _advertisedHierarchyDrop = (drop.Row, drop.Placement);
            if (drop.Placement is SiblingPlacement placement) ShowHierarchyInsertion(drop.Item, drop.Row, placement);
            else HighlightReparentTarget(drop.Item);
        }
        e.DragEffects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnHierarchyDrop(object? sender, DragEventArgs e)
    {
        bool submitted = false;
        if (HierarchyDropTarget(e) is { } target && IsAdvertisedHierarchyDrop(target.Row, target.Placement) &&
            _hierarchyDrag is { } drag && _worker is { } worker)
        {
            if (target.Placement is SiblingPlacement placement)
            {
                _siblingMovePending = worker.MoveSiblingRelative(drag.Source, target.Row,
                    DisplayedDropInterval(drag.Source, target.Row), placement, notice =>
                    {
                        if (!ReferenceEquals(_worker, worker) || drag.Source.Lifetime != worker.MeshDocumentLifetime) return;
                        _siblingMovePending = false;
                        ShowReparentState(notice);
                        UpdateHierarchyActions();
                    });
                submitted = _siblingMovePending;
                if (submitted) UpdateHierarchyActions();
            }
            else submitted = SubmitReparent(drag.Source, target.Row, drag: true);
        }
        ClearHierarchyDropFeedback();
        e.DragEffects = submitted ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void ShowReparentState(string notice)
    {
        _reparentState.Text = notice;
        _reparentState.IsVisible = notice.Length > 0;
    }

    private void ResetReparent(string? notice)
    {
        _siblingMovePending = false;
        if ((_pickedUp ?? _hierarchyDrag?.Source) is { } source) _worker?.CancelReparent(source);
        ++_reparentRequest;
        _reparentPending = false;
        _pickedUp = null;
        _hierarchyPress = null;
        _hierarchyDrag = null;
        _hierarchyDropPointer = null;
        ClearHierarchyDropFeedback();
        if (notice is not null) ShowReparentState(notice);
    }

    private bool SubmitReparent(ReparentSource source, HierarchyRow? target, bool drag)
    {
        if (_worker is not { } worker || !CanCaptureReparent(drag)) return false;
        long request = ++_reparentRequest;
        ulong selection = _selection.Generation;
        _reparentPending = worker.Reparent(source, target, drag, (verified, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || request != _reparentRequest ||
                source.Lifetime != worker.MeshDocumentLifetime) return;
            _reparentPending = false;
            ShowReparentState(notice);
            if (verified && drag && _selection.Generation == selection && _hierarchyRows.Any(row => row.Node == source.Node))
                SetSelection(source.Node, true);
            UpdateHierarchyActions();
        });
        if (!_reparentPending) worker.CancelReparent(source);
        ShowReparentState(_reparentPending ? "Moving subtree…" : "Reparent refused: the document, source or gesture changed.");
        UpdateHierarchyActions();
        return _reparentPending;
    }

    // Plan 0068 M3 (Spec 0068 R4): one typed editor per field -- a text box committed on Enter or loss of focus (one
    // transaction each), a combo box for an enum, a clear button for an optional field, a note for a read-only one --
    // and Add / Remove component. The panel is not rebuilt under a field being typed in: the snapshot waits.
    private Control BuildAssetsPanel()
    {
        var reload = new Button { Content = "Reload view" };
        reload.Click += (_, _) => LoadAssets();
        var types = _assetTypes;
        types.SelectionChanged += (_, _) =>
        {
            if (_revealAssetFilters) return;
            ++_projectIntent;
            _assetBrowser.Type = types.SelectedIndex <= 0 ? null : (AssetType)(types.SelectedIndex - 1);
            RenderAssets();
        };
        AutomationProperties.SetName(types, "Asset type");
        var search = _assetSearch;
        search.Classes.Add("editor-search");
        AutomationProperties.SetName(search, "Search name, path or GUID");
        search.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || _revealAssetFilters) return;
            ++_projectIntent;
            _assetBrowser.Search = search.Text ?? "";
            RenderAssets();
        };
        AutomationProperties.SetName(_assetSort, "Sort assets");
        AutomationProperties.SetName(_assetGroup, "Group assets");
        _assetSort.SelectionChanged += (_, _) => { _assetBrowser.Sort = (AssetBrowseSort)Math.Max(0, _assetSort.SelectedIndex); RenderAssets(); };
        _assetGroup.SelectionChanged += (_, _) => { _assetBrowser.Group = (AssetBrowseGroup)Math.Max(0, _assetGroup.SelectedIndex); RenderAssets(); };
        _assetClearFilters.Click += (_, _) =>
        {
            _assetSearch.Text = "";
            _assetTypes.SelectedIndex = 0;
            _assetBrowser.Directory = null;
            RenderAssets();
            _assetSearch.Focus();
        };
        _assetsState.TextWrapping = TextWrapping.Wrap;
        var heading = EditorVisuals.Bar(EditorVisuals.Stack(5,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Asset catalog"), reload),
            EditorVisuals.Disclosure("Catalog directories", _runtimeDirectoryTree),
            search, EditorVisuals.Actions(types, _assetSort, _assetGroup, _assetClearFilters),
            _assetsState));

        EditorVisuals.ConfigureAssetList(_assetsList, thumbnails: true);
        ObserveAssetThumbnails();
        AutomationProperties.SetName(_assetsList, "Asset results");
        _assetsList.AddHandler(PointerPressedEvent, OnAssetPointerPressed, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerMovedEvent, OnAssetPointerMoved, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerReleasedEvent, (_, _) => _assetPress = null, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerCaptureLostEvent, (_, _) => _assetPress = null, RoutingStrategies.Bubble, true);
        AddHandler(PointerPressedEvent, (_, _) => ++_assetDropInteraction, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => ++_assetDropInteraction, RoutingStrategies.Tunnel);
        _assetsList.SelectionChanged += (_, _) =>
        {
            if (_assetsSync || _assetsList.SelectedItem is AssetGroupHeader) return;
            if (_assetsList.SelectedItem is AssetSummary asset) ReadAsset(asset.Guid);
            else { ++_projectIntent; _assetBrowser.ClearSelection(); RenderAssets(); }
        };
        var copy = new Button { Content = "Copy GUID" };
        copy.Click += async (_, _) =>
        {
            if (_assetBrowser.SelectionVisible && _assetBrowser.Selected is AssetGuid guid && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(guid.ToString());
        };
        _previewMesh.Click += (_, _) => RequestPreview(withMaterial: false);
        _previewMaterial.ItemTemplate = new FuncDataTemplate<AssetSummary>((asset, _) =>
            asset is null ? new TextBlock() : EditorVisuals.AssetRow(asset));
        _previewMaterial.SelectionChanged += (_, _) => { if (!_assetsSync) SyncPreviewSelection(); };
        AutomationProperties.SetName(_previewMaterial, "Material for mesh preview");
        _previewPair.Click += (_, _) => RequestPreview(withMaterial: true);
        ToolTip.SetShowOnDisabled(_addMesh, true);
        _addMesh.Click += (_, _) => AddMeshToScene();
        _addGroup.Click += (_, _) => AddGroupToScene();
        _reviewStaticGroupButton.Click += (_, _) => StartStaticGroupReview();
        _updatePrefab.Click += async (_, _) => await UpdateSelectedPrefab();
        ToolTip.SetShowOnDisabled(_addGroup, true);
        copy.IsEnabled = false;
        _assetCopyGuid = copy;
        _renameTexture.Click += (_, _) => BeginTextureRename();
        _renamePublish.Click += (_, _) => PublishTextureRename();
        _renameCancel.Click += (_, _) => { _assetBrowser.CancelRename(); UpdateRebuildButtons(); _renameTexture.Focus(); };
        _renameLabel.TextChanged += (_, _) => UpdateRebuildButtons();
        _moveTexture.Click += (_, _) => BeginTextureMove();
        _movePublish.Click += (_, _) => PublishTextureMove();
        _moveCancel.Click += (_, _) => { _assetBrowser.CancelMove(); UpdateRebuildButtons(); _moveTexture.Focus(); };
        _moveDestination.TextChanged += (_, _) => UpdateRebuildButtons();
        AutomationProperties.SetName(_moveDestination, "Destination texture path");
        _moveEditor = EditorVisuals.Stack(4, _movePaths, _moveDestination, EditorVisuals.Actions(_movePublish, _moveCancel));
        _moveEditor.IsVisible = false;
        _removeRegistration.Click += (_, _) => BeginTextureRemoval();
        _confirmRemoval.Click += (_, _) => ConfirmTextureRemoval();
        _cancelRemoval.Click += (_, _) =>
        {
            _assetBrowser.CancelRemoval();
            UpdateRebuildButtons();
            _removeRegistration.Focus();
        };
        _removalPoll.Tick += (_, _) =>
        {
            if (_worker is { } worker && _assetBrowser.RemovalIntent is { } intent &&
                _removalReceipt is { State: TextureRemovalState.Checking } check)
                ReadTextureRemoval(worker, intent, check.ExpectedGeneration, check.Id);
        };
        AutomationProperties.SetName(_renameLabel, "Texture display name");
        _renameEditor = EditorVisuals.Stack(4, _renameLabel, _renamePath,
            EditorVisuals.Actions(_renamePublish, _renameCancel));
        _renameEditor.IsVisible = false;
        _viewReferences.Click += (_, _) => ViewReferences();
        _cancelReferences.Click += (_, _) =>
        {
            _assetBrowser.CancelPendingDependents();
            UpdateReferences();
            _viewReferences.Focus();
        };
        EditorVisuals.ConfigureReferenceResults(_referenceResults, LocateReference);
        AutomationProperties.SetName(_referenceResults, "Direct material references");
        AutomationProperties.SetName(_referenceStatus, "Reference check status");
        AutomationProperties.SetLiveSetting(_referenceStatus, AutomationLiveSetting.Polite);
        var selected = EditorVisuals.Group(EditorVisuals.Heading("Selected asset"),
            EditorVisuals.Stack(5, _assetTitle, EditorVisuals.Actions(_renameTexture, _moveTexture, _removeRegistration),
                _renameEditor, _moveEditor, _removalState, EditorVisuals.Actions(_confirmRemoval, _cancelRemoval),
                EditorVisuals.Actions(_viewReferences, _cancelReferences), _referenceScope, _referenceStatus,
                _referenceResults, _locatedSlots,
                _addMesh, _addGroup, _updatePrefab, _reviewStaticGroupButton, _addMeshState, _previewState,
                _previewImage, _previewMaterial, EditorVisuals.Actions(_previewMesh, _previewPair),
                EditorVisuals.Disclosure("Asset details", EditorVisuals.Stack(4, copy, _assetDetails))));

        _rebuildStart.Click += (_, _) => StartAssetRebuild();
        _rebuildRefresh.Click += (_, _) => ReadRebuildStatus();
        _rebuildPoll.Tick += (_, _) => ReadRebuildStatus();
        _importName.TextChanged += (_, _) => UpdateImportButtons();
        _importRegister.Click += (_, _) => StartImport(ImportMode.Register);
        _importResume.Click += (_, _) => StartImport(ImportMode.Resume);
        _importRefresh.Click += (_, _) => ReadImportStatus();
        _importPoll.Tick += (_, _) => ReadImportStatus();
        _textureName.TextChanged += (_, _) => UpdateTextureButtons();
        _textureRegister.Click += (_, _) => StartTexture(ImportMode.Register);
        _textureResume.Click += (_, _) => StartTexture(ImportMode.Resume);
        _textureRefresh.Click += (_, _) => QueryTexture();
        _texturePoll.Tick += (_, _) =>
        {
            foreach (var state in _textureImports)
                if (state.Running && !state.Unknown) QueryTexture(state);
        };
        _textureKind.SelectionChanged += (_, _) => { RenderTextureStatus(); QueryTexture(); };
        AutomationProperties.SetName(_textureKind, "Texture import kind");
        RenderTextureStatus();
        AutomationProperties.SetName(_textureName, "Texture inbox name");

        _newMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Create, _newMaterial);
        _copyMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Copy, _copyMaterial);
        _editMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Edit, _editMaterial);
        _materialRefresh.Click += (_, _) => QueryMaterial();
        _materialResume.Click += (_, _) => ResumeMaterial();
        _materialPoll.Tick += (_, _) => QueryMaterial();
        var material = EditorVisuals.Disclosure("Materials", EditorVisuals.Stack(5,
            EditorVisuals.Actions(_newMaterial, _copyMaterial, _editMaterial),
            EditorVisuals.Actions(_materialRefresh, _materialResume), _materialState), expanded: true);
        _projectGltfImport = EditorVisuals.Disclosure("Import", EditorVisuals.Stack(4,
            EditorVisuals.Secondary("Use inbox/<name>.gltf for a standalone input, or inbox/<name>/source.gltf for a bundle with its buffer and textures/ PNGs."),
            _importName,
            EditorVisuals.Actions(_importRegister, _importResume, _importRefresh)));
        _projectPngImport = EditorVisuals.Disclosure("Import Texture", EditorVisuals.Stack(4,
            EditorVisuals.Secondary("Place one PNG in inbox/<name>/source.png."),
            _textureKind, _textureFormat, _textureName,
            EditorVisuals.Actions(_textureRegister, _textureResume, _textureRefresh),
            _textureState));
        var body = EditorVisuals.Stack(7, _assetsList, _showProjectSource, _projectRuntimeNotice, selected, material,
            EditorVisuals.Disclosure("Rebuild / Reimport", EditorVisuals.Stack(5,
                EditorVisuals.Actions(_rebuildStart, _rebuildRefresh), _reimportInput)),
            _rebuildState,
            _projectGltfImport,
            _importState,
            _projectPngImport,
            EditorVisuals.Secondary("Catalog fixed at first query. Changed build or initial load failure: restart Runtime. Reload view does not reread disk."));
        body.Margin = new Thickness(8);
        var panel = new DockPanel();
        AddDocked(panel, heading, Dock.Top);
        panel.Children.Add(EditorVisuals.Scroll(body));
        panel.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 330 || e.NewSize.Height < 510;
            _assetsList.Height = compact ? 180 : 256;
            _previewImage.Height = compact ? 156 : 192;
        };
        return WrapProjectAssets(panel);
    }

    private void OnAssetPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _assetPress = null;
        if (_alignmentId is not null || _projectVisible || _assetDragSourceRunning || _assetDropPending || _assetDrag is not null ||
            !e.GetCurrentPoint(_assetsList).Properties.IsLeftButtonPressed ||
            e.ClickCount != 1 || HierarchyItem(e.Source) is not { DataContext: AssetSummary row }) return;
        _assetPress = (row.Guid, e, e.GetPosition(_assetsList));
    }

    private async void OnAssetPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_assetPress is not { } press) return;
        if (e.Pointer != press.Event.Pointer || !e.GetCurrentPoint(_assetsList).Properties.IsLeftButtonPressed)
        {
            _assetPress = null;
            return;
        }
        var move = e.GetPosition(_assetsList) - press.Position;
        if (Math.Max(Math.Abs(move.X), Math.Abs(move.Y)) < 5) return;
        _assetPress = null;
        if (_assetDragSourceRunning || _assetDropPending || _assetDrag is not null || _referenceSessionFailed || _worker is null ||
            !_assetBrowser.SelectionVisible || _assetsList.SelectedItem is not AssetSummary asset || asset.Guid != press.Guid) return;

        var drag = new AssetDragIntent(asset, _assetBrowser.Items, _meshDocumentLifetime);
        await RunAssetDragSource(drag, () =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(AssetDragFormat, Convert.FromHexString(drag.Token)));
            return DragDrop.DoDragDropAsync(press.Event, data, DragDropEffects.Copy);
        });
    }

    internal async Task RunAssetDragSource(AssetDragIntent drag, Func<Task> start)
    {
        // OLE pumps messages while dragging. The token can retire before the native source returns.
        if (_assetDragSourceRunning) return;
        _assetDragSourceRunning = true;
        UpdateThumbnailView();
        try
        {
            SettleInspectorBlur();
            _assetDrag = drag;
            bool compatibleRoot = AssetDropRefusal(drag, null) is null;
            if (_rootDropZone is not null) _rootDropZone.IsVisible = compatibleRoot;
            if (compatibleRoot && _viewport.Window is { } view &&
                ViewportProjection(view) is not null && _groupGrab is null)
            {
                _viewportPlacement = new MeshPlacementGesture(drag);
                try
                {
                    _viewportOleDrop = ViewportOleDropTarget.Create(view, drag,
                        _options.ViewportOleProbe ?? HandleViewportOleDrop, _log.Write);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or COMException or InvalidOperationException)
                {
                    _log.Write("viewport OLE setup: " + error);
                    _options.ViewportOleProbe?.Invoke("setup-failed", 0, 0, 0);
                    ShowPlacementStatus("Viewport drop unavailable. Use Add to Scene.");
                }
            }
            try { await start(); }
            catch (COMException error)
            {
                _log.Write("asset OLE drag: " + error);
                _editLine.Text = "Windows could not complete the asset drag. Check the result before retrying.";
                if (drag.Asset.Type == AssetType.Mesh && !_assetDropPending) _addMeshState.Text = _editLine.Text;
            }
        }
        finally
        {
            RetireViewportOleTarget();
            drag.Cancel(onlyUndropped: true);
            ClearAssetDropFeedback();
            if (_rootDropZone is not null) _rootDropZone.IsVisible = false;
            _assetDropFields.Clear();
            if (!_assetDropPending && ReferenceEquals(_assetDrag, drag)) _assetDrag = null;
            _assetDragSourceRunning = false;
            UpdateThumbnailView();
        }
    }

    private void RetireAssetDrop()
    {
        RetireGroupAsset();
        _pendingGroupAdd = null;
        RetireViewportOleTarget(expireRelease: true);
        _viewportPlacementRead = null;
        _viewportPlacement = null;
        _assetPress = null;
        _assetDrag?.Cancel();
        _assetDrag = null;
        _assetDropPending = false;
        _pendingSceneFieldEdits = 0;
        ++_assetDropRequest;
        ClearAssetDropFeedback();
        if (_rootDropZone is not null) _rootDropZone.IsVisible = false;
    }

    private void RetireViewportOleTarget(bool expireRelease = false)
    {
        if (expireRelease) _viewportPlacement?.InvalidateRelease();
        var target = _viewportOleDrop;
        _viewportOleDrop = null;
        target?.Dispose();
        ClearViewportPlacementHover();
        if (!_assetDropPending) _viewportPlacement = null;
    }

    private void ClearViewportPlacementHover(string? message = null)
    {
        _viewportPlacementTimer.Stop();
        _viewportPlacementHit = null;
        if (_viewportPlacement is { } gesture)
        {
            bool wasHovering = gesture.Hover is not null;
            gesture.Leave();
            if (wasHovering) _worker?.ClearMeshPlacement(gesture);
        }
        ShowPlacementStatus(message);
    }

    private void ShowPlacementStatus(string? message)
    {
        _viewportPlacementFeedback.Text = message;
        _viewportPlacementFeedback.IsVisible = message is not null;
        _viewportNavFeedback.IsVisible = message is null;
        ToolTip.SetTip(_viewportPlacementFeedback, message);
        UpdateViewportContextStrip();
    }

    private bool HandleViewportOleDrop(string operation, nint target, int x, int y)
    {
        if (operation is "leave" or "disarm")
        {
            ClearViewportPlacementHover();
            return false;
        }
        if (operation is not ("enter" or "over" or "drop") || _viewportPlacement is not { } gesture ||
            _worker is not { } worker || _viewport.Window is not { } view) return false;
        string? refusal = AssetDropRefusal(gesture.Drag, null);
        if (refusal is not null || _groupGrab is not null || !ViewportVisibilityReady ||
            ViewportProjection(view) is not { } camera)
        {
            ClearViewportPlacementHover(refusal ?? "Wait for the Viewport to settle.");
            return false;
        }
        var active = gesture.Hover;
        bool same = active is not null && active.X == x && active.Y == y && active.Width == view.Width &&
            active.Height == view.Height && active.CameraIntent == _viewportCameraIntent;
        var hit = _viewportPlacementHit;
        bool ready = same && hit is not null && ReferenceEquals(hit.Sample, active);
        if (operation == "drop")
        {
            if (!ready || !gesture.Queue(hit!.Sample))
            {
                _addMeshState.Text = "Drop refused: wait for a current surface marker.";
                ClearViewportPlacementHover();
                return false;
            }
            worker.ClearMeshPlacement(gesture);
            SettleAssetDrop(worker, gesture.Drag, null, hit);
            return true;
        }
        if (!same)
        {
            if (_viewportPlacementHit is not null)
            {
                gesture.Leave();
                worker.ClearMeshPlacement(gesture);
            }
            _viewportPlacementHit = null;
            var ray = CameraConvention.RayThroughNdc(camera, ((float)x / view.Width) * 2 - 1,
                ((float)y / view.Height) * 2 - 1);
            gesture.Move(new PlacementRay(x, y, view.Width, view.Height, _viewportCameraIntent,
                _sceneProjection ?? _camera.Pose(), ray) { VisibilityIntent = worker.VisibilityIntent });
            ShowPlacementStatus(EditorVisuals.AssetName(gesture.Drag.Asset) + " · Finding surface…");
            if (!_viewportPlacementTimer.IsEnabled) _viewportPlacementTimer.Start();
        }
        return ready;
    }

    private void PreviewViewportPlacement()
    {
        _viewportPlacementTimer.Stop();
        if (_viewportPlacement is not { } gesture || gesture.Hover is not { } sample ||
            _worker is not { } worker || _viewportPlacementRead is not null) return;
        _viewportPlacementRead = sample;
        worker.PreviewMeshPlacement(gesture, sample, (hit, reason) =>
        {
            if (ReferenceEquals(_viewportPlacementRead, sample)) _viewportPlacementRead = null;
            if (!ReferenceEquals(_viewportPlacement, gesture) || !ReferenceEquals(_worker, worker)) return;
            if (gesture.IsHover(sample))
            {
                _viewportPlacementHit = hit;
                if (hit is not null) ShowPlacementStatus(EditorVisuals.AssetName(gesture.Drag.Asset) + " · Release to place pivot");
                else if (reason is not null) ShowPlacementStatus(reason);
            }
            else
            {
                _viewportPlacementHit = null;
                worker.ClearMeshPlacement(gesture);
                if (gesture.Hover is not null) _viewportPlacementTimer.Start();
                else if (reason is not null && !_assetDropPending) ShowPlacementStatus(reason);
            }
        });
    }

    private void ClearAssetDropFeedback()
    {
        if (_assetDropHighlight is { } border)
            border.BorderBrush = ReferenceEquals(border, _rootDropZone) ? EditorVisuals.AccentLine : EditorVisuals.Line;
        _assetDropHighlight = null;
        _advertisedAssetDrop = null;
        _rootDropLabel.Text = "Drop mesh to add at scene root";
        _rootDropLabel.Foreground = EditorVisuals.Accent;
    }

    private string? AssetDropRefusal(AssetDragIntent drag, AssetDropField? field)
    {
        if (_worker is null || drag.Lifetime != _worker.MeshDocumentLifetime || _referenceSessionFailed ||
            !_assetBrowser.SelectionVisible || _assetBrowser.Selected != drag.Asset.Guid ||
            !ReferenceEquals(drag.Catalog, _assetBrowser.Items)) return "Asset or document is no longer current.";
        if (_pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 || CurrentSceneInput() is not null)
            return "Finish or cancel the field edit first.";
        if (_assetDropPending || _leaveInProgress || _referenceBusy || _materialWindow is not null ||
            HasActiveSingleGizmo || _hierarchyDrag is not null) return "Finish the current action first.";
        if (field is null)
        {
            if (!_canAddMeshToDocument) return "Open a hand-authored scene.";
            if (_addingMesh) return "Mesh addition is already in progress.";
            return drag.Asset.Type == AssetType.Mesh ? null : "Only meshes can be added at scene root.";
        }
        if (_selection.Nodes.Count != 1 || _selection.Generation != field.Selection ||
            field.Lifetime != drag.Lifetime || _inspectorShown?.AssetDropFields.Contains(field) != true)
            return "The displayed reference field changed.";
        return field.Accepts(drag.Asset.Type) ? null : "This field requires " + field.Field.TargetAssetType + ".";
    }

    private void ConfigureAssetDropTarget(Control surface, Border border, AssetDropField? field)
    {
        AutomationProperties.SetName(surface, field is null ? "Drop mesh to add at scene root" : "Drop asset on " + field.Field.Label);
        DragDrop.SetAllowDrop(surface, true);
        DragDrop.AddDragOverHandler(surface, (_, e) =>
        {
            if (_assetDrag is not { } drag || !drag.Matches(AssetDragToken(e))) return;
            ClearAssetDropFeedback();
            string? refusal = AssetDropRefusal(drag, field);
            if (field is not null && !_assetDropFields.TryAdd(field.Field.Address, field) &&
                _assetDropFields[field.Field.Address] != field)
                refusal = "The displayed reference field changed.";
            string description = refusal ?? EditorVisuals.AssetName(drag.Asset) + " → " +
                (field is null ? "Add mesh at scene root" : field.Field.Label);
            _assetDropHighlight = border;
            border.BorderBrush = refusal is null ? EditorVisuals.Focus : EditorVisuals.Error;
            // Keep feedback in the fixed root-zone strip so it cannot move the drop surface.
            string? compatibility = refusal is null ? field?.CompatibilityNotice : null;
            _rootDropLabel.Text = compatibility is null ? description : "Compatibility unverified · " + description;
            _rootDropLabel.Foreground = refusal is null ? EditorVisuals.Accent : EditorVisuals.Error;
            AutomationProperties.SetHelpText(surface, compatibility is null ? description : compatibility + " " + description);
            e.DragEffects = refusal is null ? DragDropEffects.Copy : DragDropEffects.None;
            if (refusal is null) _advertisedAssetDrop = (surface, field);
            e.Handled = true;
        });
        DragDrop.AddDragLeaveHandler(surface, (_, _) => { if (_assetDropHighlight == border) ClearAssetDropFeedback(); });
        DragDrop.AddDropHandler(surface, (_, e) =>
        {
            if (_assetDrag is not { } drag || !drag.Matches(AssetDragToken(e))) return;
            e.Handled = true;
            e.DragEffects = DragDropEffects.None;
            bool advertised = _advertisedAssetDrop is { } target && target.Surface == surface && target.Field == field;
            ClearAssetDropFeedback();
            if (!advertised || AssetDropRefusal(drag, field) is not null || _worker is not { } worker || !drag.Queue()) return;
            e.DragEffects = DragDropEffects.Copy;
            StartAssetDrop(worker, drag, field);
        });
    }

    private void StartAssetDrop(EditorWorker worker, AssetDragIntent drag, AssetDropField? field) =>
        SettleAssetDrop(worker, drag, field, null);

    private void SettleAssetDrop(EditorWorker worker, AssetDragIntent drag, AssetDropField? field, MeshPlacementHit? placement)
    {
        _assetDropPending = true;
        ulong request = ++_assetDropRequest, interaction = _assetDropInteraction, selection = _selection.Generation;
        var focused = FocusManager?.GetFocusedElement();
        bool root = field is null;
        if (root)
        {
            _addingMesh = true;
            _addMeshState.Text = "Adding mesh…";
            UpdateAddMeshButton();
        }
        worker.DropAsset(drag, field, (node, edited, notice, finished) =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed || request != _assetDropRequest ||
                drag.Lifetime != worker.MeshDocumentLifetime) return;
            bool currentInteraction = interaction == _assetDropInteraction && selection == _selection.Generation;
            if (root) _addMeshState.Text = notice;
            else if (currentInteraction) _editLine.Text = notice;
            if (!finished) return;
            _assetDropPending = false;
            if (ReferenceEquals(drag, _assetDrag)) _assetDrag = null;
            if (placement is not null) _viewportPlacement = null;
            if (root)
            {
                _addingMesh = false;
                UpdateAddMeshButton();
                if (node is EntityGuid created && currentInteraction &&
                    _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            }
            if (edited && field is not null && currentInteraction &&
                !_referenceBusy && _materialWindow is null && ReferenceEquals(focused, FocusManager?.GetFocusedElement()) &&
                _inspectorShown?.AssetDropFields.Any(current => current.Field.Address == field.Field.Address &&
                    ReferenceEquals(current.Identity.NodeIdentity, field.Identity.NodeIdentity) &&
                    ReferenceEquals(current.Identity.ComponentIdentity, field.Identity.ComponentIdentity)) == true)
                FocusReferenceLauncher(field.Field.Address);
        }, placement);
    }

    private void LoadAssets()
    {
        var worker = _worker; if (worker is null || _referenceSessionFailed) return;
        ++_projectIntent;
        ResetThumbnails();
        long request = _assetBrowser.BeginList(); RenderAssets();
        worker.LoadAssets(result =>
        {
            if (!ReferenceEquals(worker, _worker) || !_assetBrowser.CompleteList(request, result)) return;
            RenderAssets();
            UpdateProjectActions();
        });
    }
    private void ReadAsset(AssetGuid guid, LocatedAssetReference? located = null)
    {
        var worker = _worker; if (worker is null) return;
        if (_assetBrowser.State != "Ready" || _referenceSessionFailed ||
            !_assetBrowser.Visible.Any(asset => asset.Guid == guid)) return;
        if (_assetBrowser.Selected != guid) ++_projectIntent;
        long request = _assetBrowser.Select(guid, located);
        AssetDetailIntent? intent = _assetBrowser.DetailIntent;
        RenderAssets();
        worker.ReadAsset(guid, result =>
        {
            if (ReferenceEquals(worker, _worker) && _assetBrowser.CompleteDetail(request, guid, result)) RenderAssets();
        }, intent, _assetBrowser);
    }
    private void RenderAssets()
    {
        if (_assetDrag is { } drag && (_projectVisible || !_assetBrowser.SelectionVisible || _assetBrowser.Selected != drag.Asset.Guid ||
            !ReferenceEquals(drag.Catalog, _assetBrowser.Items)))
        {
            drag.Cancel();
            RetireViewportOleTarget(expireRelease: true);
            ClearAssetDropFeedback();
        }
        bool catalogFailed = _assetBrowser.State == nameof(AssetError.CatalogUnavailable);
        _assetsState.Text = catalogFailed
            ? "Catalog unavailable. Restart Runtime after repairing the catalog."
            : _assetBrowser.ViewState;
        _assetsState.Foreground = catalogFailed ? EditorVisuals.Error : EditorVisuals.Muted;
        var visible = _assetBrowser.Visible;
        _assetsList.IsEnabled = _assetBrowser.State == "Ready" && !_referenceSessionFailed;
        _assetsSync = true;
        try
        {
            if (!ReferenceEquals(_assetsList.ItemsSource, _assetBrowser.Rows)) RetireThumbnailDemand();
            EditorVisuals.BindAssetList(_assetsList, _assetBrowser.Rows,
                _assetBrowser.SelectionVisible ? _assetBrowser.Selected : null);
            if (_assetBrowser.State == "Ready" && !ReferenceEquals(_previewCatalog, _assetBrowser.Items))
            {
                ResetThumbnails();
                _previewCatalog = _assetBrowser.Items;
                var previous = (_previewMaterial.SelectedItem as AssetSummary)?.Guid;
                var materials = _previewCatalog.Where(a => a.Type == AssetType.Material).ToArray();
                _previewMaterial.ItemsSource = materials;
                _previewMaterial.SelectedItem = materials.FirstOrDefault(a => a.Guid == previous);
            }
        }
        finally { _assetsSync = false; }
        bool hidden = _assetBrowser.State == "Ready" && _assetBrowser.Selected is not null && !_assetBrowser.SelectionVisible;
        if (hidden) _assetsState.Text += " · Selected asset is hidden";
        if (_assetCopyGuid is not null) _assetCopyGuid.IsEnabled = _assetBrowser.SelectionVisible;
        _assetClearFilters.IsEnabled = !string.IsNullOrEmpty(_assetSearch.Text) || _assetBrowser.Type is not null ||
            _assetBrowser.Directory is not null;
        RenderRuntimeDirectories();
        UpdateProjectSourceAction();
        _assetTitle.Text = _assetsList.SelectedItem is AssetSummary asset
            ? asset.Type == AssetType.Material ? EditorVisuals.ReferenceMaterialName(asset) : EditorVisuals.AssetName(asset)
            : hidden ? "Selected asset is hidden" : "Select an asset";
        ToolTip.SetTip(_assetTitle, _assetTitle.Text);
        foreach (Action refresh in _refreshReferenceLabels) refresh();
        SyncPreviewSelection();
        UpdateAddMeshButton();
        UpdateRebuildButtons();
        UpdateImportButtons();
        ReadSelectedMaterial();
        _assetDetails.Children.Clear();
        if (_assetBrowser.NeedsDetail && _assetBrowser.Selected is AssetGuid pending)
        {
            ReadAsset(pending);
            return;
        }
        if (!_assetBrowser.SelectionVisible) return;
        if (_assetsList.SelectedItem is AssetSummary summary)
            _assetDetails.Children.Add(EditorVisuals.Details(AssetBrowseProjection.AssetKind(summary) + "\n" + summary.Source + "\n" + summary.Guid +
                (AssetBrowseProjection.EffectiveLogicalPath(summary) is string location ? "\nAssets path: " + location : "")));
        if (_assetBrowser.Details is not Atlantis.Gameplay.Assets.AssetDetails d)
        { _assetDetails.Children.Add(new TextBlock { Text = _assetBrowser.DetailState }); return; }
        _assetDetails.Children.Add(EditorVisuals.Details("artifact schema: " + d.ArtifactSchema + "\nsource schema: " + (d.SourceSchema?.ToString() ?? "none") + "\ntool: " + d.Tool));
        foreach (AssetGuid guid in d.Dependencies)
        {
            if (!_assetBrowser.Items.Any(asset => asset.Guid == guid))
            { _assetDetails.Children.Add(EditorVisuals.Details(guid.ToString())); continue; }
            var button = new Button { Content = guid.ToString() };
            button.Click += (_, _) => RevealAsset(guid);
            _assetDetails.Children.Add(button);
        }
    }

    private bool CanLocateTask(TaskIssue row) => _taskIssues.Connected && !_referenceSessionFailed &&
        _worker is { } worker && (row.DocumentLifetime is not long lifetime ||
            (worker.MeshDocumentLifetime == lifetime && _reparentDocumentOpen));

    private string? LocateTask(TaskIssue row)
    {
        if (!CanLocateTask(row)) return "The original target is no longer available.";
        if (row.DocumentLifetime is not null)
        {
            if (_retryApply.IsEnabled) _retryApply.Focus();
            else
            {
                _applySummary.Focusable = true;
                _applySummary.Focus();
            }
            return null;
        }
        if (row.Asset is not AssetGuid guid) return "The operation has no confirmed asset GUID.";
        if (_assetBrowser.State != "Ready") return "The current Assets catalog is unavailable.";
        if (!_assetBrowser.Items.Any(asset => asset.Guid == guid))
            return row.Published is not null && (!_taskIssues.ActivationKnown || row.Published != _taskIssues.ActiveGeneration)
                ? "This asset is absent from the active catalog. Check the generation and explicitly restart to activate it."
                : "The asset is no longer in the active catalog.";
        ShowProjectView(false);
        RevealAsset(guid);
        _assetTabs.SelectedIndex = 1;
        _assetsList.Focus();
        return null;
    }

    private void ObserveImportTask<T>(long attempt, object? requestedId, Outcome<T, ImportError> result,
        Func<T, GenerationId?> active, Func<T, AssetTaskReceipt?> receipt)
    {
        if (result.IsOk) _taskIssues.ObserveActivation(active(result.Value!));
        if (requestedId is not null)
            _taskIssues.Observe(attempt, requestedId, result.IsOk ? receipt(result.Value!) : null,
                result.IsOk ? null : result.Error.ToString());
    }

    private void RevealAsset(AssetGuid guid, LocatedAssetReference? located = null)
    {
        if (_referenceSessionFailed) return;
        if (located is null)
        {
            _assetBrowser.Search = "";
            _assetBrowser.Type = null;
        }
        if (!_assetBrowser.Reveal(guid)) return;
        _revealAssetFilters = true;
        try
        {
            _assetSearch.Text = _assetBrowser.Search;
            _assetTypes.SelectedIndex = _assetBrowser.Type is AssetType type ? (int)type + 1 : 0;
        }
        finally { _revealAssetFilters = false; }
        ReadAsset(guid, located);
        if (_assetsList.SelectedItem is AssetSummary asset) _assetsList.ScrollIntoView(asset);
    }

    private void ReadSelectedMaterial()
    {
        var target = _assetBrowser.State == "Ready" && _assetsList.SelectedItem is AssetSummary { Type: AssetType.Material } row
            ? row.Guid : (AssetGuid?)null;
        if (!_materialSupported || _materialReadTarget == target) { UpdateMaterialButtons(); return; }
        _materialReadTarget = target; _selectedMaterial = null;
        long epoch = ++_materialReadEpoch;
        UpdateMaterialButtons();
        if (target is not AssetGuid guid || _worker is not { } worker || _referenceSessionFailed) return;
        worker.ReadMaterial(guid, (result, legacy, packed, occlusion, combined) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || epoch != _materialReadEpoch ||
                _materialReadTarget != guid) return;
            _materialLegacy = legacy;
            _materialSupportsMetallicRoughness = packed;
            _materialSupportsOcclusion = occlusion;
            _materialSupportsCombinedMaps = combined;
            if (result.IsOk) _selectedMaterial = result.Value;
            else if (result.Error != MaterialError.Unsupported && !_materialSettlement.BlocksSave)
                ShowMaterialState("Selected material: " + result.Error);
            UpdateMaterialButtons();
        });
    }

    private void UpdateMaterialButtons()
    {
        bool connected = _worker is not null && !_referenceSessionFailed;
        bool open = connected && _materialWindow is null && _referenceWindow is null && _assetBrowser.State == "Ready";
        _newMaterial.IsEnabled = open && _materialCanWrite && !_materialSettlement.BlocksSave;
        _copyMaterial.IsEnabled = open && _materialCanWrite && !_materialSettlement.BlocksSave && _selectedMaterial is not null;
        _editMaterial.IsEnabled = _copyMaterial.IsEnabled && _selectedMaterial?.Editable == true;
        _materialRefresh.IsEnabled = connected && !_materialPolling && !_materialSettlement.AwaitingAdmission;
        _materialResume.IsVisible = _materialCanWrite && _materialSettlement.ResumableMaterial is not null;
        _materialResume.IsEnabled = _materialResume.IsVisible && !_materialSettlement.InFlight;
    }

    private void OpenMaterial(MaterialMode mode, Button origin)
    {
        if (!origin.IsEnabled || _materialWindow is not null) return;
        _assetDrag?.Cancel();
        var original = mode == MaterialMode.Create ? null : _selectedMaterial;
        if (mode != MaterialMode.Create && original is null) return;
        var name = _assetsList.SelectedItem is AssetSummary row ? EditorVisuals.AssetName(row) : "";
        ShowMaterialEditor(mode, origin, original, name, _materialLegacy, _materialSupportsMetallicRoughness != false,
            _materialSupportsOcclusion != false, _materialSupportsCombinedMaps != false);
    }

    private void ShowMaterialEditor(MaterialMode mode, Button origin, MaterialRead? original, string name,
        bool legacy, bool packed, bool occlusion, bool combined, LocatedMaterialBinding? binding = null)
    {
        if (_materialWindow is not null || !_materialCanWrite || _materialSettlement.BlocksSave) return;
        var dialog = new MaterialEditorWindow(--_materialSurface, new MaterialDraft(mode, original), name, _assetBrowser.Items,
            !legacy, packed, occlusion, combined, binding is null ? null : mode == MaterialMode.Edit
                ? "Publishing changes this shared material for every use after activation."
                : "Publishing creates a new material. This scene binding stays unchanged until you explicitly replace it.");
        if (binding is not null) dialog.SelectPreviewMesh(binding.Hit.Mesh);
        _materialWindow = dialog;
        dialog.DraftChanged += () => SyncPreviewSelection(invalidate: true);
        dialog.PreviewRequested += () =>
        {
            if (!_previewRequests.RequestDraft()) return;
            dialog.ShowPreview(null, "Rendering draft preview...");
            UpdatePreviewButton();
            StartNextPreview();
        };
        dialog.SaveRequested += request => SubmitMaterial(request, dialog.WithMaps, dialog.WithMetallicRoughness, dialog.WithOcclusion, dialog.WithCombinedMaps, binding);
        dialog.ResumeRequested += ResumeMaterial;
        dialog.Closed += (_, _) =>
        {
            if (_materialWindow != dialog) return;
            _materialWindow = null; SyncPreviewSelection(invalidate: true);
            UpdateMaterialButtons(); origin.Focus();
        };
        dialog.ShowSettlement("", false, false, false);
        SyncPreviewSelection(invalidate: true); UpdateMaterialButtons();
        _ = dialog.ShowDialog(this);
    }

    private void LoseTextureConnection()
    {
        foreach (var state in _textureImports)
        {
            if (state.Admission || state.Running) state.Unknown = true;
            state.Admission = state.Polling = state.Writable = false;
        }
        _texturePoll.Stop();
        RenderTextureStatus();
    }

    private void UpdateTextureButtons()
    {
        var state = SelectedTextureImport;
        var other = _textureImports.FirstOrDefault(entry => entry != state && entry.BlocksOtherWrites);
        bool connected = _worker is not null && !_referenceSessionFailed;
        bool ready = connected && state.Writable && !_textureRepair && other is null &&
            !state.Admission && !state.Polling && !state.Unknown && !state.Running &&
            state.Job?.State != RebuildState.Succeeded;
        _textureRegister.IsEnabled = ready && !state.Committed && Codec.ValidImportName(_textureName.Text);
        _textureResume.IsEnabled = ready && (state.Committed || Codec.ValidImportName(_textureName.Text));
        _textureRefresh.IsEnabled = connected && !state.Admission && !state.Polling;
    }

    private void StartTexture(ImportMode mode)
    {
        if (_worker is not { } worker || !(mode == ImportMode.Resume ? _textureResume : _textureRegister).IsEnabled)
            return;
        var state = SelectedTextureImport;
        string name = mode == ImportMode.Resume && state.Committed ? state.Job!.Name : _textureName.Text!;
        state.Target = (name, mode);
        long task = state.Task = _taskIssues.Begin(state.Kind + " " + mode, name);
        state.Admission = true;
        state.Error = null;
        RenderTextureStatus();
        worker.ImportTexture(name, mode, state.Mode, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || state.Target != (name, mode)) return;
            state.Admission = false;
            if (result.IsOk && result.Value is { } job && (job.Name, job.Mode) == (name, mode))
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the import." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (!result.IsOk)
            {
                _textureRepair |= result.Error == ImportError.WorkspaceNeedsRepair;
                state.Writable = result.Error is not (ImportError.Unsupported or ImportError.Unavailable);
                state.Error = result.Error;
            }
            else
            {
                state.Job = result.Value;
                _texturePoll.Start();
            }
            RenderTextureStatus();
        });
    }

    private void QueryTexture() => QueryTexture(SelectedTextureImport);

    private void QueryTexture(TextureImportView state)
    {
        if (_worker is not { } worker || _referenceSessionFailed || state.Polling || state.Admission) return;
        // Latest status can confirm active generation, but only an explicit ID can settle a known running job.
        var id = state.Running ? state.Job?.Id : null;
        long task = state.Task;
        var target = state.Target;
        state.Polling = true;
        UpdateTextureButtons();
        worker.QueryTexture(id, state.Mode, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            state.Polling = false;
            if (state.Admission) { UpdateTextureButtons(); return; }
            ObserveImportTask(task, id, result, status => status.ActiveGeneration, status =>
                status.Job is { } job && target == (job.Name, job.Mode) ? AssetTaskReceipt.From(job) : null);
            if (result.IsOk && result.Value.WorkspaceNeedsRepair && state.Task == task)
                _taskIssues.NeedsRepair(task);
            if (!result.IsOk)
            {
                if (id is not null) state.Unknown = true;
                state.Writable = false;
                state.Error = result.Error;
            }
            else
            {
                var status = result.Value;
                _textureRepair = status.WorkspaceNeedsRepair;
                state.Writable = true;
                state.Error = null;
                if (id is not null)
                {
                    if (status.Job is { } job && job.Id == id && state.Job is { } previous &&
                        (job.Name, job.Mode) == (previous.Name, previous.Mode))
                    {
                        state.Job = job;
                        state.Unknown = false;
                    }
                    else
                    {
                        state.Unknown = true;
                    }
                }
                if (!state.Unknown && state.Job?.Generation is { } generation && generation == status.ActiveGeneration)
                {
                    state.Job = null;
                    state.Target = null;
                }
            }
            if (!_textureImports.Any(entry => entry.Running && !entry.Unknown))
                _texturePoll.Stop();
            RenderTextureStatus();
        });
    }

    private void RenderTextureStatus()
    {
        var state = SelectedTextureImport;
        var other = _textureImports.FirstOrDefault(entry => entry != state && entry.BlocksOtherWrites);
        _textureFormat.Text = state.Mode switch
        {
            TextureImportKind.MetallicRoughness => "PNG \u00b7 linear RGBA8 \u00b7 G roughness, B metallic",
            TextureImportKind.Occlusion => "PNG · linear RGBA8 · R occlusion for indirect light",
            TextureImportKind.Normal => "PNG \u00b7 linear RGBA8 \u00b7 tangent space +Y",
            _ => "PNG · sRGB · Base texture or Emissive texture"
        };
        string text = state.Error is { } error ? $"{state.Kind} import: {error}. " : "";
        if (state.Unknown)
        {
            text += $"{state.Kind} {state.Target?.Mode} outcome unknown for {state.Target?.Name}. " +
                    "Inspect the registered texture and complete generations and verify settlement before retrying.";
            if (state.Job is { } known) text += $" Retained job: {known.Id}.";
        }
        else if (state.Admission)
        {
            text += $"Requesting {state.Kind} {state.Target?.Mode} for {state.Target?.Name}…";
        }
        else if (state.Job is { } job)
        {
            text += $"{state.Kind} {job.Name} · job {job.Id} · {job.State}.";
            if (job.Generation is { } generation)
                text += $" Texture {job.RootGuid}. Restart Runtime with --asset-generation {generation}.";
            if (job.Failure is { } failure)
                text += $" {failure.Stage}/{failure.Code}: {failure.Diagnostic} Registration: {failure.Registration}." +
                        (failure.RegisteredRootGuid is { } guid ? $" Texture {guid}. Resume after correction." : "");
        }
        if (other is not null) text += $" View {other.Kind} to check its pending import or recovery.";
        if (_textureRepair) text += " Workspace needs repair before any new write.";
        _textureState.Text = text;
        _textureState.Foreground = state.Error is not null || state.Unknown || _textureRepair || state.Job?.Failure is not null
            ? EditorVisuals.Error : EditorVisuals.Muted;
        UpdateTextureButtons();
    }

    private void SubmitMaterial(MaterialSave request, bool withMaps, bool withMetallicRoughness, bool withOcclusion,
        bool withCombinedMaps, LocatedMaterialBinding? binding = null)
    {
        if (_worker is not { } worker || _referenceSessionFailed || !_materialCanWrite ||
            (_materialSettlement.BlocksSave && request is not MaterialSave.Resume)) return;
        if (binding is not null && !CanUseLocatedMaterial(binding))
        { ShowMaterialState("The material binding changed. Close the dialog and locate it again."); return; }
        if (request is not MaterialSave.Resume)
        {
            _materialCopyOrigin = request.Target.Mode == MaterialMode.Copy ? binding : null;
            _publishedMaterialCopy = null;
        }
        _materialSettlement.Begin(request.Target);
        var target = request.Target;
        long task = _materialTask = _taskIssues.Begin(target.Mode + " material",
            target.Name ?? target.Material?.ToString() ?? "Material", target.Mode == MaterialMode.Copy ? null : target.Material);
        ShowMaterialState();
        worker.SaveMaterial(request, withMaps, withMetallicRoughness, withOcclusion, withCombinedMaps, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || _materialSettlement.Target != request.Target) return;
            if (result.IsOk && result.Value is { } job && job.Target == target)
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the material." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (!result.IsOk)
            {
                _materialSettlement.Refused();
                if (withMaps && result.Error == MaterialError.Unsupported)
                {
                    if (withCombinedMaps) _materialSupportsCombinedMaps = false;
                    else if (withOcclusion) _materialSupportsOcclusion = false;
                    else if (withMetallicRoughness) _materialSupportsMetallicRoughness = false;
                    else _materialLegacy = true;
                    _materialWindow?.OfferLegacyEditing();
                    ShowMaterialState(withCombinedMaps
                        ? "This Runtime does not support combined map editing. Choose occlusion editing explicitly or reconnect."
                        : withOcclusion
                        ? "This Runtime does not support occlusion editing. Choose metallic-roughness editing explicitly or reconnect."
                        : withMetallicRoughness
                        ? "This Runtime does not support the metallic-roughness slot. Choose normal and emissive editing explicitly or reconnect."
                        : "This Runtime supports basic material editing. Choose basic editing explicitly or reconnect.");
                    return;
                }
                if (result.Error is MaterialError.Unsupported or MaterialError.Unavailable) _materialCanWrite = false;
                ShowMaterialState("Material save refused: " + result.Error);
                return;
            }
            if (!_materialSettlement.Admit(result.Value)) return;
            _materialResumeWithMetallicRoughness = withMetallicRoughness;
            _materialResumeWithOcclusion = withOcclusion;
            _materialResumeWithCombinedMaps = withCombinedMaps;
            ShowMaterialState(); _materialPoll.Start();
        }, binding, () =>
        {
            if (!ReferenceEquals(_worker, worker) || _materialSettlement.Target != target) return;
            _materialSettlement.Refused();
            _taskIssues.Admit(task, null, "The material binding changed before publication.", TaskResult.Refused);
            ShowMaterialState("The material binding changed. Close the dialog and locate it again.");
        });
    }

    private void ResumeMaterial()
    {
        if (_materialResume.IsEnabled && _materialSettlement.ResumableMaterial is AssetGuid saved)
            SubmitMaterial(new MaterialSave.Resume(saved), !_materialLegacy,
                _materialResumeWithMetallicRoughness || _materialSupportsMetallicRoughness != false,
                _materialResumeWithOcclusion || _materialSupportsOcclusion != false,
                _materialResumeWithCombinedMaps || _materialSupportsCombinedMaps != false);
    }

    private void QueryMaterial()
    {
        if (_materialPolling || _materialSettlement.AwaitingAdmission || _referenceSessionFailed || _worker is not { } worker) return;
        _materialPolling = true;
        var id = _materialSettlement.Id;
        long task = _materialTask;
        var target = _materialSettlement.Target;
        UpdateMaterialButtons();
        worker.QueryMaterial(id, result =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            _materialPolling = false;
            if (id != _materialSettlement.Id) { UpdateMaterialButtons(); return; }
            if (result.IsOk) _taskIssues.ObserveActivation(result.Value.ActiveGeneration);
            if (id is MaterialJobId expected)
                _taskIssues.Observe(task, expected,
                    result.IsOk && result.Value.Job is { } job && job.Target == target ? AssetTaskReceipt.From(job) : null,
                    result.IsOk ? null : result.Error.ToString());
            if (result.IsOk && result.Value.WorkspaceNeedsRepair && task == _materialTask)
                _taskIssues.NeedsRepair(task);
            if (!result.IsOk)
            {
                _materialPoll.Stop();
                if (id is not null) _materialSettlement.LoseReceipt();
                _materialSupported = result.Error != MaterialError.Unsupported;
                _materialCanWrite = result.Error is not (MaterialError.Unavailable or MaterialError.Unsupported);
                ShowMaterialState(_materialSettlement.Unknown ? null : "Material status: " + result.Error);
                return;
            }
            var status = result.Value;
            _materialSupported = true;
            _materialCanWrite = !status.WorkspaceNeedsRepair;
            if (id is not null) _materialSettlement.Observe(status);
            if (_publishedMaterialCopy is null && _materialCopyOrigin is { } origin &&
                _materialSettlement.Job is { State: RebuildState.Succeeded, SavedMaterial: AssetGuid copy })
            {
                _publishedMaterialCopy = new(origin.Scene, origin.Hit.Entity, origin.Hit.Mesh, origin.Hit.Material, copy);
                _materialWindow?.ShowBindingReview(_publishedMaterialCopy.ToString());
            }
            if (_materialSettlement.Job?.Generation is GenerationId published && status.ActiveGeneration == published)
                _materialSettlement = new();
            if (_materialSettlement.InFlight) _materialPoll.Start(); else _materialPoll.Stop();
            if (id is null && _materialSettlement.Unknown && status.Job is { } latest)
            {
                ShowMaterialState($"Latest job {latest.Id} ({latest.State}) is only a hint. " +
                    "Verify the intended durable target and confirm settlement before retrying.");
                return;
            }
            ShowMaterialState(status.WorkspaceNeedsRepair && id is null ? "Material workspace needs repair." : null);
            ReadSelectedMaterial();
        });
    }

    private void ShowMaterialState(string? message = null)
    {
        var job = _materialSettlement.Job;
        bool error = _materialSettlement.Unknown || _materialSettlement.NeedsRepair || job?.Failure is not null || message is not null;
        string target = _materialSettlement.Target is { } subject ? subject.Name ?? subject.Material?.ToString() ?? "" : "";
        string text = message ?? (_materialSettlement.Unknown
            ? $"Material outcome unknown for {target}. " +
                (_materialSettlement.Id is MaterialJobId id ? $"Keep and query job {id}. " : "") +
                "Inspect durable source and generation and confirm settlement before retrying."
            : _materialSettlement.AwaitingAdmission ? $"Requesting material save for {target}..."
            : job is null ? "" : $"Material job {job.Id}: {job.State}.");
        if (message is null && !_materialSettlement.Unknown)
        {
            if (job?.Generation is GenerationId generation)
                text += $" Material {job.SavedMaterial}. Restart Runtime explicitly with --asset-generation {generation}.";
            if (job?.Failure is { } failure)
                text += $" {failure.Stage}/{failure.Code}: {failure.Diagnostic} Source: {failure.SourceState}." +
                    (failure.SavedMaterial is AssetGuid guid ? $" Material {guid}. Resume publication after correction." : "");
            if (job?.Failure?.SourceState == RegistrationState.NotCommitted &&
                _materialSettlement.ResumableMaterial is AssetGuid previous)
                text += $" The previous material {previous} is still committed. Resume publication after correction.";
            if (_materialSettlement.NeedsRepair) text += " Workspace needs repair before any further writes.";
        }
        _materialState.Text = text;
        _materialState.Foreground = error ? EditorVisuals.Error : EditorVisuals.Muted;
        UpdateMaterialButtons();
        _materialWindow?.ShowSettlement(text, _materialSettlement.BlocksSave || !_materialCanWrite,
            _materialResume.IsEnabled, error);
    }

    private void SyncPreviewSelection(bool invalidate = false)
    {
        var visibleMesh = !_projectVisible && _assetBrowser.State == "Ready" &&
            _assetsList.SelectedItem is AssetSummary { Type: AssetType.Mesh };
        _previewMaterial.IsVisible = _previewPair.IsVisible = visibleMesh;
        _previewMaterial.IsEnabled = visibleMesh && _referenceWindow is null && _previewSession is not null;
        AssetPreviewInputs? inputs = null;
        if (_previewSession is not null)
        {
            if (_materialWindow is { } materialWindow) inputs = materialWindow.Inputs;
            else if (_referenceWindow is { } chooser) inputs = chooser.PreviewInputs;
            else if (_assetTabs.SelectedIndex == 1 && visibleMesh && _assetsList.SelectedItem is AssetSummary mesh)
                inputs = new(mesh.Guid, (_previewMaterial.SelectedItem as AssetSummary)?.Guid);
        }
        if (_previewRequests.SetInputs(inputs, invalidate)) ClearPreview();
        UpdatePreviewButton();
        UpdateThumbnailView();
    }

    private void EndPreviewSession()
    {
        CancelMarquee();
        _previewSession = null;
        ResetThumbnails();
        _previewMaterial.SelectedItem = null;
        SyncPreviewSelection(invalidate: true);
    }

    private void ClearPreview()
    {
        static void Clear(Image image, TextBlock state)
        {
            var previous = image.Source as Bitmap;
            image.Source = null;
            image.IsVisible = false;
            previous?.Dispose();
            state.Text = "";
        }
        _materialWindow?.ClearPreview();
        Clear(_previewImage, _previewState);
        if (_referenceWindow is { } chooser) Clear(chooser.PreviewImage, chooser.PreviewState);
        _previewRetry = _previewUnavailable = false;
    }

    private void UpdatePreviewButton()
    {
        void Update(Button button, bool withMaterial, bool surfaceCurrent, string label)
        {
            bool currentMode = withMaterial == _previewWithMaterial;
            button.Content = currentMode && _previewRetry ? "Retry preview" : label;
            button.IsEnabled = surfaceCurrent && (!currentMode || !_previewUnavailable) &&
                _previewRequests.CanRequest(withMaterial);
        }
        Update(_previewMesh, false, _referenceWindow is null, "Preview geometry");
        Update(_previewPair, true, _referenceWindow is null, "Preview with material");
        if (_referenceWindow is { } chooser) Update(chooser.PreviewButton, true, true, "Preview with material");
        _materialWindow?.SetPreviewEnabled(_previewRequests.CanRequestDraft());
    }

    private void RequestPreview(bool withMaterial)
    {
        var chooser = _referenceWindow;
        var button = withMaterial ? chooser?.PreviewButton ?? _previewPair : _previewMesh;
        if (!button.IsEnabled || !_previewRequests.Request(withMaterial)) return;
        ClearPreview();
        _previewWithMaterial = withMaterial;
        var state = chooser?.PreviewState ?? _previewState;
        state.Text = withMaterial ? "Loading material preview…" : "Loading geometry preview…";
        UpdatePreviewButton();
        StartNextPreview();
    }

    private async void StartNextPreview()
    {
        if (_previewSession is not { } session) return;
        if (_previewRequests.TakeNext() is not { } intent)
        {
            ScheduleThumbnail();
            return;
        }
        // One worker owns each ordinary SDK connection from setup through disposal.
        // Window closure invalidates its intent without waiting on that worker.
        try
        {
            var result = await Task.Run(() => ReadPreview(session, intent));
            var chooser = _referenceWindow;
            if (!_previewRequests.CanSend(intent) || !ReferenceEquals(_previewSession, session) ||
                intent.Surface != (_materialWindow?.Surface ?? chooser?.Target.Request ?? 0)) return;
            if (_materialWindow is { } draftWindow)
            {
                draftWindow.ShowPreview(result.Png, result.Message);
                return;
            }
            var image = chooser?.PreviewImage ?? _previewImage;
            var state = chooser?.PreviewState ?? _previewState;
            if (result.Png is { } png)
            {
                try
                {
                    using var stream = new MemoryStream(png, writable: false);
                    image.Source = new Bitmap(stream);
                    image.IsVisible = true;
                    state.Text = intent.Material is AssetGuid material
                        ? $"Material preview · fixed lighting\nMesh: {intent.Guid}\nMaterial: {material}"
                        : "Geometry preview · unlit vertex colors";
                }
                catch (Exception error)
                {
                    ClearPreview();
                    state.Text = "Could not decode the preview. " + error.Message;
                    _previewRetry = true;
                }
            }
            else
            {
                state.Text = result.Message;
                _previewRetry = result.Retry;
                _previewUnavailable = !result.Retry;
            }
        }
        finally
        {
            _previewRequests.Settle(intent);
            UpdatePreviewButton();
            StartNextPreview();
        }
    }

    private (byte[]? Png, string? Message, bool Retry) ReadPreview(SessionInfo session, AssetPreviewIntent intent)
    {
        try
        {
            if (!_previewRequests.CanSend(intent)) return default;
            using var preview = RemoteSession.Connect(session);
            if (!_previewRequests.CanSend(intent)) return default;
            if (intent.Draft is MaterialRecipe recipe)
            {
                var draft = intent.WithCombinedMaps ? preview.Assets.PreviewMaterialDraftWithCombinedMaps(intent.Guid, recipe) :
                    intent.WithOcclusion ? preview.Assets.PreviewMaterialDraftWithOcclusion(intent.Guid, recipe) :
                    intent.WithMetallicRoughness ? preview.Assets.PreviewMaterialDraftWithMetallicRoughness(intent.Guid, recipe) :
                    intent.WithMaps ? preview.Assets.PreviewMaterialDraftWithMaps(intent.Guid, recipe)
                    : preview.Assets.PreviewMaterialDraft(intent.Guid, recipe);
                return draft.IsOk ? (draft.Value.PngBytes, null, false) :
                    (null, "Draft preview failed: " + draft.Error + ". Check the mesh and base texture or retry.", true);
            }
            if (intent.Material is AssetGuid material)
            {
                var pair = preview.Assets.PreviewMeshMaterial(intent.Guid, material);
                if (pair.IsOk) return (pair.Value.PngBytes, null, false);
                return pair.Error switch
                {
                    MeshMaterialPreviewError.Unsupported => (null, "Material preview requires an updated Runtime.", false),
                    MeshMaterialPreviewError.Unavailable => (null, "Runtime has no usable material preview context.", false),
                    MeshMaterialPreviewError.CatalogUnavailable => (null, "Catalog unavailable. Restart Runtime after repairing the build.", false),
                    MeshMaterialPreviewError.Busy => (null, "Runtime is busy with another preview. Retry when ready.", true),
                    MeshMaterialPreviewError.UnsupportedMaterial => (null, "UnsupportedMaterial. Choose an opaque base PBR material with one sRGB RGBA8 texture.", false),
                    MeshMaterialPreviewError.DependencyUnavailable => (null, "DependencyUnavailable. Repair the material's cooked base texture and retry.", true),
                    MeshMaterialPreviewError.TooLarge => (null, "TooLarge. Choose a smaller mesh or material texture.", false),
                    MeshMaterialPreviewError.UnknownMesh or MeshMaterialPreviewError.NotMesh => (null, "Select a mesh from this Runtime's catalog.", false),
                    MeshMaterialPreviewError.UnknownMaterial or MeshMaterialPreviewError.NotMaterial => (null, "Select a material from this Runtime's catalog.", false),
                    MeshMaterialPreviewError.InvalidMesh or MeshMaterialPreviewError.InvalidMaterial =>
                        (null, $"{pair.Error}. Repair the cooked asset and retry.", true),
                    MeshMaterialPreviewError.IncompatiblePair => (null, "IncompatiblePair. Choose a mesh that can be framed with its cooked UVs and normals.", false),
                    _ => (null, "Material preview failed: " + pair.Error + ". See the Runtime log and retry.", true),
                };
            }
            var result = preview.Assets.PreviewMesh(intent.Guid);
            if (result.IsOk) return (result.Value.PngBytes, null, false);
            return result.Error switch
            {
                PreviewError.Unsupported => (null, "Geometry preview requires an updated Runtime.", false),
                PreviewError.Unavailable => (null, "Runtime has no usable geometry preview context.", false),
                PreviewError.CatalogUnavailable => (null, "Catalog unavailable. Restart Runtime after repairing the build.", false),
                PreviewError.Busy => (null, "Runtime is busy with another preview. Retry when ready.", true),
                PreviewError.TooLarge => (null, "This mesh exceeds the geometry preview size limit.", false),
                _ => (null, "Geometry preview failed: " + result.Error + ". See the Runtime log for details.", true),
            };
        }
        catch (RemoteException error)
        {
            return (null, "Geometry preview connection failed: " + error.Message, true);
        }
    }

    private Control BuildSavedScenePanel()
    {
        var header = EditorVisuals.Bar(EditorVisuals.Stack(2,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Saved scene units"), _savedRefresh),
            EditorVisuals.Secondary("Visual Studio 18 2026 · x64 · Debug")));
        var checkout = EditorVisuals.Disclosure("Checkout details",
            EditorVisuals.Details(_options.SavedSceneCheckout ?? ""));
        _savedHint.Foreground = EditorVisuals.Muted;
        _savedBuildResult.MaxHeight = 170;
        _savedOpen.Content = "Open in New Window";
        SetupOpenHere();
        var operations = EditorVisuals.Group(EditorVisuals.Heading("Build and open"),
            EditorVisuals.Stack(6, _activeWorkspaceScene, _savedActiveTarget, EditorVisuals.Secondary("Committed managed import root (optional)"),
                _savedManaged, _savedBuildSummary, _savedOpenResult, EditorVisuals.Actions(_savedBuild, _savedOpenHere, _savedOpen),
            EditorVisuals.Disclosure("Build details", _savedBuildResult), _savedCleanup));
        _savedRecent.ItemTemplate = new FuncDataTemplate<SavedRecentRow>((row, _) =>
        {
            // Recycling the last row clears its content before removing the container.
            if (row is null) return new TextBlock();
            return row.Issue is { } issue
                ? EditorVisuals.Stack(2, new TextBlock { Text = row.Entry.Identity.Name },
                    new TextBlock { Text = issue, TextWrapping = TextWrapping.Wrap, Foreground = EditorVisuals.Warning })
                : new TextBlock { Text = row.Entry.Identity.Name };
        });
        var recent = EditorVisuals.Group(EditorVisuals.Heading("Recent"),
            EditorVisuals.Stack(4, _savedRecent, _savedRecentStatus, _savedRecentFeedback, _savedRecentRemove));
        _savedRecentStatus.Foreground = EditorVisuals.Muted;
        _savedRecentFeedback.Foreground = EditorVisuals.Warning;
        var body = EditorVisuals.Stack(6, checkout, _savedHint, recent, _savedDiscovery, _savedList, operations);
        body.Margin = new Thickness(8);
        var panel = new DockPanel();
        AddDocked(panel, header, Dock.Top);
        panel.Children.Add(EditorVisuals.Scroll(body));
        panel.SizeChanged += (_, e) => _savedList.Height = e.NewSize.Height < 510 ? 100 : 126;

        AutomationProperties.SetName(_savedList, "Local saved scenes");
        AutomationProperties.SetName(_savedRecent, "Recent saved scenes");
        AutomationProperties.SetName(_savedManaged, "Committed managed import root");
        _savedRefresh.Click += (_, _) => RefreshSavedScenes();
        _savedList.SelectionChanged += async (_, _) =>
        {
            if (_savedSyncSelection || _savedAttempts.Busy) return;
            _savedAttempts.SelectOrdinary();
            SetSavedSceneSelection(() => _savedRecent.SelectedItem = null);
            _savedRecentFeedback.Text = "";
            await CheckSavedSelection();
        };
        _savedRecent.SelectionChanged += async (_, _) => await SelectSavedRecent();
        _savedRecentRemove.Click += async (_, _) => await RemoveSavedRecent();
        _savedManaged.TextChanged += async (_, _) =>
        {
            if (_savedAttempts.Busy) return;
            CancelPendingSavedRecent();
            await CheckSavedSelection();
        };
        _savedBuild.Click += async (_, _) => await BuildSelectedSavedScene();
        _savedOpen.Click += async (_, _) => await OpenSelectedSavedScene();
        _savedCleanup.Click += async (_, _) => await ShowSavedBuildCleanup();
        return panel;
    }

    private async Task ShowSavedBuildCleanup()
    {
        if (_savedWorkspace is not { } workspace || !_savedCleanup.IsEnabled || _shuttingDown) return;
        var dialog = new Window
        {
            Title = "Clean Up Builds", Width = 620, Height = 420, MinWidth = 400, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var rows = new ListBox { SelectionMode = SelectionMode.Single };
        AutomationProperties.SetName(rows, "Builds eligible for cleanup");
        rows.ItemTemplate = new FuncDataTemplate<SavedSceneBuildCleanup.Candidate>((item, _) => item is null
            ? new TextBlock()
            : EditorVisuals.Stack(3, EditorVisuals.Details(item.Path),
                EditorVisuals.Secondary($"Build size {item.Size:N0} bytes · {item.Reason}")));
        var refresh = new Button { Content = "Refresh List" };
        var review = new Button { Content = "Review Deletion…", IsEnabled = false };
        var remove = new Button { Content = "Delete Build", IsVisible = false };
        var cancel = new Button { Content = "Cancel Deletion", IsVisible = false };
        var restore = new Button { Content = "Restore Build Folder", IsVisible = false };
        var close = new Button { Content = "Close" };
        var confirmation = EditorVisuals.Details("");
        confirmation.IsVisible = false;
        var status = EditorVisuals.Secondary("");
        var outcome = EditorVisuals.Details("");
        var explanation = EditorVisuals.Secondary("Protected or unverifiable directories are omitted. Build size is the sum of file lengths.");
        dialog.Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 8,
            Children =
            {
                EditorVisuals.Stack(4, EditorVisuals.Heading("Builds eligible for cleanup"), explanation, status),
                rows,
                EditorVisuals.Stack(6, confirmation, outcome, EditorVisuals.Actions(refresh, review, remove, cancel, restore, close)),
            },
        };
        var layout = (Grid)dialog.Content;
        Grid.SetRow(rows, 1);
        Grid.SetRow(layout.Children[2], 2);

        SavedSceneBuildCleanup.Candidate? confirmed = null;
        Func<SavedSceneBuildCleanup.Removal>? restorePending = null;
        bool closed = false, loading = false, deleting = false;
        void UpdateControls()
        {
            bool browsing = !loading && !deleting && confirmed is null;
            rows.IsEnabled = refresh.IsEnabled = browsing;
            review.IsEnabled = browsing && rows.SelectedItem is SavedSceneBuildCleanup.Candidate;
            review.IsVisible = confirmed is null;
            confirmation.IsVisible = remove.IsVisible = cancel.IsVisible = confirmed is not null;
            remove.IsEnabled = cancel.IsEnabled = close.IsEnabled = !deleting;
            restore.IsVisible = restorePending is not null;
            restore.IsEnabled = browsing && restorePending is not null;
        }

        async Task RefreshCandidates()
        {
            loading = true;
            status.Text = "Checking build folders…";
            rows.ItemsSource = Array.Empty<SavedSceneBuildCleanup.Candidate>();
            UpdateControls();
            var listing = await Task.Run(workspace.CleanupCandidates);
            if (closed) return;
            loading = false;
            restorePending = listing.Restore;
            rows.ItemsSource = listing.Candidates;
            status.Text = listing.Issue ?? (listing.Candidates.Count == 0 ? "No build folders can be safely cleaned up." : "Select a build folder.");
            UpdateControls();
        }

        rows.SelectionChanged += (_, _) => UpdateControls();
        refresh.Click += async (_, _) => { if (refresh.IsEnabled) await RefreshCandidates(); };
        review.Click += (_, _) =>
        {
            if (!review.IsEnabled || rows.SelectedItem is not SavedSceneBuildCleanup.Candidate candidate) return;
            confirmed = candidate;
            outcome.Text = "";
            confirmation.Text = $"Permanently delete the build outputs and logs?\n{candidate.Path}\nBuild size {candidate.Size:N0} bytes";
            UpdateControls();
            cancel.Focus();
        };
        cancel.Click += (_, _) => { if (!deleting) { confirmed = null; UpdateControls(); review.Focus(); } };
        remove.Click += async (_, _) =>
        {
            if (deleting || confirmed is not { } candidate) return;
            deleting = true;
            outcome.Text = "Checking the confirmed folder and removing it if still eligible…";
            UpdateControls();
            var result = await Task.Run(() => workspace.RemoveBuild(candidate));
            deleting = false;
            confirmed = null;
            outcome.Text = result.Detail;
            outcome.Foreground = result.Removed ? EditorVisuals.Muted : EditorVisuals.Warning;
            if (!closed) await RefreshCandidates();
        };
        restore.Click += async (_, _) =>
        {
            if (!restore.IsEnabled || restorePending is not { } recover) return;
            deleting = true;
            outcome.Text = "Checking whether the original build folder can be restored…";
            UpdateControls();
            var result = await Task.Run(recover);
            deleting = false;
            outcome.Text = result.Detail;
            outcome.Foreground = EditorVisuals.Muted;
            if (!closed) await RefreshCandidates();
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) => args.Cancel = deleting;
        dialog.Closed += (_, _) => closed = true;
        dialog.Opened += async (_, _) => await RefreshCandidates();
        _savedCleanup.IsEnabled = false;
        try { await dialog.ShowDialog(this); }
        finally { if (!_shuttingDown) UpdateSavedSceneButtons(); }
    }

    private void ShowSavedSceneReceipt(SavedSceneReceipt? receipt)
    {
        if (_savedWorkspace is null || receipt is null) return;
        _savedHint.Text = $"Receipt for {receipt.Name}: {receipt.Source} ({receipt.Scene}). " +
            "Refresh and select the local unit explicitly. A matching name does not verify the checkout.";
    }

    private SavedSceneInput? SelectedSavedInput()
    {
        string? name = _savedAttempts.RecentTarget?.Name ?? _savedList.SelectedItem as string;
        if (name is null) return null;
        string? text = string.IsNullOrWhiteSpace(_savedManaged.Text) ? null : _savedManaged.Text.Trim();
        if (text is not null && Path.IsPathFullyQualified(text))
        {
            try { text = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { }
        }
        return new(name, text);
    }

    private void UpdateSavedSceneButtons()
    {
        bool idle = !_savedAttempts.Busy;
        SavedSceneInput? input = SelectedSavedInput();
        bool targetReady = _savedAttempts.RecentTarget is null || _savedRecentVerified;
        _savedActiveTarget.Text = input is null ? "" : "Selected scene: " + input.Name;
        _savedActiveTarget.IsVisible = input is not null;
        _savedList.IsEnabled = _savedManaged.IsEnabled = _savedRefresh.IsEnabled = idle;
        _savedCleanup.IsEnabled = idle;
        _savedRecent.IsEnabled = idle;
        _savedRecentRemove.IsEnabled = idle && !_savedRecentRemoving && _savedRecent.SelectedItem is SavedRecentRow;
        _savedBuild.IsEnabled = targetReady && _savedAttempts.CanBuild(input);
        _savedOpen.IsEnabled = targetReady && _savedAttempts.CanOpen(input);
        _savedOpenHere.IsEnabled = CanOpenSelectedHere();
    }

    private sealed record SavedRecentRow(SavedSceneRecentEntry Entry, string? Issue)
    {
        public override string ToString() => Issue is null ? Entry.Identity.Name : Entry.Identity.Name + " · Unavailable";
    }

    private void SetSavedSceneSelection(Action change)
    {
        _savedSyncSelection = true;
        try { change(); }
        finally { _savedSyncSelection = false; }
    }

    private void CancelPendingSavedRecent()
    {
        if (!_savedAttempts.RecentSelectionPending) return;
        _savedAttempts.CancelRecentSelection();
        SetSavedSceneSelection(() => _savedRecent.SelectedItem = null);
        _savedRecentFeedback.Text = "";
    }

    private async Task RefreshSavedRecent()
    {
        if (_savedWorkspace is not { } workspace || _shuttingDown) return;
        long read = ++_savedRecentRead;
        var activeBeforeRead = _savedAttempts.RecentTarget;
        long checkBeforeRead = _savedAttempts.CheckVersion;
        SavedRecentRow[] rows;
        string? failure = null;
        try
        {
            rows = await Task.Run(() => workspace.ReadRecent()
                .Select(entry => new SavedRecentRow(entry, workspace.CheckRecent(entry.Identity))).ToArray());
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            rows = [];
            failure = "Recent history is unavailable. " + e.Message;
        }
        if (read != _savedRecentRead || _shuttingDown) return;
        var previous = (_savedRecent.SelectedItem as SavedRecentRow)?.Entry.Identity;
        // A repaired shortcut needs a fresh explicit selection unless it is already active.
        var selected = rows.FirstOrDefault(row => row.Entry.Identity == previous &&
            (row.Issue is not null || row.Entry.Identity == _savedAttempts.RecentTarget));
        SetSavedSceneSelection(() =>
        {
            _savedRecent.ItemsSource = rows;
            _savedRecent.SelectedItem = selected;
        });
        _savedRecent.IsVisible = rows.Length != 0;
        _savedRecentStatus.Text = failure ?? (rows.Length == 0 ? "No scenes opened yet." : "");
        if (!_savedAttempts.Busy && _savedAttempts.RecentTarget is { } active &&
            rows.FirstOrDefault(row => row.Entry.Identity == active)?.Issue is { } issue)
        {
            if (active == activeBeforeRead && _savedAttempts.CheckVersion == checkBeforeRead)
            {
                _savedCheck?.Cancel();
                _savedRecentVerified = false;
                InvalidateSavedResult(issue);
                _savedBuildSummary.Text = "Recent scene unavailable";
                _savedBuildSummary.Foreground = EditorVisuals.Warning;
                _savedBuildResult.Text = issue;
            }
            else
                _ = CheckSavedSelection();
        }
        UpdateSavedSceneButtons();
    }

    private async Task SelectSavedRecent()
    {
        if (_savedSyncSelection || _savedAttempts.Busy || _shuttingDown || _savedWorkspace is not { } workspace) return;
        if (_savedRecent.SelectedItem is not SavedRecentRow row)
        {
            _savedAttempts.CancelRecentSelection();
            UpdateSavedSceneButtons();
            return;
        }
        long check = _savedAttempts.BeginRecentSelection();
        _savedRecentFeedback.Text = "Checking " + row.Entry.Identity.Name + "…";
        UpdateSavedSceneButtons();
        string? issue = await Task.Run(() => workspace.CheckRecent(row.Entry.Identity));
        if (_shuttingDown || !_savedAttempts.FinishRecentSelection(check, issue is null ? row.Entry.Identity : null)) return;
        if (issue is not null)
        {
            _savedRecentFeedback.Text = issue;
            _ = RefreshSavedRecent();
            if (_savedAttempts.RecentTarget == row.Entry.Identity) await CheckSavedSelection();
            else UpdateSavedSceneButtons();
            return;
        }
        SetSavedSceneSelection(() => _savedList.SelectedItem = null);
        _savedRecentFeedback.Text = "";
        await CheckSavedSelection();
    }

    private async Task RemoveSavedRecent()
    {
        if (_savedWorkspace is not { } workspace || _savedAttempts.Busy || _shuttingDown || _savedRecentRemoving ||
            _savedRecent.SelectedItem is not SavedRecentRow row) return;
        _savedAttempts.CancelRecentSelection();
        _savedRecentRemoving = true;
        UpdateSavedSceneButtons();
        try
        {
            bool removed = await Task.Run(() => workspace.RemoveRecent(row.Entry));
            if (_shuttingDown) return;
            if (_savedRecent.SelectedItem is SavedRecentRow selected && selected.Entry == row.Entry)
                _savedRecentFeedback.Text = removed ? "Removed from Recent." : "The entry changed. Select it again to remove it.";
            await RefreshSavedRecent();
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        { if (!_shuttingDown) _savedRecentFeedback.Text = "Could not remove the recent entry. " + e.Message; }
        finally { _savedRecentRemoving = false; if (!_shuttingDown) UpdateSavedSceneButtons(); }
    }

    private void ShowUnavailableRecent(string? issue)
    {
        _savedRecentVerified = issue is null;
        if (issue is null) return;
        _savedRecentFeedback.Text = issue;
        _ = RefreshSavedRecent();
    }

    private void InvalidateSavedResult(string why)
    {
        _savedAttempts.Invalidate();
        _savedOpenResult.Text = "Stale. " + why;
        _savedOpenResult.Foreground = EditorVisuals.Warning;
    }

    private async Task CheckSavedSelection()
    {
        if (_savedWorkspace is not { } workspace || _savedAttempts.Busy || _shuttingDown) return;
        _savedCheck?.Cancel();
        long check = _savedAttempts.BeginCheck();
        _hereEligibility = null;
        var recent = _savedAttempts.RecentTarget;
        _savedRecentVerified = false;
        UpdateSavedSceneButtons();
        if (SelectedSavedInput() is not { } input)
        {
            _savedOpenResult.Text = "Select a saved scene to check the previous build.";
            _savedOpenResult.Foreground = EditorVisuals.Muted;
            return;
        }

        _savedOpenResult.Text = "Checking the previous build for " + input.Name + "…";
        _savedOpenResult.Foreground = EditorVisuals.Muted;
        var fresh = _savedFresh is { Recorded: false } current && current.Input == input ? current : null;
        using var cancel = new System.Threading.CancellationTokenSource();
        _savedCheck = cancel;
        SavedSceneEligibility eligibility;
        SavedSceneEligibility? here = null;
        string? issue = null;
        try
        {
            eligibility = await Task.Run(() =>
            {
                if (recent is not null && (issue = workspace.CheckRecent(recent)) is not null) return new SavedSceneEligibility(null, issue);
                here = workspace.CheckHere(input, cancel.Token);
                var checkedBuild = here.Build is { } ready && workspace.IsCurrentRecorded(ready) ? here :
                    fresh is null ? workspace.CheckStored(input, cancel.Token) : workspace.CheckFresh(fresh);
                if (recent is not null && (checkedBuild.Build ?? here.Build) is { } build &&
                    (issue = workspace.CheckRecent(recent, build.Files.Catalog)) is not null) return new SavedSceneEligibility(null, issue);
                return checkedBuild;
            });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        finally { if (ReferenceEquals(_savedCheck, cancel)) _savedCheck = null; }
        if (_shuttingDown || input != SelectedSavedInput() || !_savedAttempts.FinishCheck(check, eligibility.Build)) return;

        _savedRecentVerified = recent is not null && issue is null;
        _hereEligibility = issue is null ? here : null;
        _savedOpenResult.Text = _hereEligibility?.Identity is { } target && ActiveWorkspaceScene(target)
            ? "This scene is already open here." : issue ?? here?.Detail ?? eligibility.Detail;
        if (here?.Build is null && eligibility.Build is not null)
            _savedOpenResult.Text += "\nIndependent Open is available.";
        _savedOpenResult.Foreground = (here?.Build ?? eligibility.Build) is null ? EditorVisuals.Warning : EditorVisuals.Success;
        if ((here?.Build ?? eligibility.Build) is { Recorded: true } recorded)
        {
            ShowSavedBuild(input, new("Succeeded", "Previous build verified", recorded.Directory,
                Path.Combine(recorded.Directory, "build.log"), recorded));
        }
        else if (fresh is null)
        {
            _savedBuildSummary.Text = issue is null ? "Build required" : "Recent scene unavailable";
            _savedBuildSummary.Foreground = EditorVisuals.Muted;
            _savedBuildResult.Text = here?.Detail ?? eligibility.Detail;
        }
        UpdateSavedSceneButtons();
    }

    private void RefreshSavedScenes()
    {
        if (_savedWorkspace is null || _savedAttempts.Busy) return;
        CancelPendingSavedRecent();
        string? selected = _savedList.SelectedItem as string;
        string[] names;
        try
        {
            bool missing;
            (names, missing) = _savedWorkspace.Discover();
            _savedDiscovery.Text = missing ? "The checkout has no assets/scenes/saved directory." :
                names.Length == 0 ? "No complete saved scene units." : "Select a local saved scene.";
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            names = [];
            _savedDiscovery.Text = "Cannot read saved scenes: " + e.Message;
        }
        SetSavedSceneSelection(() =>
        {
            _savedList.ItemsSource = names;
            _savedList.SelectedItem = names.Contains(selected, StringComparer.Ordinal) ? selected : null;
        });
        if (_savedFresh is { } fresh && !names.Contains(fresh.Input.Name, StringComparer.Ordinal)) _savedFresh = null;
        if (_savedAttempts.Result is { } result && !names.Contains(result.Input.Name, StringComparer.Ordinal))
            InvalidateSavedResult("The built unit is no longer listed. Build again after restoring it.");
        _ = CheckSavedSelection();
        _ = RefreshSavedRecent();
    }

    private void ShowSavedBuild(SavedSceneInput input, SavedSceneBuildReport report)
    {
        _savedBuildSummary.Text = $"{report.Phase}: {report.Detail}";
        _savedBuildSummary.Foreground = report.Result is not null ? EditorVisuals.Success :
            report.Phase == "Failed" ? EditorVisuals.Error : EditorVisuals.Muted;
        _savedBuildResult.Text = $"{report.Phase}: {report.Detail}\nScene: {input.Name}\n" +
            $"Visual Studio 18 2026 · x64 · Debug\nManaged root: {input.ManagedRoot ?? "(none)"}\n" +
            $"Build directory: {report.Directory}\nLog: {(report.Log.Length == 0 ? "(unavailable)" : report.Log)}" +
            (report.Result is { } built ? "\nCatalog: " + built.Catalog : "");
    }

    private async Task BuildSelectedSavedScene()
    {
        if (_savedWorkspace is not { } workspace || SelectedSavedInput() is not { } input ||
            (_savedAttempts.RecentTarget is not null && !_savedRecentVerified) ||
            !_savedAttempts.BeginBuild(input)) return;
        var recent = _savedAttempts.RecentTarget;
        _savedCheck?.Cancel();
        _savedFresh = null;
        _savedOpenResult.Text = "";
        _savedBuildResult.Text = _savedBuildSummary.Text = "Preparing a fresh build for " + input.Name;
        _savedBuildSummary.Foreground = EditorVisuals.Muted;
        UpdateSavedSceneButtons();
        var progress = new Progress<SavedSceneBuildReport>(report =>
        {
            if (_savedAttempts.Building) ShowSavedBuild(input, report);
        });
        var result = await Task.Run(() => workspace.BuildAsync(input, ((IProgress<SavedSceneBuildReport>)progress).Report, recent));
        if (recent is not null && result.Result is null)
            ShowUnavailableRecent(await Task.Run(() => workspace.CheckRecent(recent)));
        _savedAttempts.FinishBuild(result.Result);
        _savedFresh = result.Result;
        ShowSavedBuild(input, result);
        UpdateSavedSceneButtons();
        if (result.Result is not null) await CheckSavedSelection();
    }

    private async Task OpenSelectedSavedScene()
    {
        if (_savedWorkspace is not { } workspace || SelectedSavedInput() is not { } input ||
            (_savedAttempts.RecentTarget is not null && !_savedRecentVerified) ||
            _savedAttempts.BeginOpen(input) is not { } result) return;
        var recent = _savedAttempts.RecentTarget;
        _savedOpenResult.Text = "Starting a separate Editor for " + input.Name;
        _savedOpenResult.Foreground = EditorVisuals.Muted;
        UpdateSavedSceneButtons();
        Process? child = null;
        try
        {
            var opened = await Task.Run(() => workspace.Open(result, _options.SavedSceneAppHost!, _options.RuntimePath, recent,
                allowPrefabRegistration: _options.AllowPrefabRegistration, projectAssets: _options.ProjectAssets,
                renderPath: _options.RenderPath, enableRenderDoc: _renderDocEnabled));
            child = opened.Child;
            if (opened.Refusal is { } refusal)
            {
                _savedFresh = null;
                InvalidateSavedResult(refusal);
                if (recent is not null) ShowUnavailableRecent(await Task.Run(() => workspace.CheckRecent(recent)));
            }
            else
            {
                _savedOpenResult.Text = $"Editor started for {input.Name}. Check its window for Runtime and document readiness.";
                _savedRecentFeedback.Text = opened.HistoryWarning ?? "";
                if (opened.HistoryWarning is null) _ = RefreshSavedRecent();
            }
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            _savedOpenResult.Text = "Editor start failed. Retry Open if the build is still current. " + e.Message;
            _savedOpenResult.Foreground = EditorVisuals.Error;
        }
        finally
        {
            _savedAttempts.FinishOpen(input.Name, child is not null);
            UpdateSavedSceneButtons();
        }
        if (child is not null)
        {
            using (child)
                await child.WaitForExitAsync();
            if (ReferenceEquals(_savedAttempts.Result, result))
            {
                var checkedState = await Task.Run(() => (
                    Current: (result.Recorded ? workspace.CheckStored(input) : workspace.CheckFresh(result)).Build == result,
                    Issue: recent is null ? null : workspace.CheckRecent(recent)));
                if ((!checkedState.Current || checkedState.Issue is not null) && ReferenceEquals(_savedAttempts.Result, result))
                {
                    _savedFresh = null;
                    InvalidateSavedResult("The child closed and the saved unit or build inputs changed. Build again.");
                    if (recent is not null) ShowUnavailableRecent(checkedState.Issue);
                }
            }
            _savedAttempts.ChildExited(input.Name);
            UpdateSavedSceneButtons();
        }
    }

    private string NewSceneHint() => _options.AllowSceneSaveAs
        ? "New Scene saves a camera-only scene and leaves the current scene open."
        : "New Scene requires an Editor launch with --allow-scene-save-as.";

    private void UpdateNewSceneButton() => _newScene.IsEnabled = _options.AllowSceneSaveAs &&
        _worker is not null && _newSceneSessionReady && !_referenceSessionFailed && _newScenePendingName is null &&
        Codec.ValidSaveAsName(_newSceneName.Text);

    private void CreateScene()
    {
        if (!_newScene.IsEnabled || _worker is not { } worker || _newSceneName.Text is not { } name ||
            !Codec.ValidSaveAsName(name)) return;
        long request = ++_newSceneRequest;
        _newScenePendingName = name;
        _newSceneState.Text = $"Creating {name}…";
        UpdateNewSceneButton();
        worker.CreateScene(name, (text, receipt) =>
        {
            if (!ReferenceEquals(_worker, worker) || request != _newSceneRequest) return;
            _newScenePendingName = null;
            _newSceneState.Text = text;
            ShowSavedSceneReceipt(receipt);
            UpdateNewSceneButton();
        });
    }

    private void UpdateSaveAsButton() => _saveAs.IsEnabled = _worker is not null && _canAddMeshToDocument &&
        !_referenceSessionFailed && !_saveAsPending && Codec.ValidSaveAsName(_saveAsName.Text);

    private void SaveSceneCopy()
    {
        if (!_saveAs.IsEnabled || _worker is not { } worker || _saveAsName.Text is not { } name || !Codec.ValidSaveAsName(name)) return;
        long request = ++_saveAsRequest, lifetime = _meshDocumentLifetime;
        _saveAsPending = true;
        _saveAsState.Text = "Saving copy…";
        UpdateSaveAsButton();
        worker.SaveAs(name, lifetime, (text, receipt) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _saveAsRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _saveAsPending = false;
            _saveAsState.Text = text;
            ShowSavedSceneReceipt(receipt);
            UpdateSaveAsButton();
        });
    }

    private AssetSummary? SelectedMesh() => _assetBrowser.State == "Ready" &&
        _assetsList.SelectedItem is AssetSummary { Type: AssetType.Mesh } asset ? asset : null;

    private void UpdateAddMeshButton()
    {
        UpdateWorkspaceReset();
        bool meshSelected = SelectedMesh() is not null;
        _addMesh.IsEnabled = meshSelected && _worker is not null && _canAddMeshToDocument &&
            !_referenceSessionFailed && !_addingMesh && !HasActiveSingleGizmo;
        ToolTip.SetTip(_addMesh, meshSelected && !_canAddMeshToDocument
            ? "Open a hand-authored scene to add a mesh." : null);
        RefreshGroupAsset();
    }

    private void RetireGroupAsset()
    {
        _pendingGroupRead?.Cancel();
        _pendingGroupRead = null;
        _pendingGroupAdd?.Cancel();
        _staticGroupAvailable = false;
        _addGroup.IsVisible = false;
        _pendingPrefabUpdate?.Cancel();
        _updatePrefab.IsVisible = false;
    }

    private string? GroupEditRefusal() =>
        _pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 || CurrentSceneInput() is not null || _batchDraft is not null ||
        _draftProtection.Stale is not null ? "Finish or cancel the field edit first." :
        _assetDropPending || _assetDrag is not null || _leaveInProgress || _referenceBusy || _materialWindow is not null ||
        HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null || _addingMesh
            ? "Finish the current action first." : null;

    private void RefreshGroupAsset()
    {
        if (_worker is not { } worker || _referenceSessionFailed || _assetTabs.SelectedIndex != 1 ||
            !_assetBrowser.SelectionVisible || _assetsList.SelectedItem is not AssetSummary { Type: AssetType.Scene } asset ||
            !_canAddMeshToDocument || !worker.DuplicateBatchAvailable)
        {
            RetireGroupAsset();
            return;
        }
        long lifetime = _meshDocumentLifetime;
        if (!_prefabSyncSupported || PrefabRegistrationRefusal() is not null) _pendingPrefabUpdate?.Cancel();
        if (_pendingGroupAdd is { } pending && pending.Lifetime != lifetime) _pendingGroupAdd = null;
        if (_pendingGroupRead is not { } read || read.Scene != asset.Guid || read.Lifetime != lifetime)
        {
            RetireGroupAsset();
            var request = new StaticGroupIntent(asset.Guid, lifetime, asset.IsPrefab);
            _pendingGroupRead = request;
            worker.ReadStaticGroup(request, result =>
            {
                if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupRead, request)) return;
                _staticGroupAvailable = result.IsOk;
                if (!result.IsOk && result.Error is StaticGroupError.InvalidGroup or StaticGroupError.CatalogUnavailable)
                    _addMeshState.Text = "Group unavailable: " + result.Error + ".";
                RefreshGroupAsset();
            });
        }
        string? refusal = GroupEditRefusal();
        if (refusal is not null) _pendingGroupAdd?.Cancel();
        _addGroup.IsVisible = _staticGroupAvailable;
        _addGroup.Content = asset.IsPrefab ? "Instantiate Prefab" : "Add Group to Scene";
        _addGroup.IsEnabled = _staticGroupAvailable && _pendingGroupAdd is null && refusal is null;
        ToolTip.SetTip(_addGroup, refusal);
        _updatePrefab.IsVisible = asset.IsPrefab && _staticGroupAvailable;
        string? updateRefusal = _prefabSyncSupported ? PrefabRegistrationRefusal() : "This Runtime does not support Prefab source updates.";
        _updatePrefab.IsEnabled = _updatePrefab.IsVisible && updateRefusal is null && _pendingPrefabUpdate is null;
        ToolTip.SetTip(_updatePrefab, updateRefusal);
    }

    private async Task<bool> ConfirmPrefabAction(string title, string message, string action)
    {
        var dialog = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var confirm = new Button { Content = action };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.Content = new Border { Padding = new Thickness(16), Child = EditorVisuals.Stack(12,
            EditorVisuals.Heading(title), EditorVisuals.Details(message), EditorVisuals.Actions(cancel, confirm)) };
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task UpdateSelectedPrefab()
    {
        if (!_updatePrefab.IsEnabled || _worker is not { } worker || _pendingGroupRead is not { IsPrefab: true } read ||
            _assetsList.SelectedItem is not AssetSummary asset || SelectedReparentRow() is not { } donor ||
            _documentState.State is not { } document) return;
        const string prefix = "prefabs/prefab_", suffix = "/source.scene.txt";
        int start = asset.Source.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0 || !asset.Source.EndsWith(suffix, StringComparison.Ordinal)) return;
        string name = asset.Source[(start + prefix.Length)..^suffix.Length];
        if (!Codec.ValidSaveAsName(name)) return;
        ulong selection = _selection.Generation;
        if (!await ConfirmPrefabAction("Update Prefab",
                $"Replace the source of {name} with {donor.Label}? Explicitly Build and Open to activate the update.",
                "Update Prefab") || !ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupRead, read) ||
            _documentState.State?.Token != document.Token || _selection.Generation != selection ||
            PrefabRegistrationRefusal() is not null) return;
        var intent = new StaticGroupIntent(read.Scene, read.Lifetime, true);
        _pendingPrefabUpdate = intent;
        _addMeshState.Text = "Updating Prefab…";
        worker.UpdatePrefab(intent, name, donor, document.Token, selection, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingPrefabUpdate, intent)) return;
            _pendingPrefabUpdate = null;
            _addMeshState.Text = notice;
            RefreshGroupAsset();
        });
        RefreshGroupAsset();
    }

    private async Task SynchronizeSelectedPrefab(EntityGuid root, AssetGuid source)
    {
        if (!_prefabSyncSupported || GroupEditRefusal() is not null || _hierarchyFilter.Active ||
            _pendingPrefabSync is not null || _selection.Nodes.Count != 1 || _worker is not { } worker ||
            SelectedReparentRow() is not { } row || row.Node != root || _documentState.State is not { } document) return;
        ulong selection = _selection.Generation;
        long lifetime = _meshDocumentLifetime;
        if (!await ConfirmPrefabAction("Synchronize Prefab Instance",
                $"Synchronize {row.Label} with the definition in this Runtime? Local edits to managed content block synchronization. An older instance can record a baseline only in a matching build.",
                "Synchronize") || !ReferenceEquals(_worker, worker) || _selection.Generation != selection ||
            _documentState.State?.Token != document.Token || lifetime != _meshDocumentLifetime ||
            GroupEditRefusal() is not null) return;
        var intent = new StaticGroupIntent(source, lifetime, true);
        _pendingPrefabSync = intent;
        ShowDuplicateState("Synchronizing Prefab instance…");
        worker.SynchronizePrefab(row, intent, document.Token, selection, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingPrefabSync, intent)) return;
            _pendingPrefabSync = null;
            ShowDuplicateState(notice);
        });
    }

    private void AddGroupToScene()
    {
        RefreshGroupAsset();
        if (!_addGroup.IsEnabled || _worker is not { } worker || _pendingGroupRead is not { } read) return;
        var intent = new StaticGroupIntent(read.Scene, read.Lifetime, read.IsPrefab);
        ulong selection = _selection.Generation;
        _pendingGroupAdd = intent;
        _addMeshState.Text = intent.IsPrefab ? "Instantiating Prefab…" : "Adding group…";
        if (!worker.AddStaticGroup(intent, selection, (root, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupAdd, intent)) return;
            _pendingGroupAdd = null;
            _addMeshState.Text = notice;
            if (intent.Current && selection == _selection.Generation && root is EntityGuid created &&
                _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            RefreshGroupAsset();
        }))
        {
            _pendingGroupAdd = null;
            _addMeshState.Text = "Add refused: the document or selection changed. Refresh and retry.";
        }
        RefreshGroupAsset();
    }

    private void AddMeshToScene()
    {
        if (!_addMesh.IsEnabled || _worker is not { } worker || SelectedMesh() is not { } mesh) return;
        long request = ++_meshRequest;
        long lifetime = _meshDocumentLifetime;
        _addingMesh = true;
        _addMeshState.Text = "Adding mesh…";
        UpdateAddMeshButton();
        worker.AddMesh(mesh.Guid, lifetime, (node, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _meshRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _addingMesh = false;
            _addMeshState.Text = notice;
            if (node is EntityGuid created && _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            UpdateAddMeshButton();
        });
    }

    private AssetSummary? SelectedManagedStaticGroup() => _assetTabs.SelectedIndex == 1 &&
        _assetBrowser.State == "Ready" && _assetBrowser.SelectionVisible &&
        _assetsList.SelectedItem is AssetSummary { Type: AssetType.Scene } asset && !asset.IsPrefab &&
        asset.Source.StartsWith("content:managed_", StringComparison.Ordinal) &&
        asset.Source.EndsWith("/source.gltf#scene", StringComparison.Ordinal) ? asset : null;

    private void UpdateStaticGroupReviewButton(bool available)
    {
        var selected = SelectedManagedStaticGroup();
        if (_staticGroupReviewIntent is { } intent &&
            (_worker is null || _referenceSessionFailed || selected?.Guid != intent.Scene ||
             !ReferenceEquals(_staticGroupReviewCatalog, _assetBrowser.Items)))
        {
            intent.Cancel();
            _staticGroupReviewWindow?.InvalidateReview();
        }
        _reviewStaticGroupButton.IsVisible = selected is not null;
        _reviewStaticGroupButton.IsEnabled = selected is not null && available && !_rebuildRunning && !_renameUnknown &&
            _staticGroupReviewWindow is null;
    }

    private void StartStaticGroupReview()
    {
        if (!_reviewStaticGroupButton.IsEnabled || _worker is not { } worker ||
            SelectedManagedStaticGroup() is not { } selected) return;
        var intent = new StaticGroupIntent(selected.Guid, _meshDocumentLifetime);
        _staticGroupReviewIntent = intent;
        _staticGroupReviewCatalog = _assetBrowser.Items;
        var dialog = new StaticGroupReimportWindow(EditorVisuals.AssetName(selected), intent,
            (mode, target, done) => worker.ReviewStaticGroup(mode, target, intent, done),
            review => ConfirmStaticGroupReview(worker, review, intent, selected));
        _staticGroupReviewWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            _staticGroupReviewWindow = null;
            if (!_rebuildPending) _staticGroupReviewIntent = null;
            UpdateRebuildButtons();
        };
        UpdateRebuildButtons();
        _ = dialog.ShowDialog(this);
    }

    private bool ConfirmStaticGroupReview(EditorWorker worker, StaticGroupReview review, StaticGroupIntent intent, AssetSummary asset)
    {
        if (!ReferenceEquals(worker, _worker) || !intent.Current || review.Scene != asset.Guid ||
            _rebuildPending || _rebuildRunning || _renameUnknown ||
            (_activeAssetGeneration is { } active && active != review.Generation)) return false;
        _rebuildPending = true;
        _rebuildJob = null;
        _renameRequestContext = $"review {review.Id} for {asset.Guid}";
        _assetWriteLabel = "Static model reimport";
        _rebuildState.Text = "Confirming model update…";
        long task = _rebuildTask = _taskIssues.Begin("Reimport static model", EditorVisuals.AssetName(asset), asset.Guid);
        UpdateRebuildButtons();
        worker.ConfirmStaticGroupReimport(review, intent, (result, diagnostic, refusal) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, asset.Guid, result, diagnostic, refusal);
            _rebuildPending = false;
            _staticGroupReviewIntent = null;
            if (result is { IsOk: true, Value: { } job } && job.Asset == asset.Guid) ShowRebuild(job);
            else
            {
                _renameUnknown = refusal == TaskResult.Unknown || result is { IsOk: true };
                _rebuildState.Text = diagnostic ?? (result is { IsOk: true }
                    ? $"Outcome unknown for review {review.Id}. Check settlement before retrying."
                    : "Model reimport refused: " + result?.Error + ". Start a fresh review.");
            }
            UpdateRebuildButtons();
        });
        return true;
    }

    private void UpdateRebuildButtons()
    {
        UpdateWorkspaceReset();
        bool available = _worker is not null && !_referenceSessionFailed && !_rebuildPending;
        UpdateStaticGroupReviewButton(available);
        _rebuildStart.IsEnabled = available && !_rebuildRunning && !_renameUnknown && _assetBrowser.State == "Ready" &&
                                  _assetsList.SelectedItem is AssetSummary;
        _rebuildRefresh.IsEnabled = available && (!_renameUnknown || _rebuildJob is not null);
        string? name = _assetBrowser.SelectionVisible
            ? AssetBrowser.RegisteredColorName(_assetsList.SelectedItem as AssetSummary) : null;
        _rebuildStart.Content = name is null ? "Rebuild selected" : "Reimport PNG";
        _reimportInput.IsVisible = name is not null;
        _reimportInput.Text = name is null ? "" : "Update inbox/" + name +
            "/source.png in the configured project. Use the active named generation.";
        UpdateReferences();
        bool editing = _assetBrowser.RenameIntent is not null && _renameDraftGeneration is not null;
        bool checkingRemoval = _assetBrowser.RemovalIntent is not null && !_referenceSessionFailed;
        if (!checkingRemoval)
        {
            _removalPoll.Stop();
            _removalReceipt = null;
            _removalQueryPending = false;
            _removalState.Text = "";
        }
        _removalState.IsVisible = checkingRemoval;
        bool moving = _assetBrowser.MoveIntent is not null;
        if (_moveEditor is not null) _moveEditor.IsVisible = moving && !_referenceSessionFailed;
        _moveTexture.IsVisible = name is not null && !editing && !checkingRemoval && !moving;
        _moveTexture.IsEnabled = available && !_rebuildRunning && !_renameUnknown && _moveTexture.IsVisible;
        _movePublish.IsEnabled = moving && _moveDraftGeneration is not null && available && !_rebuildRunning && !_renameUnknown &&
            _moveDestination.Text is string destination && Codec.ValidTextureLogicalPath(destination);
        _moveCancel.IsEnabled = moving && !_rebuildPending;
        _removeRegistration.IsVisible = name is not null && !editing && !checkingRemoval && !moving;
        _removeRegistration.IsEnabled = available && !_rebuildRunning && !_renameUnknown;
        _confirmRemoval.IsVisible = checkingRemoval && _removalReceipt?.State == TextureRemovalState.Ready;
        _confirmRemoval.IsEnabled = _confirmRemoval.IsVisible && available && !_rebuildRunning && !_renameUnknown;
        _cancelRemoval.IsVisible = checkingRemoval;
        _renameTexture.IsVisible = name is not null && !editing && !moving;
        _renameTexture.IsEnabled = available && !_rebuildRunning && !_renameUnknown && name is not null && !checkingRemoval && !moving;
        if (_renameEditor is not null) _renameEditor.IsVisible = editing && !_referenceSessionFailed;
        _renamePublish.IsEnabled = editing && available && !_rebuildRunning && !_renameUnknown && Codec.ValidImportName(_renameLabel.Text);
        _renameCancel.IsEnabled = editing;
    }

    private void BeginTextureRemoval()
    {
        if (!_removeRegistration.IsEnabled || _worker is not { } worker ||
            _assetBrowser.BeginRemoval() is not { } intent) return;
        _removalState.Text = "Checking project references…";
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || !intent.Intent.Current || _referenceSessionFailed) return;
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _removalState.Text = "Removal requires a compatible Runtime and an active named generation.";
                return;
            }
            _activeAssetGeneration = generation;
            ReadTextureRemoval(worker, intent, generation, null);
        });
    }

    private void ReadTextureRemoval(EditorWorker worker, TextureRemovalIntent intent, GenerationId generation,
        TextureRemovalCheckId? id)
    {
        if (_removalQueryPending) return;
        _removalQueryPending = true;
        worker.CheckTextureRemoval(intent, generation, id, (result, diagnostic) =>
        {
            if (!ReferenceEquals(worker, _worker) || !intent.Intent.Current || _referenceSessionFailed) return;
            _removalQueryPending = false;
            if (result is not { IsOk: true } accepted || accepted.Value is not { } check ||
                check.Asset != intent.Asset.Guid || check.ExpectedGeneration != generation ||
                generation != _activeAssetGeneration || id is { } expected && check.Id != expected)
            {
                _removalReceipt = null;
                _removalPoll.Stop();
                _removalState.Text = diagnostic ?? "Cannot verify removal eligibility. Check again. " + result?.Error;
                UpdateRebuildButtons();
                return;
            }
            _removalReceipt = check;
            if (check.State == TextureRemovalState.Checking) _removalPoll.Start(); else _removalPoll.Stop();
            string png = "inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
            _removalState.Text = check.State switch
            {
                TextureRemovalState.Checking => "Checking project references…",
                TextureRemovalState.Ready => $"Remove {EditorVisuals.AssetName(intent.Asset)} from the registry? The original {png} is kept.",
                TextureRemovalState.Referenced => "Removal refused. Referenced by:\n" +
                    string.Join("\n", check.Blockers.Select(blocker =>
                        blocker.Source + (blocker.Slot is { } slot ? $" ({slot})" : ""))) +
                    (check.Truncated ? "\nAdditional references omitted." : "") +
                    (check.Incomplete ? "\nThe check was incomplete." : ""),
                _ => "Removal refused. " + check.State + ". " + check.Diagnostic,
            };
            UpdateRebuildButtons();
        });
    }

    private void ConfirmTextureRemoval()
    {
        if (!_confirmRemoval.IsEnabled || _worker is not { } worker || _assetBrowser.RemovalIntent is not { } intent ||
            _removalReceipt is not { State: TextureRemovalState.Ready } check || check.Asset != intent.Asset.Guid ||
            check.ExpectedGeneration != _activeAssetGeneration) return;
        _rebuildPending = true;
        _rebuildJob = null;
        _assetWriteLabel = "Remove registration";
        _renameRequestContext = $"{check.Asset} in generation {check.ExpectedGeneration}";
        _rebuildState.Text = "Requesting removal…";
        long task = _rebuildTask = _taskIssues.Begin("Remove registration", EditorVisuals.AssetName(intent.Asset), check.Asset);
        UpdateRebuildButtons();
        worker.RemoveTexture(intent, check, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, check.Asset, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelRemoval();
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? "Removal refused. Check again. " + result?.Error;
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void BeginTextureRename()
    {
        if (!_renameTexture.IsEnabled || _worker is not { } worker || _assetBrowser.BeginRename() is not { } intent) return;
        _renameDraftGeneration = null;
        _rebuildPending = true;
        // Discovery and status come from the same worker connection.
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (!intent.Intent.Current) { UpdateRebuildButtons(); return; }
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _assetBrowser.CancelRename();
                _rebuildState.Text = status.IsOk ? "Rename requires an active named generation." :
                    "Rename requires a compatible managed Runtime: " + status.Error;
            }
            else if (status.Value.Job?.State == RebuildState.Running)
            {
                _assetBrowser.CancelRename();
                _rebuildState.Text = "A managed asset job is running. Check its status before renaming.";
            }
            else
            {
                _activeAssetGeneration = _renameDraftGeneration = generation;
                _renamePath.Text = "Original input: inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
                _renameLabel.Text = EditorVisuals.AssetName(intent.Asset);
            }
            UpdateRebuildButtons();
            if (_renameEditor?.IsVisible == true) { _renameLabel.Focus(); _renameLabel.SelectAll(); }
        });
    }

    private void PublishTextureRename()
    {
        if (!_renamePublish.IsEnabled || _worker is not { } worker || _assetBrowser.RenameIntent is not { } intent ||
            _renameDraftGeneration is not GenerationId generation || _renameLabel.Text is not string label) return;
        _rebuildPending = true; _rebuildJob = null;
        _assetWriteLabel = "Rename";
        _renameRequestContext = $"{intent.Asset.Guid} in generation {generation} to '{label}'";
        _rebuildState.Text = "Requesting rename…";
        long task = _rebuildTask = _taskIssues.Begin("Rename texture", EditorVisuals.AssetName(intent.Asset) + " → " + label, intent.Asset.Guid);
        UpdateRebuildButtons();
        worker.RenameTexture(intent, generation, label, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, intent.Asset.Guid, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelRename();
            _renameDraftGeneration = null;
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? (result?.Error switch
                {
                    RenameTextureError.NameConflict => "Rename refused: NameConflict. Choose an unused display name.",
                    RenameTextureError.StaleSnapshot => "Rename refused: StaleSnapshot. Restart into the committed generation and check the asset.",
                    RenameTextureError.Unsupported => "Rename is unsupported by the connected Runtime.",
                    _ => "Rename refused: " + result?.Error,
                });
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void BeginTextureMove()
    {
        if (!_moveTexture.IsEnabled || _worker is not { } worker || _assetBrowser.BeginMove() is not { } intent) return;
        _moveDraftGeneration = null;
        _rebuildPending = true;
        // Discovery and status come from the same worker connection.
        UpdateRebuildButtons();
        worker.QueryRebuild(null, status =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (!intent.Intent.Current) { UpdateRebuildButtons(); return; }
            if (!status.IsOk || status.Value!.ActiveGeneration is not GenerationId generation)
            {
                _assetBrowser.CancelMove();
                _rebuildState.Text = status.IsOk ? "Move requires an active named generation." :
                    "Move requires a compatible managed Runtime: " + status.Error;
            }
            else if (status.Value.Job?.State == RebuildState.Running)
            {
                _assetBrowser.CancelMove();
                _rebuildState.Text = "A managed asset job is running. Check its status before renaming.";
            }
            else
            {
                _activeAssetGeneration = _moveDraftGeneration = generation;
                _movePaths.Text = "Current Assets path: " + AssetBrowseProjection.EffectiveLogicalPath(intent.Asset) + "\nOriginal input: inbox/" + AssetBrowser.RegisteredColorName(intent.Asset) + "/source.png";
                _moveDestination.Text = AssetBrowseProjection.EffectiveLogicalPath(intent.Asset);
            }
            UpdateRebuildButtons();
            if (_moveEditor?.IsVisible == true) { _moveDestination.Focus(); _moveDestination.SelectAll(); }
        });
    }

    private void PublishTextureMove()
    {
        if (!_movePublish.IsEnabled || _worker is not { } worker || _assetBrowser.MoveIntent is not { } intent ||
            _moveDraftGeneration is not GenerationId generation || _moveDestination.Text is not string destination ||
            AssetBrowseProjection.EffectiveLogicalPath(intent.Asset) is not string expectedPath) return;
        _rebuildPending = true; _rebuildJob = null;
        _assetWriteLabel = "Move";
        _renameRequestContext = $"{intent.Asset.Guid} in generation {generation} to '{destination}'";
        _rebuildState.Text = "Requesting move…";
        long task = _rebuildTask = _taskIssues.Begin("Move texture", expectedPath + " → " + destination, intent.Asset.Guid);
        UpdateRebuildButtons();
        worker.MoveTexture(intent, generation, expectedPath, destination, (result, diagnostic, refusal, remoteError) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, intent.Asset.Guid, result, remoteError?.ToString() ?? diagnostic, refusal);
            _rebuildPending = false;
            _assetBrowser.CancelMove();
            _moveDraftGeneration = null;
            if (result is { IsOk: true } accepted) ShowRebuild(accepted.Value!);
            else
            {
                _renameUnknown = diagnostic?.Contains("outcome unknown", StringComparison.Ordinal) == true;
                _rebuildState.Text = diagnostic ?? (result?.Error switch
                {
                    MoveTextureError.PathConflict => "Move refused: PathConflict. Choose a vacant Assets path.",
                    MoveTextureError.StaleSnapshot => "Move refused: StaleSnapshot. Restart into the committed generation and check the asset.",
                    MoveTextureError.Unsupported => "Move is unsupported by the connected Runtime.",
                    _ => "Move refused: " + result?.Error,
                });
                if (!_renameUnknown) _renameRequestContext = null;
            }
            UpdateRebuildButtons();
        });
    }

    private void UpdateReferences()
    {
        bool eligible = _assetBrowser.CanScanReferences;
        bool scanning = _assetBrowser.DependentScan is not null;
        bool locating = _assetBrowser.ReferenceLocate is not null;
        bool available = _worker is not null && !_referenceSessionFailed;
        var result = _assetBrowser.DependentResult;
        _viewReferences.IsVisible = eligible;
        _viewReferences.Content = result is null ? "View References" : "Refresh References";
        _viewReferences.IsEnabled = eligible && available && !scanning;
        _cancelReferences.IsVisible = eligible && (scanning || locating);
        _referenceScope.IsVisible = eligible || result is not null;
        _referenceStatus.Text = _assetBrowser.ReferenceNotice ?? (scanning ? "Checking direct material references…" :
            locating ? "Verifying the material slot…" : result switch
            {
                { Complete: true, Matches.Count: 0 } => "No direct material references in this catalog.",
                { Complete: true } => "Check complete.",
                { Complete: false } => "Check incomplete. " + (result.Diagnostic ?? "Some material references could not be verified."),
                _ => "",
            });
        _referenceStatus.IsVisible = !string.IsNullOrEmpty(_referenceStatus.Text);
        _referenceResults.IsEnabled = eligible && available && !scanning;
        _referenceResults.IsVisible = result?.Matches.Count > 0;
        if (!ReferenceEquals(_referenceResults.ItemsSource, result?.Matches)) _referenceResults.ItemsSource = result?.Matches;

        var located = _assetBrowser.LocatedReference;
        if (!ReferenceEquals(_shownReference, located))
        {
            _shownReference = located;
            _locatedSlots.Children.Clear();
            if (located is not null) ShowLocatedSlots(located);
        }
    }

    private void ShowLocatedSlots(LocatedAssetReference located)
    {
        _locatedSlots.Children.Add(EditorVisuals.Heading("Material texture slots"));
        TextBox? target = null;
        foreach (var (slot, texture) in MaterialTextureReferences.Slots(located.Values))
        {
            if (texture is not AssetGuid guid || guid.IsNil) continue;
            var asset = _assetBrowser.Items.FirstOrDefault(item => item.Guid == guid);
            var row = EditorVisuals.ReadOnlyTextureSlot(slot, asset is null ? guid.ToString() : EditorVisuals.AssetName(asset), guid);
            _locatedSlots.Children.Add(row);
            if (slot == located.Slot) target = row;
        }
        if (target is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shuttingDown || _assetTabs.SelectedIndex != 1 || !ReferenceEquals(_assetBrowser.LocatedReference, located)) return;
            target.BringIntoView();
            target.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void ViewReferences()
    {
        if (!_viewReferences.IsEnabled || _worker is not { } worker ||
            _assetBrowser.BeginDependents(_activeAssetGeneration) is not { } scan) return;
        UpdateReferences();
        worker.ReadAffectedMaterials(scan, result =>
        {
            if (!_shuttingDown && ReferenceEquals(worker, _worker) && _assetBrowser.CompleteDependents(scan, result))
                UpdateReferences();
        });
    }

    private void LocateReference(AssetReferenceRow row)
    {
        if (_referenceSessionFailed || _worker is not { } worker ||
            _assetBrowser.BeginReferenceLocate(row, _activeAssetGeneration) is not { } locate) return;
        UpdateReferences();
        worker.LocateAssetReference(locate, read =>
        {
            if (_shuttingDown || !ReferenceEquals(worker, _worker) || _referenceSessionFailed ||
                !_assetBrowser.CompleteReferenceLocate(locate, read, out var located)) return;
            if (located is not null) RevealAsset(located.Material, located);
            else UpdateReferences();
        });
    }

    private void CompleteAssetMutation<TError>(long task, AssetGuid target, Outcome<RebuildJob, TError>? result,
        string? diagnostic, TaskResult refusal) where TError : struct, Enum
    {
        if (result is { IsOk: true, Value: { } job })
        {
            if (job.Asset == target) _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else _taskIssues.Admit(task, null, "The returned job did not match the asset.", TaskResult.Unknown);
        }
        else _taskIssues.Admit(task, null, diagnostic ?? result?.Error.ToString(), refusal);
    }

    private void StartAssetRebuild()
    {
        if (!_rebuildStart.IsEnabled || _worker is not { } worker ||
            _assetsList.SelectedItem is not AssetSummary selected) return;
        _assetBrowser.CancelRename();
        _renameRequestContext = null;
        _rebuildPending = true; _rebuildJob = null;
        long task = _rebuildTask = _taskIssues.Begin("Rebuild asset", EditorVisuals.AssetName(selected), selected.Guid);
        _rebuildState.Text = "Requesting rebuild…";
        UpdateRebuildButtons();
        worker.RebuildAsset(selected.Guid, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            CompleteAssetMutation(task, selected.Guid, (Outcome<RebuildJob, RebuildError>?)result, null, TaskResult.Refused);
            if (result.IsOk) ShowRebuild(result.Value!);
            else
            {
                string guidance = AssetBrowser.RegisteredColorName(selected) is null ? "" : result.Error switch
                {
                    RebuildError.Unavailable => " Check the managed profile and activate the latest committed generation.",
                    RebuildError.UnsupportedProducer => " Use an active named generation and a Runtime that supports this registered color texture.",
                    RebuildError.WorkspaceNeedsRepair => " Keep using the previous generation and inspect the workspace offline.",
                    _ => "",
                };
                _rebuildState.Text = "Rebuild refused: " + result.Error + "." + guidance;
            }
            UpdateRebuildButtons();
        });
    }

    private void ReadRebuildStatus()
    {
        if (!_rebuildRefresh.IsEnabled || _worker is not { } worker) return;
        _rebuildPending = true;
        UpdateRebuildButtons();
        var id = _rebuildJob;
        long task = _rebuildTask;
        worker.QueryRebuild(id, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _rebuildPending = false;
            if (result.IsOk) _taskIssues.ObserveActivation(result.Value.ActiveGeneration);
            if (id is RebuildId expected)
                _taskIssues.Observe(task, expected, result.IsOk && result.Value.Job is { } observed &&
                    _taskIssues.Find(task)?.Asset == observed.Asset ? AssetTaskReceipt.From(observed) : null,
                    result.IsOk ? null : result.Error.ToString());
            if (result.IsOk)
            {
                _activeAssetGeneration = result.Value!.ActiveGeneration;
                _renameUnknown = false;
                if (_assetBrowser.RenameIntent is not null && _renameDraftGeneration != _activeAssetGeneration)
                    _assetBrowser.CancelRename();
                ShowRebuild(result.Value.Job);
            }
            else
            {
                _rebuildPoll.Stop(); _rebuildRunning = false;
                if (result.Error == RebuildError.UnknownJob && _renameRequestContext is string target && _rebuildJob is RebuildId id)
                {
                    _renameUnknown = true;
                    _rebuildState.Text = $"{_assetWriteLabel} {target}, job {id}: outcome unknown (record expired). Inspect the workspace before retrying.";
                }
                else
                {
                    if (result.Error == RebuildError.UnknownJob) _rebuildJob = null;
                    _rebuildState.Text = "Rebuild status: " + result.Error;
                }
            }
            UpdateRebuildButtons();
        });
    }

    private void ShowRebuild(RebuildJob? job)
    {
        _rebuildJob = job?.Id;
        _rebuildRunning = job?.State == RebuildState.Running;
        if (_rebuildRunning) _rebuildPoll.Start(); else _rebuildPoll.Stop();
        string action = _renameRequestContext is null ? "Rebuild" : _assetWriteLabel;
        string state = job is null ? "No admitted job" : $"{action} {job.Id} · {job.State}";
        if (job?.Failure is RebuildFailure failure)
            state += $" · {failure.Stage}/{failure.Code}: {failure.Diagnostic}";
        if (job?.Generation is GenerationId published)
            state += $" · published {published}. Restart Runtime explicitly with --asset-generation {published}.";
        if (_activeAssetGeneration is GenerationId active) state += $" Active generation: {active}.";
        _rebuildState.Text = state;
    }

    private void UpdateImportButtons()
    {
        bool available = _worker is not null && !_referenceSessionFailed && !_importPending;
        _importRefresh.IsEnabled = available;
        _importRegister.IsEnabled = _importResume.IsEnabled = available && !_importRunning && Codec.ValidImportName(_importName.Text);
    }

    private void StartImport(ImportMode mode)
    {
        if (!_importRegister.IsEnabled || _worker is not { } worker || _importName.Text is not { } name) return;
        _importPending = true;
        _importJob = null;
        long task = _importTask = _taskIssues.Begin(mode + " scene import", name);
        _importState.Text = "Requesting import…";
        UpdateImportButtons();
        worker.ImportAsset(name, mode, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _importPending = false;
            if (result.IsOk && result.Value is { } job && (job.Name, job.Mode) == (name, mode))
                _taskIssues.Admit(task, AssetTaskReceipt.From(job));
            else
                _taskIssues.Admit(task, null, result.IsOk ? "The returned job did not match the import." : result.Error.ToString(),
                    result.IsOk ? TaskResult.Unknown : TaskResult.Refused);
            if (result.IsOk) ShowImport(result.Value!);
            else _importState.Text = "Import refused: " + result.Error;
            UpdateImportButtons();
        });
    }

    private void ReadImportStatus()
    {
        if (!_importRefresh.IsEnabled || _worker is not { } worker) return;
        _importPending = true;
        UpdateImportButtons();
        var id = _importJob;
        long task = _importTask;
        worker.QueryImport(id, result =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed) return;
            _importPending = false;
            ObserveImportTask(task, id, result, status => status.ActiveGeneration, status =>
                status.Job is { } job && _taskIssues.Find(task) is { } row &&
                row.Target == job.Name && row.Operation == job.Mode + " scene import" ? AssetTaskReceipt.From(job) : null);
            if (result.IsOk) ShowImport(result.Value!.Job);
            else
            {
                _importPoll.Stop();
                _importRunning = false;
                _importState.Text = result.Error == ImportError.UnknownJob ? $"Import {_importJob} outcome unknown." :
                    "Import status refused: " + result.Error;
                if (result.Error == ImportError.UnknownJob) _importJob = null;
            }
            UpdateImportButtons();
        });
    }

    private void ShowImport(ImportJob? job)
    {
        _importJob = job?.Id;
        _importRunning = job?.State == RebuildState.Running;
        if (_importRunning) _importPoll.Start(); else _importPoll.Stop();
        string text = job is null ? "No admitted import" : $"Import {job.Name} ({job.Id}) · {job.State}";
        if (job?.Failure is ImportFailure failure)
        {
            text += $" · {failure.Stage}/{failure.Code}: {failure.Diagnostic} · registration {failure.Registration}";
            if (failure.RegisteredRootGuid is AssetGuid root) text += $" ({root}). Resume publication after correction.";
        }
        if (job?.Generation is GenerationId generation)
            text += $" · published {generation}. Restart Runtime explicitly with --asset-generation {generation}.";
        _importState.Text = text;
    }

    private void ClearBatchInspector()
    {
        _batchView = null;
        _batchDraft = null;
        _batchInputs.Clear();
        _batchButtons.Clear();
    }

    private void DiscardBatchDraft(BatchInspectorSnapshot snapshot)
    {
        if (!ReferenceEquals(_batchView, snapshot) || _batchDraft is not { } draft) return;
        _batchDraft = null;
        string path = draft.Field.Field.Path;
        if (!_batchInputs.TryGetValue(path, out TextBox? input)) return;
        _resettingBatchInput = true;
        try
        {
            input.Text = snapshot.Fields.FirstOrDefault(field => field.Field.Path == path)?.Field.Text ?? "";
        }
        finally { _resettingBatchInput = false; }
    }

    private void OnBatchInspectorChanged(BatchInspectorSnapshot snapshot)
    {
        if (_selection.Nodes.Count < 2 || snapshot.SelectionGeneration != _selection.Generation ||
            snapshot.Lifetime != _meshDocumentLifetime) return;
        if (_batchDraft is { } draft && snapshot.Revision is not null)
        {
            var fresh = snapshot.Fields.FirstOrDefault(field => field.Field.Path == draft.Field.Field.Path);
            if (fresh is null || !fresh.Field.Editable || !fresh.Targets.SequenceEqual(draft.Field.Targets))
            {
                _batchDraft = null;
                _editLine.Text = "The property changed elsewhere. Review the new values before editing.";
            }
        }
        _batchView = snapshot;
        BuildBatchInspector(snapshot);
    }

    private void BuildBatchInspector(BatchInspectorSnapshot snapshot)
    {
        var focused = _batchInputs.FirstOrDefault(pair => pair.Value.IsFocused);
        int caret = focused.Value?.CaretIndex ?? 0;
        _batchInputs.Clear();
        _batchButtons.Clear();
        _inspectorStructureButtons.Clear();
        _nameBox = null;
        _inspectorShown = _inspectorDeferred = null;
        _refreshReferenceLabels.Clear();
        _inspectorPanel.Children.Clear();
        _invalidatedInput = null;
        _inspectorPanel.Children.Add(EditorVisuals.Heading($"{snapshot.Count} selected nodes", 17));
        _hiddenBatchStatus.IsVisible = HasHiddenSelection();
        _inspectorPanel.Children.Add(_hiddenBatchStatus);
        if (snapshot.Notice is string note)
        {
            _inspectorPanel.Children.Add(EditorVisuals.Secondary(note));
            if (snapshot.Revision is null)
            {
                var refresh = new Button { Content = "Refresh properties" };
                refresh.Click += (_, _) => _worker?.RefreshInspector();
                _inspectorPanel.Children.Add(refresh);
            }
        }
        foreach (var component in snapshot.Fields.GroupBy(field => field.Field.ComponentName))
        {
            _inspectorPanel.Children.Add(EditorVisuals.Heading(component.Key, 14));
            foreach (CommonInspectorField field in component)
            {
                InspectorField definition = field.Field;
                string display = field.State switch
                {
                    CommonValueState.Mixed => "Mixed values",
                    CommonValueState.Absent => "Absent",
                    CommonValueState.Unavailable => "Unavailable",
                    _ => definition.Text
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*,Auto"), Margin = new Thickness(0, 2) };
                row.Children.Add(EditorVisuals.Ellipsis(definition.Label));
                _inspectorPanel.Children.Add(row);
                if (!snapshot.Writable || !definition.Editable)
                {
                    var value = EditorVisuals.Ellipsis(display);
                    Grid.SetColumn(value, 1);
                    row.Children.Add(value);
                    continue;
                }

                var box = new TextBox
                {
                    Text = _batchDraft is { } saved && saved.Field.Field.Path == definition.Path ? saved.Text : definition.Text,
                    PlaceholderText = field.State == CommonValueState.Mixed ? display : ""
                };
                _batchInputs[definition.Path] = box;
                AutomationProperties.SetName(box, definition.Path);
                var set = new Button { Content = "Set" };
                AutomationProperties.SetName(set, "Set " + definition.Path);
                Grid.SetColumn(box, 1);
                Grid.SetColumn(set, 2);
                row.Children.Add(box);
                row.Children.Add(set);
                bool ReadValue(out PropertyValue value) => InspectorModel.TryParse(definition, box.Text ?? "", out value, out _);
                void UpdateSet() => set.IsEnabled = box.IsEnabled && !box.IsReadOnly && !HasHiddenSelection() && ReadValue(out _);
                _batchButtons.Add(UpdateSet);
                UpdateSet();
                box.PropertyChanged += (sender, change) =>
                {
                    if (change.Property == TextBox.IsReadOnlyProperty)
                    {
                        UpdateSet();
                        return;
                    }
                    if (change.Property != TextBox.TextProperty || box.IsReadOnly) return;
                    UpdateSet();
                    if (_resettingBatchInput || !ReferenceEquals(_batchView, snapshot)) return;
                    if (_batchDraft is { } previous && previous.Field.Field.Path != definition.Path)
                        DiscardBatchDraft(snapshot);
                    string text = box.Text ?? "";
                    CancelAlignment("Finish the current draft before aligning.");
                    _batchDraft = (snapshot, field, text);
                    if (text != definition.Text) _assetDrag?.Cancel();
                    ShowDocumentState(_documentState);
                };
                void Submit()
                {
                    if (!set.IsEnabled || box.IsReadOnly || HasHiddenSelection() ||
                        !ReferenceEquals(_batchView, snapshot) || !ReadValue(out PropertyValue value)) return;
                    var basis = _batchDraft is { } current && current.Field.Field.Path == definition.Path
                        ? (current.View, current.Field) : (snapshot, field);
                    if (_worker?.CommitBatch(basis.Item1, basis.Item2, value) == true)
                    {
                        _batchDraft = null;
                        ShowDocumentState(_documentState);
                        set.IsEnabled = false;
                        box.IsEnabled = false;
                    }
                    else _editLine.Text = "Batch editing is busy or the selection changed. Refresh and retry.";
                }
                set.Click += (_, _) => Submit();
                box.KeyDown += (_, e) =>
                {
                    if (box.IsReadOnly) return;
                    if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
                    if (e.Key == Key.Escape)
                    {
                        DiscardBatchDraft(snapshot);
                        e.Handled = true;
                    }
                };
            }
        }
        if (focused.Key is string path && _batchInputs.TryGetValue(path, out TextBox? next))
        {
            next.Focus();
            next.CaretIndex = Math.Min(caret, next.Text?.Length ?? 0);
        }
    }

    private bool CancelAxisScrub(bool restorePreview = true)
    {
        if (_axisScrub is not { } active) return false;
        _axisScrub = null;
        bool wasDragging = active.Scrub.IsDragging;
        active.Scrub.Cancel();
        active.Pointer?.Capture(null);
        active.Display(active.Scrub.StartVector);
        if (wasDragging) _worker?.CancelLocalTransformPreview(restore: restorePreview);
        if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
        return wasDragging;
    }

    private static LocalTransform? CurrentInspectorTransform(InspectorSnapshot? snapshot)
    {
        if (snapshot is null) return null;
        Vector3? Read(string path) => snapshot.Fields.FirstOrDefault(f => f.Path == path)?.Value is PropertyValue v &&
            v.TryGetVec3(out Vector3 vec) && float.IsFinite(vec.X) && float.IsFinite(vec.Y) && float.IsFinite(vec.Z)
            ? vec : null;
        return Read(TransformAxisScrub.PositionPath) is Vector3 pos &&
               Read(TransformAxisScrub.RotationPath) is Vector3 rot &&
               Read(TransformAxisScrub.ScalePath) is Vector3 scale
            ? new LocalTransform(pos, rot, scale) : null;
    }

    private void OnInspectorChanged(InspectorSnapshot snapshot)
    {
        if (_selection.Nodes.Count > 1 || snapshot.Subject != _selection.Node) return;
        if (_referenceBusy) return; // the worker owns the captured target; refresh after settlement/cancel
        if (_axisScrub is { Scrub.IsDragging: true } scrub)
        {
            if (snapshot.Subject == scrub.Subject)
            {
                _inspectorDeferred = snapshot;
                return;
            }
            CancelAxisScrub();
        }
        if (_leaveInProgress && _leaveInput is not null && !_leaveInputStale)
        {
            _inspectorDeferred = snapshot;
            return;
        }
        // An observed external rename cancels a name draft immediately. Other
        // field refreshes retain the existing deferral while a user is typing.
        if (_nameBox?.IsFocused == true && _inspectorShown is InspectorSnapshot shown &&
            (snapshot.Subject != shown.Subject || snapshot.Name != shown.Name))
        {
            BuildInspector(snapshot);
            return;
        }
        var active = _menuFocus?.Origin ?? FocusManager?.GetFocusedElement();
        if ((_selectionBack.IsKeyboardFocusWithin || _selectionForward.IsKeyboardFocusWithin) && _sceneInput?.Box is { } draft)
            active = draft;
        if (_inspectorShown is not null && snapshot.Subject == _inspectorShown.Subject && active is TextBox focused &&
            !ReferenceEquals(focused, _invalidatedInput) && _inspectorPanel.GetVisualDescendants().Contains(focused))
        {
            _inspectorDeferred = snapshot;
            return;
        }
        BuildInspector(snapshot);
    }

    private void BuildInspector(InspectorSnapshot snapshot)
    {
        if (_axisScrub is not null) CancelAxisScrub(restorePreview: false);
        if (_activeInspectorFlyout?.IsOpen == true) _activeInspectorFlyout.Hide();
        _activeInspectorFlyout = null;
        if (!_leaveInProgress) _sceneInput = null;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var focusedAddress = focused is Button { Tag: "asset chooser", DataContext: SceneAddress address }
            ? address : (SceneAddress?)null;
        _inspectorShown = snapshot;
        _inspectorDeferred = null;
        _nameBox = null;
        _refreshReferenceLabels.Clear();
        _inspectorPanel.Children.Clear();
        _inspectorStructureButtons.Clear();
        _invalidatedInput = null;
        if (snapshot.Subject is not EntityGuid subject)
        {
            _inspectorPanel.Children.Add(new TextBlock { Text = "Select a node in the Hierarchy.", Opacity = 0.6 });
            return;
        }
        var title = EditorVisuals.Heading(string.IsNullOrEmpty(snapshot.Name) ? "Unnamed node" : snapshot.Name, 15);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(title, title.Text);
        var context = _inspectorParentSummary = EditorVisuals.Ellipsis("");
        context.Foreground = EditorVisuals.Subtle;
        context.FontSize = 12;
        var (headerIcon, headerTint) = NodeTypeGlyph(subject);
        var badge = new Border
        {
            Width = 38, Height = 38,
            Background = EditorVisuals.Raised,
            BorderBrush = EditorVisuals.LineStrong,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = EditorVisuals.WorkspaceIcon(headerIcon, headerTint, 18),
        };
        var headerText = EditorVisuals.Stack(1, title, context);
        headerText.VerticalAlignment = VerticalAlignment.Center;
        _inspectorPanel.Children.Add(EditorVisuals.Columns("Auto,*", badge, headerText));
        _inspectorParentPath = EditorVisuals.Details("");
        AutomationProperties.SetName(_inspectorParentPath, "Parent path");
        RefreshInspectorParentPath();
        var nodeCopyPath = ReferenceCopyButton("Copy path", "node", () => _inspectorParentPath?.Text ?? "");
        var nodeCopyGuid = ReferenceCopyButton("Copy GUID", "node", () => subject.ToString());
        var nodeDetailsCard = new Border
        {
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 6),
            Margin = new Thickness(0, 4, 0, 2),
            Child = EditorVisuals.Stack(4,
                EditorVisuals.Columns("*,Auto", _inspectorParentPath, nodeCopyPath),
                EditorVisuals.Columns("*,Auto", EditorVisuals.Details(subject.ToString()), nodeCopyGuid)),
        };
        var nodeDetails = EditorVisuals.Disclosure("Node details", nodeDetailsCard);
        nodeDetails.Classes.Add("inspector-disclosure");
        nodeDetails.Resources["ExpanderMinHeight"] = 30.0;
        nodeDetails.Resources["ExpanderHeaderPadding"] = new Thickness(8, 2, 8, 2);
        nodeDetails.Resources["ExpanderHeaderBackground"] = EditorVisuals.Header;
        nodeDetails.Resources["ExpanderHeaderBackgroundPointerOver"] = EditorVisuals.Raised;
        nodeDetails.Resources["ExpanderHeaderBorderBrush"] = EditorVisuals.Line;
        nodeDetails.Resources["ExpanderHeaderBorderThickness"] = new Thickness(1);
        nodeDetails.Resources["ExpanderContentBackground"] = Brushes.Transparent;
        nodeDetails.Resources["ExpanderContentBorderThickness"] = new Thickness(0);
        _inspectorPanel.Children.Add(nodeDetails);
        if (_locatedMaterial is { } located && located.Hit.Entity == subject &&
            _worker?.MaterialBindingCurrent(located) == true)
            _inspectorPanel.Children.Add(BuildLocatedMaterial(located));
        if (_hierarchyRows.FirstOrDefault(row => row.Node == subject)?.PrefabOrigin is AssetGuid origin)
        {
            var source = EditorVisuals.Secondary("");
            void RefreshSource()
            {
                var status = _referenceSessionFailed ? PrefabSourceStatus.CatalogUnavailable : _assetBrowser.PrefabSource(origin);
                source.Text = $"Source Prefab {origin}" + (status switch
                {
                    PrefabSourceStatus.Pending => " (checking…)",
                    PrefabSourceStatus.Missing => " (missing from this Runtime)",
                    PrefabSourceStatus.CatalogUnavailable => " (catalog unavailable)",
                    _ => "",
                });
            }
            _inspectorPanel.Children.Add(source);
            var sync = new Button { Content = "Synchronize Instance…", IsVisible = _prefabSyncSupported };
            sync.Click += async (_, _) => await SynchronizeSelectedPrefab(subject, origin);
            _inspectorPanel.Children.Add(sync);
            _refreshReferenceLabels.Add(() =>
            {
                RefreshSource();
                sync.IsEnabled = _assetBrowser.PrefabSource(origin) == PrefabSourceStatus.Found &&
                    !_referenceSessionFailed && _selection.Nodes.Count == 1;
            });
            RefreshSource();
            if (_assetBrowser.State is "Not loaded" or "Disconnected") LoadAssets();
        }
        var nameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("78,*"), Margin = new Thickness(0, 2) };
        var nameLabel = EditorVisuals.Secondary("Name");
        nameLabel.VerticalAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(nameLabel);
        var nameBox = new TextBox { Text = snapshot.Name, PlaceholderText = "Unnamed", MinWidth = 80 };
        nameBox.Classes.Add("workspace-input");
        _nameBox = nameBox;
        TrackSceneInput(nameBox, "Name", null, null, () => snapshot.Name ?? "");
        AutomationProperties.SetName(nameBox, "Node name");
        Grid.SetColumn(nameBox, 1);
        nameRow.Children.Add(nameBox);
        _inspectorPanel.Children.Add(nameRow);
        nameBox.KeyDown += (_, e) =>
        {
            if (nameBox.IsReadOnly) return;
            if (e.Key == Key.Enter)
            {
                string name = nameBox.Text ?? "";
                if (name != snapshot.Name) _worker?.CommitName(subject, snapshot.Name, name);
                _sceneInput = null;
                nameBox.Text = snapshot.Name;
                Focus();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                nameBox.Text = snapshot.Name;
                Focus();
                e.Handled = true;
            }
        };
        nameBox.LostFocus += (_, _) =>
        {
            if (MovingFocusToNavigation()) return;
            DeferInspectorBlur(nameBox, () =>
            {
                if (!nameBox.IsReadOnly) nameBox.Text = snapshot.Name;
                if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
            });
        };
        foreach (var (component, name) in snapshot.Components)
        {
            string componentName = name;
            bool collapsed = _collapsedComponents.Contains(componentName);
            string componentIcon = componentName switch
            {
                "Transform" => EditorVisuals.Move,
                "Camera" => EditorVisuals.Camera,
                "Light" => EditorVisuals.Light,
                _ => EditorVisuals.Cube,
            };
            var chevronHost = new Border
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Child = EditorVisuals.WorkspaceIcon(collapsed ? EditorVisuals.ChevronRight : EditorVisuals.Branch, EditorVisuals.Subtle, 12),
            };
            var collapseButton = new Button
            {
                Content = WorkspaceRow(chevronHost, EditorVisuals.WorkspaceIcon(componentIcon, EditorVisuals.Muted, 15),
                    EditorVisuals.Heading(componentName)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 32,
                Padding = new Thickness(6, 4),
            };
            collapseButton.Classes.Add("workspace-command");
            AutomationProperties.SetName(collapseButton, componentName + " component");

            var fields = snapshot.Fields.Where(f => f.Component == component).ToArray();
            var header = new DockPanel { Height = 34, Background = EditorVisuals.Header };
            if (componentName == "Transform")
            {
                var resetAll = new Button { Content = "Reset Transform" };
                var resetPos = new Button { Content = "Reset Position" };
                var resetRot = new Button { Content = "Reset Rotation" };
                var resetScale = new Button { Content = "Reset Scale" };
                var copyBtn = new Button { Content = "Copy Transform" };
                var pasteBtn = new Button { Content = "Paste Transform" };
                foreach (Button actionBtn in new[] { resetAll, resetPos, resetRot, resetScale, copyBtn, pasteBtn })
                {
                    StyleMenuItem(actionBtn);
                    AutomationProperties.SetName(actionBtn, actionBtn.Content?.ToString() ?? "");
                }
                var menuPanel = EditorVisuals.Stack(2, resetAll, resetPos, resetRot, resetScale, new Separator(), copyBtn, pasteBtn);
                menuPanel.MinWidth = 164;
                var transformFlyout = new Flyout { Content = menuPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
                void RefreshTransformMenu()
                {
                    LocalTransform? cur = CurrentInspectorTransform(snapshot);
                    bool canEdit = cur is not null && !PlaytestActive && !_leaveInProgress && !_recoveryDecision &&
                        CurrentSceneInput() is null && _axisScrub is null && !HasActiveSingleGizmo && _groupGrab is null &&
                        fields.All(f => f.Editable);
                    resetAll.IsEnabled = canEdit && cur!.Value != LocalTransform.Identity;
                    resetPos.IsEnabled = canEdit && cur!.Value.Position != Vector3.Zero;
                    resetRot.IsEnabled = canEdit && cur!.Value.EulerRadians != Vector3.Zero;
                    resetScale.IsEnabled = canEdit && cur!.Value.Scale != Vector3.One;
                    copyBtn.IsEnabled = cur is not null;
                    pasteBtn.IsEnabled = canEdit && _copiedTransform is LocalTransform copied && copied != cur!.Value;
                }
                transformFlyout.Opening += (_, _) =>
                {
                    _activeInspectorFlyout = transformFlyout;
                    RefreshTransformMenu();
                };
                transformFlyout.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeInspectorFlyout, transformFlyout)) _activeInspectorFlyout = null;
                };
                resetAll.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitTransform(subject, LocalTransform.Identity, "reset Transform");
                };
                resetPos.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.PositionPath, "0 0 0");
                };
                resetRot.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.RotationPath, "0 0 0");
                };
                resetScale.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    _worker?.CommitField(TransformAxisScrub.ScalePath, "1 1 1");
                };
                copyBtn.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    if (CurrentInspectorTransform(snapshot) is LocalTransform current)
                    {
                        _copiedTransform = current;
                        _editLine.Text = "Copied Transform.";
                    }
                };
                pasteBtn.Click += (_, _) =>
                {
                    transformFlyout.Hide();
                    if (_copiedTransform is LocalTransform copied)
                        _worker?.CommitTransform(subject, copied, "paste Transform");
                };
                var more = new Button
                {
                    Content = "⋯",
                    Flyout = transformFlyout,
                    MinHeight = 24, MinWidth = 24, Width = 26, Height = 26,
                    Padding = new Thickness(2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                EditorVisuals.WorkspaceGlyph(more, EditorVisuals.More, "");
                AutomationProperties.SetName(more, "Transform component actions");
                ToolTip.SetTip(more, "Transform actions");
                AddDocked(header, more, Dock.Right);
            }
            else
            {
                var remove = new Button { Content = "Remove" };
                StyleMenuItem(remove);
                AutomationProperties.SetName(remove, "Remove " + componentName + " component");
                TypeId id = component;
                AddInspectorStructureButton(remove);
                var menuPanel = EditorVisuals.Stack(2, remove);
                menuPanel.MinWidth = 140;
                var menuFlyout = new Flyout { Content = menuPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
                remove.Click += (_, _) =>
                {
                    menuFlyout.Hide();
                    if (!_hierarchyFilter.Active && SelectedReparentRow() is { } row && row.Node == subject)
                        _worker?.RemoveComponent(id, row);
                };
                var more = new Button
                {
                    Content = "⋯",
                    Flyout = menuFlyout,
                    MinHeight = 24, MinWidth = 24, Width = 26, Height = 26,
                    Padding = new Thickness(2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                EditorVisuals.WorkspaceGlyph(more, EditorVisuals.More, "");
                AutomationProperties.SetName(more, componentName + " component actions");
                ToolTip.SetTip(more, componentName + " actions");
                AddDocked(header, more, Dock.Right);
            }
            header.Children.Add(collapseButton);

            var body = new StackPanel { Spacing = 6 };
            ToggleButton? referenceDetails = fields.Any(InspectorModel.CanChooseAsset)
                ? new ToggleButton { Content = "Reference details" }
                : null;
            if (referenceDetails is not null)
            {
                referenceDetails.Classes.Add("inspector-link");
                referenceDetails.Margin = new Thickness(0, 2, 0, 0);
                void SyncRefToggle() => referenceDetails.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                    EditorVisuals.WorkspaceLabel(referenceDetails.IsChecked == true ? EditorVisuals.Branch : EditorVisuals.ChevronRight,
                        "Reference details", EditorVisuals.Subtle, 12));
                referenceDetails.IsCheckedChanged += (_, _) => SyncRefToggle();
                SyncRefToggle();
            }
            bool pointLight = fields.Any(f => f.Path == "Light.kind" && f.Text == "Point");
            foreach (InspectorField field in fields)
            {
                if (field.Path == "Light.castLocalShadow" && !pointLight ||
                    pointLight && field.Path is ("Light.shadowDepthOffset" or "Light.shadowWidth"))
                    continue;
                body.Children.Add(FieldRow(field, referenceDetails));
            }
            if (referenceDetails is not null) body.Children.Add(referenceDetails);

            var bodyWrap = new Border
            {
                Background = EditorVisuals.Pane,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(10, 6, 10, 10),
                IsVisible = !collapsed,
                Child = body,
            };
            collapseButton.Click += (_, _) =>
            {
                bool nowCollapsed = _collapsedComponents.Add(componentName);
                if (!nowCollapsed) _collapsedComponents.Remove(componentName);
                bodyWrap.IsVisible = !nowCollapsed;
                chevronHost.Child = EditorVisuals.WorkspaceIcon(nowCollapsed ? EditorVisuals.ChevronRight : EditorVisuals.Branch,
                    EditorVisuals.Subtle, 12);
            };
            var card = new Border
            {
                Background = EditorVisuals.Header,
                BorderBrush = EditorVisuals.Line,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Child = EditorVisuals.Stack(0, header, bodyWrap),
            };
            _inspectorPanel.Children.Add(card);
        }
        if (snapshot.Addable.Count > 0)
        {
            var menuItems = EditorVisuals.Stack(2);
            menuItems.MinWidth = 180;
            var addFlyout = new Flyout { Content = menuItems, Placement = PlacementMode.BottomEdgeAlignedLeft };
            foreach (var addable in snapshot.Addable)
            {
                TypeId addId = addable.Id;
                var item = new Button { Content = addable.Name };
                StyleMenuItem(item);
                AutomationProperties.SetName(item, "Add " + addable.Name + " component");
                item.Click += (_, _) =>
                {
                    addFlyout.Hide();
                    if (!_hierarchyFilter.Active && SelectedReparentRow() is { } row && row.Node == subject)
                        _worker?.AddComponent(addId, row);
                };
                menuItems.Children.Add(item);
            }
            var addButton = new Button
            {
                Content = "Add component",
                Flyout = addFlyout,
                ContentTemplate = new FuncDataTemplate<string>((_, _) => WorkspaceRow(
                    EditorVisuals.WorkspaceIcon(EditorVisuals.Plus, null, 14),
                    new TextBlock { Text = "Add component", FontSize = 12.5, Margin = new Thickness(6, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center },
                    EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, EditorVisuals.Subtle, 12))),
            };
            addButton.Classes.Add("inspector-add-component");
            AutomationProperties.SetName(addButton, "Add component");
            AddInspectorStructureButton(addButton);
            _inspectorPanel.Children.Add(addButton);
        }
        if (_locateMaterialFocus is SceneAddress locatedField && locatedField.Node == subject)
        {
            _locateMaterialFocus = null;
            FocusReferenceLauncher(locatedField);
        }
        else if (focusedAddress is SceneAddress previous) FocusReferenceLauncher(previous);
    }

    private void FocusReferenceLauncher(SceneAddress address)
    {
        if (_referenceBusy || _referenceSessionFailed || _selection.Node != address.Node ||
            _inspectorShown?.Subject != address.Node) return;
        _inspectorPanel.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Tag as string == "asset chooser" &&
                b.DataContext is SceneAddress current && current == address)?.Focus();
    }

    private void UpdateReferenceButtons()
    {
        foreach (Button b in _inspectorPanel.GetVisualDescendants().OfType<Button>().Where(b => b.Tag as string == "asset chooser"))
            b.IsEnabled = !_referenceBusy && !_referenceSessionFailed;
    }

    private void BeginAssetReference(InspectorField field, Button launchControl, EntityGuid? sourceSubject,
        LocatedMaterialBinding? binding = null, AssetGuid? preferred = null)
    {
        var worker = _worker;
        if (_referenceBusy || _referenceSessionFailed || worker is null || _selection.Node is not EntityGuid node) return;
        if (sourceSubject != node || _inspectorShown?.Subject != node)
        { _editLine.Text = "choose asset refused: the Inspector target changed"; return; }
        _assetDrag?.Cancel();
        _referenceBusy = true; _referenceFocus = launchControl; long launch = ++_referenceLaunch;
        _inspectorDeferred = null;
        UpdateReferenceButtons();
        worker.CaptureAssetReference(node, field.Component, field.Field.Id, (target, error) =>
        {
            if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch)
            { if (target is not null) worker.CancelAssetReference(target.Request); return; }
            if (target is null) { _editLine.Text = error; FinishAssetReference(); return; }
            var chooser = new AssetReferencePickerWindow(worker, target, (listRequest, guid) =>
            {
                if (binding is not null)
                {
                    worker.CancelAssetReference(target.Request);
                    if (preferred != guid || _selection.Node != binding.Hit.Entity || CurrentSceneInput() is not null)
                    {
                        _editLine.Text = "The material binding or expected copy changed. Locate it again.";
                        FinishAssetReference();
                        return;
                    }
                    worker.ReplaceLocatedMaterial(binding, guid, _selection.Generation, notice =>
                    {
                        if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch) return;
                        _editLine.Text = notice;
                        FinishAssetReference();
                    });
                }
                else worker.ConfirmAssetReference(target.Request, listRequest, guid, () =>
                { if (ReferenceEquals(worker, _worker) && launch == _referenceLaunch) FinishAssetReference(); });
            }, () =>
            {
                worker.CancelAssetReference(target.Request);
                if (ReferenceEquals(worker, _worker) && launch == _referenceLaunch)
                { FinishAssetReference(); }
            }, preferred);
            _referenceWindow = chooser;
            chooser.PreviewInputsChanged += () => { if (ReferenceEquals(_referenceWindow, chooser)) SyncPreviewSelection(); };
            chooser.PreviewButton.Click += (_, _) => RequestPreview(withMaterial: true);
            chooser.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_referenceWindow, chooser)) return;
                _referenceWindow = null;
                SyncPreviewSelection();
            };
            SyncPreviewSelection();
            _ = chooser.ShowDialog(this);
        });
    }

    private void FinishAssetReference()
    {
        _referenceBusy = false; _inspectorDeferred = null;
        UpdateReferenceButtons();
        var worker = _worker; long launch = _referenceLaunch; var focus = _referenceFocus;
        Dispatcher.UIThread.Post(() =>
        {
            if (worker is null || !ReferenceEquals(worker, _worker) || launch != _referenceLaunch || _referenceSessionFailed) return;
            var manager = TopLevel.GetTopLevel(this)?.FocusManager;
            var focusBeforeRefresh = manager?.GetFocusedElement();
            focus?.Focus(); // return to the launcher, so an obsolete focused TextBox cannot defer the fresh snapshot
            _inspectorDeferred = null;
            worker.RefreshInspector(() =>
            {
                if (!ReferenceEquals(worker, _worker) || launch != _referenceLaunch ||
                    focus?.DataContext is not SceneAddress address) return;
                var current = manager?.GetFocusedElement();
                if (current is null || ReferenceEquals(current, this) || ReferenceEquals(current, focus) ||
                    ReferenceEquals(current, focusBeforeRefresh))
                    FocusReferenceLauncher(address);
            });
        });
    }

    private static bool IsTransformVector(InspectorField field) =>
        field.Control == FieldControl.Float3 && field.Path is
            "Transform.localPosition" or "Transform.localEulerAnglesRadians" or "Transform.localScale";

    private static TextBlock AxisHeading(string axis)
    {
        var text = EditorVisuals.Secondary(axis);
        text.TextAlignment = TextAlignment.Right;
        text.Margin = new Thickness(2, 0, 6, 0);
        return text;
    }

    private Control FieldRow(InspectorField field, ToggleButton? referenceDetails)
    {
        EntityGuid? sourceSubject = _inspectorShown?.Subject;
        bool vector = IsTransformVector(field);
        string name = field.Path switch
        {
            "Transform.localPosition" => "Position",
            "Transform.localEulerAnglesRadians" => "Rotation (rad)",
            "Transform.localScale" => "Scale",
            "Renderable.meshAsset" => "Mesh",
            "Renderable.materialAsset" => "Material",
            "Light.castLocalShadow" => "Cast Local Shadow",
            "Light.shadowDepthOffset" => "Shadow Depth Offset (m)",
            "Light.shadowWidth" => "Shadow Width (m)",
            "Renderable.planarReflection" => "Planar Reflection",
            "Camera.ambientOcclusion" => "Ambient Occlusion",
            "Camera.temporalAntialiasing" => "Temporal Antialiasing",
            "Camera.screenSpaceDiffuseGi" => "Screen-Space Indirect Light",
            "Camera.lookLutAsset" => "3D Look LUT",
            "Camera.lookLutStrength" => "3D Look LUT Strength",
            "Camera.depthOfField.mode" => "Depth of Field",
            "Camera.depthOfField.focusDistance" => "Focus Distance (m)",
            "Camera.depthOfField.farTransition" => "Far Transition (1/m)",
            "Camera.depthOfField.farBlurRadius" => "Far Blur Radius (px at 343h)",
            "Camera.shadowGrade.mode" => "Shadow Grade",
            "Camera.shadowGrade.strength" => "Grade Strength",
            "Camera.shadowGrade.lower" => "Grade Lower Y",
            "Camera.shadowGrade.upper" => "Grade Upper Y",
            _ => field.Label,
        };
        var label = EditorVisuals.Secondary(name);
        label.VerticalAlignment = VerticalAlignment.Center;
        if (field.Path == "Camera.depthOfField.farTransition")
            ToolTip.SetTip(label, "Larger values spread the onset of far blur over a broader range.");
        bool isAssetRef = InspectorModel.CanChooseAsset(field) && referenceDetails is not null;
        var row = isAssetRef
            ? new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto") }
            : EditorVisuals.Columns(vector ? "78,*" : "78,*,Auto,Auto", label);
        row.Tag = field.Path;
        if (isAssetRef)
        {
            label.FontSize = 11.5;
            label.Foreground = EditorVisuals.Subtle;
            label.Margin = new Thickness(0, 2, 0, 3);
            Grid.SetColumnSpan(label, 2);
            row.Children.Add(label);
        }
        Control editor;
        if (field.Path is "Light.castLocalShadow" or "Renderable.planarReflection" or "Camera.shadowGrade.mode" or "Camera.ambientOcclusion" or "Camera.temporalAntialiasing" or "Camera.screenSpaceDiffuseGi" or "Camera.depthOfField.mode")
        {
            var check = new CheckBox { IsChecked = field.Text == "On", IsEnabled = field.Editable };
            AutomationProperties.SetName(check, name);
            check.Click += (_, _) => _worker?.CommitField(field.Path, check.IsChecked == true ? "On" : "Off");
            editor = check;
        }
        else if (field.Control == FieldControl.Enum && field.Editable)
        {
            var combo = new ComboBox { ItemsSource = field.Choices.Select(c => c.Name).ToList(), SelectedItem = field.Text, HorizontalAlignment = HorizontalAlignment.Stretch };
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedItem is string chosen && chosen != field.Text) _worker?.CommitField(field.Path, chosen);
            };
            editor = combo;
        }
        else
        {
            var box = new TextBox { Text = field.Text, IsReadOnly = !field.Editable, MinWidth = 0 };
            box.Classes.Add("workspace-input");
            if (field.Optional && !field.Present) box.PlaceholderText = "(absent)";
            if (vector)
                AutomationProperties.SetName(box, name + ", X Y Z");
            string original = field.Text;
            if (field.Editable) TrackSceneInput(box, field.Path, field.Component, field.Field.Id, () => original);
            void ReplaceDraft() { box.Text = field.Text; original = field.Text; }
            if (isAssetRef)
            {
                var choose = new Button
                {
                    Content = "Choose…", Tag = "asset chooser",
                    IsEnabled = !_referenceBusy && !_referenceSessionFailed,
                    MinHeight = 24, MinWidth = 24, Width = 24, Height = 24, Padding = new Thickness(2),
                };
                EditorVisuals.WorkspaceGlyph(choose, EditorVisuals.FolderOpen, "");
                AutomationProperties.SetName(choose, "Choose " + name);
                ToolTip.SetTip(choose, "Choose " + name);
                if (sourceSubject is EntityGuid subject)
                    choose.DataContext = new SceneAddress(subject, field.Component, field.Field.Id);
                // The ancestor tunnel runs before Button's class focus handler.
                row.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
                {
                    if (e.Source is Visual source && (ReferenceEquals(source, choose) || source.GetVisualAncestors().Contains(choose)) &&
                        e.GetCurrentPoint(choose).Properties.IsLeftButtonPressed) ReplaceDraft();
                }, RoutingStrategies.Tunnel);
                choose.Click += (_, _) => BeginAssetReference(field, choose, sourceSubject);
                box.KeyDown += (_, e) =>
                { if (e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.None) { e.Handled = true; ReplaceDraft(); BeginAssetReference(field, choose, sourceSubject); } };

                Button? inlineClear = null;
                if (field.Optional && field.Present && field.Editable)
                {
                    inlineClear = new Button
                    {
                        Content = "Clear", Tag = "clear field",
                        MinHeight = 24, MinWidth = 24, Width = 24, Height = 24, Padding = new Thickness(2),
                    };
                    EditorVisuals.WorkspaceGlyph(inlineClear, EditorVisuals.Clear, "");
                    AutomationProperties.SetName(inlineClear, "Clear " + name);
                    ToolTip.SetTip(inlineClear, "Clear " + name);
                    inlineClear.Click += (_, _) => _worker?.ClearField(field.Path);
                }

                var value = EditorVisuals.Ellipsis("");
                value.Margin = new Thickness(6, 0, 4, 0);
                var sourcePath = EditorVisuals.Details("");
                var copyPath = ReferenceCopyButton("Copy path", name, () => sourcePath.Text ?? "");
                var copyGuid = ReferenceCopyButton("Copy GUID", name, () => field.Present ? field.Text : "");
                copyGuid.IsEnabled = field.Present;
                var pathDetails = EditorVisuals.Columns("*,Auto", sourcePath, copyPath);
                pathDetails.Margin = new Thickness(0, 4, 0, 2);

                string refIcon = name == "Mesh" ? EditorVisuals.Cube :
                    name == "Material" ? EditorVisuals.Material : EditorVisuals.File;
                var wellCols = inlineClear is not null
                    ? EditorVisuals.Columns("Auto,*,Auto,Auto", EditorVisuals.WorkspaceIcon(refIcon, EditorVisuals.Muted, 14), value, choose, inlineClear)
                    : EditorVisuals.Columns("Auto,*,Auto", EditorVisuals.WorkspaceIcon(refIcon, EditorVisuals.Muted, 14), value, choose);
                var valueWell = new Border
                {
                    Height = 30,
                    Background = EditorVisuals.Inset,
                    BorderBrush = EditorVisuals.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 0, 3, 0),
                    Child = wellCols,
                };
                Grid.SetRow(valueWell, 1);
                Grid.SetColumnSpan(valueWell, 2);
                row.Children.Add(valueWell);

                Grid.SetRow(pathDetails, 2);
                Grid.SetColumnSpan(pathDetails, 2);
                row.Children.Add(pathDetails);

                Grid.SetRow(box, 3);
                Grid.SetColumn(box, 0);
                box.Margin = new Thickness(0, 2, 0, 0);
                Grid.SetRow(copyGuid, 3);
                Grid.SetColumn(copyGuid, 1);
                row.Children.Add(copyGuid);

                void ReferenceLabel()
                {
                    AssetSummary? asset = field.Value is PropertyValue v && v.TryGetAsset(out AssetGuid guid)
                        ? _assetBrowser.Items.FirstOrDefault(a => a.Guid == guid)
                        : null;
                    value.Text = asset is not null ? EditorVisuals.AssetName(asset) :
                        field.Present ? "Asset " + field.Text.Split('-')[0] : "(absent)";
                    ToolTip.SetTip(valueWell, asset is not null ? asset.Source + "\n" + field.Text : field.Text);
                    sourcePath.Text = asset?.Source ?? "";
                    pathDetails.IsVisible = referenceDetails!.IsChecked == true && asset is not null;
                    copyPath.IsEnabled = asset is not null;
                }

                _refreshReferenceLabels.Add(ReferenceLabel);
                void DetailsChanged()
                {
                    box.IsVisible = copyGuid.IsVisible = referenceDetails!.IsChecked == true;
                    ReferenceLabel();
                }

                referenceDetails!.IsCheckedChanged += (_, _) => DetailsChanged();
                DetailsChanged();
                AutomationProperties.SetName(box, name + " GUID");
            }
            void Commit()
            {
                if (box.IsReadOnly || !field.Editable || (box.Text ?? "") == original) return;
                original = box.Text ?? "";
                if (ReferenceEquals(_sceneInput?.Box, box)) _sceneInput = null;
                if (_worker is { } worker)
                {
                    ++_pendingSceneFieldEdits;
                    long lifetime = worker.MeshDocumentLifetime;
                    worker.CommitField(field.Path, original, () =>
                    {
                        if (ReferenceEquals(_worker, worker) && lifetime == worker.MeshDocumentLifetime && _pendingSceneFieldEdits > 0)
                            --_pendingSceneFieldEdits;
                    });
                }
                ShowDocumentState(_documentState);
            }
            box.KeyDown += (_, e) =>
            {
                if (box.IsReadOnly) return;
                if (e.Key == Key.Enter) Commit();
                if (e.Key == Key.Escape) box.Text = original;
            };
            box.LostFocus += (_, _) =>
            {
                if (MovingFocusToNavigation()) return;
                DeferInspectorBlur(box, () =>
                {
                    Commit();
                    if (_inspectorDeferred is InspectorSnapshot waiting) BuildInspector(waiting);
                });
            };
            if (vector)
            {
                var axisColors = new[] { EditorVisuals.AxisX, EditorVisuals.AxisY, EditorVisuals.AxisZ };
                var axisLetters = new[] { "X", "Y", "Z" };
                var valueLabels = new TextBlock[3];
                var axisCells = new Border[3];
                for (int i = 0; i < 3; ++i)
                {
                    var barStrip = new Border
                    {
                        Width = 2,
                        Background = axisColors[i],
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Stretch,
                    };
                    var letter = new TextBlock
                    {
                        Text = axisLetters[i],
                        FontSize = 10,
                        FontWeight = FontWeight.Bold,
                        Foreground = axisColors[i],
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 0, 0),
                    };
                    var tag = new Border
                    {
                        Width = 16,
                        Background = Brushes.Transparent,
                        BorderBrush = EditorVisuals.Line,
                        BorderThickness = new Thickness(0, 0, 1, 0),
                        Cursor = field.Editable ? new Cursor(StandardCursorType.SizeWestEast) : new Cursor(StandardCursorType.Arrow),
                        Child = new Grid { Children = { barStrip, letter } },
                    };
                    AutomationProperties.SetName(tag, $"{name} {axisLetters[i]} scrub");
                    ToolTip.SetTip(tag, field.Editable ? $"Drag to scrub {axisLetters[i]} (Shift: fine, Ctrl: snap)" : axisLetters[i]);
                    var valText = new TextBlock
                    {
                        FontSize = 12.5,
                        Foreground = EditorVisuals.Ink,
                        TextAlignment = TextAlignment.Right,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(2, 0, 6, 0),
                    };
                    valueLabels[i] = valText;
                    var cell = new Border
                    {
                        Height = 26,
                        Background = EditorVisuals.Inset,
                        BorderBrush = EditorVisuals.Line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        ClipToBounds = true,
                        Cursor = new Cursor(StandardCursorType.Ibeam),
                        Child = EditorVisuals.Columns("Auto,*", tag, valText),
                    };
                    int axisIndex = i;
                    tag.PointerPressed += (_, e) =>
                    {
                        var props = e.GetCurrentPoint(tag).Properties;
                        if (props.IsRightButtonPressed && _axisScrub is { Scrub.IsDragging: true })
                        {
                            CancelAxisScrub();
                            e.Handled = true;
                            return;
                        }
                        if (!props.IsLeftButtonPressed) return;
                        if (!field.Editable || PlaytestActive || _leaveInProgress || _recoveryDecision ||
                            CurrentSceneInput() is not null || HasActiveSingleGizmo || _groupGrab is not null ||
                            sourceSubject is not EntityGuid subject ||
                            CurrentInspectorTransform(_inspectorShown) is not LocalTransform startLocal)
                        {
                            box.Focus();
                            box.SelectAll();
                            e.Handled = true;
                            return;
                        }
                        var scrub = new TransformAxisScrub(field.Path, axisIndex, startLocal, e.GetPosition(this).X);
                        e.Pointer.Capture(tag);
                        void DisplayVec(Vector3 vec)
                        {
                            string formatted = InspectorModel.FormatVec3(vec);
                            var formattedAxes = WorkspacePresentation.FormatVectorAxes(formatted);
                            for (int k = 0; k < 3; ++k)
                            {
                                valueLabels[k].Text = formattedAxes[k].Display;
                                ToolTip.SetTip(axisCells[k], $"{axisLetters[k]}: {formattedAxes[k].Full}");
                            }
                            ToolTip.SetTip(box, formatted);
                        }
                        void CommitScrub()
                        {
                            box.Text = InspectorModel.FormatVec3(scrub.CurrentVector);
                            Commit();
                        }
                        _axisScrub = new ActiveAxisScrub(subject, scrub, tag, e.Pointer, DisplayVec, CommitScrub);
                        e.Handled = true;
                    };
                    tag.PointerMoved += (_, e) =>
                    {
                        if (_axisScrub is not { } active || !ReferenceEquals(active.TagControl, tag)) return;
                        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                        {
                            CancelAxisScrub();
                            e.Handled = true;
                            return;
                        }
                        bool fine = (e.KeyModifiers & KeyModifiers.Shift) != 0;
                        bool snap = (e.KeyModifiers & KeyModifiers.Control) != 0;
                        var update = active.Scrub.Update(e.GetPosition(this).X, fine, snap, _snapSettings);
                        if (active.Scrub.IsDragging)
                        {
                            active.Display(update.Vector);
                            if (update.Activated || update.Changed)
                                _worker?.PreviewLocalTransform(active.Subject, update.Local, _meshDocumentLifetime);
                        }
                        e.Handled = true;
                    };
                    tag.PointerReleased += (_, e) =>
                    {
                        if (_axisScrub is not { } active || !ReferenceEquals(active.TagControl, tag)) return;
                        e.Handled = true;
                        _axisScrub = null;
                        active.Pointer?.Capture(null);
                        if (!active.Scrub.IsDragging)
                        {
                            box.Focus();
                            box.SelectAll();
                            if (_inspectorDeferred is InspectorSnapshot pendingClick) BuildInspector(pendingClick);
                            return;
                        }
                        if (active.Scrub.HasChangedFromStart)
                        {
                            _worker?.CancelLocalTransformPreview(restore: false);
                            active.CommitText();
                        }
                        else
                        {
                            active.Display(active.Scrub.StartVector);
                            _worker?.CancelLocalTransformPreview(restore: true);
                        }
                        if (_inspectorDeferred is InspectorSnapshot deferred) BuildInspector(deferred);
                    };
                    tag.PointerCaptureLost += (_, _) =>
                    {
                        if (_axisScrub is { } active && ReferenceEquals(active.TagControl, tag)) CancelAxisScrub();
                    };
                    cell.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;
                        box.Focus();
                        box.SelectAll();
                        e.Handled = true;
                    };
                    axisCells[i] = cell;
                }
                var summary = EditorVisuals.Columns("*,*,*", axisCells);
                summary.ColumnSpacing = 4;
                void ShowVector()
                {
                    string text = InspectorModel.TryParse(field, box.Text ?? "", out PropertyValue value, out _)
                        ? InspectorModel.Format(field, value) : field.Text;
                    var axes = WorkspacePresentation.FormatVectorAxes(text);
                    for (int axis = 0; axis < 3; ++axis)
                    {
                        valueLabels[axis].Text = axes[axis].Display;
                        ToolTip.SetTip(axisCells[axis], $"{axisLetters[axis]}: {axes[axis].Full}");
                    }
                    ToolTip.SetTip(box, text);
                    summary.IsVisible = !box.IsFocused;
                    box.Opacity = box.IsFocused ? 1 : 0;
                }

                box.GotFocus += (_, _) => ShowVector();
                box.LostFocus += (_, _) => ShowVector();
                ShowVector();
                var layer = new Grid { Children = { box, summary } };
                editor = layer;
            }
            else if (InspectorColor.IsColorField(field))
            {
                AutomationProperties.SetName(box, name);
                Vector3 ReadColor() => InspectorModel.TryParse(field, box.Text ?? "", out PropertyValue pv, out _) &&
                    pv.TryGetVec3(out Vector3 vec)
                    ? vec
                    : field.Value is PropertyValue fv && fv.TryGetVec3(out Vector3 fallback) ? fallback : Vector3.One;

                var swatch = new Button
                {
                    MinWidth = 24, Width = 24, MinHeight = 24, Height = 24,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    BorderBrush = EditorVisuals.LineStrong,
                    IsEnabled = field.Editable,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(swatch, name + " color swatch");
                void SyncSwatch()
                {
                    Vector3 lin = ReadColor();
                    var (r, g, b) = InspectorColor.ToPreviewSrgb(lin);
                    swatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    ToolTip.SetTip(swatch, $"{name}: {InspectorColor.ToHex(lin)} (click to edit)");
                }
                SyncSwatch();
                box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) SyncSwatch(); };

                var previewBar = new Border
                {
                    Height = 28,
                    CornerRadius = new CornerRadius(5),
                    BorderThickness = new Thickness(1),
                    BorderBrush = EditorVisuals.LineStrong,
                };
                var hdrNote = EditorVisuals.Secondary("HDR (>1.0) values shown clamped in sliders");
                hdrNote.FontSize = 11;
                hdrNote.IsVisible = false;

                Slider MakeSlider(string channel) => new()
                {
                    Minimum = 0.0, Maximum = 1.0, SmallChange = 0.01, LargeChange = 0.1,
                    VerticalAlignment = VerticalAlignment.Center,
                    [AutomationProperties.NameProperty] = $"{name} {channel} slider",
                };
                var sliderR = MakeSlider("R");
                var sliderG = MakeSlider("G");
                var sliderB = MakeSlider("B");
                var readR = EditorVisuals.Details("1.000");
                var readG = EditorVisuals.Details("1.000");
                var readB = EditorVisuals.Details("1.000");
                readR.Width = readG.Width = readB.Width = 42;
                readR.TextAlignment = readG.TextAlignment = readB.TextAlignment = TextAlignment.Right;

                var hexBox = new TextBox { MaxLength = 7, MinWidth = 90 };
                hexBox.Classes.Add("workspace-input");
                AutomationProperties.SetName(hexBox, name + " hex");
                var hexError = EditorVisuals.Secondary("");
                hexError.Foreground = EditorVisuals.Error;
                hexError.FontSize = 11;
                hexError.IsVisible = false;

                var cancelBtn = new Button { Content = "Cancel" };
                cancelBtn.Classes.Add("workspace-command");
                var applyBtn = new Button { Content = "Apply" };
                applyBtn.Classes.Add("workspace-command");
                applyBtn.Classes.Add("workspace-primary");
                AutomationProperties.SetName(applyBtn, "Apply " + name + " color");

                Grid SliderRow(string ch, IBrush accent, Slider slider, TextBlock readout)
                {
                    var lbl = new TextBlock
                    {
                        Text = ch, FontWeight = FontWeight.SemiBold, Foreground = accent,
                        Width = 14, VerticalAlignment = VerticalAlignment.Center,
                    };
                    var g = EditorVisuals.Columns("Auto,*,Auto", lbl, slider, readout);
                    g.ColumnSpacing = 6;
                    return g;
                }

                var hexRow = EditorVisuals.Columns("36,*", EditorVisuals.Secondary("Hex"), hexBox);
                hexRow.ColumnSpacing = 6;
                var buttons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 6,
                    Children = { cancelBtn, applyBtn },
                };
                var pickerBody = EditorVisuals.Stack(6,
                    previewBar,
                    hdrNote,
                    SliderRow("R", EditorVisuals.AxisX, sliderR, readR),
                    SliderRow("G", EditorVisuals.AxisY, sliderG, readG),
                    SliderRow("B", EditorVisuals.AxisZ, sliderB, readB),
                    hexRow,
                    hexError,
                    buttons);
                pickerBody.Width = 232;

                var colorFlyout = new Flyout { Content = pickerBody, Placement = PlacementMode.BottomEdgeAlignedRight };
                Vector3 draftColor = Vector3.One;
                bool syncingPicker = false;

                void RefreshPreviewAndHex(bool updateHex)
                {
                    var (r, g, b) = InspectorColor.ToPreviewSrgb(draftColor);
                    previewBar.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
                    readR.Text = draftColor.X.ToString("0.000", CultureInfo.InvariantCulture);
                    readG.Text = draftColor.Y.ToString("0.000", CultureInfo.InvariantCulture);
                    readB.Text = draftColor.Z.ToString("0.000", CultureInfo.InvariantCulture);
                    if (updateHex) hexBox.Text = InspectorColor.ToHex(draftColor);
                    hexError.IsVisible = false;
                    applyBtn.IsEnabled = field.Editable;
                }

                void OnSliderChanged()
                {
                    if (syncingPicker) return;
                    syncingPicker = true;
                    try
                    {
                        draftColor = new Vector3((float)sliderR.Value, (float)sliderG.Value, (float)sliderB.Value);
                        RefreshPreviewAndHex(updateHex: true);
                    }
                    finally { syncingPicker = false; }
                }

                sliderR.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                sliderG.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                sliderB.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty) OnSliderChanged(); };
                hexBox.PropertyChanged += (_, e) =>
                {
                    if (e.Property != TextBox.TextProperty || syncingPicker) return;
                    syncingPicker = true;
                    try
                    {
                        if (InspectorColor.TryParseHex(hexBox.Text, out Vector3 parsed))
                        {
                            draftColor = parsed;
                            sliderR.Value = Math.Clamp(parsed.X, 0.0, 1.0);
                            sliderG.Value = Math.Clamp(parsed.Y, 0.0, 1.0);
                            sliderB.Value = Math.Clamp(parsed.Z, 0.0, 1.0);
                            RefreshPreviewAndHex(updateHex: false);
                        }
                        else
                        {
                            hexError.Text = "Enter #RRGGBB";
                            hexError.IsVisible = true;
                            applyBtn.IsEnabled = false;
                        }
                    }
                    finally { syncingPicker = false; }
                };

                colorFlyout.Opening += (_, _) =>
                {
                    if (!field.Editable || PlaytestActive || _leaveInProgress || _recoveryDecision ||
                        CurrentSceneInput() is not null || _axisScrub is not null)
                    {
                        Dispatcher.UIThread.Post(colorFlyout.Hide);
                        return;
                    }
                    _activeInspectorFlyout = colorFlyout;
                    syncingPicker = true;
                    try
                    {
                        Vector3 current = ReadColor();
                        hdrNote.IsVisible = InspectorColor.HasHdrComponents(current);
                        draftColor = new Vector3(
                            Math.Clamp(current.X, 0.0f, 1.0f),
                            Math.Clamp(current.Y, 0.0f, 1.0f),
                            Math.Clamp(current.Z, 0.0f, 1.0f));
                        sliderR.Value = draftColor.X;
                        sliderG.Value = draftColor.Y;
                        sliderB.Value = draftColor.Z;
                        RefreshPreviewAndHex(updateHex: true);
                    }
                    finally { syncingPicker = false; }
                };
                colorFlyout.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeInspectorFlyout, colorFlyout)) _activeInspectorFlyout = null;
                };
                cancelBtn.Click += (_, _) => colorFlyout.Hide();
                applyBtn.Click += (_, _) =>
                {
                    colorFlyout.Hide();
                    box.Text = InspectorColor.FormatLinearVec3(draftColor);
                    Commit();
                };
                swatch.Flyout = colorFlyout;

                var colorGrid = EditorVisuals.Columns("*,Auto", box, swatch);
                colorGrid.ColumnSpacing = 6;
                editor = colorGrid;
            }
            else editor = box;
        }
        if (!vector && AutomationProperties.GetName(editor) is null)
            AutomationProperties.SetName(editor, name);
        if (isAssetRef)
        {
            Grid.SetColumn(editor, 0);
            row.Children.Add(editor);
        }
        else
        {
            Grid.SetColumn(editor, 1);
            row.Children.Add(editor);
            if (field.Optional && field.Present && field.Editable)
            {
                var clear = new Button { Content = "Clear", Tag = "clear field" };
                AutomationProperties.SetName(clear, "Clear " + name);
                clear.Click += (_, _) => _worker?.ClearField(field.Path);
                Grid.SetColumn(clear, 2);
                row.Children.Add(clear);
            }
        }
        var drop = _inspectorShown?.AssetDropFields.FirstOrDefault(target =>
            target.Field.Address.Component == field.Component && target.Field.Address.Field == field.Field.Id);
        if (drop is not null)
        {
            var outline = new Border { BorderBrush = EditorVisuals.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), IsHitTestVisible = false };
            outline.ZIndex = 1;
            Grid.SetColumnSpan(outline, row.ColumnDefinitions.Count);
            Grid.SetRowSpan(outline, row.RowDefinitions.Count);
            row.Children.Add(outline);
            row.Background = Brushes.Transparent;
            ConfigureAssetDropTarget(row, outline, drop);
        }
        return row;
    }

    private Button ReferenceCopyButton(string label, string field, Func<string> value)
    {
        var button = new Button { Content = label, Margin = new Thickness(4, 0, 0, 0) };
        button.Classes.Add("workspace-command");
        button.Classes.Add("workspace-copy");
        AutomationProperties.SetName(button, label + " for " + field);
        button.AddHandler(PointerPressedEvent, (_, _) =>
        {
            _navigationToolbarPointer = true;
            Dispatcher.UIThread.Post(() => _navigationToolbarPointer = false, DispatcherPriority.Input);
        }, RoutingStrategies.Tunnel);
        button.Click += async (_, _) =>
        {
            string text = value();
            if (text.Length != 0 && Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        };
        return button;
    }

    private Control BuildHierarchyFilters()
    {
        _hierarchySearch.Classes.Add("workspace-search-inner");
        AutomationProperties.SetName(_hierarchySearch, "Search by name");
        AutomationProperties.SetName(_clearHierarchyFilter, "Clear filters");
        ToolTip.SetTip(_clearHierarchyFilter, "Clear filters");
        AutomationProperties.SetName(_hierarchyComponent, "Filter by component");
        AutomationProperties.SetName(_hierarchyLight, "Filter by light type");
        _hierarchyComponent.ItemTemplate = new FuncDataTemplate<HierarchyComponent>((item, _) =>
        {
            var label = EditorVisuals.Ellipsis(item?.Label ?? "");
            ToolTip.SetTip(label, item?.Label);
            return label;
        });
        _hierarchyComponent.ItemsSource = new[] { AllHierarchyComponents };
        _hierarchyComponent.SelectedIndex = 0;
        _hierarchySearch.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty) ApplyHierarchyFilters();
        };
        _hierarchyComponent.SelectionChanged += (_, _) => ApplyHierarchyFilters();
        _hierarchyLight.ItemsSource = new LightFilterChoice[]
        {
            new(null, "Light filter off"), new(HierarchyLightKind.All, "All lights"),
            new(HierarchyLightKind.Directional, "Directional lights"), new(HierarchyLightKind.Point, "Point lights")
        };
        _hierarchyLight.SelectedIndex = 0;
        _hierarchyLight.SelectionChanged += (_, _) => ApplyHierarchyFilters();
        _selectMatchingLights.Click += (_, _) => SelectMatchingLights();
        _hierarchyLightNote.TextWrapping = TextWrapping.Wrap;
        _clearHierarchyFilter.Click += (_, _) =>
        {
            ClearHierarchyFilters();
            _hierarchySearch.Focus();
        };
        _locateHierarchySelection.Click += (_, _) =>
        {
            CloseWorkspaceMenus();
            LocateHierarchySelection();
        };
        _hierarchyFilterStatus.TextWrapping = TextWrapping.Wrap;
        _hierarchyFilterStatus.Margin = new Thickness(8, 0, 8, 4);
        _hiddenBatchStatus.TextWrapping = TextWrapping.Wrap;
        foreach (Control control in new Control[] { _gizmoMode, _gizmoSnap, _destroy, _pickUp, _moveHere, _toRoot, _moveUp, _moveDown })
            ToolTip.SetShowOnDisabled(control, true);

        var filterPanel = EditorVisuals.Stack(6,
            EditorVisuals.Secondary("Component"), _hierarchyComponent,
            EditorVisuals.Secondary("Lights"), _hierarchyLight,
            _selectMatchingLights, _hierarchyLightNote,
            EditorVisuals.Columns("*,Auto", _locateHierarchySelection, _clearHierarchyFilter));
        filterPanel.MinWidth = 236;
        filterPanel.MaxWidth = 260;
        _locateHierarchySelection.HorizontalAlignment = HorizontalAlignment.Stretch;
        _locateHierarchySelection.Margin = new Thickness(0, 0, 6, 0);

        var filterPopup = new Flyout { Content = filterPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
        _hierarchyFilterDot.HorizontalAlignment = HorizontalAlignment.Right;
        _hierarchyFilterDot.VerticalAlignment = VerticalAlignment.Top;
        _hierarchyFilterDot.Margin = new Thickness(0, 2, 2, 0);
        _hierarchyFilterDot.IsVisible = false;
        var filterIconGrid = new Grid
        {
            Width = 20, Height = 20,
            Children = { EditorVisuals.WorkspaceIcon(EditorVisuals.Filter, null, 14), _hierarchyFilterDot },
        };
        _hierarchyFilterButton = new Button
        {
            Content = filterIconGrid,
            Flyout = filterPopup,
            MinHeight = 24, MinWidth = 24, Width = 24, Height = 24,
            Padding = new Thickness(0),
        };
        _hierarchyFilterButton.Classes.Add("workspace-command");
        AutomationProperties.SetName(_hierarchyFilterButton, "Filters");
        ToolTip.SetTip(_hierarchyFilterButton, "Filters");
        _workspaceMenus.Add((_hierarchyFilterButton, filterPopup));
        WireWorkspaceMenu(_hierarchyFilterButton, filterPopup, filterPanel);

        var searchIcon = EditorVisuals.WorkspaceIcon(EditorVisuals.Search, EditorVisuals.Subtle, 14);
        searchIcon.Margin = new Thickness(0, 0, 4, 0);
        var searchShell = new Border
        {
            Height = 30,
            Margin = new Thickness(8, 8, 8, 6),
            Padding = new Thickness(8, 0, 3, 0),
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = EditorVisuals.Columns("Auto,*,Auto", searchIcon, _hierarchySearch, _hierarchyFilterButton),
        };
        _hierarchySearch.GotFocus += (_, _) => searchShell.BorderBrush = EditorVisuals.AccentFill;
        _hierarchySearch.LostFocus += (_, _) => searchShell.BorderBrush = EditorVisuals.Line;
        UpdateHierarchyFilterStatus();
        return EditorVisuals.Stack(0, searchShell, _hierarchyChips, _hierarchyFilterStatus, _selectionHistoryStatus);
    }

    private bool HasHiddenSelection() =>
        _hierarchyFilter.Active && _selection.Nodes.Any(node => !_hierarchyProjection.Visible(node));

    private Border MakeFilterChip(string label, string removeName, Action onRemove)
    {
        var remove = new Button
        {
            Content = "×",
            MinHeight = 16, MinWidth = 16, Width = 16, Height = 16,
            Padding = new Thickness(0),
            FontSize = 11,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = EditorVisuals.Accent,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        AutomationProperties.SetName(remove, removeName);
        ToolTip.SetTip(remove, removeName);
        remove.Click += (_, _) => onRemove();
        var text = new TextBlock
        {
            Text = label, FontSize = 11.5, Foreground = EditorVisuals.Accent,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        return new Border
        {
            Height = 22,
            Background = EditorVisuals.AccentSoft,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 0, 4, 0),
            Margin = new Thickness(0, 0, 6, 4),
            Child = WorkspaceRow(text, remove),
        };
    }

    private void RebuildHierarchyChips()
    {
        _hierarchyChips.Children.Clear();
        if (_hierarchyFilter.Name.Length > 0)
            _hierarchyChips.Children.Add(MakeFilterChip($"Name: {_hierarchyFilter.Name}", "Remove name filter",
                () => _hierarchySearch.Text = ""));
        if (_hierarchyFilter.Component is not null && _hierarchyComponent.SelectedItem is HierarchyComponent comp)
            _hierarchyChips.Children.Add(MakeFilterChip(comp.Label, "Remove component filter",
                () => _hierarchyComponent.SelectedIndex = 0));
        if (_hierarchyFilter.Light is not null && _hierarchyLight.SelectedItem is LightFilterChoice light)
            _hierarchyChips.Children.Add(MakeFilterChip(light.Label, "Remove light filter",
                () => _hierarchyLight.SelectedIndex = 0));
        bool any = _hierarchyChips.Children.Count > 0;
        _hierarchyChips.IsVisible = any;
        _hierarchyFilterDot.IsVisible = _hierarchyFilter.Component is not null || _hierarchyFilter.Light is not null;
        _hierarchyFilterButton?.Classes.Set("workspace-toggle-active", _hierarchyFilterDot.IsVisible);
    }

    private void UpdateHierarchyFilterStatus()
    {
        int total = _selection.Nodes.Count;
        int hidden = _hierarchyFilter.Active ? _selection.Nodes.Count(node => !_hierarchyProjection.Visible(node)) : 0;
        bool filteringLights = _hierarchyFilter.Light is not null;
        bool incompleteLights = filteringLights && (!_hierarchyHasLightMetadata || !_hierarchyProjection.LightKindsComplete);
        string selText = (total == 0 ? "No selection" : $"{total} selected") + (hidden > 0 ? $" · {hidden} hidden" : "");
        _hierarchyHeaderCount.Text = selText;
        if (_hierarchyHeader is not null) AutomationProperties.SetName(_hierarchyHeader, "Hierarchy, " + selText);
        _hierarchyFilterStatus.Text = selText;
        if (_hierarchyFilter.Active)
        {
            string matches = incompleteLights ? $"Light types incomplete · {_hierarchyProjection.MatchCount} known matches" :
                _hierarchyProjection.MatchCount switch
            {
                0 => "No matching nodes",
                1 => "1 match",
                _ => $"{_hierarchyProjection.MatchCount} matches"
            };
            _hierarchyFilterStatus.Text = matches + " · " + _hierarchyFilterStatus.Text;
        }
        if (_hierarchyRevealFeedback is { } feedback)
            _hierarchyFilterStatus.Text += "\n" + feedback;
        _hierarchyFilterStatus.IsVisible = _hierarchyFilter.Active || _hierarchyRevealFeedback is not null || hidden > 0;
        RebuildHierarchyChips();
        _clearHierarchyFilter.IsEnabled = _hierarchyFilter.Active || !string.IsNullOrEmpty(_hierarchySearch.Text);
        _locateHierarchySelection.IsEnabled = !_referenceSessionFailed &&
            _hierarchyRows.Any(row => _selection.Nodes.Contains(row.Node));
        _selectMatchingLights.IsVisible = _hierarchyLightNote.IsVisible = filteringLights;
        _selectMatchingLights.IsEnabled = filteringLights && !_referenceSessionFailed && _worker is not null &&
            (incompleteLights || _hierarchyProjection.MatchingLights.Count > 0);
    }

    private string? LightSelectionRefusal() => GroupEditRefusal() ??
        (_leaveArmed || _recoveryDecision || _alignmentId is not null || _pickedUp is not null
            ? "Finish the current action first." : null);

    private void SelectMatchingLights()
    {
        if (!_selectMatchingLights.IsEnabled || _worker is not { } worker) return;
        if (LightSelectionRefusal() is { } protectedAction)
        {
            _hierarchyFilterStatus.Text = protectedAction;
            return;
        }

        var filter = _hierarchyFilter;
        var matches = _hierarchyProjection.MatchingLights;
        if (matches.Count > Doc.RequireDocumentRevision.MaxWrites)
        {
            _hierarchyFilterStatus.Text = $"Select up to {Doc.RequireDocumentRevision.MaxWrites} lights. Narrow the filter and try again.";
            return;
        }
        ulong selection = _selection.Generation;
        long request = ++_lightSelectionRequest;
        worker.SelectMatchingLights(filter, matches, selection, (current, notice) =>
        {
            if (_shuttingDown || !ReferenceEquals(_worker, worker) || request != _lightSelectionRequest) return;
            if (!current || !ReferenceEquals(filter, _hierarchyFilter) || selection != _selection.Generation ||
                LightSelectionRefusal() is not null || !_hierarchyProjection.SameMatchingLights(matches))
            {
                _hierarchyFilterStatus.Text = notice.Length > 0 ? notice :
                    "The matches, selection or active edit changed. Review the matches and try again.";
                return;
            }
            if (!_selection.Set(matches.Select(row => row.Node).ToArray())) return;
            ++_pickRequest;
            PublishSelection(scroll: false);
        });
    }

    private void AddInspectorStructureButton(Button button)
    {
        _inspectorStructureButtons.Add(button);
        button.IsEnabled = !_hierarchyFilter.Active;
        ToolTip.SetShowOnDisabled(button, true);
        ToolTip.SetTip(button, _hierarchyFilter.Active ? FilteredStructureReason : null);
    }

    private ScrollViewer? HierarchyScroll() => _entities.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private HierarchyScrollAnchor? CurrentHierarchyAnchor()
    {
        if (HierarchyScroll() is not { } scroll) return null;
        var top = _entities.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(item => item.DataContext is HierarchyRow)
            .Select(item => (Row: (HierarchyRow)item.DataContext!, Y: item.TranslatePoint(default, scroll)?.Y, item.Bounds.Height))
            .Where(item => item.Y is double y && y + item.Height > 0 && y < scroll.Viewport.Height)
            .OrderBy(item => item.Y).FirstOrDefault().Row;
        return top is null ? null : new HierarchyScrollAnchor(_hierarchyProjection.Rows, top);
    }

    private void ProjectHierarchy(HierarchyScrollAnchor? anchor = null, HierarchyRow? reveal = null)
    {
        long intent = ++_hierarchyScrollIntent;
        _hierarchyProjection = _hierarchyFilter.Project(_hierarchyRows);
        _hierarchyBranches = _hierarchyProjection.Rows.Select(row => row.Parent).OfType<EntityGuid>().ToHashSet();
        _hierarchyPathRows = _hierarchyRows.ToDictionary(row => row.Node);
        RefreshInspectorParentPath();
        _syncingSelection = true;
        try
        {
            _entities.ItemsSource = _hierarchyProjection.Rows;
            SyncHierarchySelection(scroll: false);
        }
        finally { _syncingSelection = false; }
        if (HasHiddenSelection() && _groupGrab is not null) CancelGroupGesture();
        UpdateHierarchyActions();
        HierarchyRow? target = reveal ?? anchor?.Restore(_hierarchyProjection.Rows);
        if (target is not null) ScheduleHierarchyScroll(target, intent, reveal is not null);
    }

    private void ScheduleHierarchyScroll(HierarchyRow target, long intent, bool focus,
        Func<bool>? stillCurrent = null, Action<ListBoxItem>? onRealized = null)
    {
        ulong selection = _selection.Generation;
        // Layout can realize a different set of rows after changing ItemsSource.
        Dispatcher.UIThread.Post(() =>
        {
            if (intent != _hierarchyScrollIntent || (focus && selection != _selection.Generation) ||
                stillCurrent?.Invoke() == false || !_hierarchyProjection.Rows.Any(row => ReferenceEquals(row, target))) return;
            if (focus && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control current &&
                !ReferenceEquals(current, _locateHierarchySelection) && !ReferenceEquals(current, _entities) &&
                HierarchyItem(current) is null) return;
            _entities.ScrollIntoView(target);
            _entities.UpdateLayout();
            if (_entities.ContainerFromItem(target) is not ListBoxItem item || stillCurrent?.Invoke() == false) return;
            if (focus) item.Focus();
            else if (onRealized is not null) onRealized(item);
            else if (HierarchyScroll() is { } scroll && item.TranslatePoint(default, scroll) is Point point)
                scroll.Offset = new Avalonia.Vector(scroll.Offset.X, scroll.Offset.Y + point.Y);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyHierarchyFilters(HierarchyRow? reveal = null)
    {
        if (_updatingHierarchyControls) return;
        var filter = new HierarchyFilter(_hierarchySearch.Text, (_hierarchyComponent.SelectedItem as HierarchyComponent)?.Id,
            (_hierarchyLight.SelectedItem as LightFilterChoice)?.Kind);
        if (_hierarchyFilter.EquivalentTo(filter))
        {
            UpdateHierarchyFilterStatus();
            if (reveal is not null) ScheduleHierarchyScroll(reveal, ++_hierarchyScrollIntent, focus: true);
            return;
        }
        HierarchyScrollAnchor? anchor = CurrentHierarchyAnchor();
        if (!_hierarchyFilter.Active && filter.Active) _hierarchyBeforeFilter = anchor;
        if (_hierarchyFilter.Active && !filter.Active)
        {
            anchor = _hierarchyBeforeFilter;
            _hierarchyBeforeFilter = null;
        }
        _hierarchyFilter = filter;
        _hierarchyRevealFeedback = null;
        _worker?.SetHierarchyFilter(filter);
        if (_alignmentId is not null && HasHiddenSelection())
            CancelAlignment("The selected object is hidden. Clear the filter before aligning.");
        if ((_pickedUp ?? _hierarchyDrag?.Source) is { } source) _worker?.CancelReparent(source);
        _pickedUp = null;
        _hierarchyPress = null;
        _hierarchyDrag = null;
        _hierarchyDropPointer = null;
        ClearHierarchyDropFeedback();
        if (!_reparentPending && !_siblingMovePending) ShowReparentState("");
        ProjectHierarchy(anchor, reveal);
    }

    private void ClearHierarchyFilters(HierarchyRow? reveal = null)
    {
        _updatingHierarchyControls = true;
        try
        {
            _hierarchySearch.Text = "";
            _hierarchyComponent.SelectedIndex = 0;
            _hierarchyLight.SelectedIndex = 0;
        }
        finally { _updatingHierarchyControls = false; }
        ApplyHierarchyFilters(reveal);
    }

    private void LocateHierarchySelection()
    {
        if (!_locateHierarchySelection.IsEnabled || _hierarchyProjection.Locate(_hierarchyRows, _selection.Nodes) is not { } row) return;
        _locateHierarchySelection.Focus();
        if (HasHiddenSelection()) ClearHierarchyFilters(row);
        else ScheduleHierarchyScroll(row, ++_hierarchyScrollIntent, focus: true);
    }

    private void ResetHierarchyView()
    {
        ResetSelectionHistory();
        ++_hierarchyRevealRequest;
        _hierarchyRevealFeedback = null;
        _hierarchyResultPopup?.Hide();
        _revealedHierarchy = null;
        _hierarchyBeforeFilter = null;
        _hierarchyViewGeneration = null;
        _hierarchyViewLightRevision = 0;
        _hierarchyHasLightMetadata = false;
        ++_lightSelectionRequest;
        _hierarchyRows = Array.Empty<HierarchyRow>();
        _hierarchyAnchor = null;
        _hierarchyFocusNode = null;
        _updatingHierarchyControls = true;
        try { _hierarchyComponent.ItemsSource = new[] { AllHierarchyComponents }; }
        finally { _updatingHierarchyControls = false; }
        ClearHierarchyFilters();
        ProjectHierarchy();
    }

    private void OnHierarchyChanged(HierarchySnapshot snapshot)
    {
        if (_hierarchyViewGeneration is ulong generation && snapshot.Generation < generation) return;
        _markers = snapshot.Markers;
        if (_hierarchyViewGeneration == snapshot.Generation && _hierarchyViewLightRevision == snapshot.LightRevision) return;
        ClearHierarchyDropFeedback();
        HierarchyScrollAnchor? anchor = CurrentHierarchyAnchor();
        _hierarchyViewGeneration = snapshot.Generation;
        _hierarchyViewLightRevision = snapshot.LightRevision;
        _hierarchyHasLightMetadata = snapshot.HasLightMetadata;
        _hierarchyRows = snapshot.Rows;
        var options = snapshot.Components.Prepend(AllHierarchyComponents).ToArray();
        if (_hierarchyComponent.ItemsSource?.OfType<HierarchyComponent>().SequenceEqual(options) != true)
        {
            _updatingHierarchyControls = true;
            try
            {
                _hierarchyComponent.ItemsSource = options;
                _hierarchyComponent.SelectedItem = options.FirstOrDefault(option => option.Id == _hierarchyFilter.Component) ?? options[0];
            }
            finally { _updatingHierarchyControls = false; }
            ApplyHierarchyFilters();
        }
        ProjectHierarchy(anchor);
    }

    // The UI thread's responsiveness (P5 U2, input-queue coupling): the gaps between 16 ms timer ticks.
    private void OnUiTick()
    {
        long now = Stopwatch.GetTimestamp();
        if (!PlaytestActive && !_leaveInProgress && !_recoveryDecision && _viewportNav.IsFlyActive &&
            (_navigationReady || _navigationPending))
        {
            double dt = _lastFlyTick == 0 ? 0.016 : Stopwatch.GetElapsedTime(_lastFlyTick, now).TotalSeconds;
            _lastFlyTick = now;
            if (_viewportNav.FlyTick(dt, NavigationSpeed) is ViewportMotion fly)
                MoveViewport(fly, now, keepFeedback: true);
        }
        double gap = Stopwatch.GetElapsedTime(_lastUiTick, now).TotalMilliseconds;
        _uiGaps.Add(gap);
        if (_scene is not null) _recorder?.UiGap(now, gap);  // from the connection on: startup is not idle
        _lastUiTick = now;
        if (Stopwatch.GetElapsedTime(_uiWindowStart, now).TotalSeconds < 2.0) return;
        _uiWindowStart = now;
        FrameTimes gaps = FrameSampler.Summarize(_uiGaps, 0);
        _uiGaps.Clear();
        _uiLine = string.Format(CultureInfo.InvariantCulture, "UI tick gaps (2 s): p95 {0:F1} ms, max {1:F1} ms", gaps.P95Ms, gaps.MaxMs);
        _log.Write(string.Format(CultureInfo.InvariantCulture, "ui ticks {0} p95 {1:F1} ms max {2:F1} ms", gaps.Frames, gaps.P95Ms, gaps.MaxMs));
        UpdateStatus();
    }

    private void ShowRecovery(RecoveryObservation view)
    {
        _recoveryView = view;
        if (_recoveryUnknown) return;
        var status = view.Status;
        var pending = status?.Copy is { Pending: true };
        _reviewRecovery.Content = "Review Recovery Copy";
        _reviewRecovery.IsVisible = pending;
        _recoveryLine.Text = pending ? "An earlier recovery copy awaits a decision. New edits cannot replace it."
            : status?.Capture switch
            {
                Doc.RecoveryCapture.Writing => status.ProtectedRevision is ulong saved
                    ? $"Writing recovery copy · revision {saved} protected" : "Writing recovery copy",
                Doc.RecoveryCapture.Failed => status.ProtectedRevision is ulong durable
                    ? $"Recovery write failed · revision {durable} protected" : "Recovery copy unavailable: storage or file error.",
                Doc.RecoveryCapture.Unavailable => "Recovery storage unavailable on this Runtime.",
                _ => status?.ProtectedRevision is ulong revision ? $"Recovery copy protects revision {revision}"
                    : view.Refusal == Doc.RecoveryError.Unsupported ? "Recovery copies are unsupported on this Runtime." : "",
            };
        if (pending) Dispatcher.UIThread.Post(async () => await ReviewRecovery(automatic: true));
    }

    private async Task ReviewRecovery(bool automatic = false)
    {
        if (_leaveInProgress || _recoveryDecision || _shuttingDown || _savedAttempts.Busy || _referenceBusy ||
            _materialWindow is not null || _worker is not { LeaveEditingAvailable: true } worker ||
            _recoveryView is not { Document: { } document, Status.Copy: { Pending: true } copy } ||
            document.Token != _documentState.State?.Token) return;
        if (CurrentSceneInput() is not null || _batchDraft is not null || HasActiveSingleGizmo || _groupGrab is not null)
        {
            if (!automatic) _recoveryLine.Text = "Finish or cancel the active scene edit before reviewing recovery.";
            return;
        }
        if (automatic && _offeredRecovery == (document.Token.DocumentId, copy.Id)) return;
        _offeredRecovery = (document.Token.DocumentId, copy.Id);
        CancelViewportNavigation();
        _recoveryDecision = true;
        _pendingInspectorBlur = null;
        _assetDrag?.Cancel();
        var origin = FocusManager?.GetFocusedElement() as Control;
        var content = Content as Control;
        var lifetime = worker.MeshDocumentLifetime;
        bool Current() => ReferenceEquals(worker, _worker) && !_shuttingDown;
        bool SameDocument() => Current() && lifetime == worker.MeshDocumentLifetime &&
            _documentState.State?.Token == document.Token;
        try
        {
            var dialog = new SceneRecoveryWindow(document, copy, () => SameDocument()
                ? worker.PreviewRecovery(document.Token, copy.Id)
                : Task.FromResult(new RecoveryObservation(Refusal: Doc.RecoveryError.StaleDocument)));
            _recoveryWindow = dialog;
            var choice = await dialog.ShowDialog<RecoveryChoice>(this);
            if (choice == RecoveryChoice.Later || !Current()) return;
            if (!SameDocument())
            {
                _recoveryLine.Text = "The document changed. Review the current recovery copy before choosing again.";
                return;
            }
            _recoveryLine.Text = "Settling the recovery decision…";
            _reviewRecovery.IsEnabled = false;
            if (content is not null) content.IsEnabled = false;
            var result = await worker.ResolveRecovery(document, copy.Id, choice == RecoveryChoice.Restore);
            if (!Current()) return;
            if (result.Receipt is not null)
            {
                _recoveryLine.Text = choice == RecoveryChoice.Restore
                    ? "Recovery restored. Use Apply or Save explicitly."
                    : "Recovery copy discarded. Reopen from Source if the official file changed after this document opened.";
                _reviewRecovery.IsVisible = false;
                _editLine.Text = _recoveryLine.Text;
            }
            else
            {
                _recoveryUnknown = result.Unknown;
                _reviewRecovery.IsVisible = true;
                _reviewRecovery.Content = result.Unknown ? "Check Original Recovery" : "Review Recovery Copy";
                _recoveryLine.Text = result.Diagnostic ?? $"Recovery refused ({result.Refusal}). Review the current document and copy.";
            }
        }
        finally
        {
            _recoveryWindow = null;
            _recoveryDecision = false;
            _reviewRecovery.IsEnabled = true;
            if (content is not null) content.IsEnabled = true;
            if (Current() && origin is { IsEffectivelyEnabled: true } && TopLevel.GetTopLevel(origin) == this) origin.Focus();
            if (Current() && _savedWorkspace is not null) UpdateSavedSceneButtons();
        }
    }

    private void ShowDocumentState(DocumentObservation state)
    {
        UpdateWorkspaceReset();
        RefreshGroupAsset();
        var previous = _documentState;
        _documentState = state;
        ObserveBookmarkDocument(previous, state);
        ObserveSceneStatistics();
        UpdateViewportNavigationActions();
        bool draft = _sceneInput is not null || _batchDraft is not null || _postProcessingDraft is not null ||
            _leaveInput is not null && !_leaveInputStale;
        bool dirty = state.State?.Dirty == true;
        if (_activeSavedScene is null && _options.Scene is null &&
            SceneNameFromSource(state.State?.Source) is { } resolvedName && resolvedName != _sceneDisplayName)
        {
            _sceneDisplayName = resolvedName;
            Title = "Atlantis Editor · " + _sceneDisplayName;
            ShowWorkspaceSceneName(_sceneDisplayName);
            _activeWorkspaceScene.Text = "Current scene: " + _sceneDisplayName;
        }
        UpdateTitleDirtyIndicator(dirty);
        _statusDirtyDot.IsVisible = dirty || draft || _draftProtection.Stale is not null || _postProcessingStale is not null;
        _documentLine.Text = state.Title + (draft ? " · Unsubmitted input" : "") +
            (_draftProtection.Stale is not null || _postProcessingStale is not null ? " · Stale input" : "");
        ToolTip.SetTip(_documentLine, state.State?.Source ?? state.Diagnostic);
        _reopen.Content = state.State is null && state.Diagnostic is null && state.Availability == DocumentAvailability.Known
            ? "Open Source" : "Reopen from Source";
        _reopen.IsEnabled = !_leaveInProgress && state.Availability == DocumentAvailability.Known &&
            state.Diagnostic is null && _worker?.LeaveEditingAvailable == true;
        ToolTip.SetTip(_reopen, state.Availability == DocumentAvailability.Legacy ? state.Diagnostic : "Ctrl+Shift+R");
        if (_savedWorkspace is not null) UpdateSavedSceneButtons();
    }

    private static string InitialSceneDisplayName(EditorOptions options)
    {
        if (!string.IsNullOrEmpty(options.Scene)) return options.Scene;
        if (options.SceneGuid is { Length: > 0 } guid)
            return guid.Length >= 8 ? guid[..8] : guid;
        return "integrated_showcase_demo";
    }

    private static string? SceneNameFromSource(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;
        string file = Path.GetFileName(sourcePath);
        string? parent = Path.GetFileName(Path.GetDirectoryName(sourcePath));
        if (string.Equals(file, "scene.scene.txt", StringComparison.OrdinalIgnoreCase) &&
            parent is { Length: > 5 } && parent.StartsWith("save_", StringComparison.Ordinal))
            return parent[5..];
        if (file.EndsWith(".scene.txt", StringComparison.OrdinalIgnoreCase) && file.Length > ".scene.txt".Length)
            return file[..^".scene.txt".Length];
        return Path.GetFileNameWithoutExtension(file) is { Length: > 0 } stem ? stem : null;
    }

    private SceneInput CaptureInput(TextBox box, string key, TypeId? component, FieldId? field, string text) =>
        new(box, new DocumentDraft(key, text, _selection.Nodes.ToArray(), component, field), box.CaretIndex,
            box.SelectionStart, box.SelectionEnd);

    private SceneInput? CurrentSceneInput()
    {
        if (PostProcessingInput() is { } postProcessing) return postProcessing;
        if (_batchDraft is { } batch && batch.Text != batch.Field.Field.Text &&
            _batchInputs.TryGetValue(batch.Field.Field.Path, out var box))
        {
            var field = batch.Field.Field;
            return CaptureInput(box, field.Path, field.Component, field.Field.Id, batch.Text);
        }
        return _sceneInput;
    }

    private void TrackSceneInput(TextBox box, string key, TypeId? component, FieldId? field, Func<string> baseline)
    {
        box.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || box.IsReadOnly || _leaveInProgress ||
                (!box.IsFocused && _sceneInput?.Box != box)) return;
            string text = box.Text ?? "";
            _sceneInput = text == baseline() ? null : CaptureInput(box, key, component, field, text);
            if (_sceneInput is not null)
            {
                CancelAlignment("Finish the current draft before aligning.");
                _assetDrag?.Cancel();
            }
            ShowDocumentState(_documentState);
        };
    }

    private void DeferInspectorBlur(TextBox box, Action settle)
    {
        if (PlaytestActive || _leaveArmed || _leaveInProgress || _recoveryDecision || _shuttingDown) return;
        void SettleIfCurrent()
        {
            if (PlaytestActive || _leaveArmed || _leaveInProgress || _recoveryDecision || _shuttingDown || !IsActive ||
                (_reopen.IsFocused || _reviewRecovery.IsFocused || _resetWorkspaceLayout.IsFocused ||
                    _toolbarResetLayout.IsFocused ||
                    _selectionBack.IsFocused || _selectionForward.IsFocused || _boxSelect.IsFocused ||
                    _namedSelectionsAction.IsFocused || _savedOpenHere.IsFocused || _play.IsFocused) && _sceneInput?.Box == box) return;
            if (TopLevel.GetTopLevel(box) != this) return;
            if (ReferenceEquals(_sceneInput?.Box, box)) _sceneInput = null;
            settle();
            ShowDocumentState(_documentState);
        }
        // An ordinary focus destination settles this before its action. An
        // ambiguous native blur waits for the Closing route to claim the draft.
        Action pending = SettleIfCurrent;
        _pendingInspectorBlur = pending;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_pendingInspectorBlur, pending)) SettleInspectorBlur();
        }, DispatcherPriority.Background);
    }

    private void SettleInspectorBlur()
    {
        var pending = _pendingInspectorBlur;
        _pendingInspectorBlur = null;
        pending?.Invoke();
    }

    private void ObserveDraftChanges(IReadOnlyList<Doc.Event> events)
    {
        var input = _leaveInProgress ? (_leaveInputStale ? null : _leaveInput) : CurrentSceneInput();
        if (input is not null && input.Box == _postProcessingDraftBox)
        {
            if (events.Any(e => e is not Doc.Applied))
                ShowPostProcessing(null, "The document changed. Review the active camera before editing.");
            return;
        }
        if (input is null || !_draftProtection.Observe(input.Draft, events)) return;
        _invalidatedInput = input.Box;
        input.Box.IsReadOnly = true;
        _pendingInspectorBlur = null;
        _sceneInput = null;
        _batchDraft = null;
        if (_leaveInput is not null) _leaveInputStale = true;
        _leaveDialog?.ShowDraft(LeaveDraftSummary());
        ShowDocumentState(_documentState);
    }

    private string? LeaveDraftSummary()
    {
        string? stale = _draftProtection.Stale is { } copy ? $"Stale input (copy only) · {copy.Key}\n{copy.Text}" : null;
        if (_postProcessingStale is { } postProcessing)
        {
            string text = $"Stale input (copy only) · {postProcessing.View.Label} · {postProcessing.Input.Field.Path}\n{postProcessing.Text}";
            stale = stale is null ? text : stale + "\n\n" + text;
        }
        if (_leaveInputStale || _leaveInput is not { } active) return stale;
        string current = $"Unsubmitted input · {active.Draft.Key}\n{active.Draft.Text}";
        return stale is null ? current : stale + "\n\n" + current;
    }

    private async Task AskToLeave(bool reopen, SceneSwitchIntent? transfer = null,
        Func<EditorWorker, Task<bool>>? onRenderDocRestart = null)
    {
        if (_leaveInProgress || _recoveryDecision || _shuttingDown || (_savedAttempts.Busy && transfer is null)) return;
        _leaveArmed = false;
        _assetDrag?.Cancel();
        _leaveInProgress = true;
        _pendingInspectorBlur = null;
        var worker = _worker;
        var originalFocus = FocusManager?.GetFocusedElement();
        _leaveInput = CurrentSceneInput();
        if (_leaveInput is { } input)
            _leaveInput = input with { Caret = input.Box.CaretIndex, Start = input.Box.SelectionStart, End = input.Box.SelectionEnd };
        _leaveInputStale = false;
        if (_groupGrab is not null) CancelGroupGesture();
        if (HasActiveSingleGizmo)
        {
            worker?.CancelGizmoForLeave();
            _gizmoGrab = null;
            _gizmoPlaneGrab = null;
        }
        CancelViewportNavigation();
        var content = Content as Control;
        if (content is not null) content.IsEnabled = false;
        ShowDocumentState(_documentState);
        DocumentLeaveWindow? dialog = null;
        Task? dialogExit = null;
        bool closed = false, reopened = false, switched = false, mustConfirm = false, savedForSwitch = false;
        bool unknown = false, checkedUnknown = false;
        Doc.DocumentState? attempted = null;
        bool attemptedSave = false;
        string? notice = null;

        bool Current() => !_shuttingDown && ReferenceEquals(_worker, worker);
        async Task<DocumentObservation> Read()
        {
            if (worker is null) return _documentState;
            return worker.LeaveEditingAvailable ? await worker.ReviewDocument() : await worker.CheckOriginalDocument();
        }

        try
        {
            var reviewed = await Read();
            while (Current())
            {
                if (reopen && reviewed.Availability == DocumentAvailability.Legacy) break;
                bool prompt = mustConfirm || _postProcessingStale is not null ||
                    _draftProtection.RequiresConfirmation(reviewed, _leaveInput is not null && !_leaveInputStale);
                var choice = LeaveChoice.Discard;
                if (prompt)
                {
                    if (dialog is null)
                    {
                        dialog = new DocumentLeaveWindow(reopen, transfer?.Identity.Name);
                        _leaveDialog = dialog;
                        dialogExit = dialog.ShowDialog(this);
                    }
                    bool unavailable = reviewed.Availability != DocumentAvailability.Known;
                    bool live = worker?.LeaveEditingAvailable == true;
                    bool canWrite = live && (!unknown || checkedUnknown);
                    bool canContinue = !unavailable && (reopen ? reviewed.State is not null && canWrite : !unknown || checkedUnknown);
                    if (transfer is not null) canContinue &= live && reviewed.Diagnostic is null;
                    bool anyway = transfer is null && onRenderDocRestart is null && !reopen && (unavailable || unknown && !live && !checkedUnknown);
                    string consequence = transfer is not null
                        ? "The current scene stays open until " + transfer.Identity.Name + " is ready."
                        : onRenderDocRestart is not null
                            ? "Restarting the Runtime with RenderDoc enabled replaces the running session."
                            : reopen ? "Reopen replaces the current document and clears its undo history."
                            : _options.AttachSession is null ? "Closing stops this Editor’s Runtime."
                            : "Closing leaves the attached Runtime and shared document running.";
                    string summary = (reviewed.State?.Source is string source ? source + "\n" : "") + reviewed.Title + "\n" + consequence;
                    choice = await dialog.Ask(summary, notice ?? reviewed.Diagnostic, LeaveDraftSummary(),
                        canWrite && reviewed.Writable && reviewed.State?.Dirty == true, canContinue,
                        worker is not null, reopen, anyway, switching: transfer is not null);
                    if (!Current() || choice == LeaveChoice.Cancel)
                    {
                        if (transfer is not null) _savedOpenResult.Text = savedForSwitch ? "Saved the original scene. Switch canceled." : "Switch canceled.";
                        break;
                    }
                    if (choice == LeaveChoice.Check)
                    {
                        reviewed = await Read();
                        checkedUnknown = reviewed.Availability == DocumentAvailability.Known;
                        if (unknown && attempted is { } target && checkedUnknown)
                        {
                            notice = attemptedSave && reviewed.ProvesSaved(target.Token)
                                ? "The reviewed content is saved. Confirm again to continue."
                                : !attemptedSave && reviewed.State is { } opened && opened.Token.DocumentId != target.Token.DocumentId
                                    ? "The document was replaced. Confirm again against the current document."
                                    : "The previous operation remains unconfirmed. Review the current state before continuing.";
                        }
                        else notice = reviewed.Diagnostic;
                        continue;
                    }
                }

                var latest = await Read();
                if (!Current()) break;
                if (transfer is not null ? latest != reviewed : !latest.Matches(reviewed))
                {
                    reviewed = latest;
                    mustConfirm = true;
                    checkedUnknown = false;
                    notice = "The document changed. Review the current state and choose again.";
                    continue;
                }
                if (choice == LeaveChoice.CloseAnyway)
                {
                    closed = true;
                    break;
                }

                if (choice == LeaveChoice.Save)
                {
                    if (worker is null || latest.State is not { } target) break;
                    var save = await worker.SaveOrReopen(target, saving: true);
                    if (!Current()) break;
                    if (save.State is null)
                    {
                        (unknown, checkedUnknown, attempted, attemptedSave) = (save.Unknown, false, target, true);
                        notice = save.Diagnostic ?? "Save refused: " + save.Refusal;
                        reviewed = await Read();
                        mustConfirm = true;
                        continue;
                    }
                    reviewed = new(DocumentAvailability.Known, save.State);
                    savedForSwitch = transfer is not null;
                    if (!reopen)
                    {
                        latest = await Read();
                        if (!Current()) break;
                        if (transfer is not null ? latest != reviewed : !latest.Matches(reviewed))
                        {
                            reviewed = latest;
                            notice = "Saved the reviewed changes. The document changed before closing.";
                            mustConfirm = true;
                            continue;
                        }
                    }
                }

                if (transfer is not null)
                {
                    if (worker is null || reviewed.Availability != DocumentAvailability.Known || reviewed.Diagnostic is not null) break;
                    if (dialog is null)
                    {
                        dialog = new DocumentLeaveWindow(reopen: false, transfer.Identity.Name);
                        _leaveDialog = dialog;
                        dialogExit = dialog.ShowDialog(this);
                    }
                    switched = await SwitchAfterLeave(transfer, worker, reviewed, dialog, savedForSwitch);
                    break;
                }
                if (onRenderDocRestart is not null)
                {
                    if (worker is null) break;
                    dialog?.Finish();
                    if (dialogExit is not null)
                    {
                        await dialogExit;
                        dialogExit = null;
                        dialog = null;
                    }
                    switched = await onRenderDocRestart(worker);
                    break;
                }
                if (!reopen)
                {
                    closed = true;
                    break;
                }
                if (worker is null || reviewed.Availability != DocumentAvailability.Known || reviewed.Diagnostic is not null) break;
                var reopenTarget = reviewed.State;
                var open = await worker.SaveOrReopen(reopenTarget, saving: false);
                if (!Current()) break;
                if (open.State is not null)
                {
                    reopened = true;
                    SetSelection(null, false);
                    _editLine.Text = "Reopened " + open.State.Source;
                    break;
                }
                (unknown, checkedUnknown, attempted, attemptedSave) = (open.Unknown, false, reopenTarget, false);
                notice = (choice == LeaveChoice.Save ? "Saved the reviewed changes. " : "") +
                    (open.Diagnostic ?? "Reopen refused: " + open.Refusal);
                reviewed = await Read();
                mustConfirm = true;
            }
        }
        finally
        {
            _leaveDialog = null;
            dialog?.Finish();
            if (!closed && !reopened && !switched && dialogExit is not null) await dialogExit;
            if (content is not null) content.IsEnabled = true;
            var captured = _leaveInput;
            var batchDeferred = _leaveBatchDeferred;
            _leaveBatchDeferred = null;
            _leaveInput = null;
            if (!closed && !reopened && !switched && !_leaveInputStale && captured is { } valid &&
                TopLevel.GetTopLevel(valid.Box) == this && valid.Box.IsEnabled)
            {
                Activate();
                valid.Box.Text = valid.Draft.Text;
                valid.Box.Focus();
                valid.Box.CaretIndex = valid.Caret;
                valid.Box.SelectionStart = valid.Start;
                valid.Box.SelectionEnd = valid.End;
            }
            else if (!closed && !reopened && !switched && !_leaveInputStale && originalFocus is Control control &&
                control.IsEnabled && TopLevel.GetTopLevel(control) == this)
                control.Focus();
            else if (!closed && !reopened && !switched) _save.Focus();
            if (closed || reopened || switched)
            {
                _draftProtection.ConfirmLeave();
                ClearPostProcessingInput();
                _sceneInput = null;
                _batchDraft = null;
            }
            if (!closed && !reopened && !switched && (_leaveInputStale || captured is null) && batchDeferred is not null)
                OnBatchInspectorChanged(batchDeferred);
            _leaveInProgress = false;
            if (!closed)
            {
                ShowDocumentState(_documentState);
                if (reopened || switched) Dispatcher.UIThread.Post(async () => await ReviewRecovery(automatic: true));
            }
        }
        if (!closed || !Current()) return;
        _leaveCloseApproved = true;
        Close();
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
        _bistroLayoutTimer.Stop();
        _bistroCompare?.Close();
        _assetBrowser.CancelPendingDependents();
        EndPreviewSession();
        _uiTicker.Stop();
        _texturePoll.Stop();
        _materialPoll.Stop(); _materialWindow?.Close(); _materialWindow = null;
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
