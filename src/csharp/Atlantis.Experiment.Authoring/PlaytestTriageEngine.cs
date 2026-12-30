using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace Atlantis.Experiment.Authoring;

// Deterministic schedule/spatial/protection playtest evaluator, runtime trace ingester, and bounded repair synthesizer (Spec 0353 R1-R3).
public static class PlaytestTriageEngine
{
    public const string RuntimeTraceSchema = "atlantis.playtest_trace/1";

    public static WorkspaceResult<PlaytestTriageReport> Evaluate(
        WorkspaceSnapshotContext ctx,
        int activeVersion,
        string activeDigest,
        PlaytestSpec? specOverride = null,
        string? traceReportPath = null,
        IReadOnlyDictionary<string, Vector3>? expectedLockedWorldPos = null)
    {
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(ctx.SnapshotDir, ctx.Manifest.WaveRelativePath));
        SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(ctx.SnapshotDir, ctx.Manifest.SceneRelativePath));
        PlaytestSpec spec = specOverride ?? PlaytestSpec.CreateDefault(prot, waves);

        RuleScheduleDocument ruleSched = waves.ToRuleSchedule();
        RuleEditableWindow win = prot.ToRuleProtection().EditableWindow;
        RuleScheduleAnalysis analysis = RuleScheduleAnalyzer.Analyze(ruleSched, win);

        var anomalies = new List<PlaytestAnomaly>();
        int nextId = 1;
        void AddAnomaly(string cat, string sev, string code, ulong? tick, string? guid, IReadOnlyList<string> items, string msg, string action) =>
            anomalies.Add(new PlaytestAnomaly($"AN-{nextId++:D3}", cat, sev, code, tick, guid, items, msg, action));

        // 1. Schedule / pacing playtest assertions.
        if (spec.MinPulses.HasValue && analysis.PulseCount < spec.MinPulses.Value)
        {
            AddAnomaly("schedule", "error", "PT_PULSE_COUNT", analysis.WindowStartTick, null, Array.Empty<string>(),
                $"Pulse count {analysis.PulseCount} < required minPulses={spec.MinPulses.Value} in {analysis.GroupId}.",
                $"Redistribute editable {analysis.GroupId} items into at least {spec.MinPulses.Value} distinct pulses.");
        }
        if (spec.MaxPulses.HasValue && analysis.PulseCount > spec.MaxPulses.Value)
        {
            AddAnomaly("schedule", "error", "PT_PULSE_COUNT", analysis.WindowStartTick, null, Array.Empty<string>(),
                $"Pulse count {analysis.PulseCount} > allowed maxPulses={spec.MaxPulses.Value} in {analysis.GroupId}.",
                $"Consolidate editable {analysis.GroupId} items into at most {spec.MaxPulses.Value} pulses.");
        }
        if (spec.MaxPeakConcurrent.HasValue && analysis.PeakConcurrentActive > spec.MaxPeakConcurrent.Value)
        {
            List<string> peakItems = FindActiveItemIdsAtTick(ruleSched, analysis.PeakTick);
            AddAnomaly("schedule", "error", "PT_PEAK_EXCEEDED", analysis.PeakTick, null, peakItems,
                $"Peak concurrent active {analysis.PeakConcurrentActive} at tick {analysis.PeakTick} exceeds maxPeakConcurrent={spec.MaxPeakConcurrent.Value}.",
                $"Spread overlapping items around tick {analysis.PeakTick} to keep concurrency <= {spec.MaxPeakConcurrent.Value}.");
        }
        if (spec.MinPeakConcurrent.HasValue && analysis.PeakConcurrentActive < spec.MinPeakConcurrent.Value)
        {
            AddAnomaly("schedule", "error", "PT_PEAK_BELOW_MIN", analysis.PeakTick, null, Array.Empty<string>(),
                $"Peak concurrent active {analysis.PeakConcurrentActive} < required minPeakConcurrent={spec.MinPeakConcurrent.Value}.",
                $"Group at least {spec.MinPeakConcurrent.Value} items into a shared burst tick.");
        }
        if (spec.MinInteriorBreatherTicks.HasValue && analysis.Pulses.Count >= 2 &&
            analysis.MinInteriorBreatherTicks.HasValue && analysis.MinInteriorBreatherTicks.Value < spec.MinInteriorBreatherTicks.Value)
        {
            int worstIdx = 0;
            for (int i = 1; i < analysis.InteriorBreathers.Count; ++i)
            {
                if (analysis.InteriorBreathers[i] < analysis.InteriorBreathers[worstIdx]) worstIdx = i;
            }
            ulong gapTick = analysis.Pulses[worstIdx].EndTick;
            AddAnomaly("schedule", "error", "PT_BREATHER_TOO_SHORT", gapTick, null, Array.Empty<string>(),
                $"Interior breather {analysis.MinInteriorBreatherTicks.Value}t at tick {gapTick} < minInteriorBreatherTicks={spec.MinInteriorBreatherTicks.Value}t.",
                $"Widen spacing between pulse {worstIdx + 1} and pulse {worstIdx + 2} to >= {spec.MinInteriorBreatherTicks.Value} ticks.");
        }
        if (spec.MaxItemsPerTick.HasValue && analysis.MaxItemsPerTick > spec.MaxItemsPerTick.Value)
        {
            AddAnomaly("schedule", "error", "PT_MAX_ITEMS_PER_TICK", analysis.PeakTick, null, Array.Empty<string>(),
                $"Max items on a single tick ({analysis.MaxItemsPerTick}) exceeds maxItemsPerTick={spec.MaxItemsPerTick.Value}.",
                $"Limit simultaneous spawns per tick to <= {spec.MaxItemsPerTick.Value}.");
        }

        // 2. Spatial & protection playtest assertions.
        Dictionary<int, Matrix4x4> worldMatrices = ComputeWorldMatrices(scene);
        Dictionary<string, Vector3> worldPosByGuid = ExtractWorldPositions(scene, worldMatrices);
        foreach (ProtectionEntityPolicy locked in prot.ProtectedEntities)
        {
            if (!worldPosByGuid.TryGetValue(locked.EntityGuid, out Vector3 actual))
            {
                AddAnomaly("protection", "error", "PT_PROTECTED_ENTITY_MISSING", null, locked.EntityGuid, Array.Empty<string>(),
                    $"Protected entity '{locked.Label}' ({locked.EntityGuid}) is missing from scene.",
                    "Restore protected entity node in scene.");
                continue;
            }
            Vector3 expected = expectedLockedWorldPos is not null && expectedLockedWorldPos.TryGetValue(locked.EntityGuid, out Vector3 basePos)
                ? basePos
                : new Vector3(locked.ExpectedWorldPosition[0], locked.ExpectedWorldPosition[1], locked.ExpectedWorldPosition[2]);
            float drift = Vector3.Distance(actual, expected);
            if (drift > 1e-3f)
            {
                AddAnomaly("protection", "error", "PT_LOCKED_WORLD_DRIFT", null, locked.EntityGuid, Array.Empty<string>(),
                    $"Locked entity '{locked.Label}' drifted {drift:0.####}m from expected world position.",
                    "Revert locked entity and ancestor transforms to baseline.");
            }
        }

        if (spec.EntityBounds is not null)
        {
            foreach (PlaytestEntityBoundsRule br in spec.EntityBounds)
            {
                if (!worldPosByGuid.TryGetValue(br.EntityGuid, out Vector3 pos))
                {
                    AddAnomaly("spec", "error", "PT_UNKNOWN_ENTITY_RULE", null, br.EntityGuid, Array.Empty<string>(),
                        $"Playtest entityBounds references non-existent entity '{br.EntityGuid}'.",
                        $"Correct or remove entityBounds rule targeting '{br.EntityGuid}'.");
                    continue;
                }
                bool outMin = br.MinPosition is not null && (pos.X < br.MinPosition[0] - 1e-4f || pos.Y < br.MinPosition[1] - 1e-4f || pos.Z < br.MinPosition[2] - 1e-4f);
                bool outMax = br.MaxPosition is not null && (pos.X > br.MaxPosition[0] + 1e-4f || pos.Y > br.MaxPosition[1] + 1e-4f || pos.Z > br.MaxPosition[2] + 1e-4f);
                if (outMin || outMax)
                {
                    AddAnomaly("spatial", "error", "PT_ENTITY_OUT_OF_BOUNDS", null, br.EntityGuid, Array.Empty<string>(),
                        $"Entity {br.EntityGuid} position [{pos.X:0.##}, {pos.Y:0.##}, {pos.Z:0.##}] is outside playtest spatial bounds.",
                        $"Clamp {br.EntityGuid} position inside configured minPosition/maxPosition bounds.");
                }
            }
        }

        if (spec.MinDistanceFromLocked.HasValue && spec.MinDistanceFromLocked.Value > 0f)
        {
            float minDist = spec.MinDistanceFromLocked.Value;
            foreach (WritableEntityPolicy w in prot.WritableEntities)
            {
                if (!worldPosByGuid.TryGetValue(w.EntityGuid, out Vector3 wPos)) continue;
                foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
                {
                    if (!worldPosByGuid.TryGetValue(p.EntityGuid, out Vector3 pPos)) continue;
                    float d = Vector3.Distance(wPos, pPos);
                    if (d < minDist - 1e-4f)
                    {
                        AddAnomaly("spatial", "error", "PT_LOCKED_CLEARANCE_VIOLATION", null, w.EntityGuid, Array.Empty<string>(),
                            $"Writable entity '{w.Label}' is {d:0.###}m from locked '{p.Label}' (< minDistanceFromLocked={minDist:0.###}m).",
                            $"Reposition '{w.Label}' at least {minDist:0.###}m away from '{p.Label}'.");
                        break;
                    }
                }
            }
        }

        if (spec.RequireEffectiveDeltaFromBase && ctx.CandidateId is not null && string.Equals(ctx.ContentDigest, activeDigest, StringComparison.Ordinal))
        {
            AddAnomaly("schedule", "error", "PT_NO_DELTA_FROM_BASE", null, null, Array.Empty<string>(),
                "Candidate content digest is identical to active baseline (no effective change).",
                "Propose an effective schedule or writable-entity change.");
        }

        // 3. Optional runtime atlantis.playtest_trace/1 ingestion.
        PlaytestRuntimeTraceSummary? traceSummary = null;
        if (!string.IsNullOrWhiteSpace(traceReportPath))
        {
            var traceRes = IngestRuntimeTrace(traceReportPath, anomalies, ref nextId);
            if (!traceRes.Ok)
                return WorkspaceResult<PlaytestTriageReport>.Fail(traceRes.Code, traceRes.Message, traceRes.FieldPath);
            traceSummary = traceRes.Data;
        }

        bool isStale = ctx.CandidateId is not null && ctx.BaseVersion != activeVersion;
        int errorCount = anomalies.Count(static a => a.Severity == "error");
        string verdict = errorCount == 0 ? "PASS" : "FAIL";
        string triageStatus = isStale ? "STALE" : (verdict == "PASS" ? "READY_FOR_REVIEW" : "NEEDS_REPAIR");
        int score = Math.Max(0, 100 - errorCount * 25 - anomalies.Count(static a => a.Severity == "warning") * 5);

        PlaytestSuggestedRepair? suggested = null;
        if (errorCount > 0 && !isStale)
        {
            var synth = SynthesizeBoundedRepair(waves, scene, prot, spec, anomalies, worldPosByGuid);
            if (synth.Ok) suggested = synth.Data;
        }

        return WorkspaceResult<PlaytestTriageReport>.Success(new PlaytestTriageReport(
            PlaytestTriageReport.SchemaId,
            ctx.SourceKind,
            ctx.BaseVersion,
            ctx.CandidateId,
            ctx.ContentDigest,
            verdict,
            triageStatus,
            score,
            analysis,
            anomalies,
            traceSummary,
            suggested));
    }

    // Synthesizes a strictly policy-compliant repair patch (only EditableWindow items and WritableEntities with "position").
    public static WorkspaceResult<PlaytestSuggestedRepair> SynthesizeBoundedRepair(
        WaveDocument waves,
        SceneSourceDocument scene,
        ProtectionDocument prot,
        PlaytestSpec spec,
        IReadOnlyList<PlaytestAnomaly> anomalies,
        Dictionary<string, Vector3>? cachedWorldPos = null)
    {
        bool needSchedule = anomalies.Any(static a => a.Category == "schedule");
        bool needSpatial = anomalies.Any(static a => a.Category == "spatial");
        if (!needSchedule && !needSpatial)
            return WorkspaceResult<PlaytestSuggestedRepair>.Fail("EX_REPAIR_INFEASIBLE",
                "Reported anomalies cannot be automatically repaired within bounded writable rules (e.g. protection drift or runtime-only assertion).");

        var waveMoves = new List<WavePatchMove>();
        var sceneEdits = new List<SceneEntityEdit>();
        var parts = new List<string>();

        if (needSchedule)
        {
            var schedRepair = SynthesizeScheduleMoves(waves, prot, spec);
            if (!schedRepair.Ok)
                return WorkspaceResult<PlaytestSuggestedRepair>.Fail(schedRepair.Code, schedRepair.Message, schedRepair.FieldPath);
            waveMoves.AddRange(schedRepair.Data!);
            parts.Add($"schedule({waveMoves.Count} moves)");
        }

        if (needSpatial)
        {
            var worldPos = cachedWorldPos ?? ComputeWorldPositions(scene);
            var spatialRepair = SynthesizeSpatialEdits(scene, prot, spec, anomalies, worldPos);
            if (!spatialRepair.Ok)
                return WorkspaceResult<PlaytestSuggestedRepair>.Fail(spatialRepair.Code, spatialRepair.Message, spatialRepair.FieldPath);
            sceneEdits.AddRange(spatialRepair.Data!);
            parts.Add($"spatial({sceneEdits.Count} entity edits)");
        }

        if (waveMoves.Count == 0 && sceneEdits.Count == 0)
            return WorkspaceResult<PlaytestSuggestedRepair>.Fail("NO_EFFECTIVE_CHANGE", "No bounded repair changes required.");

        return WorkspaceResult<PlaytestSuggestedRepair>.Success(
            new PlaytestSuggestedRepair(waveMoves, sceneEdits, $"auto-repair: {string.Join(" + ", parts)}"));
    }

    private static WorkspaceResult<List<WavePatchMove>> SynthesizeScheduleMoves(
        WaveDocument waves,
        ProtectionDocument prot,
        PlaytestSpec spec)
    {
        RuleEditableWindow win = prot.ToRuleProtection().EditableWindow;
        List<WaveSpawnItem> editable = waves.Spawns
            .Where(s => s.WaveId == win.GroupId && s.AtTick >= win.StartTick && s.AtTick < win.EndTick)
            .OrderBy(static s => s.SpawnId, StringComparer.Ordinal)
            .ToList();
        if (editable.Count == 0)
            return WorkspaceResult<List<WavePatchMove>>.Fail("EX_REPAIR_INFEASIBLE", "No editable schedule items in window.");

        // Compute pre-window carryover end tick without ulong overflow so repaired pulses avoid carryover spikes.
        ulong carryoverEnd = win.StartTick;
        bool hasCarryover = false;
        foreach (WaveSpawnItem s in waves.Spawns)
        {
            if (s.WaveId == win.GroupId && s.AtTick >= win.StartTick && s.AtTick < win.EndTick) continue;
            ulong dwell = s.MaxDwellTicks > 0 ? s.MaxDwellTicks : 1UL;
            if (s.AtTick >= win.EndTick) continue;
            if (s.AtTick < win.StartTick && dwell <= win.StartTick - s.AtTick) continue;
            hasCarryover = true;
            ulong clampedEnd = dwell >= win.EndTick - s.AtTick ? win.EndTick : s.AtTick + dwell;
            carryoverEnd = Math.Max(carryoverEnd, clampedEnd);
        }

        int maxPerPulse = Math.Min(
            waves.MaxSpawnsPerTick,
            Math.Min(spec.MaxItemsPerTick ?? int.MaxValue, spec.MaxPeakConcurrent ?? int.MaxValue));
        if (maxPerPulse < 1)
            return WorkspaceResult<List<WavePatchMove>>.Fail("EX_REPAIR_INFEASIBLE", "Effective max items per pulse < 1.");

        int minReqPulses = Math.Max(1, (spec.MinPulses ?? 1) - (hasCarryover ? 1 : 0));
        int maxAllowedPulses = spec.MaxPulses.HasValue ? Math.Max(0, spec.MaxPulses.Value - (hasCarryover ? 1 : 0)) : editable.Count;
        maxAllowedPulses = Math.Min(editable.Count, maxAllowedPulses);
        ulong reqBreather = spec.MinInteriorBreatherTicks ?? 40UL;

        for (int p = minReqPulses; p <= maxAllowedPulses; ++p)
        {
            int maxCluster = (editable.Count + p - 1) / p;
            if (maxCluster > maxPerPulse) continue;
            if (spec.MinPeakConcurrent.HasValue && maxCluster < spec.MinPeakConcurrent.Value) continue;

            // Partition items evenly into p clusters and compute each cluster's max dwell.
            var buckets = new List<List<WaveSpawnItem>>(p);
            int idx = 0;
            for (int b = 0; b < p; ++b)
            {
                int sz = editable.Count / p + (b < editable.Count % p ? 1 : 0);
                buckets.Add(editable.GetRange(idx, sz));
                idx += sz;
            }

            ulong firstStart = hasCarryover ? carryoverEnd + reqBreather : win.StartTick + 30UL;
            if (firstStart >= win.EndTick) continue;

            var pulseTicks = new ulong[p];
            pulseTicks[0] = firstStart;
            bool fits = true;
            for (int b = 1; b < p; ++b)
            {
                ulong prevDwell = buckets[b - 1].Max(static x => x.MaxDwellTicks > 0 ? x.MaxDwellTicks : 1UL);
                ulong nextTick = pulseTicks[b - 1] + prevDwell + reqBreather + 10UL;
                if (nextTick >= win.EndTick) { fits = false; break; }
                pulseTicks[b] = nextTick;
            }
            if (!fits) continue;

            // Spread any spare slack evenly across pulses for balanced pacing.
            ulong lastDwell = buckets[p - 1].Max(static x => x.MaxDwellTicks > 0 ? x.MaxDwellTicks : 1UL);
            ulong idealEnd = Math.Min(win.EndTick - 10UL, pulseTicks[p - 1] + lastDwell);
            if (p > 1 && win.EndTick > idealEnd + 20UL)
            {
                ulong slackPerGap = (win.EndTick - 10UL - idealEnd) / (ulong)p;
                for (int b = 1; b < p; ++b)
                    pulseTicks[b] = Math.Min(win.EndTick - 1UL, pulseTicks[b] + slackPerGap * (ulong)b);
            }

            var moves = new List<WavePatchMove>(editable.Count);
            var moveMap = new Dictionary<string, (ulong Tick, string Group)>(StringComparer.Ordinal);
            for (int b = 0; b < p; ++b)
            {
                string grp = $"repair_p{b + 1}";
                foreach (WaveSpawnItem it in buckets[b])
                {
                    moves.Add(new WavePatchMove(it.SpawnId, pulseTicks[b], grp));
                    moveMap[it.SpawnId] = (pulseTicks[b], grp);
                }
            }

            // Verify synthesized schedule directly against RuleScheduleAnalyzer before accepting.
            var testItems = waves.ToRuleSchedule().Items
                .Select(i => moveMap.TryGetValue(i.ItemId, out var mv) ? i with { AtTick = mv.Tick, SubGroupId = mv.Group } : i)
                .ToList();
            RuleScheduleAnalysis check = RuleScheduleAnalyzer.Analyze(waves.ToRuleSchedule() with { Items = testItems }, win);
            bool ok = (!spec.MinPulses.HasValue || check.PulseCount >= spec.MinPulses.Value)
                && (!spec.MaxPulses.HasValue || check.PulseCount <= spec.MaxPulses.Value)
                && (!spec.MinPeakConcurrent.HasValue || check.PeakConcurrentActive >= spec.MinPeakConcurrent.Value)
                && (!spec.MaxPeakConcurrent.HasValue || check.PeakConcurrentActive <= spec.MaxPeakConcurrent.Value)
                && (!spec.MaxItemsPerTick.HasValue || check.MaxItemsPerTick <= spec.MaxItemsPerTick.Value)
                && (!spec.MinInteriorBreatherTicks.HasValue || check.Pulses.Count < 2 || (check.MinInteriorBreatherTicks ?? ulong.MaxValue) >= spec.MinInteriorBreatherTicks.Value);
            if (ok) return WorkspaceResult<List<WavePatchMove>>.Success(moves);
        }

        return WorkspaceResult<List<WavePatchMove>>.Fail("EX_REPAIR_INFEASIBLE",
            $"Could not synthesize a schedule inside [{win.StartTick}, {win.EndTick}) satisfying all playtest constraints.");
    }

    private static WorkspaceResult<List<SceneEntityEdit>> SynthesizeSpatialEdits(
        SceneSourceDocument scene,
        ProtectionDocument prot,
        PlaytestSpec spec,
        IReadOnlyList<PlaytestAnomaly> anomalies,
        Dictionary<string, Vector3> worldPosByGuid)
    {
        var writableMap = prot.WritableEntities.ToDictionary(static w => w.EntityGuid, StringComparer.OrdinalIgnoreCase);
        var boundsByGuid = (spec.EntityBounds ?? Array.Empty<PlaytestEntityBoundsRule>())
            .ToDictionary(static b => b.EntityGuid, StringComparer.OrdinalIgnoreCase);
        var affectedGuids = anomalies
            .Where(static a => a.Category == "spatial" && !string.IsNullOrWhiteSpace(a.EntityGuid))
            .Select(static a => a.EntityGuid!.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Dictionary<int, Matrix4x4> worldMatrices = ComputeWorldMatrices(scene);
        var edits = new List<SceneEntityEdit>();
        foreach (string guid in affectedGuids)
        {
            if (!writableMap.TryGetValue(guid, out WritableEntityPolicy? wRule) || !wRule.AllowedFields.Contains("position"))
                return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                    $"Spatial anomaly on non-writable entity '{guid}' cannot be auto-repaired.", "entityGuid", null, guid);
            if (!scene.TryGetByGuid(EntityGuid.Parse(guid), out SceneNodeView? node) || node is null)
                return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                    $"Spatial anomaly entity '{guid}' missing from scene.", "entityGuid", null, guid);

            // Solve bounds and locked clearance in world space, then transform back via parent inverse matrix (M12).
            Vector3 targetWorld = worldPosByGuid[guid];
            if (boundsByGuid.TryGetValue(guid, out PlaytestEntityBoundsRule? br))
                targetWorld = ClampToBounds(targetWorld, br);

            if (spec.MinDistanceFromLocked.HasValue && spec.MinDistanceFromLocked.Value > 0f)
            {
                float reqDist = spec.MinDistanceFromLocked.Value + 0.1f;
                foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
                {
                    if (!worldPosByGuid.TryGetValue(p.EntityGuid, out Vector3 pPos)) continue;
                    Vector3 delta = targetWorld - pPos;
                    float dist = delta.Length();
                    if (dist < spec.MinDistanceFromLocked.Value)
                    {
                        Vector3 dir = dist > 1e-4f ? delta / dist : new Vector3(1f, 0f, 0f);
                        targetWorld = pPos + dir * reqDist;
                        if (br is not null) targetWorld = ClampToBounds(targetWorld, br);
                    }
                }
                foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
                {
                    if (worldPosByGuid.TryGetValue(p.EntityGuid, out Vector3 pPos) && Vector3.Distance(targetWorld, pPos) < spec.MinDistanceFromLocked.Value - 1e-3f)
                        return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                            $"Cannot satisfy both entityBounds and minDistanceFromLocked for '{guid}'.", "entityBounds", null, guid);
                }
            }

            Vector3 localPos = targetWorld;
            Matrix4x4 parentWorld = Matrix4x4.Identity;
            bool hasParent = node.ParentNodeId.HasValue && worldMatrices.TryGetValue(node.ParentNodeId.Value, out parentWorld);
            if (hasParent)
            {
                if (!Matrix4x4.Invert(parentWorld, out Matrix4x4 invParent)
                    || !float.IsFinite(invParent.M11) || !float.IsFinite(invParent.M41))
                {
                    return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                        $"Parent transform of '{guid}' is non-invertible.", "entityGuid", null, guid);
                }
                localPos = Vector3.Transform(targetWorld, invParent);
            }

            if (!float.IsFinite(localPos.X) || !float.IsFinite(localPos.Y) || !float.IsFinite(localPos.Z))
                return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                    $"Repaired local position for '{guid}' is non-finite.", "entityGuid", null, guid);

            float[] nextArr = { MathF.Round(localPos.X, 5), MathF.Round(localPos.Y, 5), MathF.Round(localPos.Z, 5) };
            Vector3 verifiedWorld = hasParent
                ? Vector3.Transform(new Vector3(nextArr[0], nextArr[1], nextArr[2]), parentWorld)
                : new Vector3(nextArr[0], nextArr[1], nextArr[2]);
            if (br is not null)
            {
                bool badMin = br.MinPosition is not null && (verifiedWorld.X < br.MinPosition[0] - 1e-3f || verifiedWorld.Y < br.MinPosition[1] - 1e-3f || verifiedWorld.Z < br.MinPosition[2] - 1e-3f);
                bool badMax = br.MaxPosition is not null && (verifiedWorld.X > br.MaxPosition[0] + 1e-3f || verifiedWorld.Y > br.MaxPosition[1] + 1e-3f || verifiedWorld.Z > br.MaxPosition[2] + 1e-3f);
                if (badMin || badMax)
                    return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                        $"Local-to-world round-trip for '{guid}' did not satisfy entityBounds.", "entityBounds", null, guid);
            }
            if (spec.MinDistanceFromLocked.HasValue && spec.MinDistanceFromLocked.Value > 0f)
            {
                foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
                {
                    if (worldPosByGuid.TryGetValue(p.EntityGuid, out Vector3 pPos)
                        && Vector3.Distance(verifiedWorld, pPos) < spec.MinDistanceFromLocked.Value - 1e-3f)
                        return WorkspaceResult<List<SceneEntityEdit>>.Fail("EX_REPAIR_INFEASIBLE",
                            $"Local-to-world round-trip for '{guid}' violated minDistanceFromLocked.", "entityBounds", null, guid);
                }
            }

            if (!SceneSourceDocument.VecEqual(nextArr, node.Position))
                edits.Add(new SceneEntityEdit(guid, Position: nextArr));
        }

        return WorkspaceResult<List<SceneEntityEdit>>.Success(edits);
    }

    private static WorkspaceResult<PlaytestRuntimeTraceSummary> IngestRuntimeTrace(
        string tracePath,
        List<PlaytestAnomaly> anomalies,
        ref int nextId)
    {
        if (!File.Exists(tracePath))
            return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_TRACE_NOT_FOUND", $"Runtime playtest trace not found: '{tracePath}'.", "trace");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(WorkspaceIO.ReadTextShared(tracePath));
            JsonElement root = doc.RootElement;
            string schema = root.TryGetProperty("schema", out JsonElement sEl) ? sEl.GetString() ?? "" : "";
            if (schema != RuntimeTraceSchema)
                return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE", $"Expected runtime trace schema '{RuntimeTraceSchema}', got '{schema}'.", "trace");

            string appName = root.TryGetProperty("applicationName", out JsonElement aEl) ? aEl.GetString() ?? "" : "";
            ulong fixedTicks = root.TryGetProperty("fixedTicks", out JsonElement ftEl) && ftEl.TryGetUInt64(out ulong ft) ? ft : 0UL;
            int exitCode = root.TryGetProperty("exitCode", out JsonElement ecEl) && ecEl.TryGetInt32(out int ec) ? ec : 0;
            int totalAssertions = 0, failedAssertions = 0;

            if (root.TryGetProperty("entries", out JsonElement entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in entries.EnumerateArray())
                {
                    string kind = e.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString() ?? "" : "";
                    if (!string.Equals(kind, "assertion", StringComparison.OrdinalIgnoreCase)) continue;
                    totalAssertions++;
                    if (!e.TryGetProperty("passed", out JsonElement pEl) || pEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE",
                            "Runtime trace assertion entry is missing required boolean 'passed' field.", "trace");
                    bool passed = pEl.GetBoolean();
                    if (passed) continue;
                    failedAssertions++;
                    ulong tick = e.TryGetProperty("tick", out JsonElement tEl) && tEl.TryGetUInt64(out ulong tv) ? tv : 0UL;
                    string name = e.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? "unnamed_rule" : "unnamed_rule";
                    string detail = e.TryGetProperty("detail", out JsonElement dEl) ? dEl.GetString() ?? "" : "";
                    anomalies.Add(new PlaytestAnomaly(
                        $"AN-{nextId++:D3}",
                        "runtime_trace",
                        "error",
                        "PT_RUNTIME_ASSERTION_FAILED",
                        tick,
                        null,
                        Array.Empty<string>(),
                        $"Runtime assertion '{name}' failed at tick {tick}: {detail}",
                        $"Inspect gameplay rule '{name}' around tick {tick} in runtime trace."));
                }
            }

            // Cross-check top-level trace summary counters against parsed assertion entries (M06).
            if (root.TryGetProperty("assertionsCount", out JsonElement acEl) && acEl.TryGetInt32(out int ac) && ac != totalAssertions)
                return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE",
                    $"Runtime trace assertionsCount={ac} contradicts parsed assertions ({totalAssertions}).", "trace");
            if (root.TryGetProperty("failedAssertionCount", out JsonElement fcEl) && fcEl.TryGetInt32(out int fc) && fc != failedAssertions)
                return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE",
                    $"Runtime trace failedAssertionCount={fc} contradicts parsed failures ({failedAssertions}).", "trace");
            if (root.TryGetProperty("allAssertionsPassed", out JsonElement apEl) && apEl.ValueKind is (JsonValueKind.True or JsonValueKind.False))
            {
                bool expectedAllPassed = failedAssertions == 0;
                if (apEl.GetBoolean() != expectedAllPassed)
                    return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE",
                        $"Runtime trace allAssertionsPassed={apEl.GetBoolean()} contradicts failedAssertions={failedAssertions}.", "trace");
            }
            if (exitCode != 0 && failedAssertions == 0)
            {
                anomalies.Add(new PlaytestAnomaly(
                    $"AN-{nextId++:D3}",
                    "runtime_trace",
                    "error",
                    "PT_RUNTIME_NONZERO_EXIT",
                    fixedTicks,
                    null,
                    Array.Empty<string>(),
                    $"Runtime trace exited with non-zero exitCode={exitCode}.",
                    "Inspect runtime crash or gameplay error before accepting candidate."));
            }

            return WorkspaceResult<PlaytestRuntimeTraceSummary>.Success(
                new PlaytestRuntimeTraceSummary(Path.GetFullPath(tracePath), appName, fixedTicks, totalAssertions, failedAssertions, exitCode));
        }
        catch (Exception ex)
        {
            return WorkspaceResult<PlaytestRuntimeTraceSummary>.Fail("EX_INVALID_TRACE", $"Failed to parse runtime trace '{tracePath}': {ex.Message}", "trace");
        }
    }

    private static List<string> FindActiveItemIdsAtTick(RuleScheduleDocument sched, ulong tick) =>
        sched.Items
            .Where(s => s.AtTick <= tick && (tick - s.AtTick) < (s.MaxDwellTicks > 0 ? s.MaxDwellTicks : 1UL))
            .Select(static s => s.ItemId)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToList();

    private static Vector3 ClampToBounds(Vector3 pos, PlaytestEntityBoundsRule br)
    {
        float x = pos.X, y = pos.Y, z = pos.Z;
        if (br.MinPosition is not null) { x = MathF.Max(x, br.MinPosition[0]); y = MathF.Max(y, br.MinPosition[1]); z = MathF.Max(z, br.MinPosition[2]); }
        if (br.MaxPosition is not null) { x = MathF.Min(x, br.MaxPosition[0]); y = MathF.Min(y, br.MaxPosition[1]); z = MathF.Min(z, br.MaxPosition[2]); }
        return new Vector3(x, y, z);
    }

    internal static Dictionary<int, Matrix4x4> ComputeWorldMatrices(SceneSourceDocument scene)
    {
        var byId = scene.Nodes.ToDictionary(static n => n.NodeId);
        var worldCache = new Dictionary<int, Matrix4x4>(scene.Nodes.Count);
        Matrix4x4 GetWorld(int id)
        {
            if (worldCache.TryGetValue(id, out Matrix4x4 cached)) return cached;
            SceneNodeView n = byId[id];
            Matrix4x4 local = Matrix4x4.CreateScale(n.Scale[0], n.Scale[1], n.Scale[2])
                * Matrix4x4.CreateRotationZ(n.Rotation[2])
                * Matrix4x4.CreateRotationX(n.Rotation[0])
                * Matrix4x4.CreateRotationY(n.Rotation[1])
                * Matrix4x4.CreateTranslation(n.Position[0], n.Position[1], n.Position[2]);
            Matrix4x4 world = n.ParentNodeId.HasValue && byId.ContainsKey(n.ParentNodeId.Value)
                ? local * GetWorld(n.ParentNodeId.Value)
                : local;
            worldCache[id] = world;
            return world;
        }
        foreach (SceneNodeView n in scene.Nodes) GetWorld(n.NodeId);
        return worldCache;
    }

    internal static Dictionary<string, Vector3> ComputeWorldPositions(SceneSourceDocument scene) =>
        ExtractWorldPositions(scene, ComputeWorldMatrices(scene));

    private static Dictionary<string, Vector3> ExtractWorldPositions(SceneSourceDocument scene, Dictionary<int, Matrix4x4> worldMatrices)
    {
        var result = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);
        foreach (SceneNodeView n in scene.Nodes)
        {
            Matrix4x4 w = worldMatrices[n.NodeId];
            result[n.Guid.ToString().ToLowerInvariant()] = new Vector3(w.M41, w.M42, w.M43);
        }
        return result;
    }
}
