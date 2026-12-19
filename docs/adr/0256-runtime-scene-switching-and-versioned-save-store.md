# ADR 0256: Transactional Catalog Scene Switching and Versioned Managed Save Store

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md) delivers runtime save/load, multi-scene transitions, and clean restarts for M3 (`Ruins Adventure`). `RuntimeApplication` already implements transactional GPU/ECS scene reloads (ADR-0131), while `Atlantis.Engine` targets Native AOT (`IsTrimmable=True`) and deterministic zero-GPU replays (`ReplayRunner`) with zero NuGet dependencies.

## Decision

1. **Reuse Transactional `performSceneSwap()` for Catalog Scene Switching & Clean Restarts:** Factor `RuntimeApplication::performPendingSceneReload()` into one shared swap routine called by both Spec 0065 authoring reloads and `switchToCatalogScene(AssetGuid)`. Switching to another catalog scene or reloading the active scene re-decodes the cooked artifact, reuses loaded GPU meshes/materials/textures, swaps `scene_`/`worldAccess_` while rebinding `InProcessEndpoint`, resets `AnimationHost` and `HudHost`, leaves `AudioHost` clips intact, updates `sceneGuid_` and `sceneGeneration_`, and leaves the active scene intact on any failure.
2. **Safe Frame-Boundary Transitions with Monotonic Replay Ticks:** Managed gameplay queues `LoadScene` / `ReloadCurrentScene` via `IGameContext.Scenes`; `GameHost` and `ReplayRunner` execute the swap only at safe post-phase boundaries (clearing `Components` and `Hud`, resetting `FixedStepLoop` accumulator while keeping `TickCount` monotonic, invoking `IGameModule.OnSceneLoaded`, and applying initial world commands before rendering).
3. **Pure-Managed AOT-Safe `atlantis.save/1` Store (`FileSaveStore` + `MemorySaveStore`):** Keep save serialization purely in `Atlantis.Engine` using reflection-free `Utf8JsonWriter`/`JsonDocument`, canonical sorted keys, a BCL `SHA256` integrity digest, strict slot-name validation (`[A-Za-z0-9_-]{1,64}`), and atomic `.tmp` + `Flush(true)` + `.bak` replacement in a dedicated save directory (never writing to `assets/` or `cooked/`). Expose only the minimal 3-function catalog scene seam in additive `atlantis_runtime_capi` v1.4.

## Consequences

- **Positive:** Zero duplicated GPU/ECS swap logic; zero new native or NuGet dependencies; identical save/scene behavior across live Vulkan and headless CI replays; continuous `InputReplay` survives scene switches and clean restarts; authored scene assets stay read-only.
- **Trade-offs:** Scene transitions stall for one `waitIdle()` swap (no background streaming yet); games explicitly marshal state into `SaveData` rather than relying on automatic reflection serialization.

## Alternatives Considered

- **Restart the OS process on scene switch or game restart:** Rejected — destroys the Vulkan device/swapchain, flickers the window, and breaks continuous replays and audio.
- **Native C++ save serializer across `atlantis_runtime_capi`:** Rejected — widens C ABI for dynamic key-value bags and prevents zero-native headless `ReplayRunner` save tests.
- **Reflection-based `JsonSerializer` over arbitrary C# game classes:** Rejected — breaks `IsTrimmable=True` / Native AOT and couples save persistence to internal CLR types.
