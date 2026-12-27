using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public sealed record StaticPrecheckResult(
    OracleVerdict Verdict,
    IReadOnlyList<AssertionResult> Findings,
    TidefrontWaveSchedule? BaselineWaves,
    TidefrontWaveSchedule? CandidateWaves,
    TidefrontProtectionPolicy? Protection,
    ParsedSceneSource? BaselineScene,
    ParsedSceneSource? CandidateScene,
    bool HasEffectiveWaveDelta,
    bool HasEffectiveBuoyDelta);

// Tracks requestKey -> payloadDigest to reject conflicting reuse of an already-submitted request key.
public sealed class RequestKeyLedger
{
    private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);

    public bool TryAccept(string requestKey, string payloadDigest, out string? conflictDetail)
    {
        conflictDetail = null;
        if (string.IsNullOrWhiteSpace(requestKey)) return true;
        if (_seen.TryGetValue(requestKey, out string? prior))
        {
            if (!string.Equals(prior, payloadDigest, StringComparison.Ordinal))
            {
                conflictDetail = $"Duplicate requestKey '{requestKey}' with conflicting payload digest ({payloadDigest[..12]} != {prior[..12]}).";
                return false;
            }
            return true;
        }
        _seen[requestKey] = payloadDigest;
        return true;
    }
}

// Fail-fast static validator enforcing sealed digests, full scene/wave invariants, protection locks, and effective delta.
public static class StaticPrecheck
{
    public static StaticPrecheckResult Run(
        string baselineWavePath,
        string baselineScenePath,
        string baselineComponentsPath,
        string baselineProtectionPath,
        string candidateWavePath,
        string candidateScenePath,
        string candidateComponentsPath,
        string candidateProtectionPath,
        ExperimentManifest manifest,
        RequestKeyLedger? ledger = null,
        bool requireEffectiveChange = true)
    {
        var findings = new List<AssertionResult>();
        static StaticPrecheckResult Fail(List<AssertionResult> f, string id, string code, string detail)
        {
            f.Add(new AssertionResult(id, "Static", OracleVerdict.Fail, code, detail));
            return new StaticPrecheckResult(OracleVerdict.Fail, f, null, null, null, null, null, false, false);
        }

        // Reject any missing mandatory input before parsing or comparing.
        if (!File.Exists(baselineProtectionPath) || !File.Exists(candidateProtectionPath))
            return Fail(findings, "static.protection", "ST_PROTECTION_MISSING", "Protection policy file missing.");
        if (!File.Exists(baselineComponentsPath) || !File.Exists(candidateComponentsPath))
            return Fail(findings, "static.components", "ST_COMPONENTS_MISSING", "Mandatory scene component sidecar missing.");
        if (!File.Exists(baselineScenePath) || !File.Exists(candidateScenePath))
            return Fail(findings, "static.scene", "ST_SCENE_MISSING", "Scene source file missing.");
        if (!File.Exists(baselineWavePath) || !File.Exists(candidateWavePath))
            return Fail(findings, "static.waves", "ST_WAVE_MISSING", "Wave schedule file missing.");
        if (manifest.HasMissingRequiredInputs)
            return Fail(findings, "static.manifest", "ST_MANIFEST_INCOMPLETE", "Sealed manifest contains missing required input digest.");

        TidefrontProtectionPolicy baseProt, candProt;
        try
        {
            baseProt = TidefrontProtectionPolicy.LoadStrict(baselineProtectionPath);
            candProt = TidefrontProtectionPolicy.LoadStrict(candidateProtectionPath);
        }
        catch (Exception ex)
        {
            return Fail(findings, "static.protection", "ST_PROTECTION_INVALID", ex.Message);
        }

        if (baseProt.Sha256Hex != manifest.BaselineProtectionSha256)
            return Fail(findings, "static.baseline", "ST_STALE_BASELINE", "Stale baseline protection digest.");
        if (candProt.Sha256Hex != manifest.CandidateProtectionSha256)
            return Fail(findings, "static.manifest", "ST_MANIFEST_CANDIDATE_MISMATCH", "Candidate protection digest disagrees with sealed manifest.");
        if (candProt.Sha256Hex != baseProt.Sha256Hex)
            return Fail(findings, "static.protection", "ST_PROTECTION_TAMPERED", "Candidate protection file differs from baseline protection file.");
        if (candProt.PolicyVersion != manifest.ExpectedPolicyVersion || baseProt.PolicyVersion != manifest.ExpectedPolicyVersion)
            return Fail(findings, "static.protection", "ST_POLICY_VERSION_MISMATCH",
                $"Protection policyVersion={candProt.PolicyVersion} disagrees with expectedPolicyVersion={manifest.ExpectedPolicyVersion}.");

        TidefrontWaveSchedule baseWaves, candWaves;
        try
        {
            baseWaves = TidefrontWaveSchedule.LoadStrict(baselineWavePath);
            candWaves = TidefrontWaveSchedule.LoadStrict(candidateWavePath);
        }
        catch (Exception ex)
        {
            return Fail(findings, "static.waves", "ST_WAVE_INVALID", ex.Message);
        }

        if (baseWaves.Sha256Hex != manifest.BaselineWaveSha256)
            return Fail(findings, "static.baseline", "ST_STALE_BASELINE",
                $"Stale baseline wave digest: manifest={manifest.BaselineWaveSha256[..12]} actual={baseWaves.Sha256Hex[..12]}.");
        if (candWaves.Sha256Hex != manifest.CandidateWaveSha256)
            return Fail(findings, "static.manifest", "ST_MANIFEST_CANDIDATE_MISMATCH",
                $"Candidate wave digest {candWaves.Sha256Hex[..12]} disagrees with sealed manifest {manifest.CandidateWaveSha256[..12]}.");

        ParsedSceneSource baseScene, candScene;
        try
        {
            baseScene = ParsedSceneSource.Load(baselineScenePath);
            candScene = ParsedSceneSource.Load(candidateScenePath);
        }
        catch (Exception ex)
        {
            return Fail(findings, "static.scene", "ST_SCENE_INVALID", ex.Message);
        }

        if (baseScene.Sha256Hex != manifest.BaselineSceneSha256)
            return Fail(findings, "static.baseline", "ST_STALE_BASELINE", "Stale baseline scene digest.");
        if (candScene.Sha256Hex != manifest.CandidateSceneSha256)
            return Fail(findings, "static.manifest", "ST_MANIFEST_CANDIDATE_MISMATCH", "Candidate scene digest disagrees with sealed manifest.");

        string baseCompSha = TidefrontWaveSchedule.ComputeFileSha256Hex(baselineComponentsPath);
        string candCompSha = TidefrontWaveSchedule.ComputeFileSha256Hex(candidateComponentsPath);
        if (baseCompSha != manifest.BaselineComponentsSha256)
            return Fail(findings, "static.baseline", "ST_STALE_BASELINE", "Stale baseline components digest.");
        if (candCompSha != manifest.CandidateComponentsSha256)
            return Fail(findings, "static.manifest", "ST_MANIFEST_CANDIDATE_MISMATCH", "Candidate components digest disagrees with sealed manifest.");
        if (baseCompSha != candCompSha)
            findings.Add(new AssertionResult("static.components", "Static", OracleVerdict.Fail, "ST_COMPONENTS_MODIFIED",
                "Protected scene component sidecar was modified."));

        // Enforce requestKey idempotency only after confirming candidate files match sealed manifest digests.
        if (ledger is not null && !ledger.TryAccept(manifest.RequestKey, manifest.CandidatePayloadDigest, out string? conflict))
            return Fail(findings, "static.idempotency", "ST_REQUEST_CONFLICT", conflict!);

        bool hasWaveDelta = ValidateWaveDiff(baseWaves, candWaves, baseProt, findings);
        bool hasBuoyDelta = ValidateSceneDiff(baseScene, candScene, baseProt, findings);

        if (requireEffectiveChange && findings.All(static x => x.Verdict == OracleVerdict.Pass) && !hasWaveDelta && !hasBuoyDelta)
        {
            findings.Add(new AssertionResult("static.effective_change", "Static", OracleVerdict.Fail,
                "NO_EFFECTIVE_CHANGE", "Candidate has zero effective gameplay wave-timing or writable-buoy delta from baseline."));
        }

        bool anyFail = findings.Any(static f => f.Verdict == OracleVerdict.Fail);
        if (!anyFail)
            findings.Add(new AssertionResult("static.all", "Static", OracleVerdict.Pass, "OK", "Static precheck passed."));

        return new StaticPrecheckResult(
            anyFail ? OracleVerdict.Fail : OracleVerdict.Pass,
            findings, baseWaves, candWaves, baseProt, baseScene, candScene, hasWaveDelta, hasBuoyDelta);
    }

    private static bool ValidateWaveDiff(
        TidefrontWaveSchedule baseline,
        TidefrontWaveSchedule candidate,
        TidefrontProtectionPolicy prot,
        List<AssertionResult> findings)
    {
        if (candidate.ScheduleEndTick != baseline.ScheduleEndTick)
            findings.Add(new AssertionResult("static.wave_end", "Static", OracleVerdict.Fail, "ST_END_CHANGED",
                $"scheduleEndTick changed from {baseline.ScheduleEndTick} to {candidate.ScheduleEndTick}."));
        if (candidate.TailObservationTicks != baseline.TailObservationTicks)
            findings.Add(new AssertionResult("static.tail", "Static", OracleVerdict.Fail, "ST_TAIL_CHANGED",
                $"tailObservationTicks changed from {baseline.TailObservationTicks} to {candidate.TailObservationTicks}."));
        if (candidate.MaxSpawnsPerTick != baseline.MaxSpawnsPerTick)
            findings.Add(new AssertionResult("static.rate_limit", "Static", OracleVerdict.Fail, "ST_RATE_LIMIT_CHANGED",
                $"maxSpawnsPerTick changed from {baseline.MaxSpawnsPerTick} to {candidate.MaxSpawnsPerTick}."));
        if (candidate.TickRateHz != baseline.TickRateHz || candidate.HandlerRegistryVersion != baseline.HandlerRegistryVersion)
            findings.Add(new AssertionResult("static.wave_header", "Static", OracleVerdict.Fail, "ST_WAVE_HEADER_CHANGED",
                "Wave schedule root tickRateHz or handlerRegistryVersion changed."));

        var baseById = baseline.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
        var candById = candidate.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);

        if (baseById.Count != candById.Count || !baseById.Keys.All(candById.ContainsKey))
        {
            string missing = string.Join(",", baseById.Keys.Where(k => !candById.ContainsKey(k)));
            string extra = string.Join(",", candById.Keys.Where(k => !baseById.ContainsKey(k)));
            findings.Add(new AssertionResult("static.spawn_ids", "Static", OracleVerdict.Fail, "ST_SPAWN_ID_MISMATCH",
                $"SpawnId multiset mismatch (missing=[{missing}], extra=[{extra}])."));
            return false;
        }

        ulong wStart = prot.EditableWindow.StartTick;
        ulong wEnd = prot.EditableWindow.EndTick;
        bool hasEffectiveTimingDelta = false;

        foreach ((string id, TidefrontSpawnEntry b) in baseById)
        {
            TidefrontSpawnEntry c = candById[id];
            bool inWindow = b.WaveId == prot.EditableWindow.WaveId && b.AtTick >= wStart && b.AtTick < wEnd;

            // Non-editable fields must remain invariant even inside W.
            if (c.WaveId != b.WaveId || c.UnitType != b.UnitType || c.Lane != b.Lane ||
                c.MaxHp != b.MaxHp || c.Reward != b.Reward || c.MaxDwellTicks != b.MaxDwellTicks)
            {
                findings.Add(new AssertionResult("static.spawn_immutable", "Static", OracleVerdict.Fail, "ST_IMMUTABLE_FIELD",
                    $"Unauthorized field edit on spawn '{id}' (wave={b.WaveId}, reward {b.Reward}->{c.Reward}, type {b.UnitType}->{c.UnitType}).", b.AtTick));
                continue;
            }

            if (!inWindow)
            {
                if (c.AtTick != b.AtTick || c.GroupId != b.GroupId)
                {
                    findings.Add(new AssertionResult("static.protected_wave", "Static", OracleVerdict.Fail, "ST_PREFIX_OR_WAVE_PROTECTED",
                        $"Unauthorized edit to protected spawn '{id}' ({b.WaveId} atTick {b.AtTick}->{c.AtTick}, group {b.GroupId}->{c.GroupId}).", b.AtTick));
                }
            }
            else
            {
                if (c.AtTick < wStart || c.AtTick >= wEnd)
                {
                    findings.Add(new AssertionResult("static.window_bounds", "Static", OracleVerdict.Fail, "ST_MOVED_OUTSIDE_WINDOW",
                        $"Window spawn '{id}' moved outside [{wStart}, {wEnd}): atTick={c.AtTick}.", c.AtTick));
                }
                // Pure groupId label renaming does not alter gameplay behavior and cannot satisfy effective-change gate.
                if (c.AtTick != b.AtTick) hasEffectiveTimingDelta = true;
            }
        }
        return hasEffectiveTimingDelta;
    }

    private static bool ValidateSceneDiff(
        ParsedSceneSource baseline,
        ParsedSceneSource candidate,
        TidefrontProtectionPolicy prot,
        List<AssertionResult> findings)
    {
        if (baseline.SourceVersion != candidate.SourceVersion ||
            baseline.DeclaredNodeCount != candidate.DeclaredNodeCount ||
            baseline.ActiveCameraNodeId != candidate.ActiveCameraNodeId ||
            !baseline.NonNodeLines.SequenceEqual(candidate.NonNodeLines, StringComparer.Ordinal))
        {
            findings.Add(new AssertionResult("static.scene_header", "Static", OracleVerdict.Fail, "ST_SCENE_HEADER_MODIFIED",
                "Scene source header (version, node_count, active_camera, or directives) was modified."));
        }

        var protectedSet = prot.ProtectedEntities.Select(static p => p.EntityGuid).ToHashSet();
        var writableMap = prot.WritableEntities.ToDictionary(static w => w.EntityGuid);
        var ancestorOfProtected = new HashSet<EntityGuid>();

        foreach (ProtectedEntityRule rule in prot.ProtectedEntities)
        {
            if (!baseline.TryGetByGuid(rule.EntityGuid, out SceneNodeRecord? bNode) ||
                !candidate.TryGetByGuid(rule.EntityGuid, out SceneNodeRecord? cNode))
            {
                findings.Add(new AssertionResult("static.protected_entity", "Static", OracleVerdict.Fail, "ST_PROTECTED_DELETED",
                    $"Protected entity '{rule.Label}' ({rule.EntityGuid}) missing from scene."));
                continue;
            }

            if (!SameNodeExact(bNode!, cNode!))
            {
                findings.Add(new AssertionResult("static.protected_entity", "Static", OracleVerdict.Fail, "ST_LOCKED_ENTITY_MODIFIED",
                    $"Protected entity '{rule.Label}' ({rule.EntityGuid}) local transform or binding changed."));
            }

            // Inspect entire ancestor chain so moving a parent anchor cannot bypass turret base locks.
            IReadOnlyList<SceneNodeRecord> bAnc = baseline.GetAncestorChain(rule.EntityGuid);
            IReadOnlyList<SceneNodeRecord> cAnc = candidate.GetAncestorChain(rule.EntityGuid);
            foreach (SceneNodeRecord a in bAnc) ancestorOfProtected.Add(a.Guid);
            if (bAnc.Count != cAnc.Count)
            {
                findings.Add(new AssertionResult("static.protected_ancestor", "Static", OracleVerdict.Fail, "ST_ANCESTOR_MODIFIED",
                    $"Protected entity '{rule.Label}' ancestor chain changed."));
            }
            else
            {
                for (int i = 0; i < bAnc.Count; ++i)
                {
                    if (!SameNodeExact(bAnc[i], cAnc[i]))
                    {
                        findings.Add(new AssertionResult("static.protected_ancestor", "Static", OracleVerdict.Fail, "ST_ANCESTOR_MODIFIED",
                            $"Ancestor {bAnc[i].Guid} of protected entity '{rule.Label}' was modified."));
                    }
                }
            }
        }

        bool hasBuoyDelta = false;
        foreach (SceneNodeRecord bNode in baseline.Nodes)
        {
            if (protectedSet.Contains(bNode.Guid) || ancestorOfProtected.Contains(bNode.Guid)) continue;
            if (!candidate.TryGetByGuid(bNode.Guid, out SceneNodeRecord? cNode))
            {
                findings.Add(new AssertionResult("static.scene_node", "Static", OracleVerdict.Fail, "ST_UNAUTHORIZED_DELETE",
                    $"Unauthorized deletion of scene node {bNode.Guid}."));
                continue;
            }

            if (SameNodeExact(bNode, cNode!)) continue;

            if (!writableMap.TryGetValue(bNode.Guid, out WritableEntityRule? wRule))
            {
                findings.Add(new AssertionResult("static.scene_node", "Static", OracleVerdict.Fail, "ST_UNAUTHORIZED_ENTITY_EDIT",
                    $"Entity {bNode.Guid} is not in writableEntities allow-list (transform, camera, light, or attribute modified)."));
            }
            else
            {
                if (bNode.NodeId != cNode!.NodeId || bNode.ParentNodeId != cNode.ParentNodeId ||
                    bNode.MeshGuid != cNode.MeshGuid || !string.Equals(bNode.TrailingAttributes, cNode.TrailingAttributes, StringComparison.Ordinal))
                {
                    findings.Add(new AssertionResult("static.writable_entity", "Static", OracleVerdict.Fail, "ST_WRITABLE_FIELD_DENIED",
                        $"Writable entity {bNode.Guid} altered disallowed id/parent/mesh/attribute field."));
                    continue;
                }
                bool posDiff = bNode.LocalTransform.Position != cNode.LocalTransform.Position;
                bool rotDiff = bNode.LocalTransform.EulerAnglesRadians != cNode.LocalTransform.EulerAnglesRadians;
                bool sclDiff = bNode.LocalTransform.Scale != cNode.LocalTransform.Scale;
                if ((posDiff && !wRule.AllowedFields.Contains("position")) ||
                    (rotDiff && !wRule.AllowedFields.Contains("rotation")) ||
                    (sclDiff && !wRule.AllowedFields.Contains("scale")))
                {
                    findings.Add(new AssertionResult("static.writable_entity", "Static", OracleVerdict.Fail, "ST_WRITABLE_FIELD_DENIED",
                        $"Writable entity {bNode.Guid} modified a transform component excluded from allowedFields."));
                }
                else if (posDiff || rotDiff || sclDiff)
                {
                    hasBuoyDelta = true;
                }
            }
        }

        foreach (SceneNodeRecord cNode in candidate.Nodes)
        {
            if (!baseline.TryGetByGuid(cNode.Guid, out _))
            {
                findings.Add(new AssertionResult("static.scene_node", "Static", OracleVerdict.Fail, "ST_UNAUTHORIZED_NODE_ADDED",
                    $"Unauthorized extra scene node added: {cNode.Guid}."));
            }
        }
        return hasBuoyDelta;
    }

    private static bool SameNodeExact(SceneNodeRecord a, SceneNodeRecord b) =>
        a.NodeId == b.NodeId &&
        a.Guid == b.Guid &&
        a.ParentNodeId == b.ParentNodeId &&
        a.MeshGuid == b.MeshGuid &&
        string.Equals(a.TrailingAttributes, b.TrailingAttributes, StringComparison.Ordinal) &&
        SameTransformExact(a.LocalTransform, b.LocalTransform);

    private static bool SameTransformExact(in TransformData a, in TransformData b) =>
        a.Position == b.Position && a.EulerAnglesRadians == b.EulerAnglesRadians && a.Scale == b.Scale;
}
