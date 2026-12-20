using System.Collections.Generic;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Editor.Model.UiEditor;

public enum UiEditorMode : byte
{
    Edit = 0,
    InteractivePreview = 1,
}

public readonly record struct UiViewportPreset(string Name, float Width, float Height, SafeAreaInsets SafeArea)
{
    public static readonly UiViewportPreset Hd720 = new("1280x720", 1280f, 720f, SafeAreaInsets.Zero);
    public static readonly UiViewportPreset Fhd1080 = new("1920x1080", 1920f, 1080f, SafeAreaInsets.Zero);
    public static readonly UiViewportPreset MobileSafe2340 = new("2340x1080 Safe", 2340f, 1080f, new SafeAreaInsets(120f, 40f, 120f, 48f));

    public static IReadOnlyList<UiViewportPreset> BuiltIn { get; } = new[] { Hd720, Fhd1080, MobileSafe2340 };
}

// Preserves unsaved UI draft revision, selection, viewport, and history across isolated Playtest (Spec 0241 R4).
public sealed record UiEditorPlaytestSnapshot(
    string? DocumentId,
    ulong DraftRevision,
    string? SelectedNodeId,
    UiEditorMode Mode,
    UiViewportPreset ViewportPreset,
    bool ShowSafeAreaOverlay,
    bool SnapEnabled,
    bool HasUnsavedChanges);
