# Spec 0291 — VFX System V1 (F0 + F1): Asset Program, Deterministic CPU Evaluator, Instanced Vulkan Particles, Runtime VfxHost, C ABI v1.19 & Co-Authoring

- **Status:** Draft
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Plan:** [Plan 0291](../plans/0291-vfx-v1-f0-f1-foundation.md)
- **ADR:** [ADR 0327](../adr/0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md)
- **Joint Human Review:** Pending PR review (consolidated VFX V1 F0–F6 PR on `feat/0291-0296-vfx-v1-f0-to-f6`; implemented per user directives referencing `Atlantis_VFX_V1_Plan.md` and `Atlantis_VFX_Coediting_Demo.html`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Atlantis has static transparent/additive mesh instancing ([Spec 0261](0261-transparent-and-additive-fx-hardware-instancing.md)) and projected ground decals ([Spec 0274](0274-projected-ground-decals.md)), but lacks a unified 3D particle VFX system that supports multi-emitter effects (flash, velocity-stretched sparks, premultiplied-alpha smoke), deterministic fixed-step CPU simulation, depth-interleaved transparent rendering across Forward/Deferred and capture paths, batched C# gameplay playback, and human + AI Agent co-editing over one shared authoring draft.

## Goals

- **R1 — Asset System `.avfx` Binary Codec & Program Model (`Atlantis::AssetSystem`):**
  - Core-only (`vfx_artifact.h`/`.cpp`), zero RHI/Renderer/World/Runtime/Editor dependency.
  - Normative `VfxProgram` covering 4 fixed stages (`Spawn`, `Initialize`, `Update`, `Output`), fixed 60 Hz integer tick baseline, exposed parameters, curve/gradient LUTs, conservative bounds, and deterministic little-endian binary `.avfx` v1 encode/decode (matching C# `VfxBinaryCompiler` byte-for-byte) with strict corruption/range/finite-value validation.
  - Built-in reference factory `makeImpactMetalProgram()` (`flash`: 1×6, `sparks`: 48×36, `smoke`: 24×54, `seed = 42`).
- **R2 — Particle Slang Shader & Interleaved Transparent Rendering (`shaders/`, `Atlantis::Renderer`):**
  - Core Vulkan 1.0 shader `shaders/vfx_particle/vfx_particle.slang` (logical ID `"vfx_particle"`, group `runtime`, `SAMPLER_COUNT 1`, `VERTEX_PUSH_BYTES 16`, `FRAGMENT_PUSH_BYTES 16`) using a shared unit quad (binding 0, 16 B/vertex) and a normative 64 B per-instance stream (binding 1: four `Float4`s — `center.xyz+width`, `axisOrAngle.xyz+height`, `rgbIntensity.xyz+alpha`, `uvOffset.xy+uvScale.xy`).
  - Supports camera-facing Billboard (with 2D angle), velocity-stretched Billboard (with near-parallel view fallback), `PremultipliedAlpha` (`(rgb*a, a)`) and `Additive` (`(rgb, a)`), flipbook UV rects, and optional built-in procedural shapes (`Texture`, `SoftRadialGlow`, `SparkStreak`, `SoftSmokePuff`) multiplied by the bound sprite texture.
  - Borrowed nullable `VfxRenderInput` added to `FrameRenderParams` and `LiveViewRecordBindings` (`0` draws, `0` passes, `0 B` VRAM, bit-identical output when null/empty).
  - Two-pointer back-to-front merge interleaving `Blend` scene meshes (e.g., glass/water) and `Blend` VFX particles without skipping intervening transparent geometry, followed by `Additive` scene meshes and state-sorted `Additive` VFX batches across both Forward `record()` and `drawBlends()` (`DeferredBlend`, `taa_blended_composite`, `dof_blended_composite`, `ssgi_diffuse_composition`, `decal_blended_composite`).
  - Transparent continuation target creation triggers whenever `hasTransparentDraw || hasVfxParticles`, ensuring VFX renders cleanly even in scenes with zero transparent meshes.
- **R3 — Deterministic Fixed-Step CPU Evaluator & Runtime `VfxHost` (`Atlantis::RuntimeHost`):**
  - Pure-CPU `VfxEvaluator` (`vfx_evaluator.h`/`.cpp`, zero RHI/Vulkan dependency): exact `[b, b + L)` discrete tick lifecycle (cull `<= t`, advance surviving, spawn at age 0), rational tick accumulator, and isolated hash RNG keyed by `(instanceSeed, emitterHash, birthSeq, moduleTag, channel)` so modifying smoke never alters flash/sparks.
  - Runtime `VfxHost` (`vfx_host.h`/`.cpp`): generational program registry, generational RGBA8 sRGB texture registry (handle `0` = 1×1 white), generational instance pool `(sceneGeneration, slotIndex, slotGeneration)`, read-only per-view culling/sorting/batching (`VfxSimulationSnapshot` never advances ticks or consumes RNG across multiple views or captures), lazy GPU allocation (`0 B` until visible particles exist), and live/capture parity across `RuntimeApplication::runFrame()` and **both** capture branches in `frame_capture.cpp`.
- **R4 — Additive C ABI v1.19 & Managed `Atlantis.Engine` `IVfxView`:**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` (`18u -> 19u`, v1.0–v1.18 ABI-frozen) with C11 structs and 6 exports (`atlantis_rt_vfx_register_program_avfx`, `release_program`, `upload_texture_rgba8`, `release_texture`, `submit_commands`, `get_stats`).
  - Add `VfxTypes.cs` (`IVfxView`, `EmptyVfxView`, `HeadlessVfxView`, `VfxProgramHandle`, `VfxInstanceHandle`, `VfxStopMode`, `VfxStats`), non-breaking `IGameContext.Vfx`, quarantined P/Invokes under `Atlantis.Engine/Native/`, and zero-steady-state-allocation batched `LiveVfxView` in `GameHost.cs`.
- **R5 — Pure-Managed Co-Authoring Core, CLI, MCP & Avalonia VFX Editor (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Mcp`, `Atlantis.Editor`):**
  - Zero-NuGet `Atlantis.Vfx.Authoring` (forbidden in runtime/game projects via `check_csharp_rules.cmake`): declarative `VfxModuleRegistry`, canonical `atlantis.vfx/1` (`*.vfx.json`) `VfxDocument` with SHA-256 semantic hash, unknown-version read-only mode, presets (`Impact_Metal`, `Muzzle_Flash`, `Smoke_Column`, `Fire_Loop`, `Blank`), `VfxBinaryCompiler` emitting C++-compatible `.avfx`, deterministic `VfxCpuSimulator` matching C++ `VfxEvaluator` Table 8.1 counts, transactional `VfxAuthoringSession` (optimistic revision, idempotent `RequestId` + conflict detection, server-enforced `VfxScope` & shared-template protection, isolated candidate `Propose`/`Review`, forward-revision **selective undo** with overlap conflict resolution, atomic `Save` with external `FileChanged` guard), and loopback `VfxAuthoringServer`/`Client`.
  - Zero-NuGet `Atlantis.Vfx.Cli` (`describe`, `create`, `validate`, `propose`, `preview`, `review`, `history`, `compile`, `save`).
  - Mode-gated 8-tool `VfxToolRegistry` (`vfx.describe`, `vfx.create`, `vfx.propose`, `vfx.validate`, `vfx.preview`, `vfx.review`, `vfx.history`, `vfx.save`) in `Atlantis.Mcp` (`--vfx-session` / `--vfx-dir` / `--vfx-allow-writes` / `--vfx-allow-save`), leaving existing 3D/UI/Anim registries and the 1-package allow-list unchanged.
  - Headless `VfxEditorWorkspaceModel` (`Atlantis.Editor.Model`) + Avalonia `VfxEditorWindow` (`Window -> VFX Editor`) delivering the side-by-side A/B orbit viewport, 60 Hz timeline with proposal diff overlay, emitter/module-stack inspector, AI proposal review + JSON trial editor, and live loopback co-editing.

## Non-Goals

- GPU Compute simulation, static mesh particles, Ribbon/Trail, Beam, Soft Particles depth fade, plane collision, distance emission, skeleton socket attachment, and formal multi-tier quality override assets (`F2`–`F5` follow-ups).
- `.ascene` grammar changes, scene ECS `VfxComponent` serialization (`F2`), or Linux build/CI additions (excluded in Phase 1).

## Architectural Impact

- **ADR:** [ADR 0327](../adr/0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md) (Proposed; extends ADR-0022, ADR 0237, ADR 0246, ADR 0298, ADR 0308, ADR 0311).
- **Module Boundaries:** `Atlantis::AssetSystem` stays Core-only; `Atlantis::Renderer` stays `Core + RHI + RenderGraph`; `Atlantis::RHI` exposes zero Vulkan types; `Atlantis.Engine` / game projects never reference `Atlantis.Vfx.Authoring` or `Atlantis.Vfx.Cli`; `Atlantis.Editor.Model` stays Avalonia-free; zero new NuGet packages.
