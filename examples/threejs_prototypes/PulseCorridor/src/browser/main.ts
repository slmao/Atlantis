// Interactive Three.js browser player driven directly by declarative behavior_ir.json + shared BehaviorIrRuntime (Spec 0368 R4).
import * as THREE from "three";
import { GLTFLoader } from "three/examples/jsm/loaders/GLTFLoader.js";
import {
  BehaviorIrRuntime,
  type BehaviorIrDocument,
  type BehaviorScheduleDocument,
} from "../../../shared/behavior_ir_runtime.ts";

interface ManifestLite {
  entityBindings: Array<{ nodeName: string; entityGuid: string }>;
}

async function boot(): Promise<void> {
  const [manifest, ir, sched, gltfResp] = await Promise.all([
    fetch("./prototype.manifest.json").then((r) => r.json() as Promise<ManifestLite>),
    fetch("./gameplay/behavior/behavior_ir.json").then((r) => r.json() as Promise<BehaviorIrDocument>),
    fetch("./gameplay/schedules/baseline.schedule.json").then((r) => r.json() as Promise<BehaviorScheduleDocument>),
    new GLTFLoader().loadAsync("./assets/pulse_corridor.gltf"),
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
  let pendingAction: string | undefined;

  document.getElementById("btn-left")?.addEventListener("click", () => { pendingAction = "pulse_left"; });
  document.getElementById("btn-right")?.addEventListener("click", () => { pendingAction = "pulse_right"; });
  window.addEventListener("keydown", (e) => {
    for (const a of ir.actions) {
      if (e.key === a.keyHint) pendingAction = a.id;
    }
  });

  const statsEl = document.getElementById("stats");
  const animate = (): void => {
    if (runtime.tick < ir.totalTicks) {
      runtime.stepTick(pendingAction);
      pendingAction = undefined;
    }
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
