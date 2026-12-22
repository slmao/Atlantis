# Spec 0273 — Animation V1 A1: Skeleton Signatures, Persistent Clip Library, Animation-Only Append & Multi-Part Sharing

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Approval:** Approved (user directive, 2026-12-22, Animation V1 Plan A1)
- **Related Plan(s):** [Plan 0273](../plans/0273-animation-v1-a1-skeleton-library-and-multipart-sharing.md)
- **Related ADR(s):** [ADR 0310](../adr/0310-skeleton-signatures-animation-library-and-two-stage-multipart-sharing.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Delivers **A1** of Atlantis Animation V1 on top of A0 ([Spec 0271](0271-animation-v1-a0-clock-events-and-authoring-core.md)): canonical skeleton descriptors with bone-path hierarchy signatures and joint remap tables (`R1`), persistent `ClipId` animation library manifests (`atlantis.anim_library/1`) with reorder-safe reimport diffing and animation-only glTF append (`R2`), importer normalization & diagnostics for helper nodes, non-identity roots, multi-skin meshes, and format limits (`R3`), two-stage multi-part pose/GPU-palette sharing and non-Renderable character root playback in `AnimationHost` (`R4`), and shared C# library/legacy-adapter/dependency/diff services in `Atlantis.Animation.Authoring` (`R5`). Existing `.askin` v1, `.aanim` v1, `IAnimationView`, and C ABI v1.12 remain 100% compatible.

## Motivation

Today, multi-part characters (e.g. Tidefront Soldier: 13 parts, Engineer: 12 parts) duplicate identical `.aanim` payloads and evaluate the same skeleton once per part; clip references depend on fragile array order or name matching; animation-only glTFs cannot append clips onto an existing skeleton; intermediate non-joint helper nodes sever joint parent chains; and non-Renderable character root entities cannot drive child skinned parts.

## Goals & Non-Goals

- **Goals:** Canonical bone-path skeleton signatures & joint remap tables; persistent `ClipId` immune to source clip reordering; animation-only glTF append to an existing skeleton; importer diagnostics for limits/helper-nodes/multi-skin/non-identity roots; two-stage multi-part runtime sharing (shared local+global pose, plus direct GPU palette reuse when joint layout & inverse bind matrices match); read-only legacy adapter and shared Browser/CLI/MCP compatibility & dependency queries.
- **Non-Goals:** Binary `.askin`/`.aanim` v2 changes, C ABI changes (`A4`), heterogeneous retargeting / Humanoid, Avalonia UI panels (`A2`–`A3`), or controller runtime blend trees (`A4`).

## Requirements

### Functional

- **R1 (Skeleton Descriptor, Signature & Remap Table — `Atlantis::AssetSystem`):**
  - Build `SkeletonDescriptor` with canonical bone paths (`Root/Spine/...`, disambiguating duplicate names by path), parent indices, reference bind TRS, and a deterministic 64-bit hex `skeletonSignature` (computed from canonical sorted bone-path hierarchy + quantized bind-pose compatibility).
  - `computeSkeletonRemap(source, target)` maps source joint indices to target joint indices by canonical bone path (handling reordered joint arrays cleanly). Rejects missing bones, parent-path mismatches, or incompatible reference spaces with exact bone-path diagnostics (never matching by bare leaf name alone).
  - `areSkinsPaletteCompatible(a, b)` checks whether two skins share identical joint count, bone order, parent chain, and `inverseBindMatrix` (within `1e-5`) to qualify for zero-copy GPU palette sharing.
- **R2 (Persistent `ClipId`, Library Manifest, Reimport Diff & Animation-Only Append — `AssetSystem` + `gltf_importer`):**
  - Emit `<name>.animlib.json` (`schemaVersion: "atlantis.anim_library/1"`) containing `sourceGuid`, `skeletonId`, `skeletonSignature`, `bones[]`, `parts[]` (`meshAssetGuid`, `baseName`, `paletteShareGroup`, `compatible`, `diagnostic`), `clips[]` (`clipId`, `sourceKey`, `name`, `durationSeconds`, `skeletonSignature`, `loopDefault`, `channelCount`, `targetKind`, `sourceClipIndex`), and `diagnostics[]`.
  - Mint deterministic `clipId` on first import (`clip_<16hex>`). On reimport (`--existing-library=<path>`), preserve `clipId` by matching `sourceKey` first, then unique `name` + compatible `skeletonSignature`; **never guess by array order**. Swapping clip order (e.g. `Idle/Walk/Run` → `Run/Walk/Idle`) preserves every `clipId` verbatim. Emit structured reimport diff (`Matched`, `Reordered`, `Added`, `Missing`, `Ambiguous`, `IncompatibleSkeleton`).
  - Support animation-only glTF append (`--append-to-library=<path>` / `importAnimationOnlyGltf`): accepts meshless glTFs, validates skeleton compatibility against the target library, remaps channels via `SkeletonRemapTable`, writes remapped `.aanim` and updated `.animlib.json`.
- **R3 (Importer Rig Normalization & Diagnostics — `gltf_importer`):**
  - Walk past static intermediate non-joint helper nodes in `buildSkinAssetData` to recover the true ancestor joint and compose static intermediate transforms into bind TRS; emit node-path diagnostics for animated/non-normalizable helper nodes, non-identity skeleton roots, same-mesh different-skin conflicts, and format limits (`256` joints, `4` influences/vertex, `128` clips) in `import_report.txt` and `<name>.animlib.json`.
- **R4 (Two-Stage Multi-Part Sharing & Persistent `ClipId` Runtime — `Atlantis::RuntimeHost`):**
  - `AnimationHost` supports `bindCharacterRig`, `addCharacterRigPart`, `unbindCharacterRig`, and `playAnimationByClipId` (resolving `ClipId` via loaded library/clip metadata, unaffected by clip order).
  - Non-Renderable character root entities drive all bound compatible skinned part entities through one `EntityAnimator` per character instance (different instances keep independent playback clocks; adding/removing a part does not restart whole-body playback).
  - **Two-stage sharing in `prepareGpuPalette`:** (1) evaluate local TRS and global bone transforms once per character; (2) parts where `areSkinsPaletteCompatible` holds share the primary part's GPU palette slice directly (0 duplicate skin matrices, 0 extra SSBO slots); other compatible parts reuse the shared global bone transforms via their `SkeletonRemapTable` to emit their own palette slice.
  - `RuntimeApplication` automatically binds compatible multi-part skinned descendants under non-Renderable root nodes from `ValidatedSceneData` hierarchy on scene load.
- **R5 (C# Co-Authoring Library, Legacy Adapter & Shared Queries — `Atlantis.Animation.Authoring`):**
  - Add `AnimationLibraryDocument` (`atlantis.anim_library/1`, canonical signature matching C++ bit-for-bit, `SkeletonRemapTable`, `BuildReadOnlyLegacyView` for legacy assets without creating files on disk until saved).
  - Add `AnimationLibraryService` shared by future Asset Browser, CLI, and MCP: `QueryCompatibleClips`, `QueryCharacterDependencies` (scoped to one selected character; detects missing/ambiguous `ClipId` and blocks publish), `ComputeReimportDiff`, and `ApplyReimportMapping` (manual remap repair).
  - Add optional `ClipId` on `AnimStateDoc` and `SkeletonSignature` on `AnimationControllerDocument` (100% backward compatible with A0 documents).

### Non-functional

- **Compatibility & Performance:** `.askin` v1 / `.aanim` v1 unchanged; single-entity, rigid, static-scene (`0 B`), and crowd cache (`> 16`) paths stay zero-overhead; pure-managed zero-NuGet `Atlantis.Animation.Authoring` stays forbidden in runtime/game projects.

## Architectural Impact

**Yes** — adds `atlantis.anim_library/1` manifest and skeleton signature/remap contract in `Atlantis::AssetSystem` (preserving ADR-0043 Core-only boundary), extends `gltf_importer` with reimport/append modes, adds two-stage multi-part rig sharing in `AnimationHost`, and extends `Atlantis.Animation.Authoring` with shared query/diff/legacy services. Recorded in [ADR 0310](../adr/0310-skeleton-signatures-animation-library-and-two-stage-multipart-sharing.md). Zero C ABI, shader, RHI, Renderer, or NuGet changes.

## Alternatives Considered

See [ADR 0310](../adr/0310-skeleton-signatures-animation-library-and-two-stage-multipart-sharing.md).

## Testing & Verification Plan

- **C++ `AssetSystem` (`atlantis_asset_system_tests`):** Bone-path signatures, reordered-joint remap, bare-name-collision & reference-space incompatibility rejection, palette compatibility check, `atlantis.anim_library/1` round-trip, reorder-safe reimport diff, and animation-only clip remapping.
- **C++ `gltf_importer` (`atlantis_gltf_importer_tests`):** Multi-part GLB import emitting `<name>.animlib.json`, clip-order swap preserving `ClipId` on `--existing-library`, meshless animation-only `--append-to-library` with reordered joints, helper-node parent normalization, non-identity root & same-mesh-different-skin diagnostics.
- **C++ `Runtime` CPU & GPU (`atlantis_runtime_tests`, `atlantis_runtime_gpu_tests`, `VVL=0`):** Non-Renderable root driving identical + remapped parts with 1 pose evaluation (`evaluatedPoseCount == 1`) & shared GPU palette slice (`sharedPalettePartCount`), part add/remove without restarting clock, two independent character instances, and `playAnimationByClipId` across reordered clips.
- **C# (`Atlantis.Animation.Tests`, `check_csharp_rules.cmake`):** Cross-language C++/C# skeleton signature parity, compatible-clip & selected-character dependency queries, publish-blocking missing clip check, reimport diff + manual remap repair, read-only legacy view, plus full `78+` C# & GPU regression pass (`VVL=0`).
