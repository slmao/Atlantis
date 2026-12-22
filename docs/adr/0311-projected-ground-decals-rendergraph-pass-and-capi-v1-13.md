# ADR 0311: Projected Ground Decals RenderGraph Pass and Additive C ABI v1.13

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao (2026-12-22) under joint Spec 0274 + Plan 0274 + ADR 0311 review (originally drafted as Spec 0271 / Plan 0271 / ADR 0308; renumbered to 0274 / 0274 / 0311 on merge with `main`)
- **Related Spec:** [Spec 0274](../specs/0274-projected-ground-decals.md)
- **Extends:** [ADR-0022](0022-minimal-renderer-public-api-and-resource-ownership.md), [ADR 0237](0237-renderer-scene-pipeline-and-view-orchestration-boundary.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0279](0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), [ADR 0298](0298-additive-alpha-mode-and-transparent-hardware-instancing.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Atlantis games rendering uneven terrain and structured 3D environments (such as `Tidefront V0.4 Ebbtide Harbor`'s curved riverbanks, hills, bridge decks, and tidal low-tide ford) need ground-projected tactical rings, zone perimeters, path strips, scorch craters, and textured markings that conform cleanly to arbitrary opaque scene geometry without Z-fighting, floating quads, or CPU mesh clipping.

At the same time, Atlantis must uphold strict Phase 1 architectural invariants:
- Both **Forward** and **Deferred** paths share one `Renderer::drawFrame()` RenderGraph stack and must support decals identically.
- Transparent geometry (`Blend` water/smoke and `Additive` combat FX) renders with `depthWriteEnabled = false` and must composite *over* ground decals so rising water naturally submerges riverbed markings.
- Existing scenes with zero decals (including Bistro goldens and Release performance gates) must pay **zero** extra RenderGraph passes, **zero** extra draw calls, and **zero** extra VRAM.
- Core Vulkan 1.0 portability across Windows and Android must hold without new Vulkan extensions, and `atlantis_runtime_capi` must remain strictly additive ([ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md)).

## Decision

1. **D1 — RHI `CullMode::Front` and Depth-Sampled Back-Face OBB Projection:**
   - Extend `atlantis::rhi::CullMode` with `Front` (`VK_CULL_MODE_FRONT_BIT` under CCW front-face).
   - Render projected decals as hardware-instanced unit cubes (`[-0.5, +0.5]^3`) with `CullMode::Front`, `hasDepthAttachment = false`, `depthTestEnabled = false`, and `depthWriteEnabled = false`, reading scene opaque `D32Sfloat` depth via `bindDepthTexture(1, ...)` (`ResourceState::ShaderRead`) and reconstructing exact world position via `inverseRelativeProjection` (matching `shaders/deferred_opaque_probe/resolve.slang`) and camera-oriented geometric surface normal via `ddx`/`ddy` for slope-angle fade.
   - Bind one shared host-visible `BufferPurpose::Storage` SSBO of `176 B` `DecalGpuRecord` entries to existing sparse slots `binding 9` (vertex) and `binding 10` (fragment), avoiding any new RHI descriptor layouts or vertex-stream widening.

2. **D2 — Linear-HDR Post-Opaque / Pre-Transparent RenderGraph Pass (`projected_decals`):**
   - Insert an optional `projected_decals` RenderGraph pass in `Renderer::drawFrame()` strictly **after opaque lighting** (`DeferredResolve` on Deferred; opaque-only `draw` on Forward) and strictly **before** `TAA`, `DoF`, transparent `Blend`/`Additive` passes (`DeferredBlend` or Forward `decal_blended_composite`), `Bloom`, and `output_transform`.
   - Reuse the existing exact-load HDR copy pipeline (`temporal_antialiasing/composite`, `SpecId 0 = 1`) to initialize the lazily-allocated `decal_hdr` intermediate, followed by `AlphaBlend` and `Additive` instanced decal batches.
   - When `FrameRenderParams::projectedDecals == nullptr` or empty, declare zero decal passes/resources and leave both Forward and Deferred RenderGraphs 100% unchanged.

3. **D3 — Runtime `DecalHost` with Generational RGBA8 sRGB Texture Registry and Analytical SDF Shapes:**
   - Place `DecalHost` in `Atlantis Runtime` (`atlantis_runtime_host`, mirroring `UiRenderHost` from [ADR 0279](0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md)), bounded to `2,048` decals and `128` RGBA8 sRGB textures (`handle 0` = built-in 1×1 white).
   - Represent each decal's OBB transform via world `position[3]`, `euler_radians[3]` (matching `AtlantisTransform` / `world::Transform` XYZ Euler convention so `(0, yaw, 0)` projects vertically along local `-Y` onto the XZ ground plane), and positive `half_extents[3]`, computing exact analytical `decalToWorld` and `worldToDecal` on the CPU during `DecalHost::buildPreparedBatches()`, frustum-culling against `primaryFrustumClip`, and coalescing contiguous `(sortOrder, blendMode, textureHandle)` runs into instanced draw calls.
   - Support 5 closed analytical `fwidth`-antialiased shapes (`Quad`, `Ring`, `DashedRing`, `SoftDisc`, `DashedStrip`) modulated by the optional sRGB decal texture and linear HDR `color` in one unified shader.
   - Lazily allocate GPU targets/buffers (including upgrading Forward-only `depthTexture` to `.sampled = true`) only on the first non-empty decal submission, and wire `DecalHost` identically into both `RuntimeApplication::runFrame()` and `frame_capture.cpp`.

4. **D4 — Additive C ABI v1.13 (`atlantis_rt_decal_*` and `atlantis_rt_set_projected_decals`):**
   - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`12u → 13u`) and add three C11-compatible exports (`atlantis_rt_decal_upload_texture_rgba8`, `atlantis_rt_decal_release_texture`, `atlantis_rt_set_projected_decals`) while keeping all v1.0–v1.12 symbols ABI-frozen.

5. **D5 — Non-Breaking Managed `IDecalView` on `IGameContext`:**
   - Expose `IDecalView Decals => EmptyDecalView.Instance;` on `IGameContext` in `Atlantis.Engine`, implemented by zero-allocation `LiveDecalView` (reusable scratch buffer → single pinned P/Invoke per frame) and pure-managed `HeadlessDecalView` for deterministic tests and `ReplayRunner`.

## Consequences

### Positive

- Terrain-conforming rings, strips, craters, and textured decals work identically across both Forward and Deferred paths and in `CaptureFramePng`, with zero Z-fighting and zero camera-inside-box near-plane clipping.
- Semi-transparent `Blend` water and `Additive` combat FX naturally composite over submerged decals, while emissive HDR decals integrate cleanly with Bloom and tone mapping.
- Zero overhead (0 passes, 0 draws, 0 B VRAM) on decal-free scenes; minimal draw count (`1` instanced draw per `(blendMode, texture)` batch) and `GC=(0,0,0)` on managed C# games.
- Core Vulkan 1.0 only (Windows + Android), with zero `.ascene`/`.amat` format bumps and zero breaking C ABI or C# changes.

### Negative / Trade-offs

- Post-opaque HDR decals blend over lit scene color rather than modifying G-buffer albedo/roughness/normal before lighting; dark painted decals therefore darken lit radiance multiplicatively via `AlphaBlend` rather than re-evaluating directional shadows or specular BRDFs (deferred to a future `DBuffer` spec if needed).
- When active on a scene, `projected_decals` incurs one fullscreen HDR copy + `~16 MiB` RGBA16F intermediate target at 1080p (consistent with existing `DeferredBlend` / `TAA` / `DoF` RenderGraph single-writer rules).
- `ddx`/`ddy` geometric normal reconstruction produces a 1-pixel normal discontinuity along depth silhouettes, causing a minor 1-pixel fade seam where dynamic geometry stands inside a decal volume.

## Alternatives Considered

- **Deferred-only `DBuffer` G-buffer decals:** Rejected because it breaks Forward parity, conflicts with Atlantis's disabled-blend 3-HDR MRT invariant, and complicates linear HDR additive tactical decals.
- **LDR post-`output_transform` decal overlay:** Rejected because transparent water and smoke cannot composite over decals, breaking tidal submersion visuals and HDR Bloom integration.
- **CPU terrain-mesh triangle clipping:** Rejected due to CPU mesh retention overhead, poor scalability for animated tactical indicators, and depth-bias Z-fighting artifacts.
- **Adding a scene-authored `Decal` ECS component first:** Rejected to keep this slice decoupled from `.ascene` schema fingerprinting and Editor serialization; future static `Decal` components can submit into the same `Renderer` `ProjectedDecalsInput`.
