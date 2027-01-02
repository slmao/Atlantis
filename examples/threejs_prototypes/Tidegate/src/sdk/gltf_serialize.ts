// Deterministic Three.js Scene -> Khronos glTF 2.0 JSON serializer with unsupported-feature detection (Spec 0375 R1).
import * as THREE from "three";

export interface GltfExportDiagnostic {
  code: string;
  severity: "error" | "warning";
  nodeName: string;
  message: string;
}

export interface SerializedGltfResult {
  gltf: Record<string, unknown>;
  diagnostics: GltfExportDiagnostic[];
  unsupportedFeatures: string[];
}

function round6(v: number): number {
  const r = Math.round(v * 1e6) / 1e6;
  return Object.is(r, -0) ? 0 : r;
}

function bytesToBase64(bytes: Uint8Array): string {
  if (typeof Buffer !== "undefined") return Buffer.from(bytes).toString("base64");
  let bin = "";
  for (let i = 0; i < bytes.length; ++i) bin += String.fromCharCode(bytes[i]);
  return btoa(bin);
}

export function serializeThreeSceneToGltf(scene: THREE.Object3D): SerializedGltfResult {
  scene.updateMatrixWorld(true);
  const diagnostics: GltfExportDiagnostic[] = [];
  const unsupported = new Set<string>();

  const chunks: Uint8Array[] = [];
  let byteOffset = 0;
  const bufferViews: Array<Record<string, unknown>> = [];
  const accessors: Array<Record<string, unknown>> = [];
  const materials: Array<Record<string, unknown>> = [];
  const meshes: Array<Record<string, unknown>> = [];
  const cameras: Array<Record<string, unknown>> = [];
  const nodes: Array<Record<string, unknown>> = [];
  const matCache = new Map<string, number>();
  const meshCache = new Map<string, number>();
  let usesEmissiveStrength = false;

  const appendAligned = (raw: Uint8Array, target?: number): number => {
    const pad = (4 - (byteOffset % 4)) % 4;
    if (pad > 0) {
      chunks.push(new Uint8Array(pad));
      byteOffset += pad;
    }
    const bvIdx = bufferViews.length;
    const bv: Record<string, unknown> = { buffer: 0, byteOffset, byteLength: raw.byteLength };
    if (target !== undefined) bv.target = target;
    bufferViews.push(bv);
    chunks.push(raw);
    byteOffset += raw.byteLength;
    return bvIdx;
  };

  const addFloatAccessor = (arr: Float32Array, type: "VEC3" | "VEC2", withMinMax: boolean): number => {
    const copy = new Float32Array(arr.length);
    for (let i = 0; i < arr.length; ++i) copy[i] = Math.fround(arr[i]);
    const bv = appendAligned(new Uint8Array(copy.buffer.slice(0)), 34962);
    const comps = type === "VEC3" ? 3 : 2;
    const count = copy.length / comps;
    const acc: Record<string, unknown> = { bufferView: bv, componentType: 5126, count, type };
    if (withMinMax && count > 0) {
      const min = new Array<number>(comps).fill(Number.POSITIVE_INFINITY);
      const max = new Array<number>(comps).fill(Number.NEGATIVE_INFINITY);
      for (let i = 0; i < count; ++i) {
        for (let c = 0; c < comps; ++c) {
          const val = copy[i * comps + c];
          if (val < min[c]) min[c] = val;
          if (val > max[c]) max[c] = val;
        }
      }
      acc.min = min.map(round6);
      acc.max = max.map(round6);
    }
    const idx = accessors.length;
    accessors.push(acc);
    return idx;
  };

  const addIndexAccessor = (indices: ArrayLike<number>): number => {
    const u32 = new Uint32Array(indices.length);
    for (let i = 0; i < indices.length; ++i) u32[i] = indices[i] >>> 0;
    const bv = appendAligned(new Uint8Array(u32.buffer.slice(0)), 34963);
    const idx = accessors.length;
    accessors.push({ bufferView: bv, componentType: 5125, count: u32.length, type: "SCALAR" });
    return idx;
  };

  const getOrAddMaterial = (mat: THREE.Material, nodeName: string): number | null => {
    if ((mat as THREE.ShaderMaterial).isShaderMaterial || (mat as THREE.RawShaderMaterial).isRawShaderMaterial) {
      unsupported.add("ShaderMaterial");
      diagnostics.push({
        code: "SDK_UNSUPPORTED_SHADER_MATERIAL",
        severity: "error",
        nodeName,
        message: `Node '${nodeName}' uses unsupported ShaderMaterial; convert to MeshStandardMaterial or bake.`,
      });
      return null;
    }
    const std = mat as THREE.MeshStandardMaterial;
    const c = std.color ? [round6(std.color.r), round6(std.color.g), round6(std.color.b), round6(std.opacity ?? 1)] : [1, 1, 1, 1];
    const rough = round6(std.roughness ?? 0.7);
    const metal = round6(std.metalness ?? 0.0);
    const em = std.emissive ? [round6(std.emissive.r), round6(std.emissive.g), round6(std.emissive.b)] : [0, 0, 0];
    const emInt = round6(std.emissiveIntensity ?? 1.0);
    const key = JSON.stringify([mat.name || "", c, rough, metal, em, emInt, std.transparent ? "BLEND" : "OPAQUE"]);
    const cached = matCache.get(key);
    if (cached !== undefined) return cached;

    const entry: Record<string, unknown> = {
      name: mat.name || `mat_${materials.length}`,
      pbrMetallicRoughness: { baseColorFactor: c, metallicFactor: metal, roughnessFactor: rough },
    };
    if (std.transparent) entry.alphaMode = "BLEND";
    if (em[0] > 0 || em[1] > 0 || em[2] > 0) {
      entry.emissiveFactor = em;
      if (emInt > 1.0) {
        usesEmissiveStrength = true;
        entry.extensions = { KHR_materials_emissive_strength: { emissiveStrength: emInt } };
      }
    }
    const idx = materials.length;
    materials.push(entry);
    matCache.set(key, idx);
    return idx;
  };

  const getOrAddMesh = (mesh: THREE.Mesh, nodeName: string): number | null => {
    if ((mesh as THREE.SkinnedMesh).isSkinnedMesh) {
      unsupported.add("SkinnedMesh");
      diagnostics.push({
        code: "SDK_UNSUPPORTED_SKINNED_MESH",
        severity: "warning",
        nodeName,
        message: `Node '${nodeName}' uses SkinnedMesh; skeleton skinning is reported as unsupported in Prototype SDK v1.`,
      });
    }
    const geom = mesh.geometry as THREE.BufferGeometry;
    const posAttr = geom.getAttribute("position");
    if (!posAttr) {
      diagnostics.push({ code: "SDK_MISSING_POSITION", severity: "error", nodeName, message: `Mesh '${nodeName}' lacks POSITION attribute.` });
      return null;
    }
    const matList = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
    const matIdx = getOrAddMaterial(matList[0], nodeName);
    if (matIdx === null) return null;

    const normAttr = geom.getAttribute("normal");
    const indexAttr = geom.getIndex();
    const key = `${geom.uuid}|${matIdx}`;
    const cached = meshCache.get(key);
    if (cached !== undefined) return cached;

    const posAcc = addFloatAccessor(posAttr.array as Float32Array, "VEC3", true);
    const attrs: Record<string, number> = { POSITION: posAcc };
    if (normAttr) attrs.NORMAL = addFloatAccessor(normAttr.array as Float32Array, "VEC3", false);
    const prim: Record<string, unknown> = { attributes: attrs, material: matIdx };
    if (indexAttr) prim.indices = addIndexAccessor(indexAttr.array as ArrayLike<number>);

    const idx = meshes.length;
    meshes.push({ name: geom.name || `${nodeName}_mesh`, primitives: [prim] });
    meshCache.set(key, idx);
    return idx;
  };

  const rootIndices: number[] = [];
  const visit = (obj: THREE.Object3D): number => {
    const idx = nodes.length;
    const name = obj.name || `node_${idx}`;
    const node: Record<string, unknown> = { name };
    nodes.push(node);

    const p = obj.position;
    if (p.x !== 0 || p.y !== 0 || p.z !== 0) node.translation = [round6(p.x), round6(p.y), round6(p.z)];
    const q = obj.quaternion;
    if (q.x !== 0 || q.y !== 0 || q.z !== 0 || Math.abs(q.w - 1) > 1e-6) {
      node.rotation = [round6(q.x), round6(q.y), round6(q.z), round6(q.w)];
    }
    const s = obj.scale;
    if (s.x !== 1 || s.y !== 1 || s.z !== 1) node.scale = [round6(s.x), round6(s.y), round6(s.z)];

    if ((obj as THREE.PerspectiveCamera).isPerspectiveCamera) {
      const cam = obj as THREE.PerspectiveCamera;
      const camIdx = cameras.length;
      cameras.push({
        type: "perspective",
        perspective: { yfov: round6((cam.fov * Math.PI) / 180), znear: round6(cam.near), zfar: round6(cam.far) },
      });
      node.camera = camIdx;
    } else if ((obj as THREE.Mesh).isMesh) {
      const mIdx = getOrAddMesh(obj as THREE.Mesh, name);
      if (mIdx !== null) node.mesh = mIdx;
    }

    const childIndices: number[] = [];
    for (const child of obj.children) childIndices.push(visit(child));
    if (childIndices.length > 0) node.children = childIndices;
    return idx;
  };

  for (const child of scene.children) rootIndices.push(visit(child));

  const merged = new Uint8Array(byteOffset);
  let cursor = 0;
  for (const c of chunks) { merged.set(c, cursor); cursor += c.byteLength; }
  const b64 = bytesToBase64(merged);

  const gltf: Record<string, unknown> = {
    asset: { version: "2.0", generator: "Atlantis.ThreeJsPrototypeSdk/1" },
    scene: 0,
    scenes: [{ nodes: rootIndices }],
    nodes,
    meshes,
    materials,
    cameras,
    accessors,
    bufferViews,
    buffers: [{ uri: `data:application/octet-stream;base64,${b64}`, byteLength: merged.byteLength }],
  };
  if (usesEmissiveStrength) gltf.extensionsUsed = ["KHR_materials_emissive_strength"];

  return { gltf, diagnostics, unsupportedFeatures: [...unsupported].sort() };
}
