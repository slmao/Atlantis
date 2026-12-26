# Plan 0323: GPU Compute VFX Real Texture/Flipbook Parity & Swept Screen-Space Depth Collision Hardening

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-27
- **Spec:** [Spec 0323](../specs/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md)
- **ADR:** [ADR 0357](../adr/0357-vfx-gpu-compute-flipbook-parity-and-swept-depth-collision.md) (Accepted)

## Milestones & Ordered Task Breakdown

### M1 — Unit-Testable `VfxGpuEmitterParams` Packing & `flipbookBlend` Flag (`src/runtime/`)
1. Declare pure-CPU helper `packVfxGpuEmitterParams(const VfxSnapshotGpuEmitter& dispatch, std::uint32_t slotCapacity, bool doReset, rhi::Extent2D renderExtent, bool depthSampleable) noexcept` in `src/runtime/include/atlantis/runtime/vfx_host.h`.
2. Implement `packVfxGpuEmitterParams()` in `src/runtime/src/vfx_host.cpp`, packing `flags |= 16U` (`bit 4`) when `em.flipbookBlend == true` (keeping `VfxGpuEmitterParams` frozen at `560 B`), and call it from `VfxHost::prepareForFrame()`.
3. Add GPU-free Catch2 unit tests in `tests/runtime/vfx_host_tests.cpp` verifying `flags` bits `0..4` (`worldSpace`, `doReset`, `stretched`, `depthValid`, `flipbookBlend`), `shapeColBits`, `collisionAndFlip`, and `depthExtentAndFlipFps`.

### M2 — GPU Compute Flipbook Parity & Swept Depth-Buffer Collision (`shaders/vfx_gpu/`)
1. Update `shaders/vfx_gpu/vfx_gpu_sim.comp.slang`:
   - Decode `flipbookBlend = (flags & 16u) != 0u` and implement exact 3-branch CPU/Studio-parity Flipbook evaluation (`flipbookFps > 0`, `flipbookFps <= 0 && flipbookBlend`, `flipbookFps <= 0 && !flipbookBlend`) with non-wrapping lifetime clamping.
   - Add `0.15 m/s` rest-settle damping to analytic plane `Bounce` collision.
   - Upgrade screen-space depth collision (`depthValid && depthColMode != 0u`):
     - Save `prevPos` before integration; reject foreground-occluded particles when `prevWorldP` has `prevPen > thickness`.
     - Run adaptive `1..4`-step swept sub-stepping along `prevWorldP -> worldP` stopping at the first valid depth contact (`pen > -colRadius && pen <= thickness`).
     - Use velocity-opposing camera-facing silhouette normal fallback, `0.15 m/s` rest-settle bounce damping, true perpendicular surface-plane push-out `clamp(colRadius + 0.004 - dot(probeWorldP - surfWorld, surfN), 0.0, thickness + colRadius)`, and remaining-step advance `vel * ((1.0 - t) * stepDt)`.

### M3 — Live Vulkan GPU Regression Tests & `--vfx-preview` Proof (`tests/`, `docs/`)
1. Extend `tests/image_regression/vfx_regression_gpu_tests.cpp` with two dedicated live Vulkan (`VVL = 0`, Forward & Deferred) test cases:
   - **GPU Compute Textured Flipbook & Multi-Texture Hot-Reload:** 4×2 color-coded RGBA8 atlas testing lifetime-mapped Flipbook (`flipbookFps == 0`, `flipbookBlend` off/on), FPS-driven Flipbook (`flipbookFps > 0`, `flipbookBlend` off/on), dual-texture `Nearest`/`Linear` GPU batching, and atomic `reloadProgram` texture-slot swap.
   - **GPU Compute Swept Depth Collision & Occluder Guard:** real opaque floor quad + foreground occluder quad verifying swept anti-tunneling `Bounce`, swept `Kill`, low-bounce floor rest settling, and foreground-occluder non-interference across Forward and Deferred.
2. Run full verification:
   - Offline CMake configure + build `vfx_gpu_sim_shaders`, `atlantis_runtime_tests`, `atlantis_image_regression_gpu_tests`, `atlantis_runtime`.
   - Run `atlantis_runtime_tests "[vfx]"` (100% pass).
   - Run `atlantis_image_regression_gpu_tests "[vfx_regression]"` (100% pass, `VVL = 0`).
   - Live Vulkan `--vfx-preview` proof using `Atlantis.Vfx.Cli preview-vulkan` on a textured 4×2 Flipbook GPU Compute `.vfx.json` with `.avfx.textures` sidecar and `--capture-dir`, verifying `uploadedTextures == 1`, `gpuFallbackReason == "None"`, `VVL = 0`, and visually inspecting captured PNGs.
   - Run `atlantis_runtime --gate --applies` (or verify applicability policy for `shaders/vfx_gpu/` and `src/runtime/src/vfx_host.cpp`).
3. Update `docs/specs/README.md` with Spec 0323 upon approval.

## File List (Hard Ceiling)

### Docs
- `docs/specs/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md`
- `docs/plans/0323-vfx-gpu-compute-flipbook-textures-and-depth-collision.md`
- `docs/adr/0357-vfx-gpu-compute-flipbook-parity-and-swept-depth-collision.md`
- `docs/specs/README.md`

### Shaders (`shaders/vfx_gpu/`)
- `shaders/vfx_gpu/vfx_gpu_sim.comp.slang`

### Native Runtime (`src/runtime/`)
- `src/runtime/include/atlantis/runtime/vfx_host.h`
- `src/runtime/src/vfx_host.cpp`

### Tests (`tests/`)
- `tests/runtime/vfx_host_tests.cpp`
- `tests/image_regression/vfx_regression_gpu_tests.cpp`

## Verification Checklist (Mapped to Spec 0323 Requirements)

- [x] **R1 (`atlantis_runtime_tests`):** Build & run `atlantis_runtime_tests "[vfx]"` verifying `packVfxGpuEmitterParams` (`flags` bits `0..4`, `flipbookBlend`, `depthCollisionMode`, `flipbookCols`/`Rows`/`Fps`) and existing VFX host/preview tests — 100% pass.
- [x] **R2 / R3 / R4 (`atlantis_image_regression_gpu_tests`):** Compile `vfx_gpu_sim.comp.slang` and run `atlantis_image_regression_gpu_tests "[vfx_regression]"` across Forward & Deferred under Fatal VVL (`VVL = 0`) — existing CPU/GPU/pool-migration tests + new GPU Flipbook/multi-texture/hot-reload test + new GPU swept depth-collision Bounce/Kill/settle/occluder test 100% pass.
- [x] **R2 / R4 (Live `--vfx-preview` End-to-End Proof, `VVL = 0`):** Run `Atlantis.Vfx.Cli preview-vulkan` on a textured 4×2 Flipbook GPU Compute effect with `--capture-dir`, confirming `uploadedTextures == 1`, `gpuFallbackReason == "None"`, distinct Flipbook cell progression in visually inspected PNG captures, and `VVL = 0`.
- [x] **Performance Gate Applicability & Hygiene Checks:** Check `atlantis_runtime --gate --applies` on touched paths, verify zero RHI/Vulkan Backend/RenderGraph/Renderer/C ABI/`.avfx` v5/NuGet changes, `VfxGpuEmitterParams` frozen at `560 B`, `git diff --check`, and 0 broken doc links.
