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
    public static readonly UiViewportPreset Narrow800 = new("800x600", 800f, 600f, SafeAreaInsets.Zero);
    public static readonly UiViewportPreset Hd720 = new("1280x720", 1280f, 720f, SafeAreaInsets.Zero);
    public static readonly UiViewportPreset Fhd1080 = new("1920x1080", 1920f, 1080f, SafeAreaInsets.Zero);
    public static readonly UiViewportPreset MobileSafe2340 = new("2340x1080 Safe", 2340f, 1080f, new SafeAreaInsets(60f, 0f, 60f, 24f));

    public static IReadOnlyList<UiViewportPreset> BuiltIn { get; } = new[] { Narrow800, Hd720, Fhd1080, MobileSafe2340 };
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
