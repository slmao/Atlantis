# ADR 0330 — VFX `.avfx` v4 Forces/Collision/Mesh Contract, Instanced `vfx_mesh.slang`, and Runtime Entity Attachment (C ABI v1.19)

- **Status:** Proposed
- **Date:** 2026-12-23
- **Spec:** [Spec 0294](../specs/0294-vfx-v1-f4-forces-collision-mesh-particles-and-entities.md)
- **Extends:** [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0328](0328-vfx-catalog-cooking-depth-soft-particles-and-cpu-ribbon-trails.md), [ADR 0329](0329-vfx-subemitters-scene-lighting-fog-and-live-preview.md)

## Context

F4 adds 3D turbulence/vortex force fields, analytic plane collision (`OnCollision` sub-emitters), hardware-instanced 3D Mesh particles, and runtime entity-attached VFX while preserving deterministic CPU/C# parity, zero RHI changes, zero `atlantis.remote/1` wire churn, and frozen C ABI struct sizes (128 B command / 64 B stats).

## Decisions

### D1 — `.avfx` v4 Fixed Per-Emitter Tail Extension (Backward-Compatible v1/v2/v3 Decode)
After each emitter's F3 block (16 B header + `subEmitterCount * 20 B`), `.avfx` v4 appends a fixed **64-byte** F4 extension block:
- `collisionMode` (`u8`: `0=None, 1=Bounce, 2=Kill`), `meshShape` (`u8`: `0=None, 1=Cube, 2=Octahedron, 3=Shard, 4=Ring`), `pad0` (`u8=0`), `pad1` (`u8=0`)
- `turbulenceStrength` (`f32`), `turbulenceFrequency` (`f32`), `turbulenceScrollSpeed` (`f32`)
- `vortexStrength` (`f32`), `vortexPull` (`f32`)
- `collisionPlaneY` (`f32`), `collisionBounce` (`f32`), `collisionFriction` (`f32`), `collisionRadius` (`f32`)
- `meshScale[3]` (`3 x f32`), `spinAxis[3]` (`3 x f32`)

`VfxSubEmitterTrigger::OnCollision = 3` reuses the existing F3 20-byte rule slot (accepted only when `schemaVersion >= 4`). Decoding v1/v2/v3 fills all F4 fields with inert defaults (`turbulenceStrength = 0`, `vortexStrength = 0`, `collisionMode = None`, `meshShape = None`, `meshScale = {1,1,1}`, `spinAxis = {0,1,0}`).

### D2 — Pure-Math Divergence-Free 3D Curl Noise & Analytic Plane Collision Parity
- Curl noise evaluates a deterministic 3D lattice value-noise vector potential `ψ(p * freq + scroll * t)` using `vfxHash32` and central finite differences (`ε = 0.05`) to form `∇ × ψ`, guaranteeing identical floating-point trajectories across C++ `VfxEvaluator` and C# `VfxCpuSimulator` with zero external texture lookups or PRNG state drift.
- Vortex acceleration decomposes each particle's horizontal offset from the emitter axis into radial `rHat` and tangential `tHat = cross(+Y, rHat)` components, applying `tHat * vortexStrength - rHat * vortexPull` safely regularized near `r = 0`.
- Analytic plane collision checks `pos.y - collisionRadius < collisionPlaneY && vel.y < 0` per fixed tick, firing `OnCollision` rules (PRNG tag `8U`, respecting static DAG acyclicity & `maxDepth <= 2`) before applying `Bounce` reflection/friction or `Kill` removal.

### D3 — Instanced 3D `vfx_mesh.slang` Reusing `camera` UBO Binding 0
- `shaders/vfx_mesh/vfx_mesh.slang` uses 32 B vertex (`pos, normal, uv`), 80 B instance (`posScale, quatRot, rgbAlpha, meshScaleRim, uvRect`), and 32 B push constants (`lightingInfluence, fogInfluence`).
- It reuses `camera` UBO binding 0 + `diffuse_lighting.slang` (0 new bindings, 0 RHI changes), computes world-space quaternion-rotated normals, directional wrap+Lambert diffuse + Blinn-Phong rim/specular glint + SH irradiance + Premultiplied/Additive height fog.
- `VfxHost` lazily constructs deterministic procedural 3D meshes (`Cube`, `Octahedron`, `Shard`, `Ring`) on first visible mesh particle (`0 B` VRAM when unused) and submits them inside `Renderer`'s existing Forward/Deferred transparent pass (`VVL=0`).

### D4 — Runtime Entity Attachment Over Frozen 128 B C ABI `v1.19` Command Layout
- `RuntimeApplication` owns a lightweight map `instanceHandle -> EntityVfxAttachment{EntityGuid, localOffset, followRotation, autoDrainOnDestroy}` synced once per frame from baked entity `WorldMatrix` before stepping/rendering, automatically draining instances if the host entity disappears, deactivates, or the scene generation advances.
- C ABI `v1.19` adds `ATLANTIS_VFX_CMD_ATTACH_ENTITY = 9` and `ATLANTIS_VFX_CMD_DETACH_ENTITY = 10` using `AtlantisVfxCommand::param_id[0..15]` to carry the 16-byte `EntityGuid`, `position[0..2]` for `local_offset`, `scale` for uniform scale, and `use_seed_override` / `stop_mode` flags for `follow_rotation` / `auto_drain_on_destroy`, preserving `sizeof(AtlantisVfxCommand) == 128` and `sizeof(AtlantisVfxStats) == 64` byte-for-byte.

## Consequences

- **Positive:** Unlocks swirling vortexes, bouncing spark/debris impacts with `OnCollision` sub-emitters, lit/fogged tumbling 3D mesh particles, and zero-boilerplate entity-attached VFX across native C++ and managed C# gameplay without touching RHI, `atlantis.remote/1`, or NuGet dependencies.
- **Trade-offs:** Analytic plane collision covers flat ground/floor levels (adequate for deterministic CPU/C# parity); arbitrary 3D geometry depth-buffer collision and GPU compute simulation remain cleanly scoped to Stage F5.
