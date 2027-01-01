using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Atlantis.Experiment.Authoring;

namespace Atlantis.PrototypeBridge;

// Deterministic multi-policy equivalence gate comparing native Atlantis traces against Three.js golden traces (Spec 0367 R3 / ADR 0399 D3).
public static class ParityGateVerifier
{
    public const double DefaultEpsilon = 1e-4;

    public static WorkspaceResult<ParityVerificationReport> VerifyDirectories(
        string goldenDir,
        string candidateDir,
        double epsilon = DefaultEpsilon)
    {
        if (!double.IsFinite(epsilon) || epsilon < 0.0)
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_INVALID_EPSILON", $"Epsilon must be finite and >= 0, got {epsilon}.");

        string gDir = Path.GetFullPath(goldenDir);
        string cDir = Path.GetFullPath(candidateDir);
        if (!Directory.Exists(gDir))
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_GOLDEN_DIR_MISSING", $"Golden trace directory not found: '{gDir}'.");
        if (!Directory.Exists(cDir))
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_CANDIDATE_DIR_MISSING", $"Candidate trace directory not found: '{cDir}'.");

        var goldenFiles = Directory.GetFiles(gDir, "*.trace.json")
            .ToDictionary(static f => StripTraceSuffix(Path.GetFileName(f)), StringComparer.Ordinal);
        var candidateFiles = Directory.GetFiles(cDir, "*.trace.json")
            .ToDictionary(static f => StripTraceSuffix(Path.GetFileName(f)), StringComparer.Ordinal);

        if (goldenFiles.Count == 0)
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_GOLDEN_EMPTY", $"No '*.trace.json' files found in '{gDir}'.");

        var allPolicies = goldenFiles.Keys.Union(candidateFiles.Keys, StringComparer.Ordinal).OrderBy(static p => p, StringComparer.Ordinal).ToList();
        var results = new List<ParityPolicyResult>(allPolicies.Count);
        ParityFirstDivergence? firstOverall = null;
        int passedPolicies = 0;
        int divergentTicks = 0;

        foreach (string policy in allPolicies)
        {
            if (!goldenFiles.TryGetValue(policy, out string? gPath))
            {
                var div = new ParityFirstDivergence(policy, 0, "policy", "<absent>", policy);
                firstOverall ??= div;
                divergentTicks++;
                results.Add(new ParityPolicyResult(policy, "FAIL", 0, "", "", div));
                continue;
            }
            if (!candidateFiles.TryGetValue(policy, out string? cPath))
            {
                var div = new ParityFirstDivergence(policy, 0, "policy", policy, "<missing>");
                firstOverall ??= div;
                divergentTicks++;
                results.Add(new ParityPolicyResult(policy, "FAIL", 0, "", "", div));
                continue;
            }

            var gRes = PrototypeContractCodec.LoadTrace(gPath);
            if (!gRes.Ok) return WorkspaceResult<ParityVerificationReport>.Fail(gRes.Code, $"Golden '{policy}': {gRes.Message}", gRes.FieldPath);
            var cRes = PrototypeContractCodec.LoadTrace(cPath);
            if (!cRes.Ok) return WorkspaceResult<ParityVerificationReport>.Fail(cRes.Code, $"Candidate '{policy}': {cRes.Message}", cRes.FieldPath);

            var (polRes, polDivTicks) = ComparePolicy(policy, gRes.Data!, cRes.Data!, epsilon);
            results.Add(polRes);
            if (polRes.Verdict == "PASS") passedPolicies++;
            else
            {
                divergentTicks += Math.Max(1, polDivTicks);
                firstOverall ??= polRes.FirstDivergence;
            }
        }

        bool allPass = passedPolicies == allPolicies.Count && firstOverall is null;
        var report = new ParityVerificationReport(
            ParityVerificationReport.SchemaId,
            allPass ? "PASS" : "FAIL",
            epsilon,
            allPolicies.Count,
            passedPolicies,
            allPass ? 0 : divergentTicks,
            firstOverall,
            results);

        if (allPass)
            return WorkspaceResult<ParityVerificationReport>.Success(report, $"Parity PASS across {allPolicies.Count}/{allPolicies.Count} policies (0 divergent ticks).");

        return new WorkspaceResult<ParityVerificationReport>(
            false,
            "PB_PARITY_DIVERGENCE",
            $"Parity FAIL at policy='{firstOverall!.Policy}' tick={firstOverall.Tick} field='{firstOverall.Field}' (expected={firstOverall.Expected}, actual={firstOverall.Actual}).",
            report,
            firstOverall.Field,
            firstOverall.Tick,
            firstOverall.EntityGuid);
    }

    public static WorkspaceResult<ParityVerificationReport> VerifyAgainstPrototype(
        string prototypeDir,
        string candidateDir,
        double epsilon = DefaultEpsilon)
    {
        var mRes = PrototypeContractCodec.LoadManifest(Path.Combine(Path.GetFullPath(prototypeDir), "prototype.manifest.json"));
        if (!mRes.Ok) return WorkspaceResult<ParityVerificationReport>.Fail(mRes.Code, mRes.Message, mRes.FieldPath);
        string goldenDir;
        try
        {
            goldenDir = PrototypeContractCodec.ResolveSafeChildPath(prototypeDir, mRes.Data!.GoldenTraceDir, "goldenTraceDir");
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<ParityVerificationReport>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }
        return VerifyDirectories(goldenDir, candidateDir, epsilon);
    }

    private static (ParityPolicyResult Result, int DivergentTicks) ComparePolicy(
        string policy,
        ParityTraceDocument golden,
        ParityTraceDocument cand,
        double epsilon)
    {
        if (!string.Equals(golden.PrototypeName, cand.PrototypeName, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "prototypeName", golden.PrototypeName, cand.PrototypeName));
        if (golden.TickRateHz != cand.TickRateHz)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "tickRateHz", golden.TickRateHz.ToString(CultureInfo.InvariantCulture), cand.TickRateHz.ToString(CultureInfo.InvariantCulture)));
        if (golden.TotalTicks != cand.TotalTicks)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "totalTicks", golden.TotalTicks.ToString(CultureInfo.InvariantCulture), cand.TotalTicks.ToString(CultureInfo.InvariantCulture)));
        if (golden.Seed != cand.Seed)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "seed", golden.Seed.ToString(CultureInfo.InvariantCulture), cand.Seed.ToString(CultureInfo.InvariantCulture)));
        if (!string.Equals(golden.ScheduleSha256, cand.ScheduleSha256, StringComparison.OrdinalIgnoreCase))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "scheduleSha256", golden.ScheduleSha256, cand.ScheduleSha256));
        if (!string.Equals(golden.ProtectionSha256, cand.ProtectionSha256, StringComparison.OrdinalIgnoreCase))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "protectionSha256", golden.ProtectionSha256, cand.ProtectionSha256));
        if (golden.Checkpoints.Count != cand.Checkpoints.Count)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "checkpoints.count", golden.Checkpoints.Count.ToString(CultureInfo.InvariantCulture), cand.Checkpoints.Count.ToString(CultureInfo.InvariantCulture)));

        ParityFirstDivergence? firstDiv = null;
        int divTicks = 0;

        for (int i = 0; i < golden.Checkpoints.Count; ++i)
        {
            ParityCheckpoint gc = golden.Checkpoints[i];
            ParityCheckpoint cc = cand.Checkpoints[i];
            ParityFirstDivergence? cpDiv = CompareCheckpoint(policy, gc, cc, epsilon);
            if (cpDiv is not null)
            {
                divTicks++;
                firstDiv ??= cpDiv;
            }
        }

        if (firstDiv is null && !string.Equals(golden.FinalDigest, cand.FinalDigest, StringComparison.OrdinalIgnoreCase))
        {
            firstDiv = new ParityFirstDivergence(policy, golden.TotalTicks, "finalDigest", golden.FinalDigest, cand.FinalDigest);
            divTicks = 1;
        }

        if (firstDiv is not null)
            return (new ParityPolicyResult(policy, "FAIL", golden.Checkpoints.Count, golden.FinalDigest, cand.FinalDigest, firstDiv), divTicks);

        return (new ParityPolicyResult(policy, "PASS", golden.Checkpoints.Count, golden.FinalDigest, cand.FinalDigest), 0);
    }

    private static ParityFirstDivergence? CompareCheckpoint(string policy, ParityCheckpoint gc, ParityCheckpoint cc, double epsilon)
    {
        if (gc.Tick != cc.Tick)
            return new ParityFirstDivergence(policy, gc.Tick, "tick", gc.Tick.ToString(CultureInfo.InvariantCulture), cc.Tick.ToString(CultureInfo.InvariantCulture));

        var counterKeys = gc.Counters.Keys.Union(cc.Counters.Keys, StringComparer.Ordinal).OrderBy(static k => k, StringComparer.Ordinal);
        foreach (string k in counterKeys)
        {
            bool hasG = gc.Counters.TryGetValue(k, out long gv);
            bool hasC = cc.Counters.TryGetValue(k, out long cv);
            if (!hasG || !hasC || gv != cv)
                return new ParityFirstDivergence(policy, gc.Tick, $"counters.{k}", hasG ? gv.ToString(CultureInfo.InvariantCulture) : "<missing>", hasC ? cv.ToString(CultureInfo.InvariantCulture) : "<missing>");
        }

        var gEnts = gc.Entities.ToDictionary(static e => e.EntityGuid, StringComparer.Ordinal);
        var cEnts = cc.Entities.ToDictionary(static e => e.EntityGuid, StringComparer.Ordinal);
        foreach (string guid in gEnts.Keys.Union(cEnts.Keys, StringComparer.Ordinal).OrderBy(static x => x, StringComparer.Ordinal))
        {
            bool hasG = gEnts.TryGetValue(guid, out ParityEntitySnapshot? ge);
            bool hasC = cEnts.TryGetValue(guid, out ParityEntitySnapshot? ce);
            if (!hasG || !hasC)
                return new ParityFirstDivergence(policy, gc.Tick, "entities", hasG ? guid : "<missing>", hasC ? guid : "<missing>", guid);
            if (ge!.Active != ce!.Active)
                return new ParityFirstDivergence(policy, gc.Tick, "entity.active", ge.Active.ToString(), ce.Active.ToString(), guid);
            for (int axis = 0; axis < 3; ++axis)
            {
                if (Math.Abs(ge.Position[axis] - ce.Position[axis]) > epsilon)
                {
                    char ax = axis == 0 ? 'x' : (axis == 1 ? 'y' : 'z');
                    return new ParityFirstDivergence(
                        policy, gc.Tick, $"entity.position.{ax}",
                        ge.Position[axis].ToString("G9", CultureInfo.InvariantCulture),
                        ce.Position[axis].ToString("G9", CultureInfo.InvariantCulture),
                        guid);
                }
            }
        }

        if (!string.Equals(gc.StateDigest, cc.StateDigest, StringComparison.OrdinalIgnoreCase))
            return new ParityFirstDivergence(policy, gc.Tick, "stateDigest", gc.StateDigest, cc.StateDigest);

        return null;
    }

    private static (ParityPolicyResult, int) FailPolicy(string policy, ParityTraceDocument g, ParityTraceDocument c, ParityFirstDivergence div) =>
        (new ParityPolicyResult(policy, "FAIL", g.Checkpoints.Count, g.FinalDigest, c.FinalDigest, div), 1);

    private static string StripTraceSuffix(string fileName) =>
        fileName.EndsWith(".trace.json", StringComparison.OrdinalIgnoreCase) ? fileName[..^".trace.json".Length] : fileName;
}
