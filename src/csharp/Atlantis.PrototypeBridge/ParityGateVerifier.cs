using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;

namespace Atlantis.PrototypeBridge;

internal sealed record LivePrototypeExpectations(
    PrototypeManifest Manifest,
    string ScheduleSha256,
    string ProtectionSha256,
    string GltfSha256,
    string? BehaviorIrSha256,
    IReadOnlyDictionary<string, string>? PolicyInputStreamSha256 = null);

// Deterministic multi-policy equivalence gate enforcing manifest policy sets, live provenance & rolling digests (Spec 0367 / Spec 0372).
public static class ParityGateVerifier
{
    public const double DefaultEpsilon = 1e-4;

    public static WorkspaceResult<ParityVerificationReport> VerifyDirectories(
        string goldenDir,
        string candidateDir,
        double epsilon = DefaultEpsilon,
        ParityVerifyOptions? options = null) =>
        VerifyCore(goldenDir, candidateDir, options ?? new ParityVerifyOptions(epsilon), expectations: null);

    public static WorkspaceResult<ParityVerificationReport> VerifyAgainstPrototype(
        string prototypeDir,
        string candidateDir,
        double epsilon = DefaultEpsilon,
        ParityVerifyOptions? options = null)
    {
        ParityVerifyOptions verifyOpts = options ?? new ParityVerifyOptions(epsilon);
        string protoFull = Path.GetFullPath(prototypeDir);
        var mRes = PrototypeContractCodec.LoadManifest(Path.Combine(protoFull, "prototype.manifest.json"));
        if (!mRes.Ok) return WorkspaceResult<ParityVerificationReport>.Fail(mRes.Code, mRes.Message, mRes.FieldPath);
        PrototypeManifest m = mRes.Data!;

        string goldenDir, schedPath, protPath, gltfPath;
        string? irPath = null;
        try
        {
            goldenDir = PrototypeContractCodec.ResolveSafeChildPath(protoFull, m.GoldenTraceDir, "goldenTraceDir");
            schedPath = PrototypeContractCodec.ResolveSafeChildPath(protoFull, m.Rules.SchedulePath, "rules.schedulePath");
            protPath = PrototypeContractCodec.ResolveSafeChildPath(protoFull, m.Rules.ProtectionPath, "rules.protectionPath");
            gltfPath = PrototypeContractCodec.ResolveSafeChildPath(protoFull, m.Scene.GltfPath, "scene.gltfPath");
            if (m.BehaviorIrPath is not null)
                irPath = PrototypeContractCodec.ResolveSafeChildPath(protoFull, m.BehaviorIrPath, "behaviorIr");
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<ParityVerificationReport>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }

        if (!File.Exists(schedPath)) return WorkspaceResult<ParityVerificationReport>.Fail("PB_SCHEDULE_NOT_FOUND", $"Schedule not found: '{m.Rules.SchedulePath}'.", "rules.schedulePath");
        if (!File.Exists(protPath)) return WorkspaceResult<ParityVerificationReport>.Fail("PB_PROTECTION_NOT_FOUND", $"Protection not found: '{m.Rules.ProtectionPath}'.", "rules.protectionPath");
        if (!File.Exists(gltfPath)) return WorkspaceResult<ParityVerificationReport>.Fail("PB_GLTF_NOT_FOUND", $"glTF not found: '{m.Scene.GltfPath}'.", "scene.gltfPath");
        if (irPath is not null && !File.Exists(irPath))
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_BEHAVIOR_IR_NOT_FOUND", $"Behavior IR not found: '{m.BehaviorIrPath}'.", "behaviorIr");

        Dictionary<string, string>? policyInputStreamSha = null;
        if (irPath is not null && m.InputStreams is { Count: > 0 })
        {
            BehaviorIrDocument irDoc;
            try
            {
                irDoc = BehaviorIrCodec.Load(irPath);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or FormatException)
            {
                return WorkspaceResult<ParityVerificationReport>.Fail("PB_INVALID_BEHAVIOR_IR", ex.Message, "behaviorIr");
            }
            policyInputStreamSha = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in irDoc.Policies)
            {
                if (!string.Equals(kv.Value.Mode, "inputStream", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(kv.Value.InputStream))
                    continue;
                if (!m.InputStreams.TryGetValue(kv.Value.InputStream!, out string? relStream))
                    return WorkspaceResult<ParityVerificationReport>.Fail("PB_INPUT_STREAM_NOT_FOUND", $"Policy '{kv.Key}' references undeclared inputStream '{kv.Value.InputStream}'.", "inputStreams");
                string streamFull;
                try { streamFull = PrototypeContractCodec.ResolveSafeChildPath(protoFull, relStream, $"inputStreams.{kv.Value.InputStream}"); }
                catch (ContractException ex) { return WorkspaceResult<ParityVerificationReport>.Fail(ex.Code, ex.Message, ex.FieldPath); }
                if (!File.Exists(streamFull))
                    return WorkspaceResult<ParityVerificationReport>.Fail("PB_INPUT_STREAM_NOT_FOUND", $"Input stream '{kv.Value.InputStream}' not found: '{relStream}'.", $"inputStreams.{kv.Value.InputStream}");
                policyInputStreamSha[kv.Key] = PrototypeContractCodec.Sha256FileUtf8LfNoBom(streamFull);
            }
        }

        var expectations = new LivePrototypeExpectations(
            m,
            PrototypeContractCodec.Sha256FileUtf8LfNoBom(schedPath),
            PrototypeContractCodec.Sha256FileUtf8LfNoBom(protPath),
            PrototypeContractCodec.Sha256FileUtf8LfNoBom(gltfPath),
            irPath is not null ? PrototypeContractCodec.Sha256FileUtf8LfNoBom(irPath) : null,
            policyInputStreamSha);

        return VerifyCore(goldenDir, candidateDir, verifyOpts, expectations);
    }

    private static WorkspaceResult<ParityVerificationReport> VerifyCore(
        string goldenDir,
        string candidateDir,
        ParityVerifyOptions verifyOpts,
        LivePrototypeExpectations? expectations)
    {
        double epsilon = verifyOpts.Epsilon;
        if (!double.IsFinite(epsilon) || epsilon < 0.0)
            return WorkspaceResult<ParityVerificationReport>.Fail("PB_INVALID_EPSILON", $"Epsilon must be finite and >= 0, got {epsilon}.");

        string? expectedImportRecordSha = null;
        if (!string.IsNullOrWhiteSpace(verifyOpts.ImportRecordPath))
        {
            string recFull = Path.GetFullPath(verifyOpts.ImportRecordPath);
            if (!File.Exists(recFull))
                return WorkspaceResult<ParityVerificationReport>.Fail("PB_IMPORT_RECORD_NOT_FOUND", $"Import record not found: '{recFull}'.", "importRecord");
            expectedImportRecordSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(recFull);
        }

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

        // In prototype mode, manifest.Policies is the authoritative denominator (B2); extra undeclared traces also fail closed.
        List<string> requiredPolicies;
        HashSet<string>? manifestPolicySet = null;
        string scope;
        if (expectations is not null)
        {
            scope = "prototype_manifest";
            manifestPolicySet = new HashSet<string>(expectations.Manifest.Policies, StringComparer.Ordinal);
            requiredPolicies = expectations.Manifest.Policies.OrderBy(static p => p, StringComparer.Ordinal).ToList();
        }
        else
        {
            scope = "directory_existing_files";
            if (goldenFiles.Count == 0)
                return WorkspaceResult<ParityVerificationReport>.Fail("PB_GOLDEN_EMPTY", $"No '*.trace.json' files found in '{gDir}'.");
            requiredPolicies = goldenFiles.Keys.Union(candidateFiles.Keys, StringComparer.Ordinal).OrderBy(static p => p, StringComparer.Ordinal).ToList();
        }

        var results = new List<ParityPolicyResult>(requiredPolicies.Count);
        ParityFirstDivergence? firstOverall = null;
        int passedPolicies = 0;
        int divergentTicks = 0;

        // Reject extra undeclared trace files when validating against a prototype manifest.
        if (manifestPolicySet is not null)
        {
            foreach (string extra in goldenFiles.Keys.Union(candidateFiles.Keys, StringComparer.Ordinal).OrderBy(static p => p, StringComparer.Ordinal))
            {
                if (manifestPolicySet.Contains(extra)) continue;
                var div = new ParityFirstDivergence(extra, 0, "policy.undeclared", "<absent>", extra);
                firstOverall ??= div;
                divergentTicks++;
            }
        }

        foreach (string policy in requiredPolicies)
        {
            if (!goldenFiles.TryGetValue(policy, out string? gPath))
            {
                var div = new ParityFirstDivergence(policy, 0, "policy.golden", policy, "<missing>");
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

            var (polRes, polDivTicks) = ComparePolicy(policy, gRes.Data!, cRes.Data!, verifyOpts, expectedImportRecordSha, expectations);
            results.Add(polRes);
            if (polRes.Verdict == "PASS") passedPolicies++;
            else
            {
                divergentTicks += Math.Max(1, polDivTicks);
                firstOverall ??= polRes.FirstDivergence;
            }
        }

        bool allPass = passedPolicies == requiredPolicies.Count && firstOverall is null;
        var report = new ParityVerificationReport(
            ParityVerificationReport.SchemaId,
            allPass ? "PASS" : "FAIL",
            epsilon,
            requiredPolicies.Count,
            passedPolicies,
            allPass ? 0 : divergentTicks,
            firstOverall,
            results,
            scope);

        if (allPass)
            return WorkspaceResult<ParityVerificationReport>.Success(report, $"Parity PASS across {requiredPolicies.Count}/{requiredPolicies.Count} policies (0 divergent ticks, scope={scope}).");

        return new WorkspaceResult<ParityVerificationReport>(
            false,
            "PB_PARITY_DIVERGENCE",
            $"Parity FAIL at policy='{firstOverall!.Policy}' tick={firstOverall.Tick} field='{firstOverall.Field}' (expected={firstOverall.Expected}, actual={firstOverall.Actual}).",
            report,
            firstOverall.Field,
            firstOverall.Tick,
            firstOverall.EntityGuid);
    }

    private static (ParityPolicyResult Result, int DivergentTicks) ComparePolicy(
        string policy,
        ParityTraceDocument golden,
        ParityTraceDocument cand,
        ParityVerifyOptions verifyOpts,
        string? expectedImportRecordSha,
        LivePrototypeExpectations? exp)
    {
        double epsilon = verifyOpts.Epsilon;
        if (!string.Equals(golden.Policy, policy, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.policy", policy, golden.Policy));
        if (!string.Equals(cand.Policy, policy, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "candidate.policy", policy, cand.Policy));

        if (verifyOpts.Strict)
        {
            if (golden.Schema != ParityTraceDocument.SchemaIdV2)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.schema", ParityTraceDocument.SchemaIdV2, golden.Schema));
            if (cand.Schema != ParityTraceDocument.SchemaIdV2)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "candidate.schema", ParityTraceDocument.SchemaIdV2, cand.Schema));
            if (string.IsNullOrWhiteSpace(cand.ExecutionSource))
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "candidate.executionSource", "<non-empty>", "<missing>"));
        }
        if (expectedImportRecordSha is not null &&
            !string.Equals(cand.ImportRecordSha256, expectedImportRecordSha, StringComparison.OrdinalIgnoreCase))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "candidate.importRecordSha256", expectedImportRecordSha, cand.ImportRecordSha256 ?? "<missing>"));
        if (!string.IsNullOrWhiteSpace(verifyOpts.RequireExecutionSource) &&
            !string.Equals(cand.ExecutionSource, verifyOpts.RequireExecutionSource, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "candidate.executionSource", verifyOpts.RequireExecutionSource, cand.ExecutionSource ?? "<missing>"));

        // Live prototype provenance & header validation blocks stale golden or candidate traces (B2 / B3).
        if (exp is not null)
        {
            PrototypeManifest m = exp.Manifest;
            if (!string.Equals(golden.PrototypeName, m.Name, StringComparison.Ordinal))
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.prototypeName", m.Name, golden.PrototypeName));
            if (golden.TickRateHz != m.TickRateHz)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.tickRateHz", m.TickRateHz.ToString(CultureInfo.InvariantCulture), golden.TickRateHz.ToString(CultureInfo.InvariantCulture)));
            if (golden.TotalTicks != m.TotalTicks)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.totalTicks", m.TotalTicks.ToString(CultureInfo.InvariantCulture), golden.TotalTicks.ToString(CultureInfo.InvariantCulture)));
            if (!string.Equals(golden.ScheduleSha256, exp.ScheduleSha256, StringComparison.OrdinalIgnoreCase))
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.scheduleSha256", exp.ScheduleSha256, golden.ScheduleSha256));
            if (!string.Equals(golden.ProtectionSha256, exp.ProtectionSha256, StringComparison.OrdinalIgnoreCase))
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.protectionSha256", exp.ProtectionSha256, golden.ProtectionSha256));
            if (!string.Equals(golden.SceneSha256, exp.GltfSha256, StringComparison.OrdinalIgnoreCase))
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.sceneSha256", exp.GltfSha256, golden.SceneSha256));
            if (exp.BehaviorIrSha256 is not null)
            {
                if (!string.Equals(golden.BehaviorIrSha256, exp.BehaviorIrSha256, StringComparison.OrdinalIgnoreCase))
                    return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.behaviorIrSha256", exp.BehaviorIrSha256, golden.BehaviorIrSha256 ?? "<missing>"));
                if (!string.Equals(cand.BehaviorIrSha256, exp.BehaviorIrSha256, StringComparison.OrdinalIgnoreCase))
                    return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "behaviorIrSha256", exp.BehaviorIrSha256, cand.BehaviorIrSha256 ?? "<missing>"));
            }
            if (exp.PolicyInputStreamSha256 is not null && exp.PolicyInputStreamSha256.TryGetValue(policy, out string? expectedStreamSha))
            {
                if (!string.Equals(golden.InputStreamSha256, expectedStreamSha, StringComparison.OrdinalIgnoreCase))
                    return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "golden.inputStreamSha256", expectedStreamSha, golden.InputStreamSha256 ?? "<missing>"));
                if (!string.Equals(cand.InputStreamSha256, expectedStreamSha, StringComparison.OrdinalIgnoreCase))
                    return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "inputStreamSha256", expectedStreamSha, cand.InputStreamSha256 ?? "<missing>"));
            }
        }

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
        if ((golden.BehaviorIrSha256 is not null || cand.BehaviorIrSha256 is not null)
            && !string.Equals(golden.BehaviorIrSha256, cand.BehaviorIrSha256, StringComparison.OrdinalIgnoreCase))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "behaviorIrSha256", golden.BehaviorIrSha256 ?? "<missing>", cand.BehaviorIrSha256 ?? "<missing>"));
        if ((golden.InputStreamSha256 is not null || cand.InputStreamSha256 is not null)
            && !string.Equals(golden.InputStreamSha256, cand.InputStreamSha256, StringComparison.OrdinalIgnoreCase))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "inputStreamSha256", golden.InputStreamSha256 ?? "<missing>", cand.InputStreamSha256 ?? "<missing>"));
        if (golden.TerminalTick != cand.TerminalTick)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, golden.TerminalTick ?? 0UL, "terminalTick", golden.TerminalTick?.ToString(CultureInfo.InvariantCulture) ?? "<missing>", cand.TerminalTick?.ToString(CultureInfo.InvariantCulture) ?? "<missing>"));
        if (!string.Equals(golden.Outcome, cand.Outcome, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, golden.TerminalTick ?? golden.TotalTicks, "outcome", golden.Outcome ?? "<missing>", cand.Outcome ?? "<missing>"));
        if (!string.Equals(golden.DefeatReason, cand.DefeatReason, StringComparison.Ordinal))
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, golden.TerminalTick ?? golden.TotalTicks, "defeatReason", golden.DefeatReason ?? "<missing>", cand.DefeatReason ?? "<missing>"));
        if (golden.Assertions is not null || cand.Assertions is not null)
        {
            IReadOnlyList<ParityAssertionSnapshot> ga = golden.Assertions ?? Array.Empty<ParityAssertionSnapshot>();
            IReadOnlyList<ParityAssertionSnapshot> ca = cand.Assertions ?? Array.Empty<ParityAssertionSnapshot>();
            if (ga.Count != ca.Count)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, golden.TerminalTick ?? golden.TotalTicks, "assertions.count", ga.Count.ToString(CultureInfo.InvariantCulture), ca.Count.ToString(CultureInfo.InvariantCulture)));
            for (int i = 0; i < ga.Count; ++i)
            {
                ParityAssertionSnapshot gItem = ga[i], cItem = ca[i];
                if (!string.Equals(gItem.Name, cItem.Name, StringComparison.Ordinal) || gItem.Tick != cItem.Tick
                    || gItem.Passed != cItem.Passed || !string.Equals(gItem.Metric, cItem.Metric, StringComparison.Ordinal)
                    || gItem.Actual != cItem.Actual || !string.Equals(gItem.Op, cItem.Op, StringComparison.Ordinal)
                    || gItem.Expected != cItem.Expected)
                {
                    return FailPolicy(policy, golden, cand, new ParityFirstDivergence(
                        policy, gItem.Tick, $"assertions[{i}]",
                        $"{gItem.Name}@{gItem.Tick}:{gItem.Passed}:{gItem.Metric}={gItem.Actual}{gItem.Op}{gItem.Expected}",
                        $"{cItem.Name}@{cItem.Tick}:{cItem.Passed}:{cItem.Metric}={cItem.Actual}{cItem.Op}{cItem.Expected}"));
                }
            }
        }
        if (golden.Checkpoints.Count != cand.Checkpoints.Count)
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "checkpoints.count", golden.Checkpoints.Count.ToString(CultureInfo.InvariantCulture), cand.Checkpoints.Count.ToString(CultureInfo.InvariantCulture)));

        bool requireRolling = exp?.BehaviorIrSha256 is not null || golden.BehaviorIrSha256 is not null || cand.BehaviorIrSha256 is not null;
        ParityFirstDivergence? firstTickDiv = null;
        int independentTickDivs = 0;

        // When both traces supply v2 independent per-tick digests, count exact non-propagating divergent ticks (Spec 0373 R4).
        if (golden.TickDigests is not null && cand.TickDigests is not null)
        {
            if (golden.TickDigests.Count != cand.TickDigests.Count)
                return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "tickDigests.count", golden.TickDigests.Count.ToString(CultureInfo.InvariantCulture), cand.TickDigests.Count.ToString(CultureInfo.InvariantCulture)));
            for (int tIdx = 0; tIdx < golden.TickDigests.Count; ++tIdx)
            {
                if (!string.Equals(golden.TickDigests[tIdx], cand.TickDigests[tIdx], StringComparison.OrdinalIgnoreCase))
                {
                    independentTickDivs++;
                    firstTickDiv ??= new ParityFirstDivergence(policy, (ulong)(tIdx + 1), "tickDigest", golden.TickDigests[tIdx], cand.TickDigests[tIdx]);
                }
            }
        }
        else if (verifyOpts.Strict)
        {
            return FailPolicy(policy, golden, cand, new ParityFirstDivergence(policy, 0, "tickDigests", "<present>", "<missing>"));
        }

        ParityFirstDivergence? firstCpDiv = null;
        int cpDivs = 0;
        for (int i = 0; i < golden.Checkpoints.Count; ++i)
        {
            ParityCheckpoint gc = golden.Checkpoints[i];
            ParityCheckpoint cc = cand.Checkpoints[i];
            ParityFirstDivergence? cpDiv = CompareCheckpoint(policy, gc, cc, epsilon, requireRolling);
            if (cpDiv is not null)
            {
                cpDivs++;
                firstCpDiv ??= cpDiv;
            }
        }

        ParityFirstDivergence? firstDiv = firstTickDiv ?? firstCpDiv;
        int divTicks = independentTickDivs > 0 ? independentTickDivs : cpDivs;

        if (firstDiv is null && !string.Equals(golden.FinalDigest, cand.FinalDigest, StringComparison.OrdinalIgnoreCase))
        {
            firstDiv = new ParityFirstDivergence(policy, golden.TotalTicks, "finalDigest", golden.FinalDigest, cand.FinalDigest);
            divTicks = 1;
        }

        if (firstDiv is not null)
            return (new ParityPolicyResult(policy, "FAIL", golden.Checkpoints.Count, golden.FinalDigest, cand.FinalDigest, firstDiv), divTicks);

        return (new ParityPolicyResult(policy, "PASS", golden.Checkpoints.Count, golden.FinalDigest, cand.FinalDigest), 0);
    }

    private static ParityFirstDivergence? CompareCheckpoint(
        string policy,
        ParityCheckpoint gc,
        ParityCheckpoint cc,
        double epsilon,
        bool requireRolling)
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

        if (requireRolling || gc.RollingDigest is not null || cc.RollingDigest is not null)
        {
            if (gc.RollingDigest is null || cc.RollingDigest is null
                || !string.Equals(gc.RollingDigest, cc.RollingDigest, StringComparison.OrdinalIgnoreCase))
                return new ParityFirstDivergence(policy, gc.Tick, "rollingDigest", gc.RollingDigest ?? "<missing>", cc.RollingDigest ?? "<missing>");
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
