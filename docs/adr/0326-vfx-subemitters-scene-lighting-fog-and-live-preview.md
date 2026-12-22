# ADR 0326 — Static-DAG Sub-Emitters (`.avfx` v3), Push-Constant Scene Lighting & Height Fog, and Executable-Private VFX Live Preview

- **Status:** Proposed
- **Date:** 2026-12-23
- **Spec:** [Spec 0289](../specs/0289-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md)
- **Plan:** [Plan 0289](../plans/0289-vfx-v1-f3-subemitters-lighting-fog-and-live-preview.md)

## Context

VFX V1 F3 adds multi-stage event-driven sub-emitters, scene directional/SH lighting and exponential height fog integration, and a live Vulkan preview & multi-keyframe capture bridge without expanding RHI interfaces, breaking `atlantis.remote/1`, or adding NuGet packages.

## Decision

1. **D1 — `.avfx` v3 with Static DAG Acyclicity & `maxDepth <= 2` Validation:**
   - Sub-emitter links live per emitter (`<= 4` rules, `OnBirth`/`OnDeath`, `spawnCount <= 32`) in `.avfx` v3 alongside `triggeredOnly`, `lightingInfluence`, and `fogInfluence`.
   - `validateVfxProgram()` and `VfxBinaryCompiler.Validate()` reject self-edges, cycles, and chains deeper than `kVfxMaxSubEmitterDepth = 2` before encoding or execution.
   - `decodeVfxArtifact()` retains full backward compatibility with `.avfx` v1 and v2.
2. **D2 — Scene Lighting & Height Fog via 32 B Push Constants + Existing `camera` UBO (Binding 0):**
   - `lightingInfluence` and `fogInfluence` are per-emitter scalars carried in the 32 B push constants of `vfx_particle(_soft)` and `vfx_ribbon(_soft)` instead of expanding per-instance (80 B) or ribbon vertex (48 B) GPU memory.
   - Shaders include `../deferred_opaque_probe/diffuse_lighting.slang` and evaluate directional wrap diffuse + SH sky irradiance (`evaluateIrradianceSH`) + `heightFogAmount(worldPos)` directly from binding 0 (`camera`), adding zero descriptor bindings and zero RHI API changes.
   - Fog is applied to PremultipliedAlpha particles/ribbons by lerping toward `camera.fog.color` prior to alpha premultiplication, and to Additive particles/ribbons by attenuating emission by `(1 - fog)`.
3. **D3 — Executable-Private `--vfx-preview` Runner + Zero-NuGet Batch Verifier:**
   - `--vfx-preview` / `--vfx-capture-dir` / `--vfx-ticks` / `--vfx-seed` belong solely to `atlantis_runtime`'s CLI (`src/runtime/cli.*`, `src/runtime/main.cpp`), preserving `Atlantis::RuntimeHost` CLI-freedom (ADR-0076) and `atlantis.remote/1` stability (ADR-0106).
   - `Atlantis.Vfx.Authoring` provides `VfxBatchVerifier` (`atlantis.vfx_verification_report/1`) and out-of-process `VfxPreviewLauncher`, allowing `Atlantis.Editor` and `Atlantis.Vfx.Cli` to launch live Vulkan previews without linking `Atlantis.Engine` or native DLLs.

## Consequences

- **Positive:** Zero VRAM growth when lighting/fog are unused; 100% deterministic sub-emitter simulation shared between C++ and C#; real Vulkan multi-keyframe visual verification without protocol churn.
- **Trade-offs:** Lighting evaluates directional lights + SH sky irradiance (not local point-light clusters or particle shadow maps); `.scene.txt` declarative `VfxComponent` remains deferred to a dedicated scene-schema Spec/ADR.

## Alternatives Considered

- **Runtime-only depth guard without static cycle rejection:** Rejected because invalid `.vfx.json` authoring mistakes should fail fast at cook/validate time with actionable diagnostics.
- **Adding `lightingInfluence`/`fogInfluence` into `VfxParticleInstance`:** Rejected because it would inflate the 80 B instance payload to 96 B across all unlit particles when per-batch push constants cost 0 B of vertex bandwidth.
- **Adding VFX preview commands to `atlantis.remote/1`:** Rejected to avoid protocol version churn while `atlantis_runtime --vfx-preview` cleanly handles standalone preview & capture.
