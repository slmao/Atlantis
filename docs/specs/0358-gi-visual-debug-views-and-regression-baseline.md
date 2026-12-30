# Spec 0358: GI Visual Debug Views & Automated Mobile/Desktop GI Performance & Quality Regression Baseline

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-30
- **Related Plan(s):** [Plan 0358](../plans/0358-gi-visual-debug-views-and-regression-baseline.md)
- **Approval:** Maintainer, 2026-12-30 (joint Spec 0358 + ADR 0392 + Plan 0358 sign-off)
- **Related ADR(s):** [ADR 0392](../adr/0392-gi-debug-view-contract-and-headless-gi-regression-baseline.md)

## Summary

Exposes unified real-time Global Illumination visual debug views (`Off` + 10 Diffuse/Surfel/Far-Field/Specular diagnostic modes) and live read-only GI telemetry across Renderer, Runtime, C ABI `v1.41`, C# SDK (`Atlantis.Engine`), `atlantis.remote/1`, and `Atlantis.Editor`, alongside a committed, machine-readable Mobile & Desktop GI VRAM, quality, and GPU-timing regression baseline enforced automatically in headless GPU CI (`lavapipe` + Fatal VVL) and hardware profiling runs.

## Motivation / Problem Statement

Waves 10–16C delivered a multi-tier GI stack spanning Near/Far ROMA surface caches, persistent Surfels with bent-normal AO, hybrid Specular GI, local Area Lights / Emissive Cards, Forward `mobileLocal64`, Froxel Volumetric Fog GI coupling, and Dual-Layer Far-Field Sky Visibility (`Spec 0352`). Today:

1. **No live debug inspection in Editor, C ABI, or CLI:** `WorldProbeDebugMode` (`0..4`) and `SpecularGiDebugMode` (`0..3`) exist only as internal renderer test fields; artists and engineers cannot inspect cascade coverage, Spec 0352 Far-Field sky occlusion, Surfel bent-normal AO, or Specular hit sources in `Atlantis.Editor`, C ABI apps, or `atlantis_runtime`.
2. **No programmatic GI telemetry:** VRAM budgets, active cascades, Far-Field dimensions, and Surfel capacity are logged as unstructured text rather than exposed as a fixed-size C ABI / Remote snapshot.
3. **No unified Mobile + Desktop GI regression baseline:** Individual unit tests check isolated invariants, but there is no single versioned baseline contract pinning Desktop (`Deferred High/Medium/Low`) and Mobile (`Forward Low mobileLocal64 + 64x64 FarField`) VRAM ceilings, visual quality ratios, debug-view integrity, and Bistro `1920×1080` GPU timing reference in CI and local perf sweeps.

## Goals

- Unify Diffuse, Surfel, Far-Field (`Spec 0352`), and Specular GI diagnostic visualizations under a single closed `GiDebugView` enum (`0..10`) with `+0` shader permutations, `+0` descriptor bindings, and zero steady-state GPU cost when `Off` (`0`).
- Expose live `set/get` GI debug view and read-only `AtlantisGiStatsV1` telemetry in C ABI `v1.41`, `atlantis_runtime` CLI (`--gi-debug-view`), C# SDK (`Atlantis.Engine`), `RuntimeControl` / `atlantis.remote/1` (`control.giState`, `control.setGiView`), and `Atlantis.Editor` Viewport `View` menu.
- Support Forward `mobileLocal64` debug modes (`DiffuseGiOnly`, `WorldWeight`, `CascadeCoverage`, `FarFieldSkyVis`) without expanding `pbr_ibl` push constants (`128 B`) or descriptors.
- Commit a versioned `tests/performance/gi_regression_baseline.json` contract (`atlantis.gi_regression_baseline/1`) enforced by a headless Vulkan GPU test suite (`[vulkan][gpu][gi_baseline]`, wired into Linux Tier 2 Fatal-VVL CI) and an automated hardware perf/quality runner (`tools/perf/run_gi_regression.py`).

## Non-Goals

- New GI rendering algorithms, lighting models, probe/surfel data formats, or post-process debug overlays.
- Adding a second graphics backend, touching RHI/Vulkan Backend/RenderGraph public contracts, or modifying C ABI `< v1.41` structs.
- Adding GPU-timing hard-fail gates to Linux `lavapipe` CI (CPU software rasterizer timings are non-representative; CI enforces exact VRAM, quality, debug-view, and VVL gates, while hardware timing checks run via `tools/perf/run_gi_regression.py` against `gate_policy.json` tolerances).
- New third-party libraries or NuGet packages.

## Requirements

### Functional

- **R1 — Closed Unified `GiDebugView` Vocabulary (`0..10`):**
  - `0 = Off` (final shaded output; byte-identical fast path to pre-0358).
  - `1 = DiffuseGiOnly` (blended diffuse GI response `kd * baseColor / pi * blendedIrr`).
  - `2 = WorldWeight` (world probe Near+Far blend weight `ww` grayscale).
  - `3 = SurfelWeight` (Surfel / Screen Probe weight `ws` grayscale).
  - `4 = SurfelGiOnly` (Surfel / Screen-only diffuse GI response).
  - `5 = CascadeCoverage` (false-color GI source: Cyan = Surfel/Screen `ws >= 0.5`, Green = Near probe, Yellow = Far probe, Magenta = Spec 0352 Far-Field outside probes, Dark Red = unoccluded Sky SH fallback).
  - `6 = FarFieldSkyVis` (Spec 0352 diagnostic: `R = skyVis`, `G = specSkyVis`, `B = farFieldWeight`; black when Far-Field is inactive).
  - `7 = SurfelBentAo` (Surfel bent-normal AO & coverage diagnostic: `rgb = surfelBentAo` tinted by `ws`; dark blue where Surfel is inactive).
  - `8 = SpecularGiOnly` (hybrid Specular GI `specNew * specularVis * specWeight`).
  - `9 = SpecularWeight` (Specular GI blend confidence weight).
  - `10 = SpecularHitSource` (Green = SSR, Cyan = Near ROMA, Yellow = Far ROMA, Dark Blue = Sky).
  - When a Diffuse debug view (`1..7`) is active on Deferred, Specular GI compose MUST be bypassed so it never overwrites the Diffuse diagnostic buffer.
  - When a Specular debug view (`8..10`) is active while Specular GI is inactive (e.g. `Low` / `Off` / Forward), rendering MUST stay valid (black/no-op, zero crashes, zero VVL errors).
- **R2 — Forward `mobileLocal64` Debug View Parity:**
  - `pbr_ibl.slang` and `pbr_ibl_normal_map.slang` (`ATLANTIS_TRANSPARENT_GI`) MUST read a 3-bit debug selector from `probeParamsBuf[0].surfaceCacheInfo.w` bits `5..7` (`0` = Off) and render `DiffuseGiOnly` (`1`), `WorldWeight` (`2`), `CascadeCoverage` (`5`), and `FarFieldSkyVis` (`6`) with zero push-constant or descriptor growth.
- **R3 — Additive C ABI `v1.41` & CLI Surface:**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` `38u -> 39u` (strictly additive, C11 clean).
  - Add `AtlantisGiDebugView` enum (`0..10`), fixed-size `struct_size`-guarded `AtlantisGiStatsV1` struct (render path, quality tier, diffuse/specular modes, debug view, active feature bitmask, exact Diffuse & Specular GI VRAM bytes, Near ROMA resolution, Near/Far surface record counts, Far-Field `dimX/dimZ/slots`, Surfel capacity, Area Light count).
  - Add `atlantis_rt_set_gi_debug_view`, `atlantis_rt_get_gi_debug_view`, and `atlantis_rt_get_gi_stats` with invalid-argument & thread-guard validation matching existing C ABI contracts.
  - Add `--gi-debug-view <name>` startup option to `atlantis_runtime` CLI (`cli.h/.cpp` + `main.cpp`).
- **R4 — C# SDK, `atlantis.remote/1`, and `Atlantis.Editor` Viewport Integration:**
  - Wrap `GiDebugView`, `GiStats`, `TrySetGiDebugView`, `GetGiDebugView`, and `GetGiStats` in `Atlantis.Engine` (`NativeMethods.cs`, `NativeTypes.cs`, `NativeRuntimeBridge.cs`, `GameHost.cs`, `Interfaces.cs`).
  - Extend `atlantis::connection::RuntimeControl` & `atlantis.remote/1` (additive, backward-compatible: `RuntimeStatus::supportsGiDebugView`, `control.giState`, `control.setGiView`) with C++/C# codecs, conformance vectors (`tests/csharp/conformance/codec_vectors.jsonl`), and `docs/architecture/remote_protocol.md` update.
  - Expose a **GI Debug** selector (`Off` + 10 views) and **GI Quality** tier selector (`Off / Low / Medium / High`) with live GI VRAM/status readout in `Atlantis.Editor`'s Viewport `View` menu (disabled cleanly when connected to an older runtime without `supportsGiDebugView`).
- **R5 — Automated Mobile & Desktop GI Performance & Quality Regression Baseline:**
  - Commit `tests/performance/gi_regression_baseline.json` (`schema = "atlantis.gi_regression_baseline/1"`) specifying normative VRAM ceilings (`Desktop High Deferred <= 20.0 MiB Diffuse / <= 34.0 MiB Specular`, `Desktop Medium <= 18.0 MiB / <= 21.0 MiB`, `Desktop Low <= 12.0 MiB / 0 B`, `Mobile Low Forward <= 3.0 MiB / 0 B`), quality invariant thresholds (Cornell multi-bounce chroma ratio, Specular reflection energy, 48 m Far-Field cave sky-leak crush & warm bounce, non-degenerate debug views, zero NaN/Inf), shader/SSBO ceilings (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`, `resolve.slang == 4` SSBOs), and Bistro `1920×1080` Deferred High reference timings (`gpu_span_ms p50 = 8.394 ms`, `world_probe_update p50 = 0.115 ms`, `specular_gi_trace p50 = 1.144 ms`, `upload_bytes = 0 B`).
  - Implement headless Vulkan GPU regression suite `tests/vulkan_backend/gi_regression_baseline_gpu_tests.cpp` (`[vulkan][gpu][gi_baseline]`) loading `gi_regression_baseline.json` and verifying all 4 VRAM budgets at `1920×1080`, Deferred + Forward quality invariants, and all 10 debug views under Fatal VVL; run it in `tools/ci/linux/run_tier2.sh`.
  - Provide `tools/perf/run_gi_regression.py` to run headless quality/VRAM checks + optional hardware `--benchmark bistro` (`Deferred High/Medium/Low` & `Forward Low`) and emit machine-readable JSON + Markdown pass/fail verdict against `gi_regression_baseline.json`.

### Non-functional

- **Performance:** `GiDebugView::Off` (`0`) MUST add `<= +0.05 ms` (target `0.00 ms`) on Bistro `1920×1080` Deferred High (`gpu_span_ms p50` delta `<= +0.10 ms` vs `8.394 ms`), and `0 B` steady-state `upload_bytes`.
- **Memory:** `+0 B` GPU VRAM across all Desktop and Mobile GI tiers (`Desktop High <= 20.0 MiB` Diffuse, `Mobile Forward Low < 3.0 MiB`).
- **Portability:** Pure Vulkan 1.0 (`OpCapability Shader`), `resolve.slang` remains at `4` fragment SSBOs, `+0` shader permutations (`VS <= 66`, `VS+FS <= 274`, `CS <= 21`, Android `88/3`), Windows + Linux Headless + Android `arm64-v8a` (`-Werror` clean).

## Proposed Design

- **Renderer (`src/renderer/`):** Extend `WorldProbeDebugMode` (`0..7`), introduce `GiDebugView` (`0..10`) + helper splitters (`worldProbeDebugModeFor()`, `specularGiDebugModeFor()`, `suppressSpecularComposeFor()`), add `ViewEffectsSettings::giDebugView`, and populate `LiveViewGiStats` from `ProbeWorldGiResources` / `SpecularGiResources` (zero extra allocations). Stamp Forward debug bits (`0..7`) into `WorldProbeParamsGpu::surfaceCacheInfo[3]` bits `5..7` (`kWorldProbeDebugShift = 5U`, `kWorldProbeDebugMask = 7U << 5U`).
- **Shaders (`shaders/`):** Extend `resolve.slang` (`resolve.padding == 5u, 6u, 7u`) inside the existing cold `if (resolve.padding != 0u)` block so the shaded path stays byte-identical. Add a single uniform `if (fwdDebug != 0u)` tail branch in `pbr_ibl.slang` / `pbr_ibl_normal_map.slang` (`ATLANTIS_TRANSPARENT_GI`) handling modes `1, 2, 5, 6`.
- **Runtime, C ABI & Remote (`src/runtime/`, `src/connection/`, `src/remote/`):** Store `giDebugView_` on `RuntimeApplication`, expose `setGiDebugView()`, `giDebugView()`, `giStats()`, wire C ABI `v1.41` (`atlantis_rt_*`), CLI `--gi-debug-view`, and `RuntimeControl` (`control.giState`, `control.setGiView`).
- **Managed SDK & Editor (`src/csharp/`, `src/editor_app/`):** Add `GiDebugView` / `GiStats` wrappers in `Atlantis.Engine`, `GiState` / `SetGiView` in `Atlantis.Gameplay` + `Codec.cs`, and `MainWindow.GiDebug.cs` + `EditorWorker.GiDebug.cs` adding the GI Debug / Quality submenu & live VRAM readout under Viewport `View`.
- **Automated Regression Baseline (`tests/performance/`, `tests/vulkan_backend/`, `tools/perf/`, `tools/ci/linux/`):** Commit `gi_regression_baseline.json`, add `gi_regression_baseline_gpu_tests.cpp` (`[gi_baseline]`), wire into `run_tier2.sh`, and add `tools/perf/run_gi_regression.py`.

## Architectural Impact

- **Yes — Additive C ABI `v1.41`, `RuntimeControl` / `atlantis.remote/1` protocol extension, and committed GI baseline schema:** Recorded in [ADR 0392](../adr/0392-gi-debug-view-contract-and-headless-gi-regression-baseline.md) (extending [ADR-0106](../adr/0106-attachable-runtime-transport-and-control.md) D3, [ADR 0372](../adr/0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md), and [ADR 0386](../adr/0386-packed-far-field-dual-layer-horizon-sky-visibility-and-macro-bounce.md)). Zero changes to RHI, Vulkan Backend, RenderGraph, or module dependency direction.

## Alternatives Considered

1. **Separate debug-only shader permutations (`resolve_debug_*`):** Rejected — violates `+0` shader permutation budget and risks divergence from production shading values.
2. **Editor-only screenshot diagnostics (`captureGiDiagnostic` RPC):** Rejected — single-frame static captures cannot debug live temporal convergence, surfel scrolling, or camera movement; live toggle on the real viewport is strictly superior and reuses existing push constants.
3. **Hard-failing Linux `lavapipe` CI on GPU milliseconds:** Rejected — software rasterizer timings fluctuate by >30% on shared runners; gating exact VRAM bytes, quality ratios, debug-view integrity, and Fatal VVL in CI while verifying hardware GPU timings via `run_gi_regression.py` gives zero false positives.

## Testing & Verification Plan

- **Unit & Shader Budget Tests:** `atlantis_shader_system_tests` (`+0` permutations, `4` SSBOs), `atlantis_renderer_tests "[diffuse_gi]"` (mapping + bit packing + stats), `atlantis_runtime_tests` (CLI `--gi-debug-view` parsing), `atlantis_remote_tests` & `conformance_tests` (`codec_vectors.jsonl` byte parity), C# `Atlantis.Gameplay.Tests`, `Atlantis.Engine.Tests`, `Atlantis.Editor.Tests`.
- **Headless GPU & C ABI Tests (Windows Release + Debug `ATLANTIS_VVL_FATAL=1` + Linux Tier 2 CI):** `gi_regression_baseline_gpu_tests.cpp` (`[gi_baseline]`), `runtime_capi_tests` (v1.41 debug views + `AtlantisGiStatsV1` VRAM/flags checks on Deferred High & Forward Low), `capi_header_c11_test.c`.
- **Image Regression & Cross-Platform Build:** `atlantis_image_regression_tests` (`0` golden regressions with `Off`), Android `arm64-v8a` (`-Werror` clean).
- **Hardware Performance Verification:** `tools/perf/run_gi_regression.py --mode full` (includes idle-GPU Bistro `1920×1080` Deferred High benchmark verifying `<= +0.10 ms` delta and `18.62 MiB <= 20.0 MiB`).

## Risks & Open Questions

- **`resolve.slang` VGPR pressure in new cold debug branches (`5..7`):** Mitigated by keeping debug-only logic strictly inside the uniform `if (resolve.padding != 0u)` early-return block and tracking only scalar `nearGeo` / `farFieldWeight` already live in registers; verified via Bistro `gpu_span_ms p50`.
- **Wire compatibility with older runtimes:** Mitigated by advertising `RuntimeStatus::supportsGiDebugView` and returning `Unsupported` gracefully when calling an older runtime.

## Out of Scope / Future Work

- 3D world-space probe sphere / surfel disk wireframe gizmos (candidate follow-up if needed after pixel-accurate debug views ship).
- Automated Android on-device GPU timing lab (requires dedicated Android CI runner hardware).
