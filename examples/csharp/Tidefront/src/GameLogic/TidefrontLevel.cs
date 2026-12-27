using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Tidefront.GameLogic;

// Static GUIDs, deterministic math, frustum projection, and domain-isolated PRNG for Tidefront.
public static class TidefrontLevel
{
    public const int TickRateHz = 60;
    public const float FixedDeltaTime = 1.0f / TickRateHz;
    public const int HandlerRegistryVersion = 1;
    public const ulong DefaultScheduleEndTick = 3600UL;
    public const ulong DefaultWindowLengthTicks = 20UL * TickRateHz;
    public const ulong DefaultTailObservationTicks = 15UL * TickRateHz;
    public const ulong DefaultBreatherMinTicks = 3UL * TickRateHz;
    public const int DefaultMaxConcurrent = 6;
    public const float SpawnX = 14.0f;
    public const float HarborX = -12.0f;
    public const float CameraFovYRadians = 1.04719758f;
    public const float CameraAspect = 16.0f / 9.0f;
    public const float CameraNearZ = 0.5f;
    public const float CameraFarZ = 140.0f;

    public static readonly AssetGuid LevelSceneGuid = AssetGuid.Parse("32800000-0000-4000-8000-000000000001");
    public static readonly AssetGuid BlockMeshGuid = AssetGuid.Parse("32800000-0000-4000-8000-000000000003");
    public static readonly EntityGuid CameraEntity = EntityGuid.Parse("32800000-0000-4000-8000-000000000102");
    public static readonly EntityGuid TurretAnchorEntity = EntityGuid.Parse("32800000-0000-4000-8000-000000000105");
    public static readonly EntityGuid HarborGoalEntity = EntityGuid.Parse("32800000-0000-4000-8000-000000000401");

    public static readonly EntityGuid[] TurretEntities =
    {
        EntityGuid.Parse("32800000-0000-4000-8000-000000000201"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000202"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000203"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000204"),
    };

    public static readonly EntityGuid[] TurretBarrelEntities =
    {
        EntityGuid.Parse("32800000-0000-4000-8000-000000000211"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000212"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000213"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000214"),
    };

    public static readonly EntityGuid[] WritableBuoyEntities =
    {
        EntityGuid.Parse("32800000-0000-4000-8000-000000000301"),
        EntityGuid.Parse("32800000-0000-4000-8000-000000000302"),
    };

    public static readonly float[] LaneZ = { -5.0f, 0.0f, 5.0f };
    public static readonly Vector3 BaselineCameraPosition = new(0.0f, 22.0f, 24.0f);
    public static readonly Vector3 BaselineCameraEuler = new(-0.72f, 0.0f, 0.0f);

    // Derives a deterministic EntityGuid strictly from spawnId so reordering never mutates identity.
    public static EntityGuid DeriveSpawnEntityGuid(string spawnId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("tidefront.spawn:" + spawnId));
        Span<byte> g = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(g);
        g[6] = (byte)((g[6] & 0x0F) | 0x40);
        g[8] = (byte)((g[8] & 0x3F) | 0x80);
        return new EntityGuid(new Guid(g));
    }

    // Matches Atlantis World TRS order: T * Ry(yaw) * Rx(pitch) * Rz(roll) * S.
    public static Matrix4x4 ComposeTrs(in TransformData t)
    {
        Matrix4x4 s = Matrix4x4.CreateScale(t.Scale);
        Matrix4x4 r = Matrix4x4.CreateRotationZ(t.EulerAnglesRadians.Z)
                    * Matrix4x4.CreateRotationX(t.EulerAnglesRadians.X)
                    * Matrix4x4.CreateRotationY(t.EulerAnglesRadians.Y);
        Matrix4x4 tr = Matrix4x4.CreateTranslation(t.Position);
        return s * r * tr;
    }

    // Composes parent-child transforms in row-vector System.Numerics convention (child * parent).
    public static Matrix4x4 ComposeWorld(in TransformData parent, in TransformData child) =>
        ComposeTrs(child) * ComposeTrs(parent);

    public static Vector3 ExtractTranslation(in Matrix4x4 world) => new(world.M41, world.M42, world.M43);

    // Computes right-handed view-projection matrix for unoccluded fixed-camera frustum intersection.
    public static Matrix4x4 BuildBaselineViewProjection(in TransformData camera)
    {
        Matrix4x4 camWorld = ComposeTrs(camera);
        if (!Matrix4x4.Invert(camWorld, out Matrix4x4 view)) view = Matrix4x4.Identity;
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfView(CameraFovYRadians, CameraAspect, CameraNearZ, CameraFarZ);
        return view * proj;
    }

    // Conservative 8-corner clip-space overlap test against standard NDC box [-w, w] x [-w, w] x [0, w].
    public static bool IsAabbInFrustum(in Matrix4x4 viewProj, Vector3 center, Vector3 halfExtents)
    {
        int outLeft = 0, outRight = 0, outBottom = 0, outTop = 0, outNear = 0, outFar = 0;
        for (int i = 0; i < 8; ++i)
        {
            float sx = (i & 1) == 0 ? -halfExtents.X : halfExtents.X;
            float sy = (i & 2) == 0 ? -halfExtents.Y : halfExtents.Y;
            float sz = (i & 4) == 0 ? -halfExtents.Z : halfExtents.Z;
            Vector4 clip = Vector4.Transform(new Vector4(center.X + sx, center.Y + sy, center.Z + sz, 1.0f), viewProj);
            if (clip.X < -clip.W) outLeft++;
            if (clip.X > clip.W) outRight++;
            if (clip.Y < -clip.W) outBottom++;
            if (clip.Y > clip.W) outTop++;
            if (clip.Z < 0.0f) outNear++;
            if (clip.Z > clip.W) outFar++;
        }
        return outLeft < 8 && outRight < 8 && outBottom < 8 && outTop < 8 && outNear < 8 && outFar < 8;
    }

    // Deterministic SplitMix64 keyed by (baseSeed, domain, logicalId) preventing cross-wave RNG bleed.
    public static ulong NextIsolatedRoll(ulong baseSeed, string domain, string logicalId, uint stepIndex)
    {
        ulong h = baseSeed ^ 0x9E3779B97F4A7C15UL;
        h = MixString(h, domain);
        h = MixString(h, logicalId);
        h ^= stepIndex * 0xBF58476D1CE4E5B9UL;
        return SplitMix64(h);
    }

    private static ulong MixString(ulong seed, string text)
    {
        ulong h = seed;
        foreach (char ch in text)
        {
            h ^= ch;
            h *= 0x100000001B3UL;
        }
        return h;
    }

    private static ulong SplitMix64(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
