import { readFileSync } from "node:fs";
import { join, resolve } from "node:path";
import * as THREE from "three";
import { GLTFLoader } from "three/examples/jsm/loaders/GLTFLoader.js";

// Verifies real pinned Three.js GLTFLoader parses Atlantis.WebExport.Authoring glTF 2.0 + object_map.json with <= 1e-5 matrixWorld parity.
const bundleDir = resolve(process.argv[2] ?? "");
if (!process.argv[2]) {
  console.error("usage: node --experimental-strip-types verify_gltf_export.ts <web-bundle-dir>");
  process.exit(2);
}

const gltfObj = JSON.parse(readFileSync(join(bundleDir, "scene.gltf"), "utf8"));
const binBuf = readFileSync(join(bundleDir, "scene.bin"));
const objectMap = JSON.parse(readFileSync(join(bundleDir, "object_map.json"), "utf8"));

if (!Array.isArray(gltfObj.buffers) || gltfObj.buffers[0]?.uri !== "scene.bin" || gltfObj.buffers[0]?.byteLength !== binBuf.byteLength) {
  throw new Error(`Unexpected glTF buffer descriptor: ${JSON.stringify(gltfObj.buffers)}`);
}

// Wrap scene.gltf + scene.bin into an in-memory GLB container so GLTFLoader parses offline in Node without browser fetch/ProgressEvent.
delete gltfObj.buffers[0].uri;
const jsonRaw = Buffer.from(JSON.stringify(gltfObj), "utf8");
const jsonPad = (4 - (jsonRaw.length % 4)) % 4;
const jsonChunk = Buffer.concat([jsonRaw, Buffer.alloc(jsonPad, 0x20)]);
const binPad = (4 - (binBuf.length % 4)) % 4;
const binChunk = Buffer.concat([binBuf, Buffer.alloc(binPad, 0x00)]);
const glb = Buffer.alloc(12 + 8 + jsonChunk.length + 8 + binChunk.length);
glb.writeUInt32LE(0x46546c67, 0);
glb.writeUInt32LE(2, 4);
glb.writeUInt32LE(glb.length, 8);
glb.writeUInt32LE(jsonChunk.length, 12);
glb.writeUInt32LE(0x4e4f534a, 16);
jsonChunk.copy(glb, 20);
const binOff = 20 + jsonChunk.length;
glb.writeUInt32LE(binChunk.length, binOff);
glb.writeUInt32LE(0x004e4942, binOff + 4);
binChunk.copy(glb, binOff + 8);

const loader = new GLTFLoader();
const parsed = await new Promise<{ scene: THREE.Group }>((res, rej) =>
  loader.parse(glb.buffer.slice(glb.byteOffset, glb.byteOffset + glb.byteLength), "", res, rej),
);
parsed.scene.updateMatrixWorld(true);

const byGuid = new Map<string, THREE.Object3D>();
let meshNodes = 0;
parsed.scene.traverse((obj) => {
  if ((obj as THREE.Mesh).isMesh) meshNodes++;
  const guid = obj.userData?.atlantis?.entityGuid;
  if (typeof guid === "string") byGuid.set(guid.toLowerCase(), obj);
});

let checked = 0;
let maxErr = 0;
for (const expected of objectMap.nodes) {
  const guid = String(expected.entityGuid).toLowerCase();
  const obj = byGuid.get(guid);
  if (!obj) throw new Error(`Missing glTF node for entityGuid=${guid} (${expected.label})`);
  const actual = obj.matrixWorld.elements;
  const exp16: number[] = expected.worldMatrix16;
  for (let i = 0; i < 16; ++i) {
    const err = Math.abs(actual[i] - exp16[i]);
    if (err > maxErr) maxErr = err;
    if (err > 1e-5) {
      throw new Error(`Matrix parity violation on ${expected.label} (${guid}) elem[${i}]: actual=${actual[i]} expected=${exp16[i]}`);
    }
  }
  checked++;
}

console.log(`[PASS] Three.js GLTFLoader parity verified: nodes=${checked}, meshes=${meshNodes}, maxMatrixWorldErr=${maxErr.toExponential(3)}`);
