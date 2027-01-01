# Plan 0370: GI Algorithm Reference Wave 21B — Static Triangle CPU BVH & Cooked Catalog Reference Pipeline

- **Spec:** [Spec 0370](../specs/0370-gi-algorithm-reference-wave21b-triangle-bvh-and-catalog-scenes.md)
- **Status:** Approved
- **Author:** Antigravity
- **Joint Human Review:** Maintainer joint Spec 0370 + Plan 0370 sign-off & implementation authorization (2027-01-01)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Wave 21B ([Spec 0370](../specs/0370-gi-algorithm-reference-wave21b-triangle-bvh-and-catalog-scenes.md) under [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)): add a zero-dependency C++20 FP64 triangle BVH and single-bounce path integrator in `atlantis_gi_reference_core`, build the shared CPU/GPU `ReferenceScene` cooked-catalog adapter (`catalog_scene`) supporting `mesh_room` and `pbr_material_demo`, and verify `B-01`–`B-06` under Release, Debug Fatal-VVL, and Linux CI with zero production changes.

## Milestones / Task Breakdown

1. **M1 — Pure C++20 Static-Triangle BVH (`triangle_bvh.{h,cpp}`) & `B-01`/`B-02` Unit Tests (R1):**
   - Implement FP64 `TrianglePrimitive`, median-split BVH (`leaf <= 8`, deterministic `primitiveId` tie-break, empty/degenerate handling), watertight closest-hit & shadow any-hit (`tMin < t < tMax`), brute-force cross-check oracle, and scale-aware geometric-normal offset helper inside `tests/renderer/diffuse_gi_oracle/triangle_bvh.{h,cpp}`.
   - Add `B-01` (`100,000` fixed-seed rays BVH vs brute-force) and `B-02` (axis-parallel, negative dir, inside-AABB, grazing, thin slab, self-intersection, before/behind-light `tMax`, negative-det winding, zero-area skip, invalid index/singular matrix rejection) tests in `gi_reference_tests.cpp`.
2. **M2 — Single-Bounce Triangle Path Integrator (`triangle_reference.{h,cpp}`) & `B-03`/`B-04` Tests (R3):**
   - Implement `TriangleSceneData` (triangles, `representative_lambert_v1` materials, directional/point/area lights, camera, masks/region IDs) and deterministic tile-parallel single-bounce diffuse integrator (`cornell-grid4` and `area-mc` direct modes, FP64 accumulation -> FP32 output) in `tests/renderer/diffuse_gi_oracle/triangle_reference.{h,cpp}`.
   - Extend `gi_reference_io.{h,cpp}` with generic `computeTriangleGeometryDigest()` and `makeReferenceInputIdentity()` supporting directional + point + area lights in `atlantis.gi_capture/1` (preserving Wave 21A Cornell `input_id` unchanged).
   - Add `B-03` (triangulated Cornell BVH + `cornell-grid4` vs Wave 21A analytic oracle: interior ID `>= 99.9%`, depth diff `<= 1e-4 m`, normal dot `>= 0.999`, `NRMSE <= 2%`, `|Bias| <= 1%`) and `B-04` (point half-range attenuation `0.5`, black zero, half-albedo halving) tests in `gi_reference_tests.cpp`.
3. **M3 — Shared `ReferenceScene` & Cooked Catalog Adapter (`catalog_scene.{h,cpp}`) (R2, B-05, B-06):**
   - Implement `tests/runtime/gi_reference/catalog_scene.{h,cpp}` loading cooked scenes on CPU (`loadAssetCatalog`, `decodeCatalogScene`, `bakeScene`, `collectActiveCamera`, `extractCameraMatrices`, `collectLights`, `extractFrameLightingData`, `collectRenderables`, `loadStaticMeshAsset` handling 16/32-bit indices, `loadMaterialAsset`, `loadTextureAsset`, `resolveRepresentativeMaterialAlbedo`).
   - Implement `mesh_room` (Cornell shell + floor + area light + 25° tilted closed baffle + non-uniformly scaled cooked `pbr_sphere`) and `--scene-guid` catalog loading (`pbr_material_demo` `780ac134-4b99-423c-a89c-3b4f19b73b85`), with single world-space transform, negative-det winding repair, flat normals, `representative_lambert_v1` & `pureMetal` masking, deterministic covering Near volume bounds precheck, and explicit `unsupported` diagnostics.
   - Add CPU unit tests (`tests/runtime/gi_reference/reference_scene_tests.cpp`) exercising `mesh_room`, `pbr_material_demo` (all 4 instances, 2 pure-metal occluders, 16/32-bit index decoding), and unsupported/missing-asset refusal paths without creating any Vulkan device (`B-05`, `B-06`).
4. **M4 — CLI & GPU Capture Integration (`reference_scene/main`, `capture_scene/main`, CMake) (R2, R3):**
   - Extend `atlantis_gi_reference` with `--backend analytic|bvh`, `--direct-mode area-mc|cornell-grid4`, `--scene mesh_room`, `--catalog`, `--scene-guid`, `--camera active` (still zero Vulkan Device initialization).
   - Extend `atlantis_gi_capture` to consume `LoadedReferenceScene` directly for `cornell`, `cornell_partition`, `mesh_room`, and `--scene-guid`, writing directional + point lights into `CameraUniform` (with directional shadow map matrix via `computeShadowLightSpaceMatrices`) and area lights via `diffuseGiAreaLights`, supporting flat-normal GPU vertex expansion, `pureMetal` exclusion in voxelizer/masking, and unlit `--alignment` ID replay for arbitrary triangle scenes.
   - Wire new sources, `ATLANTIS_ASSET_CATALOG_PATH`, and `atlantis_asset_catalog` dependency in `tests/renderer/CMakeLists.txt` and `tests/runtime/CMakeLists.txt`.
5. **M5 — Wave 21B End-to-End Verification (`B-01`–`B-06`) & PR:**
   - Run Release + Debug `ATLANTIS_VVL_FATAL=1` verification across unit tests, triangulated Cornell BVH vs analytic cross-check, `mesh_room` (`W-DDA`/`W-ROMA`/`S-ROMA`/`S-ADAPT`, dual-seed `1024 spp`, alignment, `compare.py`), `pbr_material_demo` (`W-ROMA`/`S-ADAPT`, alignment, `compare.py`), existing GI GPU baseline tests, and Linux CI.

## Files / Modules Touched (expected)

- **New:**
  - `tests/renderer/diffuse_gi_oracle/triangle_bvh.h`
  - `tests/renderer/diffuse_gi_oracle/triangle_bvh.cpp`
  - `tests/renderer/diffuse_gi_oracle/triangle_reference.h`
  - `tests/renderer/diffuse_gi_oracle/triangle_reference.cpp`
  - `tests/runtime/gi_reference/catalog_scene.h`
  - `tests/runtime/gi_reference/catalog_scene.cpp`
  - `tests/runtime/gi_reference/reference_scene_tests.cpp`
- **Modified:**
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.h`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_io.cpp`
  - `tests/renderer/diffuse_gi_oracle/gi_reference_tests.cpp`
  - `tests/renderer/CMakeLists.txt`
  - `tests/runtime/gi_reference/reference_scene.h`
  - `tests/runtime/gi_reference/reference_scene.cpp`
  - `tests/runtime/gi_reference/reference_main.cpp`
  - `tests/runtime/gi_reference/capture_scene.h`
  - `tests/runtime/gi_reference/capture_scene.cpp`
  - `tests/runtime/gi_reference/capture_main.cpp`
  - `tests/runtime/CMakeLists.txt`
  - `docs/specs/README.md`
- **Explicitly untouched:** All `src/`, `shaders/`, root `CMakeLists.txt`, Android build scripts, `tests/performance/gi_regression_baseline.json`, and `tests/image_regression/goldens/`.

## Sequencing & Dependencies

`M1` (`triangle_bvh`) → `M2` (`triangle_reference` + `gi_reference_io` extensions) → `M3` (`catalog_scene` + `reference_scene_tests`) → `M4` (`atlantis_gi_reference` + `atlantis_gi_capture` integration) → `M5` (Release + Debug Fatal-VVL + Linux CI).

## Verification Checklist

- [ ] **B-01 (BVH vs Brute-Force):** `>= 100,000` fixed-seed rays identical hit/miss, primitive ID, and any-hit; `|t_bvh - t_brute| <= 1e-6 * max(1 m, |t|)`; shared-edge/coplanar ties tested.
- [ ] **B-02 (Edge & Degenerate Cases):** Axis-parallel, negative dir, inside-AABB, grazing, thin slab, self-intersection, before/behind-light `tMax`, negative-det winding, 16/32-bit indices, zero-area skip count, malformed input error exit.
- [ ] **B-03 (Triangulated Cornell Cross-Check):** BVH + `cornell-grid4` vs analytic oracle: interior `surface_id >= 99.9%`, max depth diff `<= 1e-4 m`, normal dot `>= 0.999`, `NRMSE <= 2%`, `|Bias| <= 1%`.
- [ ] **B-04 (Radiometric Invariants):** Point light half-range attenuation `0.5` (`<= 1e-6`), zero-light black, half receiver albedo halves single-bounce (`<= 1e-4`).
- [ ] **B-05 (`mesh_room` & `pbr_material_demo` End-to-End):** Both run through CPU BVH + GPU real Surface-Cache/Surfel capture + alignment (`>= 99.5%`) + `compare.py` with matching `input_id`; `pbr_material_demo` retains all 4 spheres (2 pure-metal occluders, 2 diffuse receivers); `mesh_room` exhibits non-zero indirect GI and baffle occlusion.
- [ ] **B-06 (Device-Free CPU, Determinism & Refusals):** `atlantis_gi_reference` runs with zero Vulkan device; repeated runs byte-identical; missing assets, bad args, unsupported materials/lights exit non-zero without writing a usable `manifest.json`.
- [ ] **Regression & VVL:** Debug `ATLANTIS_VVL_FATAL=1` clean (`0` errors/warnings) across `mesh_room` and `pbr_material_demo`; Wave 21A Cornell & `run_gi_regression.py --mode headless` unchanged; Linux CI green.

## Rollback Plan

Revert the Wave 21B PR commit(s) removing `triangle_bvh.*`, `triangle_reference.*`, `catalog_scene.*`, `reference_scene_tests.cpp`, and reverting Wave 21B CLI/CMake additions. Wave 21A and all production binaries/shaders/baselines remain unaffected.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Deltas:
- Image regression golden diff review: N/A (zero production rendering changes).
- Performance gate (`atlantis_runtime --gate`): N/A (`docs/**` and `tests/**` only, excluded by `tests/performance/applicability.txt`).
- Linux CI green verified via GitHub Actions PR workflow (`Linux Debug Tier 1 + Tier 2 Fatal VVL`, `Linux Release SDK Tier 3`, `Docs & Script Hygiene`).
