# ADR 0302 — Real-Scene Local ROMA Voxelization, Compact Surface Cache, and Compute Relighting

- **Status:** Accepted
- **Date:** 2026-12-21
- **Spec:** [Spec 0265](../specs/0265-real-scene-roma-voxelization-surface-cache-and-bistro-gi.md)
- **Approval:** Accepted (slmao, 2026-12-21; joint Spec 0265 + Plan 0265 + ADR 0302 review)

## Context

Waves 1–3 ([Spec 0256](../specs/0256-compute-pipeline-device-local-ssbo-and-rendergraph-buffer-sync.md)–[Spec 0263](../specs/0263-screen-probe-hybrid-diffuse-gi.md)) verified GPU ROMA-2Z rotation, World Probe single-bounce diffuse GI, and `ProbeHybrid` Screen Probe tile reconstruction against an analytical Cornell Box. Real Atlantis scenes (such as `bistro` and `bistro-unity` interior/exterior views) contain thousands of arbitrary triangle meshes, textured PBR materials, 4-cascade directional CSM + local point lights, and HDR sky cubemaps rather than analytical rectangles.

Wave 4 bridges this gap while preserving:
- `Renderer` module boundaries (Core + RHI + RenderGraph only — never `AssetSystem` or `World`),
- the existing `26 MiB` `kDeferredGiBudget` @ 1080p with zero RHI/Vulkan/RenderGraph changes,
- `Legacy` zero-overhead (`0 B` CPU/GPU, `0 ms` scene-load cost) and `163/163` golden parity, and
- an empirical GPU timing comparison of **ROMA-2Z vs. BOM-DDA** on the identical real scene and surface cache.

## Decision

1. **D1 — Non-cubic local volume (`96³` default on large scenes) & CPU voxelizer in Runtime.**
   - Extend `WorldProbeGridConfig` and `RomaRotatePush` (`32 B`) with `float3 volumeHalfExtents` (Cornell remains a `6×6×6 m` cube at `128³`; large scenes default to a camera-framed `12×6×12 m` local box at `96³` with `16×8×16 = 2,048` World Probe slots, clamped tightly to scene bounds on small scenes).
   - Static triangle voxelization lives in **Atlantis Runtime** (`src/runtime/src/diffuse_gi_voxelizer.{h,cpp}`), reading `StaticMeshAssetData` + `MaterialAssetData` + `TextureAssetData` directly during scene load **only when `diffuseGiMode != DiffuseGiMode::Legacy`** (no `retainPickGeometry` dependency, zero `Legacy` load cost). `Runtime` hands plain CPU buffers (`bomWords`, `columnOffsets`, `surfaceStatic`, `initialSlots`, `axes`) to `Renderer` via `ProbeWorldGiResources::uploadSceneSurfaceCache(...)`.
   - Conservative triangle-AABB overlap (SAT) builds the `96³` BOM (`0.105 MiB`) and deterministically merges per-voxel attributes (area-weighted geometric normal, linear diffuse reflectance `albedo * (1 - metallic)` from `baseColorFactor` × lowest-mip `Rgba8`/1×1-BC7 decode, pure metals `metallic > 0.95` zeroed, emissive exitance, double-sided/conflict flags; `MaterialAlphaMode::Blend` excluded).

2. **D2 — Prefix-sum `popcount` compact surface cache (`20 B/voxel` split RO/RW, `<= 131,072` records).**
   - `columnOffsets` (`N² × 4 B = 35.2 KiB` @ `96³`) maps `(x, y)` to the start of its occupied records; within column `(x, y)`, voxel `z` resolves in $O(1)$ via `columnOffsets[x + N*y] + popcount_before(z)` — zero hash collisions.
   - Static RO `SurfaceVoxelStaticGpu` (`16 B`, `uint4`): `octNormal` (`16×2`), `albedoRgb8AndFlags`, `emissiveRgb9e5`, `packedVoxelCoord` (`x | y<<8 | z<<16 | conf<<24`).
   - Dynamic RW `surfaceLitRadiance` (`4 B/voxel`, `uint` `RGB9E5` linear exitant radiance `Lhit`, pure 32-bit `uint` encoder/decoder with zero `Int16`/`Float16` SPIR-V capabilities).
   - Combined `131,072 × 20 B = 2.500 MiB` keeps 1080p `96³` `ProbeHybrid` logical VRAM at **`~23.15 MiB` (`+2.85 MiB` under `kDeferredGiBudget = 26 MiB`)**. If occupied voxels exceed `maxSurfaceRecords`, refuse cleanly (`probe-gi-surface-overflow`) or retry at `64³` without truncating holes.

3. **D3 — Derivative-free `light_surfaces.comp.slang` + real sky escape + optional multi-bounce `β`.**
   - Extract a derivative-free normal-biased CSM helper (`computeShadowFactorNoDeriv`) in `shaders/common/directional_shadow.slang` reusing `CameraUniform` 4-cascade matrices and `shadowMapSampler`, paired with `pointShadowVisibility` and unculled `camera.pointLights[]` (never camera cluster masks or `SceneColor`).
   - `shaders/diffuse_gi/light_surfaces.comp.slang` (`[numthreads(64, 1, 1)]`, dispatched `(surfaceRecordCount + 63)/64`) computes `Lhit = emissive + (albedo/π)·Edir + β·(albedo/π)·EworldPrev` (`β = 0.0` default single-bounce; configurable `[0, 1]` reading `prevProbeBuffer` only).
   - `WORLD_PROBE_SURFACE_CACHE=1` variants of `world_probe_update` and `screen_probe_update` bind `SamplerCube skyEnvCube` (`prefilteredEnvironment` mip 0 when environment active, or a `1×1` black fallback cubemap), performing 2Z front-to-back source-voxel verification against `bomWords` + `columnOffsets` + `surfaceStatic` + `surfaceLitRadiance`, sampling directional sky radiance on true `kTraceEscape`, and keeping `WORLD_PROBE_SURFACE_CACHE=0` Cornell shaders untouched.

4. **D4 — Built-in BOM-DDA ablation & staggered World Probe cadence.**
   - `roma_trace.slang` adds `traceBomDda()` selectable via a 1-bit `traceMode` flag in `WorldProbeParams` (`0 = ROMA-2Z`, `1 = BOM-DDA`) on the exact same `bomWords`, axes, and surface cache — enabling apples-to-apples GPU timing and quality comparison without new shaders or buffers.
   - Steady-state `world_probe_update` supports `1/4` staggered slot rotation (`updateStride = 4`, `512` probes/frame on `2,048` slots) after 2 full warmup frames, using frame-rate-independent `hHist = exp(-Δt / τ)` and immediate full-grid refresh on `lightingVersion` changes.

5. **D5 — Additive Compute shader registry (`+3` Windows-only compute shaders; `0` Vertex/Fragment/Android impact).**
   - Registers `diffuse_gi/light_surfaces`, `diffuse_gi/world_probe_update_scene`, and `diffuse_gi/screen_probe_update_scene` in `windows_compute` → `uniqueCompute <= 7`; `uniqueVertex <= 54`, `uniqueVertex+Fragment <= 211`, and `android == 56` remain unchanged.

## Consequences

- **Positive:** Makes `--render-path deferred --diffuse-gi probe-world|probe-hybrid` work out-of-the-box on real Atlantis scenes (`bistro`, `bistro-unity` interior/exterior, showcase demos) inside the `26 MiB` GI budget with directional sky escape, shadowed direct+bounce lighting, optional multi-bounce `β`, and direct GPU ROMA-2Z vs. BOM-DDA timings.
- **Negative / Trade-offs:** First-cut static volume is fixed around the initial camera/scene region (scrolling local volume + dynamic mesh re-voxelization remain Wave 5 if Bistro benchmarks justify them); textured material albedo uses lowest-mip representative color per material rather than full-res per-texel UV sampling during voxelization.
- **Zero regression:** `Legacy`, Cornell Wave 2/3 paths, Forward, Android, and all 163 goldens stay untouched.

## Alternatives Considered

- **Voxelizing inside `Renderer` via GPU rasterization / readback:** Rejected for Wave 4 — requires 3-axis rasterization pipelines + atomic surface-conflict sorting and would violate `Renderer` budget/simplicity before Bistro timings prove ROMA's ROI over BOM-DDA.
- **Using `128³` Bistro volume immediately (`~27.6 MiB`):** Rejected — exceeds `kDeferredGiBudget = 26 MiB`; Option B (`DeferredResolve` merge recovering `15.82 MiB`) is deferred to Wave 5 only if Wave 4 Bistro quality/timing data warrants it.
