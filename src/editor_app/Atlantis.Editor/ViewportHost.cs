// Spec 0064 Phase 1 (Plan 0064 P4; ADR-0126 V-a): the Viewport pane -- an
// Avalonia NativeControlHost whose native control is the editor's
// ViewportWindow, the Runtime's --parent-window.
using System;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;

namespace Atlantis.Editor;

public sealed class ViewportHost : NativeControlHost
{
    private ViewportWindow? _container;
    private ViewportWindow? _staged;
    public ViewportWindow? Window { get; private set; }

    /// <summary>Raised once the host window exists (its handle is the Runtime's parent).</summary>
    public event Action<ViewportWindow>? WindowCreated;

    /// <summary>Raised when Avalonia destroys the host window (the Runtime's child goes with it).</summary>
    public event Action? WindowDestroyed;

    internal void SetPhysicalSize((int Width, int Height)? extent, double scaling)
    {
        Width = extent?.Width / scaling ?? double.NaN;
        Height = extent?.Height / scaling ?? double.NaN;
        HorizontalAlignment = extent is null ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        VerticalAlignment = extent is null ? VerticalAlignment.Stretch : VerticalAlignment.Center;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsWindows()) return base.CreateNativeControlCore(parent);
        var container = _container = ViewportWindow.Create(parent.Handle);
        Window = ViewportWindow.Create(container.Handle);
        container.Resized += (width, height) =>
        {
            Window?.Resize(width, height);
            _staged?.Resize(width, height);
        };
        WindowCreated?.Invoke(Window);
        return new PlatformHandle(container.Handle, "HWND");
    }

    internal ViewportWindow Stage()
    {
        if (_container is not { } container || _staged is not null)
            throw new InvalidOperationException("The viewport cannot stage another Runtime.");
        return _staged = ViewportWindow.Create(container.Handle, visible: false);
    }

    internal bool IsStaged(ViewportWindow window) => ReferenceEquals(_staged, window) && window.Handle != IntPtr.Zero;

    internal void CancelStage(ViewportWindow window)
    {
        if (!ReferenceEquals(_staged, window)) return;
        _staged = null;
        window.Dispose();
    }

    internal ViewportWindow Promote(ViewportWindow staged)
    {
        if (!IsStaged(staged) || Window is not { } prior || !staged.RuntimeChildIsHosted())
            throw new InvalidOperationException("The staged window is no longer ready.");
        prior.Show(false);
        Window = staged;
        _staged = null;
        staged.Show(true);
        return prior;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_container is { } container && control.Handle == container.Handle)
        {
            _staged?.Dispose();
            _staged = null;
            Window?.Dispose();
            Window = null;
            container.Dispose();
            _container = null;
            WindowDestroyed?.Invoke();
            return;
        }
        base.DestroyNativeControlCore(control);
    }
}
