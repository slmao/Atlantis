using System;
using System.Numerics;
using System.Reflection;
using Atlantis.Gameplay;

[assembly: AssemblyMetadata("IsTrimmable", "True")]

namespace Atlantis.Engine;

// 1:1 ordinal mirror of atlantis::platform::Key (platform_event.h).
public enum KeyCode : ushort
{
    Tab = 0,
    LeftArrow,
    RightArrow,
    UpArrow,
    DownArrow,
    Home,
    End,
    PageUp,
    PageDown,
    Insert,
    Delete,
    Backspace,
    Space,
    Enter,
    Escape,
    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    Num0, Num1, Num2, Num3, Num4, Num5, Num6, Num7, Num8, Num9,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    LeftCtrl,
    LeftShift,
    LeftAlt,
    RightCtrl,
    RightShift,
    RightAlt,
}

[Flags]
public enum PointerButton : byte
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Middle = 1 << 2,
}

public readonly record struct TransformData(Vector3 Position, Vector3 EulerAnglesRadians, Vector3 Scale)
{
    public static readonly TransformData Identity = new(Vector3.Zero, Vector3.Zero, Vector3.One);
}

// Pure-managed per-tick input snapshot shared by live polling, recording, and headless replay (Spec 0207 R4).
public readonly record struct InputSnapshot(
    ulong KeysDown0,
    ulong KeysDown1,
    ulong KeysPressed0,
    ulong KeysPressed1,
    ulong KeysReleased0,
    ulong KeysReleased1,
    Vector2 PointerPosition,
    Vector2 PointerDelta,
    Vector2 WheelDelta,
    PointerButton PointerButtons,
    bool WindowFocused)
{
    public static readonly InputSnapshot Empty = new(0, 0, 0, 0, 0, 0, Vector2.Zero, Vector2.Zero, Vector2.Zero, PointerButton.None, true);

    public bool IsKeyDown(KeyCode key) => HasBit(KeysDown0, KeysDown1, key);
    public bool WasKeyPressed(KeyCode key) => HasBit(KeysPressed0, KeysPressed1, key);
    public bool WasKeyReleased(KeyCode key) => HasBit(KeysReleased0, KeysReleased1, key);
    public bool IsPointerDown(PointerButton button) => (PointerButtons & button) != 0;

    public bool HasTransientDeltas =>
        KeysPressed0 != 0 || KeysPressed1 != 0 || KeysReleased0 != 0 || KeysReleased1 != 0 ||
        PointerDelta != Vector2.Zero || WheelDelta != Vector2.Zero;

    public static InputSnapshot WithKeys(ReadOnlySpan<KeyCode> down, ReadOnlySpan<KeyCode> pressed = default,
                                         ReadOnlySpan<KeyCode> released = default, bool focused = true)
    {
        ulong d0 = 0, d1 = 0, p0 = 0, p1 = 0, r0 = 0, r1 = 0;
        foreach (KeyCode k in down) SetBit(ref d0, ref d1, k);
        foreach (KeyCode k in pressed) SetBit(ref p0, ref p1, k);
        foreach (KeyCode k in released) SetBit(ref r0, ref r1, k);
        return new InputSnapshot(d0, d1, p0, p1, r0, r1, Vector2.Zero, Vector2.Zero, Vector2.Zero, PointerButton.None, focused);
    }

    private static bool HasBit(ulong low, ulong high, KeyCode key)
    {
        int idx = (int)key;
        if ((uint)idx >= 128u) return false;
        return idx < 64 ? (low & (1UL << idx)) != 0 : (high & (1UL << (idx - 64))) != 0;
    }

    private static void SetBit(ref ulong low, ref ulong high, KeyCode key)
    {
        int idx = (int)key;
        if ((uint)idx >= 128u) return;
        if (idx < 64) low |= 1UL << idx;
        else high |= 1UL << (idx - 64);
    }
}

public sealed class GameHostOptions
{
    public string ApplicationName { get; set; } = "Atlantis Game";
    public string CatalogPath { get; set; } = string.Empty;
    public AssetGuid SceneGuid { get; set; }
    public string? SdkRoot { get; set; }
    public string? ShaderManifestPath { get; set; }
    public string? DefaultEnvironmentPath { get; set; }
    public string? DefaultEnvironmentMetaPath { get; set; }
    public float FixedDeltaTime { get; set; } = 1.0f / 60.0f;
    public double MaxFrameDelta { get; set; } = 0.25;
    public int MaxFixedStepsPerFrame { get; set; } = 4;
    public ulong ParentWindowHandle { get; set; }
    public ushort? RemotePort { get; set; }
    public string? SessionFilePath { get; set; }
    public bool EnableValidationLayers { get; set; } = true;
    public int? MaxFrames { get; set; }
    public InputActionMap? InputActions { get; set; }
    public string? InputActionsPath { get; set; }
    public string? RecordReplayPath { get; set; }
    public string? PlaybackReplayPath { get; set; }
    public string? TimingReportPath { get; set; }
    public string? ProfileReportPath { get; set; }
    public string? PlaytestTracePath { get; set; }
    public bool FailOnAssertionFailure { get; set; }
    public string? SaveDirectory { get; set; }
    public string? ComponentsManifestPath { get; set; }
    public SceneComponentBinderRegistry? ComponentBinders { get; set; }
    public int MaxAssetCommitsPerFrame { get; set; } = 4;
    // Swapchain present mode (Fifo default) and opt-in lightweight frame GPU timer (Spec 0243 R1/R2/R4).
    public PresentMode PresentMode { get; set; } = PresentMode.Fifo;
    public bool EnableGpuTiming { get; set; } = true;
    // Startup render-path, diffuse GI, specular GI, and unified GI quality tier (Specs 0286/0313/0317/0338).
    public RenderPath RenderPath { get; set; } = RenderPath.Default;
    public DiffuseGiMode DiffuseGiMode { get; set; } = DiffuseGiMode.Legacy;
    public SpecularGiMode SpecularGiMode { get; set; } = SpecularGiMode.Off;
    public GiQualityTier GiQualityTier { get; set; } = GiQualityTier.Default;
    // Headless offscreen rendering options (Spec 0327 / ADR 0361 D4; C ABI v1.26).
    public bool Headless { get; set; }
    public uint HeadlessWidth { get; set; }
    public uint HeadlessHeight { get; set; }
}
