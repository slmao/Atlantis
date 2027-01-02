// Browser interactive HarborRush preview with InstancedMesh rendering (up to 3,000 ships), Pause/Restart & HUD (Spec 0376 R1/R4).
import * as THREE from "three";
import { buildHarborRushPrototype } from "./prototype.js";
import { BehaviorIrRuntime, advanceFixedStepClock, resolveGltfWorldTransformsByGuid, type FixedStepClockState } from "./sdk/behavior_ir_v2.js";
import { serializeThreeSceneToGltf } from "./sdk/gltf_serialize.js";

const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(window.innerWidth, window.innerHeight);
document.body.appendChild(renderer.domElement);

const built = buildHarborRushPrototype();
const { prototype, scene, camera, skiffMesh, bargeMesh, workloads } = built;
skiffMesh.visible = false;
bargeMesh.visible = false;

const maxInst = 3000;
const skiffInst = new THREE.InstancedMesh(skiffMesh.geometry, skiffMesh.material, maxInst);
const bargeInst = new THREE.InstancedMesh(bargeMesh.geometry, bargeMesh.material, maxInst);
skiffInst.count = 0;
bargeInst.count = 0;
skiffInst.frustumCulled = false;
bargeInst.frustumCulled = false;
scene.add(skiffInst, bargeInst);

const ser = serializeThreeSceneToGltf(scene);
const bindings = [
  { nodeName: "harbor_core", entityGuid: "37600000-0000-4000-8000-000000000201" },
  { nodeName: "pier_beacon", entityGuid: "37600000-0000-4000-8000-000000000202" },
  { nodeName: "sentry_north", entityGuid: "37600000-0000-4000-8000-000000000203" },
  { nodeName: "sentry_south", entityGuid: "37600000-0000-4000-8000-000000000204" },
  { nodeName: "barrage_node_north", entityGuid: "37600000-0000-4000-8000-000000000301" },
  { nodeName: "barrage_node_south", entityGuid: "37600000-0000-4000-8000-000000000302" },
  { nodeName: "breach_zone", entityGuid: "37600000-0000-4000-8000-000000000401" },
  { nodeName: "channel_bonus_buoy", entityGuid: "37600000-0000-4000-8000-000000000402" },
];
const { positions, matrices } = resolveGltfWorldTransformsByGuid(ser.gltf as { nodes?: Array<Record<string, unknown>> }, bindings);

const params = new URLSearchParams(window.location.search);
let activeWorkload = params.get("workload") ?? "baseline";
if (!(activeWorkload in workloads)) activeWorkload = "baseline";
const policy = params.get("policy") ?? "SweepAlt";

const workloadSel = document.getElementById("workloadSel") as HTMLSelectElement | null;
if (workloadSel) workloadSel.value = activeWorkload;
const statsEl = document.getElementById("stats");
const badgeEl = document.getElementById("stateBadge");

const irDoc = prototype.getRules()!.behavior;
const recordDigests = params.get("trace") === "1";
let rt = new BehaviorIrRuntime(irDoc, workloads[activeWorkload], positions, policy, {
  worldMatrices: matrices,
  interactiveMode: policy === "Interactive",
  recordTickDigests: recordDigests,
});
const pendingActions: string[] = [];
const dummy = new THREE.Object3D();
const fixedStepMs = 1000 / 60;
const clock: FixedStepClockState = { lastTs: null, accumMs: 0 };

function restart(workloadKey: string): void {
  activeWorkload = workloadKey;
  pendingActions.length = 0;
  clock.lastTs = null;
  clock.accumMs = 0;
  rt = new BehaviorIrRuntime(irDoc, workloads[activeWorkload], positions, policy, {
    worldMatrices: matrices,
    interactiveMode: policy === "Interactive",
    recordTickDigests: recordDigests,
  });
}

document.getElementById("btnPause")?.addEventListener("click", () => { rt.paused = !rt.paused; });
document.getElementById("btnRestart")?.addEventListener("click", () => restart(activeWorkload));
document.getElementById("btnNorth")?.addEventListener("click", () => pendingActions.push("barrage_north"));
document.getElementById("btnSouth")?.addEventListener("click", () => pendingActions.push("barrage_south"));
workloadSel?.addEventListener("change", () => restart(workloadSel.value));
window.addEventListener("keydown", (e) => {
  const k = e.key.toLowerCase();
  if (k === "p") rt.paused = !rt.paused;
  else if (k === "r") restart(activeWorkload);
  else if (k === "1" || k === "q") pendingActions.push("barrage_north");
  else if (k === "2" || k === "e") pendingActions.push("barrage_south");
});

function syncInstances(): { active: number; skiffs: number; barges: number } {
  let sc = 0, bc = 0;
  for (const a of rt.actors) {
    if (!a.active) continue;
    dummy.position.set(a.x, a.y, a.z);
    dummy.rotation.set(0, 0, 0);
    dummy.scale.set(1, 1, 1);
    dummy.updateMatrix();
    if (a.kind === "barge" && bc < maxInst) bargeInst.setMatrixAt(bc++, dummy.matrix);
    else if (sc < maxInst) skiffInst.setMatrixAt(sc++, dummy.matrix);
  }
  skiffInst.count = sc;
  bargeInst.count = bc;
  skiffInst.instanceMatrix.needsUpdate = true;
  bargeInst.instanceMatrix.needsUpdate = true;
  return { active: sc + bc, skiffs: sc, barges: bc };
}

function frame(ts: number): void {
  const steps = advanceFixedStepClock(clock, ts, fixedStepMs, rt.paused, 8);
  for (let i = 0; i < steps && rt.tick < rt.ir.totalTicks && !rt.paused; ++i) {
    const manual = pendingActions.shift();
    rt.stepTick(manual);
  }
  const counts = syncInstances();
  const v = rt.variables;
  const st = rt.paused ? "PAUSED" : v.integrity <= 0 ? "DEFEAT" : rt.tick >= rt.ir.totalTicks ? "VICTORY" : "PLAYING";
  if (badgeEl) badgeEl.textContent = `[${st}]`;
  if (statsEl) statsEl.textContent = `wl=${activeWorkload} t=${rt.tick}/${rt.ir.totalTicks} act=${counts.active} score=${v.score} cleared=${v.cleared} breached=${v.breached} hp=${v.integrity}`;
  (window as unknown as Record<string, unknown>).__HARBOR_RUSH__ = {
    tick: rt.tick,
    workload: activeWorkload,
    state: st,
    active: counts.active,
    variables: { ...v },
    digestRecorded: rt.recordTickDigests,
    rollingDigest: rt.recordTickDigests ? rt.rollingDigest : null,
  };
  renderer.render(scene, camera);
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
