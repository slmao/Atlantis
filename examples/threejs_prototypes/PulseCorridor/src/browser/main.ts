// Interactive Three.js browser player resolving resources from manifest with fixed-timestep accumulator (Spec 0368 / Spec 0372 M6 & m4).
import * as THREE from "three";
import { GLTFLoader } from "three/examples/jsm/loaders/GLTFLoader.js";
import {
  BehaviorIrRuntime,
  type BehaviorIrDocument,
  type BehaviorScheduleDocument,
} from "../../../shared/behavior_ir_runtime.ts";

interface ManifestLite {
  scene: { gltfPath: string };
  rules: { schedulePath: string };
  behaviorIr: string;
  entityBindings: Array<{ nodeName: string; entityGuid: string }>;
}

async function boot(): Promise<void> {
  const manifest = await fetch("./prototype.manifest.json").then((r) => r.json() as Promise<ManifestLite>);
  const [ir, sched, gltfResp] = await Promise.all([
    fetch(`./${manifest.behaviorIr}`).then((r) => r.json() as Promise<BehaviorIrDocument>),
    fetch(`./${manifest.rules.schedulePath}`).then((r) => r.json() as Promise<BehaviorScheduleDocument>),
    new GLTFLoader().loadAsync(`./${manifest.scene.gltfPath}`),
  ]);

  const renderer = new THREE.WebGLRenderer({ antialias: true });
  renderer.setSize(window.innerWidth, window.innerHeight);
  document.body.appendChild(renderer.domElement);

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x09111e);
  scene.add(gltfResp.scene);
  scene.add(new THREE.AmbientLight(0x64748b, 0.85));
  const dir = new THREE.DirectionalLight(0xf5f9ff, 2.8);
  dir.position.set(12, 18, 10);
  scene.add(dir);
  scene.updateMatrixWorld(true);

  const worldPos: Record<string, [number, number, number]> = {};
  const v = new THREE.Vector3();
  for (const b of manifest.entityBindings) {
    const obj = scene.getObjectByName(b.nodeName);
    if (obj) {
      obj.getWorldPosition(v);
      worldPos[b.entityGuid.toLowerCase()] = [v.x, v.y, v.z];
    }
  }

  const camera = new THREE.PerspectiveCamera(58, window.innerWidth / window.innerHeight, 0.5, 120);
  camera.position.set(1, 15, 17);
  camera.lookAt(0, 0, 0);

  const runtime = new BehaviorIrRuntime(ir, sched, worldPos, "NoOp");
  const actorGeo = new THREE.BoxGeometry(0.75, 0.75, 0.75);
  const actorMat = new THREE.MeshStandardMaterial({ color: 0xf97316, emissive: 0x7c2d12 });
  const actorMeshes = new Map<string, THREE.Mesh>();
  const actionQueue: string[] = [];

  document.getElementById("btn-left")?.addEventListener("click", () => { actionQueue.push("pulse_left"); });
  document.getElementById("btn-right")?.addEventListener("click", () => { actionQueue.push("pulse_right"); });
  window.addEventListener("keydown", (e) => {
    for (const a of ir.actions) {
      if (e.key === a.keyHint) actionQueue.push(a.id);
    }
  });

  // Refresh-rate-independent fixed-timestep accumulator capped against spiral-of-death catch-up (Spec 0372 M6).
  const fixedStepMs = 1000 / Math.max(1, ir.tickRateHz);
  const maxStepsPerFrame = 6;
  let lastTs: number | null = null;
  let accumMs = 0;

  const statsEl = document.getElementById("stats");
  const animate = (nowMs: number): void => {
    if (lastTs === null) lastTs = nowMs;
    const frameDt = Math.min(100, Math.max(0, nowMs - lastTs));
    lastTs = nowMs;
    accumMs += frameDt;

    let steps = 0;
    while (accumMs >= fixedStepMs && steps < maxStepsPerFrame && runtime.tick < ir.totalTicks) {
      const nextAction = actionQueue.length > 0 ? actionQueue.shift() : undefined;
      runtime.stepTick(nextAction);
      accumMs -= fixedStepMs;
      steps += 1;
    }
    if (steps === maxStepsPerFrame && accumMs > fixedStepMs) accumMs = fixedStepMs;

    for (const a of runtime.actors) {
      let mesh = actorMeshes.get(a.itemId);
      if (a.active && !mesh) {
        mesh = new THREE.Mesh(actorGeo, actorMat);
        scene.add(mesh);
        actorMeshes.set(a.itemId, mesh);
      }
      if (mesh) {
        mesh.visible = a.active;
        mesh.position.set(a.x, a.y, a.z);
      }
    }
    if (statsEl) {
      const vars = runtime.variables;
      statsEl.textContent = `tick=${runtime.tick}/${ir.totalTicks} cleared=${vars.cleared} breached=${vars.breached} score=${vars.score} integrity=${vars.integrity}`;
    }
    renderer.render(scene, camera);
    requestAnimationFrame(animate);
  };
  requestAnimationFrame(animate);
}

void boot();
