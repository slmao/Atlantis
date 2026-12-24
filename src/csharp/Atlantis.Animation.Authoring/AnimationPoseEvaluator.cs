using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Atlantis.Animation.Authoring;

public enum AnimPoseAuditStatus
{
    NotMeasured = 0,
    Measured = 1,
}

public enum AnimTrackProperty : byte
{
    Translation = 0,
    Rotation = 1,
    Scale = 2,
}

public enum AnimTrackInterpolation : byte
{
    Step = 0,
    Linear = 1,
    CubicSpline = 2,
}

public readonly record struct AnimJointTrs(
    float Tx, float Ty, float Tz,
    float Rx, float Ry, float Rz, float Rw,
    float Sx, float Sy, float Sz)
{
    public static readonly AnimJointTrs Identity = new(0f, 0f, 0f, 0f, 0f, 0f, 1f, 1f, 1f, 1f);

    public static AnimJointTrs FromArrays(float[]? t, float[]? r, float[]? s)
    {
        float tx = t is { Length: >= 3 } ? t[0] : 0f;
        float ty = t is { Length: >= 3 } ? t[1] : 0f;
        float tz = t is { Length: >= 3 } ? t[2] : 0f;
        float rx = r is { Length: >= 4 } ? r[0] : 0f;
        float ry = r is { Length: >= 4 } ? r[1] : 0f;
        float rz = r is { Length: >= 4 } ? r[2] : 0f;
        float rw = r is { Length: >= 4 } ? r[3] : 1f;
        float sx = s is { Length: >= 3 } ? s[0] : 1f;
        float sy = s is { Length: >= 3 } ? s[1] : 1f;
        float sz = s is { Length: >= 3 } ? s[2] : 1f;
        var q = AnimPoseMath.NormalizeQuat(rx, ry, rz, rw);
        return new AnimJointTrs(tx, ty, tz, q.X, q.Y, q.Z, q.W, sx, sy, sz);
    }
}

public sealed class AnimClipChannelData
{
    public int TargetJointIndex { get; init; } = -1;
    public string TargetBoneName { get; init; } = string.Empty;
    public AnimTrackProperty Property { get; init; }
    public AnimTrackInterpolation Interpolation { get; init; } = AnimTrackInterpolation.Linear;
    public float[] Times { get; init; } = Array.Empty<float>();
    public float[] Values { get; init; } = Array.Empty<float>();
}

public sealed class AnimClipTrackData
{
    public string ClipId { get; init; } = string.Empty;
    public string SourceGuid { get; init; } = string.Empty;
    public string ClipName { get; init; } = string.Empty;
    public float DurationSeconds { get; init; }
    public List<AnimClipChannelData> Channels { get; init; } = new();
}

public readonly record struct AnimPoseEvalSample(
    string ClipId,
    string ClipName,
    float TimeSeconds,
    float Weight,
    bool Looping,
    string SourceGuid = "");

public sealed class AnimEvaluatedPose
{
    public AnimJointTrs[] LocalPoses { get; init; } = Array.Empty<AnimJointTrs>();
    public float[][] GlobalMatrices { get; init; } = Array.Empty<float[]>();
}

public interface IAnimPoseEvaluator
{
    bool TryEvaluateTick(
        SkeletonDescriptorDoc skeleton,
        IReadOnlyList<AnimPoseEvalSample> baseSamples,
        AnimPoseEvalSample? overlaySample,
        float[]? overlayMaskWeights,
        float overlayWeight,
        out AnimEvaluatedPose basePose,
        out AnimEvaluatedPose finalPose,
        out string? failureReason);
}

// Pure-managed pose/FK/mask math matching C++ atlantis::asset_system animation_eval.cpp bit-for-bit.
public static class AnimPoseMath
{
    public static (float X, float Y, float Z, float W) NormalizeQuat(float x, float y, float z, float w)
    {
        float len = MathF.Sqrt(x * x + y * y + z * z + w * w);
        if (len <= 1e-8f || !float.IsFinite(len)) return (0f, 0f, 0f, 1f);
        float inv = 1f / len;
        return (x * inv, y * inv, z * inv, w * inv);
    }

    public static (float X, float Y, float Z, float W) SlerpQuat(
        (float X, float Y, float Z, float W) a,
        (float X, float Y, float Z, float W) b,
        float t)
    {
        a = NormalizeQuat(a.X, a.Y, a.Z, a.W);
        b = NormalizeQuat(b.X, b.Y, b.Z, b.W);
        float dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        if (dot < 0f)
        {
            dot = -dot;
            b = (-b.X, -b.Y, -b.Z, -b.W);
        }
        if (dot > 0.9995f)
        {
            return NormalizeQuat(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t);
        }
        float theta = MathF.Acos(Math.Clamp(dot, -1f, 1f));
        float sinTheta = MathF.Sin(theta);
        float w0 = MathF.Sin((1f - t) * theta) / sinTheta;
        float w1 = MathF.Sin(t * theta) / sinTheta;
        return NormalizeQuat(
            w0 * a.X + w1 * b.X,
            w0 * a.Y + w1 * b.Y,
            w0 * a.Z + w1 * b.Z,
            w0 * a.W + w1 * b.W);
    }

    public static float[] IdentityMat4() => new[]
    {
        1f, 0f, 0f, 0f,
        0f, 1f, 0f, 0f,
        0f, 0f, 1f, 0f,
        0f, 0f, 0f, 1f,
    };

    public static float[] TranslationMat4(float x, float y, float z) => new[]
    {
        1f, 0f, 0f, 0f,
        0f, 1f, 0f, 0f,
        0f, 0f, 1f, 0f,
        x, y, z, 1f,
    };

    public static float[] ComposeTrsMat4(in AnimJointTrs p)
    {
        var q = NormalizeQuat(p.Rx, p.Ry, p.Rz, p.Rw);
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        float xx = x * x, yy = y * y, zz = z * z;
        float xy = x * y, xz = x * z, yz = y * z;
        float wx = w * x, wy = w * y, wz = w * z;
        float sx = p.Sx, sy = p.Sy, sz = p.Sz;
        return new[]
        {
            (1f - 2f * (yy + zz)) * sx, (2f * (xy + wz)) * sx, (2f * (xz - wy)) * sx, 0f,
            (2f * (xy - wz)) * sy, (1f - 2f * (xx + zz)) * sy, (2f * (yz + wx)) * sy, 0f,
            (2f * (xz + wy)) * sz, (2f * (yz - wx)) * sz, (1f - 2f * (xx + yy)) * sz, 0f,
            p.Tx, p.Ty, p.Tz, 1f,
        };
    }

    public static float[] MulMat4(float[] a, float[] b)
    {
        var r = new float[16];
        for (int col = 0; col < 4; ++col)
        {
            for (int row = 0; row < 4; ++row)
            {
                float sum = 0f;
                for (int k = 0; k < 4; ++k) sum += a[k * 4 + row] * b[col * 4 + k];
                r[col * 4 + row] = sum;
            }
        }
        return r;
    }

    public static float[] ExtractRotationQuat(float[] m)
    {
        float sx = MathF.Sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
        float sy = MathF.Sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
        float sz = MathF.Sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
        float invX = sx > 1e-8f ? 1f / sx : 0f;
        float invY = sy > 1e-8f ? 1f / sy : 0f;
        float invZ = sz > 1e-8f ? 1f / sz : 0f;
        float r00 = m[0] * invX, r10 = m[1] * invX, r20 = m[2] * invX;
        float r01 = m[4] * invY, r11 = m[5] * invY, r21 = m[6] * invY;
        float r02 = m[8] * invZ, r12 = m[9] * invZ, r22 = m[10] * invZ;

        float trace = r00 + r11 + r22;
        float qx, qy, qz, qw;
        if (trace > 0f)
        {
            float s = MathF.Sqrt(trace + 1f) * 2f;
            qx = (r21 - r12) / s; qy = (r02 - r20) / s; qz = (r10 - r01) / s; qw = 0.25f * s;
        }
        else if (r00 > r11 && r00 > r22)
        {
            float s = MathF.Sqrt(MathF.Max(1e-12f, 1f + r00 - r11 - r22)) * 2f;
            qx = 0.25f * s; qy = (r01 + r10) / s; qz = (r02 + r20) / s; qw = (r21 - r12) / s;
        }
        else if (r11 > r22)
        {
            float s = MathF.Sqrt(MathF.Max(1e-12f, 1f + r11 - r00 - r22)) * 2f;
            qx = (r01 + r10) / s; qy = 0.25f * s; qz = (r12 + r21) / s; qw = (r02 - r20) / s;
        }
        else
        {
            float s = MathF.Sqrt(MathF.Max(1e-12f, 1f + r22 - r00 - r11)) * 2f;
            qx = (r02 + r20) / s; qy = (r12 + r21) / s; qz = 0.25f * s; qw = (r10 - r01) / s;
        }
        var q = NormalizeQuat(qx, qy, qz, qw);
        return new[] { q.X, q.Y, q.Z, q.W };
    }

    public static AnimJointTrs[] InitializeBindPose(SkeletonDescriptorDoc skeleton)
    {
        int n = skeleton.Bones.Count;
        var pose = new AnimJointTrs[n];
        for (int i = 0; i < n; ++i)
        {
            SkeletonBoneDoc b = skeleton.Bones[i];
            pose[i] = AnimJointTrs.FromArrays(b.BindTranslation, b.BindRotation, b.BindScale);
        }
        return pose;
    }

    public static float[][] ComputeGlobalBoneMatrices(SkeletonDescriptorDoc skeleton, AnimJointTrs[] localPose)
    {
        int n = Math.Min(skeleton.Bones.Count, localPose.Length);
        var globals = new float[n][];
        var state = new byte[n]; // 0 = unvisited, 1 = visiting (cycle guard), 2 = done

        void Eval(int i)
        {
            if (state[i] == 2) return;
            if (state[i] == 1)
            {
                globals[i] = ComposeTrsMat4(localPose[i]);
                return;
            }
            state[i] = 1;
            float[] local = ComposeTrsMat4(localPose[i]);
            int parent = skeleton.Bones[i].ParentIndex;
            if (parent >= 0 && parent < n && parent != i && state[parent] != 1)
            {
                Eval(parent);
                globals[i] = MulMat4(globals[parent], local);
            }
            else
            {
                globals[i] = local;
            }
            state[i] = 2;
        }

        for (int i = 0; i < n; ++i) Eval(i);
        return globals;
    }

    public static float[][] ComputeBindBoneGlobalMatrices(SkeletonDescriptorDoc skeleton) =>
        ComputeGlobalBoneMatrices(skeleton, InitializeBindPose(skeleton));

    public static float[] EvaluateSocketWorldMatrix(
        float[] entityWorldColMajor,
        float[][] jointGlobals,
        int jointIndex,
        in AnimJointTrs localOffset)
    {
        float[] localMat = ComposeTrsMat4(localOffset);
        if (jointIndex < 0 || jointIndex >= jointGlobals.Length)
            return MulMat4(entityWorldColMajor, localMat);
        return MulMat4(entityWorldColMajor, MulMat4(jointGlobals[jointIndex], localMat));
    }

    public static float WrapAnimationTime(float timeSeconds, float durationSeconds, bool looping)
    {
        if (!float.IsFinite(timeSeconds) || !float.IsFinite(durationSeconds) || durationSeconds <= 0f) return 0f;
        if (!looping) return Math.Clamp(timeSeconds, 0f, durationSeconds);
        float wrapped = timeSeconds % durationSeconds;
        return wrapped < 0f ? wrapped + durationSeconds : wrapped;
    }

    public static AnimJointTrs[] BlendPoses(AnimJointTrs[] a, AnimJointTrs[] b, float alpha)
    {
        int n = Math.Min(a.Length, b.Length);
        float w = Math.Clamp(alpha, 0f, 1f);
        var outPose = new AnimJointTrs[n];
        for (int i = 0; i < n; ++i)
        {
            AnimJointTrs pa = a[i];
            AnimJointTrs pb = b[i];
            var q = SlerpQuat((pa.Rx, pa.Ry, pa.Rz, pa.Rw), (pb.Rx, pb.Ry, pb.Rz, pb.Rw), w);
            outPose[i] = new AnimJointTrs(
                pa.Tx + (pb.Tx - pa.Tx) * w, pa.Ty + (pb.Ty - pa.Ty) * w, pa.Tz + (pb.Tz - pa.Tz) * w,
                q.X, q.Y, q.Z, q.W,
                pa.Sx + (pb.Sx - pa.Sx) * w, pa.Sy + (pb.Sy - pa.Sy) * w, pa.Sz + (pb.Sz - pa.Sz) * w);
        }
        return outPose;
    }

    public static AnimJointTrs[] BlendPosesMulti(IReadOnlyList<AnimJointTrs[]> poses, IReadOnlyList<float> weights)
    {
        int count = Math.Min(poses.Count, weights.Count);
        var activeIndices = new List<int>(count);
        var activeWeights = new List<float>(count);
        float sum = 0f;
        int n = 0;
        for (int i = 0; i < count; ++i)
        {
            float w = weights[i];
            if (!float.IsFinite(w) || w <= 0f || poses[i].Length == 0) continue;
            n = activeIndices.Count == 0 ? poses[i].Length : Math.Min(n, poses[i].Length);
            activeIndices.Add(i);
            activeWeights.Add(w);
            sum += w;
        }
        if (activeIndices.Count == 0 || n == 0 || sum <= 1e-8f) return Array.Empty<AnimJointTrs>();
        if (activeIndices.Count == 1)
        {
            var copy = new AnimJointTrs[n];
            Array.Copy(poses[activeIndices[0]], copy, n);
            return copy;
        }
        if (activeIndices.Count == 2)
            return BlendPoses(poses[activeIndices[0]], poses[activeIndices[1]], activeWeights[1] / sum);

        float invSum = 1f / sum;
        var outPose = new AnimJointTrs[n];
        for (int j = 0; j < n; ++j)
        {
            float tx = 0f, ty = 0f, tz = 0f, sx = 0f, sy = 0f, sz = 0f;
            float qx = 0f, qy = 0f, qz = 0f, qw = 0f;
            AnimJointTrs refP = poses[activeIndices[0]][j];
            for (int a = 0; a < activeIndices.Count; ++a)
            {
                float wn = activeWeights[a] * invSum;
                AnimJointTrs jp = poses[activeIndices[a]][j];
                tx += jp.Tx * wn; ty += jp.Ty * wn; tz += jp.Tz * wn;
                sx += jp.Sx * wn; sy += jp.Sy * wn; sz += jp.Sz * wn;
                float dot = refP.Rx * jp.Rx + refP.Ry * jp.Ry + refP.Rz * jp.Rz + refP.Rw * jp.Rw;
                float sign = dot < 0f ? -wn : wn;
                qx += jp.Rx * sign; qy += jp.Ry * sign; qz += jp.Rz * sign; qw += jp.Rw * sign;
            }
            var q = NormalizeQuat(qx, qy, qz, qw);
            outPose[j] = new AnimJointTrs(tx, ty, tz, q.X, q.Y, q.Z, q.W, sx, sy, sz);
        }
        return outPose;
    }

    public static AnimJointTrs[] ApplyMaskedOverlay(
        AnimJointTrs[] basePose,
        AnimJointTrs[] overlayPose,
        float[]? jointWeights,
        float overlayWeight)
    {
        int n = Math.Min(basePose.Length, overlayPose.Length);
        var outPose = new AnimJointTrs[n];
        float layerW = float.IsFinite(overlayWeight) ? Math.Clamp(overlayWeight, 0f, 1f) : 0f;
        if (layerW <= 1e-6f)
        {
            Array.Copy(basePose, outPose, n);
            return outPose;
        }
        bool fullMask = jointWeights is null || jointWeights.Length == 0;
        for (int j = 0; j < n; ++j)
        {
            float rawMask = fullMask ? 1f : (j < jointWeights!.Length ? jointWeights[j] : 0f);
            float maskW = float.IsFinite(rawMask) ? Math.Clamp(rawMask, 0f, 1f) : 0f;
            float eff = Math.Clamp(layerW * maskW, 0f, 1f);
            if (eff <= 1e-6f)
            {
                outPose[j] = basePose[j]; // Bit-exact preservation of out-of-mask joints.
            }
            else if (eff >= 1f - 1e-6f)
            {
                outPose[j] = overlayPose[j];
            }
            else
            {
                AnimJointTrs bp = basePose[j];
                AnimJointTrs op = overlayPose[j];
                var q = SlerpQuat((bp.Rx, bp.Ry, bp.Rz, bp.Rw), (op.Rx, op.Ry, op.Rz, op.Rw), eff);
                outPose[j] = new AnimJointTrs(
                    bp.Tx + (op.Tx - bp.Tx) * eff, bp.Ty + (op.Ty - bp.Ty) * eff, bp.Tz + (op.Tz - bp.Tz) * eff,
                    q.X, q.Y, q.Z, q.W,
                    bp.Sx + (op.Sx - bp.Sx) * eff, bp.Sy + (op.Sy - bp.Sy) * eff, bp.Sz + (op.Sz - bp.Sz) * eff);
            }
        }
        return outPose;
    }

    // Compares local TRS on weight-0 joints (matching C++ computeUnmaskedJointMaxDelta) so parent motion never falsely reports child leak.
    public static float ComputeOutOfMaskLocalTrsMaxDelta(
        AnimJointTrs[] basePose,
        AnimJointTrs[] finalPose,
        float[] jointWeights,
        SkeletonDescriptorDoc skeleton,
        out string worstBoneName)
    {
        worstBoneName = string.Empty;
        if (jointWeights.Length == 0) return 0f;
        int n = Math.Min(basePose.Length, finalPose.Length);
        float maxDelta = 0f;
        for (int j = 0; j < n; ++j)
        {
            float w = j < jointWeights.Length && float.IsFinite(jointWeights[j]) ? jointWeights[j] : 0f;
            if (w > 1e-6f) continue;
            AnimJointTrs a = basePose[j];
            AnimJointTrs b = finalPose[j];
            float d = MathF.Max(MathF.Abs(a.Tx - b.Tx), MathF.Max(MathF.Abs(a.Ty - b.Ty), MathF.Abs(a.Tz - b.Tz)));
            d = MathF.Max(d, MathF.Max(MathF.Abs(a.Sx - b.Sx), MathF.Max(MathF.Abs(a.Sy - b.Sy), MathF.Abs(a.Sz - b.Sz))));
            float dot = a.Rx * b.Rx + a.Ry * b.Ry + a.Rz * b.Rz + a.Rw * b.Rw;
            float sign = dot < 0f ? -1f : 1f;
            d = MathF.Max(d, MathF.Abs(a.Rx - sign * b.Rx));
            d = MathF.Max(d, MathF.Abs(a.Ry - sign * b.Ry));
            d = MathF.Max(d, MathF.Abs(a.Rz - sign * b.Rz));
            d = MathF.Max(d, MathF.Abs(a.Rw - sign * b.Rw));
            if (d > maxDelta)
            {
                maxDelta = d;
                worstBoneName = j < skeleton.Bones.Count ? skeleton.Bones[j].Name : $"joint_{j}";
            }
        }
        return maxDelta;
    }
}

// Pure-managed clip track & .aanim/.askin binary evaluator implementing IAnimPoseEvaluator with C++ animation_eval parity.
public sealed class AnimationAssetPoseEvaluator : IAnimPoseEvaluator
{
    private readonly List<AnimClipTrackData> _clips = new();
    private readonly Dictionary<string, AnimClipTrackData> _byCompositeKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AnimClipTrackData>> _byClipId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AnimClipTrackData>> _byClipName = new(StringComparer.Ordinal);

    public int ClipCount => _clips.Count;

    public void AddClip(AnimClipTrackData clip)
    {
        if (clip is null) return;
        string compKey = !string.IsNullOrEmpty(clip.SourceGuid) && !string.IsNullOrEmpty(clip.ClipId)
            ? AnimationProjectIndex.ClipIdentityKey(clip.SourceGuid, clip.ClipId)
            : string.Empty;

        if (!string.IsNullOrEmpty(compKey) && _byCompositeKey.TryGetValue(compKey, out AnimClipTrackData? existing))
        {
            ReplaceExisting(existing, clip);
            _byCompositeKey[compKey] = clip;
            return;
        }
        if (string.IsNullOrEmpty(compKey) && !string.IsNullOrEmpty(clip.ClipId) &&
            _byClipId.TryGetValue(clip.ClipId, out List<AnimClipTrackData>? idList) &&
            idList.Count == 1 && string.IsNullOrEmpty(idList[0].SourceGuid))
        {
            ReplaceExisting(idList[0], clip);
            return;
        }

        _clips.Add(clip);
        if (!string.IsNullOrEmpty(compKey)) _byCompositeKey[compKey] = clip;
        if (!string.IsNullOrEmpty(clip.ClipId))
        {
            if (!_byClipId.TryGetValue(clip.ClipId, out List<AnimClipTrackData>? list))
                _byClipId[clip.ClipId] = list = new List<AnimClipTrackData>();
            list.Add(clip);
        }
        if (!string.IsNullOrEmpty(clip.ClipName))
        {
            if (!_byClipName.TryGetValue(clip.ClipName, out List<AnimClipTrackData>? list))
                _byClipName[clip.ClipName] = list = new List<AnimClipTrackData>();
            list.Add(clip);
        }
    }

    private void ReplaceExisting(AnimClipTrackData oldClip, AnimClipTrackData newClip)
    {
        int idx = _clips.IndexOf(oldClip);
        if (idx >= 0) _clips[idx] = newClip;
        if (!string.IsNullOrEmpty(oldClip.ClipId) && _byClipId.TryGetValue(oldClip.ClipId, out List<AnimClipTrackData>? idList))
        {
            int i = idList.IndexOf(oldClip);
            if (i >= 0) idList[i] = newClip;
        }
        if (!string.IsNullOrEmpty(oldClip.ClipName) && _byClipName.TryGetValue(oldClip.ClipName, out List<AnimClipTrackData>? nameList))
        {
            int i = nameList.IndexOf(oldClip);
            if (i >= 0) nameList[i] = newClip;
        }
    }

    public bool TryGetClip(string clipId, string clipName, out AnimClipTrackData clip) =>
        TryGetClip(clipId, clipName, out clip, sourceGuid: null);

    public bool TryGetClip(string clipId, string clipName, out AnimClipTrackData clip, string? sourceGuid)
    {
        if (!string.IsNullOrEmpty(sourceGuid) && !string.IsNullOrEmpty(clipId))
        {
            string compKey = AnimationProjectIndex.ClipIdentityKey(sourceGuid, clipId);
            if (_byCompositeKey.TryGetValue(compKey, out clip!)) return true;
        }
        if (!string.IsNullOrEmpty(clipId) && _byClipId.TryGetValue(clipId, out List<AnimClipTrackData>? idMatches))
        {
            if (!string.IsNullOrEmpty(sourceGuid))
            {
                List<AnimClipTrackData> compatible = idMatches.FindAll(c =>
                    string.IsNullOrEmpty(c.SourceGuid) || string.Equals(c.SourceGuid, sourceGuid, StringComparison.Ordinal));
                if (compatible.Count == 1) { clip = compatible[0]; return true; }
                clip = null!;
                return false;
            }
            if (idMatches.Count == 1)
            {
                clip = idMatches[0];
                return true;
            }
            // Multiple distinct sources share raw clipId without a SourceGuid -> refuse ambiguous hit.
            clip = null!;
            return false;
        }
        bool isNameOnly = string.IsNullOrEmpty(clipId) || string.Equals(clipId, clipName, StringComparison.Ordinal);
        if (isNameOnly && !string.IsNullOrEmpty(clipName) &&
            _byClipName.TryGetValue(clipName, out List<AnimClipTrackData>? nameMatches))
        {
            if (!string.IsNullOrEmpty(sourceGuid))
            {
                List<AnimClipTrackData> scoped = nameMatches.FindAll(c =>
                    string.IsNullOrEmpty(c.SourceGuid) || string.Equals(c.SourceGuid, sourceGuid, StringComparison.Ordinal));
                if (scoped.Count == 1) { clip = scoped[0]; return true; }
                clip = null!;
                return false;
            }
            if (nameMatches.Count == 1)
            {
                clip = nameMatches[0];
                return true;
            }
            clip = null!;
            return false;
        }
        // Legacy fallback: explicit clipId supplied when only name-only binary tracks were registered (unambiguous only).
        if (!string.IsNullOrEmpty(clipName) && _byClipName.TryGetValue(clipName, out List<AnimClipTrackData>? fallbackMatches) &&
            fallbackMatches.Count == 1 && string.IsNullOrEmpty(fallbackMatches[0].ClipId) &&
            (string.IsNullOrEmpty(sourceGuid) || string.IsNullOrEmpty(fallbackMatches[0].SourceGuid) ||
             string.Equals(fallbackMatches[0].SourceGuid, sourceGuid, StringComparison.Ordinal)))
        {
            clip = fallbackMatches[0];
            return true;
        }
        clip = null!;
        return false;
    }

    public bool TryEvaluateTick(
        SkeletonDescriptorDoc skeleton,
        IReadOnlyList<AnimPoseEvalSample> baseSamples,
        AnimPoseEvalSample? overlaySample,
        float[]? overlayMaskWeights,
        float overlayWeight,
        out AnimEvaluatedPose basePose,
        out AnimEvaluatedPose finalPose,
        out string? failureReason)
    {
        basePose = new AnimEvaluatedPose();
        finalPose = new AnimEvaluatedPose();
        failureReason = null;

        if (skeleton.Bones.Count == 0)
        {
            failureReason = "Skeleton has zero bones.";
            return false;
        }

        var boneIndexByName = new Dictionary<string, int>(skeleton.Bones.Count, StringComparer.Ordinal);
        for (int i = 0; i < skeleton.Bones.Count; ++i)
            if (!string.IsNullOrEmpty(skeleton.Bones[i].Name)) boneIndexByName.TryAdd(skeleton.Bones[i].Name, i);

        var sampledBasePoses = new List<AnimJointTrs[]>(baseSamples.Count);
        var sampledBaseWeights = new List<float>(baseSamples.Count);
        foreach (AnimPoseEvalSample s in baseSamples)
        {
            if (!float.IsFinite(s.Weight) || s.Weight <= 1e-6f) continue;
            if (!TryGetClip(s.ClipId, s.ClipName, out AnimClipTrackData clip, s.SourceGuid))
            {
                failureReason = $"Missing or ambiguous clip track data for base clip '{(string.IsNullOrEmpty(s.ClipName) ? s.ClipId : s.ClipName)}'.";
                return false;
            }
            sampledBasePoses.Add(SampleClip(skeleton, boneIndexByName, clip, s.TimeSeconds, s.Looping));
            sampledBaseWeights.Add(s.Weight);
        }

        if (sampledBasePoses.Count == 0)
        {
            failureReason = "No active base clip samples with positive weight.";
            return false;
        }

        AnimJointTrs[] baseLocal = AnimPoseMath.BlendPosesMulti(sampledBasePoses, sampledBaseWeights);
        float[][] baseGlobals = AnimPoseMath.ComputeGlobalBoneMatrices(skeleton, baseLocal);
        basePose = new AnimEvaluatedPose { LocalPoses = baseLocal, GlobalMatrices = baseGlobals };

        AnimJointTrs[] finalLocal = baseLocal;
        float[][] finalGlobals = baseGlobals;
        if (overlaySample is { } ov && float.IsFinite(overlayWeight) && overlayWeight > 1e-6f)
        {
            if (!TryGetClip(ov.ClipId, ov.ClipName, out AnimClipTrackData ovClip, ov.SourceGuid))
            {
                failureReason = $"Missing or ambiguous clip track data for overlay clip '{(string.IsNullOrEmpty(ov.ClipName) ? ov.ClipId : ov.ClipName)}'.";
                return false;
            }
            AnimJointTrs[] ovLocal = SampleClip(skeleton, boneIndexByName, ovClip, ov.TimeSeconds, ov.Looping);
            finalLocal = AnimPoseMath.ApplyMaskedOverlay(baseLocal, ovLocal, overlayMaskWeights, overlayWeight);
            finalGlobals = AnimPoseMath.ComputeGlobalBoneMatrices(skeleton, finalLocal);
        }

        finalPose = new AnimEvaluatedPose { LocalPoses = finalLocal, GlobalMatrices = finalGlobals };
        return true;
    }

    public static AnimationAssetPoseEvaluator? FromDirectory(string directory, IReadOnlyList<AnimationLibraryDocument>? libraries = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
        string[] files = Directory.GetFiles(directory, "*.aanim", SearchOption.AllDirectories)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return null;

        // Discover co-located *.animlib.json files so each .aanim pairs with its own source library first (Spec 0303 R1).
        var indexedLibs = new List<AnimIndexedFile<AnimationLibraryDocument>>();
        foreach (string libFile in Directory.GetFiles(directory, "*.animlib.json", SearchOption.AllDirectories)
                     .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                indexedLibs.Add(new AnimIndexedFile<AnimationLibraryDocument>(
                    Path.GetFullPath(libFile),
                    AnimationLibraryDocument.Deserialize(File.ReadAllText(libFile, Encoding.UTF8))));
            }
            catch { }
        }
        return FromIndexedAssets(files, indexedLibs, libraries);
    }

    public static AnimationAssetPoseEvaluator? FromIndexedAssets(
        IReadOnlyList<string> aanimFiles,
        IReadOnlyList<AnimIndexedFile<AnimationLibraryDocument>>? indexedLibraries,
        IReadOnlyList<AnimationLibraryDocument>? fallbackLibraries = null)
    {
        if (aanimFiles is null || aanimFiles.Count == 0) return null;
        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var evaluator = new AnimationAssetPoseEvaluator();
        foreach (string rawFile in aanimFiles)
        {
            string file = Path.GetFullPath(rawFile);
            if (!File.Exists(file)) continue;
            List<AnimClipTrackData> decoded;
            try { decoded = DecodeAanim(File.ReadAllBytes(file)); } catch { continue; }

            // 1. Prefer co-located libraries (same directory, matching ArtifactPath, or matching file stem).
            string fileDir = Path.GetDirectoryName(file) ?? string.Empty;
            string fileStem = StripAnimExtension(Path.GetFileName(file));
            var scopedLibs = new List<AnimationLibraryDocument>();
            if (indexedLibraries is { Count: > 0 })
            {
                foreach (AnimIndexedFile<AnimationLibraryDocument> il in indexedLibraries)
                {
                    string libDir = Path.GetDirectoryName(il.Path) ?? string.Empty;
                    bool artifactMatch = il.Document.Clips.Any(c =>
                        !string.IsNullOrWhiteSpace(c.ArtifactPath) &&
                        string.Equals(Path.GetFullPath(Path.Combine(libDir, c.ArtifactPath)), file, pathCmp));
                    bool sameDir = string.Equals(libDir, fileDir, pathCmp);
                    if (artifactMatch || sameDir)
                        scopedLibs.Add(il.Document);
                }
                if (scopedLibs.Count > 1)
                {
                    // Narrow to matching stem (e.g. a.aanim <-> a.animlib.json) when multiple libraries share a folder.
                    var stemMatches = indexedLibraries
                        .Where(il => string.Equals(Path.GetDirectoryName(il.Path) ?? string.Empty, fileDir, pathCmp) &&
                                     string.Equals(StripAnimExtension(Path.GetFileName(il.Path)), fileStem, StringComparison.OrdinalIgnoreCase))
                        .Select(static il => il.Document)
                        .ToList();
                    if (stemMatches.Count > 0) scopedLibs = stemMatches;
                }
            }

            IReadOnlyList<AnimationLibraryDocument> candidateLibs = scopedLibs.Count > 0
                ? scopedLibs
                : (fallbackLibraries is { Count: > 0 }
                    ? fallbackLibraries
                    : (indexedLibraries?.Select(static l => l.Document).ToArray() ?? Array.Empty<AnimationLibraryDocument>()));

            for (int clipIdx = 0; clipIdx < decoded.Count; ++clipIdx)
            {
                AnimClipTrackData clip = decoded[clipIdx];
                string cid = clip.ClipId;
                string srcGuid = clip.SourceGuid;
                if (string.IsNullOrEmpty(cid))
                {
                    (string resolvedGuid, string resolvedId) = ResolveClipIdentityForTrack(file, fileDir, clipIdx, clip, candidateLibs, pathCmp);
                    srcGuid = resolvedGuid;
                    cid = resolvedId;
                }
                evaluator.AddClip(new AnimClipTrackData
                {
                    ClipId = cid,
                    SourceGuid = srcGuid,
                    ClipName = clip.ClipName,
                    DurationSeconds = clip.DurationSeconds,
                    Channels = clip.Channels,
                });
            }
        }
        return evaluator.ClipCount > 0 ? evaluator : null;
    }

    private static (string SourceGuid, string ClipId) ResolveClipIdentityForTrack(
        string aanimFullPath,
        string aanimDir,
        int clipIdx,
        AnimClipTrackData clip,
        IReadOnlyList<AnimationLibraryDocument> libs,
        StringComparison pathCmp)
    {
        if (libs.Count == 0) return (string.Empty, string.Empty);

        // Pass 1: exact ArtifactPath + Name (or SourceClipIndex) match.
        var matches = new List<(string SourceGuid, string ClipId)>();
        foreach (AnimationLibraryDocument lib in libs)
        {
            foreach (AnimationLibraryClipDoc c in lib.Clips)
            {
                if (string.IsNullOrEmpty(c.ClipId)) continue;
                bool nameOk = string.Equals(c.Name, clip.ClipName, StringComparison.Ordinal);
                bool durOk = MathF.Abs(c.DurationSeconds - clip.DurationSeconds) <= 1e-3f;
                bool artOk = !string.IsNullOrWhiteSpace(c.ArtifactPath) &&
                             string.Equals(Path.GetFullPath(Path.Combine(aanimDir, c.ArtifactPath)), aanimFullPath, pathCmp);
                if (artOk && (nameOk || c.SourceClipIndex == (uint)clipIdx))
                    matches.Add((lib.SourceGuid, c.ClipId));
                else if (nameOk && durOk)
                    matches.Add((lib.SourceGuid, c.ClipId));
            }
        }
        if (matches.Count == 1) return matches[0];

        // Pass 2: if single scoped library, match by unique Name or SourceClipIndex.
        if (libs.Count == 1)
        {
            AnimationLibraryDocument only = libs[0];
            List<AnimationLibraryClipDoc> byName = only.Clips.FindAll(c => !string.IsNullOrEmpty(c.ClipId) && string.Equals(c.Name, clip.ClipName, StringComparison.Ordinal));
            if (byName.Count == 1) return (only.SourceGuid, byName[0].ClipId);
            AnimationLibraryClipDoc? byIdx = only.Clips.Find(c => !string.IsNullOrEmpty(c.ClipId) && c.SourceClipIndex == (uint)clipIdx && string.Equals(c.Name, clip.ClipName, StringComparison.Ordinal));
            if (byIdx is not null) return (only.SourceGuid, byIdx.ClipId);
        }

        // Pass 3: unique Name across all candidates (never guess when multiple libraries share the same clip name!).
        var nameOnly = new List<(string SourceGuid, string ClipId)>();
        foreach (AnimationLibraryDocument lib in libs)
        {
            foreach (AnimationLibraryClipDoc c in lib.Clips)
            {
                if (!string.IsNullOrEmpty(c.ClipId) && string.Equals(c.Name, clip.ClipName, StringComparison.Ordinal))
                    nameOnly.Add((lib.SourceGuid, c.ClipId));
            }
        }
        return nameOnly.Count == 1 ? nameOnly[0] : (string.Empty, string.Empty);
    }

    private static string StripAnimExtension(string fileName)
    {
        if (fileName.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
            return fileName[..^".animlib.json".Length];
        if (fileName.EndsWith(".amesh.aanim", StringComparison.OrdinalIgnoreCase))
            return fileName[..^".amesh.aanim".Length];
        if (fileName.EndsWith(".mesh.aanim", StringComparison.OrdinalIgnoreCase))
            return fileName[..^".mesh.aanim".Length];
        if (fileName.EndsWith(".aanim", StringComparison.OrdinalIgnoreCase))
            return fileName[..^".aanim".Length];
        return Path.GetFileNameWithoutExtension(fileName);
    }

    // Decodes binary .aanim v1 artifacts matching src/asset_system/src/animation_artifact.cpp.
    public static List<AnimClipTrackData> DecodeAanim(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) throw new InvalidDataException("Animation artifact too small.");
        int pos = 0;
        if (bytes[0] != (byte)'A' || bytes[1] != (byte)'A' || bytes[2] != (byte)'N' || bytes[3] != (byte)'M')
            throw new InvalidDataException("Invalid .aanim magic.");
        pos = 4;
        uint schema = ReadU32(bytes, ref pos);
        if (schema != 1u) throw new InvalidDataException($"Unsupported .aanim schema {schema}.");
        uint clipCount = ReadU32(bytes, ref pos);
        if (clipCount > 128u) throw new InvalidDataException($"Invalid .aanim clip count {clipCount}.");

        var clips = new List<AnimClipTrackData>((int)clipCount);
        for (uint i = 0; i < clipCount; ++i)
        {
            string name = ReadString(bytes, ref pos);
            float duration = ReadF32(bytes, ref pos);
            uint chCount = ReadU32(bytes, ref pos);
            if (chCount > 4096u) throw new InvalidDataException($"Invalid .aanim channel count {chCount}.");
            var channels = new List<AnimClipChannelData>((int)chCount);
            for (uint c = 0; c < chCount; ++c)
            {
                byte targetKind = ReadU8(bytes, ref pos);
                byte prop = ReadU8(bytes, ref pos);
                byte interp = ReadU8(bytes, ref pos);
                _ = ReadU8(bytes, ref pos); // pad
                if (targetKind > 1 || prop > 2 || interp > 2)
                    throw new InvalidDataException("Malformed .aanim channel enum.");
                uint jointIdx = ReadU32(bytes, ref pos);
                string nodeName = ReadString(bytes, ref pos);
                uint timeCount = ReadU32(bytes, ref pos);
                var times = new float[timeCount];
                for (uint t = 0; t < timeCount; ++t) times[t] = ReadF32(bytes, ref pos);
                uint valCount = ReadU32(bytes, ref pos);
                var vals = new float[valCount];
                for (uint v = 0; v < valCount; ++v) vals[v] = ReadF32(bytes, ref pos);

                if (targetKind == 0)
                {
                    channels.Add(new AnimClipChannelData
                    {
                        TargetJointIndex = (int)jointIdx,
                        TargetBoneName = nodeName,
                        Property = (AnimTrackProperty)prop,
                        Interpolation = (AnimTrackInterpolation)interp,
                        Times = times,
                        Values = vals,
                    });
                }
            }
            clips.Add(new AnimClipTrackData { ClipName = name, DurationSeconds = duration, Channels = channels });
        }
        if (pos != bytes.Length) throw new InvalidDataException("Trailing bytes in .aanim artifact.");
        return clips;
    }

    // Encodes binary .aanim v1 artifacts compatible with C++ decodeAnimationArtifact.
    public static byte[] EncodeAanim(IReadOnlyList<AnimClipTrackData> clips)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { (byte)'A', (byte)'A', (byte)'N', (byte)'M' });
        WriteU32(ms, 1u);
        WriteU32(ms, (uint)clips.Count);
        foreach (AnimClipTrackData clip in clips)
        {
            WriteString(ms, clip.ClipName);
            WriteF32(ms, clip.DurationSeconds);
            WriteU32(ms, (uint)clip.Channels.Count);
            foreach (AnimClipChannelData ch in clip.Channels)
            {
                ms.WriteByte(0); // SkinJoint
                ms.WriteByte((byte)ch.Property);
                ms.WriteByte((byte)ch.Interpolation);
                ms.WriteByte(0);
                WriteU32(ms, (uint)Math.Max(0, ch.TargetJointIndex));
                WriteString(ms, ch.TargetBoneName);
                WriteU32(ms, (uint)ch.Times.Length);
                foreach (float t in ch.Times) WriteF32(ms, t);
                WriteU32(ms, (uint)ch.Values.Length);
                foreach (float v in ch.Values) WriteF32(ms, v);
            }
        }
        return ms.ToArray();
    }

    // Decodes skeleton joints from binary .askin v1 matching src/asset_system/src/animation_artifact.cpp.
    public static SkeletonDescriptorDoc DecodeAskinSkeleton(ReadOnlySpan<byte> bytes, string skeletonId = "")
    {
        if (bytes.Length < 24) throw new InvalidDataException("Skin artifact too small.");
        if (bytes[0] != (byte)'A' || bytes[1] != (byte)'S' || bytes[2] != (byte)'K' || bytes[3] != (byte)'N')
            throw new InvalidDataException("Invalid .askin magic.");
        int pos = 4;
        uint schema = ReadU32(bytes, ref pos);
        if (schema != 1u) throw new InvalidDataException($"Unsupported .askin schema {schema}.");
        _ = ReadU64(bytes, ref pos); // meshAssetId
        uint jointCount = ReadU32(bytes, ref pos);
        _ = ReadU32(bytes, ref pos); // vertexCount
        if (jointCount == 0 || jointCount > 256u) throw new InvalidDataException($"Invalid .askin joint count {jointCount}.");

        var bones = new List<SkeletonBoneDoc>((int)jointCount);
        for (uint j = 0; j < jointCount; ++j)
        {
            string name = ReadString(bytes, ref pos);
            int parent = unchecked((int)ReadU32(bytes, ref pos));
            float[] t = { ReadF32(bytes, ref pos), ReadF32(bytes, ref pos), ReadF32(bytes, ref pos) };
            float[] r = { ReadF32(bytes, ref pos), ReadF32(bytes, ref pos), ReadF32(bytes, ref pos), ReadF32(bytes, ref pos) };
            float[] s = { ReadF32(bytes, ref pos), ReadF32(bytes, ref pos), ReadF32(bytes, ref pos) };
            for (int k = 0; k < 16; ++k) _ = ReadF32(bytes, ref pos); // inverseBindMatrix
            bones.Add(new SkeletonBoneDoc
            {
                Name = name, ParentIndex = parent, BindTranslation = t, BindRotation = r, BindScale = s,
            });
        }
        return AnimationLibraryDocument.BuildSkeletonDescriptor(skeletonId, bones);
    }

    private static AnimJointTrs[] SampleClip(
        SkeletonDescriptorDoc skeleton,
        Dictionary<string, int> boneIndexByName,
        AnimClipTrackData clip,
        float timeSeconds,
        bool looping)
    {
        AnimJointTrs[] pose = AnimPoseMath.InitializeBindPose(skeleton);
        float t = AnimPoseMath.WrapAnimationTime(timeSeconds, clip.DurationSeconds, looping);
        foreach (AnimClipChannelData ch in clip.Channels)
        {
            int jIdx = ch.TargetJointIndex;
            if (!string.IsNullOrEmpty(ch.TargetBoneName) && boneIndexByName.TryGetValue(ch.TargetBoneName, out int namedIdx))
                jIdx = namedIdx;
            if (jIdx < 0 || jIdx >= pose.Length || ch.Times.Length == 0) continue;

            AnimJointTrs cur = pose[jIdx];
            switch (ch.Property)
            {
                case AnimTrackProperty.Translation:
                {
                    Span<float> v = stackalloc float[3];
                    SampleChannel(ch, t, 3, v);
                    pose[jIdx] = cur with { Tx = v[0], Ty = v[1], Tz = v[2] };
                    break;
                }
                case AnimTrackProperty.Rotation:
                {
                    Span<float> v = stackalloc float[4];
                    SampleChannel(ch, t, 4, v);
                    var q = AnimPoseMath.NormalizeQuat(v[0], v[1], v[2], v[3]);
                    pose[jIdx] = cur with { Rx = q.X, Ry = q.Y, Rz = q.Z, Rw = q.W };
                    break;
                }
                case AnimTrackProperty.Scale:
                {
                    Span<float> v = stackalloc float[3];
                    SampleChannel(ch, t, 3, v);
                    pose[jIdx] = cur with { Sx = v[0], Sy = v[1], Sz = v[2] };
                    break;
                }
            }
        }
        return pose;
    }

    private static void SampleChannel(AnimClipChannelData ch, float t, int comps, Span<float> dst)
    {
        int count = ch.Times.Length;
        int stride = ch.Interpolation == AnimTrackInterpolation.CubicSpline ? 3 * comps : comps;
        int valOffset = ch.Interpolation == AnimTrackInterpolation.CubicSpline ? comps : 0;
        if (ch.Values.Length < count * stride) return;

        if (count == 1 || t <= ch.Times[0])
        {
            for (int k = 0; k < comps; ++k) dst[k] = ch.Values[valOffset + k];
            return;
        }
        if (t >= ch.Times[count - 1])
        {
            int bLast = (count - 1) * stride + valOffset;
            for (int k = 0; k < comps; ++k) dst[k] = ch.Values[bLast + k];
            return;
        }

        int i1 = 1;
        while (i1 < count - 1 && ch.Times[i1] <= t) i1++;
        int i0 = i1 - 1;
        float dt = ch.Times[i1] - ch.Times[i0];
        float s = dt > 1e-8f ? Math.Clamp((t - ch.Times[i0]) / dt, 0f, 1f) : 0f;

        if (ch.Interpolation == AnimTrackInterpolation.Step)
        {
            int b0 = i0 * stride;
            for (int k = 0; k < comps; ++k) dst[k] = ch.Values[b0 + k];
        }
        else if (ch.Interpolation == AnimTrackInterpolation.Linear)
        {
            int b0 = i0 * comps;
            int b1 = i1 * comps;
            if (comps == 4)
            {
                var q = AnimPoseMath.SlerpQuat(
                    (ch.Values[b0], ch.Values[b0 + 1], ch.Values[b0 + 2], ch.Values[b0 + 3]),
                    (ch.Values[b1], ch.Values[b1 + 1], ch.Values[b1 + 2], ch.Values[b1 + 3]), s);
                dst[0] = q.X; dst[1] = q.Y; dst[2] = q.Z; dst[3] = q.W;
            }
            else
            {
                for (int k = 0; k < comps; ++k) dst[k] = ch.Values[b0 + k] + (ch.Values[b1 + k] - ch.Values[b0 + k]) * s;
            }
        }
        else
        {
            float s2 = s * s, s3 = s2 * s;
            float h00 = 2f * s3 - 3f * s2 + 1f;
            float h10 = s3 - 2f * s2 + s;
            float h01 = -2f * s3 + 3f * s2;
            float h11 = s3 - s2;
            int b0 = i0 * stride;
            int b1 = i1 * stride;
            for (int k = 0; k < comps; ++k)
            {
                float v0 = ch.Values[b0 + comps + k];
                float m0 = ch.Values[b0 + 2 * comps + k] * dt;
                float m1 = ch.Values[b1 + k] * dt;
                float v1 = ch.Values[b1 + comps + k];
                dst[k] = h00 * v0 + h10 * m0 + h01 * v1 + h11 * m1;
            }
            if (comps == 4)
            {
                var q = AnimPoseMath.NormalizeQuat(dst[0], dst[1], dst[2], dst[3]);
                dst[0] = q.X; dst[1] = q.Y; dst[2] = q.Z; dst[3] = q.W;
            }
        }
    }

    private static byte ReadU8(ReadOnlySpan<byte> b, ref int pos)
    {
        if (pos + 1 > b.Length) throw new InvalidDataException("Unexpected EOF.");
        return b[pos++];
    }

    private static uint ReadU32(ReadOnlySpan<byte> b, ref int pos)
    {
        if (pos + 4 > b.Length) throw new InvalidDataException("Unexpected EOF.");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static ulong ReadU64(ReadOnlySpan<byte> b, ref int pos)
    {
        if (pos + 8 > b.Length) throw new InvalidDataException("Unexpected EOF.");
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static float ReadF32(ReadOnlySpan<byte> b, ref int pos) =>
        BitConverter.Int32BitsToSingle(unchecked((int)ReadU32(b, ref pos)));

    private static string ReadString(ReadOnlySpan<byte> b, ref int pos)
    {
        uint len = ReadU32(b, ref pos);
        if (len > 1024u || pos + (int)len > b.Length) throw new InvalidDataException("Invalid string length.");
        string s = Encoding.UTF8.GetString(b.Slice(pos, (int)len));
        pos += (int)len;
        return s;
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteF32(Stream s, float v) =>
        WriteU32(s, unchecked((uint)BitConverter.SingleToInt32Bits(v)));

    private static void WriteString(Stream s, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        WriteU32(s, (uint)bytes.Length);
        s.Write(bytes);
    }
}
