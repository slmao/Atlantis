# Spec 0322: Directional Screen-Space Contact Shadows

- **Status:** Approved
- **Author:** AI Agent (Antigravity)
- **Created:** 2026-12-27
- **Related Plan(s):** [Plan 0322](../plans/0322-directional-screen-space-contact-shadows.md)
- **Approval:** Human maintainer joint sign-off (2026-12-27); implemented on `feat/0313-0315-terrain-water-contact-shadows` (shares additive C ABI `v1.25` with Spec 0321)
- **Related ADR(s):** [ADR 0356](../adr/0356-deferred-resolve-inline-contact-shadows-and-capi-v1-25.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Add opt-in, full-resolution Directional Screen-Space Contact Shadows evaluated inline inside `DeferredResolve` (`shaders/deferred_opaque_probe/resolve.slang`), driven by a trailing `float4 contactShadowParams` in `DeferredFrameConstants` (`80 B → 96 B`, within Vulkan 1.0's `128 B` push-constant limit). Contact shadows ground small and mid-distance props (bushes, fences, sandbags, boulders, vehicles, infantry, building foundations) against terrain where Cascaded Shadow Map texel footprints and normal bias soften or detach shadows, with `0 B` VRAM, `0` new RenderGraph passes, `0` new shader manifest entries, and zero impact when disabled (`strength == 0.0`, default).

## Motivation / Problem Statement

Atlantis's 4-cascade directional shadow map (`2048×2048` atlas, `1024×1024` per cascade) provides strong global shadowing, but at tactical RTS distances (`80–180 m`) or on fine geometry (low shrubs, wooden fence posts, wheels, sandbag rows, small rocks, road curbs):

1. Shadow-map texel sizes in Cascades 2–3 (`15–45 cm/texel`) combined with slope/normal bias cause small props to appear slightly detached or "floating" above the ground.
2. Increasing shadow-map resolution globally multiplies shadow-pass VRAM and rasterization cost without eliminating normal-bias Peter-Panning at contact crevices.
3. Meanwhile, `DeferredResolve` *already* has the full-resolution `D32Sfloat` opaque depth buffer (`binding 4`), reconstructed `worldPosition`, `normal`, `camera.view`, `camera.projection`, and `camera.directionalLights[0].direction` in registers, plus `48 B` of free space in its `80 B` `ResolvePush` push constants.

## Goals

- Eliminate floating/detached prop appearance by tracing short full-resolution screen-space depth rays toward the primary directional sun light in `DeferredResolve` (both standard `deferred/resolve_*` and ProbeWorld/Surfel GI `deferred/resolve_gi_*`).
- Scale ray length smoothly with view distance (`distanceScale`) so both close-up details (`2–15 m`) and distant tactical RTS props (`80–180 m`) receive crisp, stable contact shadows without terrain self-shadowing.
- Require `0 B` additional VRAM, `0` new RenderGraph passes, `0` new pipelines, and `0` new shader manifest entries.
- Remain completely independent of GTAO (works whether GTAO is enabled or disabled).
- Default to Off (`strength == 0.0`) so all existing `165/165` Atlantis image-regression goldens remain bit-for-bit unchanged.
- Expose live runtime configuration through `ViewEffectsSettings`, `DynamicLightHost` (live + `frame_capture` parity), additive C ABI (`AtlantisContactShadowSettings` / `atlantis_rt_set_contact_shadows`), and `Atlantis.Engine.ILightView`.

## Non-Goals

- Contact shadows for local Point/Spot lights (primary directional sun light `directionalLights[0]` only in this spec).
- Forward-path / Android contact shadows (Forward opaque draws do not read a pre-populated full-scene opaque depth buffer; Android uses Forward only and stays untouched).
- Temporal contact-shadow denoising or half-resolution checkerboard tracing (inline full-res 12-step IGN trace keeps VRAM at `0 B` and avoids temporal ghosting on moving units).
- Scene `.ascene` schema serialization changes (runtime/C ABI control first; scene serialization may be proposed separately if needed by Editor App).

## Requirements

### Functional

- **R1 — `DeferredFrameConstants` Push Constant Extension (`80 B → 96 B`):**
  - Append `std::array<float, 4> contactShadowParams{0.0f, 0.8f, 0.25f, 0.012f}` to `atlantis::renderer::DeferredFrameConstants` (`static_assert(sizeof(DeferredFrameConstants) == 96)` <= `128 B` Vulkan 1.0 limit):
    - `x`: `strength` (`[0.0, 1.0]`, default `0.0` = Off)
    - `y`: `lengthMeters` (`[0.05, 8.0]`, base world ray length in meters, default `0.8`)
    - `z`: `thicknessMeters` (`[0.01, 4.0]`, minimum depth-slab thickness in meters, default `0.25`)
    - `w`: `distanceScale` (`[0.0, 0.1]`, additional meters of ray length per meter of camera distance, default `0.012`)
  - Mirror the exact 96-byte layout in `ResolvePush` inside `shaders/deferred_opaque_probe/resolve.slang` (updating `DeferredFrameConstants` pipeline `pushConstantSizeBytes` wherever `deferred/resolve_*` and `deferred/resolve_gi_*` pipelines are created).

- **R2 — Full-Resolution Screen-Space Contact Shadow Trace (`resolve.slang`):**
  - Execute only when `contactShadowParams.x > 0.0`, `camera.directionalLightCount > 0`, `shadow > 0.001`, and `dot(N, L) > 0.0` (exact zero-cost bypass when disabled or already shadowed by CSM).
  - Compute `viewDist = length(worldPosition - camera.cameraWorldPosition)`, adaptive `rayLen = clamp(baseLen + viewDist * distanceScale, baseLen, 6.0)`, and `thick = max(baseThickness, rayLen * 0.25)`.
  - Offset start position along surface normal (`startWorld = worldPosition + N * (0.015 + 0.0005 * viewDist)`) to prevent sloped-terrain and low-poly self-shadowing.
  - Transform `(startWorld, startWorld + L * rayLen)` to view/clip space, clip against the camera near plane, and march `12` steps with Interleaved Gradient Noise per-pixel jitter (`t = (i + jitter) / 12.0`).
  - At each step, compare linear ray depth `rayZ` against `depthImage.SampleLevel(uv, 0.0).r` linear depth `sceneZ`: a valid occlusion hit occurs when `delta = rayZ - sceneZ` satisfies `delta > depthBias && delta < thick` (`depthBias = max(0.01, 0.001 * rayZ)`).
  - Attenuate occlusion smoothly near ray end (`1.0 - smoothstep(0.7, 1.0, t)`) and viewport borders (outer `4%`), and multiply CSM visibility: `shadow *= (1.0 - hitFactor * contactShadowParams.x)`.

- **R3 — Renderer & Runtime Integration (Live + Capture Parity):**
  - Add `ViewContactShadowSettings` (`strength = 0.0f`, `lengthMeters = 0.8f`, `thicknessMeters = 0.25f`, `distanceScale = 0.012f`) to `renderer::ViewEffectsSettings` and populate `DeferredFrameConstants::contactShadowParams` in `SceneRenderPipeline::prepareLiveView()` and `frame_capture.cpp`.
  - Add `ContactShadowSettings` storage + finite-range validation (`setContactShadows` / `clearContactShadows`) to `runtime::DynamicLightHost`, reset cleanly on `clearAll()` / shutdown, and apply on both live and captured frames.

- **R4 — Additive C ABI (`v1.25`) & `Atlantis.Engine` C# SDK:**
  - Add `AtlantisContactShadowSettings` (`struct_size`-validated, `strength`, `length_meters`, `thickness_meters`, `distance_scale`, `flags`) and `atlantis_rt_set_contact_shadows(AtlantisRuntime* rt, const AtlantisContactShadowSettings* settings)` (`nullptr` resets to Off).
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`24u → 25u`, or share `24u` if merged in a single PR with Spec 0321).
  - Add `ContactShadowSettings` readonly record struct (with `Off` and `TacticalOutdoor` presets) to `Atlantis.Engine/LightTypes.cs`, additive default-interface methods `SetContactShadows(in ContactShadowSettings)` / `ClearContactShadows()` on `ILightView`, implementations on `EmptyLightView`, `HeadlessLightView`, and `GameHost` (`0 B/tick` managed allocation).

### Non-functional

- **Performance:** Zero cost when `strength == 0.0`; `<= 0.35 ms` GPU time at `1280×720` when active (12 depth taps only on sun-lit pixels).
- **Memory:** `0 B` GPU VRAM (reuses existing `depthImage` and `ResolvePush`).
- **Portability (within the Vulkan-only Phase 1 constraint):** Pure Vulkan 1.0 Core SPIR-V (`OpCapability Shader`); Windows Deferred-only (`resolve.slang` is excluded from Android group), zero Android impact, zero shader manifest count change, zero Linux code/CI.

## Proposed Design

1. **Shader (`shaders/deferred_opaque_probe/resolve.slang`):** Widen `ResolvePush` from `80 B` to `96 B`, add `evaluateContactShadow()` helper using `camera.view`, `camera.projection`, and `depthImage`, and modulate `shadow` before `evaluateDirectionalLight()` when `contactShadowParams.x > 0.0`.
2. **Renderer (`src/renderer/`):** Widen `DeferredFrameConstants` (`80 → 96 B`), add `ViewContactShadowSettings` to `ViewEffectsSettings`, and thread it through `scene_render_pipeline.cpp` (and verify `pushConstantSizeBytes = sizeof(DeferredFrameConstants)` on both standard and ProbeWorld resolve pipeline creation).
3. **Runtime & C ABI (`src/runtime/`):** Add validated `ContactShadowSettings` to `DynamicLightHost`, apply to `ViewEffectsSettings` in `runtime_application.cpp` and `frame_capture.cpp`, and expose `atlantis_rt_set_contact_shadows`.
4. **C# SDK (`src/csharp/Atlantis.Engine/`):** Add `ContactShadowSettings`, `ILightView` default methods, `NativeContactShadowSettings`, P/Invoke, and `GameHost` forwarding.

## Architectural Impact

- **Yes — widens `DeferredFrameConstants` (`80 → 96 B`), extends `ViewEffectsSettings` and `ILightView`, and adds C ABI `atlantis_rt_set_contact_shadows`.**
- Recorded in [ADR 0356](../adr/0356-deferred-resolve-inline-contact-shadows-and-capi-v1-25.md).
- Does **not** alter RHI interfaces, Vulkan Backend, RenderGraph pass topology, GTAO buffers, or Android builds.

## Alternatives Considered

1. **Packing contact shadows into GTAO's `visibilitySampler` G-channel:** Couples contact shadows to GTAO (fails when GTAO is off), forces half-resolution blurring through GTAO's 4×4 spatial filter (smearing crisp fence/bush contacts), and conflicts with GTAO's existing `Rgba8Unorm` channel packing (`.r` = pow AO, `.g` = temporal raw AO, `.ba` = 16-bit view depth). Rejected.
2. **Adding a separate full-screen Contact Shadow RenderGraph pass + R8 target:** Adds an extra RenderGraph pass, fullscreen target allocation (~1–2 MB VRAM), descriptor binding in `DeferredResolve` (pushing `resolve.slang` toward set 0's `9`-sampler cap when AO + local shadow + IBL are all active!), and extra memory bandwidth. Inline `resolve.slang` tracing costs `0 B` VRAM and `0` bindings.
3. **Ray-traced shadows (`VK_KHR_ray_query`):** Violates Phase 1 Vulkan 1.0 Core SPIR-V constraint. Rejected.

## Testing & Verification Plan

- **Unit tests (C++):** `DeferredFrameConstants` `sizeof == 96` assertion; `light_host_tests` covering `ContactShadowSettings` validation/clear; `runtime_capi_tests` covering `atlantis_rt_set_contact_shadows` (`struct_size`, invalid values, `nullptr` reset).
- **Unit tests (C#):** `Atlantis.Engine.Tests` verifying `NativeContactShadowSettings` layout, `TacticalOutdoor` preset, and `HeadlessLightView` recording.
- **Headless Vulkan GPU tests (Fatal VVL):** Add Deferred GPU test (`tests/vulkan_backend/contact_shadow_gpu_tests.cpp`, `VVL_HITS=0`) rendering a small low block sitting on a sunlit ground plane at mid-range distance with CSM shadow-bias gap:
  - With `strength == 0.0`, ground pixels immediately in the sun-shadow direction behind the block remain lit (baseline).
  - With `strength == 1.0`, those exact contact pixels darken measurably while open sunlit ground pixels away from the block stay unchanged (no terrain self-shadowing).
- **Regression checks:** Existing `165/165` image regression goldens bit-identical; `shader_manifest_tests` unchanged; Android build unaffected.

## Risks & Open Questions

- **Thin/hollow objects and thickness tuning:** Too large a `thicknessMeters` can cause dark halos around foreground silhouettes against distant ground; clamping `rayLen <= 6.0 m`, scaling `thick = max(baseThickness, rayLen * 0.25)`, and fading smoothly at `t ∈ [0.7, 1.0]` prevents long false halos.
- **Open Question for Human Review:** Confirm whether `DeferredResolve` inline contact shadows (Windows Deferred-only, `0 B` VRAM) is sufficient for Phase 1 without adding a Forward/Android depth-prepass path. (Recommended: Yes — Windows desktop games run Deferred, and keeping Android Forward free of an extra depth prepass preserves mobile bandwidth.)

## Out of Scope / Future Work

- Local Point/Spot light contact shadows.
- `.ascene` camera-block serialization and Editor App inspector controls for contact shadows.
- Temporal jitter accumulation when paired with TAA.
