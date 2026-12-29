# ADR 0392: Unified GI Debug View Contract, `atlantis.remote/1` GI Control Extension & Headless GI Regression Baseline

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Atlantis Maintainer
- **Acceptance:** Maintainer, 2026-12-30 (joint Spec 0358 + ADR 0392 + Plan 0358 sign-off)
- **Related Spec:** [Spec 0358](../specs/0358-gi-visual-debug-views-and-regression-baseline.md)
- **Extends:**
  - [ADR-0106](0106-attachable-runtime-transport-and-control.md) D3 (`RuntimeControl` & `atlantis.remote/1` surface)
  - [ADR 0372](0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md) (Unified GI quality tiers & C ABI switching)
  - [ADR 0386](0386-packed-far-field-dual-layer-horizon-sky-visibility-and-macro-bounce.md) (Packed Far-Field Sky Visibility)

## Context

Atlantis now ships a full Desktop + Mobile GI stack (Near/Far ROMA, Surfels + bent-normal AO, hybrid Specular GI, Area Lights / Emissive Cards, Forward `mobileLocal64`, Froxel Volumetric Fog GI, and Dual-Layer Far-Field Sky Visibility), yet debug modes remain internal test enums and GI VRAM/quality/performance budgets lack a single machine-readable regression contract. Exposing live GI inspection to `Atlantis.Editor`, C ABI applications, and automated regression checks must preserve strict Vulkan 1.0 constraints (`+0` shader permutations, `+0` descriptors, `resolve.slang` locked at `4` fragment SSBOs, `128 B` Forward push constants) and maintain wire/ABI compatibility with existing clients.

## Decision

1. **Zero-Permutation, Zero-Descriptor Unified `GiDebugView` (`0..10`) Encoding:**
   - A single closed `GiDebugView` enum (`0..10`) maps deterministically onto existing push-constant/params fields:
     - Deferred Diffuse (`1..7`) uses existing `ResolvePush::padding` (`uint32_t`) and bypasses Specular GI compose so Specular output never obscures Diffuse diagnostics.
     - Deferred Specular (`8..10`) sets `ResolvePush::padding = 0` and writes `1..3` to existing `SpecularComposePush::flagsAndDebug.y`.
     - Forward `mobileLocal64` (`ATLANTIS_TRANSPARENT_GI`) reads a 3-bit selector (`0..7`) packed into previously unused bits `5..7` of `WorldProbeParamsGpu::surfaceCacheInfo[3]` (`kWorldProbeDebugShift = 5U`), keeping `pbr_ibl` push constants at `128 B` and descriptors unchanged.
   - Mode `0` (`Off`) executes the byte-identical shaded path with zero additional GPU memory or passes.

2. **Additive C ABI `v1.41` (`AtlantisGiDebugView` + Fixed-Size `AtlantisGiStatsV1`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `39u` with three additive entry points (`atlantis_rt_set_gi_debug_view`, `atlantis_rt_get_gi_debug_view`, `atlantis_rt_get_gi_stats`) and a `struct_size`-versioned `AtlantisGiStatsV1` snapshot mirroring `AtlantisAnimationStats` / `AtlantisVfxStats`. All `v1.38` callers remain binary-compatible.

3. **Additive `RuntimeControl` & `atlantis.remote/1` GI Control RPC (Extends ADR-0106 D3):**
   - Advertise capability via optional `RuntimeStatus::supportsGiDebugView` (omitted when false, matching `renderDocAttached` in ADR-0233).
   - Add two optional RPCs on `RuntimeControl` (`control.giState` returning current debug view, quality tier, and `GiRuntimeStats`; `control.setGiView` applying optional debug view and/or quality tier and returning the settled `GiState`), with default `Unsupported` base implementations, byte-identical C++/C# codecs verified by `tests/csharp/conformance/codec_vectors.jsonl`, and documentation in `docs/architecture/remote_protocol.md`.
   - `Atlantis.Editor` controls live GI debug views and quality tiers exclusively through `RemoteSession.Control` (`EditorWorker`), keeping Editor App zero-native-dependency and gracefully degrading on older runtimes.

4. **Two-Tier Machine-Readable GI Regression Contract (`tests/performance/gi_regression_baseline.json`):**
   - Commit schema `atlantis.gi_regression_baseline/1` holding exact VRAM ceilings (`Desktop High/Medium/Low Deferred`, `Mobile Low Forward`), deterministic linear-HDR quality ratios (Cornell bounce, Specular reflection, 48 m Far-Field cave sky occlusion, debug view non-degeneracy, zero NaN/Inf), shader/SSBO caps, and hardware Bistro `1920×1080` timing baselines.
   - **CI Tier 2 (`lavapipe` + Fatal VVL):** Enforces all VRAM, quality, debug-view, and VVL gates via `tests/vulkan_backend/gi_regression_baseline_gpu_tests.cpp` (`[gi_baseline]`) wired into `tools/ci/linux/run_tier2.sh`.
   - **Hardware Perf Sweep (`tools/perf/run_gi_regression.py`):** Runs both the headless `[gi_baseline]` suite and hardware `--benchmark bistro` profiles against `gi_regression_baseline.json` (`+10% / +0.25 ms` GPU tolerance aligned with `tests/performance/gate_policy.json`), producing JSON + Markdown reports.

## Consequences

### Positive

- Live GI debugging works identically across `Atlantis.Editor`, C ABI / C# Engine apps, and headless CLI captures with `+0` VRAM, `+0` descriptors, and `+0` shader permutations.
- Every future rendering/GI PR is automatically guarded in Linux Tier 2 CI against Mobile (`< 3.0 MiB`) and Desktop (`<= 20.0 MiB`) VRAM creep, quality regressions, broken debug modes, and VVL errors.
- Programmatic `AtlantisGiStatsV1` eliminates brittle log scraping in tests and tools.

### Negative / Trade-offs

- Adds two optional RPCs to `atlantis.remote/1` and requires maintaining C++/C# conformance vectors (bounded, ~150 LOC across codecs).
- Forward `mobileLocal64` debug view supports the 4 Forward-applicable modes (`DiffuseGiOnly`, `WorldWeight`, `CascadeCoverage`, `FarFieldSkyVis`); Surfel/Specular-only modes render gracefully as dark/no-op on Forward since those subsystems do not run on Forward.

## Alternatives Considered

- **Encode debug views via `ViewportOverlay`:** Rejected — `ViewportOverlay` draws vector geometry atop the final frame and cannot override internal G-Buffer resolve or Specular compose outputs.
- **Store GI baselines inside `tests/performance/gate_policy.json`:** Rejected — `gate_policy.json` governs Spec 0060 multi-session Bistro host gate statistics; keeping GI-specific VRAM/quality/debug-view baselines in a dedicated `gi_regression_baseline.json` avoids coupling GI quality tests to Spec 0060 gate calibration.
- **Keep `Atlantis.Editor` GI debug out of `atlantis.remote/1` (CLI-only):** Rejected — leaves artists unable to toggle GI views live in the Editor viewport, which is a primary goal of Wave 16D.
