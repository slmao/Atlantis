// Spec 0064 Phase 1 (Plan 0064 P4; ADR-0126 D1/D4 route R-a; Plan 0064 J5):
// the Viewport's host window -- an editor-owned Win32 child window inside
// Avalonia's NativeControlHost. Its handle is atlantis_runtime's
// --parent-window: the Runtime creates its own child window inside it, and
// in child-window mode re-posts pointer, wheel and key messages to it (route
// R-a), which this window's procedure turns into events. The editor sizes the
// Runtime's child with SetWindowPos (asynchronously: the Runtime's thread may
// be inside a 130 ms Bistro frame). user32 calls on the editor's own windows
// and the hosted child only -- no engine code is called.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

public enum ViewportPointer
{
    Move,
    LeftDown,
    LeftUp,
    RightDown,
    RightUp,
    MiddleDown,
    MiddleUp,
}

/// <summary>A forwarded pointer message, in the host window's client pixels, with its arrival time.</summary>
public readonly record struct ViewportPointerEvent(ViewportPointer Kind, int X, int Y, bool Alt, bool Shift, long ArrivalTicks)
{
    public bool Control { get; init; }
}

public sealed class ViewportWindow : IDisposable
{
    private const string ClassName = "AtlantisEditorViewportHost";
    private static WndProc? s_wndProc;  // kept alive for the class's lifetime
    private static bool s_registered;
    private static readonly System.Collections.Generic.Dictionary<IntPtr, ViewportWindow> s_windows = new();

    private ViewportWindow(IntPtr handle) => Handle = handle;

    public IntPtr Handle { get; private set; }

    /// <summary>The Runtime's child window, once the session file names it.</summary>
    public IntPtr RuntimeChild { get; set; }

    public int Width { get; private set; }
    public int Height { get; private set; }

    public event Action<int, int>? Resized;
    public event Action<ViewportPointerEvent>? Pointer;
    public event Action? CaptureLost;
    public event Action<int, long>? Wheel;          // notches x 120 (WHEEL_DELTA), arrival ticks
    public event Action<int, bool, long>? Key;      // virtual key, down, arrival ticks
    public event Action<char>? Character;

    internal bool InputEnabled { get; set; } = true;

    public static ViewportWindow Create(IntPtr parent, bool visible = true)
    {
        Register();
        GetClientRect(parent, out RECT rect);
        IntPtr hwnd = CreateWindowExW(0, ClassName, "", WS_CHILD | (visible ? WS_VISIBLE : 0) | WS_CLIPCHILDREN | WS_CLIPSIBLINGS, 0, 0,
                                      Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top), parent,
                                      IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx (viewport host)");
        var window = new ViewportWindow(hwnd) { InputEnabled = visible };
        s_windows[hwnd] = window;
        GetClientRect(hwnd, out RECT client);
        window.Width = client.Right - client.Left;
        window.Height = client.Bottom - client.Top;
        return window;
    }

    /// <summary>Sizes the Runtime's child to this window's client area, without waiting for the Runtime's thread.</summary>
    public void FitRuntimeChild()
    {
        if (RuntimeChild == IntPtr.Zero || !IsWindow(RuntimeChild)) return;
        SetWindowPos(RuntimeChild, IntPtr.Zero, 0, 0, Math.Max(1, Width), Math.Max(1, Height),
                     SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
    }

    /// <summary>Plan 0066 M1: this window's client area in screen pixels (the input driver's target).</summary>
    public (int Left, int Top, int Width, int Height) ScreenRect()
    {
        var origin = new POINT();
        ClientToScreen(Handle, ref origin);
        return (origin.X, origin.Y, Width, Height);
    }

    /// <summary>Whether the Runtime's child is a child of this window (WS_CHILD, parented here).</summary>
    public bool RuntimeChildIsHosted() =>
        RuntimeChild != IntPtr.Zero && IsWindow(RuntimeChild) && GetParent(RuntimeChild) == Handle &&
        (GetWindowLongPtrW(RuntimeChild, GWL_STYLE).ToInt64() & WS_CHILD) != 0;

    internal bool RuntimeChildHasExtent(int width, int height) =>
        RuntimeChildIsHosted() && GetClientRect(RuntimeChild, out RECT client) &&
        client.Right - client.Left == width && client.Bottom - client.Top == height;

    internal bool BindOwnedRuntimeChild(ulong child, int pid)
    {
        var handle = new IntPtr(unchecked((long)child));
        if (handle == IntPtr.Zero || Handle == IntPtr.Zero ||
            GetWindowThreadProcessId(handle, out uint owner) == 0 || owner != (uint)pid ||
            GetParent(handle) != Handle || (GetWindowLongPtrW(handle, GWL_STYLE).ToInt64() & WS_CHILD) == 0)
            return false;
        RuntimeChild = handle;
        FitRuntimeChild();
        return true;
    }

    internal void Resize(int width, int height) =>
        SetWindowPos(Handle, IntPtr.Zero, 0, 0, Math.Max(1, width), Math.Max(1, height), SWP_NOZORDER | SWP_NOACTIVATE);

    internal void Show(bool visible)
    {
        InputEnabled = visible;
        ShowWindow(Handle, visible ? 4 : 0); // SW_SHOWNOACTIVATE or SW_HIDE
    }

    internal void RequestRuntimeClose()
    {
        if (RuntimeChildIsHosted()) PostMessageW(RuntimeChild, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
    }

    private bool _playtestCapture;
    private bool _navigationCapture;

    internal bool HasPlaytestCapture => Handle != IntPtr.Zero && _playtestCapture && GetCapture() == Handle && GetFocus() == Handle;

    internal bool HasNavigationCapture => Handle != IntPtr.Zero && _navigationCapture && GetCapture() == Handle;

    internal void BeginNavigationCapture()
    {
        if (!InputEnabled || Handle == IntPtr.Zero || _playtestCapture) return;
        if (GetForegroundWindow() != GetAncestor(Handle, 2)) return;
        if (GetCapture() == IntPtr.Zero)
        {
            _navigationCapture = true;
            SetCapture(Handle);
            if (GetCapture() != Handle) _navigationCapture = false;
        }
    }

    internal void EndNavigationCapture()
    {
        bool had = _navigationCapture;
        _navigationCapture = false;
        if (had && Handle != IntPtr.Zero && !_playtestCapture && GetCapture() == Handle) ReleaseCapture();
    }

    internal static EditorShortcutModifiers CurrentModifiers()
    {
        var modifiers = EditorShortcutModifiers.None;
        if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) modifiers |= EditorShortcutModifiers.Control;
        if ((GetKeyState(VK_SHIFT) & 0x8000) != 0) modifiers |= EditorShortcutModifiers.Shift;
        if ((GetKeyState(VK_MENU) & 0x8000) != 0) modifiers |= EditorShortcutModifiers.Alt;
        return modifiers;
    }

    internal bool TakePlaytestCapture()
    {
        EndNavigationCapture();
        if (!InputEnabled || !RuntimeChildIsHosted() || Width < 2 || Height < 2 ||
            GetForegroundWindow() != GetAncestor(Handle, 2))
            return false;
        var input = new GUITHREADINFO { Size = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(0, ref input) || input.Capture != IntPtr.Zero) return false;
        SetFocus(Handle);
        if (GetFocus() != Handle) return false;
        _playtestCapture = true;
        SetCapture(Handle);
        if (HasPlaytestCapture && RecenterPlaytestPointer()) return true;
        ReleasePlaytestCapture();
        return false;
    }

    internal bool TryReadPlaytestDelta(out int dx, out int dy)
    {
        dx = dy = 0;
        if (!HasPlaytestCapture || !GetCursorPos(out POINT point) || !ScreenToClient(Handle, ref point))
            return false;
        dx = point.X - Width / 2;
        dy = point.Y - Height / 2;
        return true;
    }

    internal bool RecenterPlaytestPointer()
    {
        var point = new POINT { X = Width / 2, Y = Height / 2 };
        return HasPlaytestCapture && ClientToScreen(Handle, ref point) && SetCursorPos(point.X, point.Y);
    }

    internal void ReleasePlaytestCapture()
    {
        _playtestCapture = false;
        if (Handle != IntPtr.Zero && GetCapture() == Handle) ReleaseCapture();
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        EndNavigationCapture();
        ReleasePlaytestCapture();
        s_windows.Remove(Handle);
        if (IsWindow(Handle)) DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }

    private static void Register()
    {
        if (s_registered) return;
        s_wndProc = Procedure;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_wndProc),
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(IntPtr.Zero, IDC_ARROW),
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszClassName = ClassName,
        };
        if (RegisterClassExW(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx (viewport host)");
        s_registered = true;
    }

    private static IntPtr Procedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (!s_windows.TryGetValue(hwnd, out ViewportWindow? window)) return DefWindowProcW(hwnd, message, wParam, lParam);
        if (!window.InputEnabled &&
            (message is >= WM_MOUSEMOVE and <= 0x020E or >= WM_KEYDOWN and <= 0x0109 or WM_CAPTURECHANGED))
            return IntPtr.Zero;
        long now = Stopwatch.GetTimestamp();
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        bool alt = (GetKeyState(VK_MENU) & 0x8000) != 0;
        bool shift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
        bool control = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
        bool pointerControl = control || (wParam.ToInt64() & 0x0008) != 0;
        switch (message)
        {
            case WM_SIZE:
                window.Width = x & 0xFFFF;
                window.Height = y & 0xFFFF;
                window.FitRuntimeChild();
                window.Resized?.Invoke(window.Width, window.Height);
                return IntPtr.Zero;
            case WM_ERASEBKGND:
                return new IntPtr(1);
            case WM_MOUSEMOVE:
                window.Pointer?.Invoke(new(ViewportPointer.Move, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_LBUTTONDOWN:
                window.Pointer?.Invoke(new(ViewportPointer.LeftDown, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_LBUTTONUP:
                window.Pointer?.Invoke(new(ViewportPointer.LeftUp, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_RBUTTONDOWN:
                window.Pointer?.Invoke(new(ViewportPointer.RightDown, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                window.Pointer?.Invoke(new(ViewportPointer.RightUp, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_MBUTTONDOWN:
                window.Pointer?.Invoke(new(ViewportPointer.MiddleDown, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_MBUTTONUP:
                window.Pointer?.Invoke(new(ViewportPointer.MiddleUp, x, y, alt, shift, now) { Control = pointerControl });
                return IntPtr.Zero;
            case WM_CAPTURECHANGED:
                window._playtestCapture = false;
                window._navigationCapture = false;
                window.CaptureLost?.Invoke();
                return IntPtr.Zero;
            case 0x0008: // WM_KILLFOCUS
            case 0x001F: // WM_CANCELMODE
                if (GetCapture() == hwnd)
                {
                    window._playtestCapture = false;
                    window._navigationCapture = false;
                    window.CaptureLost?.Invoke();
                }
                break;
            case WM_MOUSEWHEEL:
                window.Wheel?.Invoke((short)((wParam.ToInt64() >> 16) & 0xFFFF), now);
                return IntPtr.Zero;
            case WM_SYSKEYDOWN when wParam.ToInt64() == 0x73 &&
                                      (lParam.ToInt64() & (1L << 29)) != 0 &&
                                      window.HasPlaytestCapture:
                // Native play focus would otherwise consume the window's close
                // shortcut. Send the editor through its normal Closing guard.
                PostMessageW(GetAncestor(hwnd, 2), 0x0010, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                window.Key?.Invoke((int)wParam.ToInt64(), true, now);
                return IntPtr.Zero;
            case WM_KEYUP:
            case WM_SYSKEYUP:
                window.Key?.Invoke((int)wParam.ToInt64(), false, now);
                return IntPtr.Zero;
            case WM_CHAR:
                window.Character?.Invoke((char)wParam.ToInt64());
                return IntPtr.Zero;
            case WM_DESTROY:
                s_windows.Remove(hwnd);
                break;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    // --- user32 / gdi32 / kernel32.

    private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public RECT CaretBounds;
    }

    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint CS_DBLCLKS = 0x0008;
    private const int GWL_STYLE = -16;
    private const int BLACK_BRUSH = 4;
    private static readonly IntPtr IDC_ARROW = new(32512);
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y,
                                                 int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr cursor);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);
}
