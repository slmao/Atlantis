# Spec 0218: Gameplay Component Scene Serialization & Deterministic Runtime Binding (M4-1)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0218](../plans/0218-m4-gameplay-component-scene-serialization.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md), [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md), [ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md), [ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md), [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M4-1** (component scene persistence & deterministic runtime binding) so level authors and automation can edit `[AtlantisComponent]` initial values in per-scene sidecar JSON without editing or recompiling `GameLogic.dll`, with **zero native engine or C ABI changes** and **zero new external/NuGet dependencies**:
1. **Per-Scene Sidecar Data Contract (`R1`):** Strict UTF-8 `atlantis.scene_components/1` files at `gameplay/scenes/<scene-guid>.components.json` with canonical deterministic formatting and strict v1 field/reference validation (`GSC001`–`GSC007`).
2. **Offline Validation & Build/Publish Manifest (`R2`, `R5`):** Single pure-managed parser/validator in `Atlantis.Engine` (invoked by `atlantis_project check/build/run/test/publish` via a tiny zero-NuGet managed CLI tool staged in the Windows SDK) validating against zero-load PE `Atlantis.GameplaySchema` + cooked/source scene entity indices, producing a versioned `atlantis.scene_components_manifest/1` with schema/content SHA-256 digests and atomic package staging.
3. **AOT-Safe Generated Binding & Prepare-Then-Commit Scene Switching (`R3`, `R4`):** Extend `Atlantis.Engine.Generators` to emit a deterministic static `SceneComponentBinderRegistry` (zero reflection, zero `Activator.CreateInstance`), and wire shared `Prepare → SceneSwap → O(1) Swap` in `GameHost` and `ReplayRunner` so failures preserve the prior scene, components, and generation.
4. **Minimal Vertical-Slice Verification in `RuinsAdventure` (`R6`):** Migrate Checkpoints A & B to `CheckpointConfig` (`Index`, `RespawnOffset`), proving editing B's `RespawnOffset.Y` by `+0.25` shifts respawn Y by `+0.25` across Headless, Live Vulkan, and standalone published packages without recompiling `GameLogic.dll`, while existing M3 replays stay unchanged.

## Problem & Goals

- M3 (`RuinsAdventure`) hardcodes checkpoint coordinates and component defaults in `RuinsAdventureLevel.cs` / `RuinsAdventureModule.cs`; tweaking level parameters requires editing and recompiling C# code.
- Without a shared, schema-validated persistence model and atomic runtime binding lifecycle, future Editor Inspector authoring (M4-2) and scene-driven collision/trigger configuration (M4-4) would risk fragmented file formats or partial-failure state corruption on scene switch.

**Goals:** Establish one shared pure-managed component serialization, validation, and prepare-then-commit binding contract reused identically by CLI offline checks, Headless `ReplayRunner`, Live `GameHost`, standalone published packages, and future Editor Inspector tooling.

## Non-Goals

- No Editor Inspector UI (deferred to the follow-up Inspector spec, which consumes this spec's library model and diagnostics).
- No Prefab inheritance/overrides, dynamic runtime entity spawning (`Spawn`/`Destroy`/`Active`), scene-baked physics colliders, hot reload, multithreaded scheduling, or automatic full-world `ComponentStore` save/load.
- No changes to `.scene.txt` grammar, `atlantis_runtime_capi` (stays v1.4), `RuntimeHost`, or any native rendering/core module (`src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/runtime/`, `shaders/`, `examples/csharp/RuinsPrototype/`, `.github/`, `tests/performance/baselines/`).

## Requirements

- **R1 — `atlantis.scene_components/1` Sidecar Format & Data Ownership:**
  - Authored at `<project>/gameplay/scenes/<scene-guid>.components.json` (lowercase canonical `D`-format GUID derived from catalog scene GUID; no second manual mapping table). Missing sidecar initializes an empty component set (100% compatible with M1–M3 projects); orphan files, unknown scene GUIDs, or filename/content GUID mismatches fail validation.
  - Strict UTF-8 JSON (no comments, trailing commas, duplicate keys, or unknown properties). Required top-level keys: `schema` (`"atlantis.scene_components/1"`), `scene`, `entities` (`[{ "entity": "<guid>", "components": [{ "type": "<FullTypeName>", "fields": { ... } }] }]`).
  - Reject nil/duplicate entities, entities absent from the target scene's resolved entity index, duplicate component types per entity, unknown types/fields, missing fields (v1 requires all persisted fields explicitly, including zeroes), out-of-range/non-integer numbers, non-finite floats, wrong vector arity, and cross-scene or unresolved `EntityGuid` references (same-scene forward references are allowed and validated after indexing all scene entities).
  - Supported v1 persisted field kinds: `Int8`–`UInt64`, `Float32`, `Float64`, `Vector2`, `Vector3`, `Vector4`, `Quaternion`, `EntityGuid`, `AssetGuid` (nested `Struct` stays runtime-only in v1 and emits `GSC004` if persisted). Shortest invariant round-trip floats; `-0.0` normalized to `0`.
  - Deterministic canonical writer: fixed key order, entities sorted by normalized GUID (`Ordinal`), components by full type name (`Ordinal`), fields by name (`Ordinal`), 2-space indent, LF, trailing newline.
  - Ownership rule: native scene owns entity identity/hierarchy/Transform; sidecar owns initial design parameters (reapplied on every scene entry/reload); `ISaveStore` owns explicit player progress (restored by gameplay in `OnSceneLoaded`).

- **R2 — Offline Validation, Zero-Load PE Schema & Structured Diagnostics (`GSC001`–`GSC007`):**
  - Shared pure-managed parser/validator/canonicalizer in `Atlantis.Engine` inspects `GameLogic.dll` via `GameplaySchemaReader` (PE metadata only; zero `Assembly.Load` and zero user static-constructor execution).
  - Stable error codes embedded into structured JSON diagnostics (preserving existing `atlantis.project_diagnostics/1` consumers):
    - `GSC001` invalid JSON / duplicate key / unsupported schema version (never overwrite file on read failure)
    - `GSC002` orphan/unknown scene mapping, missing entity, or cross-scene/unresolved `EntityGuid` reference
    - `GSC003` duplicate entity or duplicate component type on an entity
    - `GSC004` unknown component type, type ID collision, or unsupported persisted field kind
    - `GSC005` missing/extra field, numeric overflow/type mismatch, non-finite float, or wrong vector length (with JSON Pointer)
    - `GSC006` missing PE schema, schema/registry digest mismatch, or missing/stale staged component file
    - `GSC007` runtime preparation or scene-switch failure (source/target scene GUID + failure stage)
  - `atlantis_project check` validates all sidecars (and `--impact <entity-guid>` reports referencing component files/fields); non-zero exit on any error, collecting all independent errors in deterministic order.

- **R3 — AOT-Safe Generated Binder Registry & Deterministic Runtime Binding:**
  - `Atlantis.Engine.Generators` emits `AtlantisGeneratedComponents.CreateBinderRegistry()` (returning `SceneComponentBinderRegistry`, sorted `Ordinal` by full type name, zero reflection, zero `Activator.CreateInstance`, emitting per-type strong decoders writing directly via `ComponentStore.Set<T>` plus canonical schema signature SHA-256).
  - `GameHostOptions` adds optional `ComponentBinders` and `ComponentsManifestPath` (existing launchers with neither keep working; if a manifest declares bound components for a scene without matching binders, startup/transition fails with `GSC006` rather than silently skipping).
  - `OnStart` and every subsequent `OnSceneLoaded` observe the target scene's bound initial components already populated in `context.Components`. Same-scene `ReloadCurrentScene()` rebuilds fresh components from the scene's data and clears runtime-only components.

- **R4 — Prepare-Then-Commit Scene Switch Atomicity:**
  - Before calling `bridge.LoadScene(target)` (or headless equivalent), the host validates the target scene manifest entry, schema digest, content digest, and entity index, and populates a temporary `ComponentStore` (`Prepare`).
  - If `Prepare` fails or the native transactional scene swap (`RuntimeHost::performSceneSwap`) fails: discard the temporary store, consume the pending request (no infinite retry loop), report `GSC007`, and keep the prior scene, prior `context.Components`, and prior `SceneGeneration` untouched (no target `OnSceneLoaded`).
  - On native swap success: swap internal pools of `context.Components` in `O(1)` with zero allocations (preserving `context.Components` object identity), refresh scene view/generation, clear HUD, reset accumulator, and invoke `OnSceneLoaded`.
  - Steady-state `FixedTick`/`OnUpdate` performs zero JSON parsing, filesystem I/O, or reflection (`live-batch-record` stays `0` loop allocations).

- **R5 — CLI Build, Incremental Refresh, and Atomic Zero-SDK Packaging:**
  - Stage a tiny zero-NuGet managed validator (`Atlantis.ComponentsCli`, referencing `Atlantis.Engine`) inside the Windows SDK (`sdk/dotnet/Atlantis.ComponentsCli.dll`, optional additive field `tools.componentsTool` in `sdk_manifest.json`).
  - `atlantis_project build` cooks scenes, compiles `GameLogic` (skipping redundant `dotnet build` when only component JSON changed and `GameLogic.dll` is newer than C# inputs), validates sidecars against PE schema + cooked/source scene entity indices, and writes `.atlantis/cooked/scene_components_manifest.json` (`atlantis.scene_components_manifest/1`: per-scene entity GUIDs + optional initial transforms for headless parity, canonical sidecar relative path or `null`, schema signature SHA-256, and per-file SHA-256) plus normalized sidecars. Removing a source sidecar removes stale staged output.
  - `atlantis_project run` / `test` refreshes component outputs whenever source sidecars change before launching.
  - `atlantis_project publish` stages the full package (including `cooked/scene_components_manifest.json` and normalized `gameplay/scenes/*.components.json`, plus optional additive `"componentsManifest"` in `package_manifest.json`) in a sibling temp directory, validates every staged file, and swaps into `--out` atomically so failures preserve any prior valid package. Published packages run with zero SDK, zero editor, and zero project sources; tampering/deleting a listed sidecar or swapping an incompatible `GameLogic.dll` fails before `OnStart` (`GSC006`).

- **R6 — `RuinsAdventure` Checkpoint Migration & Headless/Live/Package Parity:**
  - Add `[AtlantisComponent] public partial struct CheckpointConfig { public int Index; public Vector3 RespawnOffset; }` and `examples/csharp/RuinsAdventure/gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json` for Checkpoints A (`Index=0`, `RespawnOffset=[0, -0.05, 0]`) and B (`Index=1`, `RespawnOffset=[0, -0.05, 0]`) matching the M3 respawn baseline (`anchor.Position + config.RespawnOffset`).
  - Remove hardcoded `CheckpointAPosition`/`CheckpointBPosition` constants; index checkpoints via `context.Components.ForEach<CheckpointConfig>` and resolve respawn via `context.World.GetTransform(checkpoint).Position + config.RespawnOffset` (with `ReplayRunner` loading initial entity transforms from the same scene manifest so Headless uses zero separate coordinate constants).
  - Existing M3 replays (`full_clear`, `save_quit`, `continue`) reproduce identical key state across Headless, Live Vulkan, and standalone published package.
  - Dedicated offset-experiment replay (`checkpoint_b_fall`): editing B's `RespawnOffset.Y` by `+0.25` and refreshing component data — without recompiling `GameLogic.dll` (verified by unchanged assembly hash) — shifts B's respawn target Y by `+0.25` while A stays unchanged across Headless, Live, and published package.

## Design

```mermaid
flowchart TD
    G["GameLogic [AtlantisComponent]"] --> GEN["Atlantis.Engine.Generators"]
    GEN --> PE["PE Metadata (GameplaySchema)"]
    GEN --> REG["Generated SceneComponentBinderRegistry"]
    SCN["Scene Sources / Cooked Catalog"] --> CLI["atlantis_project -> Atlantis.ComponentsCli"]
    JSON["gameplay/scenes/<guid>.components.json"] --> CLI
    PE --> CLI
    CLI --> MAN["scene_components_manifest.json + normalized JSON"]
    MAN --> PREP["PrepareComponents -> Temp ComponentStore"]
    REG --> PREP
    PREP -->|"OK"| SWAP["Native performSceneSwap / Headless Swap"]
    PREP -->|"Err (GSC001-007)"| KEEP["Keep Old Scene & Components"]
    SWAP -->|"OK"| COMMIT["O(1) Zero-Alloc Pool Swap -> OnSceneLoaded"]
    SWAP -->|"Err"| KEEP
```

## Architectural Impact

**Yes** — recorded in [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md) (per-scene `atlantis.scene_components/1` sidecar ownership, zero-load managed validator shared across CLI/Editor/Runtime, AOT-safe source-generated binders, and prepare-then-commit scene binding with zero native C ABI changes).

## Alternatives Considered

- **Embed component values inside `.scene.txt`:** Rejected — forces C++ scene grammar, cooker, and native authoring serializers to handle opaque C# gameplay schemas; a GUID-keyed sidecar keeps native scene formats minimal and shares one C# model across CLI, Editor, and Runtime.
- **Add new `atlantis_runtime_capi` v1.5 prepare/commit scene exports:** Rejected — `atlantis_project` already resolves exact per-scene entity GUIDs during cook/build, and `RuntimeHost::performSceneSwap` is already transactional, so pre-swap managed preparation achieves full atomicity with zero C ABI expansion.
- **Duplicate JSON validation in C++ `project_cli`:** Rejected — risks schema/float/error-code drift between C++ CLI, C# Editor, and C# Runtime.
- **Reflection / `Assembly.Load` binding at runtime or CLI:** Rejected — violates AOT/trim safety and zero-code-execution security for offline inspection.

## Verification Plan

1. **Test Matrix (`T01`–`T15` in `ctest -L csharp` & `ctest -L tools`):** Legacy zero-sidecar compat (`T01`), multi-component binding (`T02`), locale/order canonical determinism (`T03`), negative validation `GSC001`–`GSC005` parity (`T04`), forward/cross-scene/deletion-impact refs (`T05`), zero-load static-ctor isolation (`T06`), startup corruption refusal (`T07`), mid-run corrupted target & injected native-swap failure rollback (`T08`), restart & scene-back cleanup (`T09`), post-commit user exception reporting (`T10`), `RuinsAdventure` `full_clear`/`save_quit`/`continue` parity (`T11`), B-offset `+0.25` without recompiling `GameLogic.dll` (`T12`), zero-SDK published package + tamper/DLL-mismatch refusal (`T13`), 100× scene-switch leak check + existing zero-loop-allocation check (`T14`), and sidecar-deletion stale-output cleanup + atomic publish failure preservation (`T15`).
2. **Generator Snapshot & Scale Measurement:** Deterministic generator output snapshot test + report-only 1K and 10K component load/bind timing and peak memory measurement.
3. **VVL & Applicability:** `VVL_HITS=0` on all live Vulkan tests and published-package replays; verify `atlantis_runtime --gate --applies` and record verbatim.
