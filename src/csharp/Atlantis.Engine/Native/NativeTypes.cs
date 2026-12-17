using System;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine.Native;

internal enum NativeResult : int
{
    Ok = 0,
    InvalidArgument = 1,
    NotFound = 2,
    Refused = 3,
    InitFailed = 4,
    RuntimeError = 5,
    AbiMismatch = 6,
}

internal enum NativeLogLevel : int
{
    Info = 0,
    Warn = 1,
    Error = 2,
}

// 16-byte RFC 9562 GUID in canonical big-endian order matching AtlantisGuid.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeGuid
{
    public fixed byte Bytes[16];

    public static NativeGuid FromGuid(Guid value)
    {
        NativeGuid result = default;
        Span<byte> span = new(result.Bytes, 16);
        value.TryWriteBytes(span, bigEndian: true, out _);
        return result;
    }

    public static NativeGuid FromEntity(EntityGuid id) => FromGuid(id.Value);
    public static NativeGuid FromAsset(AssetGuid id) => FromGuid(id.Value);
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeTransform
{
    public uint StructSize;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float EulerX;
    public float EulerY;
    public float EulerZ;
    public float ScaleX;
    public float ScaleY;
    public float ScaleZ;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeInputSnapshot
{
    public uint StructSize;
    public ulong KeysDown0;
    public ulong KeysDown1;
    public ulong KeysPressed0;
    public ulong KeysPressed1;
    public ulong KeysReleased0;
    public ulong KeysReleased1;
    public float PointerX;
    public float PointerY;
    public float PointerDx;
    public float PointerDy;
    public float WheelDx;
    public float WheelDy;
    public byte PointerButtons;
    public byte WindowFocused;
    public byte Reserved0;
    public byte Reserved1;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeRuntimeConfig
{
    public uint StructSize;
    public nint ApplicationName;
    public nint CatalogPath;
    public NativeGuid SceneGuid;
    public nint SdkRoot;
    public nint ShaderManifestPath;
    public nint DefaultEnvironmentPath;
    public nint DefaultEnvironmentMetaPath;
    public ulong ParentWindowHandle;
    public ushort RemotePort;
    public byte EnableRemote;
    public byte EnableValidationLayers;
    public nint SessionFilePath;
}
