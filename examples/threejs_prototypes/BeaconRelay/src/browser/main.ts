// Interactive Three.js browser renderer resolving resources from manifest with fixed-timestep accumulator (Spec 0367 / Spec 0372 M6 & m4).
import * as THREE from "three";
import { GLTFLoader } from "three/examples/jsm/loaders/GLTFLoader.js";
import { BeaconRelaySimulation, type ScenePositions, type ScheduleDoc } from "../sim/simulation.ts";

interface ManifestLite {
  tickRateHz: number;
  totalTicks: number;
  scene: { gltfPath: string };
  rules: { schedulePath: string };
}

async function boot(): Promise<void> {
  const manifest = await fetch("./prototype.manifest.json").then((r) => r.json() as Promise<ManifestLite>);
  const [sched, gltfResp] = await Promise.all([
    fetch(`./${manifest.rules.schedulePath}`).then((r) => r.json() as Promise<ScheduleDoc>),
    new GLTFLoader().loadAsync(`./${manifest.scene.gltfPath}`),
  ]);

  const renderer = new THREE.WebGLRenderer({ antialias: true });
  renderer.setSize(window.innerWidth, window.innerHeight);
  document.body.appendChild(renderer.domElement);

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x0d1320);
  scene.add(gltfResp.scene);
  scene.add(new THREE.AmbientLight(0x64748b, 0.8));
  const dir = new THREE.DirectionalLight(0xf5f9ff, 2.8);
  dir.position.set(12, 18, 10);
  scene.add(dir);
  scene.updateMatrixWorld(true);

  const worldPos = (name: string): [number, number, number] => {
    const obj = scene.getObjectByName(name);
    const v = new THREE.Vector3();
    obj?.getWorldPosition(v);
    return [v.x, v.y, v.z];
  };

  const positions: ScenePositions = {
    beaconCore: worldPos("beacon_core"),
    shieldNorth: worldPos("shield_tower_north"),
    shieldSouth: worldPos("shield_tower_south"),
    pylonNorth: worldPos("booster_pylon_north"),
    pylonSouth: worldPos("booster_pylon_south"),
  };

  const camera = new THREE.PerspectiveCamera(60, window.innerWidth / window.innerHeight, 0.5, 120);
  camera.position.set(0, 16, 18);
  camera.lookAt(0, 0, 0);

  const sim = new BeaconRelaySimulation(sched, positions, "NoOp");
  const droneGeo = new THREE.BoxGeometry(0.7, 0.7, 0.7);
  const droneMat = new THREE.MeshStandardMaterial({ color: 0xf43f5e, emissive: 0x7f1d1d });
  const droneMeshes = new Map<string, THREE.Mesh>();
  const channelQueue: Array<"north" | "south"> = [];

  document.getElementById("btn-north")?.addEventListener("click", () => { channelQueue.push("north"); });
  document.getElementById("btn-south")?.addEventListener("click", () => { channelQueue.push("south"); });
  window.addEventListener("keydown", (e) => {
    if (e.key === "1") channelQueue.push("north");
    if (e.key === "2") channelQueue.push("south");
  });

  const fixedStepMs = 1000 / Math.max(1, manifest.tickRateHz);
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
    while (accumMs >= fixedStepMs && steps < maxStepsPerFrame && sim.tick < manifest.totalTicks) {
      const ch = channelQueue.length > 0 ? channelQueue.shift() : undefined;
      sim.stepTick(ch);
      accumMs -= fixedStepMs;
      steps += 1;
    }
    if (steps === maxStepsPerFrame && accumMs > fixedStepMs) accumMs = fixedStepMs;

    for (const d of sim.drones) {
      let mesh = droneMeshes.get(d.itemId);
      if (d.active && !mesh) {
        mesh = new THREE.Mesh(droneGeo, droneMat);
        scene.add(mesh);
        droneMeshes.set(d.itemId, mesh);
      }
      if (mesh) {
        mesh.visible = d.active;
        mesh.position.set(d.x, 0.6, d.z);
      }
    }
    if (statsEl) {
      statsEl.textContent = `tick=${sim.tick}/${manifest.totalTicks} cleared=${sim.cleared} breached=${sim.breached} score=${sim.score} core=${sim.coreIntegrity}`;
    }
    renderer.render(scene, camera);
    requestAnimationFrame(animate);
  };
  requestAnimationFrame(animate);
}

void boot();
