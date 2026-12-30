using System;

namespace Atlantis.WebExport.Authoring;

// Emits a zero-build static Three.js browser review shell with PBR/Protection toggle, AnimationMixer playback, and atlantis.web_intent/1 export.
internal static class WebViewerEmitter
{
    public static string BuildIndexHtml(string threeModuleBase)
    {
        string baseHref = string.IsNullOrWhiteSpace(threeModuleBase) ? "./vendor/three/" : threeModuleBase.Trim();
        if (!baseHref.EndsWith("/", StringComparison.Ordinal)) baseHref += "/";

        return $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>Atlantis Web Review Shell</title>
  <style>
    html, body { margin: 0; height: 100%; overflow: hidden; background: #0f172a; color: #e2e8f0; font-family: system-ui, sans-serif; }
    #layout { display: grid; grid-template-columns: 1fr 340px; height: 100%; }
    #viewport { position: relative; width: 100%; height: 100%; }
    #panel { background: #1e293b; border-left: 1px solid #334155; padding: 12px; overflow-y: auto; font-size: 13px; }
    h2 { margin: 0 0 8px 0; font-size: 15px; }
    .badge { display: inline-block; padding: 2px 6px; border-radius: 4px; font-size: 11px; font-weight: 600; }
    .locked { background: #991b1b; color: #fecaca; }
    .writable { background: #0e7490; color: #cffafe; }
    .read_only { background: #475569; color: #e2e8f0; }
    .row { display: grid; grid-template-columns: 72px 1fr 1fr 1fr; gap: 4px; margin: 6px 0; align-items: center; }
    input[type="number"], textarea, select { width: 100%; box-sizing: border-box; background: #0f172a; color: #f8fafc; border: 1px solid #475569; padding: 4px; border-radius: 4px; }
    button { background: #0284c7; color: #fff; border: 0; border-radius: 4px; padding: 6px 10px; cursor: pointer; margin: 4px 4px 4px 0; }
    button.secondary { background: #334155; }
    pre { background: #0f172a; padding: 8px; border-radius: 4px; overflow-x: auto; font-size: 11px; }
  </style>
  <script type="importmap">
  {
    "imports": {
      "three": "{{baseHref}}build/three.module.js",
      "three/addons/": "{{baseHref}}examples/jsm/"
    }
  }
  </script>
</head>
<body>
  <div id="layout">
    <div id="viewport"></div>
    <aside id="panel">
      <h2>Atlantis Three.js Review Shell</h2>
      <div id="provenance">Loading bundle...</div>
      <hr />
      <div>
        <button id="modeTranslate" class="secondary">Translate</button>
        <button id="modeRotate" class="secondary">Rotate</button>
        <button id="modeScale" class="secondary">Scale</button>
        <button id="toggleMaterialMode" class="secondary">Mode: PBR</button>
        <button id="exportIntent">Export Intent JSON</button>
      </div>
      <div id="animControls" style="display:none; margin:8px 0;">
        <label for="animClipSelect">Animation Clip:</label>
        <div style="display:flex; gap:6px; margin-top:4px;">
          <select id="animClipSelect"></select>
          <button id="animPlayPause" class="secondary" style="margin:0;">Pause</button>
        </div>
      </div>
      <div id="selectionInfo">Click a node in the viewport to inspect. Locked entities show red wireframes; writable entities support gizmo editing.</div>
      <div id="trsControls" style="display:none;">
        <div class="row"><span>Position</span><input id="px" type="number" step="0.1" /><input id="py" type="number" step="0.1" /><input id="pz" type="number" step="0.1" /></div>
        <div class="row"><span>Rotation</span><input id="rx" type="number" step="0.05" /><input id="ry" type="number" step="0.05" /><input id="rz" type="number" step="0.05" /></div>
        <div class="row"><span>Scale</span><input id="sx" type="number" step="0.05" /><input id="sy" type="number" step="0.05" /><input id="sz" type="number" step="0.05" /></div>
      </div>
      <div style="margin-top:8px;">
        <label for="notes">Review notes:</label>
        <textarea id="notes" rows="2" placeholder="Optional review note included in atlantis.web_intent/1"></textarea>
      </div>
      <h3>Components (Read-Only)</h3>
      <pre id="componentsView">{}</pre>
      <h3>Candidate Diff</h3>
      <pre id="diffView">None</pre>
    </aside>
  </div>
  <script type="module" src="./viewer.js"></script>
</body>
</html>
""".Replace("\r\n", "\n");
    }

    public static string BuildViewerJs() => """
import * as THREE from "three";
import { GLTFLoader } from "three/addons/loaders/GLTFLoader.js";
import { OrbitControls } from "three/addons/controls/OrbitControls.js";
import { TransformControls } from "three/addons/controls/TransformControls.js";

const viewport = document.getElementById("viewport");
const renderer = new THREE.WebGLRenderer({ antialias: true });
renderer.setSize(viewport.clientWidth, viewport.clientHeight);
renderer.toneMapping = THREE.ACESFilmicToneMapping;
viewport.appendChild(renderer.domElement);

const scene = new THREE.Scene();
scene.background = new THREE.Color(0x0f172a);
scene.add(new THREE.HemisphereLight(0xdbeafe, 0x334155, 0.85));
const dirLight = new THREE.DirectionalLight(0xfffaf0, 2.5);
dirLight.position.set(12, 24, 16);
scene.add(dirLight);

const camera = new THREE.PerspectiveCamera(60, viewport.clientWidth / Math.max(1, viewport.clientHeight), 0.5, 200);
camera.position.set(0, 22, 24);

const orbit = new OrbitControls(camera, renderer.domElement);
const gizmo = new TransformControls(camera, renderer.domElement);
gizmo.addEventListener("dragging-changed", (e) => { orbit.enabled = !e.value; });
scene.add(gizmo.getHelper ? gizmo.getHelper() : gizmo);

const objectMap = await fetch("../object_map.json").then((r) => r.json());
let diffOverlay = null;
try {
  const dr = await fetch("../diff_overlay.json");
  if (dr.ok) {
    const parsed = await dr.json();
    if (parsed?.schema === "atlantis.web_diff_overlay/1"
        && parsed?.targetContentDigest === objectMap?.provenance?.contentDigest) {
      diffOverlay = parsed;
    }
  }
} catch (_) {}

document.getElementById("provenance").innerHTML =
  `Source: <code>${objectMap.provenance.sourceKind}</code> · v${objectMap.provenance.baseVersion ?? "N/A"}` +
  (objectMap.provenance.candidateId ? ` · <code>${objectMap.provenance.candidateId}</code>` : "");
document.getElementById("diffView").textContent = diffOverlay ? JSON.stringify(diffOverlay, null, 2) : "No candidate diff overlay.";

const nodeMetaByGuid = new Map(objectMap.nodes.map((n) => [n.entityGuid.toLowerCase(), n]));
const objByGuid = new Map();
const editedByGuid = new Map();
const pbrMaterials = new Map();
const protectionMaterials = new Map();
let showProtectionColors = !(objectMap.materials && objectMap.materials.length > 0);
let selectedGuid = null;

const loader = new GLTFLoader();
const gltf = await loader.loadAsync("../scene.gltf");
scene.add(gltf.scene);

gltf.scene.traverse((obj) => {
  const atl = obj.userData?.atlantis;
  if (!atl?.entityGuid) return;
  const guid = atl.entityGuid.toLowerCase();
  objByGuid.set(guid, obj);
  const meta = nodeMetaByGuid.get(guid);
  if (obj.isMesh && meta) {
    pbrMaterials.set(obj, obj.material);
    const color = meta.protectionMode === "locked" ? 0xef4444 : meta.protectionMode === "writable" ? 0x22d3ee : 0x64748b;
    const protMat = new THREE.MeshStandardMaterial({ color, roughness: 0.6 });
    protectionMaterials.set(obj, protMat);
    if (showProtectionColors) obj.material = protMat;
    if (meta.protectionMode === "locked") {
      const box = new THREE.LineSegments(new THREE.EdgesGeometry(obj.geometry), new THREE.LineBasicMaterial({ color: 0xf87171 }));
      obj.add(box);
    }
  }
});

const modeBtn = document.getElementById("toggleMaterialMode");
function applyMaterialMode() {
  modeBtn.textContent = showProtectionColors ? "Mode: Protection" : "Mode: PBR";
  for (const [mesh, pbrMat] of pbrMaterials.entries()) {
    mesh.material = showProtectionColors ? protectionMaterials.get(mesh) : pbrMat;
  }
}
applyMaterialMode();
modeBtn.onclick = () => { showProtectionColors = !showProtectionColors; applyMaterialMode(); };

// AnimationMixer playback controls for skinned/animated glTF exports.
let mixer = null;
let activeAction = null;
let animPlaying = true;
const clock = new THREE.Clock();
if (gltf.animations && gltf.animations.length > 0) {
  mixer = new THREE.AnimationMixer(gltf.scene);
  const animControls = document.getElementById("animControls");
  const clipSelect = document.getElementById("animClipSelect");
  const playBtn = document.getElementById("animPlayPause");
  animControls.style.display = "block";
  gltf.animations.forEach((clip, idx) => {
    const opt = document.createElement("option");
    opt.value = String(idx);
    opt.textContent = `${clip.name} (${clip.duration.toFixed(2)}s)`;
    clipSelect.appendChild(opt);
  });
  function playClip(index) {
    if (activeAction) activeAction.stop();
    activeAction = mixer.clipAction(gltf.animations[index]);
    activeAction.reset().play();
    activeAction.paused = !animPlaying;
  }
  playClip(0);
  clipSelect.onchange = () => playClip(Number(clipSelect.value));
  playBtn.onclick = () => {
    animPlaying = !animPlaying;
    playBtn.textContent = animPlaying ? "Pause" : "Play";
    if (activeAction) activeAction.paused = !animPlaying;
  };
}

if (diffOverlay?.changedEntities?.length) {
  for (const ch of diffOverlay.changedEntities) {
    const ghost = new THREE.Mesh(
      new THREE.BoxGeometry(1, 1, 1),
      new THREE.MeshBasicMaterial({ color: 0xfacc15, wireframe: true })
    );
    ghost.position.fromArray(ch.beforeTrs.position);
    ghost.quaternion.fromArray(ch.beforeTrs.rotationQuaternion);
    ghost.scale.fromArray(ch.beforeTrs.scale);
    scene.add(ghost);
  }
}

const raycaster = new THREE.Raycaster();
const pointer = new THREE.Vector2();
const trsPanel = document.getElementById("trsControls");
const inputs = ["px", "py", "pz", "rx", "ry", "rz", "sx", "sy", "sz"].map((id) => document.getElementById(id));

function syncInputs(obj) {
  const euler = new THREE.Euler().setFromQuaternion(obj.quaternion, "YXZ");
  const vals = [obj.position.x, obj.position.y, obj.position.z, euler.x, euler.y, euler.z, obj.scale.x, obj.scale.y, obj.scale.z];
  vals.forEach((v, i) => { inputs[i].value = Number(v.toFixed(4)); });
}

function recordEdit(guid) {
  const obj = objByGuid.get(guid);
  const meta = nodeMetaByGuid.get(guid);
  if (!obj || !meta || meta.protectionMode !== "writable") return;
  const euler = new THREE.Euler().setFromQuaternion(obj.quaternion, "YXZ");
  const edit = { entityGuid: guid };
  if (meta.allowedFields.includes("position")) edit.position = [obj.position.x, obj.position.y, obj.position.z].map((v) => Number(v.toFixed(5)));
  if (meta.allowedFields.includes("rotation")) edit.rotation = [euler.x, euler.y, euler.z].map((v) => Number(v.toFixed(5)));
  if (meta.allowedFields.includes("scale")) edit.scale = [obj.scale.x, obj.scale.y, obj.scale.z].map((v) => Number(v.toFixed(5)));
  editedByGuid.set(guid, edit);
}

gizmo.addEventListener("objectChange", () => {
  if (!selectedGuid) return;
  syncInputs(objByGuid.get(selectedGuid));
  recordEdit(selectedGuid);
});

inputs.forEach((inp) => inp.addEventListener("change", () => {
  if (!selectedGuid) return;
  const obj = objByGuid.get(selectedGuid);
  obj.position.set(Number(inputs[0].value), Number(inputs[1].value), Number(inputs[2].value));
  obj.quaternion.setFromEuler(new THREE.Euler(Number(inputs[3].value), Number(inputs[4].value), Number(inputs[5].value), "YXZ"));
  obj.scale.set(Number(inputs[6].value), Number(inputs[7].value), Number(inputs[8].value));
  recordEdit(selectedGuid);
}));

renderer.domElement.addEventListener("pointerdown", (ev) => {
  if (gizmo.dragging) return;
  const rect = renderer.domElement.getBoundingClientRect();
  pointer.x = ((ev.clientX - rect.left) / rect.width) * 2 - 1;
  pointer.y = -((ev.clientY - rect.top) / rect.height) * 2 + 1;
  raycaster.setFromCamera(pointer, camera);
  const hits = raycaster.intersectObjects(Array.from(objByGuid.values()), false);
  if (!hits.length) return;
  const guid = hits[0].object.userData?.atlantis?.entityGuid?.toLowerCase();
  if (!guid) return;
  selectedGuid = guid;
  const meta = nodeMetaByGuid.get(guid);
  document.getElementById("selectionInfo").innerHTML =
    `<strong>${meta.label}</strong> <span class="badge ${meta.protectionMode}">${meta.protectionMode}</span><br/><code>${guid}</code>`;
  document.getElementById("componentsView").textContent = JSON.stringify(meta.components, null, 2);
  if (meta.protectionMode === "writable") {
    gizmo.attach(hits[0].object);
    trsPanel.style.display = "block";
    syncInputs(hits[0].object);
  } else {
    gizmo.detach();
    trsPanel.style.display = "none";
  }
});

document.getElementById("modeTranslate").onclick = () => gizmo.setMode("translate");
document.getElementById("modeRotate").onclick = () => gizmo.setMode("rotate");
document.getElementById("modeScale").onclick = () => gizmo.setMode("scale");
document.getElementById("exportIntent").onclick = () => {
  const payload = {
    schema: "atlantis.web_intent/1",
    baseVersion: objectMap.provenance.baseVersion ?? 1,
    baseDigest: objectMap.provenance.contentDigest,
    sceneSha256: objectMap.provenance.sceneSha256,
    protectionSha256: objectMap.provenance.protectionSha256 ?? "",
    actor: "web_reviewer",
    selectedEntityGuids: selectedGuid ? [selectedGuid] : Array.from(editedByGuid.keys()),
    edits: Array.from(editedByGuid.values()),
    notes: document.getElementById("notes").value || "",
  };
  const blob = new Blob([JSON.stringify(payload, null, 2) + "\n"], { type: "application/json" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = "atlantis.web_intent.json";
  a.click();
};

window.addEventListener("resize", () => {
  camera.aspect = viewport.clientWidth / Math.max(1, viewport.clientHeight);
  camera.updateProjectionMatrix();
  renderer.setSize(viewport.clientWidth, viewport.clientHeight);
});

(function animate() {
  requestAnimationFrame(animate);
  const dt = clock.getDelta();
  if (mixer && animPlaying) mixer.update(dt);
  orbit.update();
  renderer.render(scene, camera);
})();
""".Replace("\r\n", "\n");
}
