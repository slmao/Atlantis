# Spec 0289 — VFX System V1 (F3): Deterministic Sub-Emitters, Scene Lighting & Height Fog, Batch Verification & Live Vulkan Preview

- **Status:** Draft
- **Date:** 2026-12-23
- **Related:** [Spec 0287](0287-vfx-v1-f0-f1-foundation.md), [Spec 0288](0288-vfx-v1-f2-asset-pipeline-soft-particles-and-ribbons.md), [Plan 0289](../plans/0289-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md), [ADR 0326](../adr/0326-vfx-subemitters-scene-lighting-fog-and-live-preview.md)

## Problem

VFX V1 F0–F2 (`Spec 0287` / `Spec 0288`) established `.avfx` v2 asset cooking, deterministic 60 Hz CPU simulation, flipbook blending, depth soft particles, CPU ribbons, and co-authoring. Three key production gaps remain before VFX assets behave like first-class scene citizens:

1. **No event-driven sub-emitters:** Multi-stage effects (e.g., rising firework shell bursting into secondary sparks + smoke puff on death, or projectile spark impacts) cannot spawn child emitters deterministically without duplicating gameplay-side timers.
2. **Unlit & fog-exempt particles/ribbons:** Smoke, dust, and distant trails ignore scene directional lights, SH sky irradiance, and exponential height fog, breaking visual integration in lit or foggy environments.
3. **No windowless batch verifier or live Vulkan preview hook from Editor/CLI:** Authors and AI agents can simulate on CPU, but lack a one-click path to run real Vulkan live previews or deterministic multi-keyframe Vulkan PNG captures from compiled `.avfx` programs, and lack a windowless CI batch verifier emitting structured verification reports.

## Goals

- **R1 — Bounded Deterministic Sub-Emitters & `.avfx` v3 (Backward-Compatible v1/v2 Decode):**
  - Extend `VfxEmitterProgram` in `Atlantis::AssetSystem` with bounded `subEmitters` rules (up to `kVfxMaxSubEmittersPerEmitter = 4`: `trigger = None | OnBirth | OnDeath`, `targetEmitterIndex`, `spawnCount` in `1..32`, `probability` in `[0, 1]`, `inheritVelocity` in `[0, 1]`, `inheritColor`), `triggeredOnly` flag, `lightingInfluence` (`[0, 1]`), and `fogInfluence` (`[0, 1]`).
  - Advance `.avfx` binary schema to **v3** while preserving 100% backward-compatible decode of v1 and v2 artifacts (`lightingInfluence = 0`, `fogInfluence = 0`, `triggeredOnly = false`, `subEmitters = {}`).
  - Enforce static sub-emitter DAG acyclicity and `maxDepth <= 2` (`kVfxMaxSubEmitterDepth = 2`) at cook, validate, and decode time so exponential particle amplification is impossible.
  - Commit official cooked catalog asset `assets/vfx/firework_burst.vfx.json` (`type=vfx`, GUID `a1f20287-0001-4a2b-8c3d-100000000001`) with byte-for-byte SHA-256 parity between C++ `atlantis_asset_cooker --kind=vfx` and C# `Atlantis.Vfx.Cli compile --file`.
- **R2 — Scene Lighting (Directional + SH Hemisphere) & Height Fog in VFX Shaders:**
  - Expand `VfxParticlePushConstants` and `VfxRibbonPushConstants` from 16 B to 32 B to carry per-batch `lightingInfluence` and `fogInfluence` with **zero vertex-buffer expansion**, **zero new descriptor bindings**, and **zero RHI changes**.
  - Reuse the existing `camera` UBO (binding 0) via `#include "../deferred_opaque_probe/diffuse_lighting.slang"` in all 4 shaders (`vfx_particle`, `vfx_particle_soft`, `vfx_ribbon`, `vfx_ribbon_soft`):
    - **Scene lighting (`lightingInfluence > 0`):** Soft wrap directional lighting across active `camera.directionalLights` + SH sky irradiance (`evaluateIrradianceSH`, with safe ambient fallback when SH is unset), blended via `lerp(1.0, litTerm, lightingInfluence)`. When `0`, output is bit-identical to F2.
    - **Scene height fog (`fogInfluence > 0 && camera.fog.density > 0`):** Evaluates `heightFogAmount(worldPos) * fogInfluence`; PremultipliedAlpha blends toward `camera.fog.color` prior to premultiplication, while Additive attenuates emission by `(1 - fog)` so distant sparks never glow white through fog. When `0`, output is bit-identical to F2.
  - Ensure `Renderer` batching splits adjacent runs cleanly whenever `lightingInfluence` or `fogInfluence` differs, preserving Forward & Deferred parity and Fatal `VVL=0`.
- **R3 — Deterministic Sub-Emitter Evaluation (`VfxEvaluator` & `VfxCpuSimulator` Parity):**
  - Evaluate `OnDeath` and `OnBirth` sub-emitter triggers deterministically per fixed 60 Hz tick using the shared hash PRNG (`vfxRandom01`), propagating `depth = parent.depth + 1` (hard capped at `kVfxMaxSubEmitterDepth = 2`), optional velocity inheritance (`parent.vel * inheritVelocity`), and optional color inheritance (`parent.baseColor.rgb`).
  - Enforce both per-emitter `capacity` and global `maxWorldParticles` (incrementing `spawnRejected`), and record `subEmitterSpawns` in `VfxSimulationSnapshot` / `VfxHost::Stats` (keeping C ABI `AtlantisVfxStats` at exact 64 B under `v1.18` with zero ABI break).
  - Match `VfxCpuSimulator` (C#) behavior to `VfxEvaluator` (C++) for `firework_burst` and sub-emitter lifecycles.
- **R4 — Windowless Batch Verifier & Live Vulkan Preview Bridge:**
  - Add additive `atlantis_runtime` executable flags `--vfx-preview <avfx-path> [--vfx-capture-dir <dir>] [--vfx-ticks <t0,t1,...>] [--vfx-seed <u32>]` (private to `atlantis_runtime`'s CLI/main layer, never inside `atlantis_runtime_host` or `atlantis.remote/1`) for real Vulkan live playback and deterministic multi-keyframe PNG capture + JSON report (`atlantis.vfx_preview_report/1`).
  - Add zero-NuGet `VfxBatchVerifier` (`atlantis.vfx_verification_report/1`) in `Atlantis.Vfx.Authoring`, `batch-verify` and `preview-vulkan` subcommands in `Atlantis.Vfx.Cli`, and F3 inspector controls (`firework_burst` template, `lightingInfluence`, `fogInfluence`, sub-emitter summary) + **"Live Vulkan Preview"** launch action in `VfxEditorWorkspaceModel` / `VfxEditorWindow`.
- **R5 — Verification & Zero-Regression Gates:**
  - Debug & Release builds clean (`/W4 /WX /w14062`), Fatal `VVL=0` across Forward & Deferred GPU tests (including lit & fogged particles/ribbons, soft particles, water/decal siblings), zero golden regressions, live Vulkan C ABI test loading cooked `firework_burst.vfx.json` from catalog, live `--vfx-preview --vfx-capture-dir` multi-keyframe PNG verification, C++/C# `.avfx` v3 SHA-256 byte parity, and Editor/MCP/package-policy green.

## Non-Goals

- GPU Compute simulation (`F4`), Depth-buffer particle collision (`F4`), Curl Noise (`F4`), or `.scene.txt` `VfxComponent` / `atlantis.remote/1` protocol changes (deferred to dedicated future Spec/ADR).
- Shadow casting by particles or point-light cluster shading inside VFX shaders.
- Any new NuGet package or expansion of `Atlantis.Mcp`'s closed 8-tool `vfx.*` tier.

## Architectural Impact

- **ADR:** [ADR 0326](../adr/0326-vfx-subemitters-scene-lighting-fog-and-live-preview.md) — records `.avfx` v3 static-DAG sub-emitter contract, push-constant lighting/fog shader reuse of `camera` binding 0, and executable-private `--vfx-preview` separation.
- **Module Boundaries:** Preserved intact. `Atlantis::AssetSystem` stays Core-only; `Atlantis::Renderer` stays Window/Platform/Runtime-free; `atlantis_runtime_host` remains CLI-free; `atlantis.remote/1` (`ADR-0106`) and C ABI `v1.18` binary structs remain unchanged in layout.
