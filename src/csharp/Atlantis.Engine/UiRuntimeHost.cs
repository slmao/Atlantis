using System;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Engine;

// Batched 2D UI rendering and safe-area surface exposed on IGameContext.Ui (Spec 0238 R3-R4).
public interface IUiView
{
    uint ViewportWidth { get; }
    uint ViewportHeight { get; }
    SafeAreaInsets SafeArea { get; }
    uint UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false);
    bool ReleaseTexture(uint handle);
    void Submit(UiBatchFrame frame);
    void Clear();
    void SetSafeAreaOverride(SafeAreaInsets? insets);
}

public sealed class EmptyUiView : IUiView
{
    public static readonly EmptyUiView Instance = new();
    private EmptyUiView() { }

    public uint ViewportWidth => 1280u;
    public uint ViewportHeight => 720u;
    public SafeAreaInsets SafeArea => SafeAreaInsets.Zero;
    public uint UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) => 0u;
    public bool ReleaseTexture(uint handle) => false;
    public void Submit(UiBatchFrame frame) { }
    public void Clear() { }
    public void SetSafeAreaOverride(SafeAreaInsets? insets) { }
}

// Zero-GPU batched UI recorder for ReplayRunner and headless verification (Spec 0238 R3).
public sealed class HeadlessUiView : IUiView
{
    private uint _nextHandle = 1u;

    public HeadlessUiView(uint viewportWidth = 1280u, uint viewportHeight = 720u, SafeAreaInsets safeArea = default)
    {
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
        SafeArea = safeArea;
    }

    public uint ViewportWidth { get; set; }
    public uint ViewportHeight { get; set; }
    public SafeAreaInsets SafeArea { get; private set; }
    public int LastVertexCount { get; private set; }
    public int LastIndexCount { get; private set; }
    public int LastBatchCount { get; private set; }
    public int SubmitCount { get; private set; }

    public uint UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false)
    {
        if (width == 0 || height == 0 || rgbaPixels.Length != (int)(width * height * 4u))
            throw new ArgumentException("Invalid RGBA8 texture buffer.");
        return _nextHandle++;
    }

    public bool ReleaseTexture(uint handle) => handle != 0u;

    public void Submit(UiBatchFrame frame)
    {
        LastVertexCount = frame.VertexCount;
        LastIndexCount = frame.IndexCount;
        LastBatchCount = frame.BatchCount;
        SubmitCount++;
    }

    public void Clear()
    {
        LastVertexCount = 0;
        LastIndexCount = 0;
        LastBatchCount = 0;
    }

    public void SetSafeAreaOverride(SafeAreaInsets? insets) => SafeArea = insets ?? SafeAreaInsets.Zero;
}

// Zero-allocation adapter translating IInputState (mouse/keyboard/multi-touch) into UiInputSnapshot.
public sealed class UiInputAdapter
{
    private readonly UiTouchSample[] _touchScratch = new UiTouchSample[TouchPoint.MaxTouches];

    public UiInputSnapshot Capture(
        IInputState input,
        bool includeWasdNavigation = false,
        UiGamepadState gamepad = default,
        float deltaTimeSeconds = 0f)
    {
        ReadOnlySpan<TouchPoint> srcTouches = input.Touches;
        int n = Math.Min(srcTouches.Length, _touchScratch.Length);
        for (int i = 0; i < n; ++i)
        {
            TouchPoint t = srcTouches[i];
            _touchScratch[i] = new UiTouchSample(t.Id, (UiTouchPhase)t.Phase, t.Position.X, t.Position.Y);
        }

        var nav = new UiNavKeys(
            UpPressed: input.WasKeyPressed(KeyCode.UpArrow) || (includeWasdNavigation && input.WasKeyPressed(KeyCode.W)),
            DownPressed: input.WasKeyPressed(KeyCode.DownArrow) || (includeWasdNavigation && input.WasKeyPressed(KeyCode.S)),
            LeftPressed: input.WasKeyPressed(KeyCode.LeftArrow) || (includeWasdNavigation && input.WasKeyPressed(KeyCode.A)),
            RightPressed: input.WasKeyPressed(KeyCode.RightArrow) || (includeWasdNavigation && input.WasKeyPressed(KeyCode.D)),
            TabPressed: input.WasKeyPressed(KeyCode.Tab),
            SubmitPressed: input.WasKeyPressed(KeyCode.Enter) || input.WasKeyPressed(KeyCode.Space),
            CancelPressed: input.WasKeyPressed(KeyCode.Escape),
            ShiftPressed: input.IsKeyDown(KeyCode.LeftShift) || input.IsKeyDown(KeyCode.RightShift),
            CtrlPressed: input.IsKeyDown(KeyCode.LeftCtrl) || input.IsKeyDown(KeyCode.RightCtrl),
            PagePrevPressed: input.WasKeyPressed(KeyCode.PageUp),
            PageNextPressed: input.WasKeyPressed(KeyCode.PageDown));

        return new UiInputSnapshot(
            input.PointerPosition.X,
            input.PointerPosition.Y,
            input.IsPointerDown(PointerButton.Left),
            input.IsWindowFocused,
            nav,
            n > 0 ? _touchScratch.AsMemory(0, n) : ReadOnlyMemory<UiTouchSample>.Empty,
            input.WheelDelta.Y,
            RightDown: input.IsPointerDown(PointerButton.Right),
            DeltaTimeSeconds: deltaTimeSeconds,
            Gamepad: gamepad,
            SourceKind: UiInputSourceKind.NativeHost);
    }
}
