# ADR 0338 — End-to-End `SourceGuid + ClipId` Identity, External Clip Loading & Additive C ABI `v1.21`

- **Status:** Accepted
- **Date:** 2026-12-24
- **Accepted:** slmao, 2026-12-24 (joint review with Spec 0303 & Plan 0303)
- **Spec:** [Spec 0303](../specs/0303-animation-v11-clipid-runtime-resolution.md)
- **Plan:** [Plan 0303](../plans/0303-animation-v11-clipid-runtime-resolution.md)
- **Extends:** [ADR 0310](0310-skeleton-signatures-animation-library-and-two-stage-multipart-sharing.md), [ADR 0314](0314-compiled-animation-controller-package-and-shared-coauthoring-session.md), [ADR 0316](0316-batched-pose-submission-capi-v1-14-and-1d-blend-motion.md), [ADR 0319](0319-masked-overlay-slot-sockets-and-capi-v1-16.md)

## Context

Although Animation V1 minted persistent `ClipId` values in `atlantis.anim_library/1` and stored them on authoring states, four downstream seams still fell back to flat clip names or arbitrary file order:
- `AnimationAssetPoseEvaluator.FromDirectory` built a single global `clipName -> clipId` dictionary and overwrote `_byClipName[name]`, causing two characters with `Walk` (1.0 s vs 2.0 s) to collide.
- `AnimationGraphLoader` dropped `clipId` and passed only `clipName` into `AnimationGraphBuilder`, leaving `AnimatorHost` unable to disambiguate same-name clips.
- `AnimationHost::loadFromCatalog` picked the first `*.animlib.json` found in `importDir` and could not load external `.aanim` clips appended via `--append-to-library`.
- `AtlantisAnimationClipInfo` exposed only clip `name`, so managed `GameHost` could not observe native `ClipId` / `SourceGuid`.

## Decisions

### D1 — Composite `(SourceGuid, ClipId)` Logical Identity with Load-Time Compact Index Resolution
- Authoring, pose evaluation, compiled controllers (`atlantis.anim_compiled/1`), `AnimationGraphLoader`, and `AnimatorHost` identify logical clips by `(SourceGuid, ClipId)` (falling back to unique `ClipId`, then unique `ClipName` only for legacy name-only graphs/hosts).
- No raw numeric clip indices are persisted in compiled controller artifacts. `AnimatorHost` resolves clip identity once at attach / catalog version bump into compact `uint` arrays, preserving `0 B/tick` and zero string comparisons on the hot path.
- Ambiguous name-only matches fail cleanly with structured diagnostics instead of silently picking the last-loaded clip.

### D2 — Additive `artifactPath` on `atlantis.anim_library/1` & Native External Clip Loading
- `AnimationLibraryClip` gains optional additive `artifactPath` (relative to the `.animlib.json` file) and `contentHash` fields. `atlantis_gltf_importer` writes `artifactPath` for base imports and `--append-to-library` external clips (e.g. `Celebrate`).
- `AnimationHost::loadFromCatalog` deterministically selects matching `.animlib.json` manifests (by stem / `meshAssetGuid` / `skeletonSignature`) and loads external `.aanim` clips referenced by `artifactPath` onto the mesh resource (remapping bone channels via `computeSkeletonRemap` when needed).

### D3 — Strictly Additive C ABI `v1.21` (`atlantis_rt_animation_get_clip_identity`)
- `AtlantisAnimationClipInfo` remains binary-frozen. C ABI bumps additively from `1.20.0` to `1.21.0` with one query export, `atlantis_rt_animation_get_clip_identity`, returning `(clipId, sourceGuid)` for `(entity, clip_index)`.
- `Atlantis.Engine` queries it opportunistically when host ABI >= `1.21` and stays 100% compatible with `v1.11–v1.20` hosts.

## Consequences

- **Positive:** Multi-character projects with overlapping clip names (`Idle`, `Walk`, `Run`) and externally appended clips (`Celebrate`) resolve deterministically across Studio preview, CLI, managed `AnimatorHost`, and native `AnimationHost` with zero hot-path overhead and zero binary-format breaks.
- **Negative / Trade-offs:** Adds one C ABI query export (`1.21.0`) and optional JSON metadata fields on `.animlib.json` / `.animcompiled.json`.

## Alternatives Considered

- **Expanding `AtlantisAnimationClipInfo` struct with `clip_id` and `source_guid`:** Rejected because `AtlantisAnimationClipInfo` is a frozen C ABI struct; a separate additive query function keeps `v1.11–v1.20` ABI layout bit-identical.
- **Persisting raw `clipIndex` in compiled controllers:** Rejected because reimporting or appending clips can reorder indices, breaking compiled controllers without recompiling.
