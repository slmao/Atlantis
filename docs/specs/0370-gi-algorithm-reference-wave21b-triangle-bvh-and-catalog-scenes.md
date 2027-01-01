# Spec 0370: GI Algorithm Reference Wave 21B — Static Triangle CPU BVH & Cooked Catalog Reference Pipeline

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0370](../plans/0370-gi-algorithm-reference-wave21b-triangle-bvh-and-catalog-scenes.md)
- **Approval:** Maintainer joint Spec 0370 + Plan 0370 sign-off (2027-01-01)
- **Related ADR(s):** None — see Architectural Impact (operates strictly inside [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)'s test-only target boundary and `atlantis.gi_capture/1` schema with zero third-party dependencies)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **Wave 21B** of Atlantis's GI Algorithm Reference program: adds a zero-dependency C++20 static-triangle BVH and single-bounce diffuse path integrator (`triangle_bvh`, `triangle_reference`) inside `atlantis_gi_reference_core`, extends `atlantis_gi_reference` and `atlantis_gi_capture` with a shared read-only `ReferenceScene` adapter (`catalog_scene`) supporting triangulated Cornell, `mesh_room` (tilted opaque baffle + repository `pbr_sphere`), and cooked asset-catalog scenes (`pbr_material_demo`, GUID `780ac134-4b99-423c-a89c-3b4f19b73b85`), and cross-validates analytic, brute-force, and BVH backends end to end.

## Motivation / Problem Statement

[Spec 0369](0369-gi-algorithm-reference-wave21a-cornell-surfel-ablation.md) (Wave 21A) proved linear HDR ablation on canonical analytic Cornell rectangles (`100.000%` interior alignment, `W-DDA → W-ROMA → S-ROMA → S-ADAPT`), but cannot evaluate arbitrary triangle meshes, non-uniformly scaled curved surfaces, directional/point lights, metallic occluders, or cooked Atlantis catalog scenes. An independent pure-CPU triangle ray tracer sharing exact world-space geometry and representative material albedo with the production GPU Surface Cache + Surfel path bridges this gap without introducing third-party libraries (such as Embree) or touching production binaries.

## Goals

- Implement a deterministic, zero-dependency FP64 C++20 static-triangle BVH (`triangle_bvh.{h,cpp}`) and single-bounce diffuse integrator (`triangle_reference.{h,cpp}`) in `atlantis_gi_reference_core`.
- Introduce a test-layer `ReferenceScene` adapter (`catalog_scene.{h,cpp}`) constructing identical world-space flat-normal triangles, camera, lights, and `representative_lambert_v1` material data for both CPU BVH and GPU `voxelizeStaticScene()` / `SceneRenderPipeline`.
- Support `--scene cornell|cornell_partition|mesh_room` and `--catalog <path> --scene-guid <guid>` (defaulting `--catalog` to build-provided `ATLANTIS_ASSET_CATALOG_PATH`, accepting `--camera active` for catalog scenes) across both `atlantis_gi_reference` (`--backend bvh`) and `atlantis_gi_capture`.
- Satisfy non-circular verification gates `B-01`–`B-06` (BVH vs brute-force `100k+` rays, edge cases, triangulated Cornell vs Wave 21A analytic oracle `<= 2%` NRMSE, radiometric invariants, `mesh_room` & `pbr_material_demo` end-to-end CPU/GPU pairing, CPU-only device-free execution).
- Preserve `+0` changes to `src/`, `shaders/`, root `CMakeLists.txt`, Android (`89/3`), shader budgets, and third-party dependencies.

## Non-Goals

- Optional Embree acceleration (explicitly deferred; requires a dedicated future Spec/ADR if ever approved).
- Automated batch orchestrator (`run.py`), offline HTML report, `atlantis.gi_compare/1` exit-code matrix, negative-test suite, and Linux Tier 2 CI smoke hook — deferred to **Wave 21C** (Spec 0371).
- Multi-bounce GI ($\beta > 0$), sky/IBL integration, spot lights, skinned meshes, transparent/alpha-cutout (`Blend`/`Additive`/`Mask`) materials, textured per-texel PBR, Specular GI, dynamic geometry, Bistro/Tidefront camera suites, or Vulkan `VK_KHR_ray_query` — deferred to Wave 22+.

## Requirements

### Functional

- **R1 — Pure C++20 Static-Triangle BVH (`triangle_bvh.{h,cpp}` in `atlantis_gi_reference_core`):**
  - Primitive layout: FP64 world-space vertices `(p0, p1, p2)`, FP64 unit geometric normal, stable `instanceId`, `surfaceId`, `primitiveId`, `materialIndex`, `doubleSided`.
  - Static build: expands all instances once; median split on longest centroid-AABB axis with deterministic `primitiveId` tie-breaker, leaf size `<= 8`, midpoint split fallback on degenerate centroids; explicit empty-scene handling.
  - Intersection: FP64 slab AABB handling zero direction components and exact bounds; watertight triangle intersection with deterministic shared-edge / equal-distance `primitiveId` ordering; `closestHit()` returning `(t, u, v, primitiveId, surfaceId, instanceId, frontFace)` and `occluded()` (`any-hit`) strictly enforcing `tMin < t < tMax` (never treating geometry behind a light as occluding).
  - Numerical stability & validation: coordinate-scale-aware offset along incident/outgoing geometric normal (recomputing distance to light; never using voxel size). Counts and skips zero-area triangles; rejects out-of-range indices, non-finite inputs, singular transforms (`|det| <= 1e-12`), or overflowing buffer sizes with explicit error (never succeeding silently with black output).
- **R2 — Shared `ReferenceScene` & Cooked Catalog Loader (`catalog_scene.{h,cpp}`):**
  - CLI modes (mutually exclusive): `--scene cornell|cornell_partition|mesh_room` OR `--scene-guid <guid>` with optional `--catalog <cooked-catalog>` (defaults to `ATLANTIS_ASSET_CATALOG_PATH`). Repository catalog acceptance target: `pbr_material_demo` (`780ac134-4b99-423c-a89c-3b4f19b73b85`).
  - Loads cooked catalog scenes purely on CPU (zero Vulkan/Device init) via `loadAssetCatalog`, `decodeCatalogScene`, `bakeScene`, `collectActiveCamera`, `extractCameraMatrices`, `collectLights`, `extractFrameLightingData`, `collectRenderables`, `loadStaticMeshAsset` (dispatching `MeshIndexType::Uint16` vs `MeshIndexType::Uint32`, validating vertex stride and location-0 Float3 position), `loadMaterialAsset`, `loadTextureAsset`, and `resolveRepresentativeMaterialAlbedo`. Retains all frustum-external occluders/bouncers.
  - Transforms mesh vertices to world space once, fixes triangle winding when `det(M_3x3) < 0`, computes flat per-triangle world normals from corrected edge cross products, and feeds the exact same `ReferenceScene` to CPU BVH and GPU `DrawItem` / `voxelizeStaticScene()` (GPU draws emit flat per-triangle normals matching CPU). Computes canonical FNV-1a 64 `geometry_digest` and `input_id` prior to quantization/voxelization.
  - Material policy `representative_lambert_v1`: linear albedo from `resolveRepresentativeMaterialAlbedo()` (already carrying `1 - metallic`); GPU fixture uses white texture + representative albedo + `metallic = 0` for valid receivers, while `metallic > 0.95` is flagged `pureMetal` (occluder with zero diffuse bounce, `mask` bit 2 clear, tracked separately). Unsupported inputs (skinned meshes, `Blend`/`Additive`/`Mask` alpha modes, spot lights, unsupported emissive/material kinds, missing assets) fail cleanly with `unsupported` naming entity, asset, and reason.
  - `mesh_room` specification: Cornell outer room + floor + ceiling area light (without the original two boxes), plus closed 6-face tilted opaque baffle (`center=(0.9, -1.35, 0)`, width `1.2 m`, height `2.4 m`, thickness `0.10 m`, yaw `25°` around Y, albedo `0.73`) and non-uniformly scaled repository `pbr_sphere` (`da09198f-d590-44f3-9049-ba5b43fe76cd`, `center=(-0.9, -1.85, 0.5)`, `scale=(0.65, 0.8, 0.65)`, albedo `0.73`) rendered from `front` camera.
  - Near volume placement: `cornell`, `cornell_partition`, and `mesh_room` keep the canonical `[-3, +3]^3 m` `96^3` Near config; catalog scenes precheck transformed world bounds and derive a deterministic covering Near config (`96^3`, `11^3` probes, `allowDowngrade=false`, recorded in manifest; refusing silent frustum-outside clipping if out of bounds/capacity).
- **R3 — Single-Bounce Triangle Path Integrator & GPU Multi-Light Capture (`triangle_reference.{h,cpp}`, `capture_scene.{h,cpp}`):**
  - Primary ray matches GPU camera/projection/clip (`nearZ`, `farZ`) at pixel center `(x+0.5, y+0.5)`. Evaluates direct exitant radiance at bounce hit $y$ (and exports primary-hit `direct.f32.bin` for diagnostics); misses return black; single-sided back-face hits block without emitting; `doubleSided` flips normal toward incident side.
  - Light models (matching production `light_surfaces.comp.slang` & `local_light_area.slang`):
    - **Directional (max 1):** `color * intensity * max(dot(n, -dir), 0) * V_shadow`.
    - **Point (up to `kMaxPointLights`):** `color * intensity * max(1 - d / range, 0) * max(dot(n, wi), 0) * V_shadow` (no extra $1/r^2$; zero outside `range`; spot lights explicitly rejected).
    - **Rectangular Area (`--direct-mode cornell-grid4|area-mc`):** `cornell-grid4` preserves 4×4 stratified sampling and emitter-patch exclusion for B-03 cross-validation; `area-mc` draws one independent uniform point $z$ per area light per indirect sample with $p_A = 1/\text{area}$, range weight $\text{clamp}(1 - (d_{\text{closest}}/R)^4, 0, 1)^2$, and true triangle shadow ray $V(y,z)$ (no GPU BOM-DDA approximation in CPU reference).
  - Deterministic tile-based multi-threading (`std::thread`, per-pixel/sample/dimension deterministic RNG, FP64 accumulation -> FP32 output, bit-identical regardless of thread count).
  - `atlantis_gi_capture` extends cleanly to `mesh_room` and `--scene-guid` (`--camera active`), writing scene directional/point lights into `CameraUniform` (via `extractFrameLightingData()` + `computeShadowLightSpaceMatrices()`), uploading area lights via `diffuseGiAreaLights`, and recording light shadow-pairing metadata in `manifest.json` (`atlantis.gi_capture/1`).
- **R4 — Non-Circular Acceptance Gates (`B-01`–`B-06`):**
  - `B-01`: `>= 100,000` fixed-seed rays comparing BVH vs brute-force (hit/miss, nearest primitive, any-hit identical; distance error `<= 1e-6 * max(1 m, |t|)`; shared-edge/coplanar ties verified explicitly).
  - `B-02`: Axis-parallel, negative dir, inside-AABB origin, grazing, thin slab, self-intersection, before/behind-light shadow `tMax`, mirrored negative-det scale, 16-bit & 32-bit indices, zero-area skip count, malformed input non-zero exit.
  - `B-03`: Triangulated canonical Cornell (`--backend bvh --direct-mode cornell-grid4`) vs Wave 21A `--backend analytic` (same camera/seed): interior `surface_id` match `>= 99.9%`, max depth diff `<= 1e-4 m`, normal dot `>= 0.999`, primary-mask `NRMSE <= 2%`, `|Bias| <= 1%`.
  - `B-04`: Light on/occluded, point light at `d = 0.5 * range` attenuation `= 0.5` (`<= 1e-6`), zero-light black, half receiver albedo halves single-bounce output (`rel err <= 1e-4`).
  - `B-05`: `mesh_room` (non-zero indirect + occlusion + CPU/GPU capture + `compare.py`) and `pbr_material_demo` (`780ac134-4b99-423c-a89c-3b4f19b73b85`: all 4 mesh instances retained, 2 pure-metal occluders + 2 non-metal receivers, matching `input_id`, CPU/GPU capture + `compare.py`). Note: `pbr_material_demo` has 4 floating spheres in black space (faint inter-sphere bounce) and primarily validates catalog loading + pure-metal masking, while `mesh_room` validates non-zero triangle-mesh indirect illumination and baffle occlusion.
  - `B-06`: CPU reference runs with zero Vulkan device creation; repeated identical runs are byte-identical; missing assets, bad flags, unsupported materials/lights, and write failures exit non-zero without leaving a usable `manifest.json`.

### Non-functional

- **Performance:** Zero impact on production binaries (`+0` `src/`/`shaders/` changes). Deterministic tile multi-threading keeps `80×60 @ 1024 spp` on `mesh_room` / `pbr_material_demo` within seconds locally.
- **Memory:** `+0 B` production VRAM; GPU capture respects `kDeferredGiBudget = 26 MiB`.
- **Portability:** Pure C++20 stdlib + existing Atlantis CPU libraries; Windows `win-x64` and Linux headless `linux-x64` (`-Wall -Wextra -Werror` clean); excluded from Android (`ATLANTIS_HOST_DESKTOP`).

## Proposed Design

1. **`tests/renderer/diffuse_gi_oracle/triangle_bvh.{h,cpp}` (`atlantis_gi_reference_core`):** FP64 static triangle storage, median-split BVH builder, watertight closest-hit & shadow any-hit traversal, brute-force reference oracle for `B-01`, and scale-aware normal offset helper.
2. **`tests/renderer/diffuse_gi_oracle/triangle_reference.{h,cpp}` (`atlantis_gi_reference_core`):** Backend-independent `TriangleSceneData` (triangles, materials, directional/point/area lights, camera, masks/regions) and deterministic tile-parallel single-bounce diffuse path integrator (`cornell-grid4` and `area-mc`), unit-tested in `gi_reference_tests.cpp` (`B-01`–`B-04`).
3. **`tests/runtime/gi_reference/catalog_scene.{h,cpp}`:** Test-layer adapter converting canonical Cornell, `cornell_partition`, `mesh_room` (loading cooked `pbr_sphere` from `ATLANTIS_ASSET_CATALOG_PATH`), or any supported `--scene-guid` from cooked catalog into a single `LoadedReferenceScene` (`TriangleSceneData` + flat-normal GPU vertex/index arrays + `VoxelMeshInstance` inputs + Near `WorldProbeGridConfig`), enforcing `representative_lambert_v1` and explicit unsupported-feature diagnostics.
4. **CLI & Capture Extensions (`reference_scene.{h,cpp}`, `reference_main.cpp`, `capture_scene.{h,cpp}`, `capture_main.cpp`):** Wire `--backend bvh`, `--direct-mode`, `--scene mesh_room`, `--catalog`, `--scene-guid`, and `--camera active`; link `atlantis_gi_reference` against `Atlantis::AssetSystem`, `Atlantis::World`, and CPU scene/voxelizer helpers (without creating any Vulkan Device), and add `atlantis_asset_catalog` build dependency to both CLIs in `tests/runtime/CMakeLists.txt`.

## Architectural Impact

**None.** Strictly extends the test-only `atlantis_gi_reference_core`, `atlantis_gi_reference`, and `atlantis_gi_capture` targets and `atlantis.gi_capture/1` schema already decided in [ADR 0401](../adr/0401-gi-algorithm-reference-capture-schema-and-test-boundary.md). No production module boundaries, public APIs, shaders, C ABI, or third-party dependencies change.

## Alternatives Considered

1. **Pull in Intel Embree via FetchContent:** Rejected — violates Linux Stage 1 zero-new-dependency discipline ([ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md)) and is unnecessary for `80×60`/`160×128` test scenes (where pure C++20 multi-threaded BVH runs in seconds).
2. **Use `loadAndBakeScene()` with `device = nullptr`:** Rejected — `loadAndBakeScene()` asserts `device != nullptr` whenever a scene has mesh dependencies ([scene_load.cpp](../../src/runtime/src/scene_load.cpp#L219)). Loading cooked CPU artifacts directly via `loadAssetCatalog` + `decodeCatalogScene` + `bakeScene` + `loadStaticMeshAsset` guarantees zero GPU dependency.

## Testing & Verification Plan

- **CPU Unit Tests (`atlantis_gi_reference_tests`, `atlantis_gi_reference_scene_tests`):** `B-01` (`100k` rays BVH vs brute-force), `B-02` (all geometric/index/degenerate edge cases), `B-03` (triangulated Cornell BVH vs Wave 21A analytic oracle `<= 2%` NRMSE, `<= 1%` bias, `>= 99.9%` interior ID match), `B-04` (point half-range attenuation `0.5`, black zero, half-albedo halving), `B-06` (catalog refusal paths, determinism).
- **End-to-End GPU & Comparator Verification (Windows Release + Debug `ATLANTIS_VVL_FATAL=1`):** Run `atlantis_gi_reference --backend bvh` + `atlantis_gi_capture` (`--alignment`, `W-DDA`/`W-ROMA`/`S-ROMA`/`S-ADAPT`, `--diagnostics`) + `tools/perf/gi_reference/compare.py` on triangulated `cornell`, `mesh_room`, and `pbr_material_demo` (`780ac134-4b99-423c-a89c-3b4f19b73b85`, `B-05`).
- **Regression & CI:** Re-run Wave 21A tests, `atlantis_vulkan_backend_gpu_tests "[diffuse_gi],[surfel],[gi_baseline]"`, `tools/perf/run_gi_regression.py --mode headless`, and GitHub Actions Linux CI (`Tier 1 + Tier 2 Fatal VVL`, `Tier 3`, `Docs & Script Hygiene`).

## Risks & Open Questions

- **Catalog scene directional/point light shadow discrepancy on GPU:** Production `light_surfaces.comp.slang` evaluates CSM for 1 directional light and local shadow map for at most 1 point light (`localShadowPointSlot`), whereas CPU BVH uses exact triangle shadows for every light. Mitigated by recording explicit light shadow-pairing metadata in `manifest.json` and keeping `mesh_room` controlled via a single area light + exact occlusion.
- **Per-face `surface_id` vs per-triangle `primitiveId` in contact band `C`:** Using `primitiveId` on curved meshes like `pbr_sphere` would manufacture false contact seams across every triangle edge. Mitigated by assigning `surfaceId` per logical face/instance (every Cornell/baffle rect keeps its face ID; each catalog/mesh instance gets a stable entity/mesh surface ID) while keeping `primitiveId` strictly for BVH diagnostics.

## Out of Scope / Future Work

- **Wave 21C (Spec 0371):** `tools/perf/gi_reference/run.py`, `report.py` offline HTML viewer, `test_compare.py` synthetic negative-case suite, exit codes `0/1/2/3`, and Linux Tier 2 CI `smoke` integration in `tools/ci/linux/run_tier2.sh`.
- **Wave 22+:** Vulkan Hardware Ray-Query (`VK_KHR_ray_query`) GPU reference backend plugging into `atlantis.gi_capture/1` for multi-bounce, Specular GI, Sky/IBL, and Bistro high-resolution ground truth.
