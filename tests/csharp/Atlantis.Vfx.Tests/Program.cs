using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Vfx.Tests;

internal static class Program
{
    private static int _passed;

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: Atlantis.Vfx.Tests <vfx-codec-sim|vfx-session-guards|vfx-selective-undo|vfx-loopback-cli> [--cli-dll <path>]");
            return 2;
        }

        string suite = args[0];
        string? cliDll = null;
        for (int i = 1; i < args.Length; ++i)
        {
            if (args[i] == "--cli-dll" && i + 1 < args.Length) cliDll = args[++i];
        }

        try
        {
            switch (suite)
            {
                case "vfx-codec-sim":
                    TestCodecSimAndTable81();
                    break;
                case "vfx-session-guards":
                    TestSessionConcurrencyAndGuards();
                    break;
                case "vfx-selective-undo":
                    TestForwardRevisionSelectiveUndo();
                    break;
                case "vfx-loopback-cli":
                    TestLoopbackServerAndCli(cliDll);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown suite: {suite}");
                    return 2;
            }
            Console.WriteLine($"Atlantis.Vfx.Tests [{suite}]: {_passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Atlantis.Vfx.Tests [{suite}]: {_passed} checks passed, FAILED: {ex}");
            return 1;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
        _passed++;
    }

    // Covers Table 8.1 exact counts, cumulative particle-ticks, inter-emitter RNG isolation,
    // canonical JSON round-trip, unknown-schema read-only protection, and .avfx binary header parity.
    private static void TestCodecSimAndTable81()
    {
        VfxEffectDocument draftA = VfxEffectDocument.CreateFromTemplate("impact_metal");
        VfxEffectDocument proposalB = draftA.Clone();
        proposalB.FindEmitter("smoke")!.BurstCount = 12;
        proposalB.FindEmitter("smoke")!.LifeTicksMin = 36;
        proposalB.FindEmitter("smoke")!.LifeTicksMax = 36;

        // Exact Table 8.1 rows
        (uint tick, int totalA, int totalB, int smokeA, int smokeB)[] rows =
        [
            (0u, 73, 61, 24, 12),
            (6u, 72, 60, 24, 12),
            (10u, 72, 60, 24, 12),
            (35u, 72, 60, 24, 12),
            (36u, 24, 0, 24, 0),
            (54u, 0, 0, 0, 0),
            (72u, 0, 0, 0, 0),
        ];

        foreach (var row in rows)
        {
            VfxTickSnapshot a = VfxCpuSimulator.EvaluateAtTick(draftA, row.tick);
            VfxTickSnapshot b = VfxCpuSimulator.EvaluateAtTick(proposalB, row.tick);
            Check(a.TotalLive == row.totalA, $"tick {row.tick} A total={a.TotalLive} expected {row.totalA}");
            Check(b.TotalLive == row.totalB, $"tick {row.tick} B total={b.TotalLive} expected {row.totalB}");
            Check(a.LiveByEmitter["smoke"] == row.smokeA, $"tick {row.tick} A smoke");
            Check(b.LiveByEmitter["smoke"] == row.smokeB, $"tick {row.tick} B smoke");
            Check(a.EmitterTrajectoryHashes["flash"] == b.EmitterTrajectoryHashes["flash"], $"tick {row.tick} flash bit-identical");
            Check(a.EmitterTrajectoryHashes["sparks"] == b.EmitterTrajectoryHashes["sparks"], $"tick {row.tick} sparks bit-identical");
        }

        VfxSimulationSummary sumA = VfxCpuSimulator.Simulate(draftA, 72);
        VfxSimulationSummary sumB = VfxCpuSimulator.Simulate(proposalB, 72);
        Check(sumA.CumulativeParticleTicksByEmitter["smoke"] == 1296L && sumB.CumulativeParticleTicksByEmitter["smoke"] == 432L,
            "Exact cumulative smoke particle-ticks 1296 -> 432");
        Check(sumA.TotalCumulativeParticleTicks == 3030L && sumB.TotalCumulativeParticleTicks == 2166L,
            "Exact cumulative total particle-ticks 3030 -> 2166");

        // Canonical JSON round-trip preserves semantic hash identically.
        string json1 = draftA.Serialize(indented: true);
        VfxEffectDocument roundTrip = VfxEffectDocument.Deserialize(json1);
        Check(roundTrip.ComputeSemanticHash() == draftA.ComputeSemanticHash(), "Canonical JSON round-trip preserves semantic hash");
        Check(roundTrip.Serialize(indented: true) == json1, "Canonical JSON serialization is deterministic");

        // Unknown schema opens read-only (Plan Section 6.2).
        string futureJson = json1.Replace("\"atlantis.vfx/1\"", "\"atlantis.vfx/99\"", StringComparison.Ordinal);
        VfxEffectDocument futureDoc = VfxEffectDocument.Deserialize(futureJson);
        Check(futureDoc.IsReadOnly, "Unknown schema document is marked IsReadOnly");

        // .avfx binary compilation produces valid header accepted by HeadlessVfxView.
        VfxCompileResult comp = VfxBinaryCompiler.Compile(draftA, mobileParticleTickBudget: 600u);
        Check(comp.IsOk && comp.AvfxBytes is { Length: > 64 }, "Impact_Metal compiles cleanly to .avfx");
        Check(comp.Diagnostics.Any(d => d.Code == "OverBudget"), "Draft A emits mobile smoke budget warning (1296 > 600)");
        VfxCompileResult compB = VfxBinaryCompiler.Compile(proposalB, mobileParticleTickBudget: 600u);
        Check(compB.IsOk && !compB.Diagnostics.Any(d => d.Code == "OverBudget"), "Proposal B clears mobile smoke budget warning (432 <= 600)");

        var headless = new HeadlessVfxView();
        VfxProgramHandle ph = headless.RegisterProgramAvfx(comp.AvfxBytes!);
        Check(ph.IsValid, "HeadlessVfxView accepts C#-compiled .avfx v5 binary");
        Check(comp.AvfxBytes![4] == 5, "C# VfxBinaryCompiler emits .avfx schema version 5");

        VfxProgramHandle catHandle = headless.RegisterProgramAsset(new AssetGuid(Guid.Parse("a1f20285-0001-4a2b-8c3d-100000000001")));
        Check(catHandle.IsValid, "HeadlessVfxView registers catalog VFX AssetGuid");

        // Spec 0285 F2: Ribbon trail template simulates, serializes, validates, and compiles cleanly.
        VfxEffectDocument ribbonDoc = VfxEffectDocument.CreateFromTemplate("ribbon_trail");
        Check(ribbonDoc.Emitters.Count == 1 && ribbonDoc.Emitters[0].RenderMode == VfxRenderKind.Ribbon,
            "ribbon_trail template uses VfxRenderKind.Ribbon");
        VfxSimulationSummary ribbonSum = VfxCpuSimulator.Simulate(ribbonDoc, 30, [0, 15, 30]);
        Check(ribbonSum.KeyframeSnapshots[15].TotalLive >= 10, "ribbon_trail generates trail history points");
        VfxCompileResult ribbonComp = VfxBinaryCompiler.Compile(ribbonDoc);
        Check(ribbonComp.IsOk && ribbonComp.AvfxBytes is { Length: > 64 }, "ribbon_trail compiles cleanly to .avfx v2");

        // F2 fields (softFadeMeters, flipbookBlend, ribbonWidth) editable through VfxAuthoringSession.
        var f2Session = new VfxAuthoringSession();
        f2Session.OpenDocument(ribbonDoc);
        VfxOperationResult f2Edit = f2Session.CommitDirectEdit(ribbonDoc.Id, 1, "f2-edit-1",
            [
                new VfxEditOp("set", "trail", "softFadeMeters", 0.5),
                new VfxEditOp("set", "trail", "flipbookBlend", 1.0),
                new VfxEditOp("set", "trail", "ribbonWidth", 0.45),
            ],
            VfxActorKind.Human, summary: "Tune F2 soft/ribbon params");
        Check(f2Edit.Ok, "VfxAuthoringSession commits F2 softFadeMeters/flipbookBlend/ribbonWidth edits");
        f2Session.TryGetDocument(ribbonDoc.Id, out VfxEffectDocument editedRibbon, out _, out _, out _);
        Check(MathF.Abs(editedRibbon.Emitters[0].SoftFadeMeters - 0.5f) < 1e-4f &&
              editedRibbon.Emitters[0].FlipbookBlend &&
              MathF.Abs(editedRibbon.Emitters[0].RibbonWidth - 0.45f) < 1e-4f,
            "F2 edits persisted on emitter model");

        // Spec 0289 F3: firework_burst sub-emitter simulation, .avfx v5 compile, DAG/depth validation, lighting/fog edits, batch verifier.
        VfxEffectDocument fireworkDoc = VfxEffectDocument.CreateFromTemplate("firework_burst");
        VfxCompileResult fwComp = VfxBinaryCompiler.Compile(fireworkDoc);
        Check(fwComp.IsOk && fwComp.AvfxBytes is { Length: > 64 } && fwComp.AvfxBytes[4] == 5,
            "firework_burst compiles cleanly to .avfx v5");
        VfxSimulationSummary fwSim = VfxCpuSimulator.Simulate(fireworkDoc, 64, [0, 10, 17, 18, 26, 64]);
        Check(fwSim.KeyframeSnapshots[0].TotalLive == 1 && fwSim.KeyframeSnapshots[0].LiveByEmitter["shell"] == 1,
            "firework_burst tick 0 has 1 rising shell");
        Check(fwSim.KeyframeSnapshots[10].TotalLive == 1 && fwSim.KeyframeSnapshots[10].Particles[0].Position.Y > 0.8f,
            "firework_burst tick 10 shell ascends upward");
        Check(fwSim.KeyframeSnapshots[18].TotalLive == 32 &&
              fwSim.KeyframeSnapshots[18].LiveByEmitter["shell"] == 0 &&
              fwSim.KeyframeSnapshots[18].LiveByEmitter["sub_sparks"] == 24 &&
              fwSim.KeyframeSnapshots[18].LiveByEmitter["smoke_puff"] == 8,
            "firework_burst tick 18 OnDeath burst spawns 24 sub_sparks + 8 smoke_puff = 32");
        Check(fwSim.TotalSubEmitterSpawns == 32UL, "firework_burst records exactly 32 TotalSubEmitterSpawns");
        Check(fwSim.KeyframeSnapshots[64].TotalLive == 0, "firework_burst finishes cleanly by tick 64");

        // Static DAG cycle & depth-3 rejection in C# VfxBinaryCompiler.
        VfxEffectDocument cyclic = fireworkDoc.Clone();
        cyclic.FindEmitter("sub_sparks")!.SubEmitters.Add(new VfxSubEmitterRuleModel
        {
            Trigger = VfxSubEmitterTriggerKind.OnDeath,
            TargetEmitterId = "shell",
            SpawnCount = 2,
        });
        Check(VfxBinaryCompiler.Validate(cyclic).Any(d => d.Code == "SubEmitterCycle"),
            "VfxBinaryCompiler rejects sub-emitter cycle");

        VfxEffectDocument depth3 = fireworkDoc.Clone();
        VfxEmitterModel e3 = depth3.FindEmitter("smoke_puff")!.Clone();
        e3.Id = "ember_tail";
        depth3.Emitters.Add(e3);
        depth3.FindEmitter("shell")!.SubEmitters = [new VfxSubEmitterRuleModel { Trigger = VfxSubEmitterTriggerKind.OnDeath, TargetEmitterId = "sub_sparks", SpawnCount = 2 }];
        depth3.FindEmitter("sub_sparks")!.SubEmitters = [new VfxSubEmitterRuleModel { Trigger = VfxSubEmitterTriggerKind.OnDeath, TargetEmitterId = "smoke_puff", SpawnCount = 2 }];
        depth3.FindEmitter("smoke_puff")!.SubEmitters = [new VfxSubEmitterRuleModel { Trigger = VfxSubEmitterTriggerKind.OnDeath, TargetEmitterId = "ember_tail", SpawnCount = 2 }];
        Check(VfxBinaryCompiler.Validate(depth3).Any(d => d.Code == "SubEmitterMaxDepthExceeded"),
            "VfxBinaryCompiler rejects sub-emitter depth > 2");

        // F3 lightingInfluence / fogInfluence / triggeredOnly editable & undoable in VfxAuthoringSession.
        var f3Session = new VfxAuthoringSession();
        f3Session.OpenDocument(fireworkDoc);
        VfxOperationResult f3Edit = f3Session.CommitDirectEdit(fireworkDoc.Id, 1, "f3-edit-1",
            [
                new VfxEditOp("set", "smoke_puff", "lightingInfluence", 0.5),
                new VfxEditOp("set", "smoke_puff", "fogInfluence", 0.6),
            ],
            VfxActorKind.Human, summary: "Tune F3 lighting & fog");
        Check(f3Edit.Ok, "VfxAuthoringSession commits F3 lightingInfluence & fogInfluence edits");
        f3Session.TryGetDocument(fireworkDoc.Id, out VfxEffectDocument editedFw, out _, out _, out _);
        Check(MathF.Abs(editedFw.FindEmitter("smoke_puff")!.LightingInfluence - 0.5f) < 1e-4f &&
              MathF.Abs(editedFw.FindEmitter("smoke_puff")!.FogInfluence - 0.6f) < 1e-4f,
            "F3 lighting/fog edits persisted on emitter model");

        // Spec 0290 F4: CurlNoise3D divergence-free check, arcane_vortex, debris_shatter (Bounce + OnCollision + Mesh),
        // Mesh validation, OnCollision cycle rejection, and F4 authoring edits.
        var pCurl = new System.Numerics.Vector3(1.3f, 2.7f, -0.8f);
        var curlA = VfxCpuSimulator.CurlNoise3D(pCurl, 1.0f, 0.5f);
        var curlB = VfxCpuSimulator.CurlNoise3D(pCurl, 1.0f, 0.5f);
        Check(curlA == curlB && curlA.Length() > 0.05f, "CurlNoise3D is deterministic and non-trivial");
        const float ch = 0.02f;
        float divCurl =
            ((VfxCpuSimulator.CurlNoise3D(pCurl + new System.Numerics.Vector3(ch, 0, 0), 1.0f, 0.5f).X -
              VfxCpuSimulator.CurlNoise3D(pCurl - new System.Numerics.Vector3(ch, 0, 0), 1.0f, 0.5f).X) +
             (VfxCpuSimulator.CurlNoise3D(pCurl + new System.Numerics.Vector3(0, ch, 0), 1.0f, 0.5f).Y -
              VfxCpuSimulator.CurlNoise3D(pCurl - new System.Numerics.Vector3(0, ch, 0), 1.0f, 0.5f).Y) +
             (VfxCpuSimulator.CurlNoise3D(pCurl + new System.Numerics.Vector3(0, 0, ch), 1.0f, 0.5f).Z -
              VfxCpuSimulator.CurlNoise3D(pCurl - new System.Numerics.Vector3(0, 0, ch), 1.0f, 0.5f).Z)) / (2.0f * ch);
        Check(MathF.Abs(divCurl) < 0.05f, $"CurlNoise3D is divergence-free (div={divCurl:0.0000})");

        VfxEffectDocument vortexDoc = VfxEffectDocument.CreateFromTemplate("arcane_vortex");
        VfxCompileResult vortexComp = VfxBinaryCompiler.Compile(vortexDoc);
        Check(vortexComp.IsOk && vortexComp.AvfxBytes is { Length: > 64 } && vortexComp.AvfxBytes[4] == 5,
            "arcane_vortex compiles cleanly to .avfx v5");
        VfxSimulationSummary vortexSim = VfxCpuSimulator.Simulate(vortexDoc, 30, [0, 30]);
        Check(vortexSim.KeyframeSnapshots[30].Particles.Any(p => p.RenderMode == VfxRenderKind.Mesh && p.MeshShape == VfxMeshShapeKind.Octahedron),
            "arcane_vortex simulates 3D Octahedron mesh particles");

        VfxEffectDocument debrisDoc = VfxEffectDocument.CreateFromTemplate("debris_shatter");
        VfxCompileResult debrisComp = VfxBinaryCompiler.Compile(debrisDoc);
        Check(debrisComp.IsOk && debrisComp.AvfxBytes is { Length: > 64 } && debrisComp.AvfxBytes[4] == 5,
            "debris_shatter compiles cleanly to .avfx v5");
        VfxSimulationSummary debrisSim = VfxCpuSimulator.Simulate(debrisDoc, 60, [0, 55, 60]);
        Check(debrisSim.TotalCollisions > 0UL && debrisSim.TotalSubEmitterSpawns > 0UL,
            "debris_shatter triggers plane Bounce collisions and OnCollision sub-emitters");
        Check(debrisSim.KeyframeSnapshots[55].Particles.Where(p => p.EmitterId == "rock_shards").All(p => p.Position.Y >= 0.14f - 1e-4f),
            "debris_shatter bounced shards stay above collisionPlaneY + collisionRadius");

        // Mesh renderMode without MeshShape rejected.
        VfxEffectDocument badMesh = debrisDoc.Clone();
        badMesh.FindEmitter("rock_shards")!.MeshShape = VfxMeshShapeKind.None;
        Check(VfxBinaryCompiler.Validate(badMesh).Any(d => d.Code == "InvalidMeshShape"),
            "VfxBinaryCompiler rejects Mesh emitter with MeshShape=None");

        // F4 fields editable through VfxAuthoringSession.
        var f4Session = new VfxAuthoringSession();
        f4Session.OpenDocument(vortexDoc);
        VfxOperationResult f4Edit = f4Session.CommitDirectEdit(vortexDoc.Id, 1, "f4-edit-1",
            [
                new VfxEditOp("set", "vortex_embers", "turbulenceStrength", 6.0),
                new VfxEditOp("set", "vortex_embers", "vortexStrength", 12.0),
                new VfxEditOp("set", "vortex_embers", "collisionBounce", 0.7),
            ],
            VfxActorKind.Human, summary: "Tune F4 forces");
        Check(f4Edit.Ok, "VfxAuthoringSession commits F4 turbulence/vortex/collision edits");

        // Spec 0291 F5: gpu_ember_storm & custom_mesh_barrage templates, .avfx v5 validation, curve/gradient undo, overdraw/budget audit.
        VfxEffectDocument emberDoc = VfxEffectDocument.CreateFromTemplate("gpu_ember_storm");
        VfxCompileResult emberComp = VfxBinaryCompiler.Compile(emberDoc);
        Check(emberComp.IsOk && emberComp.AvfxBytes is { Length: > 64 } && emberComp.AvfxBytes[4] == 5,
            "gpu_ember_storm compiles cleanly to .avfx v5");
        Check(emberDoc.FindEmitter("gpu_embers")!.SimulationTier == VfxSimulationTierKind.GpuCompute &&
              emberDoc.FindEmitter("gpu_embers")!.DepthCollisionMode == VfxDepthCollisionKind.Bounce,
            "gpu_ember_storm configures GpuCompute tier and Bounce depth collision");

        VfxEffectDocument barrageDoc = VfxEffectDocument.CreateFromTemplate("custom_mesh_barrage");
        VfxCompileResult barrageComp = VfxBinaryCompiler.Compile(barrageDoc);
        Check(barrageComp.IsOk && barrageComp.AvfxBytes is { Length: > 64 } && barrageComp.AvfxBytes[4] == 5,
            "custom_mesh_barrage compiles cleanly to .avfx v5");
        Check(barrageDoc.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid == "2a7871dd-c3f2-4561-8d94-2a5d4982bc06",
            "custom_mesh_barrage references catalog dimpled sphere StaticMesh GUID");

        // F5 validation rules: GpuCompute rejects Ribbon/SubEmitters/TriggeredOnly; CustomMesh requires Mesh renderMode & valid GUID.
        VfxEffectDocument badGpu = emberDoc.Clone();
        badGpu.FindEmitter("gpu_embers")!.RenderMode = VfxRenderKind.Ribbon;
        Check(VfxBinaryCompiler.Validate(badGpu).Any(d => d.Code == "InvalidGpuComputeEmitter"),
            "VfxBinaryCompiler rejects GpuCompute on Ribbon emitter");
        VfxEffectDocument badGuid = barrageDoc.Clone();
        badGuid.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid = "NOT-A-VALID-GUID";
        Check(VfxBinaryCompiler.Validate(badGuid).Any(d => d.Code == "InvalidCustomMeshGuid"),
            "VfxBinaryCompiler rejects malformed customMeshAssetGuid");
        VfxEffectDocument badMeshMode = barrageDoc.Clone();
        badMeshMode.FindEmitter("dimpled_orbs")!.RenderMode = VfxRenderKind.Billboard;
        Check(VfxBinaryCompiler.Validate(badMeshMode).Any(d => d.Code == "InvalidCustomMeshRenderMode"),
            "VfxBinaryCompiler rejects customMeshAssetGuid on non-Mesh emitter");

        // Atomic undoable curve & color gradient editing in VfxAuthoringSession.
        var f5Session = new VfxAuthoringSession();
        f5Session.OpenDocument(barrageDoc);
        float[] customSize = VfxEmitterModel.MakeConstantCurve(1.42f);
        VfxOperationResult curveRes = f5Session.CommitSizeCurveEdit(barrageDoc.Id, 1, "f5-curve-1", "dimpled_orbs", customSize);
        Check(curveRes.Ok && curveRes.CurrentRevision == 2, "CommitSizeCurveEdit advances revision to 2");
        f5Session.TryGetDocument(barrageDoc.Id, out VfxEffectDocument afterCurve, out _, out _, out _);
        Check(MathF.Abs(afterCurve.FindEmitter("dimpled_orbs")!.SizeOverLifeLut[8] - 1.42f) < 1e-4f, "Size curve persisted");

        float[] customGrad = VfxEmitterModel.MakeIdentityColorLut();
        customGrad[63] = 0.25f;
        VfxOperationResult gradRes = f5Session.CommitColorGradientEdit(barrageDoc.Id, 2, "f5-grad-1", "dimpled_orbs", customGrad);
        Check(gradRes.Ok && gradRes.CurrentRevision == 3, "CommitColorGradientEdit advances revision to 3");
        Check(f5Session.UndoLast(barrageDoc.Id).Ok && f5Session.UndoLast(barrageDoc.Id).Ok, "Curve and gradient edits undo cleanly");
        f5Session.TryGetDocument(barrageDoc.Id, out VfxEffectDocument afterUndoF5, out _, out _, out _);
        Check(MathF.Abs(afterUndoF5.FindEmitter("dimpled_orbs")!.SizeOverLifeLut[8] - 1.0f) < 1e-4f, "Undo restores original size curve");

        // Overdraw & Desktop/Mobile tier budget audit.
        VfxSimulationSummary emberSim = VfxCpuSimulator.Simulate(emberDoc, 30, [0, 15, 30]);
        var (emberOverdraw, emberGpuCnt, _, emberDesk, emberMob) = VfxBatchVerifier.EvaluateBudget(emberDoc, emberSim);
        Check(emberGpuCnt == 1 && emberOverdraw > 0.0 && emberDesk && !emberMob,
            "gpu_ember_storm passes Desktop budget and flags Mobile budget due to GPU compute tier");
    }

    // Covers Plan R05: idempotent RequestId, RequestIdConflict, StaleRevision, ScopeDenied (locked sparks),
    // SharedAssetProtected, BudgetExceeded, FileChanged external disk modification, and AI disk save refusal.
    private static void TestSessionConcurrencyAndGuards()
    {
        var session = new VfxAuthoringSession();
        VfxEffectDocument doc = session.CreateFromTemplate("impact_metal");
        string docId = doc.Id;

        // 1. ScopeDenied when AI touches locked 'sparks' emitter.
        VfxOperationResult deniedLock = session.Propose(
            docId, 1, "req-lock-1",
            [new VfxEditOp("set", "sparks", "count", 20)],
            VfxActorKind.Agent);
        Check(!deniedLock.Ok && deniedLock.ErrorCode == "ScopeDenied", "AI edit to locked sparks returns ScopeDenied");

        // 2. ScopeDenied when AI touches non-allowlisted field on smoke (e.g. hdrIntensity).
        VfxOperationResult deniedField = session.Propose(
            docId, 1, "req-field-1",
            [new VfxEditOp("set", "smoke", "hdrIntensity", 2.0)],
            VfxActorKind.Agent);
        Check(!deniedField.Ok && deniedField.ErrorCode == "ScopeDenied", "AI edit outside smoke AiEditableFields returns ScopeDenied");

        // 3. BudgetExceeded when smoke budget increases instead of decreasing.
        VfxOperationResult budgetErr = session.Propose(
            docId, 1, "req-budget-1",
            [new VfxEditOp("set", "smoke", "count", 36)],
            VfxActorKind.Agent,
            new VfxScope(RequireSmokeBudgetReduction: true));
        Check(!budgetErr.Ok && budgetErr.ErrorCode == "BudgetExceeded", "Smoke count increase fails BudgetExceeded");

        // 4. Valid AI proposal + idempotent RequestId replay + RequestIdConflict on mutated payload.
        VfxEditOp[] validOps =
        [
            new VfxEditOp("set", "smoke", "count", 12),
            new VfxEditOp("set", "smoke", "lifeTicks", 36),
        ];
        VfxOperationResult staged = session.Propose(docId, 1, "req-opt-1", validOps, VfxActorKind.Agent,
            new VfxScope(RequireSmokeBudgetReduction: true), "Mobile smoke optimization");
        Check(staged.Ok && staged.Proposal is not null && !staged.WasIdempotentReplay, "Valid AI proposal stages cleanly");

        VfxOperationResult replay = session.Propose(docId, 1, "req-opt-1", validOps, VfxActorKind.Agent);
        Check(replay.Ok && replay.WasIdempotentReplay && replay.Proposal?.ProposalId == staged.Proposal!.ProposalId,
            "Identical RequestId replays cached receipt idempotently");

        VfxOperationResult conflict = session.Propose(docId, 1, "req-opt-1", [new VfxEditOp("set", "smoke", "count", 10)], VfxActorKind.Agent);
        Check(!conflict.Ok && conflict.ErrorCode == "RequestIdConflict", "Reusing RequestId with different payload returns RequestIdConflict");

        // 5. StaleRevision when expectedRevision != current revision.
        VfxOperationResult stale = session.Propose(docId, 99, "req-stale", validOps, VfxActorKind.Agent);
        Check(!stale.Ok && stale.ErrorCode == "StaleRevision", "Mismatched expectedRevision returns StaleRevision");

        // 6. Human edit advances revision and invalidates prior staged proposal.
        VfxOperationResult humanEdit = session.CommitDirectEdit(docId, 1, "h-1", [new VfxEditOp("set", "sparks", "count", 52)], VfxActorKind.Human);
        Check(humanEdit.Ok && humanEdit.CurrentRevision == 2, "Human direct edit advances to rev 2");
        VfxOperationResult acceptStale = session.Review(docId, staged.Proposal!.ProposalId, accept: true, VfxActorKind.Human);
        Check(!acceptStale.Ok && acceptStale.ErrorCode == "NoPendingProposal", "Human edit invalidated staged proposal cleanly");

        // 7. Shared template guard blocks AI writes unless AllowSharedTemplateWrites is enabled.
        VfxEffectDocument sharedDoc = VfxEffectDocument.CreateFromTemplate("impact_metal", "Shared_Impact");
        sharedDoc.IsSharedTemplate = true;
        session.OpenDocument(sharedDoc);
        VfxOperationResult sharedRefused = session.Propose("Shared_Impact", 1, "req-shared", validOps, VfxActorKind.Agent);
        Check(!sharedRefused.Ok && sharedRefused.ErrorCode == "SharedAssetProtected", "Shared template refuses AI proposal");

        // 8. Disk save policy + external FileChanged protection (preserving in-memory draft).
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_guard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string filePath = Path.Combine(tmpDir, "impact_metal.vfx.json");
            VfxSaveResult aiDenied = session.Save(docId, filePath, VfxActorKind.Agent);
            Check(!aiDenied.Ok && aiDenied.ErrorCode == "SaveNotAuthorized", "AI disk save refused when AllowAiDiskSave=false");

            VfxSaveResult humanSaved = session.Save(docId, filePath, VfxActorKind.Human);
            Check(humanSaved.Ok && File.Exists(filePath), "Human atomic save succeeds");

            // Simulate external tool editing file on disk after save.
            File.AppendAllText(filePath, "\n");
            VfxSaveResult fileChanged = session.Save(docId, filePath, VfxActorKind.Human);
            Check(!fileChanged.Ok && fileChanged.ErrorCode == "FileChanged", "External disk modification returns FileChanged");
            Check(session.TryGetDocument(docId, out VfxEffectDocument inMem, out _, out _, out _) &&
                  inMem.FindEmitter("sparks")!.BurstCount == 52, "FileChanged preserves in-memory draft untouched");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // Covers Plan R06: forward-revision selective undo preserving subsequent independent human edits
    // AND reporting + resolving overlapping human edits cleanly.
    private static void TestForwardRevisionSelectiveUndo()
    {
        var session = new VfxAuthoringSession();
        VfxEffectDocument doc = session.CreateFromTemplate("impact_metal");
        string docId = doc.Id;

        // Step 1: AI proposes smoke (24x54 -> 12x36) and Human accepts as tx-001 (rev 2).
        VfxOperationResult prop = session.Propose(docId, 1, "ai-smoke",
            [new VfxEditOp("set", "smoke", "count", 12), new VfxEditOp("set", "smoke", "lifeTicks", 36)],
            VfxActorKind.Agent);
        Check(prop.Ok && prop.Proposal is not null, "AI smoke proposal staged");
        VfxOperationResult acc = session.Review(docId, prop.Proposal!.ProposalId, accept: true, VfxActorKind.Human);
        Check(acc.Ok && acc.Transaction is not null && acc.CurrentRevision == 2, "AI smoke proposal accepted as tx-001");
        string aiTxId = acc.Transaction!.TransactionId;

        // Step 2: Human edits sparks count (48 -> 60) as tx-002 (rev 3) -- independent of AI's smoke tx!
        VfxOperationResult hSparks = session.CommitDirectEdit(docId, 2, "human-sparks",
            [new VfxEditOp("set", "sparks", "count", 60)], VfxActorKind.Human);
        Check(hSparks.Ok && hSparks.CurrentRevision == 3, "Human sparks edit committed at rev 3");

        // Case A: Non-overlapping selective undo of AI smoke tx preserves human sparks=60 and advances to rev 4!
        VfxOperationResult selA = session.SelectiveUndo(docId, aiTxId, VfxSelectiveUndoPolicy.AbortOnOverlap);
        Check(selA.Ok && selA.CurrentRevision == 4, "Selective undo of AI smoke advances forward to rev 4");
        session.TryGetDocument(docId, out VfxEffectDocument afterA, out _, out _, out _);
        Check(afterA.FindEmitter("smoke")!.BurstCount == 24 && afterA.FindEmitter("smoke")!.LifeTicksMax == 54,
            "AI smoke changes reverted to 24x54");
        Check(afterA.FindEmitter("sparks")!.BurstCount == 60, "Subsequent human sparks=60 preserved intact!");

        // Case B: Overlapping field test on fresh session.
        var session2 = new VfxAuthoringSession();
        session2.CreateFromTemplate("impact_metal");
        VfxOperationResult p2 = session2.Propose(null, 1, "ai-s2",
            [new VfxEditOp("set", "smoke", "count", 12), new VfxEditOp("set", "smoke", "lifeTicks", 36)],
            VfxActorKind.Agent);
        VfxOperationResult a2 = session2.Review(null, p2.Proposal!.ProposalId, accept: true, VfxActorKind.Human);
        string aiTx2 = a2.Transaction!.TransactionId;
        // Human later changes smoke.lifeTicks (36 -> 42), overlapping ONLY lifeTicks, NOT count!
        Check(session2.CommitDirectEdit(null, 2, "h-overlap", [new VfxEditOp("set", "smoke", "lifeTicks", 42)], VfxActorKind.Human).Ok,
            "Human overlapping smoke.lifeTicks=42 committed");

        VfxOperationResult abortOverlap = session2.SelectiveUndo(null, aiTx2, VfxSelectiveUndoPolicy.AbortOnOverlap);
        Check(!abortOverlap.Ok && abortOverlap.ErrorCode == "SelectiveUndoConflict" && abortOverlap.Overlaps is { Count: 1 } &&
              abortOverlap.Overlaps[0].Field == "lifeTicks",
            "AbortOnOverlap reports exact overlap on smoke.lifeTicks");

        VfxOperationResult preserveOverlap = session2.SelectiveUndo(null, aiTx2, VfxSelectiveUndoPolicy.PreserveHumanOverlap);
        Check(preserveOverlap.Ok && preserveOverlap.CurrentRevision == 4, "PreserveHumanOverlap succeeds cleanly");
        session2.TryGetDocument(null, out VfxEffectDocument afterB, out _, out _, out _);
        Check(afterB.FindEmitter("smoke")!.BurstCount == 24, "Non-overlapping smoke.count reverted to 24");
        Check(afterB.FindEmitter("smoke")!.LifeTicksMax == 42, "Human-edited overlapping smoke.lifeTicks=42 preserved!");
    }

    // Covers loopback VfxAuthoringServer + VfxAuthoringClient + Atlantis.Vfx.Cli subprocess.
    private static void TestLoopbackServerAndCli(string? cliDll)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_cli_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var session = new VfxAuthoringSession { Policy = new VfxSessionPolicy { AllowAiDraftWrites = true, AllowAiDiskSave = true } };
            VfxEffectDocument doc = session.CreateFromTemplate("impact_metal");
            string discoveryPath = Path.Combine(tmpDir, "vfx_session.json");
            using var server = new VfxAuthoringServer(session, tmpDir, discoveryPath);

            // Direct client round-trip
            using (var client = new VfxAuthoringClient(VfxAuthoringServer.LoadDiscoveryFile(discoveryPath)))
            {
                string descJson = client.CallRaw("vfx.describe", _ => { });
                using JsonDocument desc = JsonDocument.Parse(descJson);
                Check(desc.RootElement.GetProperty("ok").GetBoolean(), "Loopback vfx.describe returns ok=true");
                Check(desc.RootElement.GetProperty("revision").GetInt32() == 1, "Loopback revision == 1");
            }

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                // Run CLI describe, propose, preview, review, and offline compile!
                string descOut = RunCli(cliDll, ["describe", "--session", discoveryPath]);
                using (JsonDocument j = JsonDocument.Parse(descOut))
                    Check(j.RootElement.GetProperty("ok").GetBoolean(), "CLI describe succeeds against loopback server");

                string propOut = RunCli(cliDll, ["propose", "--session", discoveryPath, "--expected-rev", "1", "--request-id", "cli-p1",
                    "--ops", """[{"op":"set","emitterId":"smoke","field":"count","value":12},{"op":"set","emitterId":"smoke","field":"lifeTicks","value":36}]"""]);
                string propId;
                using (JsonDocument j = JsonDocument.Parse(propOut))
                {
                    Check(j.RootElement.GetProperty("ok").GetBoolean(), "CLI propose succeeds");
                    propId = j.RootElement.GetProperty("proposal").GetProperty("proposalId").GetString()!;
                }

                string prevOut = RunCli(cliDll, ["preview", "--session", discoveryPath, "--max-tick", "72"]);
                using (JsonDocument j = JsonDocument.Parse(prevOut))
                {
                    Check(j.RootElement.GetProperty("ok").GetBoolean(), "CLI preview succeeds");
                    Check(j.RootElement.GetProperty("flashTrajectoryIdentical").GetBoolean() &&
                          j.RootElement.GetProperty("sparksTrajectoryIdentical").GetBoolean(),
                        "CLI preview confirms sparks/flash invariance");
                    Check(j.RootElement.GetProperty("draft").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 1296L,
                        "CLI preview draft smokeTicks=1296");
                    Check(j.RootElement.GetProperty("candidate").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 432L,
                        "CLI preview candidate smokeTicks=432");
                }

                string revOut = RunCli(cliDll, ["review", "--session", discoveryPath, "--proposal-id", propId, "--accept"]);
                using (JsonDocument j = JsonDocument.Parse(revOut))
                    Check(j.RootElement.GetProperty("ok").GetBoolean() && j.RootElement.GetProperty("currentRevision").GetInt32() == 2,
                        "CLI review --accept advances session to rev 2");

                string srcPath = Path.Combine(tmpDir, "impact.vfx.json");
                string avfxPath = Path.Combine(tmpDir, "impact.avfx");
                File.WriteAllText(srcPath, doc.Serialize(true), new UTF8Encoding(false));
                string compOut = RunCli(cliDll, ["compile", "--file", srcPath, "--out", avfxPath]);
                using (JsonDocument j = JsonDocument.Parse(compOut))
                    Check(j.RootElement.GetProperty("ok").GetBoolean() && File.Exists(avfxPath), "CLI compile writes valid .avfx file");

                // F3 batch-verify over directory with both impact_metal and firework_burst.
                string fwPath = Path.Combine(tmpDir, "firework_burst.vfx.json");
                File.WriteAllText(fwPath, VfxEffectDocument.CreateFireworkBurst().Serialize(true), new UTF8Encoding(false));
                string reportPath = Path.Combine(tmpDir, "vfx_report.json");
                string batchOut = RunCli(cliDll, ["batch-verify", "--dir", tmpDir, "--out", reportPath]);
                using (JsonDocument j = JsonDocument.Parse(batchOut))
                {
                    Check(j.RootElement.GetProperty("schema").GetString() == VfxBatchVerifier.ReportSchema,
                        "CLI batch-verify emits atlantis.vfx_verification_report/1 schema");
                    Check(j.RootElement.GetProperty("passed").GetBoolean() &&
                          j.RootElement.GetProperty("totalAssets").GetInt32() == 2 &&
                          File.Exists(reportPath),
                        "CLI batch-verify passes all 2 assets and writes report file");
                }

                // Spec 0292 R4-R5: Catalog StaticMesh browser, undoable CommitCustomMeshGuidEdit, and CLI release-audit!
                string fakeCatalog = Path.Combine(tmpDir, "asset_catalog.txt");
                const string sphereGuid = "2a7871dd-c3f2-4561-8d94-2a5d4982bc06";
                const string cubeGuid = "3b9b8177-eac1-4139-b203-a49d5577eb3b";
                File.WriteAllText(fakeCatalog,
                    "atlantis_asset_catalog_source_version: 1\n" +
                    "entry_count: 2\n" +
                    $"asset: guid={sphereGuid} type=mesh root=assets path=meshes/pbr_dimpled_sphere.mesh.txt\n" +
                    $"asset: guid={cubeGuid} type=mesh root=assets path=meshes/minimal_cube.mesh.txt\n",
                    new UTF8Encoding(false));
                IReadOnlyList<VfxCatalogAssetEntry> meshes = VfxCatalogAssetBrowser.LoadMeshes(fakeCatalog);
                Check(meshes.Count == 2 && meshes.Any(m => m.Guid == sphereGuid && m.DisplayName == "pbr_dimpled_sphere"),
                    "VfxCatalogAssetBrowser parses mesh entries cleanly");

                var meshSess = new VfxAuthoringSession();
                meshSess.CreateFromTemplate("custom_mesh_barrage");
                VfxOperationResult badGuidRes = meshSess.CommitCustomMeshGuidEdit(null, 1, "m-bad", "dimpled_orbs", "not-a-guid");
                Check(!badGuidRes.Ok && badGuidRes.ErrorCode == "InvalidGuid", "CommitCustomMeshGuidEdit rejects invalid GUID");
                VfxOperationResult setGuidRes = meshSess.CommitCustomMeshGuidEdit(null, 1, "m-ok", "dimpled_orbs", cubeGuid);
                Check(setGuidRes.Ok && setGuidRes.CurrentRevision == 2, "CommitCustomMeshGuidEdit commits valid catalog GUID");
                meshSess.TryGetDocument(null, out VfxEffectDocument meshDocAfter, out _, out _, out _);
                Check(meshDocAfter.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid == cubeGuid, "CustomMeshAssetGuid updated");
                Check(meshSess.UndoLast().Ok, "CommitCustomMeshGuidEdit is undoable");
                meshSess.TryGetDocument(null, out VfxEffectDocument meshDocUndone, out _, out _, out _);
                Check(meshDocUndone.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid == sphereGuid, "Undo restores prior CustomMeshAssetGuid");

                string barragePath = Path.Combine(tmpDir, "custom_mesh_barrage.vfx.json");
                File.WriteAllText(barragePath, VfxEffectDocument.CreateCustomMeshBarrage().Serialize(true), new UTF8Encoding(false));
                string auditPath = Path.Combine(tmpDir, "vfx_release_audit.json");
                string auditOut = RunCli(cliDll, ["release-audit", "--dir", tmpDir, "--catalog", fakeCatalog, "--out", auditPath]);
                using (JsonDocument j = JsonDocument.Parse(auditOut))
                {
                    Check(j.RootElement.GetProperty("schema").GetString() == VfxReleaseAuditor.ReportSchema,
                        "CLI release-audit emits atlantis.vfx_release_audit/1 schema");
                    Check(j.RootElement.GetProperty("passed").GetBoolean() &&
                          j.RootElement.GetProperty("totalAssets").GetInt32() == 3 &&
                          j.RootElement.GetProperty("catalogMeshCount").GetInt32() == 2 &&
                          File.Exists(auditPath),
                        "CLI release-audit passes compile + determinism + catalog GUID + budget checks on all 3 assets");
                }
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static string RunCli(string cliDll, string[] cliArgs)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet for VFX CLI");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"VFX CLI exited {proc.ExitCode}. stdout={stdout} stderr={stderr}");
        return stdout.Trim();
    }
}
