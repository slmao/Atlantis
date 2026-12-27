using System;
using System.IO;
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

    // Matches Atlantis scene_extraction.cpp look-at basis and Vulkan right-handed Y-flipped [0, 1] projection.
    public static Matrix4x4 BuildBaselineViewProjection(
        in TransformData camera,
        float fovYRadians = CameraFovYRadians,
        float aspect = CameraAspect,
        float nearZ = CameraNearZ,
        float farZ = CameraFarZ)
    {
        const float degenerateEps = 1e-6f;
        Matrix4x4 camWorld = ComposeTrs(camera);
        // Column 2 of column-vector C++ cameraWorldMatrix == Row 3 of row-vector System.Numerics camWorld.
        Vector3 negCol2 = new(-camWorld.M31, -camWorld.M32, -camWorld.M33);
        float forwardLen = negCol2.Length();
        if (!float.IsFinite(forwardLen) || forwardLen < degenerateEps)
            throw new InvalidDataException("[TF007] Degenerate camera forward vector.");
        Vector3 forward = negCol2 / forwardLen;
        Vector3 eye = new(camWorld.M41, camWorld.M42, camWorld.M43);

        Vector3 right = Vector3.Cross(forward, Vector3.UnitY);
        float rightLen = right.Length();
        if (!float.IsFinite(rightLen) || rightLen < degenerateEps)
            throw new InvalidDataException("[TF008] Degenerate camera basis (forward parallel to world up).");
        Vector3 s = right / rightLen;
        Vector3 u = Vector3.Cross(s, forward);

        Matrix4x4 view = new(
            s.X, u.X, -forward.X, 0.0f,
            s.Y, u.Y, -forward.Y, 0.0f,
            s.Z, u.Z, -forward.Z, 0.0f,
            -Vector3.Dot(s, eye), -Vector3.Dot(u, eye), Vector3.Dot(forward, eye), 1.0f);

        float f = 1.0f / MathF.Tan(fovYRadians * 0.5f);
        Matrix4x4 proj = new(
            f / aspect, 0.0f, 0.0f, 0.0f,
            0.0f, -f, 0.0f, 0.0f,
            0.0f, 0.0f, farZ / (nearZ - farZ), -1.0f,
            0.0f, 0.0f, (nearZ * farZ) / (nearZ - farZ), 0.0f);
        return view * proj;
    }

    // Matches Atlantis frustum_culling.cpp overlapsClipBox with Vulkan 6 half-spaces and -1e-4 support tolerance.
    public static bool IsAabbInFrustum(in Matrix4x4 viewProj, Vector3 center, Vector3 halfExtents)
    {
        const float supportEps = -0.0001f;
        if (!AllFinite(viewProj) || !AllFinite(center) || !AllFinite(halfExtents) ||
            halfExtents.X < 0.0f || halfExtents.Y < 0.0f || halfExtents.Z < 0.0f)
            return true;

        Vector3 min = center - halfExtents;
        Vector3 max = center + halfExtents;
        // Row-vector clip = [x y z 1] * viewProj; plane support over [min, max] matches C++ overlapsClipBox.
        return PlaneOverlaps(viewProj, 1f, 0f, 0f, 1f, min, max, supportEps)
            && PlaneOverlaps(viewProj, -1f, 0f, 0f, 1f, min, max, supportEps)
            && PlaneOverlaps(viewProj, 0f, 1f, 0f, 1f, min, max, supportEps)
            && PlaneOverlaps(viewProj, 0f, -1f, 0f, 1f, min, max, supportEps)
            && PlaneOverlaps(viewProj, 0f, 0f, 1f, 0f, min, max, supportEps)
            && PlaneOverlaps(viewProj, 0f, 0f, -1f, 1f, min, max, supportEps);
    }

    public static bool MatrixEqualWithin(in Matrix4x4 a, in Matrix4x4 b, float epsilon, out int firstElementIndex, out float actualValue, out float expectedValue)
    {
        Span<float> av = stackalloc float[16] { a.M11, a.M12, a.M13, a.M14, a.M21, a.M22, a.M23, a.M24, a.M31, a.M32, a.M33, a.M34, a.M41, a.M42, a.M43, a.M44 };
        Span<float> bv = stackalloc float[16] { b.M11, b.M12, b.M13, b.M14, b.M21, b.M22, b.M23, b.M24, b.M31, b.M32, b.M33, b.M34, b.M41, b.M42, b.M43, b.M44 };
        for (int i = 0; i < 16; ++i)
        {
            if (!float.IsFinite(av[i]) || !float.IsFinite(bv[i]) || MathF.Abs(av[i] - bv[i]) > epsilon)
            {
                firstElementIndex = i;
                actualValue = av[i];
                expectedValue = bv[i];
                return false;
            }
        }
        firstElementIndex = -1;
        actualValue = 0f;
        expectedValue = 0f;
        return true;
    }

    private static bool PlaneOverlaps(in Matrix4x4 m, float px, float py, float pz, float pw, Vector3 min, Vector3 max, float eps)
    {
        float support = px * m.M41 + py * m.M42 + pz * m.M43 + pw * m.M44;
        float cx = px * m.M11 + py * m.M12 + pz * m.M13 + pw * m.M14;
        float cy = px * m.M21 + py * m.M22 + pz * m.M23 + pw * m.M24;
        float cz = px * m.M31 + py * m.M32 + pz * m.M33 + pw * m.M34;
        support += cx * (cx < 0.0f ? min.X : max.X);
        support += cy * (cy < 0.0f ? min.Y : max.Y);
        support += cz * (cz < 0.0f ? min.Z : max.Z);
        return support >= eps;
    }

    private static bool AllFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool AllFinite(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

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
