#pragma once

#include "cook_command.h"

namespace atlantis::tools::asset_cooker {

// Offline derived Jolt collision shape cooker (Spec 0350 R3 / ADR 0384 D2).
// Scans staged scene_components_manifest.json + gameplay/scenes/*.components.json + cooked asset_catalog.txt,
// cooks MeshCollider3D (ConvexHull / simplified TriangleMesh) and HeightFieldCollider3D shapes into
// cooked/physics_shapes/*.aphysshape, emits cooked/physics_shapes_manifest.json, and prunes stale cache blobs.
[[nodiscard]] int runCookPhysicsMode(const CookCommandRequest& request);

}  // namespace atlantis::tools::asset_cooker
