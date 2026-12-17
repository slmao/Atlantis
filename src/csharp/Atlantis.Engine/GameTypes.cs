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
}
