using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.Model.VfxEditor;

public sealed record SceneVfxEntityInput(
    EntityGuid Entity,
    float[] WorldMatrix,
    AssetGuid EffectAsset,
    Vector3 LocalOffset,
    float Scale,
    uint Seed,
    bool Loop,
    bool FollowRotation,
    bool Enabled,
    bool Selected);

// Immutable thread-safe snapshot passed from UI thread to EditorWorker (zero cross-thread document mutation).
public sealed record SceneVfxResolvedEmitter(
    EntityGuid Entity,
    AssetGuid EffectAsset,
    Vector3 LocalOffset,
    float Scale,
    uint Seed,
    bool Loop,
    bool FollowRotation,
    bool Enabled,
    bool Selected,
    VfxEffectDocument? DocumentSnapshot,
    bool IsLiveDraft);

public sealed record SceneVfxPreviewBuildResult(
    OverlayGroup? Group,
    int ActiveEmitterCount,
    int LiveDraftCount,
    int UnresolvedCount,
    int PointCount,
    int SegmentCount);

// Pure headless builder projecting scene VfxEmitter bindings (live VFX Studio drafts first, disk .vfx.json fallback)
// into a bounded depth-tested ViewportOverlay group (Spec 0314 R2 / ADR 0348 D3).
public sealed class SceneVfxPreviewOverlay
{
    public const int MaxPreviewPoints = 2048;
    public const int MaxPreviewSegments = 1024;
    private const int DefaultLoopTicks = 60;
    private const int MaxSimulatedTick = 180;

    private static readonly OverlayColor SelectedAnchorColor = new(1.0f, 0.78f, 0.22f, 0.98f);
    private static readonly OverlayColor DefaultAnchorColor = new(0.32f, 0.85f, 1.0f, 0.90f);
    private static readonly OverlayColor LiveDraftAnchorColor = new(0.35f, 1.0f, 0.58f, 0.98f);
    private static readonly OverlayColor UnresolvedAnchorColor = new(0.98f, 0.32f, 0.28f, 0.95f);

    private readonly Dictionary<string, (DateTime WriteUtc, VfxEffectDocument Doc)> _diskCache = new(StringComparer.OrdinalIgnoreCase);

    public void ClearDiskCache() => _diskCache.Clear();

    public SceneVfxPreviewBuildResult Build(
        IReadOnlyList<SceneVfxEntityInput> emitters,
        VfxProjectAssetIndex? index,
        VfxEditorWorkspaceModel? workspace,
        int tick,
        bool showParticles = true)
    {
        if (emitters is null || emitters.Count == 0)
            return new SceneVfxPreviewBuildResult(null, 0, 0, 0, 0, 0);

        var segments = new List<OverlaySegment>(Math.Min(MaxPreviewSegments, emitters.Count * 16));
        var points = new List<OverlayPoint>(Math.Min(MaxPreviewPoints, emitters.Count * 48));

        int activeCount = 0;
        int liveDraftCount = 0;
        int unresolvedCount = 0;

        // Pass 1: resolve documents and compute total particle budget so stride stays deterministic under cap.
        var resolved = new List<(SceneVfxEntityInput Input, Vector3 Origin, Matrix4x4 RotScale, VfxEffectDocument? Doc, bool IsLiveDraft)>(emitters.Count);
        int estimatedParticles = 0;
        int clampedTick = Math.Max(0, tick);

        foreach (SceneVfxEntityInput item in emitters)
        {
            if (!item.Enabled) continue;
            if (item.WorldMatrix is not { Length: >= 16 }) continue;
            if (!TryExtractTransform(item.WorldMatrix, item.LocalOffset, item.Scale, item.FollowRotation, out Vector3 origin, out Matrix4x4 rotScale))
                continue;

            activeCount++;
            VfxEffectDocument? doc = ResolveDocument(item.EffectAsset, index, workspace, out bool isLiveDraft);
            if (isLiveDraft) liveDraftCount++;
            if (doc is null) unresolvedCount++;

            resolved.Add((item, origin, rotScale, doc, isLiveDraft));
            if (showParticles && doc is not null)
            {
                int cap = 0;
                foreach (VfxEmitterModel em in doc.Emitters)
                {
                    if (em.Enabled) cap += (int)Math.Min(em.Capacity, 256u);
                }
                estimatedParticles += Math.Max(16, cap);
            }
        }

        if (activeCount == 0)
            return new SceneVfxPreviewBuildResult(null, 0, 0, 0, 0, 0);

        return EmitFromResolved(resolved, activeCount, liveDraftCount, unresolvedCount, estimatedParticles, clampedTick, showParticles, segments, points);
    }

    // Thread-safe worker-thread overload taking pre-resolved immutable VfxEffectDocument snapshots + live world matrices.
    public static SceneVfxPreviewBuildResult BuildResolved(
        IReadOnlyList<(SceneVfxResolvedEmitter Emitter, float[] WorldMatrix)> emitters,
        int tick,
        bool showParticles = true)
    {
        if (emitters is null || emitters.Count == 0)
            return new SceneVfxPreviewBuildResult(null, 0, 0, 0, 0, 0);

        var segments = new List<OverlaySegment>(Math.Min(MaxPreviewSegments, emitters.Count * 16));
        var points = new List<OverlayPoint>(Math.Min(MaxPreviewPoints, emitters.Count * 48));
        var resolved = new List<(SceneVfxEntityInput Input, Vector3 Origin, Matrix4x4 RotScale, VfxEffectDocument? Doc, bool IsLiveDraft)>(emitters.Count);
        int activeCount = 0, liveDraftCount = 0, unresolvedCount = 0, estimatedParticles = 0;
        int clampedTick = Math.Max(0, tick);

        foreach (var (em, world) in emitters)
        {
            if (!em.Enabled || world is not { Length: >= 16 }) continue;
            if (!TryExtractTransform(world, em.LocalOffset, em.Scale, em.FollowRotation, out Vector3 origin, out Matrix4x4 rotScale))
                continue;

            activeCount++;
            if (em.IsLiveDraft) liveDraftCount++;
            if (em.DocumentSnapshot is null) unresolvedCount++;

            var input = new SceneVfxEntityInput(
                em.Entity, world, em.EffectAsset, em.LocalOffset, em.Scale, em.Seed, em.Loop, em.FollowRotation, em.Enabled, em.Selected);
            resolved.Add((input, origin, rotScale, em.DocumentSnapshot, em.IsLiveDraft));
            if (showParticles && em.DocumentSnapshot is not null)
            {
                int cap = 0;
                foreach (VfxEmitterModel layer in em.DocumentSnapshot.Emitters)
                {
                    if (layer.Enabled) cap += (int)Math.Min(layer.Capacity, 256u);
                }
                estimatedParticles += Math.Max(16, cap);
            }
        }

        if (activeCount == 0)
            return new SceneVfxPreviewBuildResult(null, 0, 0, 0, 0, 0);

        return EmitFromResolved(resolved, activeCount, liveDraftCount, unresolvedCount, estimatedParticles, clampedTick, showParticles, segments, points);
    }

    private static SceneVfxPreviewBuildResult EmitFromResolved(
        List<(SceneVfxEntityInput Input, Vector3 Origin, Matrix4x4 RotScale, VfxEffectDocument? Doc, bool IsLiveDraft)> resolved,
        int activeCount,
        int liveDraftCount,
        int unresolvedCount,
        int estimatedParticles,
        int clampedTick,
        bool showParticles,
        List<OverlaySegment> segments,
        List<OverlayPoint> points)
    {
        int pointBudget = Math.Max(1, MaxPreviewPoints - activeCount);
        int stride = estimatedParticles > pointBudget ? Math.Max(1, (estimatedParticles + pointBudget - 1) / pointBudget) : 1;

        // Pass 2: emit emitter anchor gizmos + simulated particles.
        foreach (var entry in resolved)
        {
            OverlayColor anchorColor = entry.Doc is null
                ? UnresolvedAnchorColor
                : entry.IsLiveDraft
                    ? LiveDraftAnchorColor
                    : entry.Input.Selected
                        ? SelectedAnchorColor
                        : DefaultAnchorColor;

            EmitAnchorGizmo(entry.Origin, entry.Input.Scale, anchorColor, segments, points);

            if (!showParticles || entry.Doc is null) continue;

            int duration = EstimateCycleTicks(entry.Doc);
            int evalTick = entry.Input.Loop
                ? (duration > 0 ? clampedTick % duration : clampedTick % DefaultLoopTicks)
                : Math.Min(clampedTick, Math.Min(duration, MaxSimulatedTick));
            uint seed = entry.Input.Seed != 0u ? entry.Input.Seed : entry.Doc.Seed;

            VfxSimulationSummary sim = VfxCpuSimulator.Simulate(entry.Doc, (uint)evalTick, new[] { evalTick }, seedOverride: seed);
            if (!sim.KeyframeSnapshots.TryGetValue(evalTick, out VfxTickSnapshot? snap) || snap.Particles.Count == 0)
                continue;

            Dictionary<string, List<(uint BirthSeq, Vector3 WorldPos, OverlayColor Color)>>? ribbons = null;

            for (int i = 0; i < snap.Particles.Count; i += stride)
            {
                VfxSimulatedParticle p = snap.Particles[i];
                if (p.Alpha <= 0.01f) continue;

                Vector3 worldPos = entry.Origin + Vector3.Transform(p.Position, entry.RotScale);
                if (!IsFinite(worldPos)) continue;

                OverlayColor col = ToOverlayColor(p.Rgb, p.Alpha);
                if (p.RenderMode == VfxRenderKind.Ribbon)
                {
                    ribbons ??= new Dictionary<string, List<(uint, Vector3, OverlayColor)>>(StringComparer.Ordinal);
                    if (!ribbons.TryGetValue(p.EmitterId, out var chain))
                    {
                        chain = new List<(uint, Vector3, OverlayColor)>(16);
                        ribbons[p.EmitterId] = chain;
                    }
                    chain.Add((p.BirthSeq, worldPos, col));
                }

                if (p.RenderMode == VfxRenderKind.StretchedBillboard && segments.Count < MaxPreviewSegments)
                {
                    Vector3 worldVel = Vector3.Transform(p.Velocity, entry.RotScale);
                    float vLen = worldVel.Length();
                    if (float.IsFinite(vLen) && vLen > 1e-3f)
                    {
                        float streakLen = Math.Clamp(vLen * 0.035f, 0.05f, 0.75f);
                        Vector3 tail = worldPos - (worldVel / vLen) * streakLen;
                        if (IsFinite(tail))
                        {
                            float widthPx = Math.Clamp(p.Width * entry.Input.Scale * 8.0f, 1.25f, 4.0f);
                            segments.Add(new OverlaySegment(tail, worldPos, col, OverlayDepth.Tested, widthPx));
                        }
                    }
                }

                if (points.Count < MaxPreviewPoints)
                {
                    float sizePx = Math.Clamp(Math.Max(p.Width, p.Height) * entry.Input.Scale * 18.0f, 2.5f, 20.0f);
                    points.Add(new OverlayPoint(worldPos, col, OverlayDepth.Tested, sizePx));
                }
            }

            if (ribbons is not null)
            {
                foreach (var chain in ribbons.Values)
                {
                    if (chain.Count < 2) continue;
                    chain.Sort(static (a, b) => a.BirthSeq.CompareTo(b.BirthSeq));
                    for (int k = 1; k < chain.Count && segments.Count < MaxPreviewSegments; ++k)
                    {
                        segments.Add(new OverlaySegment(chain[k - 1].WorldPos, chain[k].WorldPos, chain[k].Color, OverlayDepth.Tested, 2.5f));
                    }
                }
            }
        }

        if (segments.Count == 0 && points.Count == 0)
            return new SceneVfxPreviewBuildResult(null, activeCount, liveDraftCount, unresolvedCount, 0, 0);

        OverlayGroup group = OverlayGroup.World(segments: segments, points: points);
        return new SceneVfxPreviewBuildResult(group, activeCount, liveDraftCount, unresolvedCount, points.Count, segments.Count);
    }

    private VfxEffectDocument? ResolveDocument(
        AssetGuid effectGuid,
        VfxProjectAssetIndex? index,
        VfxEditorWorkspaceModel? workspace,
        out bool isLiveDraft)
    {
        isLiveDraft = false;
        if (effectGuid.IsNil) return null;

        VfxProjectAssetEntry? entry = null;
        index?.TryFindByGuid(effectGuid, out entry);

        // Priority 1: live in-memory draft in shared VFX Studio workspace (instant co-editing hot-reload!).
        if (workspace is not null)
        {
            if (entry is not null && workspace.TryGetOpenDocument(entry.DocumentId, entry.FullPath, out VfxEffectDocument? openDoc, out _) && openDoc is not null)
            {
                isLiveDraft = true;
                return openDoc;
            }
            // Also check all open workspace documents by DeriveEffectGuid(id) even before a new draft is saved to disk.
            foreach (string openId in workspace.OpenDocumentIds)
            {
                if (workspace.TryGetOpenDocument(openId, null, out VfxEffectDocument? openDocById, out _) &&
                    openDocById is not null &&
                    !string.IsNullOrWhiteSpace(openDocById.Id) &&
                    VfxProjectAssetIndex.DeriveEffectGuid(openDocById.Id) == effectGuid)
                {
                    isLiveDraft = true;
                    return openDocById;
                }
            }
        }

        // Priority 2: disk .vfx.json cached by mtime.
        if (entry is null || !string.IsNullOrEmpty(entry.ParseError) || !File.Exists(entry.FullPath))
            return null;

        try
        {
            DateTime mtime = File.GetLastWriteTimeUtc(entry.FullPath);
            if (_diskCache.TryGetValue(entry.FullPath, out var cached) && cached.WriteUtc == mtime)
                return cached.Doc;

            VfxEffectDocument parsed = VfxEffectDocument.Deserialize(File.ReadAllText(entry.FullPath, Encoding.UTF8));
            _diskCache[entry.FullPath] = (mtime, parsed);
            return parsed;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void EmitAnchorGizmo(
        Vector3 origin, float scale, OverlayColor color,
        List<OverlaySegment> segments, List<OverlayPoint> points)
    {
        float r = Math.Clamp(0.22f * Math.Max(0.25f, scale), 0.12f, 0.65f);
        if (segments.Count + 5 <= MaxPreviewSegments)
        {
            Vector3 px = origin + new Vector3(r, 0, 0);
            Vector3 nx = origin + new Vector3(-r, 0, 0);
            Vector3 pz = origin + new Vector3(0, 0, r);
            Vector3 nz = origin + new Vector3(0, 0, -r);
            Vector3 py = origin + new Vector3(0, r * 1.6f, 0);
            segments.Add(new OverlaySegment(px, pz, color, OverlayDepth.OnTop, 1.5f));
            segments.Add(new OverlaySegment(pz, nx, color, OverlayDepth.OnTop, 1.5f));
            segments.Add(new OverlaySegment(nx, nz, color, OverlayDepth.OnTop, 1.5f));
            segments.Add(new OverlaySegment(nz, px, color, OverlayDepth.OnTop, 1.5f));
            segments.Add(new OverlaySegment(origin, py, color, OverlayDepth.OnTop, 2.0f));
        }
        if (points.Count < MaxPreviewPoints)
        {
            points.Add(new OverlayPoint(origin, color, OverlayDepth.OnTop, 7.0f));
        }
    }

    private static bool TryExtractTransform(
        float[] m, Vector3 localOffset, float scale, bool followRotation,
        out Vector3 worldOrigin, out Matrix4x4 rotScale)
    {
        worldOrigin = default;
        rotScale = Matrix4x4.Identity;
        if (!IsFinite(localOffset) || !float.IsFinite(scale) || scale <= 0.0f) return false;
        for (int i = 0; i < 16; ++i)
            if (!float.IsFinite(m[i])) return false;

        // Column-major 4x4 matrix from WorldMatrices.WorldOf (translation in m[12..14]).
        Vector3 colX = new(m[0], m[1], m[2]);
        Vector3 colY = new(m[4], m[5], m[6]);
        Vector3 colZ = new(m[8], m[9], m[10]);
        Vector3 pos = new(m[12], m[13], m[14]);

        Vector3 rx = NormalizeOrFallback(colX, Vector3.UnitX);
        Vector3 ry = NormalizeOrFallback(colY, Vector3.UnitY);
        Vector3 rz = NormalizeOrFallback(colZ, Vector3.UnitZ);

        worldOrigin = followRotation
            ? pos + rx * localOffset.X + ry * localOffset.Y + rz * localOffset.Z
            : pos + localOffset;
        if (!IsFinite(worldOrigin)) return false;

        if (followRotation)
        {
            rotScale = new Matrix4x4(
                rx.X * scale, rx.Y * scale, rx.Z * scale, 0,
                ry.X * scale, ry.Y * scale, ry.Z * scale, 0,
                rz.X * scale, rz.Y * scale, rz.Z * scale, 0,
                0, 0, 0, 1);
        }
        else
        {
            rotScale = Matrix4x4.CreateScale(scale);
        }
        return true;
    }

    private static Vector3 NormalizeOrFallback(Vector3 v, Vector3 fallback)
    {
        float len = v.Length();
        return float.IsFinite(len) && len > 1e-5f ? v / len : fallback;
    }

    private static int EstimateCycleTicks(VfxEffectDocument doc)
    {
        int max = DefaultLoopTicks;
        foreach (VfxEmitterModel em in doc.Emitters)
        {
            if (!em.Enabled) continue;
            int end = (int)em.StartTick + (int)em.EmitDurationTicks + (int)em.LifeTicksMax;
            if (em.LoopPeriodTicks > 0u) end = Math.Max(end, (int)em.LoopPeriodTicks);
            if (end > max) max = end;
        }
        return Math.Clamp(max, 24, MaxSimulatedTick);
    }

    private static OverlayColor ToOverlayColor(Vector3 rgb, float alpha)
    {
        // Tone-map HDR particle RGB smoothly into sRGB [0,1] for ViewportOverlay.
        static float Tone(float c)
        {
            if (!float.IsFinite(c) || c <= 0.0f) return 0.0f;
            float mapped = c / (1.0f + c * 0.45f);
            return Math.Clamp(mapped, 0.0f, 1.0f);
        }
        float a = float.IsFinite(alpha) ? Math.Clamp(alpha, 0.05f, 1.0f) : 1.0f;
        return new OverlayColor(Tone(rgb.X), Tone(rgb.Y), Tone(rgb.Z), a);
    }

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
