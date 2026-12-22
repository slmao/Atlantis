# ADR 0310 — Skeleton Signatures, `atlantis.anim_library/1`, and Two-Stage Multi-Part Sharing

- **Status:** Accepted
- **Date:** 2026-12-22
- **Deciders:** slmao, Antigravity
- **Acceptance:** User directive, 2026-12-22 (Animation V1 Plan A1)
- **Related Spec:** [Spec 0273](../specs/0273-animation-v1-a1-skeleton-library-and-multipart-sharing.md)

## Context

Multi-part 3D characters in Atlantis (such as Tidefront Soldier with 13 parts and Engineer with 12 parts) currently duplicate `.aanim` data per mesh primitive, break clip references when DCC exports reorder animations, lack an animation-only glTF append flow, drop parent chains across non-joint helper nodes, and evaluate skeletal poses redundantly per mesh part. Meanwhile, legacy `.askin` v1 / `.aanim` v1 artifacts and existing `IAnimationView` / C ABI v1.12 contracts must keep working seamlessly.

## Decision

1. **D1 — Sidecar `atlantis.anim_library/1` manifest instead of breaking `.askin`/`.aanim` v1.**
   - Keep binary `.askin` v1 and `.aanim` v1 unchanged so all legacy scenes, tests, and readers stay compatible.
   - Emit `<name>.animlib.json` (`atlantis.anim_library/1`) alongside imported artifacts, storing canonical bone paths, 64-bit FNV-1a canonical `skeletonSignature` (computed identically in C++ `Atlantis::AssetSystem` and C# `Atlantis.Animation.Authoring`), persistent `ClipId`s (`clip_<16hex>`), per-part palette sharing groups, and structured import diagnostics.
   - Reimport matches clips strictly by `sourceKey`, then unique `name` + compatible `skeletonSignature` — **never by clip array order**.

2. **D2 — Canonical bone-path signatures + reference-pose verification.**
   - Bare joint names cannot guarantee compatibility (duplicate names or altered hierarchy/reference poses distort skinning). Every bone is keyed by its slash-delimited canonical path from skeleton root (`Root/Spine/Chest`), hashed with quantized reference TRS (`1e-3` quantization) for `skeletonSignature`.
   - `computeSkeletonRemap` maps reordered joints cleanly by canonical path and rejects missing bones, parent-path divergence, or reference-pose mismatch with exact bone-path diagnostics.

3. **D3 — Two-stage multi-part sharing in `AnimationHost` with O(1) hot-path binding.**
   - A character root entity (with or without a `Renderable`) owns one `EntityAnimator` and a list of bound compatible skinned part entities (`bindCharacterRig`, auto-populated from `ValidatedSceneData` hierarchy for non-Renderable roots on scene load).
   - Stage 1 evaluates local TRS and global bone transforms once per character per frame.
   - Stage 2 lets parts whose `SkinAssetData` matches the primary part's joint layout and inverse bind matrices (`areSkinsPaletteCompatible`) share the exact same GPU palette offset (`0` extra skin matrices, `0` extra SSBO bytes), while other compatible parts reuse the shared global bone transforms via their `SkeletonRemapTable` to emit only their own palette slice.
   - `AnimationHost::skinBindingForEntity` looks up a flat `partBindings_` entry in `O(1)` without touching scene hierarchy during extraction.

4. **D4 — Shared pure-managed C# library/diff/legacy services in `Atlantis.Animation.Authoring`.**
   - Mirror `atlantis.anim_library/1` and `computeSkeletonSignature` in `Atlantis.Animation.Authoring` (zero NuGet, zero Avalonia, zero `Atlantis.Engine`), providing `BuildReadOnlyLegacyView` (never creating disk files implicitly) and shared `AnimationLibraryService` queries so Editor Asset Browser, CLI, and MCP return identical compatible clip lists, selected-character dependency checks, and reimport diffs.

## Consequences

- **Positive:** Eliminates duplicate multi-part pose evaluation and redundant GPU palette uploads for identical-skin characters (e.g. 13→1 on Tidefront Soldier), makes clip references immune to export reordering, enables meshless animation-only glTF workflows, normalizes helper-node rigs with actionable diagnostics, and keeps `.askin`/`.aanim` v1 + C ABI v1.12 untouched.
- **Negative / Trade-offs:** Adds a tiny text JSON sidecar (`<name>.animlib.json`) per imported animated asset; canonical signature algorithm must stay bit-identical between C++ and C# (enforced by cross-language parity tests).

## Alternatives Considered

- **Upgrade `.askin`/`.aanim` to binary v2 immediately:** Rejected per Animation V1 Plan §2.3 & §4.1 ("先解决稳定引用和同角色部件共享，再决定是否升级二进制格式") — sidecar JSON gives human/AI readability and zero legacy breakage.
- **Share GPU palettes whenever bone names match:** Rejected — differing joint orders or inverse bind matrices across parts would corrupt vertex skinning; strict `areSkinsPaletteCompatible` check separates zero-copy palette sharing from remapped global-pose sharing.
