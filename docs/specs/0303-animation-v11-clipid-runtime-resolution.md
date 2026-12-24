# Spec 0303: Animation V1.1 Batch 2 — End-to-End `SourceGuid + ClipId` Identity & Runtime Resolution

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-24
- **Approval:** slmao, 2026-12-24 (joint sign-off authorizing Spec 0303 + ADR 0338 + Plan 0303 implementation, verification, and PR)
- **Related Plan(s):** [Plan 0303](../plans/0303-animation-v11-clipid-runtime-resolution.md)
- **Related ADR(s):** [ADR 0338](../adr/0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md) (Accepted; extends ADR 0310, ADR 0314, ADR 0316, ADR 0319)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Carry persistent **`SourceGuid + ClipId`** clip identity end-to-end from `.animlib.json` and `atlantis.anim_compiled/1` into managed pose evaluation (`AnimationAssetPoseEvaluator`), `Atlantis.Engine` (`AnimationGraphLoader` / `AnimatorHost` load-time compact index binding), and native `AnimationHost` (deterministic library matching, external appended `.aanim` clip loading, and additive C ABI `v1.21` clip identity export), eliminating same-name clip collisions across multi-character projects.

## Goals & Non-Goals

- **Goals:**
  - Isolate same-name clips across distinct characters/libraries (`two-walks`: Character A `Walk` = 1.0 s, Character B `Walk` = 2.0 s) invariant to directory order, import order, and clip reordering in both managed pose evaluation and runtime `AnimatorHost` playback.
  - Record relative `.aanim` `artifactPath` (and optional `contentHash`) on `atlantis.anim_library/1` clips (including `--append-to-library` external clips such as `Celebrate`) and propagate `sourceGuid + clipId` + `clipBindings` into `atlantis.anim_compiled/1` without persisting raw numeric clip indices.
  - Resolve `(SourceGuid, ClipId)` once at load/attach/catalog-bump into compact `uint` clip indices in `AnimatorHost` (zero string lookup / `0 B/tick` on the hot path) while preserving 100% compatibility with legacy name-only `AnimationGraphBuilder` graphs and v1.11–v1.20 C ABI hosts.
  - Deterministically match sibling `.animlib.json` and load externally appended `.aanim` clips in native `AnimationHost` (with bone-path skeleton remapping when joint order differs), and diagnose missing files, ambiguous clip names, rigid-vs-skinned track mismatches, 0-channel clips, and multi-driver part conflicts.
- **Non-Goals:**
  - No changes to `.askin`/`.aanim` v1 binary formats, Vulkan shaders, RHI/RenderGraph, or NuGet dependencies (`allowed_packages.txt` untouched).
  - Strict 4-tier release verification & `atlantis_project publish` integration (Batch 3), Studio graph editing expansion (Batch 4), and socket/skin pose-cache unification (Batch 5) are deferred to their own Specs.

## Requirements

1. **R1 (Disambiguated Managed Pose Evaluator):**
   - `AnimationAssetPoseEvaluator` indexes clips by `(SourceGuid, ClipId)`, `ClipId`, and `ClipName` without overwriting same-name entries from different sources (`ClipCount` counts total indexed clips).
   - `FromDirectory` and `AnimationProjectIndex.CreatePoseEvaluator` pair each `.aanim` file with its co-located / matching-stem / `artifactPath`-referenced library first (matching by `(Name, DurationSeconds)` or `SourceClipIndex`) rather than a global name dictionary.
   - `TryGetClip(clipId, clipName, out clip, sourceGuid = null)` resolves exact `(SourceGuid, ClipId)` → unique `ClipId` → unique `ClipName` (refusing ambiguous name-only matches).
2. **R2 (Library Manifest `artifactPath`, Compiled Clip Identity & Multi-Part / Track Diagnostics):**
   - Add optional additive `artifactPath` and `contentHash` fields to `AnimationLibraryClip` (C++ `skeleton_library.h/.cpp` & C# `AnimationLibraryDocument.cs`); `atlantis_gltf_importer` populates `artifactPath` for initial imports and `--append-to-library` external clips.
   - Add optional additive `sourceGuid` on `CompiledStateDef` / `CompiledBlend1DChildDef` and optional `clipBindings` (`sourceGuid`, `clipId`, `clipName`, `skeletonSignature`, `artifactPath`, `targetKind`, `contentHash`) on `CompiledAnimationController` (no raw clip indices persisted).
   - `AnimationControllerCompiler` explicitly distinguishes `"skinned"` vs `"rigid"` `targetKind` (diagnosing rigid or 0-channel clips bound to skinned controllers) and diagnoses duplicate multi-driver ownership of the same `PartEntityGuid` across package bindings.
3. **R3 (`Atlantis.Engine` Compact-Index `(SourceGuid, ClipId)` Resolution):**
   - Extend `AnimationClipInfo` with backward-compatible optional trailing defaults (`string ClipId = "", string SourceGuid = ""`); extend `AnimationStateDef` / `AnimationBlend1DChild` / `AnimationGraphBuilder` with optional `clipId` / `sourceGuid`.
   - `AnimationGraphLoader` preserves `clipId` and `sourceGuid` from compiled controller JSON into `AnimationGraph`.
   - `AnimatorHost` resolves clips at attach / catalog-version change into compact `uint` indices via `(SourceGuid, ClipId)` → unique `ClipId` → unique `ClipName` (legacy fallback), emitting `Missing` / `Ambiguous` diagnostics and performing zero string lookups during steady-state stepping.
4. **R4 (Native `AnimationHost` Deterministic Library & External `.aanim` Loading + Additive C ABI `v1.21`):**
   - `AnimationHost::loadFromCatalog` sorts candidate `*.animlib.json` deterministically and matches by mesh stem / `parts[].meshAssetGuid` / `skeleton.signature` rather than taking an arbitrary first file; stores per-clip `(sourceGuid, clipId)` and loads external `.aanim` clips referenced by `artifactPath` (remapping skeleton channels via `computeSkeletonRemap` when needed) so externally appended clips (e.g. `Celebrate`) are directly playable by `ClipId` without mutating the base mesh `.aanim`.
   - Add additive C ABI `v1.21` (`1.21.0`, leaving `AtlantisAnimationClipInfo` frozen): `atlantis_rt_animation_get_clip_identity(rt, entity, clip_index, out_clip_id, clip_id_cap, out_source_guid, source_guid_cap)`, consumed opportunistically by `Atlantis.Engine` `GameHost` when host ABI >= `1.21`.

## Architectural Impact

**Yes** — extends `atlantis.anim_library/1` & `atlantis.anim_compiled/1` with additive optional clip-identity/artifact metadata, upgrades `Atlantis.Engine` and native `AnimationHost` clip binding to `(SourceGuid, ClipId)`, and bumps C ABI additively from `1.20.0` to `1.21.0`; recorded in [ADR 0338](../adr/0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md). Preserves zero `Atlantis.Engine → Authoring` dependency and zero NuGet changes.

## Verification Plan

1. C# tests (`Atlantis.Animation.Tests`):
   - `two-walks`: two characters with distinct `SourceGuid`/`ClipId`/folders and `Walk` durations (`1.0 s` vs `2.0 s`), invariant under swapped directory/import/clip order, across `AnimationAssetPoseEvaluator`, `AnimationControllerCompiler`, `AnimationGraphLoader`, and `AnimatorHost`!
   - Reordered bones (`Hand`/`Foot` swap) socket parity + ambiguous clip-name refusal + rigid-on-skinned / 0-channel / multi-driver part conflict diagnostics.
2. C++ tests (`atlantis_asset_system_tests`, `atlantis_runtime_tests`, `atlantis_runtime_capi_tests`):
   - `skeleton_library` JSON round-trip of `artifactPath` & `contentHash`.
   - `AnimationHost` deterministic `.animlib.json` selection, external appended `Celebrate` `.aanim` loading & playback by `ClipId` (including reordered skeleton remap), and `atlantis_rt_animation_get_clip_identity` C ABI `v1.21` check.
3. Policy & regression checks: `Atlantis.Editor.Tests --repo`, `csharp: rules`, `editor_app: package policy`, and `git diff --check`.
