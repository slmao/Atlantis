# Spec 0290 — VFX System V1 (F4): Curl-Noise Turbulence, Vortex Field, Plane Collision (`OnCollision`), Hardware-Instanced 3D Mesh Particles & Entity-Attached Runtime VFX

- **Status:** Draft
- **Date:** 2026-12-23
- **Related:** [Spec 0287](0287-vfx-v1-f0-f1-foundation.md), [Spec 0288](0288-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md), [Spec 0289](0289-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md), [Plan 0290](../plans/0290-vfx-v1-f4-forces-collision-mesh-particles-and-entities.md), [ADR 0327](../adr/0327-vfx-forces-collision-instanced-mesh-particles-and-entity-attachment.md)

## Problem

VFX V1 F0–F3 (`Specs 0287–0289`) delivered `.avfx` v3 asset cooking, deterministic 60 Hz CPU simulation, depth soft particles, CPU ribbons, bounded `OnBirth`/`OnDeath` sub-emitters, scene directional+SH lighting & height fog, batch verification, and live Vulkan preview. Four core 3D game-engine VFX capabilities remain before gameplay teams can author rich environmental, combat, and destruction effects without bespoke code:

1. **No organic 3D force fields:** Linear gravity/buoyancy/drag alone cannot produce swirling smoke plumes, magical vortex portals, or drifting ember turbulence.
2. **No particle collision or impact triggers:** Sparks and shattered debris pass straight through the ground without bouncing, sliding, or spawning `OnCollision` splash/dust sub-emitters.
3. **Sprites and ribbons only (no 3D Mesh particles):** Shattered rock shards, crystalline portal fragments, shell casings, and shockwave rings cannot be rendered as hardware-instanced tumbling 3D meshes lit and fogged by the scene.
4. **No first-class runtime entity attachment:** Attaching a sword trail ribbon, torch flame, or character aura requires manual per-frame transform syncing from gameplay code instead of an engine-managed entity binding that tracks the entity's `WorldMatrix` and drains automatically when the entity is destroyed.

## Goals

- **R1 — `.avfx` v4 Forces, Analytic Plane Collision (`OnCollision`), Mesh Particles & Official Catalog Assets:**
  - Advance `.avfx` binary schema to **v4** while keeping 100% backward-compatible decode of v1, v2, and v3 binaries (`turbulenceStrength = 0`, `vortexStrength = 0`, `collisionMode = None`, `meshShape = None`).
  - Add per-emitter deterministic force & collision fields:
    - **3D Curl Noise Turbulence:** `turbulenceStrength` (`>= 0`, m/s²), `turbulenceFrequency` (`> 0`, 1/m, default `1.0`), `turbulenceScrollSpeed` (`>= 0`, 1/s, default `0.5`).
    - **Vortex Swirl Field:** `vortexStrength` (signed m/s² tangential swirl around emitter local `+Y` axis), `vortexPull` (signed m/s² radial pull toward/away from axis).
    - **Analytic Plane Collision + `OnCollision` Sub-Emitter Trigger (`VfxSubEmitterTrigger::OnCollision = 3`):** `VfxCollisionMode` (`None = 0 | Bounce = 1 | Kill = 2`), `collisionPlaneY` (m), `collisionBounce` (`[0, 1]`), `collisionFriction` (`[0, 1]`), `collisionRadius` (`>= 0`, m). Static DAG acyclicity and `maxDepth <= 2` apply identically to `OnCollision` rules.
    - **3D Mesh Particle Mode (`VfxRenderMode::Mesh = 3`):** `VfxMeshShape` (`None = 0 | Cube = 1 | Octahedron = 2 | Shard = 3 | Ring = 4`), `meshScale[3]` (`> 0`), `spinAxis[3]` (zero vector = deterministic per-particle random 3D tumble axis).
  - Commit two official cooked `type=vfx` catalog assets (`assets/vfx/arcane_vortex.vfx.json`, GUID `a1f20290-0001-4a2b-8c3d-100000000001`; `assets/vfx/debris_shatter.vfx.json`, GUID `a1f20290-0002-4a2b-8c3d-100000000002`) with 100% SHA-256 bit-for-bit parity between C++ `atlantis_asset_cooker --kind=vfx` and C# `VfxBinaryCompiler`.
- **R2 — Hardware-Instanced 3D Mesh Particle Shader & RenderGraph Integration:**
  - Add core Vulkan 1.0 Slang shader pair `shaders/vfx_mesh/vfx_mesh.slang` (`vfx_mesh` in shader manifest) with 32 B per-vertex (`pos, normal, uv`), 80 B per-instance (`posScale, quatRot, rgbAlpha, meshScaleRim, uvRect`), and 32 B push constants (`premultiplyOutput, flags, lightingInfluence, fogInfluence`).
  - Reuse existing `camera` UBO binding 0 + `diffuse_lighting.slang` for directional wrap+Lambert diffuse, Blinn-Phong glint, SH sky irradiance, and Premultiplied/Additive exponential height fog (**zero new bindings, zero RHI changes**).
  - Generate deterministic procedural 3D vertex/index meshes (`Cube`, `Octahedron`, `Shard`, `Ring`) lazily inside `VfxHost` (0 B VRAM when no mesh particles are visible), and record instanced mesh draws cleanly inside `Renderer::drawFrame()` on **both Forward and Deferred** with **Fatal `VVL=0`**.
- **R3 — Deterministic CPU Evaluator Parity & Entity-Attached Runtime VFX (`C ABI v1.19` + `Atlantis.Engine`):**
  - Implement identical pure-math divergence-free 3D curl noise, vortex swirl/pull, plane collision (`Bounce` / `Kill` + `OnCollision` sub-emitter PRNG tag `8U`), and 3D quaternion tumble integration in both C++ `VfxEvaluator` and C# `VfxCpuSimulator`.
  - Add `RuntimeApplication::attachVfxToEntity` / `detachVfxFromEntity` syncing attached VFX transforms each frame from the host entity's baked `WorldMatrix` (with local offset & optional rotation follow) and automatically issuing `VfxStopMode::Drain` when the entity is destroyed, deactivated, or on scene generation swap.
  - Extend C ABI `v1.19` cleanly (keeping `AtlantisVfxCommand` at exact 128 B and `AtlantisVfxStats` at exact 64 B) with `ATLANTIS_VFX_CMD_ATTACH_ENTITY` (9) and `ATLANTIS_VFX_CMD_DETACH_ENTITY` (10), plus `IVfxView.AttachToEntity` / `DetachFromEntity` and `VfxEmitterBinding` in `Atlantis.Engine`.
- **R4 — Authoring, Simulator, Batch Verifier, CLI & Avalonia Editor F4 Support:**
  - Extend `Atlantis.Vfx.Authoring` (`VfxDocument`, `VfxBinaryCompiler`, `VfxModuleRegistry`, `VfxAuthoringSession`, `VfxCpuSimulator`, `VfxBatchVerifier`), `Atlantis.Vfx.Cli`, and Avalonia `VfxEditorWorkspaceModel` / `VfxEditorWindow` with `arcane_vortex` & `debris_shatter` templates, F4 force/collision sliders, collision telemetry, and 3D diamond/facet rendering for Mesh particles. Zero new NuGet packages; closed 8-tool `Atlantis.Mcp` `vfx.*` tier unchanged.
- **R5 — Verification & Zero-Regression Gates:**
  - Debug & Release clean builds (`/O2 /W4 /WX /w14062`), Forward & Deferred GPU tests for lit+fogged 3D Mesh particles (`VVL=0`), live Vulkan C ABI `v1.19` test for `debris_shatter` (`OnCollision` bounce + sub-emitter + mesh render) and entity attachment tracking a moving entity, live `--vfx-preview` multi-keyframe PNG captures, 5/5 `.avfx` v4 SHA-256 bit-for-bit parity, `batch-verify` 5/5 PASS, zero golden regressions, and 100% green C#/Editor/MCP/package-policy gates.

## Non-Goals

- GPU Compute simulation / `vkCmdDrawIndexedIndirect` (`F5`) or screen-space depth-buffer collision (`F5`).
- `.scene.txt` text format changes or `atlantis.remote/1` (`ADR-0106`) wire protocol changes.
- Any new NuGet package or expansion of `Atlantis.Mcp`'s 8-tool `vfx.*` tier.

## Architectural Impact

- **ADR:** [ADR 0327](../adr/0327-vfx-forces-collision-instanced-mesh-particles-and-entity-attachment.md) — records `.avfx` v4 force/collision/mesh binary contract, divergence-free deterministic 3D curl-noise formulation, `vfx_mesh.slang` instanced shading pass, and Runtime entity-attachment lifecycle over C ABI `v1.19`.
- **Module Boundaries:** Preserved intact. `Atlantis::AssetSystem` stays Core-only; `Atlantis::Renderer` stays Window/Platform/Runtime-free; `atlantis_runtime_host` remains CLI-free; `atlantis.remote/1` and existing C ABI struct sizes (128 B / 64 B) remain frozen.
