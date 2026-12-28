using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Experiment.Authoring;

namespace Atlantis.WebExport.Authoring;

// Matches Atlantis World and Three.js YXZ TRS math (T * Ry * Rx * Rz * S) to <= 1e-5 world-matrix parity.
public static class GltfTransformMath
{
    public static float[] EulerYxzToCanonicalQuaternion(float[] eulerYxz)
    {
        Quaternion q = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(eulerYxz[1], eulerYxz[0], eulerYxz[2]));
        // Canonical hemisphere (w >= 0) guarantees deterministic sign across repeated exports.
        if (q.W < 0f || (q.W == 0f && (q.X < 0f || (q.X == 0f && (q.Y < 0f || (q.Y == 0f && q.Z < 0f))))))
            q = -q;
        return new[] { CleanZero(q.X), CleanZero(q.Y), CleanZero(q.Z), CleanZero(q.W) };
    }

    public static Matrix4x4 ComposeLocalTrs(float[] pos, float[] eulerYxz, float[] scale)
    {
        Matrix4x4 s = Matrix4x4.CreateScale(scale[0], scale[1], scale[2]);
        Matrix4x4 r = Matrix4x4.CreateRotationZ(eulerYxz[2])
                    * Matrix4x4.CreateRotationX(eulerYxz[0])
                    * Matrix4x4.CreateRotationY(eulerYxz[1]);
        Matrix4x4 t = Matrix4x4.CreateTranslation(pos[0], pos[1], pos[2]);
        return s * r * t;
    }

    public static Matrix4x4 ComposeLocalFromQuaternion(float[] pos, float[] quatXyzw, float[] scale)
    {
        var q = new Quaternion(quatXyzw[0], quatXyzw[1], quatXyzw[2], quatXyzw[3]);
        return Matrix4x4.CreateScale(scale[0], scale[1], scale[2])
             * Matrix4x4.CreateFromQuaternion(q)
             * Matrix4x4.CreateTranslation(pos[0], pos[1], pos[2]);
    }

    public static Dictionary<int, Matrix4x4> ComputeWorldMatrices(IReadOnlyList<SceneNodeView> nodes)
    {
        var byId = new Dictionary<int, SceneNodeView>(nodes.Count);
        foreach (SceneNodeView n in nodes) byId[n.NodeId] = n;
        var cache = new Dictionary<int, Matrix4x4>(nodes.Count);
        var visiting = new HashSet<int>();

        Matrix4x4 Resolve(SceneNodeView node)
        {
            if (cache.TryGetValue(node.NodeId, out Matrix4x4 existing)) return existing;
            if (!visiting.Add(node.NodeId))
                throw new InvalidOperationException($"Cycle detected in scene parent chain at node_id={node.NodeId}.");
            Matrix4x4 local = ComposeLocalTrs(node.Position, node.Rotation, node.Scale);
            Matrix4x4 world = node.ParentNodeId.HasValue && byId.TryGetValue(node.ParentNodeId.Value, out SceneNodeView? parent)
                ? local * Resolve(parent)
                : local;
            visiting.Remove(node.NodeId);
            cache[node.NodeId] = world;
            return world;
        }

        foreach (SceneNodeView n in nodes) Resolve(n);
        return cache;
    }

    // System.Numerics row-vector Matrix4x4 flattened in row order matches column-major glTF/Three.js Matrix4.elements.
    public static float[] ToColumnMajor16(in Matrix4x4 m) => new[]
    {
        CleanZero(m.M11), CleanZero(m.M12), CleanZero(m.M13), CleanZero(m.M14),
        CleanZero(m.M21), CleanZero(m.M22), CleanZero(m.M23), CleanZero(m.M24),
        CleanZero(m.M31), CleanZero(m.M32), CleanZero(m.M33), CleanZero(m.M34),
        CleanZero(m.M41), CleanZero(m.M42), CleanZero(m.M43), CleanZero(m.M44),
    };

    public static float CleanZero(float v) => v == 0f ? 0f : v;
}
