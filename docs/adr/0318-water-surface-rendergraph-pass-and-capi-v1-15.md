# ADR 0318: Water Surface RenderGraph Pass and Additive C ABI v1.15

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-22, accepted with joint approval of Spec 0281 + Plan 0281
- **Related Spec:** [Spec 0281](../specs/0281-water-surface-shoreline-foam-and-animated-ripples.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Coastal and riverine scenes in Atlantis (exemplified by `Tidefront V0.4 Ebbtide Harbor`'s dynamic 240-second tide channel and submerged South Ford sandbar) require water surfaces that exhibit:

1. **Depth-based optical absorption and underwater refraction** so shallow riverbeds and submerged [Spec 0274](../specs/0274-projected-ground-decals.md) ground decals remain legibly visible beneath shallow water while deep channels absorb light exponentially.
2. **Automatic depth-difference shoreline and obstacle foam** that dynamically tracks live waterline height changes around riverbanks, bridge piers, rocks, and wading characters without hand-painted masks.
3. **Animated normal ripples, Fresnel sky reflection, and sun specular glints** rendered inside the linear HDR pipeline before Bloom and tone mapping.
4. **Correct compositing order** relative to both ground decals (which sit *underneath* water on the riverbed) and transparent VFX such as volumetric smoke, tracers, and water splashes (which sit *above* water).

Atlantis Phase 1 is constrained to core Vulkan 1.0 across Windows and Android, strict Renderer boundary (`Core + RHI + RenderGraph` only), zero-overhead-when-unused RenderGraph execution, and additive C ABI versioning ([ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0311](0311-projected-ground-decals-rendergraph-pass-and-capi-v1-13.md)).

## Decision

1. **Dedicated Post-Decal, Pre-Transparent Linear-HDR RenderGraph Pass (`water_surfaces`):**
   - `Renderer::drawFrame()` adds an optional borrowed `const WaterSurfacesInput* waterSurfaces = nullptr` field on `FrameRenderParams`.
   - When active, `water_surfaces` executes on both Forward and Deferred paths strictly **after** opaque lighting and `projected_decals` (if present), and strictly **before** `TAA`, `DoF`, `DeferredBlend` / unified late transparent composite, `Bloom`, and `output_transform`.
   - The pass reads `postResource` (`ShaderRead`, linear HDR color including lit riverbed and submerged projected decals) and `depthResource` (`ShaderRead`, opaque scene depth), writes `water_hdr` (`ColorAttachmentOutput`, `Rgba16Float`), and updates `postResource`/`postColor`.
   - When `waterSurfaces == nullptr || waterSurfaces->instanceCount == 0`, zero passes, zero draws, and `0 B` of GPU memory are allocated or executed.
2. **Zero RHI / Vulkan Backend Changes via Fragment Depth Occlusion:**
   - `shaders/water_surface/water_surface.slang` binds `CameraUniform` (`b0`), `sceneColor` (`b1`), `depthImage` (`b2`), and `WaterSurfaceGpuRecord` SSBO (`b9`/`b10`), running with `hasDepthAttachment = false` and performing exact occlusion via `if (fragCoord.z > sceneDepth) discard;`.
   - This avoids introducing dual `DepthAttachmentReadOnly + ShaderRead` layout transitions into RHI while remaining 100% core Vulkan 1.0 portable across Windows and Android.
3. **Runtime-Owned `WaterHost` & Shared Forward Late-Transparent Continuation:**
   - `atlantis::runtime::WaterHost` owns atomic per-frame water surface descriptors (`kMaxWaterSurfaces = 16`), pure-CPU frustum culling/packing, and lazily initialized GPU resources (`64 × 64` unit XZ grid VB/IB, pipelines, SSBO, HDR targets), wired identically into both `RuntimeApplication::runFrame()` and `frame_capture.cpp`.
   - When both `DecalHost` and `WaterHost` are active on a Forward view with transparent draws and no TAA/DoF, `RuntimeApplication` requests the Forward `blendContinuation` HDR target from `WaterHost` only (and `Renderer` executes a single late transparent composite pass after `water_surfaces`).
4. **Additive C ABI v1.15 & Non-Breaking Managed `IGameContext.Water`:**
   - `ATLANTIS_CAPI_VERSION_MINOR` advances `14 → 15` with one additive export (`atlantis_rt_set_water_surfaces`) accepting a `struct_size`-versioned `AtlantisWaterSurface` descriptor.
   - `Atlantis.Engine` exposes `IWaterView` via default property `IGameContext.Water => EmptyWaterView.Instance` with zero steady-state managed allocation (`LiveWaterView`) and headless recording (`HeadlessWaterView`).

## Consequences

### Positive

- Submerged terrain and Spec 0274 projected decals automatically refract and tint beneath tidal water while smoke, muzzle flashes, tracers, and splashes cleanly render above water.
- Shoreline and obstacle foam automatically follow live waterline height changes with zero texture authoring.
- Zero RHI or Vulkan backend changes; zero cost (`0` passes, `0` draws, `0 B` VRAM) on scenes without water surfaces; zero impact on existing goldens or Bistro benchmarks.
- Single instanced draw call and single C#→C++ P/Invoke crossing per frame (`GC = (0, 0, 0)`).

### Negative / Trade-offs

- Adds one `Rgba16Float` HDR target (`~16 MiB` at 1080p) lazily only when water surfaces are actively submitted.
- Screen-space refraction cannot reveal submerged geometry occluded from the primary camera behind above-water piers (mitigated cleanly by depth-occlusion rejection fallback to unperturbed UVs).
- Initial slice supports oriented rectangular water planes rather than arbitrary spline/custom meshes.

## Alternatives Considered

1. **Custom `MaterialKind::Water` rendered inside the standard `Blend` transparent pass:** Rejected because standard `Blend` draws cannot sample the active HDR color or opaque depth target in the same render pass, forfeiting depth absorption, refraction, and automatic shoreline foam.
2. **Dual `VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL` hardware depth test + depth sampling:** Rejected because it would require new RHI `ResourceState` / RenderGraph layout rules for no visual gain over exact `fragCoord.z > sceneDepth` fragment occlusion.
3. **Static `.ascene` `WaterSurface` ECS component in v1:** Deferred so the runtime rendering contract and immediate-mode gameplay tide control land cleanly without coupling to scene-schema fingerprinting or Editor authoring tools; a future component spec can emit into `WaterSurfacesInput`.
