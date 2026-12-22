# ADR 0321 — VFX Asset Program, Deterministic CPU Evaluator, 64 B Instanced Particle Rendering, C ABI v1.16 & Shared Co-Authoring Session

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0284](../specs/0284-vfx-v1-f0-f1-foundation.md)
- **Plan:** [Plan 0284](../plans/0284-vfx-v1-f0-f1-foundation.md)

## Context

Atlantis requires a 3D particle VFX system co-authored by technical artists and AI Agents and playable in standalone Windows/Android games. Existing static-mesh instancing (ADR 0298) passes only a 64 B world matrix without per-particle color, alpha, UV rect, or camera-facing/velocity-stretched expansion, and lacks fixed-step particle simulation, authoring transactions, and AI review tooling.

## Decision

1. **Separated Authoring Source (`*.vfx.json`) and Binary Runtime Program (`*.avfx` v1):** `Atlantis::AssetSystem` owns `VfxProgram` and its compact little-endian `.avfx` v1 binary codec with zero RHI/Renderer/World/Runtime dependency. `Atlantis.Vfx.Authoring`'s `VfxBinaryCompiler` emits the identical `.avfx` binary format so standalone games load `.avfx` directly without JSON parsing or authoring assemblies.
2. **Pure-CPU Fixed-Step 60 Hz Evaluator + Read-Only Per-View Snapshot:** `atlantis::runtime::VfxEvaluator` executes the 4 fixed stages (`Spawn`, `Initialize`, `Update`, `Output`) on integer ticks `[b, b + L)` with RNG streams keyed by `(instanceSeed, emitterHash, birthSeq, moduleTag, channel)` for inter-emitter determinism. Simulation advances once per fixed step into a read-only `VfxSimulationSnapshot`; live viewports, secondary cameras, and both `frame_capture.cpp` branches extract view-local culling/sorting independently without touching clocks or RNG.
3. **64 B Per-Instance Particle Stream + Two-Pointer Interleaved Transparent Merging:** `shaders/vfx_particle/vfx_particle.slang` expands a shared unit quad using a 64 B per-instance stream at binding 1 (`center+width`, `axisOrAngle+height`, `rgbIntensity+alpha`, `uvOffset+uvScale`), preserving the existing 64 B static-mesh matrix path unchanged. `Renderer::drawFrame()` merges pre-sorted `Blend` VFX particles with scene `Blend` meshes in back-to-front order (splitting smoke runs around intervening glass/water), followed by `Additive` meshes and state-sorted `Additive` VFX batches, and ensures transparent continuation targets activate whenever `hasTransparentDraw || hasVfxParticles`. When `vfxParticles` is null/empty, zero draws, passes, or VRAM are incurred.
4. **Additive C ABI v1.16 & Zero-Alloc `IGameContext.Vfx`:** `atlantis_runtime_capi` bumps minor version `13 -> 14` with 6 batched VFX exports; `Atlantis.Engine` exposes `IVfxView` with quarantined P/Invokes under `Native/` and a pre-allocated command scratch buffer.
5. **Single-Writer Co-Authoring Session & Mode-Gated `vfx.*` MCP:** `Atlantis.Vfx.Authoring` (zero-NuGet, forbidden in runtime/game projects via `check_csharp_rules.cmake`) owns the shared loopback `VfxAuthoringSession` with optimistic revisions, idempotent `RequestId`, server-enforced `VfxScope`, isolated candidate staging, forward-revision selective undo with overlap resolution, and atomic disk save. `Atlantis.Vfx.Cli`, `Atlantis.Mcp` (`--vfx-session` / `--vfx-dir`, closed 8 tools), and Avalonia `VfxEditorWindow` all consume this same session without new NuGet packages.

## Consequences

- **Positive:** Artists and AI Agents share identical deterministic simulation, diagnostics, A/B comparison, and selective undo; standalone builds stay lightweight and Vulkan-1.0 portable across Windows and Android; empty scenes pay zero runtime or VRAM cost.
- **Trade-off:** V1 F0+F1 evaluates particles on CPU and renders sprites/stretched-sprites; GPU Compute evaluation, mesh/ribbon/beam renderers, plane collision, and soft depth-faded particles will extend `VfxProgram` and `VfxRenderInput` additively in `F2`–`F5`.
