using System;
using System.Numerics;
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

    public AssetGuid ToAsset()
    {
        fixed (byte* ptr = Bytes)
        {
            return new AssetGuid(new Guid(new ReadOnlySpan<byte>(ptr, 16), bigEndian: true));
        }
    }

    public EntityGuid ToEntity() => new(ToAsset().Value);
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

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAnimationClipInfo
{
    public uint StructSize;
    public fixed byte Name[128];
    public float DurationSeconds;
    public byte IsSkinned;
    public byte Reserved0;
    public byte Reserved1;
    public byte Reserved2;
    public uint JointCount;

    public string GetName()
    {
        fixed (byte* ptr = Name)
        {
            int len = 0;
            while (len < 128 && ptr[len] != 0) len++;
            return System.Text.Encoding.UTF8.GetString(ptr, len);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationState
{
    public uint StructSize;
    public byte Playing;
    public byte Looping;
    public byte Reserved0;
    public byte Reserved1;
    public uint ClipIndex;
    public float TimeSeconds;
    public float DurationSeconds;
    public float Speed;
}

// Blittable 36-byte match for AtlantisAnimationPlayBatchItem (C ABI v1.11, Spec 0251 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationPlayBatchItem
{
    public NativeGuid Entity;
    public uint ClipIndex;
    public float StartTimeSeconds;
    public float Speed;
    public float BlendDurationSeconds;
    public byte Loop;
    public byte RestartIfSameClip;
    public byte Reserved0;
    public byte Reserved1;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHudCommand
{
    public uint StructSize;
    public uint Kind;
    public float X;
    public float Y;
    public float W;
    public float H;
    public float ThicknessOrScale;
    public float R;
    public float G;
    public float B;
    public float A;
    public fixed byte TextUtf8[128];
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeAudioStatus
{
    public uint StructSize;
    public byte HasHardwareDevice;
    public byte BgmPlaying;
    public byte Reserved0;
    public byte Reserved1;
    public uint ActiveSfxVoices;
    public float MasterVolume;
    public float SfxVolume;
    public float BgmVolume;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSceneState
{
    public uint StructSize;
    public uint Reserved;
    public NativeGuid SceneGuid;
    public ulong Generation;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeSpawnEntityDesc
{
    public uint StructSize;
    public NativeGuid EntityGuid;
    public NativeTransform Transform;
    public byte HasMesh;
    public byte HasMaterial;
    public byte Active;
    public byte Reserved;
    public NativeGuid MeshGuid;
    public NativeGuid MaterialGuid;
}

internal enum NativeLifecycleCommandKind : uint
{
    Spawn = 0u,
    Destroy = 1u,
    SetActive = 2u,
    CheckExists = 3u,
}

// 112-byte sequential layout matching AtlantisLifecycleCommand in atlantis_runtime_capi.h (Spec 0227 R2).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeLifecycleCommand
{
    public uint StructSize;
    public uint Kind;
    public NativeGuid EntityGuid;
    public ulong ExpectedGeneration;
    public NativeTransform Transform;
    public byte HasMesh;
    public byte HasMaterial;
    public byte Active;
    public byte Reserved;
    public NativeGuid MeshGuid;
    public NativeGuid MaterialGuid;
    public uint TailPadding;
}

// Blittable multi-touch and lifecycle C ABI v1.8 layouts (Spec 0235 R1).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeTouchPoint
{
    public uint StructSize;
    public int TouchId;
    public byte Phase;
    public byte Reserved0;
    public byte Reserved1;
    public byte Reserved2;
    public float X;
    public float Y;
    public float Dx;
    public float Dy;
    public float Pressure;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeTouchSnapshot
{
    public const int MaxTouches = 10;
    public uint StructSize;
    public uint Count;
    public NativeTouchPoint T0, T1, T2, T3, T4, T5, T6, T7, T8, T9;
}

[Flags]
internal enum NativeLifecycleFlags : uint
{
    None = 0u,
    Paused = 1u << 0,
    SurfaceReady = 1u << 1,
}

// Blittable batched UI and safe-area C ABI v1.9 layouts (Spec 0238 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeSafeAreaInsets
{
    public uint StructSize;
    public float Left;
    public float Top;
    public float Right;
    public float Bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeUiVertex
{
    public float X, Y, U, V, R, G, B, A;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeUiBatchCommand
{
    public uint FirstIndex;
    public uint IndexCount;
    public uint TextureHandle;
    public uint BlendMode;
    public int ClipX;
    public int ClipY;
    public uint ClipWidth;
    public uint ClipHeight;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeUiBatchSubmission
{
    public uint StructSize;
    public uint DisplayWidth;
    public uint DisplayHeight;
    public uint VertexCount;
    public NativeUiVertex* Vertices;
    public uint IndexCount;
    public uint BatchCount;
    public uint* Indices;
    public NativeUiBatchCommand* Batches;
}

// 80-byte sequential layout matching AtlantisRenderStats in atlantis_runtime_capi.h (Spec 0243 R3).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeRenderStats
{
    public uint StructSize;
    public uint ActivePresentMode;
    public ulong FrameIndex;
    public uint ViewportWidth;
    public uint ViewportHeight;
    public uint SubmittedDrawItems;
    public uint MainPassDraws;
    public uint MainPassCulled;
    public uint ShadowPassDraws;
    public uint ShadowPassCulled;
    public uint UiBatchCount;
    public uint HudCommandCount;
    public uint ActiveDirectionalLights;
    public uint ActivePointLights;
    public byte GpuTimingSupported;
    public byte GpuTimingValid;
    public byte Reserved0;
    public byte Reserved1;
    public float CpuFrameMs;
    public float CpuRecordSubmitMs;
    public float PresentWaitMs;
    public float GpuFrameMs;
}

// 100-byte sequential layout matching AtlantisProjectedDecal in atlantis_runtime_capi.h (Spec 0274 R5).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeProjectedDecal
{
    public uint StructSize;
    public float PosX, PosY, PosZ;
    public float EulerX, EulerY, EulerZ;
    public float HalfExtentX, HalfExtentY, HalfExtentZ;
    public float ColorR, ColorG, ColorB, ColorA;
    public float ShapeParam0, ShapeParam1, ShapeParam2;
    public float NormalFadeMin;
    public float VerticalFade;
    public float UvScaleX, UvScaleY;
    public uint Shape;
    public uint BlendMode;
    public uint TextureHandle;
    public int SortOrder;

    internal static unsafe NativeProjectedDecal From(in ProjectedDecal decal) => new()
    {
        StructSize = (uint)sizeof(NativeProjectedDecal),
        PosX = decal.Position.X,
        PosY = decal.Position.Y,
        PosZ = decal.Position.Z,
        EulerX = decal.EulerRadians.X,
        EulerY = decal.EulerRadians.Y,
        EulerZ = decal.EulerRadians.Z,
        HalfExtentX = decal.HalfExtents.X,
        HalfExtentY = decal.HalfExtents.Y,
        HalfExtentZ = decal.HalfExtents.Z,
        ColorR = decal.Color.R,
        ColorG = decal.Color.G,
        ColorB = decal.Color.B,
        ColorA = decal.Color.A,
        ShapeParam0 = decal.ShapeParams.X,
        ShapeParam1 = decal.ShapeParams.Y,
        ShapeParam2 = decal.ShapeParams.Z,
        NormalFadeMin = decal.NormalFadeMin,
        VerticalFade = decal.VerticalFade,
        UvScaleX = decal.UvScaleX,
        UvScaleY = decal.UvScaleY,
        Shape = (uint)decal.Shape,
        BlendMode = (uint)decal.BlendMode,
        TextureHandle = decal.Texture.Value,
        SortOrder = decal.SortOrder,
    };
}

// 136-byte sequential layout matching AtlantisPbrDecalV1 in atlantis_runtime_capi.h (Spec 0352 R4 / C ABI v1.38).
[StructLayout(LayoutKind.Sequential)]
internal struct NativePbrDecalV1
{
    public uint StructSize;
    public float PosX, PosY, PosZ;
    public float EulerX, EulerY, EulerZ;
    public float HalfExtentX, HalfExtentY, HalfExtentZ;
    public float BaseColorR, BaseColorG, BaseColorB, BaseColorA;
    public float ShapeParam0, ShapeParam1, ShapeParam2;
    public float NormalFadeMin;
    public float VerticalFade;
    public float UvScaleX, UvScaleY;
    public float Roughness;
    public float Metallic;
    public float AoStrength;
    public float NormalStrength;
    public float AlbedoWeight;
    public float NormalWeight;
    public float PbrWeight;
    public uint Shape;
    public uint ReceiverMask;
    public uint AlbedoTexture;
    public uint NormalTexture;
    public uint ArmTexture;
    public int SortOrder;

    internal static unsafe NativePbrDecalV1 From(in PbrDecal d) => new()
    {
        StructSize = (uint)sizeof(NativePbrDecalV1),
        PosX = d.Position.X,
        PosY = d.Position.Y,
        PosZ = d.Position.Z,
        EulerX = d.EulerRadians.X,
        EulerY = d.EulerRadians.Y,
        EulerZ = d.EulerRadians.Z,
        HalfExtentX = d.HalfExtents.X,
        HalfExtentY = d.HalfExtents.Y,
        HalfExtentZ = d.HalfExtents.Z,
        BaseColorR = d.BaseColor.R,
        BaseColorG = d.BaseColor.G,
        BaseColorB = d.BaseColor.B,
        BaseColorA = d.BaseColor.A,
        ShapeParam0 = d.ShapeParams.X,
        ShapeParam1 = d.ShapeParams.Y,
        ShapeParam2 = d.ShapeParams.Z,
        NormalFadeMin = d.NormalFadeMin,
        VerticalFade = d.VerticalFade,
        UvScaleX = d.UvScaleX,
        UvScaleY = d.UvScaleY,
        Roughness = d.Roughness,
        Metallic = d.Metallic,
        AoStrength = d.AoStrength,
        NormalStrength = d.NormalStrength,
        AlbedoWeight = d.AlbedoWeight,
        NormalWeight = d.NormalWeight,
        PbrWeight = d.PbrWeight,
        Shape = (uint)d.Shape,
        ReceiverMask = (uint)d.ReceiverMask,
        AlbedoTexture = d.AlbedoTexture.Value,
        NormalTexture = d.NormalTexture.Value,
        ArmTexture = d.ArmTexture.Value,
        SortOrder = d.SortOrder,
    };
}

// 16-byte sequential layout matching AtlantisAnimationPoseSample in atlantis_runtime_capi.h (Spec 0279 R1 / C ABI v1.14).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationPoseSample
{
    public uint ClipIndex;
    public float TimeSeconds;
    public float Weight;
    public uint Flags;
}

// 96-byte sequential layout matching AtlantisAnimationPoseCommand in atlantis_runtime_capi.h (Spec 0279 R1 / C ABI v1.14).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationPoseCommand
{
    public uint StructSize;
    public NativeGuid Entity;
    public uint SampleCount;
    public uint Flags;
    public NativeAnimationPoseSample S0;
    public NativeAnimationPoseSample S1;
    public NativeAnimationPoseSample S2;
    public NativeAnimationPoseSample S3;
    public uint Reserved;
}

// 152-byte sequential layout matching AtlantisWaterSurface in atlantis_runtime_capi.h (Spec 0281 R4 / C ABI v1.15).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeWaterSurface
{
    public uint StructSize;
    public float PosX, PosY, PosZ;
    public float EulerX, EulerY, EulerZ;
    public float HalfExtentX, HalfExtentZ;
    public float ShallowR, ShallowG, ShallowB, ShallowDepthMeters;
    public float DeepR, DeepG, DeepB, MaxOpacity;
    public float FoamR, FoamG, FoamB, FoamIntensity;
    public float DepthAbsorption;
    public float FoamDepthMeters;
    public float FoamScale;
    public float ShoreWashSpeed;
    public float WaveScale;
    public float WaveStrength;
    public float WaveSpeed;
    public float VertexWaveAmplitude;
    public float FlowDirX, FlowDirZ;
    public float RefractionStrength;
    public float FresnelBias;
    public float Roughness;
    public float SunSpecularStrength;
    public float TimeSeconds;
    public float EdgeFadeDepth;
    public int SortOrder;

    internal static unsafe NativeWaterSurface From(in WaterSurface surface) => new()
    {
        StructSize = (uint)sizeof(NativeWaterSurface),
        PosX = surface.Position.X,
        PosY = surface.Position.Y,
        PosZ = surface.Position.Z,
        EulerX = surface.EulerRadians.X,
        EulerY = surface.EulerRadians.Y,
        EulerZ = surface.EulerRadians.Z,
        HalfExtentX = surface.HalfExtents.X,
        HalfExtentZ = surface.HalfExtents.Y,
        ShallowR = surface.ShallowColor.X,
        ShallowG = surface.ShallowColor.Y,
        ShallowB = surface.ShallowColor.Z,
        ShallowDepthMeters = surface.ShallowDepthMeters,
        DeepR = surface.DeepColor.X,
        DeepG = surface.DeepColor.Y,
        DeepB = surface.DeepColor.Z,
        MaxOpacity = surface.MaxOpacity,
        FoamR = surface.FoamColor.X,
        FoamG = surface.FoamColor.Y,
        FoamB = surface.FoamColor.Z,
        FoamIntensity = surface.FoamIntensity,
        DepthAbsorption = surface.DepthAbsorption,
        FoamDepthMeters = surface.FoamDepthMeters,
        FoamScale = surface.FoamScale,
        ShoreWashSpeed = surface.ShoreWashSpeed,
        WaveScale = surface.WaveScale,
        WaveStrength = surface.WaveStrength,
        WaveSpeed = surface.WaveSpeed,
        VertexWaveAmplitude = surface.VertexWaveAmplitude,
        FlowDirX = surface.FlowDirection.X,
        FlowDirZ = surface.FlowDirection.Y,
        RefractionStrength = surface.RefractionStrength,
        FresnelBias = surface.FresnelBias,
        Roughness = surface.Roughness,
        SunSpecularStrength = surface.SunSpecularStrength,
        TimeSeconds = surface.TimeSeconds,
        EdgeFadeDepth = surface.EdgeFadeDepth,
        SortOrder = surface.SortOrder,
    };
}

// 140-byte sequential layout matching AtlantisAnimationJointInfo (Spec 0282 R1 / C ABI v1.16).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAnimationJointInfo
{
    public uint StructSize;
    public fixed byte Name[128];
    public int ParentIndex;
    public uint Reserved;
}

// 144-byte sequential layout matching AtlantisAnimationLayeredPoseCommand (Spec 0282 R1 / C ABI v1.16).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationLayeredPoseCommand
{
    public uint StructSize;
    public NativeGuid Entity;
    public uint BaseSampleCount;
    public uint Flags;
    public NativeAnimationPoseSample Base0;
    public NativeAnimationPoseSample Base1;
    public NativeAnimationPoseSample Base2;
    public NativeAnimationPoseSample Base3;
    public uint OverlaySampleCount;
    public uint OverlayMaskId;
    public float OverlayWeight;
    public uint OverlayMode;
    public NativeAnimationPoseSample Overlay0;
    public NativeAnimationPoseSample Overlay1;
    public uint Reserved;
}

// 128-byte sequential layout matching AtlantisAnimationSocketDesc (Spec 0282 R1 / C ABI v1.16).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAnimationSocketDesc
{
    public uint StructSize;
    public NativeGuid Entity;
    public fixed byte SocketName[64];
    public uint JointIndex;
    public float LocalPosX, LocalPosY, LocalPosZ;
    public float LocalRotX, LocalRotY, LocalRotZ, LocalRotW;
    public float LocalScaleX, LocalScaleY, LocalScaleZ;
}

// 112-byte sequential layout matching AtlantisAnimationSocketPose (Spec 0282 R1 / C ABI v1.16).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAnimationSocketPose
{
    public uint StructSize;
    public NativeTransform Transform;
    public fixed float WorldMatrix[16];
    public uint Valid;
}

// 120-byte sequential layout matching AtlantisMeshLodGroupDesc in atlantis_runtime_capi.h (Spec 0283 R4 / C ABI v1.17).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeMeshLodGroupDesc
{
    public uint StructSize;
    public NativeGuid BaseMeshGuid;
    public NativeGuid Level0MeshGuid;
    public NativeGuid Level1MeshGuid;
    public NativeGuid Level2MeshGuid;
    public NativeGuid Level3MeshGuid;
    public float MinScreenHeight0;
    public float MinScreenHeight1;
    public float MinScreenHeight2;
    public float MinScreenHeight3;
    public uint LevelCount;
    public uint ShadowLodBias;
    public float Hysteresis;
    public float CullScreenHeight;
    public float BoundingRadiusOverride;

    internal static unsafe NativeMeshLodGroupDesc From(in MeshLodGroupDesc group)
    {
        uint count = 1u;
        var d = new NativeMeshLodGroupDesc
        {
            StructSize = (uint)sizeof(NativeMeshLodGroupDesc),
            BaseMeshGuid = NativeGuid.FromAsset(group.BaseMeshGuid),
            Level0MeshGuid = NativeGuid.FromAsset(group.Level0.MeshGuid),
            MinScreenHeight0 = group.Level0.MinScreenHeight,
            ShadowLodBias = group.ShadowLodBias,
            Hysteresis = group.Hysteresis,
            CullScreenHeight = group.CullScreenHeight,
            BoundingRadiusOverride = group.BoundingRadiusOverride,
        };
        if (group.Level1 is { } l1)
        {
            count = 2u;
            d.Level1MeshGuid = NativeGuid.FromAsset(l1.MeshGuid);
            d.MinScreenHeight1 = l1.MinScreenHeight;
            if (group.Level2 is { } l2)
            {
                count = 3u;
                d.Level2MeshGuid = NativeGuid.FromAsset(l2.MeshGuid);
                d.MinScreenHeight2 = l2.MinScreenHeight;
                if (group.Level3 is { } l3)
                {
                    count = 4u;
                    d.Level3MeshGuid = NativeGuid.FromAsset(l3.MeshGuid);
                    d.MinScreenHeight3 = l3.MinScreenHeight;
                }
            }
        }
        d.LevelCount = count;
        return d;
    }
}

// 36-byte sequential layout matching AtlantisLodStats in atlantis_runtime_capi.h (Spec 0283 R4 / C ABI v1.17).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeLodStats
{
    public uint StructSize;
    public uint RegisteredGroups;
    public uint PrimaryLodCount0;
    public uint PrimaryLodCount1;
    public uint PrimaryLodCount2;
    public uint PrimaryLodCount3;
    public uint PrimaryLodCulled;
    public float GlobalLodBias;
    public int ForcedLod;

    internal static unsafe NativeLodStats CreateEmpty() => new() { StructSize = (uint)sizeof(NativeLodStats) };

    internal readonly LodStats ToManaged() =>
        new(RegisteredGroups, PrimaryLodCount0, PrimaryLodCount1, PrimaryLodCount2, PrimaryLodCount3,
            PrimaryLodCulled, GlobalLodBias, ForcedLod);
}

// 32-byte sequential layout matching AtlantisRenderOptions in atlantis_runtime_capi.h (Specs 0286/0317/0327/0338 / C ABI v1.18-v1.28).
internal static class NativeRenderOptionFlags
{
    public const uint Headless = 1u << 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeRenderOptions
{
    public uint StructSize;
    public uint RenderPath;
    public uint DiffuseGiMode;
    public uint SpecularGiMode;
    public uint Flags;
    public uint HeadlessWidth;
    public uint HeadlessHeight;
    public uint GiQualityTier;
}

internal enum NativeVfxCommandKind : uint
{
    PlayOneShot = 0u,
    PlayLooping = 1u,
    Stop = 2u,
    SetTransform = 3u,
    SetFloatParam = 4u,
    SetColorParam = 5u,
    StepTicks = 6u,
    StepSeconds = 7u,
    ClearAll = 8u,
    AttachEntity = 9u,
    DetachEntity = 10u,
}

// 128-byte sequential layout matching AtlantisVfxCommand in atlantis_runtime_capi.h (Spec 0278 R4).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeVfxCommand
{
    public uint StructSize;
    public uint Kind;
    public ulong InstanceHandle;
    public uint ProgramHandle;
    public uint Seed;
    public byte UseSeedOverride;
    public byte StopMode;
    public byte Reserved0;
    public byte Reserved1;
    public uint StepTicks;
    public float PosX, PosY, PosZ;
    public float Scale;
    public float NormalX, NormalY, NormalZ;
    public float StepSeconds;
    public float Param0, Param1, Param2, Param3;
    public fixed byte ParamId[32];
    public ulong FixedTick;
    public uint Sequence;
    public uint TailPadding;

    internal static void WriteParamId(ref NativeVfxCommand cmd, string paramId)
    {
        if (string.IsNullOrEmpty(paramId)) return;
        fixed (byte* dst = cmd.ParamId)
        {
            int len = Math.Min(paramId.Length, 31);
            for (int i = 0; i < len; ++i)
            {
                char ch = paramId[i];
                dst[i] = ch < 128 ? (byte)ch : (byte)'_';
            }
            dst[len] = 0;
        }
    }

    internal static NativeVfxCommand CreatePlay(bool looping, uint programHandle, Vector3 position, Vector3 normal,
                                                float scale, uint? seed, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)(looping ? NativeVfxCommandKind.PlayLooping : NativeVfxCommandKind.PlayOneShot),
        ProgramHandle = programHandle,
        Seed = seed ?? 0u,
        UseSeedOverride = seed.HasValue ? (byte)1 : (byte)0,
        PosX = position.X, PosY = position.Y, PosZ = position.Z,
        Scale = scale,
        NormalX = normal.X, NormalY = normal.Y, NormalZ = normal.Z,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateStop(ulong instanceHandle, VfxStopMode mode, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.Stop,
        InstanceHandle = instanceHandle,
        StopMode = (byte)mode,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateSetTransform(ulong instanceHandle, Vector3 position, Vector3 normal,
                                                        float scale, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.SetTransform,
        InstanceHandle = instanceHandle,
        PosX = position.X, PosY = position.Y, PosZ = position.Z,
        Scale = scale,
        NormalX = normal.X, NormalY = normal.Y, NormalZ = normal.Z,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateSetFloat(ulong instanceHandle, string parameterId, float value,
                                                    ulong fixedTick, uint sequence)
    {
        var cmd = new NativeVfxCommand
        {
            StructSize = (uint)sizeof(NativeVfxCommand),
            Kind = (uint)NativeVfxCommandKind.SetFloatParam,
            InstanceHandle = instanceHandle,
            Param0 = value,
            FixedTick = fixedTick,
            Sequence = sequence,
        };
        WriteParamId(ref cmd, parameterId);
        return cmd;
    }

    internal static NativeVfxCommand CreateSetColor(ulong instanceHandle, string parameterId, Vector3 linearRgb,
                                                    ulong fixedTick, uint sequence)
    {
        var cmd = new NativeVfxCommand
        {
            StructSize = (uint)sizeof(NativeVfxCommand),
            Kind = (uint)NativeVfxCommandKind.SetColorParam,
            InstanceHandle = instanceHandle,
            Param0 = linearRgb.X,
            Param1 = linearRgb.Y,
            Param2 = linearRgb.Z,
            Param3 = 1.0f,
            FixedTick = fixedTick,
            Sequence = sequence,
        };
        WriteParamId(ref cmd, parameterId);
        return cmd;
    }

    internal static NativeVfxCommand CreateStepTicks(uint tickCount, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.StepTicks,
        StepTicks = tickCount,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateStepSeconds(float seconds, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.StepSeconds,
        StepSeconds = seconds,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateClearAll(ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.ClearAll,
        FixedTick = fixedTick,
        Sequence = sequence,
    };

    internal static NativeVfxCommand CreateAttachEntity(ulong instanceHandle, EntityGuid entity, Vector3 localOffset,
                                                        float scale, bool followRotation, bool autoDrainOnDestroy,
                                                        ulong fixedTick, uint sequence)
    {
        var cmd = new NativeVfxCommand
        {
            StructSize = (uint)sizeof(NativeVfxCommand),
            Kind = (uint)NativeVfxCommandKind.AttachEntity,
            InstanceHandle = instanceHandle,
            PosX = localOffset.X,
            PosY = localOffset.Y,
            PosZ = localOffset.Z,
            Scale = scale > 0.0f ? scale : 1.0f,
            UseSeedOverride = followRotation ? (byte)1 : (byte)0,
            StopMode = autoDrainOnDestroy ? (byte)1 : (byte)0,
            FixedTick = fixedTick,
            Sequence = sequence,
        };
        NativeGuid ng = NativeGuid.FromEntity(entity);
        for (int i = 0; i < 16; ++i) cmd.ParamId[i] = ng.Bytes[i];
        return cmd;
    }

    internal static NativeVfxCommand CreateDetachEntity(ulong instanceHandle, ulong fixedTick, uint sequence) => new()
    {
        StructSize = (uint)sizeof(NativeVfxCommand),
        Kind = (uint)NativeVfxCommandKind.DetachEntity,
        InstanceHandle = instanceHandle,
        FixedTick = fixedTick,
        Sequence = sequence,
    };
}

// 16-byte sequential layout matching AtlantisVfxCommandResult (Spec 0278 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeVfxCommandResult
{
    public ulong InstanceHandle;
    public int Result;
    public uint Reserved;
}

// 64-byte sequential layout matching AtlantisVfxStats (Spec 0278 R4).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeVfxStats
{
    public uint StructSize;
    public uint ActiveInstances;
    public uint ActiveEmitters;
    public uint LiveParticles;
    public uint VisibleParticles;
    public uint CulledParticles;
    public uint PeakLiveParticles;
    public uint LastBlendRuns;
    public uint LastAdditiveBatches;
    public uint UploadedBytes;
    public ulong SpawnRejected;
    public ulong TotalTicksStepped;
    public ulong CumulativeParticleTicks;
}

// 72-byte sequential layout matching AtlantisAnimationStats (Spec 0311 R4 / C ABI v1.23).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeAnimationStats
{
    public uint StructSize;
    public uint ActiveRoots;
    public uint CrowdCachedEntities;
    public uint SharedPaletteParts;
    public uint FramePoseEvaluations;
    public uint FramePoseCacheHits;
    public uint RegisteredSockets;
    public uint ActiveSocketAttachments;
    public uint SocketOrderRebuilds;
    public uint Reserved;
    public ulong CrowdBakeCount;
    public ulong TotalPoseEvaluations;
    public ulong TotalPoseCacheHits;
    public ulong PaletteCapacityBytes;
}

// 64-byte sequential layout matching AtlantisDynamicLight in atlantis_runtime_capi.h (Spec 0298 R4 / C ABI v1.20).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeDynamicLight
{
    public uint StructSize;
    public uint Kind;
    public float PosX, PosY, PosZ;
    public float Range;
    public float ColorR, ColorG, ColorB;
    public float Intensity;
    public float DirX, DirY, DirZ;
    public float InnerConeRadians;
    public float OuterConeRadians;
    public int Priority;

    public static NativeDynamicLight From(in DynamicLight light) =>
        new()
        {
            StructSize = (uint)sizeof(NativeDynamicLight),
            Kind = (uint)light.Kind,
            PosX = light.Position.X,
            PosY = light.Position.Y,
            PosZ = light.Position.Z,
            Range = light.Range,
            ColorR = light.Color.X,
            ColorG = light.Color.Y,
            ColorB = light.Color.Z,
            Intensity = light.Intensity,
            DirX = light.Direction.X,
            DirY = light.Direction.Y,
            DirZ = light.Direction.Z,
            InnerConeRadians = light.InnerConeRadians,
            OuterConeRadians = light.OuterConeRadians,
            Priority = light.Priority,
        };
}

// 80-byte sequential layout matching AtlantisAreaLight in atlantis_runtime_capi.h (Spec 0342 R3 / C ABI v1.32).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAreaLight
{
    public uint StructSize;
    public uint Flags;
    public float PosX, PosY, PosZ;
    public float Range;
    public float RightX, RightY, RightZ;
    public float HalfWidth;
    public float UpX, UpY, UpZ;
    public float HalfHeight;
    public float ColorR, ColorG, ColorB;
    public float Intensity;
    public int Priority;
    public uint Reserved;

    public static NativeAreaLight From(in AreaLight light) =>
        new()
        {
            StructSize = (uint)sizeof(NativeAreaLight),
            Flags = (uint)light.Flags,
            PosX = light.Position.X,
            PosY = light.Position.Y,
            PosZ = light.Position.Z,
            Range = light.Range,
            RightX = light.Right.X,
            RightY = light.Right.Y,
            RightZ = light.Right.Z,
            HalfWidth = light.HalfWidth,
            UpX = light.Up.X,
            UpY = light.Up.Y,
            UpZ = light.Up.Z,
            HalfHeight = light.HalfHeight,
            ColorR = light.Color.X,
            ColorG = light.Color.Y,
            ColorB = light.Color.Z,
            Intensity = light.Intensity,
            Priority = light.Priority,
            Reserved = 0u,
        };
}

// 64-byte sequential layout matching AtlantisAtmosphereOverride in atlantis_runtime_capi.h (Spec 0298 R4 / C ABI v1.20).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeAtmosphereOverride
{
    public uint StructSize;
    public byte OverrideSunColorIntensity;
    public byte OverrideSunDirection;
    public byte OverrideFog;
    public byte Reserved;
    public float SunColorR, SunColorG, SunColorB;
    public float SunIntensity;
    public float SunDirX, SunDirY, SunDirZ;
    public float FogColorR, FogColorG, FogColorB;
    public float FogDensity;
    public float FogHeight;
    public float FogHeightFalloff;
    public float FogMaxOpacity;

    public static NativeAtmosphereOverride From(in AtmosphereOverride ov) =>
        new()
        {
            StructSize = (uint)sizeof(NativeAtmosphereOverride),
            OverrideSunColorIntensity = ov.OverrideSunColorIntensity ? (byte)1 : (byte)0,
            OverrideSunDirection = ov.OverrideSunDirection ? (byte)1 : (byte)0,
            OverrideFog = ov.OverrideFog ? (byte)1 : (byte)0,
            Reserved = 0,
            SunColorR = ov.SunColor.X,
            SunColorG = ov.SunColor.Y,
            SunColorB = ov.SunColor.Z,
            SunIntensity = ov.SunIntensity,
            SunDirX = ov.SunDirection.X,
            SunDirY = ov.SunDirection.Y,
            SunDirZ = ov.SunDirection.Z,
            FogColorR = ov.FogColor.X,
            FogColorG = ov.FogColor.Y,
            FogColorB = ov.FogColor.Z,
            FogDensity = ov.FogDensity,
            FogHeight = ov.FogHeight,
            FogHeightFalloff = ov.FogHeightFalloff,
            FogMaxOpacity = ov.FogMaxOpacity,
        };
}

// 36-byte sequential layout matching AtlantisGlobalWind in atlantis_runtime_capi.h (Spec 0298 R4 / C ABI v1.20).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeGlobalWind
{
    public uint StructSize;
    public float DirX, DirZ;
    public float Strength;
    public float TimeSeconds;
    public float GustFrequency;
    public float GustSpatialScale;
    public float FlutterStrength;
    public float HeightScale;

    public static NativeGlobalWind From(in GlobalWind wind) =>
        new()
        {
            StructSize = (uint)sizeof(NativeGlobalWind),
            DirX = wind.DirectionXZ.X,
            DirZ = wind.DirectionXZ.Y,
            Strength = wind.Strength,
            TimeSeconds = wind.TimeSeconds,
            GustFrequency = wind.GustFrequency,
            GustSpatialScale = wind.GustSpatialScale,
            FlutterStrength = wind.FlutterStrength,
            HeightScale = wind.HeightScale,
        };
}

// 32-byte sequential layout matching AtlantisMeshWindProfile in atlantis_runtime_capi.h (Spec 0298 R4 / C ABI v1.20).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeMeshWindProfile
{
    public uint StructSize;
    public NativeGuid BaseMeshGuid;
    public float Amplitude;
    public float HeightAnchor;
    public float FrequencyScale;

    public static NativeMeshWindProfile From(in MeshWindProfile profile) =>
        new()
        {
            StructSize = (uint)sizeof(NativeMeshWindProfile),
            BaseMeshGuid = NativeGuid.FromAsset(profile.BaseMeshGuid),
            Amplitude = profile.Amplitude,
            HeightAnchor = profile.HeightAnchor,
            FrequencyScale = profile.FrequencyScale,
        };
}

// 168-byte sequential layout matching AtlantisWaterSurfaceV2 in atlantis_runtime_capi.h (Spec 0321 R3 / C ABI v1.25).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeWaterSurfaceV2
{
    public uint StructSize;
    public float PosX, PosY, PosZ;
    public float EulerX, EulerY, EulerZ;
    public float HalfExtentX, HalfExtentZ;
    public float ShallowR, ShallowG, ShallowB, ShallowDepthMeters;
    public float DeepR, DeepG, DeepB, MaxOpacity;
    public float FoamR, FoamG, FoamB, FoamIntensity;
    public float DepthAbsorption;
    public float FoamDepthMeters;
    public float FoamScale;
    public float ShoreWashSpeed;
    public float WaveScale;
    public float WaveStrength;
    public float WaveSpeed;
    public float VertexWaveAmplitude;
    public float FlowDirX, FlowDirZ;
    public float RefractionStrength;
    public float FresnelBias;
    public float Roughness;
    public float SunSpecularStrength;
    public float TimeSeconds;
    public float EdgeFadeDepth;
    public int SortOrder;
    public float ReflectionStrength;
    public float ReflectionMaxDistance;
    public float ReflectionThickness;
    public float ReflectionDistortion;

    internal static unsafe NativeWaterSurfaceV2 From(in WaterSurface surface) => new()
    {
        StructSize = (uint)sizeof(NativeWaterSurfaceV2),
        PosX = surface.Position.X,
        PosY = surface.Position.Y,
        PosZ = surface.Position.Z,
        EulerX = surface.EulerRadians.X,
        EulerY = surface.EulerRadians.Y,
        EulerZ = surface.EulerRadians.Z,
        HalfExtentX = surface.HalfExtents.X,
        HalfExtentZ = surface.HalfExtents.Y,
        ShallowR = surface.ShallowColor.X,
        ShallowG = surface.ShallowColor.Y,
        ShallowB = surface.ShallowColor.Z,
        ShallowDepthMeters = surface.ShallowDepthMeters,
        DeepR = surface.DeepColor.X,
        DeepG = surface.DeepColor.Y,
        DeepB = surface.DeepColor.Z,
        MaxOpacity = surface.MaxOpacity,
        FoamR = surface.FoamColor.X,
        FoamG = surface.FoamColor.Y,
        FoamB = surface.FoamColor.Z,
        FoamIntensity = surface.FoamIntensity,
        DepthAbsorption = surface.DepthAbsorption,
        FoamDepthMeters = surface.FoamDepthMeters,
        FoamScale = surface.FoamScale,
        ShoreWashSpeed = surface.ShoreWashSpeed,
        WaveScale = surface.WaveScale,
        WaveStrength = surface.WaveStrength,
        WaveSpeed = surface.WaveSpeed,
        VertexWaveAmplitude = surface.VertexWaveAmplitude,
        FlowDirX = surface.FlowDirection.X,
        FlowDirZ = surface.FlowDirection.Y,
        RefractionStrength = surface.RefractionStrength,
        FresnelBias = surface.FresnelBias,
        Roughness = surface.Roughness,
        SunSpecularStrength = surface.SunSpecularStrength,
        TimeSeconds = surface.TimeSeconds,
        EdgeFadeDepth = surface.EdgeFadeDepth,
        SortOrder = surface.SortOrder,
        ReflectionStrength = surface.ReflectionStrength,
        ReflectionMaxDistance = surface.ReflectionMaxDistance,
        ReflectionThickness = surface.ReflectionThickness,
        ReflectionDistortion = surface.ReflectionDistortion,
    };
}

// 24-byte sequential layout matching AtlantisContactShadowSettings in atlantis_runtime_capi.h (Spec 0322 R4 / C ABI v1.25).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeContactShadowSettings
{
    public uint StructSize;
    public float Strength;
    public float LengthMeters;
    public float ThicknessMeters;
    public float DistanceScale;
    public uint Flags;

    public static NativeContactShadowSettings From(in ContactShadowSettings settings) =>
        new()
        {
            StructSize = (uint)sizeof(NativeContactShadowSettings),
            Strength = settings.Strength,
            LengthMeters = settings.LengthMeters,
            ThicknessMeters = settings.ThicknessMeters,
            DistanceScale = settings.DistanceScale,
            Flags = 0u,
        };
}

// 232-byte sequential layout matching AtlantisWaterSurfaceV3 in atlantis_runtime_capi.h (Spec 0335 / C ABI v1.27).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeWaterSurfaceV3
{
    public uint StructSize;
    public float PosX, PosY, PosZ;
    public float EulerX, EulerY, EulerZ;
    public float HalfExtentX, HalfExtentZ;
    public float ShallowR, ShallowG, ShallowB, ShallowDepthMeters;
    public float DeepR, DeepG, DeepB, MaxOpacity;
    public float FoamR, FoamG, FoamB, FoamIntensity;
    public float DepthAbsorption;
    public float FoamDepthMeters;
    public float FoamScale;
    public float ShoreWashSpeed;
    public float WaveScale;
    public float WaveStrength;
    public float WaveSpeed;
    public float VertexWaveAmplitude;
    public float FlowDirX, FlowDirZ;
    public float RefractionStrength;
    public float FresnelBias;
    public float Roughness;
    public float SunSpecularStrength;
    public float TimeSeconds;
    public float EdgeFadeDepth;
    public int SortOrder;
    public float ReflectionStrength;
    public float ReflectionMaxDistance;
    public float ReflectionThickness;
    public float ReflectionDistortion;
    public float NormalMapScale;
    public float NormalMapStrength;
    public float NormalDetailScale;
    public float NormalFlowSpeed;
    public uint NormalMapTextureHandle;
    public uint FlowMapTextureHandle;
    public float FlowMapStrength;
    public float FlowCycleSpeed;
    public float FlowFoamBoost;
    public float PlanarReflectionStrength;
    public float PlanarReflectionDistortion;
    public float WetnessHeightMeters;
    public float WetnessDarkening;
    public float WetnessRoughnessCap;
    public float CausticsStrength;
    public float CausticsScale;

    internal static unsafe NativeWaterSurfaceV3 From(in WaterSurface surface) => new()
    {
        StructSize = (uint)sizeof(NativeWaterSurfaceV3),
        PosX = surface.Position.X,
        PosY = surface.Position.Y,
        PosZ = surface.Position.Z,
        EulerX = surface.EulerRadians.X,
        EulerY = surface.EulerRadians.Y,
        EulerZ = surface.EulerRadians.Z,
        HalfExtentX = surface.HalfExtents.X,
        HalfExtentZ = surface.HalfExtents.Y,
        ShallowR = surface.ShallowColor.X,
        ShallowG = surface.ShallowColor.Y,
        ShallowB = surface.ShallowColor.Z,
        ShallowDepthMeters = surface.ShallowDepthMeters,
        DeepR = surface.DeepColor.X,
        DeepG = surface.DeepColor.Y,
        DeepB = surface.DeepColor.Z,
        MaxOpacity = surface.MaxOpacity,
        FoamR = surface.FoamColor.X,
        FoamG = surface.FoamColor.Y,
        FoamB = surface.FoamColor.Z,
        FoamIntensity = surface.FoamIntensity,
        DepthAbsorption = surface.DepthAbsorption,
        FoamDepthMeters = surface.FoamDepthMeters,
        FoamScale = surface.FoamScale,
        ShoreWashSpeed = surface.ShoreWashSpeed,
        WaveScale = surface.WaveScale,
        WaveStrength = surface.WaveStrength,
        WaveSpeed = surface.WaveSpeed,
        VertexWaveAmplitude = surface.VertexWaveAmplitude,
        FlowDirX = surface.FlowDirection.X,
        FlowDirZ = surface.FlowDirection.Y,
        RefractionStrength = surface.RefractionStrength,
        FresnelBias = surface.FresnelBias,
        Roughness = surface.Roughness,
        SunSpecularStrength = surface.SunSpecularStrength,
        TimeSeconds = surface.TimeSeconds,
        EdgeFadeDepth = surface.EdgeFadeDepth,
        SortOrder = surface.SortOrder,
        ReflectionStrength = surface.ReflectionStrength,
        ReflectionMaxDistance = surface.ReflectionMaxDistance,
        ReflectionThickness = surface.ReflectionThickness,
        ReflectionDistortion = surface.ReflectionDistortion,
        NormalMapScale = surface.NormalMapScale,
        NormalMapStrength = surface.NormalMapStrength,
        NormalDetailScale = surface.NormalDetailScale,
        NormalFlowSpeed = surface.NormalFlowSpeed,
        NormalMapTextureHandle = surface.NormalMapTextureHandle,
        FlowMapTextureHandle = surface.FlowMapTextureHandle,
        FlowMapStrength = surface.FlowMapStrength,
        FlowCycleSpeed = surface.FlowCycleSpeed,
        FlowFoamBoost = surface.FlowFoamBoost,
        PlanarReflectionStrength = surface.PlanarReflectionStrength,
        PlanarReflectionDistortion = surface.PlanarReflectionDistortion,
        WetnessHeightMeters = surface.WetnessHeightMeters,
        WetnessDarkening = surface.WetnessDarkening,
        WetnessRoughnessCap = surface.WetnessRoughnessCap,
        CausticsStrength = surface.CausticsStrength,
        CausticsScale = surface.CausticsScale,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeTerrainBaseBlendV1
{
    public uint StructSize;
    public float BoundsMinX;
    public float BoundsMinZ;
    public float BoundsMaxX;
    public float BoundsMaxZ;
    public float HeightMinY;
    public float HeightMaxY;
    public float BlendHeightMeters;
    public float BlendStrength;
    public float NoiseScale;
    public float ContactDarkening;
    public uint Width;
    public uint Height;
    public byte* HeightMaskRgba8;
    public byte* AlbedoSrgbRgba8;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFoliageSpeciesV1
{
    public float WidthMeters;
    public float HeightMinMeters;
    public float HeightMaxMeters;
    public float FadeStartMeters;
    public float MaxDistanceMeters;
    public float WindAmplitude;
    public float RootTerrainBlend;
    public float DensityScale;
    public float BaseColorR;
    public float BaseColorG;
    public float BaseColorB;
    public float TipColorR;
    public float TipColorG;
    public float TipColorB;
    public float Roughness;
    public uint BladeStyle;

    public static NativeFoliageSpeciesV1 From(in FoliageSpecies s) => new()
    {
        WidthMeters = s.WidthMeters,
        HeightMinMeters = s.HeightMinMeters,
        HeightMaxMeters = s.HeightMaxMeters,
        FadeStartMeters = s.FadeStartMeters,
        MaxDistanceMeters = s.MaxDistanceMeters,
        WindAmplitude = s.WindAmplitude,
        RootTerrainBlend = s.RootTerrainBlend,
        DensityScale = s.DensityScale,
        BaseColorR = s.BaseColorLinear.X,
        BaseColorG = s.BaseColorLinear.Y,
        BaseColorB = s.BaseColorLinear.Z,
        TipColorR = s.TipColorLinear.X,
        TipColorG = s.TipColorLinear.Y,
        TipColorB = s.TipColorLinear.Z,
        Roughness = s.Roughness,
        BladeStyle = (uint)s.BladeStyle,
    };
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeFoliageFieldV1
{
    public uint StructSize;
    public float BoundsMinX;
    public float BoundsMinZ;
    public float BoundsMaxX;
    public float BoundsMaxZ;
    public float HeightMinY;
    public float HeightMaxY;
    public float GridSpacingMeters;
    public uint GridHalfCells;
    public uint MaxInstances;
    public float GlobalDensity;
    public float NormalUpBias;
    public float RootAo;
    public float WindScale;
    public uint Seed;
    public uint Width;
    public uint Height;
    public uint Reserved;
    public NativeFoliageSpeciesV1 Species0;
    public NativeFoliageSpeciesV1 Species1;
    public NativeFoliageSpeciesV1 Species2;
    public NativeFoliageSpeciesV1 Species3;
    public byte* HeightMaskRgba8;
    public byte* DensityRgba8;
    public byte* GroundAlbedoSrgbRgba8;
}

// 80-byte sequential layout matching AtlantisColorGradingV1 in atlantis_runtime_capi.h (Spec 0342 / C ABI v1.32).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeColorGradingV1
{
    public uint StructSize;
    public uint ToneMapOperator;
    public float ExposureBiasEv;
    public float Contrast;
    public float Saturation;
    public float Temperature;
    public float Tint;
    public float AgxPunchy;
    public float LiftR;
    public float LiftG;
    public float LiftB;
    public float FogSunInscatter;
    public float GammaR;
    public float GammaG;
    public float GammaB;
    public uint Flags;
    public float GainR;
    public float GainG;
    public float GainB;
    public uint Reserved;

    public static NativeColorGradingV1 From(in ColorGradingSettings s)
    {
        // Guard zero-initialized default(Vector3) for gamma/gain as identity 1.0.
        Vector3 gamma = s.GammaRgb == default ? Vector3.One : s.GammaRgb;
        Vector3 gain = s.GainRgb == default ? Vector3.One : s.GainRgb;
        return new()
        {
            StructSize = (uint)sizeof(NativeColorGradingV1),
            ToneMapOperator = (uint)s.ToneMapOperator,
            ExposureBiasEv = s.ExposureBiasEv,
            Contrast = s.Contrast,
            Saturation = s.Saturation,
            Temperature = s.Temperature,
            Tint = s.Tint,
            AgxPunchy = s.AgxPunchy,
            LiftR = s.LiftRgb.X,
            LiftG = s.LiftRgb.Y,
            LiftB = s.LiftRgb.Z,
            FogSunInscatter = s.FogSunInscatter,
            GammaR = gamma.X,
            GammaG = gamma.Y,
            GammaB = gamma.Z,
            Flags = 0u,
            GainR = gain.X,
            GainG = gain.Y,
            GainB = gain.Z,
            Reserved = 0u,
        };
    }
}

// 80-byte sequential layout matching AtlantisVolumetricFogV1 in atlantis_runtime_capi.h (Spec 0349 / C ABI v1.36).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeVolumetricFogV1
{
    public uint StructSize;
    public uint Enabled;
    public float Density;
    public float Anisotropy;
    public float AlbedoR;
    public float AlbedoG;
    public float AlbedoB;
    public float ExtinctionScale;
    public float HeightBase;
    public float HeightFalloff;
    public float MaxDistance;
    public float GiContribution;
    public float SunScatteringScale;
    public float LocalLightScatteringScale;
    public float TemporalBlend;
    public float AffectSky;
    public float AmbientEmissionR;
    public float AmbientEmissionG;
    public float AmbientEmissionB;
    public uint Flags;

    public static NativeVolumetricFogV1 From(in VolumetricFogSettings s)
    {
        Vector3 albedo = s.AlbedoRgb == default ? new Vector3(0.90f, 0.92f, 0.96f) : s.AlbedoRgb;
        return new()
        {
            StructSize = (uint)sizeof(NativeVolumetricFogV1),
            Enabled = s.Enabled ? 1u : 0u,
            Density = s.Density,
            Anisotropy = s.Anisotropy,
            AlbedoR = albedo.X,
            AlbedoG = albedo.Y,
            AlbedoB = albedo.Z,
            ExtinctionScale = s.ExtinctionScale,
            HeightBase = s.HeightBase,
            HeightFalloff = s.HeightFalloff,
            MaxDistance = s.MaxDistance,
            GiContribution = s.GiContribution,
            SunScatteringScale = s.SunScatteringScale,
            LocalLightScatteringScale = s.LocalLightScatteringScale,
            TemporalBlend = s.TemporalBlend,
            AffectSky = s.AffectSky,
            AmbientEmissionR = s.AmbientEmissionRgb.X,
            AmbientEmissionG = s.AmbientEmissionRgb.Y,
            AmbientEmissionB = s.AmbientEmissionRgb.Z,
            Flags = 0u,
        };
    }
}

// 112-byte sequential layout matching AtlantisSkyAtmosphereV1 in atlantis_runtime_capi.h (Spec 0356 / C ABI v1.40).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSkyAtmosphereV1
{
    public const uint FlagEnabled = 1u << 0;
    public const uint FlagDriveAmbientSh = 1u << 1;

    public uint StructSize;
    public uint Flags;
    public float Turbidity;
    public float RayleighScale;
    public float MieScale;
    public float MieG;
    public float SunDiskIntensity;
    public float SunDiskAngularRadiusDeg;
    public float Exposure;
    public float ZenithTintR, ZenithTintG, ZenithTintB;
    public float GroundHorizonBlend;
    public float HorizonTintR, HorizonTintG, HorizonTintB;
    public float CloudLayerOpacity;
    public float GroundAlbedoR, GroundAlbedoG, GroundAlbedoB;
    public float CloudSilverLining;
    public float CloudCoverage;
    public float CloudShadowStrength;
    public float CloudScaleMeters;
    public float CloudSharpness;
    public float CloudAltitudeMeters;
    public float CloudWindOffsetX, CloudWindOffsetZ;

    public static NativeSkyAtmosphereV1 From(in SkyAtmosphereSettings s)
    {
        Vector3 zenith = s.ZenithTint == default ? Vector3.One : s.ZenithTint;
        Vector3 horizon = s.HorizonTint == default ? new Vector3(0.82f, 0.88f, 0.96f) : s.HorizonTint;
        Vector3 ground = s.GroundAlbedo == default ? new Vector3(0.14f, 0.15f, 0.13f) : s.GroundAlbedo;
        uint flags = (s.Enabled ? FlagEnabled : 0u) | (s.DriveAmbientSh ? FlagDriveAmbientSh : 0u);
        return new()
        {
            StructSize = (uint)sizeof(NativeSkyAtmosphereV1),
            Flags = flags,
            Turbidity = s.Turbidity,
            RayleighScale = s.RayleighScale,
            MieScale = s.MieScale,
            MieG = s.MieG,
            SunDiskIntensity = s.SunDiskIntensity,
            SunDiskAngularRadiusDeg = s.SunDiskAngularRadiusDeg,
            Exposure = s.Exposure,
            ZenithTintR = zenith.X,
            ZenithTintG = zenith.Y,
            ZenithTintB = zenith.Z,
            GroundHorizonBlend = s.GroundHorizonBlend,
            HorizonTintR = horizon.X,
            HorizonTintG = horizon.Y,
            HorizonTintB = horizon.Z,
            CloudLayerOpacity = s.CloudLayerOpacity,
            GroundAlbedoR = ground.X,
            GroundAlbedoG = ground.Y,
            GroundAlbedoB = ground.Z,
            CloudSilverLining = s.CloudSilverLining,
            CloudCoverage = s.CloudCoverage,
            CloudShadowStrength = s.CloudShadowStrength,
            CloudScaleMeters = s.CloudScaleMeters,
            CloudSharpness = s.CloudSharpness,
            CloudAltitudeMeters = s.CloudAltitudeMeters,
            CloudWindOffsetX = s.CloudWindOffsetXZ.X,
            CloudWindOffsetZ = s.CloudWindOffsetXZ.Y,
        };
    }
}

// 80-byte sequential layout matching AtlantisGiStatsV1 in atlantis_runtime_capi.h (Spec 0358 R3 / C ABI v1.41).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeGiStatsV1
{
    public uint StructSize;
    public uint RenderPath;
    public uint GiQualityTier;
    public uint DiffuseGiMode;
    public uint SpecularGiMode;
    public uint DebugView;
    public uint ActiveFlags;
    public uint NearRomaResolution;
    public ulong DiffuseGiVramBytes;
    public ulong SpecularGiVramBytes;
    public uint NearSurfaceRecords;
    public uint FarSurfaceRecords;
    public uint FarFieldDimX;
    public uint FarFieldDimZ;
    public uint FarFieldSlots;
    public uint SurfelCapacity;
    public uint AreaLightCount;
    public uint Reserved;
}

// 24-byte sequential layout matching AtlantisSurfaceRealismV1 in atlantis_runtime_capi.h (Spec 0360 R3 / C ABI v1.43).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSurfaceRealismV1
{
    public uint StructSize;
    public uint Flags;
    public float ShadowSoftnessTan;
    public float ShadowMaxPenumbraTexels;
    public float FoliageTranslucency;
    public float WaterRainIntensity;

    public static NativeSurfaceRealismV1 From(in SurfaceRealismSettings s) => new()
    {
        StructSize = (uint)sizeof(NativeSurfaceRealismV1),
        Flags = 0u,
        ShadowSoftnessTan = s.ShadowSoftnessTan,
        ShadowMaxPenumbraTexels = s.ShadowMaxPenumbraTexels,
        FoliageTranslucency = s.FoliageTranslucency,
        WaterRainIntensity = s.WaterRainIntensity,
    };
}

// 104-byte sequential layout matching AtlantisEntityBindingStateV1 in atlantis_runtime_capi.h (Spec 0364 R1 / C ABI v1.46).
[StructLayout(LayoutKind.Sequential)]
internal struct NativeEntityBindingStateV1
{
    public const uint FlagExists = 1u << 0;
    public const uint FlagActive = 1u << 1;
    public const uint FlagHasParent = 1u << 2;
    public const uint FlagHasParentWorldMatrix = 1u << 3;

    public uint StructSize;
    public uint Flags;
    public ulong Generation;
    public NativeGuid ParentGuid;
    public float M0, M1, M2, M3;
    public float M4, M5, M6, M7;
    public float M8, M9, M10, M11;
    public float M12, M13, M14, M15;
    public uint Reserved0;
    public uint Reserved1;
}
