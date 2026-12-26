# ADR 0349 — Project Animation-Only Append Cook Integration, Staged Cooked-Dir Indexing & Gameplay-Layer Event-to-VFX Dispatch

- **Status:** Accepted
- **Date:** 2026-12-26
- **Spec:** [Spec 0315](../specs/0315-animation-v11-ruins-character-and-acceptance.md)
- **Plan:** [Plan 0315](../plans/0315-animation-v11-ruins-character-and-acceptance.md)
- **Extends:** ADR 0286, ADR 0310, ADR 0314, ADR 0335, ADR 0338, ADR 0339, ADR 0344, ADR 0345

## Context

Turning `RuinsAdventure` into a real publishable skinned-character sample exposed two packaging gaps and one cross-subsystem boundary choice:

1. `atlantis_project publish` cooks glTF imports into `<staging>/cooked/imports/`, while `Atlantis.Animation.Cli package` resolved `cookedDir` solely from `atlantis.project.json` (`.atlantis/cooked`), causing clean-checkout publishes to miss freshly imported `.animlib.json` and `.aanim` assets.
2. `atlantis_gltf_importer --append-to-library` supported external meshless animation-only glTFs, but `atlantis_project` had no deterministic cook step to invoke it during `build`/`publish`.
3. Connecting animation footstep events to VFX effects must not couple `Atlantis.Animation.*` or `Atlantis.Engine`'s animation runtime to the VFX subsystem.

## Decisions

- **D1 — Explicit `--cooked-dir` Override for Staged Builds & Publishes:** Add optional `CookedDirOverride` to `AnimationProjectIndexOptions` and `--cooked-dir <dir>` to `Atlantis.Animation.Cli` (`validate`, `package`, `batch-verify`, `release-check`). `project_cli` passes the active cook output directory (`<project>/.atlantis/cooked` in dev builds; `<staging>/cooked` in Windows/Android publish) so animation packaging and isolated verification always index the exact cooked `.animlib.json`/`.aanim` emitted by that build.
- **D2 — Deterministic Sibling `*.anim.gltf` Auto-Append in `project_cli`:** During a `gltf_import` cook step in `project_cli`, if `<importDir>/<slug>.animlib.json` was emitted, discover all sibling `*.anim.gltf` files in `step.sourcePath.parent_path()` in sorted lexicographical order, invoke `atlantis_gltf_importer --append-to-library=<libPath>` into a temporary staging folder, copy each resulting `<stem>.aanim` into `<importDir>/`, replace `<importDir>/<slug>.animlib.json` with the merged manifest, and hash `*.anim.gltf` files into the incremental cook cache stamp. No changes to `asset_catalog.txt` schema or `.animlib.json` format.
- **D3 — Gameplay-Layer Event-to-VFX Dispatch:** Keep `Atlantis.Animation.Authoring`, `Atlantis.Engine` animation types, and native `AnimationHost` strictly unaware of VFX. Gameplay modules (`RuinsAdventureModule`) consume `AnimatorHost.DrainEvents(...)` and invoke `IGameContext.Vfx.PlayOneShot(...)` against compiled `.avfx` programs loaded from `cooked/vfx_package/`.

## Consequences

- **Positive:** Clean-checkout `atlantis_project publish` packages skinned meshes, base clips, external appended clips (`Celebrate`), compiled animation packages, and compiled VFX packages in one reproducible command; animation and VFX remain independently testable and zero-coupled.
- **Trade-offs:** Adopts `*.anim.gltf` naming convention inside a character's `content/<slug>/` folder for automatic animation-only append (explicit manual `--append-to-library` remains unchanged).

## Alternatives Considered

1. **Add a new `gltf_anim_append` catalog asset type:** Rejected as unnecessary schema expansion in `asset_catalog_source` when animation-only clips are scoped to a parent character import directory and already have no standalone catalog GUID.
2. **Subscribe VFX directly inside `AnimatorHost` or `AnimationHost`:** Rejected to preserve strict module boundaries (`Atlantis.Engine` animation and VFX remain orthogonal views on `IGameContext`).
