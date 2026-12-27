using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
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

// Fail-fast static validator checking schema, protection policy, authorized wave/scene diff, and no-op clones.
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

        if (ledger is not null && !ledger.TryAccept(manifest.RequestKey, manifest.CandidatePayloadDigest, out string? conflict))
            return Fail(findings, "static.idempotency", "ST_REQUEST_CONFLICT", conflict!);

        // Verify baseline digest freshness and protection policy continuity before parsing candidate.
        if (!File.Exists(baselineProtectionPath) || !File.Exists(candidateProtectionPath))
            return Fail(findings, "static.protection", "ST_PROTECTION_MISSING", "Protection policy file missing.");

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

        if (candProt.PolicyVersion != manifest.ExpectedPolicyVersion || candProt.Sha256Hex != baseProt.Sha256Hex)
            return Fail(findings, "static.protection", "ST_PROTECTION_TAMPERED",
                $"Protection policy mismatch (version={candProt.PolicyVersion} expected={manifest.ExpectedPolicyVersion}, shaMatch={candProt.Sha256Hex == baseProt.Sha256Hex}).");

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

        if (!File.Exists(baselineScenePath) || !File.Exists(candidateScenePath))
            return Fail(findings, "static.scene", "ST_SCENE_MISSING", "Scene source file missing.");

        ParsedSceneSource baseScene = ParsedSceneSource.Load(baselineScenePath);
        ParsedSceneSource candScene = ParsedSceneSource.Load(candidateScenePath);
        if (baseScene.Sha256Hex != manifest.BaselineSceneSha256)
            return Fail(findings, "static.baseline", "ST_STALE_BASELINE", "Stale baseline scene digest.");

        bool hasWaveDelta = ValidateWaveDiff(baseWaves, candWaves, baseProt, findings);
        bool hasBuoyDelta = ValidateSceneDiff(baseScene, candScene, baselineComponentsPath, candidateComponentsPath, baseProt, findings);

        if (requireEffectiveChange && findings.All(static x => x.Verdict == OracleVerdict.Pass) && !hasWaveDelta && !hasBuoyDelta)
        {
            findings.Add(new AssertionResult("static.effective_change", "Static", OracleVerdict.Fail,
                "NO_EFFECTIVE_CHANGE", "Candidate has zero effective wave or writable-buoy delta from baseline."));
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
        bool hasEffectiveDelta = false;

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
                if (c.AtTick != b.AtTick || c.GroupId != b.GroupId) hasEffectiveDelta = true;
            }
        }
        return hasEffectiveDelta;
    }

    private static bool ValidateSceneDiff(
        ParsedSceneSource baseline,
        ParsedSceneSource candidate,
        string baseCompPath,
        string candCompPath,
        TidefrontProtectionPolicy prot,
        List<AssertionResult> findings)
    {
        if (File.Exists(baseCompPath) && File.Exists(candCompPath))
        {
            if (TidefrontWaveSchedule.ComputeFileSha256Hex(baseCompPath) != TidefrontWaveSchedule.ComputeFileSha256Hex(candCompPath))
                findings.Add(new AssertionResult("static.components", "Static", OracleVerdict.Fail, "ST_COMPONENTS_MODIFIED",
                    "Protected scene component sidecar was modified."));
        }

        var protectedSet = prot.ProtectedEntities.Select(static p => p.EntityGuid).ToHashSet();
        var writableSet = prot.WritableEntities.Select(static w => w.EntityGuid).ToHashSet();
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

            if (!SameTransformExact(bNode!.LocalTransform, cNode!.LocalTransform) || bNode.ParentNodeId != cNode.ParentNodeId || bNode.MeshGuid != cNode.MeshGuid)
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
                    if (bAnc[i].Guid != cAnc[i].Guid || !SameTransformExact(bAnc[i].LocalTransform, cAnc[i].LocalTransform))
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

            bool changed = !SameTransformExact(bNode.LocalTransform, cNode!.LocalTransform) ||
                           bNode.ParentNodeId != cNode.ParentNodeId || bNode.MeshGuid != cNode.MeshGuid;
            if (!changed) continue;

            if (!writableSet.Contains(bNode.Guid))
            {
                findings.Add(new AssertionResult("static.scene_node", "Static", OracleVerdict.Fail, "ST_UNAUTHORIZED_ENTITY_EDIT",
                    $"Entity {bNode.Guid} is not in writableEntities allow-list."));
            }
            else
            {
                if (bNode.ParentNodeId != cNode.ParentNodeId || bNode.MeshGuid != cNode.MeshGuid)
                    findings.Add(new AssertionResult("static.writable_entity", "Static", OracleVerdict.Fail, "ST_WRITABLE_FIELD_DENIED",
                        $"Writable entity {bNode.Guid} altered disallowed parent/mesh field."));
                else
                    hasBuoyDelta = true;
            }
        }

        // Reject unauthorized extra nodes added to the candidate scene.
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

    private static bool SameTransformExact(in TransformData a, in TransformData b) =>
        a.Position == b.Position && a.EulerAnglesRadians == b.EulerAnglesRadians && a.Scale == b.Scale;
}
