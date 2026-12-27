import * as THREE from "three";
import type { SceneLayoutDocument, SceneLayoutNode } from "./level.ts";

export interface BuiltThreeScene {
  scene: THREE.Scene;
  camera: THREE.PerspectiveCamera;
  nodesByGuid: Map<string, THREE.Object3D>;
  nodesById: Map<number, THREE.Object3D>;
  layout: SceneLayoutDocument;
}

// Constructs the playable Three.js scene graph with YXZ Euler order matching Atlantis World TRS identically.
export function buildThreeScene(layout: SceneLayoutDocument): BuiltThreeScene {
  const scene = new THREE.Scene();
  const nodesByGuid = new Map<string, THREE.Object3D>();
  const nodesById = new Map<number, THREE.Object3D>();
  const boxGeo = new THREE.BoxGeometry(1, 1, 1);

  let camera: THREE.PerspectiveCamera | null = null;
  for (const n of layout.nodes) {
    const obj = createObjectForNode(n, boxGeo);
    obj.name = n.label ?? n.guid;
    obj.userData = { nodeId: n.nodeId, guid: n.guid };
    obj.position.set(Math.fround(n.position[0]), Math.fround(n.position[1]), Math.fround(n.position[2]));
    obj.rotation.set(Math.fround(n.rotation[0]), Math.fround(n.rotation[1]), Math.fround(n.rotation[2]), "YXZ");
    obj.scale.set(Math.fround(n.scale[0]), Math.fround(n.scale[1]), Math.fround(n.scale[2]));
    nodesByGuid.set(n.guid.toLowerCase(), obj);
    nodesById.set(n.nodeId, obj);
    if (n.nodeId === layout.activeCameraNodeId && obj instanceof THREE.PerspectiveCamera) camera = obj;
  }

  for (const n of layout.nodes) {
    const obj = nodesById.get(n.nodeId)!;
    if (n.parentNodeId !== null && nodesById.has(n.parentNodeId)) {
      nodesById.get(n.parentNodeId)!.add(obj);
    } else {
      scene.add(obj);
    }
  }

  scene.updateMatrixWorld(true);
  if (!camera) camera = new THREE.PerspectiveCamera(60, 16 / 9, 0.5, 140);
  return { scene, camera, nodesByGuid, nodesById, layout };
}

function createObjectForNode(n: SceneLayoutNode, boxGeo: THREE.BoxGeometry): THREE.Object3D {
  if (n.trailingAttributes.includes("camera_fov_y=")) {
    return new THREE.PerspectiveCamera((1.04719758 * 180) / Math.PI, 16 / 9, 0.5, 140.0);
  }
  if (n.trailingAttributes.includes("light=directional")) {
    return new THREE.DirectionalLight(0xfffaf0, 3.0);
  }
  if (n.meshGuid) {
    const color = pickNodeColor(n.label ?? "");
    return new THREE.Mesh(boxGeo, new THREE.MeshStandardMaterial({ color }));
  }
  return new THREE.Group();
}

function pickNodeColor(label: string): number {
  if (label.includes("sea")) return 0x16425b;
  if (label.includes("harbor")) return 0x4a5568;
  if (label.includes("buoy")) return 0xf6ad55;
  if (label.includes("barrel")) return 0xa0aec0;
  return 0x2f855a;
}
