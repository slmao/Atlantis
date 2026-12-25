# Spec 0312: Zero-Authoring Runtime `VfxPackageLoader` & Official `RuinsAdventure` End-to-End VFX Integration

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Related Plan(s):** [Plan 0312](../plans/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md)
- **Approval:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related ADR(s):** [ADR 0346](../adr/0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md) (Accepted; extends ADR 0327, ADR 0331, ADR 0344)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Complete the runtime half of the VFX project pipeline introduced in [Spec 0310](0310-vfx-project-packaging-release-check-and-publish-integration.md) by adding a pure-runtime, zero-authoring `VfxPackageLoader` / `LoadedVfxPackage` API to `Atlantis.Engine` (mirroring `AnimationGraphLoader` from [ADR 0314](../adr/0314-compiled-animation-controller-package-and-shared-coauthoring-session.md)), wiring optional `IVfxView` injection into `ReplayRunner.RunHeadless`, and integrating 5 mobile-compliant authored `.vfx.json` assets (including entity-attached Ribbon trail, sub-emitter victory fireworks, and custom StaticMesh crystal shards referencing `RuinsAdventure`'s catalog mesh) into the official `examples/csharp/RuinsAdventure/` sample — proving full `atlantis_project check` / `build` / `publish` → deleted-source standalone launch + real Vulkan rendering (`VVL=0`) and bit-identical headless replay parity.

## Motivation / Problem Statement

After [Spec 0310](0310-vfx-project-packaging-release-check-and-publish-integration.md), `atlantis_project` validates, packages, and publishes self-contained `cooked/vfx_package/` bundles (`vfx_package.manifest.json`, `vfx_dependencies.json`, `<safeId>.avfx`), **but gameplay code in `Atlantis.Engine` has no first-class runtime loader for `atlantis.vfx_package/1` and no official C# sample exercises the full authoring → package → publish → runtime Vulkan VFX loop**:

1. Gameplay modules currently have to manually read raw `.avfx` files and call `IVfxView.RegisterProgramAvfx(...)` without manifest parsing, path-traversal protection, SHA-256 verification, transactional rollback, or deterministic program handle cleanup.
2. `ReplayRunner.RunHeadless` does not expose an optional `IVfxView` parameter (`HeadlessContext.Vfx` always falls back to `EmptyVfxView.Instance`), preventing headless replay tests from asserting VFX triggers and entity attachments alongside gameplay physics.
3. No official C# game sample in `examples/csharp/` ships `assets/vfx/*.vfx.json` exercising `atlantis_project check`/`build`/`publish` (Windows desktop & Android mobile gates), StaticMesh dependency isolation (`vfx_dependencies.json`), deleted-source standalone execution, and real Vulkan `VfxHost` rendering (`VVL=0`).

## Goals

- Provide pure-runtime, zero-authoring `VfxPackageLoader`, `VfxPackageCatalog`, `VfxPackageEffectMetadata`, and `LoadedVfxPackage` in `Atlantis.Engine` (zero reference to `Atlantis.Vfx.Authoring` or `Atlantis.Vfx.Cli`, zero `unsafe`/P/Invoke, zero NuGet).
- Verify manifest schema (`atlantis.vfx_package/1`), `avfxVersion == 5`, path-escape safety, `.avfx` binary header (`AVFX` v5 + 60 Hz), and SHA-256 bit-match on load, with transactional rollback if any effect fails registration and idempotent `Dispose()` releasing all native `VfxProgramHandle`s.
- Add an additive optional trailing `IVfxView? vfx = null` parameter to `ReplayRunner.RunHeadless` so deterministic headless replays can inspect VFX playback and attachments without altering zero-allocation defaults (`EmptyVfxView.Instance`).
- Integrate 5 desktop- and mobile-compliant `.vfx.json` assets into `examples/csharp/RuinsAdventure/assets/vfx/` (crystal pickup with custom StaticMesh shards referencing `meshes/block.mesh.txt`, checkpoint arcane vortex, entity-attached player Ribbon trail, hazard respawn burst, and victory sub-emitter fireworks), driving them from `RuinsAdventureModule` without perturbing gameplay physics or existing replay determinism.
- Prove end-to-end `atlantis_project check` / `build` / `publish --target windows` (and mobile-tier `release-check --tier mobile`), deleted-source relocated standalone execution, and live Vulkan GPU replay with `VVL=0` and non-zero native `VfxStats`.

## Non-Goals

- Zero changes to C++ Vulkan renderer, shaders, RHI, RenderGraph, C ABI (`v1.21`), or `.avfx` v5 binary format.
- Zero changes to `Atlantis.Engine.csproj` project references (`Atlantis.Engine` never references `Atlantis.Vfx.Authoring`) or NuGet packages (`allowed_packages.txt` untouched).
- Zero changes to `examples/csharp/RuinsAdventure/assets/asset_catalog.txt`, scene geometry, or existing replay `.jsonl` files (all existing `RuinsAdventure` replays remain bit-identical).
- Live hot-reload inside published standalone games remains out of scope (authoring-only per Spec 0296 / ADR 0332).

## Requirements

### Functional

1. **R1 — Pure-Runtime `VfxPackageLoader` & `LoadedVfxPackage` (`Atlantis.Engine`):**
   - `VfxPackageLoader.LoadManifest(string packageDirectory)` parses `vfx_package.manifest.json`, validates `schema == "atlantis.vfx_package/1"` and `avfxVersion == 5`, rejects empty `effects`, duplicate `documentId`s, and path-escaping `relativeAvfxPath` values (`InvalidDataException`).
   - `VfxPackageLoader.ReadEffectAvfxBytes(string packageDirectory, VfxPackageEffectMetadata effect, bool verifySha256 = true)` reads the `.avfx` binary, validates exact byte length, `AVFX` v5 + 60 Hz header (`emitterCount` in `1..32`), and SHA-256 match against `effect.AvfxSha256` when `verifySha256` is true (`InvalidDataException` on mismatch/tamper).
   - `VfxPackageLoader.LoadAndRegister(IVfxView vfx, string packageDirectory, bool verifySha256 = true)` registers every effect in the manifest via `vfx.RegisterProgramAvfx(bytes)` and returns a `LoadedVfxPackage`. If any effect fails to read, verify, or register (`!handle.IsValid`), all previously registered handles in that call are released via `vfx.ReleaseProgram` before throwing.
   - `VfxPackageLoader.TryLoadAndRegister(IVfxView vfx, string packageDirectory, out LoadedVfxPackage? package, bool verifySha256 = true)` returns `false` cleanly when `vfx` is `EmptyVfxView` or `vfx_package.manifest.json` does not exist; when a manifest exists on a real `IVfxView`, delegates to `LoadAndRegister` so corrupt/tampered packages still fail loudly.
   - `VfxPackageLoader.TryFindPackageDirectory(params string?[] candidateRoots)` searches explicit directories plus `<root>/cooked/vfx_package` and `<root>/.atlantis/cooked/vfx_package` for `vfx_package.manifest.json`.
   - `LoadedVfxPackage` exposes `Catalog`, `PackageDirectory`, `DependencyDigest`, `EffectCount`, `RegisteredEffectIds`, `TryGetProgram`, `GetProgram`, `PlayOneShot`, `PlayLooping`, `PlayAttachedLooping`, and idempotent `Dispose()` releasing all registered `VfxProgramHandle`s.

2. **R2 — Optional `IVfxView` Injection in `ReplayRunner.RunHeadless` (`Atlantis.Engine`):**
   - Add optional trailing parameter `IVfxView? vfx = null` to both `ReplayRunner.RunHeadless` overloads and wire `HeadlessContext.Vfx` to `vfx ?? EmptyVfxView.Instance`.
   - Zero behavioral or allocation change for all existing callers omitting `vfx`.

3. **R3 — Official `RuinsAdventure` VFX Assets & Gameplay Integration (`examples/csharp/RuinsAdventure/`):**
   - Author 5 valid `atlantis.vfx/1` assets under `examples/csharp/RuinsAdventure/assets/vfx/`, all passing **both desktop and mobile** budgets (`mobileBudgetPass == true`, `gpuComputeEmitterCount == 0`, 60 Hz deterministic):
     - `crystal_pickup.vfx.json` (`fx.ruins.crystal_pickup`): golden spark burst + 3D `Mesh` shard emitter referencing `RuinsAdventure` catalog StaticMesh GUID `21600000-0000-4000-8000-000000000003` (`meshes/block.mesh.txt`).
     - `checkpoint_activate.vfx.json` (`fx.ruins.checkpoint_activate`): cyan/emerald swirling vortex beacon burst.
     - `player_trail.vfx.json` (`fx.ruins.player_trail`): entity-attached looping cyan Ribbon trail.
     - `hazard_respawn.vfx.json` (`fx.ruins.hazard_respawn`): amber-orange respawn flash and puff.
     - `victory_fireworks.vfx.json` (`fx.ruins.victory_fireworks`): multi-stage `OnDeath` sub-emitter celebration burst.
   - Add canonical VFX ID constants on `RuinsAdventureLevel`.
   - Integrate `VfxPackageLoader` into `RuinsAdventureModule` (with optional trailing constructor parameter `string? vfxPackageDirectory = null` and read-only telemetry `VfxPackageLoaded`, `VfxLoadedEffectCount`, `VfxBurstTriggerCount`, `VfxPlayerTrailActive`):
     - Loads and registers `cooked/vfx_package` (or `.atlantis/cooked/vfx_package` / explicit override) in `OnStart`, keeping `GameLogic` 100% free of `Atlantis.Vfx.Authoring`, P/Invoke, and unsafe pointers.
     - Starts entity-attached looping `fx.ruins.player_trail` on `PlayerEntity` during gameplay; fires `fx.ruins.crystal_pickup`, `fx.ruins.checkpoint_activate`, `fx.ruins.hazard_respawn`, and `fx.ruins.victory_fireworks` on their respective gameplay triggers.
     - Stops trail and clears live instances on Title/Victory/Scene reload, and disposes `LoadedVfxPackage` in `OnShutdown`.
     - Zero perturbation to physics, triggers, saves, or existing `RuinsAdventure` replay outcomes.
   - Update `RuinsAdventure/src/Launcher/Program.cs` with optional `--vfx-package <dir>` and automatic resolution of packaged `cooked/vfx_package` and dev `.atlantis/cooked/vfx_package`.

4. **R4 — End-to-End Verification (Unit, Headless Replay, Live Vulkan `VVL=0`, Deleted-Source Publish):**
   - Unit tests for `VfxPackageLoader` (valid load, path traversal rejection, tampered `.avfx` SHA-256 rejection, transactional rollback, `EmptyVfxView` skip, `Dispose` release).
   - `RuinsAdventure` 5-asset desktop & mobile packaging + deleted-source isolated `release-check` (confirming StaticMesh `21600000-0000-4000-8000-000000000003` -> `meshes/block.amesh` dependency isolation).
   - `RuinsAdventure` headless replay verification (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`) with `HeadlessVfxView` proving exact VFX triggers, player trail attachment, clean shutdown, and bit-identical `PlayerPosition`.
   - Live Vulkan `RuinsAdventure` replay (`EnableValidationLayers = true`, `VVL=0`) confirming native `VfxStats` advances (`TotalTicksStepped > 0`, `CumulativeParticleTicks > 0`) and matches headless replay bit-for-bit.
   - End-to-end `atlantis_project check` / `build` / `publish --target windows` on a temporary copy of `RuinsAdventure`, relocating the published bundle, deleting the source project copy, verifying `package_manifest.json` `"vfxPackage"` and zero leaked `.vfx.json` / `Atlantis.Vfx.Authoring*` / `Atlantis.Vfx.Cli*`, and running the standalone published `RuinsAdventure.exe --replay full_clear.atlantis-replay.jsonl` cleanly on real Vulkan (`VVL=0`).

### Non-functional

- **Steady-State Allocations:** `LoadedVfxPackage.PlayOneShot` / `PlayLooping` / `PlayAttachedLooping` perform O(1) dictionary lookup and delegate directly to `IVfxView` with 0 heap allocations per call.
- **Boundary Isolation:** `Atlantis.Engine` and `RuinsAdventure.GameLogic` never reference `Atlantis.Vfx.Authoring` or `Atlantis.Vfx.Cli`; zero-P/Invoke & zero-pointer IL audit on `RuinsAdventure.GameLogic` remains clean.

## Architectural Impact

**Yes** — adds the public zero-authoring `VfxPackageLoader` / `VfxPackageCatalog` / `LoadedVfxPackage` runtime API to `Atlantis.Engine`, adds optional trailing `IVfxView? vfx = null` on `ReplayRunner.RunHeadless`, and integrates `assets/vfx/*.vfx.json` + runtime VFX package playback into the official `RuinsAdventure` sample. Recorded in [ADR 0346](../adr/0346-vfx-zero-authoring-runtime-package-loader-and-sample-integration.md). Zero changes to C++ renderer/shaders/RHI/RenderGraph, C ABI, `.avfx` v5 format, `Atlantis.Engine` assembly references, or NuGet packages.

## Alternatives Considered

- **Putting `VfxPackageLoader` inside `Atlantis.Vfx.Authoring`:** Rejected because gameplay assemblies and published standalone games must never depend on or ship `Atlantis.Vfx.Authoring.dll` (ADR 0327, ADR 0344). Placing the pure-runtime loader in `Atlantis.Engine` mirrors `AnimationGraphLoader` (ADR 0314).
- **Creating a separate throwaway VFX-only example project instead of wiring `RuinsAdventure`:** Rejected because `RuinsAdventure` is already Atlantis's canonical cross-subsystem vertical slice (scenes, components, UI, animation, audio, saves, deterministic replays, live Vulkan `VVL=0` verification); wiring VFX into `RuinsAdventure` proves VFX coexists cleanly with every other engine subsystem in one published game.

## Testing & Verification Plan

1. **C# Unit & Package Tests (`tests/csharp/Atlantis.Vfx.Tests/Program.cs`):**
   - `VfxPackageLoader` manifest/SHA/path-escape/rollback/`Dispose` tests.
   - Packaging & isolated `release-check` (both `--tier desktop` and `--tier mobile`) of `examples/csharp/RuinsAdventure/assets/vfx/` with `RuinsAdventure`'s StaticMesh catalog entry (`21600000-0000-4000-8000-000000000003`) after deleting source project.
2. **Engine Headless & Live Vulkan Tests (`tests/csharp/Atlantis.Engine.Tests/Program.cs`):**
   - `ruins-adventure-headless` (all existing checks + new VFX replay triggers, trail attachment, bit-identical `PlayerPosition`, zero-P/Invoke IL audit).
   - `ruins-adventure-live` (real Vulkan with `EnableValidationLayers = true`, `VVL=0`, verified non-zero native `VfxStats` and headless parity).
3. **End-to-End `atlantis_project` Publish & Relocated Standalone Launch:**
   - Build staged SDK (`atlantis_windows_sdk_dist`), run `atlantis_project check` / `build` / `publish --target windows` on `RuinsAdventure`, relocate published bundle, delete source copy, verify `package_manifest.json` `"vfxPackage"` & zero authoring leaks, and execute standalone `RuinsAdventure.exe --replay full_clear.atlantis-replay.jsonl` on real Vulkan (`VVL=0`).
4. **Hygiene Checks:** Out-of-tree Release C# builds (`-warnaserror -nr:false`), `Atlantis.Editor.Tests --repo`, `STRAY_BIN_OBJ=0`, `git diff --check`, `allowed_packages.txt` untouched.

## Risks & Open Questions

- Adding VFX triggers to `RuinsAdventureModule` must never alter physics stepping, transform writes, trigger states, or UI/HUD state; verified directly by asserting bit-identical `PlayerPosition` against VFX-disabled baseline replays.

## Out of Scope / Future Work

- Loading custom particle sprite textures (`.atex`) by catalog Texture GUID inside `.avfx` (future VFX V2 texture pipeline spec).
- Interactive Studio curve/DAG authoring UI expansion (separate Editor UX spec).
