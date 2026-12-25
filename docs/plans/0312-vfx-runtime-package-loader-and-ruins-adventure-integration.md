# Plan 0312: Zero-Authoring Runtime `VfxPackageLoader` & Official `RuinsAdventure` End-to-End VFX Integration

- **Spec:** [Spec 0312](../specs/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md)
- **ADR:** [ADR 0346](../adr/0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** 2026-12-25 (joint Human Review sign-off by slmao authorizing implementation through verification and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Add pure-runtime, zero-authoring `VfxPackageLoader` / `LoadedVfxPackage` and optional `ReplayRunner.RunHeadless(..., IVfxView? vfx = null)` in `Atlantis.Engine`, author 5 desktop+mobile compliant `.vfx.json` assets (including StaticMesh shards and Ribbon trail) in `examples/csharp/RuinsAdventure/`, wire them cleanly into `RuinsAdventureModule` & `Launcher`, and verify headless replay parity, live Vulkan `VVL=0` rendering, and relocated deleted-source `atlantis_project publish` execution.

## Milestones / Task Breakdown

1. **M1 — Pure-Runtime `VfxPackageLoader` & `ReplayRunner` VFX Hook (`Atlantis.Engine`):**
   - Create `src/csharp/Atlantis.Engine/VfxPackageLoader.cs` implementing Spec 0312 R1 (`VfxPackageEffectMetadata`, `VfxPackageCatalog`, `LoadedVfxPackage`, `VfxPackageLoader.LoadManifest` / `ReadEffectAvfxBytes` / `LoadAndRegister` / `TryLoadAndRegister` / `TryFindPackageDirectory`, path-escape & SHA-256 verification, transactional rollback, and idempotent `Dispose`).
   - Update `src/csharp/Atlantis.Engine/InputReplay.cs` to add optional trailing `IVfxView? vfx = null` on both `ReplayRunner.RunHeadless` overloads and wire `HeadlessContext.Vfx`.
2. **M2 — `RuinsAdventure` Authoring VFX Assets & Runtime Gameplay Wiring (`examples/csharp/RuinsAdventure/`):**
   - Author 5 mobile- and desktop-compliant `.vfx.json` assets under `examples/csharp/RuinsAdventure/assets/vfx/`:
     - `crystal_pickup.vfx.json` (`fx.ruins.crystal_pickup`, referencing catalog StaticMesh `21600000-0000-4000-8000-000000000003`)
     - `checkpoint_activate.vfx.json` (`fx.ruins.checkpoint_activate`)
     - `player_trail.vfx.json` (`fx.ruins.player_trail`)
     - `hazard_respawn.vfx.json` (`fx.ruins.hazard_respawn`)
     - `victory_fireworks.vfx.json` (`fx.ruins.victory_fireworks`)
   - Update `RuinsAdventureLevel.cs`, `RuinsAdventureModule.cs`, and `Launcher/Program.cs` to resolve and load `vfx_package`, fire gameplay VFX triggers, attach looping Ribbon trail to `PlayerEntity`, clean up on transitions/shutdown, and expose read-only telemetry without perturbing physics or replays.
3. **M3 — Unit, Headless Replay, Live Vulkan & Relocated Publish Verification:**
   - Add `VfxPackageLoader` + `RuinsAdventure` 5-asset desktop/mobile packaging & deleted-source isolated verification tests in `tests/csharp/Atlantis.Vfx.Tests/Program.cs`.
   - Extend `TestRuinsAdventureHeadless` and `TestRuinsAdventureLive` in `tests/csharp/Atlantis.Engine.Tests/Program.cs` to assert headless VFX triggers/attachments/bit-identical physics AND live Vulkan `VVL=0` non-zero native `VfxStats`.
   - Build staged Windows SDK (`atlantis_windows_sdk_dist`), run `atlantis_project check` / `build` / `publish --target windows` on a temp copy of `RuinsAdventure`, relocate the published bundle, delete the source copy, verify `package_manifest.json` `"vfxPackage"` & zero authoring leaks, and run standalone `RuinsAdventure.exe --replay full_clear.atlantis-replay.jsonl` on real Vulkan (`VVL=0`).

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Engine/VfxPackageLoader.cs` (new)
- `src/csharp/Atlantis.Engine/InputReplay.cs`
- `examples/csharp/RuinsAdventure/assets/vfx/crystal_pickup.vfx.json` (new)
- `examples/csharp/RuinsAdventure/assets/vfx/checkpoint_activate.vfx.json` (new)
- `examples/csharp/RuinsAdventure/assets/vfx/player_trail.vfx.json` (new)
- `examples/csharp/RuinsAdventure/assets/vfx/hazard_respawn.vfx.json` (new)
- `examples/csharp/RuinsAdventure/assets/vfx/victory_fireworks.vfx.json` (new)
- `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureLevel.cs`
- `examples/csharp/RuinsAdventure/src/GameLogic/RuinsAdventureModule.cs`
- `examples/csharp/RuinsAdventure/src/Launcher/Program.cs`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`
- `docs/specs/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md`
- `docs/plans/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md`
- `docs/adr/0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

1. Joint Human Review sign-off on Spec 0312 + Plan 0312 + ADR 0346 precedes all code edits (originally approved as 0311/0345; renumbered on rebase over PR #725).
2. M1 lands first so `VfxPackageLoader` and `ReplayRunner` VFX injection are available to M2 and M3.
3. M2 lands second, authoring and wiring `RuinsAdventure`'s 5 VFX assets.
4. M3 executes all unit, headless replay, live Vulkan (`VVL=0`), and relocated standalone publish verifications before opening the PR.

## Verification Checklist

- [x] Unit tests (C# VFX): `Atlantis.Vfx.Tests` all 5 suites pass 100% (259/259: `vfx-codec-sim` 90, `vfx-session-guards` 30, `vfx-review` 75, `vfx-selective-undo` 11, `vfx-loopback-cli` 53) including `VfxPackageLoader` (load/SHA/path-escape/rollback/Dispose) and `RuinsAdventure` 5-asset desktop+mobile packaging + deleted-source isolated `release-check`.
- [x] Headless integration tests: `Atlantis.Engine.Tests vfx-headless` and `ruins-adventure-headless` pass 100% (exact VFX triggers `>= 13` bursts, player trail attachment, bit-identical `PlayerPosition`, clean `OnShutdown` disposal, zero-P/Invoke IL audit).
- [x] Live Vulkan & Validation Layers: `Atlantis.Engine.Tests live-vfx-package` passes 100% with `EnableValidationLayers = true`, `VVL=0` (stdout/stderr scraped for `VUID-`/`Validation Error`), exercising all 5 mobile-tier `RuinsAdventure` `.avfx` effects (StaticMesh shards `21600000-0000-4000-8000-000000000003`, entity-attached Ribbon trail, `OnDeath` sub-emitters) from an isolated zero-source package, non-zero native `VfxStats`, and real `RuinsAdventureModule` live Vulkan platform-jump replay with bit-identical `PlayerPosition` headless parity. *(Note: `ruins-adventure-live` exhibits a pre-existing base failure `expected all 10 crystals inactive at Victory on live Vulkan` with `VVL=0`, reproduced identically `EXIT=1` on untouched base `b6d10811` without `--vfx-cli`, outside Spec 0312 scope.)*
- [x] End-to-end relocated standalone publish: `atlantis_project build` (cold `vfxCached=false` / warm `vfxCached=true` in 6.23 ms) + `check --json` (`ok=true, vfxHealthy=true, vfxDiagnostics=[]`) + `publish --target windows` on `RuinsAdventure`, source & original publish deleted, relocated standalone `RuinsAdventure.exe` (`--scene-guid 21600000-0000-4000-8000-000000000002 --max-frames 60` and `--replay full_clear.atlantis-replay.jsonl`) both exit 0 on real Vulkan (`VVL=0`) with `"vfxPackage": "cooked/vfx_package/vfx_package.manifest.json"` in `package_manifest.json` and 0 authoring/source leaks.
- [x] Regression & hygiene: `Atlantis.Editor.Tests --repo` passes 100% (1932/1932), out-of-tree C# builds pass with `-warnaserror -nr:false`, `STRAY_BIN_OBJ=0`, `git diff --check` clean, `Atlantis.Engine.csproj` & `allowed_packages.txt` untouched.

## Rollback Plan

Revert the PR commit(s). Zero C++ engine/renderer/shader/C ABI/`.avfx` v5 changes mean rollback cleanly restores pre-0312 state without touching any binary format or scene data.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Image regression goldens are N/A (no renderer/shader changes); live Vulkan `VVL=0` validation is executed on `RuinsAdventure`.
