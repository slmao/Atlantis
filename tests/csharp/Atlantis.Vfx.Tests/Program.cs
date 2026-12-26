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
                case "vfx-review":
                    TestVfxReviewRegressions();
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

        // Spec 0324 R1: Bounded 3D CollisionMarkers & SubEmitterMarkers (5-tick sliding window, <=64 cap, bit-identical trajectory hashes).
        VfxEffectDocument debrisColDoc = VfxEffectDocument.CreateFromTemplate("debris_shatter");
        VfxSimulationSummary debrisSimA = VfxCpuSimulator.Simulate(debrisColDoc, 48, Enumerable.Range(0, 49));
        VfxSimulationSummary debrisSimB = VfxCpuSimulator.Simulate(debrisColDoc, 48, Enumerable.Range(0, 49));
        var anyColSnap = debrisSimA.KeyframeSnapshots.Values.FirstOrDefault(static s => s.CollisionMarkers is { Count: > 0 });
        Check(anyColSnap is not null && anyColSnap.CollisionMarkers is { Count: > 0 and <= 64 },
            "Spec 0324 R1: debris_shatter records bounded 3D CollisionMarkers on analytic plane contacts");
        Check(anyColSnap!.CollisionMarkers!.All(m =>
                m.Tick <= anyColSnap.Tick && anyColSnap.Tick - m.Tick < 5u &&
                MathF.Abs(m.Position.Y - (debrisColDoc.FindEmitter(m.EmitterId)!.CollisionPlaneY + debrisColDoc.FindEmitter(m.EmitterId)!.CollisionRadius)) < 1e-3f &&
                m.ImpactSpeed > 0.0f),
            "Spec 0324 R1: CollisionMarkers lie on exact analytic planeY+radius within 5-tick sliding window");
        Check(debrisSimA.KeyframeSnapshots[24].EmitterTrajectoryHashes.SequenceEqual(debrisSimB.KeyframeSnapshots[24].EmitterTrajectoryHashes),
            "Spec 0324 R1: CollisionMarkers preserve deterministic trajectory hashes bit-for-bit");

        // Kill-mode collision records Kill markers too.
        VfxEffectDocument killColDoc = debrisColDoc.Clone();
        killColDoc.Emitters[0].CollisionMode = VfxCollisionKind.Kill;
        VfxSimulationSummary killSim = VfxCpuSimulator.Simulate(killColDoc, 48, Enumerable.Range(0, 49));
        Check(killSim.KeyframeSnapshots.Values.Any(static s => s.CollisionMarkers is { Count: > 0 } && s.CollisionMarkers.Any(static m => m.Mode == VfxCollisionKind.Kill)),
            "Spec 0324 R1: Kill-mode analytic plane emits VfxCollisionKind.Kill markers");

        VfxEffectDocument fwMarkerDoc = VfxEffectDocument.CreateFromTemplate("firework_burst");
        VfxSimulationSummary fwMarkerSim = VfxCpuSimulator.Simulate(fwMarkerDoc, 48, Enumerable.Range(0, 49));
        var anySubSnap = fwMarkerSim.KeyframeSnapshots.Values.FirstOrDefault(static s => s.SubEmitterMarkers is { Count: > 0 });
        Check(anySubSnap is not null && anySubSnap.SubEmitterMarkers is { Count: > 0 and <= 64 } &&
              anySubSnap.SubEmitterMarkers.All(m => m.Tick <= anySubSnap.Tick && anySubSnap.Tick - m.Tick < 5u && m.SpawnCount > 0u),
            "Spec 0324 R1: firework_burst records bounded 3D SubEmitterMarkers within 5-tick window");

        // Spec 0324 R2: Optional lossless SizeKeys JSON omission/round-trip, BuildSizeLutFromKeys, ExtractAdaptiveSizeKeys.
        VfxEffectDocument legacyNoKeys = VfxEffectDocument.CreateFromTemplate("impact_metal");
        string legacyJson = legacyNoKeys.Serialize(indented: false);
        Check(!legacyJson.Contains("\"sizeKeys\"", StringComparison.Ordinal),
            "Spec 0324 R2: null SizeKeys omitted from serialized JSON for bit-identical legacy hashes");

        VfxCurveKey[] unsortedKeys = [new(1.0f, 0.1f), new(0.20f, 1.85f), new(0.0f, 0.25f), new(0.65f, 0.75f)];
        float[] rasterizedSize = VfxEmitterModel.BuildSizeLutFromKeys(unsortedKeys);
        Check(rasterizedSize.Length == VfxEmitterModel.CurveSampleCount &&
              MathF.Abs(rasterizedSize[0] - 0.25f) < 1e-4f &&
              MathF.Abs(rasterizedSize[3] - 1.85f) < 1e-3f &&
              MathF.Abs(rasterizedSize[15] - 0.1f) < 1e-4f,
            "Spec 0324 R2: BuildSizeLutFromKeys sorts keys and rasterizes 16-sample LUT accurately");

        List<VfxCurveKey> adaptiveKeys = VfxEmitterModel.ExtractAdaptiveSizeKeys(rasterizedSize, maxKeys: 8);
        Check(adaptiveKeys.Count is >= 3 and <= 8 &&
              MathF.Abs(adaptiveKeys[0].Time) < 1e-4f &&
              MathF.Abs(adaptiveKeys[^1].Time - 1.0f) < 1e-4f &&
              adaptiveKeys.Any(static k => k.Value > 1.75f),
            "Spec 0324 R2: ExtractAdaptiveSizeKeys preserves curve peak and endpoints within 2..8 keys");

        VfxEffectDocument withSizeKeys = legacyNoKeys.Clone();
        withSizeKeys.Emitters[0].SizeKeys = [.. unsortedKeys.OrderBy(static k => k.Time)];
        withSizeKeys.Emitters[0].SizeOverLifeLut = rasterizedSize;
        VfxEffectDocument roundTrippedKeys = VfxEffectDocument.Deserialize(withSizeKeys.Serialize(indented: true));
        Check(roundTrippedKeys.Emitters[0].SizeKeys is { Count: 4 } &&
              MathF.Abs(roundTrippedKeys.Emitters[0].SizeKeys![1].Time - 0.20f) < 1e-4f &&
              MathF.Abs(roundTrippedKeys.Emitters[0].SizeKeys![1].Value - 1.85f) < 1e-4f,
            "Spec 0324 R2: SizeKeys round-trips losslessly through JSON serialize/deserialize");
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

        // 9. Spec 0307 / ADR 0341: renderMode/blendMode canonical fields, CreatePreset, structural emitter transactions, DAG & selective undo guards.
        var structSess = new VfxAuthoringSession();
        VfxEffectDocument fwDoc = structSess.CreateFromTemplate("firework_burst");
        Check(fwDoc.Emitters.Count == 3, "0307: firework_burst opens with 3 emitters");

        // All 5 presets compile & simulate cleanly.
        foreach (string preset in new[] { "Billboard", "Stretched", "Ribbon", "Mesh", "GpuCompute" })
        {
            VfxEmitterModel p = VfxEmitterModel.CreatePreset(preset, $"preset_{preset.ToLowerInvariant()}");
            VfxEffectDocument testDoc = VfxEffectDocument.CreateBlank($"fx.test_{preset}");
            testDoc.Emitters[0] = p;
            VfxCompileResult comp = VfxBinaryCompiler.Compile(testDoc);
            Check(comp.IsOk && comp.AvfxBytes is { Length: > 64 }, $"0307: CreatePreset({preset}) compiles cleanly to .avfx");
        }

        // Add + Undo + Redo.
        VfxEmitterModel added = VfxEmitterModel.CreatePreset("Mesh", "extra_mesh");
        VfxOperationResult addRes = structSess.CommitAddEmitter(fwDoc.Id, 1, "add-1", added);
        Check(addRes.Ok && addRes.CurrentRevision == 2, "0307: CommitAddEmitter appends new emitter at rev 2");
        Check(structSess.TryGetDocument(fwDoc.Id, out VfxEffectDocument afterAdd, out _, out _, out _) &&
              afterAdd.FindEmitter("extra_mesh") is not null, "0307: added emitter exists in draft");

        // Duplicate + unlocked copy.
        VfxOperationResult dupRes = structSess.CommitDuplicateEmitter(fwDoc.Id, 2, "dup-1", "extra_mesh");
        Check(dupRes.Ok && dupRes.CurrentRevision == 3 &&
              structSess.TryGetDocument(fwDoc.Id, out VfxEffectDocument afterDup, out _, out _, out _) &&
              afterDup.FindEmitter("extra_mesh_2") is { AiLocked: false }, "0307: CommitDuplicateEmitter creates unlocked unique copy");

        // SelectiveUndo refuses structural transaction cleanly (ADR 0341 D2).
        VfxOperationResult badSel = structSess.SelectiveUndo(fwDoc.Id, addRes.Transaction!.TransactionId);
        Check(!badSel.Ok && badSel.ErrorCode == "StructuralSelectiveUndoUnsupported",
            "0307: SelectiveUndo refuses structural emitter.add with StructuralSelectiveUndoUnsupported");

        // SubEmitterDependency prevents removing target referenced by shell's OnDeath rule.
        VfxOperationResult depRefused = structSess.CommitRemoveEmitter(fwDoc.Id, 3, "rem-dep", "sub_sparks");
        Check(!depRefused.Ok && depRefused.ErrorCode == "SubEmitterDependency",
            "0307: CommitRemoveEmitter refuses removing emitter referenced by parent sub-emitter rule");

        // Removing independent emitter succeeds & linear Undo restores it.
        VfxOperationResult remRes = structSess.CommitRemoveEmitter(fwDoc.Id, 3, "rem-ok", "extra_mesh_2");
        Check(remRes.Ok && remRes.CurrentRevision == 4 &&
              structSess.TryGetDocument(fwDoc.Id, out VfxEffectDocument afterRem, out _, out _, out _) &&
              afterRem.FindEmitter("extra_mesh_2") is null, "0307: CommitRemoveEmitter removes independent emitter");
        Check(structSess.UndoLast(fwDoc.Id).Ok &&
              structSess.TryGetDocument(fwDoc.Id, out VfxEffectDocument afterUndoRem, out _, out _, out _) &&
              afterUndoRem.FindEmitter("extra_mesh_2") is not null, "0307: linear Undo restores removed emitter");

        // LastEmitterProtected refuses removing the sole emitter in blank doc.
        VfxEffectDocument blankDoc = structSess.CreateFromTemplate("blank");
        VfxOperationResult lastRefused = structSess.CommitRemoveEmitter(blankDoc.Id, 1, "rem-last", blankDoc.Emitters[0].Id);
        Check(!lastRefused.Ok && lastRefused.ErrorCode == "LastEmitterProtected",
            "0307: CommitRemoveEmitter refuses deleting last remaining emitter");

        // Canonical renderMode & blendMode edits (switching to Mesh auto-defaults MeshShape=Cube) + SelectiveUndo.
        string blankEmId = blankDoc.Emitters[0].Id;
        VfxOperationResult modeRes = structSess.CommitDirectEdit(blankDoc.Id, 1, "rm-1",
            [new VfxEditOp("set", blankEmId, "renderMode", (double)VfxRenderKind.Mesh),
             new VfxEditOp("set", blankEmId, "blendMode", (double)VfxBlendKind.Additive)]);
        Check(modeRes.Ok && structSess.TryGetDocument(blankDoc.Id, out VfxEffectDocument afterMode, out _, out _, out _) &&
              afterMode.Emitters[0].RenderMode == VfxRenderKind.Mesh &&
              afterMode.Emitters[0].MeshShape == VfxMeshShapeKind.Cube &&
              afterMode.Emitters[0].BlendMode == VfxBlendKind.Additive,
            "0307: renderMode=Mesh auto-defaults MeshShape=Cube and updates blendMode");
        Check(structSess.SelectiveUndo(blankDoc.Id, modeRes.Transaction!.TransactionId).Ok &&
              structSess.TryGetDocument(blankDoc.Id, out VfxEffectDocument revertedMode, out _, out _, out _) &&
              revertedMode.Emitters[0].RenderMode == VfxRenderKind.Billboard,
            "0307: SelectiveUndo cleanly reverts renderMode & blendMode");
    }

    private static void TestVfxReviewRegressions()
    {
        var failures = new List<string>();
        void Run(string name, Action test)
        {
            try { test(); }
            catch (Exception ex) { failures.Add($"{name} -> {ex.Message}"); }
        }

        static string AcceptSmoke(VfxAuthoringSession s, string id)
        {
            var p = s.Propose(id, 1, "review-smoke",
                [new VfxEditOp("set", "smoke", "count", 12), new VfxEditOp("set", "smoke", "lifeTicks", 36)],
                VfxActorKind.Agent);
            Check(p.Ok && p.Proposal is not null, "Stage smoke edits");
            var result = s.Review(id, p.Proposal!.ProposalId, true, VfxActorKind.Human);
            Check(result.Ok && result.Transaction is not null, "Accept smoke edits");
            return result.Transaction!.TransactionId;
        }

        Run("duplicate template", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string tx = AcceptSmoke(s, id);
            s.CreateFromTemplate("fire_loop");
            try { s.CreateFromTemplate("impact_metal", id); }
            catch (InvalidOperationException) { /* Refusing duplicate creation is valid. */ }
            Check(s.TryGetDocument(id, out var draft, out int rev, out _, out _) &&
                  rev == 2 && draft.FindEmitter("smoke")!.BurstCount == 12 &&
                  s.GetHistory(id).Any(t => t.TransactionId == tx && !t.Undone),
                  "Creating the same ID must preserve the old draft, revision and history");
        });

        Run("first save collision", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string path = Path.Combine(Path.GetTempPath(), $"vfx-review-{Guid.NewGuid():N}.vfx.json");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream)) writer.Write("existing contents");
            try
            {
                var result = s.Save(id, path, VfxActorKind.Human, forceOverwrite: false);
                Check(!result.Ok && File.ReadAllText(path) == "existing contents",
                      "First save must not overwrite an existing target without confirmation");
            }
            finally { File.Delete(path); }
        });

        Run("redo then selective undo", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string tx = AcceptSmoke(s, id);
            Check(s.UndoLast(id).Ok && s.Redo(id).Ok, "Undo then redo");
            var result = s.SelectiveUndo(id, tx);
            Check(result.Ok && s.TryGetDocument(id, out var draft, out _, out _, out _) &&
                  draft.FindEmitter("smoke")!.BurstCount == 24,
                  "A redone AI transaction must be selectively undoable");
        });

        Run("restore a lifetime range", () =>
        {
            var s = new VfxAuthoringSession();
            var doc = VfxEffectDocument.CreateFromTemplate("impact_metal");
            doc.FindEmitter("smoke")!.LifeTicksMin = 30;
            s.OpenDocument(doc);
            string tx = AcceptSmoke(s, doc.Id);
            Check(s.SelectiveUndo(doc.Id, tx).Ok, "Undo AI lifetime change");
            Check(s.TryGetDocument(doc.Id, out var after, out _, out _, out _) &&
                  after.FindEmitter("smoke")!.LifeTicksMin == 30 &&
                  after.FindEmitter("smoke")!.LifeTicksMax == 54, "Restore both lifetime endpoints");
        });

        Run("protect a later manual lifetime edit", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string tx = AcceptSmoke(s, id);
            Check(s.CommitDirectEdit(id, 2, "human-min",
                  [new VfxEditOp("set", "smoke", "lifeTicksMin", 20)], VfxActorKind.Human).Ok,
                  "Set a new minimum after accepting the AI edit");
            var result = s.SelectiveUndo(id, tx, VfxSelectiveUndoPolicy.AbortOnOverlap);
            Check(!result.Ok && result.ErrorCode == "SelectiveUndoConflict" &&
                  s.TryGetDocument(id, out var draft, out int rev, out _, out _) &&
                  rev == 3 && draft.FindEmitter("smoke")!.LifeTicksMin == 20,
                  "Detect an overlap between lifeTicks and lifeTicksMin");
        });

        Run("selective curve undo", () =>
        {
            var s = new VfxAuthoringSession();
            var doc = s.CreateFromTemplate("impact_metal");
            var before = doc.FindEmitter("smoke")!.SizeOverLifeLut.ToArray();
            var changed = before.ToArray();
            changed[2] = before[2] == 1f ? 2f : 1f;
            var edit = s.CommitSizeCurveEdit(doc.Id, 1, "review-curve", "smoke", changed);
            Check(edit.Ok && edit.Transaction is not null, "Commit a non-midpoint sample");
            Check(s.SelectiveUndo(doc.Id, edit.Transaction!.TransactionId).Ok &&
                  s.TryGetDocument(doc.Id, out var after, out _, out _, out _) &&
                  before.SequenceEqual(after.FindEmitter("smoke")!.SizeOverLifeLut),
                  "A successful selective undo must restore the whole LUT");
        });

        Run("history policy", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            Check(s.CommitDirectEdit(id, 1, "human-sparks",
                  [new VfxEditOp("set", "sparks", "count", 60)], VfxActorKind.Human).Ok,
                  "Commit the human change");
            s.Policy.AllowAiDraftWrites = false;
            using var server = new VfxAuthoringServer(s);
            using var client = new VfxAuthoringClient(server.Discovery);
            using var reply = JsonDocument.Parse(client.CallRaw("vfx.history", w =>
            {
                w.WriteString("documentId", id);
                w.WriteString("action", "undo");
            }));
            Check(!reply.RootElement.GetProperty("ok").GetBoolean() &&
                  s.TryGetDocument(id, out var doc, out int rev, out _, out _) &&
                  rev == 2 && doc.FindEmitter("sparks")!.BurstCount == 60,
                  "Proposal-only mode must preserve the human edit");
        });

        foreach (bool compare in new[] { true, false })
        {
            Run($"short preview, compare={compare}", () =>
            {
                var s = new VfxAuthoringSession();
                string id = s.CreateFromTemplate("impact_metal").Id;
                Check(s.GenerateMobileBudgetProposal(id, "review-preview").Ok, "Stage a candidate");
                using var server = new VfxAuthoringServer(s);
                using var client = new VfxAuthoringClient(server.Discovery);
                using var reply = JsonDocument.Parse(client.CallRaw("vfx.preview", w =>
                {
                    w.WriteString("documentId", id);
                    w.WriteNumber("maxTick", 6);
                    w.WriteBoolean("includeCandidate", compare);
                }));
                var root = reply.RootElement;
                Check(root.GetProperty("ok").GetBoolean(), "Short preview must not read ticks 10 or 35");
                bool hasCandidate = root.TryGetProperty("candidate", out var c) && c.ValueKind != JsonValueKind.Null;
                Check(hasCandidate == compare, "Honor the requested candidate mode");
            });
        }

        // Extended Spec 0298 R1-R7 acceptance checks:
        Run("same-id distinct-path open disambiguates without shadowing", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), $"vfx-r1-paths-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(dir, "a"));
            Directory.CreateDirectory(Path.Combine(dir, "b"));
            try
            {
                var docA = VfxEffectDocument.CreateFromTemplate("impact_metal");
                var docB = VfxEffectDocument.CreateFromTemplate("impact_metal");
                docB.FindEmitter("sparks")!.BurstCount = 77;
                string pathA = Path.Combine(dir, "a", "impact.vfx.json");
                string pathB = Path.Combine(dir, "b", "impact.vfx.json");
                File.WriteAllText(pathA, docA.Serialize(true));
                File.WriteAllText(pathB, docB.Serialize(true));

                var s = new VfxAuthoringSession();
                s.OpenFileWithSessionId(pathA, out string sidA);
                s.OpenFileWithSessionId(pathB, out string sidB);
                Check(sidA != sidB && s.DocumentIds.Count == 2, "Distinct files with same JSON id receive distinct session IDs");
                Check(s.TryGetDocument(sidA, out var loadedA, out _, out string? pA, out _) && loadedA.FindEmitter("sparks")!.BurstCount == 48 && pA == Path.GetFullPath(pathA),
                      "First file preserved intact");
                Check(s.TryGetDocument(sidB, out var loadedB, out _, out string? pB, out _) && loadedB.FindEmitter("sparks")!.BurstCount == 77 && pB == Path.GetFullPath(pathB),
                      "Second file preserved intact without shadowing first");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        });

        Run("external deletion & Save-As collision protection", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), $"vfx-r2-save-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string path1 = Path.Combine(dir, "one.vfx.json");
                string path2 = Path.Combine(dir, "two.vfx.json");
                File.WriteAllText(path2, "protected-two");

                var s = new VfxAuthoringSession();
                string id = s.CreateFromTemplate("impact_metal").Id;
                var first = s.Save(id, path1, VfxActorKind.Human, forceOverwrite: false);
                Check(first.Ok && !s.IsDocumentDirty(id), "Fresh save to new path succeeds and clears dirty state");

                var saveAsConflict = s.Save(id, path2, VfxActorKind.Human, forceOverwrite: false);
                Check(!saveAsConflict.Ok && saveAsConflict.ErrorCode == "FileAlreadyExists" && File.ReadAllText(path2) == "protected-two",
                      "Save-As to existing path refuses without modifying target");

                File.Delete(path1);
                var deletedErr = s.Save(id, null, VfxActorKind.Human, forceOverwrite: false);
                Check(!deletedErr.Ok && deletedErr.ErrorCode == "FileDeletedExternally",
                      "External deletion of bound file is reported cleanly");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        });

        Run("PreserveHumanOverlap keeps min=20 and restores max=54 + capacity & gradient & mesh selective undo", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string txLife = AcceptSmoke(s, id);
            Check(s.CommitDirectEdit(id, 2, "human-min-20", [new VfxEditOp("set", "smoke", "lifeTicksMin", 20)], VfxActorKind.Human).Ok, "Set min=20");
            var preserve = s.SelectiveUndo(id, txLife, VfxSelectiveUndoPolicy.PreserveHumanOverlap);
            Check(preserve.Ok, "PreserveHumanOverlap succeeds");
            Check(s.TryGetDocument(id, out var afterLife, out _, out _, out _) &&
                  afterLife.FindEmitter("smoke")!.LifeTicksMin == 20 &&
                  afterLife.FindEmitter("smoke")!.LifeTicksMax == 54 &&
                  afterLife.FindEmitter("smoke")!.BurstCount == 24,
                  "PreserveHumanOverlap preserves min=20 while reverting max=54 and count=24");

            // Capacity expansion recorded with count:
            uint origCap = afterLife.FindEmitter("smoke")!.Capacity;
            var expand = s.CommitDirectEdit(id, preserve.CurrentRevision, "expand-count",
                [new VfxEditOp("set", "smoke", "count", origCap + 16)], VfxActorKind.Human);
            Check(expand.Ok && expand.Transaction is not null, "Expand count above capacity");
            Check(s.SelectiveUndo(id, expand.Transaction!.TransactionId).Ok, "Selective undo of capacity expansion succeeds");
            Check(s.TryGetDocument(id, out var afterCap, out _, out _, out _) &&
                  afterCap.FindEmitter("smoke")!.Capacity == origCap &&
                  afterCap.FindEmitter("smoke")!.BurstCount == 24,
                  "Selective undo restores both count and auto-expanded capacity");

            // Gradient + multi-stop selective undo:
            var stops = new VfxGradientStop[]
            {
                new(0.0f, 1f, 0f, 0f, 1f),
                new(0.2f, 1f, 1f, 0f, 0.9f),
                new(0.4f, 0f, 1f, 0f, 0.8f),
                new(0.6f, 0f, 1f, 1f, 0.7f),
                new(0.8f, 0f, 0f, 1f, 0.4f),
                new(1.0f, 0f, 0f, 0f, 0f),
            };
            float[] origGrad = (float[])afterCap.FindEmitter("smoke")!.ColorOverLifeLut.Clone();
            float[] newGrad = VfxEmitterModel.BuildColorLutFromStops(stops);
            var gradEdit = s.CommitColorGradientEdit(id, s.TryGetDocument(id, out _, out int rGrad, out _, out _) ? rGrad : 0,
                "grad-6", "smoke", newGrad, VfxActorKind.Human, colorStops: stops);
            Check(gradEdit.Ok && gradEdit.Transaction is not null, "Commit 6-stop color gradient");
            Check(s.SelectiveUndo(id, gradEdit.Transaction!.TransactionId).Ok &&
                  s.TryGetDocument(id, out var afterGrad, out _, out _, out _) &&
                  origGrad.SequenceEqual(afterGrad.FindEmitter("smoke")!.ColorOverLifeLut) &&
                  afterGrad.FindEmitter("smoke")!.ColorStops is null,
                  "Selective undo restores full 64-float gradient LUT and prior ColorStops");

            // Mesh GUID selective undo on a 3D Mesh emitter (custom_mesh_barrage.dimpled_orbs):
            var sMesh = new VfxAuthoringSession();
            VfxEffectDocument barrageDoc = sMesh.CreateFromTemplate("custom_mesh_barrage");
            string? origMeshGuid = barrageDoc.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid;
            const string guidA = "3b9b8177-eac1-4139-b203-a49d5577eb3b";
            var meshEdit = sMesh.CommitCustomMeshGuidEdit(barrageDoc.Id, 1, "mesh-1", "dimpled_orbs", guidA);
            Check(meshEdit.Ok && meshEdit.Transaction is not null, "Commit mesh GUID on 3D Mesh emitter");
            Check(sMesh.SelectiveUndo(barrageDoc.Id, meshEdit.Transaction!.TransactionId).Ok &&
                  sMesh.TryGetDocument(barrageDoc.Id, out var afterMesh, out _, out _, out _) &&
                  afterMesh.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid == origMeshGuid,
                  "Selective undo restores exact prior customMeshAssetGuid");
        });

        Run("A -> B -> Undo -> Redo -> Undo & AI lock preserved across Undo", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            string txA = AcceptSmoke(s, id);
            var b = s.CommitDirectEdit(id, 2, "human-b", [new VfxEditOp("set", "sparks", "count", 64)], VfxActorKind.Human);
            Check(b.Ok && b.Transaction is not null, "Commit B");
            string txB = b.Transaction!.TransactionId;
            Check(s.SetEmitterAiLock(id, "smoke", true).Ok, "Lock smoke emitter");
            Check(s.UndoLast(id).Ok && s.Redo(id).Ok && s.UndoLast(id).Ok, "Undo -> Redo -> Undo");
            var hist = s.GetHistory(id);
            Check(hist.Single(t => t.TransactionId == txA).Undone == false &&
                  hist.Single(t => t.TransactionId == txB).Undone == true,
                  "After A->B->Undo->Redo->Undo, A remains active and B is undone");
            Check(s.TryGetDocument(id, out var d, out _, out _, out _) && d.FindEmitter("smoke")!.AiLocked,
                  "Ordinary Undo preserves freshly applied AI lock");
        });

        Run("concurrent same-revision writers serialize to exactly 1 success + 1 StaleRevision", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("impact_metal").Id;
            using var gate = new System.Threading.ManualResetEventSlim(false);
            VfxOperationResult? r1 = null;
            VfxOperationResult? r2 = null;
            var t1 = new System.Threading.Thread(() =>
            {
                gate.Wait();
                r1 = s.CommitDirectEdit(id, 1, "race-1", [new VfxEditOp("set", "sparks", "count", 55)], VfxActorKind.Human);
            });
            var t2 = new System.Threading.Thread(() =>
            {
                gate.Wait();
                r2 = s.CommitDirectEdit(id, 1, "race-2", [new VfxEditOp("set", "sparks", "count", 65)], VfxActorKind.Human);
            });
            t1.Start();
            t2.Start();
            gate.Set();
            t1.Join();
            t2.Join();
            int okCount = (r1!.Ok ? 1 : 0) + (r2!.Ok ? 1 : 0);
            int staleCount = (r1.ErrorCode == "StaleRevision" ? 1 : 0) + (r2.ErrorCode == "StaleRevision" ? 1 : 0);
            Check(okCount == 1 && staleCount == 1, "Exactly one concurrent writer wins rev 1 and the other gets StaleRevision");
        });

        Run("preview bounds, keyframe sweep 0/6/10/34/35/72, and missing emitters return null", () =>
        {
            var s = new VfxAuthoringSession();
            string id = s.CreateFromTemplate("smoke_column").Id;
            Check(s.Propose(id, 1, "col-prop", [new VfxEditOp("set", "plume", "ratePerSecond", 12)], VfxActorKind.Agent).Ok, "Stage smoke_column proposal");
            using var server = new VfxAuthoringServer(s);
            using var client = new VfxAuthoringClient(server.Discovery);

            using (var neg = JsonDocument.Parse(client.CallRaw("vfx.preview", w => { w.WriteString("documentId", id); w.WriteNumber("maxTick", -5); })))
            {
                Check(!neg.RootElement.GetProperty("ok").GetBoolean() && neg.RootElement.GetProperty("errorCode").GetString() == "InvalidValue",
                      "Negative maxTick rejected cleanly");
            }
            foreach (int mt in new[] { 0, 6, 10, 34, 35, 72 })
            {
                using var rep = JsonDocument.Parse(client.CallRaw("vfx.preview", w =>
                {
                    w.WriteString("documentId", id);
                    w.WriteNumber("maxTick", mt);
                    w.WriteBoolean("includeCandidate", true);
                }));
                var root = rep.RootElement;
                Check(root.GetProperty("ok").GetBoolean(), $"Preview succeeds for maxTick={mt}");
                bool flashAbsent = !root.TryGetProperty("flashTrajectoryIdentical", out var fe) || fe.ValueKind == JsonValueKind.Null;
                bool sparksAbsent = !root.TryGetProperty("sparksTrajectoryIdentical", out var se) || se.ValueKind == JsonValueKind.Null;
                Check(flashAbsent && sparksAbsent, $"Missing flash/sparks never falsely reports identical at maxTick={mt}");
            }
        });

        Run("zero duration", () =>
        {
            var doc = VfxEffectDocument.CreateSmokeColumn();
            var e = doc.Emitters.Single();
            e.LoopCount = 1;
            e.EmitDurationTicks = 0;
            e.BurstCount = 2;
            e.RatePerSecond = 60;
            e.LifeTicksMin = e.LifeTicksMax = 10;
            var sim = VfxCpuSimulator.Simulate(doc, 11, [1, 11]);
            Check(sim.KeyframeSnapshots[1].TotalLive == 2 && sim.KeyframeSnapshots[11].TotalLive == 0,
                  "The documented zero-duration burst must not produce continuous particles");
        });

        Run("Spec 0302 R1 & R4: strict 60 Hz validation and CPU-to-GPU sub-emitter rejection", () =>
        {
            foreach (uint badHz in new[] { 0u, 30u, 59u, 61u, 120u, 240u })
            {
                var doc = VfxEffectDocument.CreateImpactMetal();
                doc.TickHz = badHz;
                var diags = VfxBinaryCompiler.Validate(doc);
                Check(diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error && d.Code == "InvalidTickHz"),
                      $"tickHz={badHz} must fail validation with InvalidTickHz");
            }

            var fw = VfxEffectDocument.CreateFireworkBurst();
            fw.Emitters[1].TriggeredOnly = false;
            fw.Emitters[1].SimulationTier = VfxSimulationTierKind.GpuCompute;
            var fwDiags = VfxBinaryCompiler.Validate(fw);
            Check(fwDiags.Any(d => d.Severity == VfxDiagnosticSeverity.Error &&
                                   d.Code == "InvalidSubEmitterTarget" &&
                                   d.Message.Contains(fw.Emitters[0].Id) &&
                                   d.Message.Contains(fw.Emitters[1].Id)),
                  "CPU-to-GPU sub-emitter rule must be rejected with InvalidSubEmitterTarget naming parent and target");
        });

        Run("adaptive gradient stop extraction preserves legacy index-7 alpha spike", () =>
        {
            float[] spikeLut = new float[VfxEmitterModel.CurveSampleCount * 4];
            for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
            {
                spikeLut[i * 4 + 0] = 1.0f;
                spikeLut[i * 4 + 1] = 1.0f;
                spikeLut[i * 4 + 2] = 1.0f;
                spikeLut[i * 4 + 3] = i == 7 ? 1.0f : 0.0f;
            }
            List<VfxGradientStop> extracted = VfxEmitterModel.ExtractAdaptiveColorStops(spikeLut, maxStops: 8);
            float[] rebuilt = VfxEmitterModel.BuildColorLutFromStops(extracted);
            Check(MathF.Abs(rebuilt[7 * 4 + 3] - 1.0f) < 1e-4f && rebuilt[0 * 4 + 3] < 1e-4f && rebuilt[15 * 4 + 3] < 1e-4f,
                  "Adaptive stop extraction preserves sharp index-7 alpha peak");
        });

        if (failures.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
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

        // Spec 0324 R2: SizeKeys validation (<2, >8, NaN) and typed SelectiveUndo overlap/revert fidelity.
        var session3 = new VfxAuthoringSession();
        session3.CreateFromTemplate("impact_metal");
        VfxCurveKey[] keysA = [new(0.0f, 0.3f), new(0.40f, 1.5f), new(1.0f, 0.1f)];
        VfxCurveKey[] keysB = [new(0.0f, 0.3f), new(0.60f, 1.5f), new(1.0f, 0.1f)];
        float[] lutA = VfxEmitterModel.BuildSizeLutFromKeys(keysA);
        float[] lutB = VfxEmitterModel.BuildSizeLutFromKeys(keysB);

        Check(!session3.CommitSizeCurveEdit(null, 1, "sk-bad-1", "smoke", lutA, VfxActorKind.Human, sizeKeys: [new(0.0f, 1.0f)]).Ok,
            "Spec 0324 R2: CommitSizeCurveEdit rejects <2 SizeKeys");
        Check(!session3.CommitSizeCurveEdit(null, 1, "sk-bad-9", "smoke", lutA, VfxActorKind.Human,
                sizeKeys: Enumerable.Range(0, 9).Select(i => new VfxCurveKey(i / 8.0f, 1.0f)).ToArray()).Ok,
            "Spec 0324 R2: CommitSizeCurveEdit rejects >8 SizeKeys");
        Check(!session3.CommitSizeCurveEdit(null, 1, "sk-bad-nan", "smoke", lutA, VfxActorKind.Human,
                sizeKeys: [new(0.0f, float.NaN), new(1.0f, 1.0f)]).Ok,
            "Spec 0324 R2: CommitSizeCurveEdit rejects NaN SizeKeys");

        VfxOperationResult aiCurve = session3.CommitSizeCurveEdit(null, 1, "ai-sk-1", "smoke", lutA, VfxActorKind.Agent, sizeKeys: keysA);
        Check(aiCurve.Ok && aiCurve.Transaction is not null, "Spec 0324 R2: Agent CommitSizeCurveEdit with SizeKeys succeeds");
        string aiCurveTx = aiCurve.Transaction!.TransactionId;
        // Independent human edit on smoke.count should not block selective undo of SizeKeys.
        Check(session3.CommitDirectEdit(null, 2, "h-cnt-1", [new VfxEditOp("set", "smoke", "count", 18)], VfxActorKind.Human).Ok,
            "Independent human count edit committed after SizeKeys");
        VfxOperationResult selClean = session3.SelectiveUndo(null, aiCurveTx, VfxSelectiveUndoPolicy.AbortOnOverlap);
        Check(selClean.Ok, "Spec 0324 R2: SelectiveUndo reverts SizeKeys cleanly when later edit is independent");
        session3.TryGetDocument(null, out VfxEffectDocument afterSelClean, out _, out _, out _);
        Check(afterSelClean.FindEmitter("smoke")!.SizeKeys is null && afterSelClean.FindEmitter("smoke")!.BurstCount == 18,
            "Spec 0324 R2: SelectiveUndo restores null SizeKeys while preserving independent count=18");

        // Overlapping human SizeKeys edit must trigger SelectiveUndoConflict under AbortOnOverlap and preserve under PreserveHumanOverlap.
        VfxOperationResult aiCurve2 = session3.CommitSizeCurveEdit(null, selClean.CurrentRevision, "ai-sk-2", "smoke", lutA, VfxActorKind.Agent, sizeKeys: keysA);
        Check(aiCurve2.Ok, "Second AI SizeKeys edit committed");
        VfxOperationResult humanCurve = session3.CommitSizeCurveEdit(null, aiCurve2.CurrentRevision, "h-sk-2", "smoke", lutB, VfxActorKind.Human, sizeKeys: keysB);
        Check(humanCurve.Ok, "Overlapping human SizeKeys edit committed");
        VfxOperationResult abortSk = session3.SelectiveUndo(null, aiCurve2.Transaction!.TransactionId, VfxSelectiveUndoPolicy.AbortOnOverlap);
        Check(!abortSk.Ok && abortSk.ErrorCode == "SelectiveUndoConflict",
            "Spec 0324 R2: AbortOnOverlap detects overlapping SizeKeys modification");
        VfxOperationResult preserveSk = session3.SelectiveUndo(null, aiCurve2.Transaction!.TransactionId, VfxSelectiveUndoPolicy.PreserveHumanOverlap);
        Check(preserveSk.Ok, "Spec 0324 R2: PreserveHumanOverlap keeps later human SizeKeys edit");
        session3.TryGetDocument(null, out VfxEffectDocument afterPreserveSk, out _, out _, out _);
        Check(afterPreserveSk.FindEmitter("smoke")!.SizeKeys is { Count: 3 } &&
              MathF.Abs(afterPreserveSk.FindEmitter("smoke")!.SizeKeys![1].Time - 0.60f) < 1e-4f,
            "Spec 0324 R2: Human SizeKeys (t=0.60) preserved after PreserveHumanOverlap");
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
                    Check(j.RootElement.GetProperty("targetTier").GetString() == "desktop",
                        "CLI release-audit defaults targetTier to desktop");
                    Check(j.RootElement.GetProperty("passed").GetBoolean() &&
                          j.RootElement.GetProperty("totalAssets").GetInt32() == 3 &&
                          j.RootElement.GetProperty("catalogMeshCount").GetInt32() == 2 &&
                          File.Exists(auditPath),
                        "CLI release-audit passes compile + determinism + catalog GUID + budget checks on all 3 assets");
                }

                // Spec 0302 R7: --tier mobile fails cleanly when a GPU-heavy asset exceeds mobile budget.
                string stormPath = Path.Combine(tmpDir, "gpu_ember_storm.vfx.json");
                File.WriteAllText(stormPath, VfxEffectDocument.CreateGpuEmberStorm().Serialize(true), new UTF8Encoding(false));
                VfxReleaseAuditReport desktopAudit = VfxReleaseAuditor.RunReleaseAudit(tmpDir, fakeCatalog, 72u, "desktop");
                VfxReleaseAuditReport mobileAudit = VfxReleaseAuditor.RunReleaseAudit(tmpDir, fakeCatalog, 72u, "mobile");
                Check(desktopAudit.Passed && desktopAudit.TargetTier == "desktop",
                    "Desktop tier passes directory containing gpu_ember_storm");
                Check(!mobileAudit.Passed && mobileAudit.TargetTier == "mobile" &&
                      mobileAudit.Assets.Any(a => a.DocumentId == "fx.gpu_ember_storm" && !a.Passed &&
                                                  a.Messages.Any(m => m.Contains("MobileBudgetExceeded"))),
                    "Mobile tier fails gpu_ember_storm with MobileBudgetExceeded");

                // Spec 0310 R1-R2 / ADR 0344 D1: Project packaging, StaticMesh/texture dependency isolation,
                // deleted-source isolated release-check, tamper/leak guards, and desktop vs mobile tier gates.
                TestVfxProjectPackagingAndIsolation(cliDll);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static void TestVfxProjectPackagingAndIsolation(string? cliDll)
    {
        string root = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_pkg_{Guid.NewGuid():N}");
        string srcProject = Path.Combine(root, "source_project");
        string isolatedBundle = Path.Combine(root, "isolated_bundle");
        try
        {
            string assetsDir = Path.Combine(srcProject, "assets");
            string vfxDir = Path.Combine(assetsDir, "vfx");
            string cookedDir = Path.Combine(srcProject, "cooked");
            string cookedMeshesDir = Path.Combine(cookedDir, "meshes");
            Directory.CreateDirectory(vfxDir);
            Directory.CreateDirectory(cookedMeshesDir);

            const string sphereGuid = "2a7871dd-c3f2-4561-8d94-2a5d4982bc06";
            const string impactGuid = "a1f20285-0001-4a2b-8c3d-100000000001";
            string srcCatalog = Path.Combine(assetsDir, "asset_catalog.txt");
            File.WriteAllText(srcCatalog,
                "atlantis_asset_catalog_source_version: 1\n" +
                "entry_count: 2\n" +
                $"asset: guid={sphereGuid} type=mesh root=assets path=meshes/pbr_dimpled_sphere.mesh.txt\n" +
                $"asset: guid={impactGuid} type=vfx root=assets path=vfx/impact_metal.vfx.json\n",
                new UTF8Encoding(false));

            string cookedMeshFile = Path.Combine(cookedMeshesDir, "pbr_dimpled_sphere.amesh");
            File.WriteAllBytes(cookedMeshFile, [0x41, 0x4D, 0x53, 0x48, 0x01, 0x00, 0x00, 0x00]);
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(cookedCatalog,
                "atlantis_asset_catalog_version: 1\n" +
                "record_count: 1\n" +
                $"record: guid={sphereGuid} asset_id=0000000000000001 type=mesh source=assets:meshes/pbr_dimpled_sphere.mesh.txt artifact=meshes/pbr_dimpled_sphere.amesh metadata=meshes/pbr_dimpled_sphere.amesh.meta artifact_schema=1 source_schema=1 tool=cooker deps=0\n",
                new UTF8Encoding(false));

            // 1. Write mobile-clean ribbon_trail + textured custom effect + custom_mesh_barrage.
            VfxEffectDocument texDoc = VfxEffectDocument.CreateImpactMetal();
            texDoc.Emitters[0].ProceduralShape = VfxProceduralKind.Texture;
            texDoc.Emitters[0].TextureSlotIndex = 3u;
            File.WriteAllText(Path.Combine(vfxDir, "impact_metal.vfx.json"), texDoc.Serialize(true), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(vfxDir, "ribbon_trail.vfx.json"), VfxEffectDocument.CreateRibbonTrail().Serialize(true), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(vfxDir, "custom_mesh_barrage.vfx.json"), VfxEffectDocument.CreateCustomMeshBarrage().Serialize(true), new UTF8Encoding(false));

            // 2. Directory validation & packaging via API + CLI.
            VfxDirectoryValidationResult valOk = VfxPackageBuilder.ValidateDirectory(srcProject, srcCatalog, cookedCatalog, 72u, "desktop");
            Check(valOk.Ok && valOk.TotalAssets == 3 && valOk.PassedAssets == 3 && valOk.Errors.Count == 0,
                "Spec 0310: ValidateDirectory passes 3-asset project with StaticMesh & texture slot");

            string pkgDir = Path.Combine(cookedDir, "vfx_package");
            VfxPackageBuildResult built = VfxPackageBuilder.BuildPackage(srcProject, pkgDir, srcCatalog, cookedCatalog, 72u, "desktop");
            Check(built.Ok && built.Manifest is not null && built.Dependencies is not null &&
                  !string.IsNullOrEmpty(built.DependencyDigest),
                "Spec 0310: BuildPackage succeeds and emits manifests + dependencyDigest");
            Check(built.Manifest!.Effects.Count == 3 &&
                  built.Dependencies!.MeshDependencyCount == 1 &&
                  built.Dependencies.MeshDependencies[0].Guid == sphereGuid &&
                  built.Dependencies.MeshDependencies[0].CookedArtifactPath == "meshes/pbr_dimpled_sphere.amesh" &&
                  built.Dependencies.TextureSlotDependencies.Any(static t => t.SlotIndex == 0u && t.ReferencedBy.Contains("fx.ribbon_trail")) &&
                  built.Dependencies.TextureSlotDependencies.Any(static t => t.SlotIndex == 3u && t.ReferencedBy.Contains("fx.impact_metal")),
                "Spec 0310: Dependencies manifest records StaticMesh GUID + cooked artifact path + texture slots 0 & 3");
            Check(Directory.GetFiles(pkgDir, "*.vfx.json", SearchOption.AllDirectories).Length == 0,
                "Spec 0310: No raw .vfx.json files copied into cooked/vfx_package");

            // 3. Duplicate documentId and unresolved StaticMesh GUID rejection.
            string dupPath = Path.Combine(vfxDir, "impact_metal_copy.vfx.json");
            File.WriteAllText(dupPath, texDoc.Serialize(true), new UTF8Encoding(false));
            VfxDirectoryValidationResult valDup = VfxPackageBuilder.ValidateDirectory(srcProject, srcCatalog, cookedCatalog);
            Check(!valDup.Ok && valDup.Errors.Any(static e => e.Code == "DuplicateDocumentId"),
                "Spec 0310: DuplicateDocumentId rejected during directory validation");
            File.Delete(dupPath);

            VfxEffectDocument missingMeshDoc = VfxEffectDocument.CreateCustomMeshBarrage();
            missingMeshDoc.Id = "fx.missing_mesh_test";
            missingMeshDoc.Emitters[0].CustomMeshAssetGuid = "99999999-9999-4999-8999-999999999999";
            string missingMeshPath = Path.Combine(vfxDir, "missing_mesh.vfx.json");
            File.WriteAllText(missingMeshPath, missingMeshDoc.Serialize(true), new UTF8Encoding(false));
            VfxDirectoryValidationResult valMissingMesh = VfxPackageBuilder.ValidateDirectory(srcProject, srcCatalog, cookedCatalog);
            Check(!valMissingMesh.Ok &&
                  valMissingMesh.Errors.Any(static e => e.Code == "UnresolvedCustomMeshGuid") &&
                  valMissingMesh.Errors.Any(static e => e.Code == "MissingCookedMeshDependency"),
                "Spec 0310: Unresolved/uncooked customMeshAssetGuid fails with exact error codes");
            File.Delete(missingMeshPath);

            // 4. Mobile tier rejects GpuCompute asset while desktop passes it.
            string gpuPath = Path.Combine(vfxDir, "gpu_ember_storm.vfx.json");
            File.WriteAllText(gpuPath, VfxEffectDocument.CreateGpuEmberStorm().Serialize(true), new UTF8Encoding(false));
            VfxPackageBuildResult mobileFail = VfxPackageBuilder.BuildPackage(srcProject, Path.Combine(root, "mobile_fail_pkg"), srcCatalog, cookedCatalog, 72u, "mobile");
            Check(!mobileFail.Ok && mobileFail.Errors.Any(static e => e.Code == "MobileBudgetExceeded"),
                "Spec 0310: BuildPackage --tier mobile rejects gpu_ember_storm");
            File.Delete(gpuPath);

            // 5. CLI validate --dir, package, and release-check --isolated-package after DELETING source project!
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                string cliValOut = RunCli(cliDll, ["validate", "--dir", srcProject, "--catalog", srcCatalog]);
                using (JsonDocument j = JsonDocument.Parse(cliValOut))
                    Check(j.RootElement.GetProperty("ok").GetBoolean() && j.RootElement.GetProperty("errors").GetArrayLength() == 0,
                        "Spec 0310: CLI validate --dir returns compact JSON ok=true");

                string cliPkgDir = Path.Combine(cookedDir, "vfx_package");
                string cliPkgOut = RunCli(cliDll, ["package", "--dir", srcProject, "--out", cliPkgDir, "--catalog", srcCatalog, "--cooked-catalog", cookedCatalog, "--tier", "desktop"]);
                using (JsonDocument j = JsonDocument.Parse(cliPkgOut))
                    Check(j.RootElement.GetProperty("ok").GetBoolean() &&
                          j.RootElement.GetProperty("effectCount").GetInt32() == 3 &&
                          j.RootElement.GetProperty("meshDependencyCount").GetInt32() == 1,
                        "Spec 0310: CLI package builds vfx_package with dependency metadata");

                // Copy ONLY cooked/ into isolatedBundle, then DELETE srcProject completely!
                string isoCooked = Path.Combine(isolatedBundle, "cooked");
                CopyDirectoryRecursive(cookedDir, isoCooked);
                Directory.Delete(srcProject, recursive: true);
                Check(!Directory.Exists(srcProject), "Spec 0310: Original source project directory deleted before isolated check");

                string isoPkgDir = Path.Combine(isoCooked, "vfx_package");
                string isoReportPath = Path.Combine(isolatedBundle, "vfx_release_check.json");
                string isoOut = RunCli(cliDll, ["release-check", "--isolated-package", isoPkgDir, "--tier", "desktop", "--out", isoReportPath]);
                using (JsonDocument j = JsonDocument.Parse(isoOut))
                {
                    Check(j.RootElement.GetProperty("schema").GetString() == VfxPackageBuilder.ReleaseCheckSchema &&
                          j.RootElement.GetProperty("ok").GetBoolean() &&
                          j.RootElement.GetProperty("mode").GetString() == "isolated_package" &&
                          j.RootElement.GetProperty("verifiedEffects").GetInt32() == 3 &&
                          File.Exists(isoReportPath),
                        "Spec 0310: CLI release-check --isolated-package passes after deleting source project");
                }

                // 6. Negative isolated checks: missing cooked .amesh, tampered .avfx, digest mismatch, leaked .vfx.json / authoring DLL.
                string isoMesh = Path.Combine(isoCooked, "meshes", "pbr_dimpled_sphere.amesh");
                byte[] savedMesh = File.ReadAllBytes(isoMesh);
                File.Delete(isoMesh);
                VfxReleaseCheckReport missingCookedRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(!missingCookedRes.Ok && missingCookedRes.Errors.Any(static e => e.Code == "MissingCookedMeshDependency"),
                    "Spec 0310: Deleting cooked .amesh fails isolated release-check with MissingCookedMeshDependency");
                File.WriteAllBytes(isoMesh, savedMesh);

                // Tamper .avfx byte -> AvfxHashMismatch.
                string firstAvfx = Directory.GetFiles(isoPkgDir, "*.avfx").OrderBy(static p => p, StringComparer.Ordinal).First();
                byte[] origAvfx = File.ReadAllBytes(firstAvfx);
                byte[] badAvfx = (byte[])origAvfx.Clone();
                badAvfx[^1] ^= 0xFF;
                File.WriteAllBytes(firstAvfx, badAvfx);
                VfxReleaseCheckReport hashMismatchRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(!hashMismatchRes.Ok && hashMismatchRes.Errors.Any(static e => e.Code == "AvfxHashMismatch"),
                    "Spec 0310: Tampering .avfx byte triggers AvfxHashMismatch");
                File.WriteAllBytes(firstAvfx, origAvfx);

                // Corrupt dependencyDigest -> DependencyDigestMismatch.
                string depsFile = Path.Combine(isoPkgDir, VfxPackageBuilder.DependenciesManifestFileName);
                string origDepsJson = File.ReadAllText(depsFile, Encoding.UTF8);
                File.WriteAllText(depsFile, origDepsJson.Replace(built.DependencyDigest!, new string('0', 64)), new UTF8Encoding(false));
                VfxReleaseCheckReport digestRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(!digestRes.Ok && digestRes.Errors.Any(static e => e.Code == "DependencyDigestMismatch"),
                    "Spec 0310: Tampering dependencyDigest triggers DependencyDigestMismatch");
                File.WriteAllText(depsFile, origDepsJson, new UTF8Encoding(false));

                // Leak .vfx.json and authoring DLL -> ForbiddenSourceOrAuthoringLeak.
                string leakedSrc = Path.Combine(isoPkgDir, "leaked.vfx.json");
                File.WriteAllText(leakedSrc, "{}", new UTF8Encoding(false));
                VfxReleaseCheckReport leakSrcRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(!leakSrcRes.Ok && leakSrcRes.Errors.Any(static e => e.Code == "ForbiddenSourceOrAuthoringLeak"),
                    "Spec 0310: Leaked .vfx.json inside vfx_package triggers ForbiddenSourceOrAuthoringLeak");
                File.Delete(leakedSrc);

                string leakedDll = Path.Combine(isoPkgDir, "Atlantis.Vfx.Authoring.dll");
                File.WriteAllText(leakedDll, "forbidden", new UTF8Encoding(false));
                VfxReleaseCheckReport leakDllRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(!leakDllRes.Ok && leakDllRes.Errors.Any(static e => e.Code == "ForbiddenSourceOrAuthoringLeak"),
                    "Spec 0310: Leaked Atlantis.Vfx.Authoring.dll triggers ForbiddenSourceOrAuthoringLeak");
                File.Delete(leakedDll);

                // Clean again after restoring all negative mutations.
                VfxReleaseCheckReport restoredRes = VfxPackageBuilder.VerifyIsolatedPackage(isoPkgDir, "desktop");
                Check(restoredRes.Ok, "Spec 0310: Restored isolated package passes verification cleanly");

                // Spec 0312 R1: Runtime VfxPackageLoader against the deleted-source isolated package (zero Authoring runtime dependency).
                TestRuntimeVfxPackageLoaderAndRuinsAdventureAssets(isoPkgDir, cliDll);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestRuntimeVfxPackageLoaderAndRuinsAdventureAssets(string isoPkgDir, string cliDll)
    {
        // 1. Valid load, TryLoadAndRegister, PlayOneShot/PlayAttachedLooping, and Dispose handle release.
        Check(!VfxPackageLoader.TryLoadAndRegister(EmptyVfxView.Instance, isoPkgDir, out LoadedVfxPackage? skipped) && skipped is null,
            "Spec 0312: TryLoadAndRegister skips cleanly on EmptyVfxView");

        var hv = new HeadlessVfxView();
        Check(VfxPackageLoader.TryLoadAndRegister(hv, isoPkgDir, out LoadedVfxPackage? loaded) && loaded is not null,
            "Spec 0312: TryLoadAndRegister loads deleted-source isolated VFX package on HeadlessVfxView");
        LoadedVfxPackage pkg = loaded!;
        using (pkg)
        {
            Check(pkg.EffectCount == 3 && pkg.TryGetProgram("fx.impact_metal", out VfxProgramHandle impactProg) && impactProg.IsValid,
                "Spec 0312: LoadedVfxPackage registers all 3 compiled .avfx programs by documentId");
            VfxInstanceHandle oneShot = pkg.PlayOneShot("fx.impact_metal", new System.Numerics.Vector3(1, 2, 3), System.Numerics.Vector3.UnitY);
            EntityGuid dummyEnt = EntityGuid.Parse("21600000-0000-4000-8000-000000000108");
            VfxInstanceHandle trail = pkg.PlayAttachedLooping("fx.ribbon_trail", dummyEnt, new System.Numerics.Vector3(0, 0.5f, 0));
            Check(oneShot.IsValid && trail.IsValid && hv.Plays.Count == 2 && hv.Attachments.ContainsKey(trail.Value),
                "Spec 0312: PlayOneShot and PlayAttachedLooping dispatch through IVfxView cleanly");
            Check(!pkg.PlayOneShot("fx.does_not_exist", System.Numerics.Vector3.Zero, System.Numerics.Vector3.UnitY).IsValid,
                "Spec 0312: Unknown documentId returns VfxInstanceHandle.Invalid");
        }
        Check(pkg.IsDisposed && pkg.EffectCount == 0, "Spec 0312: Dispose releases all registered handles idempotently");
        pkg.Dispose();

        // 2. Path-traversal rejection, SHA-256 tamper rejection, and transactional rollback.
        string negRoot = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_loader_neg_{Guid.NewGuid():N}");
        try
        {
            CopyDirectoryRecursive(isoPkgDir, negRoot);
            string manifestPath = Path.Combine(negRoot, VfxPackageLoader.PackageManifestFileName);
            string origManifest = File.ReadAllText(manifestPath, Encoding.UTF8);

            // Path escape check.
            File.WriteAllText(manifestPath, origManifest.Replace("fx_impact_metal.avfx", "../escape.avfx"), new UTF8Encoding(false));
            bool threwEscape = false;
            try { VfxPackageLoader.LoadManifest(negRoot); }
            catch (InvalidDataException) { threwEscape = true; }
            Check(threwEscape, "Spec 0312: VfxPackageLoader rejects relative path escaping package directory");
            File.WriteAllText(manifestPath, origManifest, new UTF8Encoding(false));

            // Tamper the LAST .avfx file -> LoadAndRegister must throw InvalidDataException AND roll back earlier registered programs!
            string[] avfxFiles = Directory.GetFiles(negRoot, "*.avfx").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
            string lastAvfx = avfxFiles[^1];
            byte[] origBytes = File.ReadAllBytes(lastAvfx);
            byte[] badBytes = (byte[])origBytes.Clone();
            badBytes[^1] ^= 0x55;
            File.WriteAllBytes(lastAvfx, badBytes);

            var rollbackView = new HeadlessVfxView();
            bool threwTamper = false;
            try { VfxPackageLoader.LoadAndRegister(rollbackView, negRoot, verifySha256: true); }
            catch (InvalidDataException) { threwTamper = true; }
            Check(threwTamper, "Spec 0312: VfxPackageLoader rejects tampered .avfx SHA-256");
            // Verify earlier handles (1 and 2) were released on rollback!
            Check(!rollbackView.ReleaseProgram(new VfxProgramHandle(1u)) && !rollbackView.ReleaseProgram(new VfxProgramHandle(2u)),
                "Spec 0312: Transactional rollback released earlier registered programs after tamper failure");
        }
        finally
        {
            if (Directory.Exists(negRoot)) Directory.Delete(negRoot, recursive: true);
        }

        // 3. Official examples/csharp/RuinsAdventure/assets/vfx/ 5-asset desktop + mobile packaging + deleted-source verification!
        string? ruinsDir = FindRepoRuinsAdventureDir();
        if (ruinsDir is not null)
        {
            string ruinsTmp = Path.Combine(Path.GetTempPath(), $"atlantis_ruins_vfx_pkg_{Guid.NewGuid():N}");
            string srcCopy = Path.Combine(ruinsTmp, "RuinsSrc");
            string isoCopy = Path.Combine(ruinsTmp, "RuinsIso");
            try
            {
                CopyDirectoryRecursive(Path.Combine(ruinsDir, "assets"), Path.Combine(srcCopy, "assets"));
                string cookedDir = Path.Combine(srcCopy, "cooked");
                string cookedMeshes = Path.Combine(cookedDir, "meshes");
                Directory.CreateDirectory(cookedMeshes);
                File.WriteAllBytes(Path.Combine(cookedMeshes, "block.amesh"), [0x41, 0x4D, 0x53, 0x48, 0x01, 0x00, 0x00, 0x00]);
                const string blockGuid = "21600000-0000-4000-8000-000000000003";
                string cookedCat = Path.Combine(cookedDir, "asset_catalog.txt");
                File.WriteAllText(cookedCat,
                    "atlantis_asset_catalog_version: 1\nrecord_count: 1\n" +
                    $"record: guid={blockGuid} asset_id=0000000000000003 type=mesh source=assets:meshes/block.mesh.txt artifact=meshes/block.amesh metadata=meshes/block.amesh.meta artifact_schema=1 source_schema=1 tool=cooker deps=0\n",
                    new UTF8Encoding(false));

                string pkgDir = Path.Combine(cookedDir, "vfx_package");
                string srcCat = Path.Combine(srcCopy, "assets", "asset_catalog.txt");
                string mobilePkgOut = RunCli(cliDll, ["package", "--dir", srcCopy, "--out", pkgDir, "--catalog", srcCat, "--cooked-catalog", cookedCat, "--tier", "mobile"]);
                using (JsonDocument j = JsonDocument.Parse(mobilePkgOut))
                {
                    Check(j.RootElement.GetProperty("ok").GetBoolean() &&
                          j.RootElement.GetProperty("effectCount").GetInt32() == 6 &&
                          j.RootElement.GetProperty("meshDependencyCount").GetInt32() == 1,
                        "Spec 0312/0315: RuinsAdventure 6 VFX assets pass mobile-tier packaging with StaticMesh dependency");
                }

                // Copy ONLY cooked/ into isoCopy, delete srcCopy completely, verify mobile release-check + runtime VfxPackageLoader!
                CopyDirectoryRecursive(cookedDir, Path.Combine(isoCopy, "cooked"));
                Directory.Delete(srcCopy, recursive: true);

                string isoPkg = Path.Combine(isoCopy, "cooked", "vfx_package");
                string isoCheckOut = RunCli(cliDll, ["release-check", "--isolated-package", isoPkg, "--tier", "mobile"]);
                using (JsonDocument j = JsonDocument.Parse(isoCheckOut))
                {
                    Check(j.RootElement.GetProperty("ok").GetBoolean() &&
                          j.RootElement.GetProperty("verifiedEffects").GetInt32() == 6 &&
                          j.RootElement.GetProperty("meshDependencyCount").GetInt32() == 1,
                        "Spec 0312/0315: RuinsAdventure isolated package passes mobile release-check after deleting source project");
                }

                string? foundPkg = VfxPackageLoader.TryFindPackageDirectory(isoCopy);
                Check(foundPkg is not null && string.Equals(Path.GetFullPath(foundPkg), Path.GetFullPath(isoPkg), StringComparison.OrdinalIgnoreCase),
                    "Spec 0312: VfxPackageLoader.TryFindPackageDirectory resolves cooked/vfx_package automatically");
                using LoadedVfxPackage ruinsLoaded = VfxPackageLoader.LoadAndRegister(new HeadlessVfxView(), isoPkg);
                Check(ruinsLoaded.EffectCount == 6 &&
                      ruinsLoaded.TextureCount == 2 &&
                      ruinsLoaded.TryGetTexture(1u, out VfxTextureHandle rt1) && rt1.IsValid &&
                      ruinsLoaded.TryGetTexture(2u, out VfxTextureHandle rt2) && rt2.IsValid &&
                      ruinsLoaded.TryGetProgram("fx.ruins.crystal_pickup", out _) &&
                      ruinsLoaded.TryGetProgram("fx.ruins.checkpoint_activate", out _) &&
                      ruinsLoaded.TryGetProgram("fx.ruins.player_trail", out _) &&
                      ruinsLoaded.TryGetProgram("fx.ruins.hazard_respawn", out _) &&
                      ruinsLoaded.TryGetProgram("fx.ruins.victory_fireworks", out _) &&
                      ruinsLoaded.TryGetProgram("fx.ruins.footstep_dust", out _),
                    "Spec 0312/0315/0316: VfxPackageLoader registers all 6 RuinsAdventure runtime VFX programs and 2 staged textures");

                // Spec 0314 R1: Cross-assembly DeriveEffectGuid parity (Atlantis.Engine vs Atlantis.Vfx.Authoring) & AssetGuid lookup.
                foreach (string docId in new[]
                {
                    "fx.ruins.crystal_pickup",
                    "fx.ruins.checkpoint_activate",
                    "fx.ruins.player_trail",
                    "fx.ruins.hazard_respawn",
                    "fx.ruins.victory_fireworks",
                    "fx.ruins.footstep_dust",
                })
                {
                    AssetGuid engGuid = VfxPackageLoader.DeriveEffectGuid(docId);
                    string authGuidStr = VfxEffectDocument.DeriveEffectGuidString(docId);
                    Check(string.Equals(engGuid.ToString(), authGuidStr, StringComparison.Ordinal) &&
                          ruinsLoaded.Catalog.TryGetEffect(engGuid, out VfxPackageEffectMetadata? meta) &&
                          meta is not null && meta.DocumentId == docId &&
                          ruinsLoaded.TryGetProgram(engGuid, out VfxProgramHandle guidHandle) && guidHandle.IsValid,
                        $"Spec 0314: DeriveEffectGuid parity & AssetGuid program lookup for '{docId}'");
                }
            }
            finally
            {
                if (Directory.Exists(ruinsTmp)) Directory.Delete(ruinsTmp, recursive: true);
            }
        }

        // Spec 0316: VFX Texture Atlas & Material Texture Pipeline (.png/.atex codec, validation, selective undo, staging, budgets, tamper checks).
        RunSpec0316TexturePipelineTests(FindRepoRuinsAdventureDir());
    }

    private static byte[] MakeSyntheticAtexV3(uint width, uint height, uint dataLayout = 0u, uint mipCount = 1u)
    {
        ulong payloadBytes = 0UL;
        for (uint i = 0u; i < mipCount; ++i)
        {
            uint mw = Math.Max(1u, width >> (int)i);
            uint mh = Math.Max(1u, height >> (int)i);
            payloadBytes += dataLayout == 1u
                ? (((ulong)mw + 3UL) / 4UL) * (((ulong)mh + 3UL) / 4UL) * 16UL
                : (ulong)mw * mh * 4UL;
        }
        byte[] buf = new byte[40 + (int)payloadBytes];
        buf[0] = (byte)'A'; buf[1] = (byte)'T'; buf[2] = (byte)'L'; buf[3] = (byte)'T';
        buf[4] = (byte)'E'; buf[5] = (byte)'X'; buf[6] = 0; buf[7] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 3u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1u); // srgb
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), mipCount);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 40u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), (uint)payloadBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), dataLayout);
        for (int i = 40; i < buf.Length; i += 4)
        {
            if (i + 3 < buf.Length)
            {
                buf[i] = 240; buf[i + 1] = 180; buf[i + 2] = 60; buf[i + 3] = 255;
            }
        }
        return buf;
    }

    private static void RunSpec0316TexturePipelineTests(string? ruinsSrcDir)
    {
        // 1. Legacy texture-less document serialization omits new optional texture fields (bit-identical compat).
        VfxEffectDocument legacyDoc = VfxEffectDocument.CreateFromTemplate("impact_metal");
        string legacyJson = legacyDoc.Serialize(indented: false);
        Check(!legacyJson.Contains("textureAssetPath", StringComparison.Ordinal) &&
              !legacyJson.Contains("textureAssetGuid", StringComparison.Ordinal) &&
              !legacyJson.Contains("textureNearestFilter", StringComparison.Ordinal),
            "Spec 0316 R1: texture-less .vfx.json omits optional texture properties for bit-identical compatibility");

        // 2. Authoring validation rules.
        VfxEffectDocument badTexDoc = VfxEffectDocument.CreateFromTemplate("fire_loop");
        badTexDoc.Emitters[0].TextureSlotIndex = 64u;
        Check(VfxBinaryCompiler.Validate(badTexDoc).Any(static d => d.Code == "OutOfRange" && d.Field == "textureSlotIndex"),
            "Spec 0316 R1: rejects textureSlotIndex > 63");

        badTexDoc.Emitters[0].TextureSlotIndex = 0u;
        badTexDoc.Emitters[0].TextureAssetPath = "../escape.png";
        Check(VfxBinaryCompiler.Validate(badTexDoc).Any(static d => d.Code == "InvalidTextureAssetPath"),
            "Spec 0316 R1: rejects path-escaping textureAssetPath");

        badTexDoc.Emitters[0].TextureAssetPath = "assets/vfx/textures/ok.png";
        badTexDoc.Emitters[0].TextureAssetGuid = "00000000-0000-0000-0000-000000000001";
        Check(VfxBinaryCompiler.Validate(badTexDoc).Any(static d => d.Code == "AmbiguousTextureBinding"),
            "Spec 0316 R1: rejects simultaneous textureAssetPath + textureAssetGuid");

        badTexDoc.Emitters[0].TextureAssetGuid = null;
        badTexDoc.Emitters[0].ProceduralShape = VfxProceduralKind.SoftRadialGlow;
        Check(VfxBinaryCompiler.Validate(badTexDoc).Any(static d => d.Code == "TextureWithProceduralMask" && d.Severity == VfxDiagnosticSeverity.Warning),
            "Spec 0316 R1: emits TextureWithProceduralMask warning when texture bound with non-Texture proceduralShape");

        // 3. Transactional CommitTextureBindingEdit + flipbook fields + Undo/Redo + Selective Undo.
        var texSession = new VfxAuthoringSession();
        VfxEffectDocument editDoc = texSession.CreateFromTemplate("fire_loop");
        string emId = editDoc.Emitters[0].Id;
        VfxOperationResult bindRes = texSession.CommitTextureBindingEdit(editDoc.Id, 1, "bind-1", emId,
            "assets/vfx/textures/atlas.png", null, autoSetTextureMode: true);
        Check(bindRes.Ok && bindRes.Transaction is not null, "Spec 0316 R1: CommitTextureBindingEdit succeeds");
        texSession.TryGetDocument(editDoc.Id, out VfxEffectDocument afterBind, out int revAfterBind, out _, out _);
        Check(afterBind.FindEmitter(emId)!.TextureAssetPath == "assets/vfx/textures/atlas.png" &&
              afterBind.FindEmitter(emId)!.ProceduralShape == VfxProceduralKind.Texture,
            "Spec 0316 R1: CommitTextureBindingEdit sets path and auto-switches proceduralShape -> Texture");

        VfxOperationResult flipRes = texSession.CommitDirectEdit(editDoc.Id, revAfterBind, "flip-1",
            [new("set", emId, "flipbookCols", 4), new("set", emId, "flipbookRows", 2), new("set", emId, "flipbookFps", 24), new("set", emId, "textureNearestFilter", 1)],
            VfxActorKind.Human);
        Check(flipRes.Ok, "Spec 0316 R1: flipbookFps + textureNearestFilter transactional edit succeeds");
        VfxOperationResult selUndo = texSession.SelectiveUndo(editDoc.Id, bindRes.Transaction!.TransactionId, VfxSelectiveUndoPolicy.PreserveHumanOverlap);
        Check(selUndo.Ok, "Spec 0316 R1: SelectiveUndo cleanly reverts CommitTextureBindingEdit without clobbering flipbook edits");
        texSession.TryGetDocument(editDoc.Id, out VfxEffectDocument afterSelUndo, out _, out _, out _);
        Check(afterSelUndo.FindEmitter(emId)!.TextureAssetPath is null &&
              afterSelUndo.FindEmitter(emId)!.FlipbookCols == 4 &&
              afterSelUndo.FindEmitter(emId)!.TextureNearestFilter,
            "Spec 0316 R1: SelectiveUndo cleared textureAssetPath while preserving flipbookCols=4 and textureNearestFilter");

        // 4. VfxTextureCodec: .atex v3 RGBA8 multi-mip decode & BC7 rejection + RuinsAdventure PNG decode.
        byte[] atexRgba = MakeSyntheticAtexV3(32u, 16u, dataLayout: 0u, mipCount: 3u);
        Check(VfxTextureCodec.TryDecodeRgba8(atexRgba, "spark.atex", out VfxTextureInfo? atexInfo, out byte[] atexPixels, out _, out _) &&
              atexInfo is not null && atexInfo.Format == "atex" && atexInfo.Width == 32 && atexInfo.Height == 16 &&
              atexInfo.MipCount == 3 && atexPixels.Length == 32 * 16 * 4 && atexPixels[0] == 240 && atexPixels[3] == 255,
            "Spec 0316 R2: VfxTextureCodec decodes multi-mip .atex v3 RGBA8 Level 0 accurately");

        byte[] atexBc7 = MakeSyntheticAtexV3(32u, 32u, dataLayout: 1u, mipCount: 1u);
        Check(!VfxTextureCodec.TryInspect(atexBc7, "bc7.atex", out _, out string? bc7Err, out _) &&
              bc7Err == "UnsupportedAtexDataLayout",
            "Spec 0316 R2: VfxTextureCodec rejects BC7 .atex with UnsupportedAtexDataLayout");

        if (ruinsSrcDir is not null)
        {
            string runePng = Path.Combine(ruinsSrcDir, "assets", "vfx", "textures", "rune_spark_4x2.png");
            Check(File.Exists(runePng) &&
                  VfxTextureCodec.TryDecodeRgba8(File.ReadAllBytes(runePng), runePng, out VfxTextureInfo? pInfo, out byte[] pRgba, out _, out _) &&
                  pInfo is not null && pInfo.Width == 128 && pInfo.Height == 64 && pRgba.Length == 128 * 64 * 4,
                "Spec 0316 R2/R5: RuinsAdventure rune_spark_4x2.png decodes cleanly as 128x64 RGBA8");
        }

        // 5. End-to-end VfxPackageBuilder: PNG + catalog .atex v3 + dedup (linear vs nearest) + manual raw slot skip + mobile budget + tamper detection.
        string tmp = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_0316_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            string projDir = Path.Combine(tmp, "proj");
            string assetsDir = Path.Combine(projDir, "assets");
            string vfxDir = Path.Combine(assetsDir, "vfx");
            string texDir = Path.Combine(vfxDir, "textures");
            string cookedDir = Path.Combine(tmp, "cooked");
            string outDir = Path.Combine(tmp, "pkg_out");
            Directory.CreateDirectory(texDir);
            Directory.CreateDirectory(Path.Combine(cookedDir, "textures"));

            // Copy real PNG (or use synthetic .atex if ruins unavailable) and write .atex catalog texture.
            string atexTexGuid = "31500000-0000-4000-8000-000000000010";
            string bc7TexGuid = "31500000-0000-4000-8000-000000000011";
            string bigTexGuid = "31500000-0000-4000-8000-000000000012";
            File.WriteAllBytes(Path.Combine(texDir, "spark.atex"), MakeSyntheticAtexV3(64u, 32u, dataLayout: 0u, mipCount: 2u));
            File.WriteAllBytes(Path.Combine(cookedDir, "textures", "spark.atex"), MakeSyntheticAtexV3(64u, 32u, dataLayout: 0u, mipCount: 2u));
            File.WriteAllBytes(Path.Combine(texDir, "bad_bc7.atex"), MakeSyntheticAtexV3(32u, 32u, dataLayout: 1u, mipCount: 1u));
            File.WriteAllBytes(Path.Combine(texDir, "huge_mobile.atex"), MakeSyntheticAtexV3(1536u, 1536u, dataLayout: 0u, mipCount: 1u));
            string pngRel = "assets/vfx/textures/rune_spark_4x2.png";
            if (ruinsSrcDir is not null)
            {
                File.Copy(Path.Combine(ruinsSrcDir, "assets", "vfx", "textures", "rune_spark_4x2.png"), Path.Combine(texDir, "rune_spark_4x2.png"));
            }
            else
            {
                File.WriteAllBytes(Path.Combine(texDir, "rune_spark_4x2.png"), MakeSyntheticAtexV3(64u, 32u));
                pngRel = "assets/vfx/textures/spark.atex";
            }

            string srcCatPath = Path.Combine(assetsDir, "asset_catalog.txt");
            File.WriteAllText(srcCatPath,
                $"atlantis_asset_catalog_source_version: 1\nentry_count: 3\n" +
                $"asset: guid={atexTexGuid} type=texture root=assets path=vfx/textures/spark.atex\n" +
                $"asset: guid={bc7TexGuid} type=texture root=assets path=vfx/textures/bad_bc7.atex\n" +
                $"asset: guid={bigTexGuid} type=texture root=assets path=vfx/textures/huge_mobile.atex\n",
                new UTF8Encoding(false));
            string cookedCatPath = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(cookedCatPath,
                $"record: guid={atexTexGuid} asset_id=1 type=texture source=vfx/textures/spark.atex artifact=textures/spark.atex\n",
                new UTF8Encoding(false));

            // Effect A: uses PNG path (linear, flipbook 4x2) + same PNG path again (dedup!) + emitter with nearest=true (distinct slot!).
            VfxEffectDocument effA = VfxEffectDocument.CreateFromTemplate("fire_loop", "fx.tex.a");
            effA.Emitters[0].ProceduralShape = VfxProceduralKind.Texture;
            effA.Emitters[0].TextureAssetPath = pngRel;
            effA.Emitters[0].FlipbookCols = 4;
            effA.Emitters[0].FlipbookRows = 2;
            effA.Emitters[0].FlipbookBlend = true;
            effA.Emitters[0].SoftFadeMeters = 0.25f;
            VfxEmitterModel emA2 = effA.Emitters[0].Clone();
            emA2.Id = "nearest_layer";
            emA2.TextureNearestFilter = true;
            emA2.FlipbookCols = 3; // 128 % 3 != 0 -> FlipbookAtlasNotDivisible warning!
            emA2.FlipbookRows = 3;
            effA.Emitters.Add(emA2);
            File.WriteAllText(Path.Combine(vfxDir, "eff_a.vfx.json"), effA.Serialize(), new UTF8Encoding(false));

            // Effect B: binds catalog .atex GUID + manual raw slot 1 on a 2nd emitter (auto-slots must skip manual slot 1!).
            VfxEffectDocument effB = VfxEffectDocument.CreateFromTemplate("ribbon_trail", "fx.tex.b");
            effB.Emitters[0].ProceduralShape = VfxProceduralKind.Texture;
            effB.Emitters[0].TextureAssetGuid = atexTexGuid;
            VfxEmitterModel rawEm = VfxEmitterModel.CreatePreset("Billboard", "legacy_raw");
            rawEm.ProceduralShape = VfxProceduralKind.Texture;
            rawEm.TextureSlotIndex = 1u;
            effB.Emitters.Add(rawEm);
            File.WriteAllText(Path.Combine(vfxDir, "eff_b.vfx.json"), effB.Serialize(), new UTF8Encoding(false));

            VfxPackageBuildResult built = VfxPackageBuilder.BuildPackage(projDir, outDir, srcCatPath, cookedCatPath, targetTier: "mobile");
            Check(built.Ok && built.Manifest is not null && built.Manifest.Textures is { Count: 3 } &&
                  built.Manifest.Textures.All(static t => t.SlotIndex != 1u) &&
                  built.Warnings.Any(static w => w.Code == "FlipbookAtlasNotDivisible"),
                "Spec 0316 R2: BuildPackage stages 3 deduped textures (PNG linear, PNG nearest, cooked .atex), skips manual slot 1, and warns on non-divisible flipbook");

            VfxReleaseCheckReport isoOk = VfxPackageBuilder.VerifyIsolatedPackage(outDir, targetTier: "mobile");
            Check(isoOk.Ok && isoOk.VerifiedEffects == 2,
                "Spec 0316 R2: isolated release-check passes staged PNG + .atex package");

            // Tamper with a staged texture byte -> isolated release-check MUST fail with TextureHashMismatch!
            string stagedTex0 = Path.Combine(outDir, built.Manifest!.Textures![0].RelativeTexturePath.Replace('/', Path.DirectorySeparatorChar));
            byte[] origTex = File.ReadAllBytes(stagedTex0);
            byte[] tamperedTex = (byte[])origTex.Clone();
            tamperedTex[^1] ^= 0xFF;
            File.WriteAllBytes(stagedTex0, tamperedTex);
            VfxReleaseCheckReport isoTamper = VfxPackageBuilder.VerifyIsolatedPackage(outDir, targetTier: "mobile");
            Check(!isoTamper.Ok && isoTamper.Errors.Any(static e => e.Code == "TextureHashMismatch"),
                "Spec 0316 R2: isolated release-check rejects tampered staged texture with TextureHashMismatch");
            File.WriteAllBytes(stagedTex0, origTex);

            // Mobile budget rejection on 1536x1536 .atex (passes desktop, fails mobile).
            string mobProj = Path.Combine(tmp, "mob_proj");
            Directory.CreateDirectory(Path.Combine(mobProj, "assets", "vfx", "textures"));
            File.Copy(Path.Combine(texDir, "huge_mobile.atex"), Path.Combine(mobProj, "assets", "vfx", "textures", "huge_mobile.atex"));
            VfxEffectDocument bigEff = VfxEffectDocument.CreateFromTemplate("fire_loop", "fx.tex.big");
            bigEff.Emitters[0].ProceduralShape = VfxProceduralKind.Texture;
            bigEff.Emitters[0].TextureAssetPath = "assets/vfx/textures/huge_mobile.atex";
            File.WriteAllText(Path.Combine(mobProj, "assets", "vfx", "big.vfx.json"), bigEff.Serialize(), new UTF8Encoding(false));
            VfxDirectoryValidationResult deskBig = VfxPackageBuilder.ValidateDirectory(mobProj, targetTier: "desktop");
            VfxDirectoryValidationResult mobBig = VfxPackageBuilder.ValidateDirectory(mobProj, targetTier: "mobile");
            Check(deskBig.Ok && !mobBig.Ok && mobBig.Errors.Any(static e => e.Code == "MobileTextureBudgetExceeded"),
                "Spec 0316 R2: 1536x1536 texture passes desktop tier and fails mobile tier with MobileTextureBudgetExceeded");

            // BC7 .atex rejection during validation.
            File.Copy(Path.Combine(texDir, "bad_bc7.atex"), Path.Combine(mobProj, "assets", "vfx", "textures", "bad_bc7.atex"));
            bigEff.Emitters[0].TextureAssetPath = "assets/vfx/textures/bad_bc7.atex";
            File.WriteAllText(Path.Combine(mobProj, "assets", "vfx", "big.vfx.json"), bigEff.Serialize(), new UTF8Encoding(false));
            VfxDirectoryValidationResult bc7Res = VfxPackageBuilder.ValidateDirectory(mobProj, targetTier: "desktop");
            Check(!bc7Res.Ok && bc7Res.Errors.Any(static e => e.Code == "UnsupportedAtexDataLayout"),
                "Spec 0316 R2: BC7 .atex fails validation explicitly with UnsupportedAtexDataLayout");

            // 6. Spec 0318 R1 & R3: Atomic .avfx.textures preview sidecar emission, stale sidecar removal,
            //    error safety without clobbering prior .avfx, and EvaluateFlipbookFrame C++ parity.
            string prevDir = Path.Combine(tmp, "preview_stage");
            (bool prevOk, string? prevAvfx, string prevMsg) = VfxRuntimePreviewLauncher.WritePreviewAvfx(
                effB, prevDir, projectRoot: projDir, catalogPath: srcCatPath);
            string expectedSidecar = VfxRuntimePreviewLauncher.GetPreviewTextureSidecarPath(prevAvfx ?? "");
            Check(prevOk && prevAvfx is not null && File.Exists(prevAvfx) && File.Exists(expectedSidecar),
                $"Spec 0318 R1: WritePreviewAvfx writes both .avfx and sibling .avfx.textures sidecar ({prevMsg})");

            byte[] sidecarBytes = File.ReadAllBytes(expectedSidecar);
            Check(sidecarBytes.Length >= 32 &&
                  Encoding.ASCII.GetString(sidecarBytes, 0, 7) == "ATLVFXT" &&
                  sidecarBytes[7] == 0 &&
                  BitConverter.ToUInt32(sidecarBytes, 8) == 1u &&
                  BitConverter.ToUInt32(sidecarBytes, 12) == 1u &&
                  BitConverter.ToUInt32(sidecarBytes, 16) == 2u && // skipped legacy manual raw slot 1!
                  BitConverter.ToUInt32(sidecarBytes, 20) == 64u &&
                  BitConverter.ToUInt32(sidecarBytes, 24) == 32u &&
                  BitConverter.ToUInt32(sidecarBytes, 28) == 0u &&
                  sidecarBytes.Length == 16 + 16 + 64 * 32 * 4,
                "Spec 0318 R1: Sidecar header, skipped manual slot 2, dimensions, flags, and RGBA8 byte size match spec");

            // Failure (missing texture or BC7 .atex) must NOT clobber the previous valid .avfx!
            byte[] priorAvfxBytes = File.ReadAllBytes(prevAvfx!);
            VfxEffectDocument brokenPreview = effB.Clone();
            brokenPreview.Emitters[0].TextureAssetGuid = bc7TexGuid;
            (bool badOk, _, string badMsg) = VfxRuntimePreviewLauncher.WritePreviewAvfx(
                brokenPreview, prevDir, projectRoot: projDir, catalogPath: srcCatPath);
            Check(!badOk && badMsg.Contains("UnsupportedAtexDataLayout", StringComparison.Ordinal) &&
                  File.ReadAllBytes(prevAvfx!).SequenceEqual(priorAvfxBytes),
                "Spec 0318 R1: Failed preview texture decode rejects cleanly without overwriting prior valid .avfx");

            // Switching to untextured draft deletes stale .avfx.textures sidecar cleanly.
            VfxEffectDocument untexPreview = effB.Clone();
            untexPreview.Emitters[0].TextureAssetGuid = null;
            untexPreview.Emitters[0].TextureAssetPath = null;
            (bool untexOk, string? untexAvfx, _) = VfxRuntimePreviewLauncher.WritePreviewAvfx(
                untexPreview, prevDir, projectRoot: projDir, catalogPath: srcCatPath);
            Check(untexOk && untexAvfx == prevAvfx && !File.Exists(expectedSidecar),
                "Spec 0318 R1: Untextured preview draft deletes stale .avfx.textures sidecar");

            // RuinsAdventure crystal_pickup.vfx.json & player_trail.vfx.json preview sidecar staging.
            if (ruinsSrcDir is not null)
            {
                string ruinsPrevDir = Path.Combine(tmp, "ruins_prev");
                foreach (string fxName in new[] { "crystal_pickup.vfx.json", "player_trail.vfx.json" })
                {
                    string fxPath = Path.Combine(ruinsSrcDir, "assets", "vfx", fxName);
                    VfxEffectDocument? rDoc = VfxEffectDocument.Deserialize(File.ReadAllText(fxPath));
                    Check(rDoc is not null, $"Spec 0318 R1: Deserialize RuinsAdventure {fxName}");
                    (bool rOk, string? rAvfx, string rMsg) = VfxRuntimePreviewLauncher.WritePreviewAvfx(
                        rDoc!, ruinsPrevDir, projectRoot: ruinsSrcDir, catalogPath: Path.Combine(ruinsSrcDir, "assets", "asset_catalog.txt"));
                    string rSidecar = VfxRuntimePreviewLauncher.GetPreviewTextureSidecarPath(rAvfx ?? "");
                    Check(rOk && rAvfx is not null && File.Exists(rSidecar),
                        $"Spec 0318 R1: RuinsAdventure {fxName} emits valid .avfx.textures sidecar ({rMsg})");
                }
            }

            // EvaluateFlipbookFrame exact parity with C++ vfx_evaluator.cpp:1345-1363 + NormalizedAge/AgeSeconds fields.
            VfxEmitterModel fbEm = VfxEmitterModel.CreatePreset("Billboard", "fb");
            fbEm.FlipbookCols = 4;
            fbEm.FlipbookRows = 2; // 8 frames
            fbEm.FlipbookFps = 0.0f;
            fbEm.FlipbookBlend = false;
            Check(VfxCpuSimulator.EvaluateFlipbookFrame(fbEm, 0.0f, 0.0f) == (0, 0, 0.0f) &&
                  VfxCpuSimulator.EvaluateFlipbookFrame(fbEm, 0.5f, 0.5f) == (4, 4, 0.0f) &&
                  VfxCpuSimulator.EvaluateFlipbookFrame(fbEm, 1.0f, 1.0f) == (7, 7, 0.0f),
                "Spec 0318 R3: Lifetime-mapped discrete Flipbook matches C++ vfx_evaluator");

            fbEm.FlipbookBlend = true;
            var (bf0, bf1, bFrac) = VfxCpuSimulator.EvaluateFlipbookFrame(fbEm, 0.5f, 0.5f); // 0.5 * 7 = 3.5 -> (3, 4, 0.5)
            Check(bf0 == 3 && bf1 == 4 && MathF.Abs(bFrac - 0.5f) < 1e-5f,
                "Spec 0318 R3: Lifetime-mapped blended Flipbook computes exact frame0/frame1/blend");

            fbEm.FlipbookFps = 10.0f;
            var (ff0, ff1, fFrac) = VfxCpuSimulator.EvaluateFlipbookFrame(fbEm, 0.2f, 0.85f); // 0.85 * 10 = 8.5 -> 8%8=0, next=1, blend=0.5
            Check(ff0 == 0 && ff1 == 1 && MathF.Abs(fFrac - 0.5f) < 1e-5f,
                "Spec 0318 R3: Fixed-FPS blended Flipbook wraps cleanly across totalFrames");

            VfxTickSnapshot ageSnap = VfxCpuSimulator.EvaluateAtTick(VfxEffectDocument.CreateImpactMetal(), 10u);
            Check(ageSnap.Particles.Count > 0 && ageSnap.Particles.All(static p => p.NormalizedAge >= 0.0f && p.NormalizedAge <= 1.0f && p.AgeSeconds >= 0.0f),
                "Spec 0318 R3: VfxSimulatedParticle populates NormalizedAge and AgeSeconds");

            // 7. Spec 0319 R1-R3: VfxEditOp.TextValue proposals, mutual exclusivity, lock/idempotency, SelectiveUndo,
            //    ValidateDocumentWithProjectAssets, vfx.listAssets, and vfx.package (validate / auth-gated + jailed build / releaseCheck).
            var mcpSess = new VfxAuthoringSession
            {
                Policy = new VfxSessionPolicy { AllowAiDraftWrites = true, AllowAiDiskSave = false },
            };
            string mcpProjDir = Path.Combine(tmp, "mcp_0319_proj");
            string mcpVfxDir = Path.Combine(mcpProjDir, "assets", "vfx");
            string mcpTexDir = Path.Combine(mcpVfxDir, "textures");
            Directory.CreateDirectory(mcpTexDir);
            File.WriteAllText(Path.Combine(mcpProjDir, "atlantis.project.json"), """{"schemaVersion":1,"name":"McpVfxTest"}""", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(mcpTexDir, "spark.atex"), MakeSyntheticAtexV3(64u, 32u, dataLayout: 0u, mipCount: 2u));
            File.WriteAllBytes(Path.Combine(mcpTexDir, "bad_bc7.atex"), MakeSyntheticAtexV3(32u, 32u, dataLayout: 1u, mipCount: 1u));
            File.WriteAllBytes(Path.Combine(mcpTexDir, "huge_mob.atex"), MakeSyntheticAtexV3(1536u, 1536u, dataLayout: 0u, mipCount: 1u));
            string mcpMeshGuid = "31900000-0000-4000-8000-000000000001";
            string mcpTexGuid = "31900000-0000-4000-8000-000000000002";
            string mcpCatPath = Path.Combine(mcpProjDir, "assets", "asset_catalog.txt");
            File.WriteAllText(mcpCatPath,
                $"atlantis_asset_catalog_source_version: 1\nentry_count: 2\n" +
                $"asset: guid={mcpMeshGuid} type=mesh root=assets path=meshes/shard.mesh\n" +
                $"asset: guid={mcpTexGuid} type=texture root=assets path=vfx/textures/spark.atex\n",
                new UTF8Encoding(false));

            VfxEffectDocument mcpDoc = VfxEffectDocument.CreateFromTemplate("fire_loop", "fx.mcp.demo");
            string mcpDocPath = Path.Combine(mcpVfxDir, "fx_demo.vfx.json");
            File.WriteAllText(mcpDocPath, mcpDoc.Serialize(true), new UTF8Encoding(false));
            mcpSess.OpenFile(mcpDocPath);
            string mcpEmId = mcpDoc.Emitters[0].Id;

            // Ambiguous simultaneous path + GUID rejected.
            VfxOperationResult ambig = mcpSess.Propose(mcpDoc.Id, 1, "req-ambig",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/spark.atex"),
                 new("set", mcpEmId, "textureAssetGuid", 0.0, mcpTexGuid)],
                VfxActorKind.Agent);
            Check(!ambig.Ok && ambig.ErrorCode == "AmbiguousTextureBinding",
                "Spec 0319 R1: Propose rejects simultaneous non-empty textureAssetPath + textureAssetGuid");

            // Propose path + Flipbook + proceduralShape atomically, then test idempotency conflict on different TextValue.
            VfxOperationResult pPath = mcpSess.Propose(mcpDoc.Id, 1, "req-tex-1",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/spark.atex"),
                 new("set", mcpEmId, "proceduralShape", 0.0),
                 new("set", mcpEmId, "flipbookCols", 4.0),
                 new("set", mcpEmId, "flipbookRows", 2.0)],
                VfxActorKind.Agent);
            Check(pPath.Ok && pPath.Proposal is not null, "Spec 0319 R1: Propose accepts VfxEditOp.TextValue with Flipbook ops");
            VfxOperationResult pConflict = mcpSess.Propose(mcpDoc.Id, 1, "req-tex-1",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/huge_mob.atex")],
                VfxActorKind.Agent);
            Check(!pConflict.Ok && pConflict.ErrorCode == "RequestIdConflict",
                "Spec 0319 R1: RequestId digest includes TextValue and rejects conflicting reuse");

            VfxOperationResult rPath = mcpSess.Review(mcpDoc.Id, pPath.Proposal!.ProposalId, accept: true, VfxActorKind.Agent);
            Check(rPath.Ok && rPath.CurrentRevision == 2, "Spec 0319 R1: Accepting text-op proposal advances to rev 2");

            // Switching to textureAssetGuid auto-clears textureAssetPath; SelectiveUndo restores textureAssetPath losslessly!
            VfxOperationResult pGuid = mcpSess.Propose(mcpDoc.Id, 2, "req-tex-2",
                [new("set", mcpEmId, "textureAssetGuid", 0.0, mcpTexGuid)],
                VfxActorKind.Agent);
            Check(pGuid.Ok && pGuid.Proposal is not null, "Spec 0319 R1: Propose switching to textureAssetGuid succeeds");
            VfxOperationResult rGuid = mcpSess.Review(mcpDoc.Id, pGuid.Proposal!.ProposalId, accept: true, VfxActorKind.Agent);
            Check(rGuid.Ok && rGuid.Transaction is not null &&
                  mcpSess.TryGetDocument(mcpDoc.Id, out VfxEffectDocument afterGuidDoc, out _, out _, out _) &&
                  afterGuidDoc.FindEmitter(mcpEmId)!.TextureAssetPath is null &&
                  afterGuidDoc.FindEmitter(mcpEmId)!.TextureAssetGuid == mcpTexGuid,
                "Spec 0319 R1: Switching to textureAssetGuid atomically clears prior textureAssetPath");

            VfxOperationResult selBack = mcpSess.SelectiveUndo(mcpDoc.Id, rGuid.Transaction!.TransactionId, VfxSelectiveUndoPolicy.AbortOnOverlap, VfxActorKind.Agent);
            Check(selBack.Ok &&
                  mcpSess.TryGetDocument(mcpDoc.Id, out VfxEffectDocument restoredPathDoc, out _, out _, out _) &&
                  restoredPathDoc.FindEmitter(mcpEmId)!.TextureAssetPath == "assets/vfx/textures/spark.atex" &&
                  restoredPathDoc.FindEmitter(mcpEmId)!.TextureAssetGuid is null,
                "Spec 0319 R1: SelectiveUndo restores prior textureAssetPath and clears textureAssetGuid losslessly");

            // ValidateDocumentWithProjectAssets passes on valid 64x32 .atex, rejects BC7 and 1536x1536 on mobile.
            VfxOperationResult valOk = mcpSess.ValidateDocumentWithProjectAssets(mcpDoc.Id, mcpProjDir, mcpCatPath, "mobile");
            Check(valOk.Ok, "Spec 0319 R1: ValidateDocumentWithProjectAssets passes valid 64x32 .atex on mobile");

            VfxOperationResult pBc7 = mcpSess.CommitDirectEdit(mcpDoc.Id, valOk.CurrentRevision, "req-bc7",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/bad_bc7.atex")], VfxActorKind.Agent);
            Check(pBc7.Ok, "Commit BC7 texture path for project validation test");
            VfxOperationResult valBc7 = mcpSess.ValidateDocumentWithProjectAssets(mcpDoc.Id, mcpProjDir, mcpCatPath, "desktop");
            Check(!valBc7.Ok && valBc7.Diagnostics is not null && valBc7.Diagnostics.Any(static d => d.Code == "UnsupportedAtexDataLayout"),
                "Spec 0319 R1: ValidateDocumentWithProjectAssets rejects BC7 .atex with UnsupportedAtexDataLayout");

            VfxOperationResult pHuge = mcpSess.CommitDirectEdit(mcpDoc.Id, valBc7.CurrentRevision, "req-huge",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/huge_mob.atex")], VfxActorKind.Agent);
            Check(pHuge.Ok, "Commit 1536x1536 texture path for mobile budget validation test");
            VfxOperationResult valMobHuge = mcpSess.ValidateDocumentWithProjectAssets(mcpDoc.Id, mcpProjDir, mcpCatPath, "mobile");
            Check(!valMobHuge.Ok && valMobHuge.Diagnostics is not null && valMobHuge.Diagnostics.Any(static d => d.Code == "MobileTextureBudgetExceeded"),
                "Spec 0319 R1: ValidateDocumentWithProjectAssets rejects 1536x1536 texture on mobile tier");

            // Restore valid texture path and test VfxAuthoringServer wire methods (vfx.listAssets, vfx.package, enriched describe/preview).
            Check(mcpSess.CommitDirectEdit(mcpDoc.Id, valMobHuge.CurrentRevision, "req-fix",
                [new("set", mcpEmId, "textureAssetPath", 0.0, "assets/vfx/textures/spark.atex")], VfxActorKind.Agent).Ok,
                "Restore valid spark.atex binding");
            using var mcpServer = new VfxAuthoringServer(mcpSess, projectRoot: mcpProjDir, catalogPath: mcpCatPath);
            using var mcpClient = new VfxAuthoringClient(mcpServer.Discovery);

            using (var descJson = JsonDocument.Parse(mcpClient.CallRaw("vfx.describe")))
            {
                JsonElement em0 = descJson.RootElement.GetProperty("emitters")[0];
                Check(descJson.RootElement.GetProperty("ok").GetBoolean() &&
                      descJson.RootElement.GetProperty("availableTemplates").GetArrayLength() == 11 &&
                      em0.GetProperty("textureAssetPath").GetString() == "assets/vfx/textures/spark.atex" &&
                      em0.GetProperty("flipbookCols").GetInt32() == 4,
                    "Spec 0319 R1: vfx.describe exposes enriched texture/flipbook emitter fields and 11 templates");
            }
            using (var assetsJson = JsonDocument.Parse(mcpClient.CallRaw("vfx.listAssets")))
            {
                JsonElement root = assetsJson.RootElement;
                Check(root.GetProperty("ok").GetBoolean() &&
                      root.GetProperty("meshes").GetArrayLength() == 1 &&
                      root.GetProperty("textures").EnumerateArray().Any(static t => t.GetProperty("valid").GetBoolean() && t.GetProperty("relativePath").GetString() == "assets/vfx/textures/spark.atex") &&
                      root.GetProperty("textures").EnumerateArray().Any(static t => !t.GetProperty("valid").GetBoolean() && t.GetProperty("errorCode").GetString() == "UnsupportedAtexDataLayout"),
                    "Spec 0319 R2: vfx.listAssets discovers valid textures, invalid BC7 .atex, and catalog meshes");
            }
            using (var pkgDenied = JsonDocument.Parse(mcpClient.CallRaw("vfx.package", w => w.WriteString("action", "build"))))
            {
                Check(!pkgDenied.RootElement.GetProperty("ok").GetBoolean() &&
                      pkgDenied.RootElement.GetProperty("errorCode").GetString() == "SaveNotAuthorized",
                    "Spec 0319 R3: vfx.package build blocked with SaveNotAuthorized when AllowAiDiskSave=false");
            }
            mcpSess.Policy.AllowAiDiskSave = true;
            Check(mcpSess.Save(mcpDoc.Id, null, VfxActorKind.Agent).Ok, "Save updated fx_demo.vfx.json before package build");
            using (var pkgEscape = JsonDocument.Parse(mcpClient.CallRaw("vfx.package", w => { w.WriteString("action", "build"); w.WriteString("outputDir", "../outside_pkg"); })))
            {
                Check(!pkgEscape.RootElement.GetProperty("ok").GetBoolean() &&
                      pkgEscape.RootElement.GetProperty("errorCode").GetString() == "InvalidPath",
                    "Spec 0319 R3: vfx.package build rejects path escape outside projectRoot");
            }
            using (var pkgBuilt = JsonDocument.Parse(mcpClient.CallRaw("vfx.package", w => { w.WriteString("action", "build"); w.WriteString("outputDir", "cooked/mcp_pkg"); w.WriteString("targetTier", "mobile"); })))
            {
                Check(pkgBuilt.RootElement.GetProperty("ok").GetBoolean() &&
                      pkgBuilt.RootElement.GetProperty("manifest").GetProperty("textures").GetArrayLength() == 1,
                    "Spec 0319 R3: vfx.package build packages project VFX + textures cleanly inside projectRoot");
            }
            using (var pkgCheck = JsonDocument.Parse(mcpClient.CallRaw("vfx.package", w => { w.WriteString("action", "releaseCheck"); w.WriteString("packageDir", "cooked/mcp_pkg"); w.WriteString("targetTier", "mobile"); })))
            {
                Check(pkgCheck.RootElement.GetProperty("ok").GetBoolean() &&
                      pkgCheck.RootElement.GetProperty("verifiedEffects").GetInt32() == 1,
                    "Spec 0319 R3: vfx.package releaseCheck verifies isolated built package");
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    private static string? FindRepoRuinsAdventureDir()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? dir = new(start);
            for (int i = 0; dir is not null && i < 10; ++i, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "examples", "csharp", "RuinsAdventure");
                if (Directory.Exists(Path.Combine(candidate, "assets", "vfx"))) return candidate;
            }
        }
        return null;
    }

    private static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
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
