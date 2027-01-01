// Browser preview entry point decoupled from offline exportBundle() (Spec 0375 R1).
import * as THREE from "three";
import { buildStarterPrototype } from "./prototype.js";

const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(window.innerWidth, window.innerHeight);
document.body.appendChild(renderer.domElement);

const { prototype, scene, camera } = buildStarterPrototype();
const statsEl = document.getElementById("stats");
prototype.play({
  renderer,
  scene,
  camera,
  policy: "SweepAlt",
  onTick: (rt) => {
    if (statsEl) {
      const v = rt.variables;
      statsEl.textContent = `t=${rt.tick}/${rt.ir.totalTicks} score=${v.score} cleared=${v.cleared} breached=${v.breached} bonus=${v.bonusCrossed}`;
    }
  },
});
