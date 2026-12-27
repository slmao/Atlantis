import * as THREE from "three";
import {
  DEFAULT_SEED,
  parseComponents,
  parseProtection,
  parseReplayPressTicks,
  parseSceneLayout,
  parseWavesStrict,
} from "../game/level.ts";
import { TidefrontSimulation } from "../game/simulation.ts";

// Real browser WebGL entry loading current candidate waves/scene and driving TidefrontSimulation (Major 03).
declare global {
  interface Window {
    __TIDEFRONT_TIMING__?: {
      done: boolean;
      frames: number;
      completedTicks: number;
      spawnEvents: number;
      p50Ms: number;
      p95Ms: number;
      webglRenderer: string;
    };
  }
}

export async function startBrowserTimingPreview(): Promise<void> {
  const [layoutTxt, compTxt, wavesTxt, protTxt, replayTxt] = await Promise.all([
    fetch("./data/scene_layout.json").then((r) => r.text()),
    fetch("./data/components.json").then((r) => r.text()),
    fetch("./data/waves.json").then((r) => r.text()),
    fetch("./data/protection.json").then((r) => r.text()),
    fetch("./data/replay.jsonl").then((r) => r.text()),
  ]);

  const sim = new TidefrontSimulation(
    parseSceneLayout(layoutTxt),
    parseComponents(compTxt),
    parseWavesStrict(wavesTxt),
    parseProtection(protTxt),
    parseReplayPressTicks(replayTxt),
    "OpenLoopReplay",
    DEFAULT_SEED,
  );

  const canvas = document.createElement("canvas");
  canvas.width = 1280;
  canvas.height = 720;
  document.body.appendChild(canvas);

  const renderer = new THREE.WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" });
  renderer.setSize(1280, 720, false);
  sim.builtScene.scene.background = new THREE.Color(0x0d1b2a);

  const samples: number[] = [];
  const totalFrames = 180;
  const ticksPerFrame = 25;
  let last = performance.now();

  function frame(now: number): void {
    const dt = now - last;
    last = now;
    for (let i = 0; i < ticksPerFrame && !sim.isFinished; ++i) sim.stepFixedTick();
    if (samples.length > 0 || dt > 0) samples.push(dt);
    renderer.render(sim.builtScene.scene, sim.builtScene.camera);
    if (samples.length < totalFrames && !sim.isFinished) {
      requestAnimationFrame(frame);
      return;
    }
    const sorted = samples.slice(10).sort((a, b) => a - b);
    const pct = (p: number) => sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(p * sorted.length) - 1))] ?? 0;
    const gl = renderer.getContext();
    const ext = gl.getExtension("WEBGL_debug_renderer_info");
    const gpu = ext ? String(gl.getParameter(ext.UNMASKED_RENDERER_WEBGL)) : "webgl";
    const spawnEvents = sim.entries.filter((e) => e.ev === "spawn").length;
    window.__TIDEFRONT_TIMING__ = {
      done: true,
      frames: sorted.length,
      completedTicks: sim.completedTicks,
      spawnEvents,
      p50Ms: pct(0.5),
      p95Ms: pct(0.95),
      webglRenderer: gpu,
    };
  }
  requestAnimationFrame(frame);
}
