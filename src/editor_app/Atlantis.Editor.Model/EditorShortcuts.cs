using System;

namespace Atlantis.Editor.Model;

public enum EditorShortcutKey
{
    None,
    W,
    A,
    S,
    D,
    Q,
    E,
    R,
    X,
    V,
    F,
    K,
    Z,
    Y,
    Delete,
    F2,
    End,
    Escape,
    Shift,
}

[Flags]
public enum EditorShortcutModifiers
{
    None = 0,
    Control = 1 << 0,
    Shift = 1 << 1,
    Alt = 1 << 2,
}

public enum EditorShortcutCommand
{
    None,
    GizmoMove,
    GizmoRotate,
    GizmoScale,
    ToggleGizmoSpace,
    ToggleGizmoSnap,
    FocusSelection,
    Save,
    Duplicate,
    Delete,
    DropToSurface,
    Rename,
    Undo,
    Redo,
    Cancel,
    CommandPalette,
}

public readonly record struct EditorShortcutContext(
    bool PlaytestActive,
    bool ModalOrLeaveActive,
    bool MenuOpen,
    bool TextInputFocused,
    bool ActiveEditGesture,
    bool FlyNavigationActive);

/// <summary>
/// UI-free scene-editing shortcut resolver shared by Avalonia MainWindow and forwarded Win32 ViewportWindow keys
/// (Spec 0186 R2). Pure mapping only; every resolved command still passes through the Editor's existing guarded actions.
/// </summary>
public static class EditorShortcuts
{
    public static EditorShortcutKey FromWin32VirtualKey(int virtualKey) => virtualKey switch
    {
        0x57 => EditorShortcutKey.W,
        0x41 => EditorShortcutKey.A,
        0x53 => EditorShortcutKey.S,
        0x44 => EditorShortcutKey.D,
        0x51 => EditorShortcutKey.Q,
        0x45 => EditorShortcutKey.E,
        0x52 => EditorShortcutKey.R,
        0x58 => EditorShortcutKey.X,
        0x56 => EditorShortcutKey.V,
        0x46 => EditorShortcutKey.F,
        0x4B => EditorShortcutKey.K,
        0x5A => EditorShortcutKey.Z,
        0x59 => EditorShortcutKey.Y,
        0x2E => EditorShortcutKey.Delete,
        0x71 => EditorShortcutKey.F2,
        0x23 => EditorShortcutKey.End,
        0x1B => EditorShortcutKey.Escape,
        0x10 or 0xA0 or 0xA1 => EditorShortcutKey.Shift,
        _ => EditorShortcutKey.None,
    };

    public static ViewportFlyKeys ToFlyKey(EditorShortcutKey key) => key switch
    {
        EditorShortcutKey.W => ViewportFlyKeys.Forward,
        EditorShortcutKey.S => ViewportFlyKeys.Backward,
        EditorShortcutKey.A => ViewportFlyKeys.Left,
        EditorShortcutKey.D => ViewportFlyKeys.Right,
        EditorShortcutKey.E => ViewportFlyKeys.Up,
        EditorShortcutKey.Q => ViewportFlyKeys.Down,
        EditorShortcutKey.Shift => ViewportFlyKeys.Fast,
        _ => ViewportFlyKeys.None,
    };

    public static EditorShortcutCommand Resolve(
        EditorShortcutKey key,
        EditorShortcutModifiers modifiers,
        EditorShortcutContext context)
    {
        if (key == EditorShortcutKey.None || context.PlaytestActive || context.ModalOrLeaveActive || context.MenuOpen)
            return EditorShortcutCommand.None;

        if (key == EditorShortcutKey.Escape && modifiers == EditorShortcutModifiers.None)
            return context.TextInputFocused ? EditorShortcutCommand.None : EditorShortcutCommand.Cancel;

        if (key == EditorShortcutKey.S && modifiers == EditorShortcutModifiers.Control)
            return context.ActiveEditGesture ? EditorShortcutCommand.None : EditorShortcutCommand.Save;

        if (context.TextInputFocused || context.ActiveEditGesture)
            return EditorShortcutCommand.None;

        if ((modifiers & EditorShortcutModifiers.Alt) != 0)
            return EditorShortcutCommand.None;

        if ((modifiers & EditorShortcutModifiers.Control) != 0)
        {
            bool shift = (modifiers & EditorShortcutModifiers.Shift) != 0;
            return key switch
            {
                EditorShortcutKey.Z when !shift => EditorShortcutCommand.Undo,
                EditorShortcutKey.Z when shift => EditorShortcutCommand.Redo,
                EditorShortcutKey.Y when !shift => EditorShortcutCommand.Redo,
                EditorShortcutKey.D when !shift => EditorShortcutCommand.Duplicate,
                EditorShortcutKey.K when !shift => EditorShortcutCommand.CommandPalette,
                _ => EditorShortcutCommand.None,
            };
        }

        if (modifiers != EditorShortcutModifiers.None || context.FlyNavigationActive)
            return EditorShortcutCommand.None;

        return key switch
        {
            EditorShortcutKey.W => EditorShortcutCommand.GizmoMove,
            EditorShortcutKey.E => EditorShortcutCommand.GizmoRotate,
            EditorShortcutKey.R => EditorShortcutCommand.GizmoScale,
            EditorShortcutKey.X => EditorShortcutCommand.ToggleGizmoSpace,
            EditorShortcutKey.V => EditorShortcutCommand.ToggleGizmoSnap,
            EditorShortcutKey.F => EditorShortcutCommand.FocusSelection,
            EditorShortcutKey.Delete => EditorShortcutCommand.Delete,
            EditorShortcutKey.F2 => EditorShortcutCommand.Rename,
            EditorShortcutKey.End => EditorShortcutCommand.DropToSurface,
            _ => EditorShortcutCommand.None,
        };
    }
}
