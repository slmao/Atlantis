# ADR 0269: Deferred AO Alpha-Cutout (`Mask`) Inclusion and Main-Depth Reuse

- **Status:** Accepted
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** Accepted in PR #628 (`b84409f4`)
- **Related Spec:** [Spec 0228](../specs/0228-deferred-ao-alpha-cutout-inclusion-and-main-depth-reuse.md)

## Context

In `src/renderer/src/deferred_frame.cpp`, Deferred screen-space AO inherited Forward's `Opaque`-only classification (`view_effects.cpp`): `receivesAmbientOcclusion()` excluded `MaterialAlphaMode::Mask` (`materialClass = 4.0`) and `classifyDeferredAo()` switched any scene with visible `Mask` geometry to `DeferredAoDepth::Filtered`, allocating a separate 10 MB `ao_camera_depth` target and re-rendering every opaque mesh without `Mask` after `OpaqueRecords`.

While Forward requires an `Opaque`-only prepass because its `ao_camera_depth` shader is position-only (rendering `Mask` quads without alpha discard would cast solid-quad occlusion), Deferred `OpaqueRecords` already executes before `ao_evaluate` and writes pixel-accurate alpha-tested depth (`discard` below `alphaCutoff`) into `deferred_depth`. Excluding `Mask` in Deferred therefore incurs both a performance/memory penalty (590 redundant draws and 10 MB VRAM on Bistro Exterior) and a severe visual defect: foliage/bushes/hedges/ivy (`7.8%–9.2%` of exterior pixels) receive zero AO and cast zero AO halos onto adjacent walls (`V02` AO corr `0.704` vs `0.938` interior; offline simulation predicts `V02` MAE `15.30 → 13.27` and Exterior AO corr `0.750 → 0.845` by reusing `deferred_depth` with unchanged `ambient_occlusion.slang`).

## Decision

1. **Include `MaterialAlphaMode::Mask` in Deferred AO receiving:** In `deferred_frame.cpp`, `receivesAmbientOcclusion()` accepts both `Opaque` and `Mask` (`alphaMode != MaterialAlphaMode::Blend`), writing `materialClass = 2.0f` for eligible `PbrDirectLit` + `Ibl` draws so `DeferredResolve` and `ssgi_diffuse_composition` apply AO identically to `Opaque` and `Mask`.
2. **Reuse `deferred_depth` (`DeferredAoDepth::Main`) for `PbrDirectLit` `Mask` scenes:** In `SceneRenderPipeline::classifyDeferredAo()`, visible `PbrDirectLit` `Mask` items no longer trigger `DeferredAoDepth::Filtered`; `ao_evaluate` and `ao_resolve` sample `deferred_depth` directly with no `ao_camera_depth` allocation or prepass.
3. **Preserve conservative boundaries:** Keep Forward `view_effects.cpp` (`Opaque`-only position prepass), `MaterialAlphaMode::Blend` exclusion, and `DeferredAoDepth::Filtered` for visible non-`PbrDirectLit` passthrough materials unchanged; make zero shader or schema changes.

## Consequences

### Positive

- Eliminates the redundant `ao_camera_depth` prepass (590 draws on Bistro Exterior) and saves `≈10 MB` VRAM (`22 MB → 12 MB` AO budget) on 1080p Deferred scenes containing `Mask` geometry.
- Restores physically consistent self-occlusion on alpha-cutout foliage and AO halos on walls/ground behind `Mask` geometry (predicted Bistro `V02: −2.03 RGB8`, `ExtAvg: −0.82 RGB8`, Exterior AO corr `+0.095`).
- Zero shader, manifest (`149`), schema, SDK, or golden (`161/161`) churn.

### Negative / Trade-offs

- Deferred and Forward now intentionally differ on `Mask` AO (Deferred leverages its existing alpha-tested G-buffer depth pass; Forward remains `Opaque`-only until/unless an alpha-tested Forward prepass is justified).
- Roughly `1.4%–2.1%` of thin alpha-cutout edge pixels hit `ao_resolve`'s bilateral zero-weight fallback (`1.0`); measured visual impact is negligible and avoids touching `ambient_occlusion.slang`.

## Alternatives Considered

- **Add an alpha-tested `ao_camera_depth_mask` pass:** Rejected — duplicates `OpaqueRecords` depth rasterization, wastes 10 MB VRAM, and grows `shader_manifest.json` unnecessarily in Deferred.
- **Bind G-buffer normals into `ambient_occlusion.slang`:** Rejected — depth-reconstructed normals on `deferred_depth` scored better in offline Bistro simulation (`ExtAvg 13.29 vs 13.55`) without diverging Forward/Deferred AO shaders.
