using System;
using System.Runtime.InteropServices;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;

// Only this owned popup is layered. Native mouse capture stays with the Runtime child.
internal sealed class ViewportMarqueePreview : IDisposable
{
    private const string WindowClass = "AtlantisViewportMarqueePreview";
    private const uint LayeredTransparentOwnerPopup = 0x080800a0;
    private const uint Popup = 0x80000000;
    private const uint NoActivateShow = 0x0050;
    private const uint Alpha = 2;
    private const int RegionDifference = 4;
    private static readonly WindowProc Procedure = DefWindowProcW;
    private static bool s_registered;
    private nint _window;

    internal nint Handle => _window;

    internal bool Show(nint owner, ViewportWindow viewport, ViewportMarquee box)
    {
        if (owner == 0 || !box.HasArea) return false;
        if (_window == 0)
        {
            var module = GetModuleHandleW(null);
            if (!s_registered)
            {
                var registration = new WindowClassDefinition
                {
                    Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
                    Module = module, Background = GetSysColorBrush(13), ClassName = WindowClass,
                };
                if (RegisterClassW(ref registration) == 0) return false;
                s_registered = true;
            }
            _window = CreateWindowExW(LayeredTransparentOwnerPopup, WindowClass, "", Popup,
                0, 0, 1, 1, owner, 0, module, 0);
            if (_window == 0 || !SetLayeredWindowAttributes(_window, 0, 255, Alpha)) return false;
        }

        int width = box.Right - box.Left + 1, height = box.Bottom - box.Top + 1;
        nint border = CreateRectRgn(0, 0, width, height);
        if (border == 0) return false;
        if (width > 4 && height > 4)
        {
            nint inside = CreateRectRgn(2, 2, width - 2, height - 2);
            bool combined = inside != 0 && CombineRgn(border, border, inside, RegionDifference) != 0;
            if (inside != 0) DeleteObject(inside);
            if (!combined) { DeleteObject(border); return false; }
        }
        if (SetWindowRgn(_window, border, true) == 0)
        {
            DeleteObject(border);
            return false;
        }
        var (left, top, _, _) = viewport.ScreenRect();
        return SetWindowPos(_window, 0, left + box.Left, top + box.Top, width, height, NoActivateShow);
    }

    public void Dispose()
    {
        if (_window != 0) DestroyWindow(_window);
        _window = 0;
    }

    private delegate nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassDefinition
    {
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Module, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll")] private static extern nint GetSysColorBrush(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WindowClassDefinition definition);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint extended, string type, string title,
        uint style, int x, int y, int width, int height, nint owner, nint menu, nint module, nint data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint window, uint color, byte opacity, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint result, nint left, nint right, int mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
