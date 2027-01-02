// Interactive browser Three.js preview for Tidegate driven by GridActionRuntime (atlantis.behavior_ir/3, Spec 0394 M3).
import * as THREE from "three";
import { buildTidegatePrototype } from "./prototype.js";
import { advanceFixedStepClock, type BehaviorInputEvent, type FixedStepClockState } from "./sdk/behavior_ir_v2.js";
import { GridActionRuntime, type GridDirNum } from "./sdk/grid_action_v3.js";

const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(window.innerWidth, window.innerHeight);
document.body.appendChild(renderer.domElement);

const built = buildTidegatePrototype();
const { scene, camera, behavior, templates } = built;
Object.values(templates).forEach((t) => { t.visible = false; });

const rt = new GridActionRuntime(behavior, false);
const sortedEnemyTypeNames = Object.keys(behavior.enemyTypes).sort();
const totalWaves = behavior.waveDirector.waves.length;

function toWorld(xUnits: number, yUnits: number): [number, number, number] {
  const g = behavior.grid;
  return [
    g.originWorld[0] + (xUnits / g.unitsPerCell) * g.cellSize,
    g.originWorld[1],
    g.originWorld[2] + (yUnits / g.unitsPerCell) * g.cellSize,
  ];
}

function dirToYaw(d: GridDirNum): number {
  return d === 2 ? 0 : d === 1 ? Math.PI * 0.5 : d === 0 ? Math.PI : -Math.PI * 0.5;
}

const playerMesh = new THREE.Mesh(templates.player.geometry, templates.player.material);
scene.add(playerMesh);

const enemyPool = Array.from({ length: 16 }, () => ({
  scout: new THREE.Mesh(templates.scout.geometry, templates.scout.material),
  heavy: new THREE.Mesh(templates.heavy.geometry, templates.heavy.material),
}));
enemyPool.forEach((p) => { p.scout.visible = false; p.heavy.visible = false; scene.add(p.scout, p.heavy); });

const projPool = Array.from({ length: 64 }, () => ({
  player: new THREE.Mesh(templates.playerShell.geometry, templates.playerShell.material),
  enemy: new THREE.Mesh(templates.enemyShell.geometry, templates.enemyShell.material),
}));
projPool.forEach((p) => { p.player.visible = false; p.enemy.visible = false; scene.add(p.player, p.enemy); });

const wallNodes = behavior.grid.destructibleWalls.map((w, i) => scene.getObjectByName(w.id ? `grid_wall_${w.id}` : `grid_wall_${i}`));
const beaconNode = scene.getObjectByName("grid_core_beacon");

const liveQueue: BehaviorInputEvent[] = [];
const keyMap: Record<string, string> = {
  w: "moveN", arrowup: "moveN", d: "moveE", arrowright: "moveE",
  s: "moveS", arrowdown: "moveS", a: "moveW", arrowleft: "moveW",
  " ": "fire", p: "pause", r: "restart", escape: "exit",
};
const downKeys = new Set<string>();
window.addEventListener("keydown", (e) => {
  const act = keyMap[e.key.toLowerCase()];
  if (!act || downKeys.has(act)) return;
  downKeys.add(act);
  liveQueue.push({ tick: rt.tick + 1, sequence: liveQueue.length, actionId: act, value: 1, phase: "press" });
});
window.addEventListener("keyup", (e) => {
  const act = keyMap[e.key.toLowerCase()];
  if (!act) return;
  downKeys.delete(act);
  liveQueue.push({ tick: rt.tick + 1, sequence: liveQueue.length, actionId: act, value: 0, phase: "release" });
});
document.getElementById("btnPause")?.addEventListener("click", () => rt.tryTogglePause());
document.getElementById("btnRestart")?.addEventListener("click", () => rt.tryRequestRestart(true));

const statsEl = document.getElementById("stats");
const badgeEl = document.getElementById("stateBadge");
const clock: FixedStepClockState = { lastTs: null, accumMs: 0 };

function syncScene(): void {
  const [px, py, pz] = toWorld(rt.playerX, rt.playerY);
  playerMesh.visible = rt.playerAlive && (rt.playerInvulnTicks === 0 || Math.floor(rt.tick / 4) % 2 === 0);
  playerMesh.position.set(px, py + 0.25, pz);
  playerMesh.rotation.set(0, dirToYaw(rt.playerDir), 0);

  for (let i = 0; i < wallNodes.length; ++i) {
    if (wallNodes[i]) wallNodes[i]!.visible = rt.wallHp[i] > 0;
  }
  if (beaconNode) beaconNode.rotation.y = rt.tick * 0.08;

  for (let i = 0; i < enemyPool.length; ++i) {
    const e = rt.enemies[i];
    const slot = enemyPool[i];
    if (e && e.active) {
      const [ex, ey, ez] = toWorld(e.x, e.y);
      const isHeavy = sortedEnemyTypeNames[e.typeIndex] === "heavy";
      slot.scout.visible = !isHeavy;
      slot.heavy.visible = isHeavy;
      const m = isHeavy ? slot.heavy : slot.scout;
      m.position.set(ex, ey + 0.25, ez);
      m.rotation.set(0, dirToYaw(e.dir), 0);
    } else {
      slot.scout.visible = false;
      slot.heavy.visible = false;
    }
  }

  for (let i = 0; i < projPool.length; ++i) {
    const p = rt.projectiles[i];
    const slot = projPool[i];
    if (p && p.active) {
      const [sx, sy, sz] = toWorld(p.x, p.y);
      slot.player.visible = p.isPlayer;
      slot.enemy.visible = !p.isPlayer;
      const m = p.isPlayer ? slot.player : slot.enemy;
      m.position.set(sx, sy + 0.30, sz);
      m.rotation.set(0, dirToYaw(p.dir), 0);
    } else {
      slot.player.visible = false;
      slot.enemy.visible = false;
    }
  }
}

function frame(ts: number): void {
  const steps = advanceFixedStepClock(clock, ts, 1000 / 60, rt.lifecycle === "Paused", 8);
  for (let i = 0; i < steps && !rt.isTerminal; ++i) {
    const batch = liveQueue.splice(0, liveQueue.length);
    rt.stepTick(batch);
  }
  syncScene();
  if (badgeEl) badgeEl.textContent = `[${rt.lifecycle.toUpperCase()}]`;
  const waveOne = Math.min(totalWaves, rt.waveIndex + 1);
  if (statsEl) statsEl.textContent = `W${waveOne}/${totalWaves} T=${rt.tick} CORE=${rt.coreHp} LIVES=${rt.playerReserveLives} KILLS=${rt.kills} WALLS=${rt.wallsBroken} SCORE=${rt.score}`;
  renderer.render(scene, camera);
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
