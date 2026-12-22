using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Atlantis.Vfx.Authoring;

public sealed record VfxSimulatedParticle(
    string EmitterId,
    int EmitterIndex,
    uint BirthSeq,
    Vector3 Position,
    Vector3 Velocity,
    float Width,
    float Height,
    float Rotation,
    Vector3 Rgb,
    float Alpha,
    VfxRenderKind RenderMode,
    VfxBlendKind BlendMode,
    VfxProceduralKind ProceduralShape);

public sealed record VfxTickSnapshot(
    uint Tick,
    int TotalLive,
    IReadOnlyDictionary<string, int> LiveByEmitter,
    IReadOnlyList<VfxSimulatedParticle> Particles,
    IReadOnlyDictionary<string, ulong> EmitterTrajectoryHashes,
    uint SpawnRejected,
    ulong SubEmitterSpawns = 0UL);

public sealed record VfxSimulationSummary(
    string DocumentId,
    string SemanticHash,
    uint Seed,
    uint MaxTick,
    int PeakLiveParticles,
    long TotalCumulativeParticleTicks,
    IReadOnlyDictionary<string, long> CumulativeParticleTicksByEmitter,
    IReadOnlyDictionary<int, VfxTickSnapshot> KeyframeSnapshots,
    uint TotalSpawnRejected,
    string RenderBackendStatus,
    ulong TotalSubEmitterSpawns = 0UL);

// Pure-managed deterministic 60 Hz CPU VFX evaluator matching C++ atlantis::runtime::VfxEvaluator (Spec 0278 R5).
public static class VfxCpuSimulator
{
    private const float TwoPi = 6.28318530718f;
    private const ulong FixedRateScale = 1_000_000UL;

    public static uint Hash32(uint x)
    {
        unchecked
        {
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return x;
        }
    }

    public static float Random01(uint instanceSeed, uint emitterHash, uint birthSeq, uint moduleTag, uint channel)
    {
        unchecked
        {
            uint s = instanceSeed ^ (emitterHash * 219833771u) ^ (birthSeq * 197782961u) ^
                     (moduleTag * 2654435761u) ^ (channel * 374761393u);
            return (Hash32(s) & 0x00FFFFFFu) / 16777216.0f;
        }
    }

    private struct LiveParticle
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public uint BirthTick;
        public uint LifeTicks;
        public uint BirthSeq;
        public float BaseSize;
        public float Rotation;
        public float AngularVelocity;
        public Vector4 BaseColor;
        public byte Depth;
    }

    private struct SubEmitEvent
    {
        public int TargetEmitterIndex;
        public uint SpawnCount;
        public byte Depth;
        public Vector3 OriginPosition;
        public Vector3 ParentVelocity;
        public Vector4 ParentColor;
        public float InheritVelocity;
        public bool InheritColor;
    }

    private sealed class EmitterState
    {
        public uint NextBirthSeq;
        public ulong RateAccumFixed;
        public readonly List<LiveParticle> Particles = [];
    }

    public static VfxTickSnapshot EvaluateAtTick(VfxEffectDocument doc, uint targetTick, uint? seedOverride = null)
    {
        VfxSimulationSummary summary = Simulate(doc, targetTick, [checked((int)targetTick)], seedOverride);
        return summary.KeyframeSnapshots[checked((int)targetTick)];
    }

    public static VfxSimulationSummary Simulate(
        VfxEffectDocument doc,
        uint maxTick = 72u,
        IEnumerable<int>? keyframeTicks = null,
        uint? seedOverride = null)
    {
        uint seed = seedOverride ?? doc.Seed;
        float dt = 1.0f / Math.Max(1u, doc.TickHz);
        var requestedKeyframes = new HashSet<int>(keyframeTicks ?? [0, 6, 10, 35, 36, 54, 72]);

        var states = new EmitterState[doc.Emitters.Count];
        var cumulativeByEmitter = new Dictionary<string, long>(StringComparer.Ordinal);
        for (int i = 0; i < doc.Emitters.Count; ++i)
        {
            states[i] = new EmitterState();
            cumulativeByEmitter[doc.Emitters[i].Id] = 0L;
        }

        float intensityOverride = 1.0f;
        var tintOverride = Vector3.One;
        foreach (VfxParameterModel param in doc.Parameters)
        {
            if (param.Id == "intensity" && param.Type == VfxParameterKind.Float)
                intensityOverride = param.DefaultValue[0];
            else if (param.Id == "tint" && param.Type == VfxParameterKind.LinearRgb)
                tintOverride = new Vector3(param.DefaultValue[0], param.DefaultValue[1], param.DefaultValue[2]);
        }

        int peakLive = 0;
        long totalCumulative = 0L;
        uint spawnRejected = 0u;
        ulong subEmitterSpawns = 0UL;
        var snapshots = new Dictionary<int, VfxTickSnapshot>();
        var pendingSubEmits = new List<SubEmitEvent>();

        void EnqueueSubEmits(int srcIdx, in LiveParticle parentPt, VfxSubEmitterTriggerKind trigger)
        {
            if (parentPt.Depth >= VfxBinaryCompiler.MaxSubEmitterDepth) return;
            VfxEmitterModel srcEm = doc.Emitters[srcIdx];
            if (srcEm.SubEmitters.Count == 0) return;
            uint srcHash = VfxEffectDocument.ComputeStableHash(srcEm.Id);
            uint modTag = trigger == VfxSubEmitterTriggerKind.OnDeath ? 6u : 7u;
            for (int rIdx = 0; rIdx < srcEm.SubEmitters.Count; ++rIdx)
            {
                VfxSubEmitterRuleModel rule = srcEm.SubEmitters[rIdx];
                if (rule.Trigger != trigger || rule.SpawnCount == 0u) continue;
                int tgtIdx = VfxBinaryCompiler.ResolveSubEmitterTargetIndex(doc, rule);
                if (tgtIdx < 0 || tgtIdx >= doc.Emitters.Count) continue;
                VfxEmitterModel tgtEm = doc.Emitters[tgtIdx];
                if (!tgtEm.Enabled || tgtEm.RenderMode == VfxRenderKind.Ribbon) continue;
                if (rule.Probability <= 0.0f) continue;
                if (rule.Probability < 1.0f && Random01(seed, srcHash, parentPt.BirthSeq, modTag, (uint)rIdx) > rule.Probability)
                    continue;
                pendingSubEmits.Add(new SubEmitEvent
                {
                    TargetEmitterIndex = tgtIdx,
                    SpawnCount = rule.SpawnCount,
                    Depth = (byte)(parentPt.Depth + 1),
                    OriginPosition = parentPt.Position,
                    ParentVelocity = parentPt.Velocity,
                    ParentColor = parentPt.BaseColor,
                    InheritVelocity = rule.InheritVelocity,
                    InheritColor = rule.InheritColor,
                });
            }
        }

        void SpawnOne(int emitterIdx, uint tick, byte depth, in SubEmitEvent? subEv)
        {
            VfxEmitterModel em = doc.Emitters[emitterIdx];
            EmitterState st = states[emitterIdx];
            uint eHash = VfxEffectDocument.ComputeStableHash(em.Id);
            uint birthSeq = st.NextBirthSeq++;
            if (st.Particles.Count >= em.Capacity)
            {
                spawnRejected++;
                return;
            }

            float rAz = Random01(seed, eHash, birthSeq, 1u, 0u);
            float rTilt = Random01(seed, eHash, birthSeq, 1u, 1u);
            float rRad = Random01(seed, eHash, birthSeq, 1u, 2u);
            float rSpd = Random01(seed, eHash, birthSeq, 2u, 0u);
            float rLife = Random01(seed, eHash, birthSeq, 3u, 0u);
            float rSize = Random01(seed, eHash, birthSeq, 4u, 0u);
            float rRot = Random01(seed, eHash, birthSeq, 5u, 0u);
            float rAng = Random01(seed, eHash, birthSeq, 5u, 1u);

            float azimuth = rAz * TwoPi;
            float tilt = Lerp(em.TiltMinRadians, em.TiltMaxRadians, rTilt);
            float cosTilt = MathF.Cos(tilt);
            float sinTilt = MathF.Sin(tilt);
            var dir = new Vector3(MathF.Cos(azimuth) * cosTilt, sinTilt, MathF.Sin(azimuth) * cosTilt);

            var pos = new Vector3(em.LocalOffset[0], em.LocalOffset[1], em.LocalOffset[2]);
            if (em.EmitShape == VfxShapeKind.Sphere && em.ShapeRadius > 0.0f)
            {
                pos += dir * (em.ShapeRadius * MathF.Cbrt(rRad));
            }
            else if (em.EmitShape == VfxShapeKind.Cone && em.ShapeRadius > 0.0f)
            {
                float rad = em.ShapeRadius * MathF.Sqrt(rRad);
                pos += new Vector3(MathF.Cos(azimuth) * rad, 0.0f, MathF.Sin(azimuth) * rad);
            }

            float speed = Lerp(em.SpeedMin, em.SpeedMax, rSpd);
            Vector3 vel = dir * speed;
            var baseColor = new Vector4(em.BaseColorRgba[0], em.BaseColorRgba[1], em.BaseColorRgba[2], em.BaseColorRgba[3]);
            if (subEv.HasValue)
            {
                SubEmitEvent ev = subEv.Value;
                pos += ev.OriginPosition;
                vel += ev.ParentVelocity * ev.InheritVelocity;
                if (ev.InheritColor)
                {
                    baseColor = new Vector4(
                        baseColor.X * ev.ParentColor.X,
                        baseColor.Y * ev.ParentColor.Y,
                        baseColor.Z * ev.ParentColor.Z,
                        baseColor.W);
                }
            }

            uint lifeSpan = em.LifeTicksMax - em.LifeTicksMin;
            uint life = em.LifeTicksMin + (lifeSpan == 0u ? 0u : (uint)(rLife * (lifeSpan + 1u)) % (lifeSpan + 1u));
            life = Math.Max(1u, life);

            var pt = new LiveParticle
            {
                Position = pos,
                Velocity = vel,
                BirthTick = tick,
                LifeTicks = life,
                BirthSeq = birthSeq,
                BaseSize = Lerp(em.SizeMin, em.SizeMax, rSize),
                Rotation = Lerp(em.RotationMinRadians, em.RotationMaxRadians, rRot),
                AngularVelocity = Lerp(em.AngularVelocityMin, em.AngularVelocityMax, rAng),
                BaseColor = baseColor,
                Depth = depth,
            };
            st.Particles.Add(pt);
            if (subEv.HasValue) subEmitterSpawns++;
            EnqueueSubEmits(emitterIdx, in pt, VfxSubEmitterTriggerKind.OnBirth);
        }

        for (uint t = 0u; t <= maxTick; ++t)
        {
            pendingSubEmits.Clear();
            for (int eIdx = 0; eIdx < doc.Emitters.Count; ++eIdx)
            {
                VfxEmitterModel em = doc.Emitters[eIdx];
                EmitterState st = states[eIdx];

                // 1. Cull particles dead on or before tick t: alive on [birthTick, birthTick + lifeTicks).
                int write = 0;
                for (int i = 0; i < st.Particles.Count; ++i)
                {
                    LiveParticle pt = st.Particles[i];
                    if (pt.BirthTick + pt.LifeTicks <= t)
                    {
                        if (em.RenderMode != VfxRenderKind.Ribbon)
                            EnqueueSubEmits(eIdx, in pt, VfxSubEmitterTriggerKind.OnDeath);
                        continue;
                    }
                    st.Particles[write++] = pt;
                }
                if (write < st.Particles.Count)
                    st.Particles.RemoveRange(write, st.Particles.Count - write);

                if (em.RenderMode == VfxRenderKind.Ribbon)
                {
                    if (em.Enabled && t >= em.StartTick)
                    {
                        float angle = t * dt * 4.2f;
                        var anchor = new Vector3(
                            em.LocalOffset[0] + MathF.Cos(angle) * 1.4f,
                            em.LocalOffset[1] + 0.8f + MathF.Sin(angle * 2.0f) * 0.35f,
                            em.LocalOffset[2] + MathF.Sin(angle) * 1.4f);
                        bool addPoint = st.Particles.Count == 0 ||
                                        Vector3.Distance(anchor, st.Particles[^1].Position) >= em.RibbonMinSegmentDist;
                        if (addPoint)
                        {
                            st.Particles.Add(new LiveParticle
                            {
                                Position = anchor,
                                Velocity = Vector3.Zero,
                                BirthTick = t,
                                LifeTicks = Math.Max(1u, em.LifeTicksMin),
                                BirthSeq = st.NextBirthSeq++,
                                BaseSize = em.RibbonWidth,
                                BaseColor = new Vector4(em.BaseColorRgba[0], em.BaseColorRgba[1], em.BaseColorRgba[2], em.BaseColorRgba[3]),
                            });
                            if (st.Particles.Count > em.RibbonMaxPoints)
                            {
                                st.Particles.RemoveRange(0, st.Particles.Count - (int)em.RibbonMaxPoints);
                            }
                        }
                    }
                    continue;
                }

                // 2. Advance surviving old particles by 1 fixed tick.
                float dragFactor = em.Drag > 0.0f ? MathF.Exp(-em.Drag * dt) : 1.0f;
                var accel = new Vector3(em.Gravity[0], em.Gravity[1] + em.Buoyancy, em.Gravity[2]);
                for (int i = 0; i < st.Particles.Count; ++i)
                {
                    LiveParticle pt = st.Particles[i];
                    pt.Velocity = (pt.Velocity + accel * dt) * dragFactor;
                    pt.Position += pt.Velocity * dt;
                    pt.Rotation += pt.AngularVelocity * dt;
                    st.Particles[i] = pt;
                }

                // 3. Spawn new particles for tick t at age 0 (skipped for triggeredOnly emitters).
                if (em.Enabled && !em.TriggeredOnly && t >= em.StartTick)
                {
                    uint elapsed = t - em.StartTick;
                    uint period = Math.Max(1u, em.LoopPeriodTicks);
                    uint loopIdx = em.LoopCount == 1u ? 0u : elapsed / period;
                    uint cycleTick = em.LoopCount == 1u ? elapsed : elapsed % period;
                    bool inLoopBudget = em.LoopCount == 0u || loopIdx < em.LoopCount;

                    uint toSpawn = 0u;
                    if (inLoopBudget)
                    {
                        if (em.BurstCount > 0u && cycleTick == 0u) toSpawn += em.BurstCount;
                        if (em.RatePerSecond > 0.0f && (em.EmitDurationTicks == 0u || cycleTick < em.EmitDurationTicks))
                        {
                            double perTick = (double)em.RatePerSecond / Math.Max(1u, doc.TickHz);
                            st.RateAccumFixed += (ulong)Math.Round(perTick * FixedRateScale);
                            toSpawn += (uint)(st.RateAccumFixed / FixedRateScale);
                            st.RateAccumFixed %= FixedRateScale;
                        }
                    }

                    for (uint s = 0u; s < toSpawn; ++s)
                    {
                        SpawnOne(eIdx, t, 0, null);
                    }
                }
            }

            // 4. Drain bounded FIFO sub-emitter events deterministically (depth <= 2).
            for (int qIdx = 0; qIdx < pendingSubEmits.Count; ++qIdx)
            {
                SubEmitEvent ev = pendingSubEmits[qIdx];
                SubEmitEvent? evOpt = ev;
                for (uint s = 0u; s < ev.SpawnCount; ++s)
                {
                    SpawnOne(ev.TargetEmitterIndex, t, ev.Depth, in evOpt);
                }
            }

            int liveThisTick = 0;
            for (int eIdx = 0; eIdx < doc.Emitters.Count; ++eIdx)
            {
                int count = states[eIdx].Particles.Count;
                liveThisTick += count;
                cumulativeByEmitter[doc.Emitters[eIdx].Id] += count;
            }

            if (liveThisTick > peakLive) peakLive = liveThisTick;
            totalCumulative += liveThisTick;

            if (requestedKeyframes.Contains((int)t))
            {
                snapshots[(int)t] = BuildSnapshot(doc, states, t, spawnRejected, subEmitterSpawns, intensityOverride, tintOverride);
            }
        }

        return new VfxSimulationSummary(
            doc.Id,
            doc.ComputeSemanticHash(),
            seed,
            maxTick,
            peakLive,
            totalCumulative,
            cumulativeByEmitter,
            snapshots,
            spawnRejected,
            RenderBackendStatus: "NotRun (CPU simulate mode; GPU timings unknown until target-device render)",
            TotalSubEmitterSpawns: subEmitterSpawns);
    }

    private static VfxTickSnapshot BuildSnapshot(
        VfxEffectDocument doc,
        EmitterState[] states,
        uint tick,
        uint spawnRejected,
        ulong subEmitterSpawns,
        float intensityOverride,
        Vector3 tintOverride)
    {
        var liveByEmitter = new Dictionary<string, int>(StringComparer.Ordinal);
        var particles = new List<VfxSimulatedParticle>();
        var hashes = new Dictionary<string, ulong>(StringComparer.Ordinal);

        for (int eIdx = 0; eIdx < doc.Emitters.Count; ++eIdx)
        {
            VfxEmitterModel em = doc.Emitters[eIdx];
            EmitterState st = states[eIdx];
            liveByEmitter[em.Id] = st.Particles.Count;

            float instIntensity = em.HdrIntensity * (em.IntensityParamWeight > 0.0f
                ? Lerp(1.0f, intensityOverride, Math.Clamp(em.IntensityParamWeight, 0.0f, 1.0f))
                : 1.0f);
            float tintW = Math.Clamp(em.TintParamWeight, 0.0f, 1.0f);
            var instTint = new Vector3(
                Lerp(1.0f, tintOverride.X, tintW),
                Lerp(1.0f, tintOverride.Y, tintW),
                Lerp(1.0f, tintOverride.Z, tintW));

            ulong trajHash = 14695981039346656037UL;
            foreach (LiveParticle pt in st.Particles)
            {
                uint age = tick >= pt.BirthTick ? tick - pt.BirthTick : 0u;
                float u = Math.Clamp(age / (float)Math.Max(1u, pt.LifeTicks), 0.0f, 1.0f);
                float sizeMul = SampleScalar(em.SizeOverLifeLut, u);
                Vector4 colMul = SampleColor(em.ColorOverLifeLut, u);

                float baseSize = MathF.Max(1e-4f, pt.BaseSize * sizeMul);
                float width = baseSize;
                float height = baseSize;
                if (em.RenderMode == VfxRenderKind.StretchedBillboard)
                {
                    width = MathF.Max(em.StretchMinLength, baseSize + pt.Velocity.Length() * em.StretchFactor);
                }
                var rgb = new Vector3(
                    pt.BaseColor.X * colMul.X * instTint.X * instIntensity,
                    pt.BaseColor.Y * colMul.Y * instTint.Y * instIntensity,
                    pt.BaseColor.Z * colMul.Z * instTint.Z * instIntensity);
                float alpha = Math.Clamp(pt.BaseColor.W * colMul.W, 0.0f, 1.0f);

                particles.Add(new VfxSimulatedParticle(
                    em.Id, eIdx, pt.BirthSeq, pt.Position, pt.Velocity, width, height, pt.Rotation,
                    rgb, alpha, em.RenderMode, em.BlendMode, em.ProceduralShape));

                trajHash = MixUInt(trajHash, pt.BirthSeq);
                trajHash = MixFloat(trajHash, pt.Position.X);
                trajHash = MixFloat(trajHash, pt.Position.Y);
                trajHash = MixFloat(trajHash, pt.Position.Z);
                trajHash = MixFloat(trajHash, pt.Velocity.X);
                trajHash = MixFloat(trajHash, pt.Velocity.Y);
                trajHash = MixFloat(trajHash, pt.Velocity.Z);
            }
            hashes[em.Id] = trajHash;
        }

        return new VfxTickSnapshot(tick, particles.Count, liveByEmitter, particles, hashes, spawnRejected, subEmitterSpawns);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static float SampleScalar(float[] lut, float u)
    {
        float scaled = Math.Clamp(u, 0.0f, 1.0f) * (lut.Length - 1);
        int i0 = (int)scaled;
        int i1 = Math.Min(i0 + 1, lut.Length - 1);
        return Lerp(lut[i0], lut[i1], scaled - i0);
    }

    private static Vector4 SampleColor(float[] lut, float u)
    {
        int count = lut.Length / 4;
        float scaled = Math.Clamp(u, 0.0f, 1.0f) * (count - 1);
        int i0 = (int)scaled;
        int i1 = Math.Min(i0 + 1, count - 1);
        float f = scaled - i0;
        return new Vector4(
            Lerp(lut[i0 * 4 + 0], lut[i1 * 4 + 0], f),
            Lerp(lut[i0 * 4 + 1], lut[i1 * 4 + 1], f),
            Lerp(lut[i0 * 4 + 2], lut[i1 * 4 + 2], f),
            Lerp(lut[i0 * 4 + 3], lut[i1 * 4 + 3], f));
    }

    private static ulong MixUInt(ulong h, uint v)
    {
        unchecked
        {
            for (int i = 0; i < 4; ++i)
            {
                h ^= (v >> (i * 8)) & 0xFFu;
                h *= 1099511628211UL;
            }
            return h;
        }
    }

    private static ulong MixFloat(ulong h, float f) => MixUInt(h, (uint)BitConverter.SingleToInt32Bits(f));
}
