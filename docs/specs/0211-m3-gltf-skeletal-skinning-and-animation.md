# Spec 0211: glTF Skeletal Skinning & Scene Animation Pipeline (M3-1)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-18
- **Related Plan(s):** [Plan 0211](../plans/0211-m3-gltf-skeletal-skinning-and-animation.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0043](../adr/0043-asset-system-module-boundary.md), [ADR-0084](../adr/0084-gltf-importer-tools-subsystem-boundary.md), [ADR-0086](../adr/0086-rhi-index-type-public-expression-and-backward-compatibility.md), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M3-1** (`Ruins Adventure` skeletal character & mechanism animation foundation) across `AssetSystem`, `gltf_importer`, `RuntimeHost`, `atlantis_runtime_capi` v1.2, and `Atlantis.Engine` — with **zero shader permutation explosion** and **zero static-mesh regression**:
1. **Companion Binary Artifacts (`R1`):** Add `.askin` (v1) and `.aanim` (v1) binary codecs plus deterministic CPU pose/clip/cross-fade & linear-blend skinning evaluator in `Atlantis::AssetSystem` (Core-only).
2. **glTF 2.0 Skin & Animation Import (`R2`):** Extend `atlantis_gltf_importer` to export `JOINTS_0`/`WEIGHTS_0`, `skins`, and `animations` (`Step`, `Linear`, `CubicSpline` over TRS) alongside existing `.amesh` artifacts, preserving per-vertex influences through handedness splits.
3. **Runtime Per-Instance Skinning & Scene-Node Animation (`R3`):** Load companion `.askin`/`.aanim` in `RuntimeApplication`, step entity animators deterministically, update per-instance host-coherent 60-byte `renderer::Mesh` vertex buffers (automatically inheriting Forward/Deferred PBR, shadows, normal maps, and selection outlines), and drive rigid scene-node TRS channels.
4. **C ABI v1.2 & Managed `IAnimationView` (`R4`):** Expose deterministic clip query, play/stop/cross-fade, step, and state APIs via `atlantis_runtime_capi` v1.2 and `Atlantis.Engine` (`IGameContext.Animations`, plus zero-GPU `HeadlessAnimationView` for `ReplayRunner`).

## Problem & Goals

- `atlantis_gltf_importer` currently ignores glTF `JOINTS_0`, `WEIGHTS_0`, `skins`, and `animations`; characters and scene mechanisms cannot animate.
- Duplicating all 40+ Forward/Deferred/Shadow/Reflection Slang shaders for skinned variants would double SPIR-V count and risk Bistro performance regressions.

**Goals:** Support glTF skeletal skinning (character run/jump + clip cross-fade) and rigid scene-node animations (rotating crystals, moving bridges) end-to-end from `atlantis_project import-gltf` through `Atlantis.Engine`, keeping static-mesh rendering, `.amesh` v4/v5, `asset_catalog.txt`, and all existing shaders byte-for-byte unchanged.

## Non-Goals

- No GPU compute skinning or shader skinning variants in Phase 01 (pre-pass host-coherent 60-byte vertex skinning handles Phase 01 character budgets; future compute skinning upgrades internally behind the same `.askin`/`.aanim` + C ABI contracts).
- No morph targets (`weights`), IK solvers, animation state-machine graph editors, or audio/HUD/save systems (M3-2/M3-3).
- No edits to `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `World`, `Connection`, `Remote`, `Authoring`, `Editor`, `asset_cooker`, or `shaders/`.

## Requirements

- **R1 — Companion `.askin`/`.aanim` Codecs & Deterministic Evaluator (`src/asset_system/`):**
  - `animation_artifact.h/.cpp` (Core-only, explicit little-endian shift/mask, zero struct `memcpy`):
    - **`.askin` v1 (magic `"ASKN"`):** `meshAssetId`, `vertexCount`, `jointCount` (`<= 256`), joint hierarchy (`name`, `parentIndex`, bind TRS, column-major `inverseBindMatrix[16]`), and `vertexCount` influences (`uint16_t joints[4]`, normalized finite `float weights[4]`).
    - **`.aanim` v1 (magic `"AANM"`):** `clips[]` (`name`, `durationSeconds`, `channels[]` targeting `SkinJoint` index or `SceneNode` name; `Translation`/`Rotation`/`Scale`; `Step`/`Linear`/`CubicSpline`; non-decreasing finite keyframe times & values).
  - `animation_eval.h/.cpp` (pure CPU, deterministic, zero per-frame allocations into caller buffers):
    - `sampleAnimationClip` + `blendPoses` (shortest-arc quaternion `slerp`, Hermite `CubicSpline`) -> hierarchical joint global matrices -> `skinMatrix[j] = invRoot * jointGlobal[j] * inverseBindMatrix[j]`.
    - `evaluateLinearBlendSkinning` transforming 60-byte `.amesh` vertices (`position`, `normal` via upper 3×3 cofactor/normalized blend, `tangent.xyz`, preserving `color`, `uv0`, `tangent.w`).
- **R2 — glTF Skin & Animation Export (`src/tools/gltf_importer/`):**
  - Read optional `JOINTS_0` (u8/u16) and `WEIGHTS_0` (f32/u8-norm/u16-norm), carrying per-vertex influences through handedness-split duplication identically to vertex positions.
  - Emit sibling `<base>.askin` beside `<base>.amesh` when a primitive has `JOINTS_0`/`WEIGHTS_0` and a referencing node carries `skin != nullptr` (validating joint bounds and finite weights; identity IBM fallback per glTF 2.0).
  - Emit sibling `<base>.aanim` alongside animated meshes (and `<name>.aanim` for scene-node animations) whenever `data->animations_count > 0`; non-animated glTF imports stay byte-identical.
- **R3 — Runtime Animation Host & Per-Instance Skinning (`src/runtime/`):**
  - When loading a cooked `.amesh`, opportunistically load sibling `<mesh>.askin` / `<mesh>.aanim` (and scene-level `<scene>.aanim`), retaining bind-pose 60-byte vertices only for skinned meshes (zero overhead on static meshes).
  - Maintain per-entity `EntityAnimator` state and lazy per-instance `renderer::Mesh` (via existing `renderer::createMesh()`) so multiple entities sharing one skinned `.amesh` animate independently.
  - `stepAnimations(float deltaSeconds)` advances playing clips & cross-fades, writes skinned 60-byte vertices into `mesh.vertexBuffer().mappedData()` (host-coherent), and updates rigid scene-node `World` transforms; `resolveMeshForEntity` binds the skinned instance in both live frames (`runtime_application.cpp`) and offscreen captures (`frame_capture.cpp`).
- **R4 — Additive `atlantis_runtime_capi` v1.2 & `Atlantis.Engine` `IAnimationView` (`src/runtime/capi/`, `src/csharp/Atlantis.Engine/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `2u` (strictly additive) with `struct_size`-validated `AtlantisAnimationClipInfo`, `AtlantisAnimationState`, and functions: `atlantis_rt_get_animation_clip_count`, `atlantis_rt_get_animation_clip_info`, `atlantis_rt_play_animation`, `atlantis_rt_stop_animation`, `atlantis_rt_step_animations`, `atlantis_rt_get_animation_state`.
  - Expose `IGameContext.Animations` (`IAnimationView`: `GetClipCount`, `GetClipInfo`, `Play`, `Stop`, `Step`, `GetState`) in `Atlantis.Engine`, with P/Invokes quarantined under `Native/` and a pure-managed `HeadlessAnimationView` for `ReplayRunner`.

## Design

```mermaid
flowchart TD
    GLTF["glTF 2.0 (skins + animations)"] --> IMP["atlantis_gltf_importer"]
    IMP --> MESH["&lt;mesh&gt;.amesh (unchanged v5)"]
    IMP --> SKIN["&lt;mesh&gt;.askin (v1) + .aanim (v1)"]
    MESH --> RT["RuntimeApplication (Bind Pose + Shared Static)"]
    SKIN --> RT
    CS["C# GameLogic (IGameContext.Animations)"] -->|"atlantis_runtime_capi v1.2"| RT
    RT -->|"stepAnimations(dt) -> evaluateLinearBlendSkinning"| VB["Per-Instance Mesh VertexBuffer (60B host-coherent)"]
    VB --> REN["Existing Renderer / Forward &amp; Deferred PBR / Shadows"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md) (companion `.askin`/`.aanim` binary artifacts preserving `.amesh`/`asset_catalog` compatibility, host-coherent 60-byte per-instance skinning avoiding shader permutation explosion, and additive `atlantis_runtime_capi` v1.2).

## Alternatives Considered

- **Vertex-shader skinning (`#ifdef ATLANTIS_SKINNED`) across existing shaders:** Rejected; doubles SPIR-V variants across 40+ Forward/Deferred/Shadow/Reflection shaders and widens all vertex layouts/descriptor sets.
- **Add `CatalogAssetType::Skin`/`Animation` to `asset_catalog.txt`:** Rejected; forces coordinated schema changes across C# SDK, Editor, MCP, Cooker, and conformance vectors, whereas sibling `.askin`/`.aanim` beside `.amesh` ships automatically in both dev builds and `atlantis_project publish`.
- **Add RHI compute pipelines + SSBOs now:** Rejected per `AGENTS.md` (no speculative abstraction); Phase 01 character vertex counts skin in `< 0.5 ms` on CPU, and future GPU compute skinning slots cleanly behind the exact same `.askin`/`.aanim` and C ABI surface.

## Verification Plan

1. **Asset System & glTF Importer Tests (`ctest -R "asset_system|gltf_importer"`):** `.askin`/`.aanim` binary round-trip & malformed rejection, `Step`/`Linear`/`CubicSpline` sampling + cross-fade math, linear-blend skinning accuracy (pos/normal/tangent), handedness-split weight preservation, and module boundary scans.
2. **C ABI v1.2 & Managed C# Tests (`ctest -R "runtime_capi"` & `ctest -L csharp`):** C11 header conformance, ABI validation errors, `csharp: rules` (zero NuGet, `Native/` quarantine), headless `HeadlessAnimationView`, and live Vulkan skinned-mesh + rigid-node animation rendering confirming actual rendered pixel change between `t=0` and `t=0.5s` (`VVL_HITS=0`).
3. **Relocated SDK E2E:** `atlantis_project import-gltf` on a rigged/animated glTF -> `build` -> `test --json` (live Vulkan + `VVL_HITS=0`).
4. **Performance Gate:** Run `atlantis_runtime --gate --applies`; because `src/runtime/` matches, run clean Release `atlantis_runtime --gate --json` and confirm `verdict: pass`.
