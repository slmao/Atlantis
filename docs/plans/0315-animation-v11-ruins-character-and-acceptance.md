# Plan 0315: Animation V1.1 Batch 6 — Real Skinned `RuinsAdventure` Character, Dual-Character Isolation, Footstep VFX & Release Acceptance

- **Spec:** [Spec 0315](../specs/0315-animation-v11-ruins-character-and-acceptance.md)
- **ADR:** [ADR 0349](../adr/0349-project-anim-append-cook-cooked-dir-index-and-gameplay-vfx-dispatch.md)
- **Status:** Approved
- **Approved:** 2026-12-26 (joint Human Review sign-off by slmao)
- **Author:** AI Agent (directed by slmao)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Complete Animation V1.1 by upgrading `RuinsAdventure` with repository-redistributable CC0 skinned characters (`RuinsHero` + external `Celebrate` + held socket prop + `RuinsGuardian` same-named `Walk` isolation), gameplay-layer footstep → VFX linkage, publish pipeline parity (`--cooked-dir` & sibling `*.anim.gltf` auto-append), and end-to-end Windows Vulkan standalone release acceptance.

## Tasks & Sequencing

1. **M1 — `project_cli` & `Atlantis.Animation.Cli` Publish Parity (`ADR 0349 D1/D2`):**
   - Add `CookedDirOverride` to `AnimationProjectIndexOptions` / `AnimationProjectIndex.Load(...)` and `--cooked-dir <dir>` to `Atlantis.Animation.Cli` (`validate`, `package`, `batch-verify`, `release-check`).
   - Update `project_cli.cpp` to pass `--cooked-dir <cookedOutDir>` to `runAnimCliBuildPackage` (dev build/run/test + Windows/Android publish) and auto-append sorted sibling `*.anim.gltf` files via `atlantis_gltf_importer --append-to-library` during `gltf_import` cooking (including them in the cook stamp).
   - Add focused unit tests in `tests/tools/project_cli/project_cli_tests.cpp` and `tests/csharp/Atlantis.Animation.Tests/Program.cs`.
2. **M2 — CC0 Skinned Characters, Prop, Authoring Docs & Footstep VFX (`RuinsAdventure` Assets):**
   - Author compact CC0-1.0 skinned glTF 2.0 assets:
     - `examples/csharp/RuinsAdventure/content/ruins_hero/ruins_hero.gltf` (`Idle` 1.0 s, `Walk` 0.8 s, `Run` 0.5 s, `Jump` 0.5 s, `Land` 0.25 s; articulated humanoid skeleton with `Hips`, `Spine`, `RightHand`, `LeftFoot`, `RightFoot`)
     - `examples/csharp/RuinsAdventure/content/ruins_hero/ruins_hero_celebrate.anim.gltf` (meshless animation-only `Celebrate` 0.5 s with reordered joint nodes)
     - `examples/csharp/RuinsAdventure/content/ruins_guardian/ruins_guardian.gltf` (`Idle` 1.2 s, `Walk` 1.6 s)
   - Author `assets/meshes/relic_torch.mesh.txt`, `assets/vfx/footstep_dust.vfx.json` (burst-only, desktop+mobile compliant), and canonical animation authoring docs under `assets/animations/`: `ruins_hero.{animcontroller,animbinding}.json`, `ruins_hero_{walk,run,land}.clipmeta.json` (footstep/land events `1001`), `ruins_guardian.{animcontroller,animbinding}.json`, plus updated `anim_package.manifest.json` / compiled packages and `ASSET_LICENSES.md`.
   - Update `assets/asset_catalog.txt` and `assets/scenes/ruins_level.scene.txt`: bind `RuinsHero` mesh to `PlayerVisualEntity` (`...010b`), remove occluding box mesh from `PlayerEntity` (`...0108`), add `PlayerPropEntity` (`...010c`, `relic_torch`) and `GuardianVisualEntity` (`...010d`, `RuinsGuardian` mesh).
3. **M3 — `RuinsAdventure` Gameplay Integration (`ADR 0349 D3`):**
   - Update `RuinsAdventureLevel.cs` with `PlayerPropEntity`, `GuardianVisualEntity`, `GuardianAnimationBindingId`, and `FootstepEventId = 1001`.
   - Update `RuinsAdventureModule.cs` (zero authoring references, zero physics/save/gate perturbation):
     - Load both Hero and Guardian bindings from `anim_package` (preferring `cooked/anim_package/` before `assets/animations/`), attach `PlayerPropEntity` to `PlayerVisualEntity`'s `RightHandSocket`, and step Guardian's `Walk` loop alongside Hero.
     - Load compiled `fx_footstep_dust.avfx` from `cooked/vfx_package/` (or test override), drain `AnimatorHost` events with reusable scratch buffer (`0 B` steady), and dispatch `context.Vfx.PlayOneShot(...)` on `FootstepEventId` with deterministic seeding & clean scene-transition/save-restore resets.
4. **M4 — Candidate Acceptance Tests, Failure Localization & Baseline:**
   - Update `tests/csharp/CMakeLists.txt` (`ruins-adventure-live` passes `--importer` + `--anim-cli` + `--vfx-cli` or `atlantis_project`) and `tests/csharp/Atlantis.Engine.Tests/Program.cs`:
     - Headless `ruins-adventure-headless`: verify bit-identical existing replays (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`), dual-character `Walk` duration/identity isolation (`0.8 s` vs `1.6 s`), held prop socket attachment, and footstep → VFX burst counts/ticks with zero duplicate/spurious fires across Blend1D speed changes, Jump/Land interruption, and save/load restore.
     - Live Windows Vulkan `ruins-adventure-live`: real glTF import + `--append-to-library` `Celebrate` + `anim_package` + `vfx_package` + full Vulkan playthrough (`VVL = 0`, skinned Hero + Guardian + prop socket + footstep VFX + `AnimationHostStats` readout).
   - Add standalone isolated-publish + failure-report localization test (copying published output outside project root, running `release-check --isolated-package`, verifying missing-asset failure diagnostics + Studio Debug model navigation) in `Atlantis.Animation.Tests` / `Atlantis.Editor.Tests` / `project_cli_tests`.
   - Run full native, C ABI/VVL, `project_cli`, `Atlantis.Engine.Tests`, `Atlantis.Animation.Tests`, `Atlantis.Editor.Tests`, policy checks, and record Windows desktop baseline (`1` hero, `64×13+64` props, `1K` crowd).

## Files Touched

- `src/csharp/Atlantis.Animation.Authoring/AnimationProjectIndex.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationVerificationReport.cs`
- `src/csharp/Atlantis.Animation.Cli/Program.cs`
- `src/tools/gltf_importer/main.cpp`
- `src/tools/project_cli/src/project_cli.cpp`
- `examples/csharp/RuinsAdventure/ASSET_LICENSES.md`
- `examples/csharp/RuinsAdventure/assets/asset_catalog.txt`
- `examples/csharp/RuinsAdventure/assets/meshes/relic_torch.mesh.txt`
- `examples/csharp/RuinsAdventure/assets/scenes/ruins_level.scene.txt`
- `examples/csharp/RuinsAdventure/assets/vfx/footstep_dust.vfx.json`
- `examples/csharp/RuinsAdventure/content/ruins_hero/ruins_hero.gltf`
- `examples/csharp/RuinsAdventure/content/ruins_hero/ruins_hero_celebrate.anim.gltf`
- `examples/csharp/RuinsAdventure/content/ruins_guardian/ruins_guardian.gltf`
- `examples/csharp/RuinsAdventure/assets/animations/*` (authoring `.animcontroller.json`, `.animbinding.json`, `.clipmeta.json`, plus regenerated `anim_package.manifest.json`, `anim_dependencies.json`, `compiled/*.animcompiled.json`)
- `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureLevel.cs`
- `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureModule.cs`
- `tests/csharp/CMakeLists.txt`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `tests/csharp/Atlantis.Animation.Tests/Program.cs`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `tests/tools/project_cli/project_cli_tests.cpp`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs`
- `docs/specs/0315-animation-v11-ruins-character-and-acceptance.md`, `docs/adr/0349-project-anim-append-cook-cooked-dir-index-and-gameplay-vfx-dispatch.md`, `docs/plans/0315-animation-v11-ruins-character-and-acceptance.md`, `docs/specs/README.md`

## Verification Checklist

- [x] Native Release builds (`atlantis_project`, `atlantis_project_cli_tests`, `atlantis_gltf_importer`, `atlantis_asset_cooker`, `atlantis_runtime_tests`, `atlantis_runtime_capi`, `atlantis_windows_sdk_dist`) succeed with 0 warnings/errors.
- [x] `atlantis_project_cli_tests` (`335/335` assertions), `atlantis_runtime_tests "[animation]"` (`10,679/10,679` assertions), and `ctest -R "^runtime_capi: "` (`9/9`, VVL = 0) pass cleanly.
- [x] C# Release out-of-tree builds (`-warnaserror`, `STRAY_BIN_OBJ=0`) + `Atlantis.Animation.Tests all`, `Atlantis.Vfx.Tests` (`184/184`), `Atlantis.Editor.Tests --repo` (`1936/1936`), and `Atlantis.Engine.Tests` (`ruins-adventure-headless`, `ruins-adventure-live`, `live-vfx-package`, `animation-headless`, `anim-sm-async-assets`, `lights-and-wind` on Windows Vulkan with VVL = 0) pass cleanly.
- [x] Cold-start `atlantis_project publish`, `build`, and `check` (`0` missing sources, `0` broken references across `25` refs) on `RuinsAdventure` produce an isolated Windows standalone package (`0` leaked authoring binaries/sources; `release-check --isolated-package` green for both `anim_package` and 6-effect `vfx_package`) and execute `full_clear` + `save_quit`/`continue` replays cleanly from an outside-repo copy (VVL = 0).
- [x] Failure-report localization check (missing compiled controller fails isolated `release-check` exit `2`; Studio Debug `JumpToReportTarget` navigates cleanly) and Windows desktop baseline recorded below.
- [x] `check_csharp_rules.cmake` (`31` projects / `163` files), `check_editor_app_packages.cmake`, `check_policy_negative.cmake`, and `git diff --check` pass cleanly.

## Windows Desktop Baseline (Release, Vulkan, VVL = ON)

- **Native CPU workload matrix (`atlantis_runtime_tests "[animation]"`):**
  - `1` hero, `64×13`-part (`0 B` steady alloc, `64` pose evals), `1K` crowd + socketed hero: `0.004 s` total; `64×13 + 64` socketed props (`64` evals, `64` cache hits, `0 B` steady alloc): `0.001 s` total.
- **Live `RuinsAdventure` (`full_clear`, 457 fixed ticks, 2 skinned roots + 1 shared rig part + 1 socketed prop + 6 mobile-tier VFX):**
  - `AnimationRuntimeStats`: `ActiveRoots = 2`, `SharedPaletteParts = 1`, `RegisteredSockets = 1`, `ActiveSocketAttachments = 1`, `SocketOrderRebuilds = 1`, `PaletteCapacityBytes = 98,304 B`.
  - Isolated standalone `RuinsAdventure.exe` (`atlantis.game_timing/1`): `startupMs = 805.5 ms`, `managedTickMs = 45.06 ms` (`0.099 ms/tick`), `gpuFrameP50Ms = 0.100 ms`, `gpuFrameP95Ms = 0.150 ms`, `gcGen0 = 0`, `gcGen1 = 0`, `gcGen2 = 0`.

## Rollback & Definition of Done

Revert the PR commit(s); `.askin`/`.aanim`/`.avfx` binary formats, Vulkan shaders, RHI, RenderGraph, C ABI `v1.23`, `atlantis.remote/1`, and NuGet packages are untouched. See [definition-of-done.md](../process/definition-of-done.md).
