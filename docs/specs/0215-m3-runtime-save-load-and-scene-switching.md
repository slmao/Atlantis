# Spec 0215: Runtime Save/Load, Scene Switching & Clean Restart (M3-3)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0215](../plans/0215-m3-runtime-save-load-and-scene-switching.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0131](../adr/0131-authoring-apply-and-runtime-scene-reload.md), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M3-3** (runtime save/load, catalog scene switching, and clean restart for `Ruins Adventure` and general Phase 01 games) across `Atlantis::RuntimeHost`, `atlantis_runtime_capi` v1.4, `Atlantis.Engine`, the C# launcher template, and `atlantis_project` — with **zero new external/NuGet dependencies**, **zero edits to authored scene sources**, and **zero renderer/shader changes**:
1. **Catalog Scene Switching & Clean Restart (`R1`):** Factor `RuntimeApplication::performPendingSceneReload()` into a shared transactional `performSceneSwap()` core and add `hasCatalogScene(AssetGuid)` and `switchToCatalogScene(AssetGuid)` so Runtime can atomically switch to any scene in the active catalog — or reload the current scene from its pristine cooked artifact — reusing unchanged GPU resources, updating `sceneGuid_`, incrementing `sceneGeneration_`, resetting `AnimationHost`/`HudHost`, and leaving the active World intact on any failure.
2. **Versioned Atomic Save/Load Store (`R2`):** Add pure-managed, AOT/trim-safe `SaveData` (`atlantis.save/1`, canonical UTF-8 JSON with SHA-256 checksum) and `ISaveStore` (`FileSaveStore` with strict slot-name validation, atomic `.tmp` + `Flush(true)` + `.bak` backup rollback, and `MemorySaveStore` for deterministic headless replays) in `Atlantis.Engine`, storing saves strictly in a dedicated user/CLI save directory and never mutating `assets/` or `cooked/`.
3. **Additive `atlantis_runtime_capi` v1.4 (`R3`):** Bump `ATLANTIS_CAPI_VERSION_MINOR` to `4u` exposing `AtlantisSceneState` and three functions (`atlantis_rt_get_scene_state`, `atlantis_rt_has_scene`, `atlantis_rt_load_scene`).
4. **Managed `ISceneManager`, `ISaveStore`, `OnSceneLoaded` & `--save-dir` (`R4`):** Expose `IGameContext.Scenes`, `IGameContext.Saves`, and optional `IGameModule.OnSceneLoaded(context, transition)` executed at safe frame boundaries (clearing `Components` and `Hud` while preserving monotonic `TickCount` for continuous input replays), plus `--save-dir` support in `blank_csharp` Launcher and `atlantis_project run|test`.

## Problem & Goals

- Games on `Atlantis.Engine` currently boot into one fixed `entrySceneGuid` for the lifetime of the process and have no built-in way to transition between scenes (e.g., title → level → victory), perform a clean restart back to pristine authored scene state, or persist/reload gameplay progress safely across sessions.
- Ad hoc file writes from game code risk torn saves on crash, unvalidated corruption, path traversal, or accidental edits to authored assets, and cannot run deterministically in headless `ReplayRunner` tests.

**Goals:** Enable multi-scene transitions, zero-leak clean restarts, and tamper/corruption-safe save/reload across sessions cleanly from pure C# gameplay code, verified identically in headless replays, live Vulkan sessions, and standalone published packages.

## Non-Goals

- No asynchronous/background streaming scene loads or additive multi-scene worlds (Phase 01 loads one active catalog scene at a time via the existing `waitIdle()` transactional swap).
- No automatic reflection-based ECS/C# object-graph serialization (violates Native AOT `IsTrimmable=True` and encourages brittle save coupling; games explicitly persist structured progress via `SaveData`).
- No cloud save sync, encryption, or Editor UI save browser; no edits to `RHI`, `VulkanBackend`, `RenderGraph`, `Renderer`, `AssetSystem`, `World`, `Connection`, `Remote`, `Authoring`, `Editor`, `asset_cooker`, `gltf_importer`, or `shaders/`.

## Requirements

- **R1 — Transactional Catalog Scene Switch & Clean Restart (`src/runtime/`):**
  - Extract shared `performSceneSwap()` in `RuntimeApplication` used by both Spec 0065 authoring reloads and new `switchToCatalogScene(const AssetGuid& targetSceneGuid)`.
  - `hasCatalogScene(AssetGuid)` verifies the GUID resolves to a `CatalogAssetType::Scene` record in `assetCatalogPath_`.
  - `switchToCatalogScene(targetSceneGuid)` decodes the target scene from `assetCatalogPath_`, reuses already-loaded GPU meshes/materials/textures, loads newly referenced assets, bakes a fresh `BakedScene`, waits for GPU idle, swaps `scene_`/`worldAccess_`, rebinds `InProcessEndpoint` (keeping existing connections valid), resets/reloads `AnimationHost`, clears pending `HudHost` commands (leaving `AudioHost` clips intact for continuous audio), updates `sceneGuid_`, increments `sceneGeneration_`, and releases unreferenced GPU resources. On any error (`NotFound`, `Busy`, `PreparationFailed`, `DeviceFailed`), leaves the active scene untouched.
- **R2 — Versioned Atomic Save/Load (`src/csharp/Atlantis.Engine/SaveTypes.cs`):**
  - Define schema `"atlantis.save/1"` (`formatVersion = 1`, caller-owned `gameVersion`, `sceneGuid`, `checkpointId`, `playTimeSeconds`, sorted deduplicated `collectedEntities` (`EntityGuid`), and typed key-value maps `flags`, `ints`, `floats`, `vectors`, `strings`), serialized via zero-reflection `Utf8JsonWriter`/`JsonDocument` with deterministic sorted keys and an embedded `sha256` integrity digest over the canonical payload.
  - Provide `ISaveStore` (`Save`, `Load(slot, allowBackupFallback)`, `Exists`, `Delete`, `ListSlots`), `FileSaveStore` (validates slot name `[A-Za-z0-9_-]{1,64}` rejecting traversal/reserved names, writes `<slot>.json.tmp.<pid>` with `Flush(true)`, keeps `<slot>.json.bak`, atomically replaces `<slot>.json`, reports typed `SaveStatus`: `Ok`, `RestoredFromBackup`, `NotFound`, `Corrupted`, `UnsupportedVersion`, `IoError`), and `MemorySaveStore` (identical JSON + SHA-256 + backup semantics in memory).
- **R3 — Additive `atlantis_runtime_capi` v1.4 (`src/runtime/capi/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `4u` with `struct_size`-guarded `AtlantisSceneState { uint32_t struct_size; AtlantisGuid scene_guid; uint64_t generation; }` and three exports: `atlantis_rt_get_scene_state`, `atlantis_rt_has_scene`, `atlantis_rt_load_scene`.
- **R4 — Managed Scene Lifecycle, Save Integration & CLI `--save-dir` (`src/csharp/Atlantis.Engine/`, `templates/blank_csharp/`, `src/tools/project_cli/`):**
  - Expose `IGameContext.Scenes` (`ISceneManager`: `CurrentSceneGuid`, `SceneGeneration`, `HasPendingTransition`, `HasScene`, `LoadScene`, `ReloadCurrentScene`) and `IGameContext.Saves` (`ISaveStore`), plus optional default `IGameModule.OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)`.
  - Execute queued scene transitions at safe frame boundaries in both `GameHost.Run` and `ReplayRunner.RunHeadless` (after `OnStart`, `OnFixedTick`, or `OnUpdate`, before rendering): swap scene, `Components.Clear()`, `Hud.Clear()`, reset `FixedStepLoop` accumulator (keeping `TickCount` monotonic for replays), invoke `OnSceneLoaded`, and apply world commands before the first rendered frame.
  - Add `GameHostOptions.SaveDirectory` (default `%LOCALAPPDATA%/Atlantis/Saves/<SanitizedAppName>/`) and forward optional `--save-dir <dir>` in `templates/blank_csharp/src/Launcher/Program.cs` and `atlantis_project run|test`.

## Design

```mermaid
flowchart TD
    GL["C# GameLogic (Scenes + Saves + OnSceneLoaded)"] -->|"atlantis.save/1 (SHA-256, .tmp + .bak)"| SAVE["ISaveStore (FileSaveStore / MemorySaveStore)"]
    GL -->|"Queue LoadScene / ReloadCurrentScene"| GH["GameHost / ReplayRunner (Safe Frame Boundary)"]
    GH -->|"1. C ABI v1.4 atlantis_rt_load_scene"| CAPI["atlantis_runtime_capi v1.4"]
    CAPI --> RT["RuntimeApplication::switchToCatalogScene -> performSceneSwap"]
    GH -->|"2. Clear Components & Hud -> OnSceneLoaded -> ApplyWorldCommands"| GL
```

## Architectural Impact

**Yes** — recorded in [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md) (reusing ADR-0131's transactional `performSceneSwap()` core for catalog scene switching and clean restarts, pure-managed AOT-safe `atlantis.save/1` with SHA-256 + `.bak` atomic persistence, safe frame-boundary transitions preserving monotonic replay ticks, and additive `atlantis_runtime_capi` v1.4).

## Alternatives Considered

- **Restart the entire OS process to switch scenes or restart:** Rejected — destroys the Vulkan device/swapchain, causes visible window flicker, breaks continuous audio/replay recording, and adds multi-second startup latency.
- **Implement JSON save/load in C++ behind `atlantis_runtime_capi`:** Rejected — adds unnecessary C ABI marshalling for dynamic key-value maps and forces native dependencies onto headless pure-managed `ReplayRunner` tests.
- **Reflection-based `JsonSerializer` over arbitrary C# game classes:** Rejected — breaks `IsTrimmable=True` / Native AOT compatibility and couples save files to internal CLR field names instead of an explicit versioned schema.

## Verification Plan

1. **Runtime Unit Tests (`atlantis_runtime_tests`):** Catalog scene lookup, unknown/non-scene refusal leaving active state intact, and error classification tests.
2. **C ABI v1.4 & Managed C# Tests (`runtime_capi`, `ctest -L csharp`):** C11 v1.4 header conformance, `csharp: rules`, headless `save-scene-headless` (`atlantis.save/1` round-trip, SHA-256 corruption detection, `.bak` backup recovery, slot traversal refusal, multi-scene switch, clean restart, and cross-session save/reload replay), and live Vulkan `live-save-scene` (multi-scene switch, clean restart restoring authored entity transforms, cross-session save/reload with two `GameHost.Run` runs, `VVL_HITS=0`).
3. **Relocated SDK E2E:** Multi-scene project with `--save-dir` via `atlantis_project test --json` and zero-SDK `publish` verifying save persistence and clean restart (`VVL_HITS=0`).
4. **Performance Gate:** Check `atlantis_runtime --gate --applies`; run Release Bistro benchmark/gate check confirming zero static-scene regression.
