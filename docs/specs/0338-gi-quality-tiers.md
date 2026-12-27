# Spec 0338: Real-Time GI Quality Tiers (`Off / Low / Medium / High`) (Wave 14C)

- **Status:** Approved
- **Author:** AI Agent
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0338](../plans/0338-gi-quality-tiers.md)
- **Approval:** Approved (owner, 2026-12-27; joint Spec 0338 + ADR 0372 + Plan 0338 approval; Q1/Q2 confirmed as recommended)
- **Related ADR(s):** [ADR 0372](../adr/0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md) (extends [ADR 0321](../adr/0321-two-cascade-packed-world-probe-ssbo-and-far-field-gi.md), [ADR 0323](../adr/0323-capi-v1-18-render-options-and-managed-host-selection.md), [ADR 0326](../adr/0326-persistent-world-space-surfel-gi-and-packed-resolve-bindings.md), [ADR 0343](../adr/0343-hybrid-half-res-specular-gi-compute-trace-and-roma-fallback.md), [ADR 0351](../adr/0351-capi-v1-24-specular-gi-options-and-editor-selector.md), [ADR 0369](../adr/0369-specular-gi-lds-pair-packed-variance-and-two-pass-atrous.md))

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Wave 14C introduces a single, end-to-end **GI Quality Tier** system (`Off`, `Low`, `Medium`, `High`) across `Atlantis Renderer`, `Atlantis Runtime` & CLI, `atlantis_runtime_capi` (`v1.28`), `Atlantis.Engine` C# SDK, and `Atlantis.Editor`. Each tier maps deterministically to a pure `GiQualityProfile` controlling Diffuse GI mode, Far 64 m Cascade enablement/stride, Surfel pool/tile/update budgets, and Hybrid Specular GI resolution (`1/4` vs `1/2`), SSR step budget, roughness cutoff, and SVGF filter pass count—delivering monotonic GPU frame-time and VRAM scaling (`Off < Low < Medium < High`) with **+0 new shaders**, **0 Android manifest changes**, **0 `atlantis.remote/1` wire changes**, and **100% backwards compatibility** for explicit `--diffuse-gi` / `--specular-gi` callers and v1.0–v1.27 C ABI binaries.

## Motivation / Problem Statement

After Waves 7–14B ([Spec 0335](0335-specular-gi-svgf-denoiser-and-dynamic-emissive-linkage.md), [Spec 0336](0336-foliage-vfx-and-fog-worldprobe-gi.md)), Atlantis's full real-time GI stack (`ProbeSurfel` 32K surfels + Near/Far ROMA-2Z + half-res 2-pass SVGF `SpecularGiMode::Hybrid` + water/transparent/foliage/fog/VFX GI) runs only at fixed maximum quality (~48 MiB GI VRAM at 1080p) or binary on/off toggles. Games and Editor users lack:
1. A single quality-preset knob (`Off / Low / Medium / High`) scaling Surfel budget, Far Cascade, and Specular GI resolution/rays/denoiser passes for entry, mid-range, and high-end GPUs.
2. Live mid-session GI quality switching in `atlantis_runtime_capi` and `Atlantis.Engine` (e.g., in-game graphics settings menu) without restarting the native process.
3. A top-level GI Quality preset selector in `Atlantis.Editor` (`Scene Rendering`) and `--gi-quality` CLI flag on `atlantis_runtime` (including `--benchmark`).

## Goals

- Define a closed 4-tier `GiQualityTier` (`Off / Low / Medium / High`) and deterministic `GiQualityProfile` with strict monotonic VRAM and GPU time progression (`Off < Low < Medium < High`) at 1080p Bistro.
- Support quarter-resolution (`1/4 × 1/4`) + 1-pass variance-guided SVGF filtering in the existing Specular GI shaders with **+0 new SPIR-Vs** and bit-identical half-resolution (`High`) output.
- Expose startup and live runtime GI quality switching via additive C ABI `v1.28` (`AtlantisRenderOptions::gi_quality_tier` + `atlantis_rt_set/get_gi_quality_tier`) and `Atlantis.Engine` (`GameHostOptions.GiQualityTier`, `IRenderDiagnostics.ActiveGiQualityTier / SetGiQualityTier`).
- Expose `--gi-quality off|low|medium|high` on `atlantis_runtime` and `Atlantis.Editor`, plus a **GI Quality** selector in `Atlantis.Editor`'s `Scene Rendering` card.
- Preserve bit-identical behavior for `Off` / `Legacy`, explicit `--diffuse-gi`/`--specular-gi` launches (which use `High` profile tuning), `169/169` image goldens, Android `65/0` shader manifest, and `atlantis.remote/1` wire conformance.

## Non-Goals

- Adding new SPIR-V manifest entries, changing `kDeferredGiBudget` (`26 MiB`) or `kDeferredSpecularGiBudget` (`30 MiB`), or altering `atlantis.remote/1` wire messages.
- Custom per-parameter sliders (Surfel count, SSR steps, roughness cutoff) in Editor UI or C ABI.
- Android Deferred/GI compute execution or new NuGet/third-party dependencies.

## Requirements

### Functional

- **R1 — Renderer `GiQualityTier`, `GiQualityProfile`, and Scalable Resource Allocation (`atlantis::renderer`):**
  - Add `enum class GiQualityTier : std::uint8_t { Off = 0, Low = 1, Medium = 2, High = 3 };` and `struct GiQualityProfile` with `constexpr GiQualityProfile giQualityProfile(GiQualityTier) noexcept` in `src/renderer/include/atlantis/renderer/diffuse_gi.h`:

| Tier | Diffuse Mode | Far Cascade | Near / Far Stride | Surfel Pool / Tile Entries | Surfel Updates (Steady / Warmup) | Specular Mode | Specular Div | Max SSR Steps | Max Roughness | Specular Filter |
|---|---|---|---|---|---|---|---|---|---|---|
| `Off` | `Legacy` | Off | — | `0 / 0` | `0 / 0` | `Off` | — | — | — | — |
| `Low` | `ProbeWorld` | **Off** (Near 16 m only) | `4 / —` | `0 / 0` | `0 / 0` | `Off` | — | — | — | — |
| `Medium` | `ProbeSurfel` | **On** | `4 / 12` | `16,384 / 131,072` | `2,048 / 4,096` | `Hybrid` | **4 (`1/4 × 1/4`)** | `12` | `0.50` | **1-pass SVGF** |
| `High` | `ProbeSurfel` | **On** | `4 / 8` | `32,768 / 262,144` | `4,096 / 8,160` | `Hybrid` | **2 (`1/2 × 1/2`)** | `24` | `0.60` | **2-pass A-Trous** |

  - Add `GiQualityTier giQualityTier = GiQualityTier::High;` to `ViewEffectsSettings` and `DeferredKey` so existing explicit `DiffuseGiMode`/`SpecularGiMode` callers remain 100% bit-identical to `High` and live tier changes cleanly retire and reallocate GPU resources on the next frame.
  - Parameterize `ProbeWorldGiResources::prepare(...)` and `estimateProbeWorldBudgetBytes(...)` with optional `maxSurfels = kSurfelMaxCount`, `maxTileEntries = kSurfelMaxTileEntries` (`surfelMetaBuffer` retains its 160 KiB fixed header/free-stack/queue layout per `kMetaUpdateQueueBase`), store `surfelMaxCount`, `surfelMaxTileEntries`, `surfelMaxUpdates`, `surfelWarmupUpdates`, and propagate them through `makeSurfelParams()` and `makeFrameInput()`.
  - Parameterize `SpecularGiResources::prepare(...)` and `estimateSpecularGiBudgetBytes(...)` with optional `resolutionDivisor = 2U` (accepting `2U` or `4U`), store `resolutionDivisor`, `twoPassFilter`, `maxSsrSteps`, `maxRoughness`, and propagate `DeferredSpecularGiInput::twoPassFilter` into `Renderer::drawFrame()`.
  - `prepareDeferredLive()` applies `giQualityProfile(effects.giQualityTier)`: disables Far Cascade allocation when `!profile.farCascadeEnabled` (even if a cached `SceneSurfaceCacheUpload` contains `farCascade`), applies Surfel pool/update/stride budgets, and applies Specular divisor/steps/roughness/filter passes.

- **R2 — Zero-New-Shader Quarter-Res & Single-Pass Specular GI Shader Parameterization:**
  - `shaders/diffuse_gi/specular_gi_common.slang` adds `kSpecFlagQuarterRes = 1u << 8u`, `specTraceScale(uint flags)` (`4` when set, else `2`), and extends `specTraceSubpixelOffset(float baseRough, uint frameIdx, int scale)` (identical `2×2` pattern for `scale == 2`, `4×4` low-discrepancy pattern for `scale == 4`, `(0,0)` for smooth mirrors `< 0.12`).
  - `specular_gi_trace.comp.slang` and `specular_gi_filter.comp.slang` replace hardcoded `* 2` full-res pixel indexing with `* scale`. `specular_gi_filter.comp.slang` guards variance buffer output with `if (!isSecondPass && (push.flags & 1u) == 0u)` so single-pass `Medium` filtering executes Pass 0 (`stepSize = 1, passIndex = 0, flags = 1`, mirror firefly rejection + variance-guided bilateral kernel) without out-of-bounds writes to `dummyUintBuffer`.
  - `specular_gi_compose.slang` reads `bit 3` (`8u`) of `push.flagsAndDebug.x` (`quarterRes`) to derive `scale` (`4` vs `2`) for bilateral upsample coordinate mapping and `tapFull = min(hp * scale + tapOff, ext - 1)`.
  - `Renderer::drawFrame()` gates the 2-pass A-Trous filter on `sg.twoPassFilter && sg.prevSpecBuffer && sg.prevVarianceBuffer`; single-pass dispatches `stepSize = 1, passIndex = 0, flags = 1` writing `filteredSpecBuffer` directly.

- **R3 — Runtime, CLI & Live Tier Reconfiguration (`atlantis_runtime` / `RuntimeApplication`):**
  - Add `std::optional<GiQualityTier> giQualityTier;` to `BootstrapConfig` and `CommandLineResult`; add `--gi-quality off|low|medium|high` to `src/runtime/cli.cpp` (scene and `--benchmark` modes).
  - Enforce fail-fast CLI validation: `--gi-quality` rejects duplicate/unknown values, is mutually exclusive with `--diffuse-gi` and `--specular-gi`, and requires `--render-path deferred` for `low|medium|high` (`off` allowed on any render path).
  - In `RuntimeApplication`:
    - When initialized with `config.giQualityTier`, resolve `diffuseGiMode_`, `specularGiMode_`, and `giQualityTier_` from `giQualityProfile(...)` (`std::nullopt` retains `High` profile tuning for explicit `diffuseGiMode`/`specularGiMode`).
    - Skip Far Cascade CPU voxel scrolling/sync when active profile has `!farCascadeEnabled`.
    - Add `bool setGiQualityTier(GiQualityTier tier)` and `std::optional<GiQualityTier> giQualityTier() const noexcept` (live runtime switching on `Deferred` views): updates `giQualityTier_`, `diffuseGiMode_`, `specularGiMode_`, preserves `diffuseGiVoxelCache_`/`diffuseGiSurfaceCache_` across `Off` transitions (zero GPU VRAM while `Off`), and on cold `Deferred + Off -> Low/Medium/High` lazily extracts `PickMeshGeometry` from the loaded catalog once to build `diffuseGiSurfaceCache_` + `diffuseGiVoxelCache_` cleanly. Returns `false` if `tier != Off` on non-`Deferred` or Android runtimes.

- **R4 — Additive Binary-Compatible C ABI `v1.28` (`atlantis_runtime_capi`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `28u` (`1.28.0`) in `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`.
  - Add `AtlantisGiQualityTier` (`DEFAULT = 0, OFF = 1, LOW = 2, MEDIUM = 3, HIGH = 4`) and append `uint32_t gi_quality_tier;` to `AtlantisRenderOptions` (`28 B -> 32 B`).
  - `createRuntimeInternal()` accepts `struct_size` of `16 B` (v1.24), `28 B` (v1.26), or `32 B` (v1.28). When `gi_quality_tier != ATLANTIS_GI_QUALITY_DEFAULT`: reject unknown values (`> 4`), reject combination with non-default `diffuse_gi_mode != LEGACY` or `specular_gi_mode != OFF`, and reject `>= LOW` when `render_path != DEFERRED` (`ATLANTIS_RESULT_INVALID_ARGUMENT`).
  - Add `atlantis_rt_set_gi_quality_tier(AtlantisRuntime* rt, uint32_t gi_quality_tier)` (accepts `OFF..HIGH`; returns `ATLANTIS_RESULT_INVALID_ARGUMENT` for `DEFAULT` or `> HIGH`, `ATLANTIS_RESULT_REFUSED` if `LOW..HIGH` on non-Deferred/Android) and `atlantis_rt_get_gi_quality_tier(const AtlantisRuntime* rt, uint32_t* out_gi_quality_tier)`.

- **R5 — Managed `Atlantis.Engine` C# SDK Parity & Live API:**
  - Add `public enum GiQualityTier : uint { Default = 0u, Off = 1u, Low = 2u, Medium = 3u, High = 4u }` in `RenderDiagnostics.cs` and `public GiQualityTier GiQualityTier { get; set; } = GiQualityTier.Default;` on `GameHostOptions` (`GameTypes.cs`).
  - Validate in `GameHost.Run()` identically to C ABI (`R4`). Update `NativeRenderOptions` (`32 B`) and `NativeRuntimeBridge.Create()` to require native ABI `>= 1.28` only when `GiQualityTier != Default` (preserving v1.11–v1.27 compatibility).
  - Add default-implemented members `GiQualityTier ActiveGiQualityTier => GiQualityTier.Default;` and `bool SetGiQualityTier(GiQualityTier tier) => false;` on `IRenderDiagnostics`, backed by `atlantis_rt_get/set_gi_quality_tier` on `LiveRenderDiagnostics` (gated on `_abiMinor >= 28u`).

- **R6 — `Atlantis.Editor` CLI Propagation & Interactive GI Quality Selector:**
  - Add `--gi-quality off|low|medium|high` to `Program.cs` (mutually exclusive with `--diffuse-gi`/`--specular-gi`, requires `--render-path deferred` for `low|medium|high` and an Editor-owned Runtime) and propagate `GiQualityTier` through `EditorOptions`, `RuntimeLaunch`, `RuntimeProcess.BuildArguments()`, `MainWindow.Viewport.cs`, `MainWindow.SavedScenes.cs`, `MainWindow.SceneSwitch.cs`, `SavedSceneWorkspace.cs`, and `SavedSceneWorkspaceReuse.cs`.
  - Add a **GI Quality** selector (`Off`, `Low (WorldProbe Near)`, `Medium (Surfel 16K + Spec 1/4)`, `High (Surfel 32K + Spec 1/2)`, plus `Custom` when explicit modes diverge) in `MainWindow.PostProcessing.cs` (`AutomationProperties.Name = "Scene GI Quality"`). Changing GI Quality uses the existing `AskToLeave` + camera-preserving owned-Runtime restart flow (`MainWindow.RenderDoc.cs`), auto-enabling `RenderPath = "deferred"` for `low/medium/high` and clearing explicit `DiffuseGiMode`/`SpecularGiMode`. Selecting an explicit Diffuse or Specular mode clears `GiQualityTier = null` (displaying `Custom` unless matching a tier), while active tiers reflect their effective Diffuse/Specular modes in the dropdowns.

### Non-functional

- **Performance:** Bistro `1920×1080` `gpu_span p50` strictly ordered `Off < Low < Medium < High`, with `High` within `<= +0.05 ms` of pre-Wave 14C `ProbeSurfel + SpecHybrid` (no regression).
- **Memory:** 1080p GI VRAM strictly ordered `Off (0 B) < Low (~10.3 MiB) < Medium (~35.8 MiB) < High (~47.9 MiB)`, all within existing `kDeferredGiBudget` (`26 MiB`) and `kDeferredSpecularGiBudget` (`30 MiB`).
- **Portability:** `+0` new shaders; all modified Specular GI SPIR-Vs pass `spirv-val --target-env vulkan1.0` (`OpCapability Shader` only); Android `arm64-v8a` builds cleanly (`-Werror`) with `65/0` manifest unchanged.

## Proposed Design

See [ADR 0372](../adr/0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md) for the `GiQualityProfile` contract, prefix-sized `AtlantisRenderOptions` v1.28 extension, live Deferred tier switching, and zero-new-shader quarter-res Specular GI parameterization.

## Architectural Impact

- Touches `Atlantis Renderer` (`diffuse_gi.{h,cpp}`, `specular_gi.cpp`, `scene_render_pipeline.{h,cpp}`, `deferred_frame.cpp`, `renderer.cpp`), `shaders/diffuse_gi/specular_gi_*`, `Atlantis Runtime` (`bootstrap_config.h`, `cli.{h,cpp}`, `main.cpp`, `runtime_application.{h,cpp}`, `frame_capture.cpp`), `atlantis_runtime_capi` (`v1.28`), `Atlantis.Engine`, and `Atlantis.Editor`.
- Recorded in [ADR 0372](../adr/0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md). No new module dependencies, RHI/Vulkan/RenderGraph core API changes, `atlantis.remote/1` wire changes, or NuGet packages.

## Alternatives Considered

See [ADR 0372](../adr/0372-gi-quality-tiers-profile-capi-v1-28-and-quarter-res-specular.md#alternatives-considered).

## Testing & Verification Plan

1. **CPU / Unit Tests:**
   - `tests/renderer/diffuse_gi_tests.cpp`: verify `giQualityProfile()` values and strict monotonic VRAM estimates (`Off < Low < Medium < High`) for `estimateProbeWorldBudgetBytes` + `estimateSpecularGiBudgetBytes`.
   - `tests/runtime/cli_tests.cpp`: verify `--gi-quality off|low|medium|high` parsing, `--benchmark` support, mutual exclusion with `--diffuse-gi`/`--specular-gi`, and `--render-path deferred` enforcement.
   - `tests/runtime/capi/capi_header_c11_test.c`: verify `minor >= 28u`, `sizeof(AtlantisRenderOptions) == 32u`, `offsetof(..., gi_quality_tier) == 28u`, enum constants, and `atlantis_rt_{set,get}_gi_quality_tier` exports.
   - `tests/tools/project_model/project_model_tests.cpp`, `tests/csharp/Atlantis.Engine.Tests/Program.cs` (`render-options`), `tests/csharp/check_csharp_rules.cmake`, `src/editor_app/tests/Atlantis.Editor.Tests/{DynamicCatalogTests.cs,PostProcessingPanelTests.cs,SavedSceneTests.cs}`, `check_editor_app_packages.cmake`.
2. **GPU & Debug Fatal-VVL Integration Tests:**
   - `tests/vulkan_backend/`: test quarter-res 1-pass Specular GI (`Medium`) vs half-res 2-pass (`High`) convergence, non-zero reflections, bounded luminance, and 16K/2K Surfel pool (`Medium`) + Near-only `Low` (`farCascadeEnabled == false`) under Debug Fatal-VVL (`0` errors).
   - `tests/runtime/capi/runtime_capi_tests.cpp`: test v1.24 (`16 B`), v1.26 (`28 B`), and v1.28 (`32 B`) `AtlantisRenderOptions` compatibility, invalid-arg/refusal cases, and **live mid-session switching** `Off -> Low -> Medium -> High -> Medium -> Low -> Off -> High` with frame stepping and PNG capture under Debug Fatal-VVL (`0` errors).
3. **Full Regression & Performance Gates:**
   - `shader_system` (`uniqueVS <= 64`, `totalGfx <= 264`, `uniqueCS <= 18`, Android `65/0`), SPIR-V 1.0 purity, `image_regression -L gpu` (`169/169`), Android `arm64-v8a` Clang `-Werror`, Bistro `1920×1080` `build-prof` timing & VRAM table across all 4 tiers (`Off < Low < Medium < High`).

## Risks & Open Questions

- **Q1 (Mutual Exclusion of `--gi-quality` / `gi_quality_tier` vs Explicit `--diffuse-gi`/`--specular-gi`):** Reject combining a non-default preset tier with explicit diffuse/specular modes at CLI, C ABI, and C# `GameHostOptions` (while `DEFAULT` preserves full explicit mode control at `High` profile)? **(Recommended: yes)**
- **Q2 (Live Tier Switching in C ABI v1.28 / C# SDK, Owned-Runtime Restart in Editor):** Expose `atlantis_rt_{set,get}_gi_quality_tier` + `IRenderDiagnostics.SetGiQualityTier` for zero-restart in-game graphics menus while keeping `Atlantis.Editor` on its existing camera-preserving owned-Runtime restart with zero `atlantis.remote/1` changes? **(Recommended: yes)**

## Out of Scope / Future Work

- Live GI tier switching over `atlantis.remote/1` for attached Editor sessions.
- Dynamic resolution scaling (DRS) coupled to GI tier auto-tuning or Android mobile GI tier.
