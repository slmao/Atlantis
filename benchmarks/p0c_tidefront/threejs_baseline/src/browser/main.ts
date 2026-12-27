import * as THREE from "three";

// Browser WebGL entry point collecting rAF frame-time samples for Three.js checkpoint reporting.
declare global {
  interface Window {
    __TIDEFRONT_TIMING__?: {
      done: boolean;
      frames: number;
      p50Ms: number;
      p95Ms: number;
      webglRenderer: string;
    };
  }
}

export function startBrowserTimingPreview(): void {
  const canvas = document.createElement("canvas");
  canvas.width = 1280;
  canvas.height = 720;
  document.body.appendChild(canvas);

  const renderer = new THREE.WebGLRenderer({ canvas, antialias: false, powerPreference: "high-performance" });
  renderer.setSize(1280, 720, false);

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x0d1b2a);
  const camera = new THREE.PerspectiveCamera(60, 16 / 9, 0.5, 140);
  camera.position.set(0, 22, 24);
  camera.rotation.set(-0.72, 0, 0, "YXZ");

  const light = new THREE.DirectionalLight(0xfffaf0, 3.0);
  light.position.set(10, 20, 10);
  scene.add(light);
  const sea = new THREE.Mesh(new THREE.BoxGeometry(38, 0.5, 22), new THREE.MeshStandardMaterial({ color: 0x16425b }));
  sea.position.set(0, -0.5, 0);
  scene.add(sea);

  const samples: number[] = [];
  const totalFrames = 180;
  let last = performance.now();

  function frame(now: number): void {
    const dt = now - last;
    last = now;
    if (samples.length > 0 || dt > 0) samples.push(dt);
    renderer.render(scene, camera);
    if (samples.length < totalFrames) {
      requestAnimationFrame(frame);
      return;
    }
    const sorted = samples.slice(10).sort((a, b) => a - b);
    const pct = (p: number) => sorted[Math.min(sorted.length - 1, Math.max(0, Math.ceil(p * sorted.length) - 1))] ?? 0;
    const gl = renderer.getContext();
    const ext = gl.getExtension("WEBGL_debug_renderer_info");
    const gpu = ext ? String(gl.getParameter(ext.UNMASKED_RENDERER_WEBGL)) : "webgl";
    window.__TIDEFRONT_TIMING__ = { done: true, frames: sorted.length, p50Ms: pct(0.5), p95Ms: pct(0.95), webglRenderer: gpu };
  }
  requestAnimationFrame(frame);
}
