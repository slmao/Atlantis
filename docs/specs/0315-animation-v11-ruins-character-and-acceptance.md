# Spec 0315: Animation V1.1 Batch 6 — Real Skinned `RuinsAdventure` Character, Dual-Character Isolation, Footstep VFX & Release Acceptance

- **Status:** Approved
- **Approved:** 2026-12-26 (joint Human Review sign-off by slmao)
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-26
- **Related Plan(s):** [Plan 0315](../plans/0315-animation-v11-ruins-character-and-acceptance.md)
- **Related ADR(s):** [ADR 0349](../adr/0349-project-anim-append-cook-cooked-dir-index-and-gameplay-vfx-dispatch.md) (Accepted; extends ADR 0286, ADR 0310, ADR 0314, ADR 0335, ADR 0338, ADR 0339, ADR 0344, ADR 0345, ADR 0346)

## Problem

Batches 1–5 closed the animation authoring, identity, verification, co-authoring, and runtime pose/socket gaps, yet the flagship sample `RuinsAdventure` still lacks a repository-shippable skinned character mesh, real authoring documents, an external appended animation clip, a held socket prop, a second character exercising same-named clip isolation, and a gameplay footstep → VFX linkage. Additionally, two real project-publish seams remain:

1. `atlantis_project publish` cooks glTF imports into `<staging>/cooked/imports/`, whereas `Atlantis.Animation.Cli package` reads `atlantis.project.json`'s `cookedDir` (`.atlantis/cooked`), missing freshly cooked `.animlib.json`/`.aanim` on clean checkouts.
2. `atlantis_project` runs `atlantis_gltf_importer` on base `.gltf` entries but has no cook hook to run `--append-to-library` for external animation-only `.anim.gltf` clips (such as `Celebrate`) alongside a character import.

## Goals

- Equip `RuinsAdventure` `PlayerVisualEntity` with a CC0 repository-redistributable skinned humanoid glTF (`Idle`, `Walk`, `Run`, `Jump`, `Land`) + external animation-only `Celebrate` (reordered joints) + `RightHandSocket` with a visible held relic prop, preserving existing physics controller, save/load, replay bit-identity, and `ExitGateEntity` single-writer logic untouched.
- Add a second CC0 skinned character (`RuinsGuardian`) with a same-named `Walk` clip (`1.6 s` vs Hero `0.8 s`) to prove end-to-end `(SourceGuid, ClipId)` isolation from authoring through isolated publish and live Vulkan playback.
- Wire canonical `.clipmeta.json` footstep/land events to a CC0 VFX dust burst (`footstep_dust.vfx.json`) strictly inside `RuinsAdventureModule` (gameplay layer — zero animation → VFX dependency), proving no duplicate/spurious triggers across Blend1D speed changes, Jump/Land interruption, save/load, and deterministic replay.
- Close the two `atlantis_project` publish seams (`--cooked-dir` forwarding and sibling `*.anim.gltf` auto-append) and verify real Windows Vulkan import → edit → publish → isolated standalone playthrough → failure-report localization, plus record the desktop animation baseline (`1` hero / `64×13+64` props / `1K` crowd).

## Non-Goals

- Changing `.askin`, `.aanim`, or `.avfx` binary formats, Vulkan shaders, RHI, RenderGraph, C ABI (`v1.23`), `atlantis.remote/1`, or NuGet packages.
- Adding Linux-specific code or CI (excluded in Phase 1 per `AGENTS.md`).
- Implementing V1.2/V2 features (foot-sync phase markers, 2D blend trees, IK, Root Motion).
- Running Android on-device hardware benchmarks (hardware-gated follow-up; Android publish path stays supported via shared `project_cli` hooks).

## Requirements

- **R1 (Real Skinned Hero, External Clip & Held Prop in `RuinsAdventure`):** Author CC0-1.0 skinned `content/ruins_hero/ruins_hero.gltf` (`Idle` 1.0 s, `Walk` 0.8 s, `Run` 0.5 s, `Jump` 0.5 s, `Land` 0.25 s; articulated hierarchy including `Hips`, `Spine`, `RightHand`, `LeftFoot`, `RightFoot`) and animation-only `content/ruins_hero/ruins_hero_celebrate.anim.gltf` (`Celebrate` 0.5 s, reordered joint nodes), plus visible prop `assets/meshes/relic_torch.mesh.txt`. Bind `RuinsHero` mesh to `PlayerVisualEntity` (`...010b`), remove occluding box mesh from `PlayerEntity` (`...0108`) without altering its transform/physics/replays, and attach `PlayerPropEntity` (`...010c`) to `RightHandSocket` at runtime. Document all asset licenses in `ASSET_LICENSES.md`.
- **R2 (Second Character Same-Named `Walk` Isolation):** Author CC0-1.0 skinned `content/ruins_guardian/ruins_guardian.gltf` (`Idle` 1.2 s, `Walk` 1.6 s) on `GuardianVisualEntity` (`...010d`) with its own `ruins_guardian.{animcontroller,animbinding}.json` bound by `(SourceGuid, ClipId)`. Hero `Walk` (`0.8 s`) and Guardian `Walk` (`1.6 s`) must resolve deterministically with zero cross-talk in `AnimationProjectIndex`, `Atlantis.Animation.Cli`, Studio, `AnimationHost`, and live Vulkan.
- **R3 (Authoring Sources & Gameplay-Layer Footstep → VFX):** Author canonical `assets/animations/ruins_hero.{animcontroller,animbinding}.json`, `ruins_hero_{walk,run,land}.clipmeta.json` (footstep/land events `eventId = 1001`), and `assets/vfx/footstep_dust.vfx.json` (burst-only, desktop+mobile compliant). `RuinsAdventureModule` loads `fx_footstep_dust.avfx` from `cooked/vfx_package/` (or override), drains `AnimatorHost` events (`0 B` steady scratch), and dispatches `context.Vfx.PlayOneShot(...)` strictly in gameplay code (`Atlantis.Animation.*` never references VFX). Verify zero duplicate/spurious triggers across Walk↔Run Blend1D speed changes, Jump/Land interruption, `save_quit`→`continue` save/load, and repeated deterministic replays.
- **R4 (`atlantis_project` Publish Parity for Appended Clips & Staged `cookedDir`):** Add `AnimationProjectIndexOptions.CookedDirOverride` and CLI `--cooked-dir <dir>` (`validate`/`package`/`release-check`/`batch-verify`), and pass `--cooked-dir <cookedOutDir>` from `project_cli` during `build`/`run`/`test`/`publish` (Windows & Android). In `project_cli`'s `gltf_import` cook step, discover sorted sibling `*.anim.gltf` files next to the source `.gltf`, run `atlantis_gltf_importer --append-to-library`, merge `<stem>.aanim` and the updated `<slug>.animlib.json` into `<importDir>/`, and include `*.anim.gltf` in the incremental cook cache stamp.
- **R5 (Candidate Acceptance & Baseline):** Verify end-to-end on Windows Vulkan:
  1. `atlantis_project check` / `build` / `publish` on `RuinsAdventure` emits standalone `cooked/anim_package`, `cooked/vfx_package`, and skinned `cooked/imports/` with `0` leaked authoring binaries/sources and passes `release-check --isolated-package`.
  2. Launching the published standalone package from an isolated copy outside the repo executes `full_clear` + `save_quit`/`continue` replays cleanly with VVL = 0, real skinned Hero & Guardian, held prop socket follow, external `Celebrate` overlay, and footstep VFX triggers.
  3. Failure-report localization: removing a required clip/dependency or introducing an expectation mismatch fails `release-check` with actionable diagnostics and navigates cleanly in Studio Debug model.
  4. Record the Windows desktop animation baseline (`1` hero, `64×13+64` props, `1K` crowd: pose evals, steady allocs, skin palette bytes) via `AnimationHostStats` / `atlantis_rt_animation_get_stats`.

## Architectural Impact

**Yes (scoped tooling/sample boundaries)** — defines `atlantis_project` sibling `*.anim.gltf` auto-append + `--cooked-dir` forwarding and reaffirms gameplay-layer event-to-VFX dispatch isolation; recorded in [ADR 0349](../adr/0349-project-anim-append-cook-cooked-dir-index-and-gameplay-vfx-dispatch.md). Zero binary format, shader, RHI, RenderGraph, C ABI, or NuGet changes.
