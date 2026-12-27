# Atlantis Project Blueprint

> **Document type: navigation, not authority.** This document sits alongside
> [docs/architecture/](architecture/) (as-built design records) and
> [docs/process/](process/) (prescriptive process rules) as a roadmap and
> status index.
>
> - **Accepted ADRs** (`adr/`) are the authoritative record of *why* an
>   architectural decision was made (see
>   [ADR 0243](adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)).
> - **Approved Specs** (`specs/`) and **Approved Plans** (`plans/`) govern
>   *what* gets built and in what order; see [specs/README.md](specs/README.md)
>   for the live per-spec registry.
> - **Naming a future phase or milestone here never authorizes implementation.**
>   Every concrete slice still goes through `Spec → Plan → Human Review →
>   Implementation → Verification → PR → Merge` per
>   [AGENTS.md](../AGENTS.md). Where this document and `AGENTS.md` disagree,
>   `AGENTS.md` wins.

Build an open-source 3D game engine that lets independent developers finish and
ship games on their own — and lets AI agents author, playtest, and eventually
extend worlds through the same public interfaces.

[Repository](https://github.com/slmao/Atlantis) · [Wiki](https://github.com/slmao/Atlantis/wiki) · [Spec Registry](specs/README.md) · [Engine Architecture](architecture/engine_architecture.md) · [Module Boundaries](architecture/module_boundaries.md)

---

## 1. Vision & Three-Phase Roadmap

Atlantis targets independent developers and small teams. Phase 01 prioritizes
shipping a complete, usable open-source 3D game engine. Subsequent phases use
the same vertical-slice game (**Ruins Adventure**) to verify how AI agents
modify gameplay and self-playtest, and how world models expand playable areas
without breaking engine rules or save state.

**As-built foundation (through Spec 0201):** C++20 core, Vulkan Forward +
opt-in Windows Deferred PBR/IBL/Shadows/Planar Reflections/SSAO/SSGI/TAA/DoF/LUT,
RenderGraph, Slang→SPIR-V shader pipeline, deterministic binary assets and glTF
2.0 import, Archetype/Chunk ECS, Authoring→Bake→Runtime separation,
`atlantis.remote/1`, C++ and C# SDKs, standalone `atlantis` CLI, `atlantis-mcp`
server, and the out-of-process Windows Avalonia Editor.

Phases are gated by verifiable deliverables rather than calendar dates:

| Phase | Core Objective | Deliverable & Verification |
| --- | --- | --- |
| **01 · Complete Open-Source 3D Game Engine** | Independent developers and small teams build and ship playable games with the Editor and C#; players unzip and play without a dev environment. | Precompiled engine distribution, vertical-slice source game (`Ruins Adventure`), standalone Windows package, and independent external M4 game. |
| **02 · AI-Assisted Development & Automated Playtesting** | Given a design prompt, an agent modifies scenes and C# gameplay on a project copy, runs deterministic playtests, fixes failures, and submits reviewable diffs. | Reproducible code/scene diff, input replay logs, state assertions, and targeted screenshots. |
| **03 · Interactive Generative World (World Model)** | A generative model expands the ruins with new explorable areas while preserving player items, rules, collision, and saves. | Verified playable generated region with reachability report, save/reload integrity, and deterministic prefab fallback. |

---

## 2. Phase 01 Scope & Acceptance Criteria

### Validating the Full Game Loop with "Ruins Adventure"

The player jumps across a broken bridge, collects 10 crystals to unlock the
exit, retries from a checkpoint after falling, saves and reloads progress
across sessions, and restarts cleanly after clearing the level.

**End-to-end developer flow:** `Create Project → Build Scene → Write Gameplay → Playtest → Package & Ship`

| Area | Phase 01 Capability | Acceptance Scenario |
| --- | --- | --- |
| **Install & Project** | Precompiled Editor/Runtime/SDK distribution, standalone project directory (`atlantis.project.json`), C# template, and prerequisite checks | A new developer runs and edits the template without compiling engine C++ source. |
| **Content & Rendering** | glTF import/reimport, PBR materials, lighting, shadows, Prefabs, Undo/Redo, and reference diagnostics | Replacing a ruin mesh preserves scene reopenability, asset references, and manual overrides. |
| **Gameplay Logic** | Local C# lifecycle (`FixedTick`), input action mapping, character controller, collision, triggers, and glTF skeletal skinning + scene animations | Each crystal counts at most once; the exit stays locked below 10 crystals; character run/jump and mechanism animations play cleanly. |
| **Complete Game Loop** | Title/pause/result menus and HUD, SFX/BGM audio, scene transitions, runtime save/load, and clean restart | Progress restores from checkpoint/save; clearing the game allows starting a fresh run. |
| **Debug & Verification** | Isolated Editor Playtest, script line-number diagnostics, profiling, deterministic fixed-step simulation, input replay, and on-demand capture | The exact fall bug reproduces from one saved input replay and auto-verifies after fixing. |
| **Distribution & Open Source** | Standalone Windows player package, versioned SDK, playable sample + source, asset licenses, and contributor guide | Players clear the game with no dev tools installed; third parties rebuild from source cleanly. |

### Pre-Release Gate Targets

- [x] **<= 10 minutes** from unzipping the distribution to editing gameplay logic and observing the result — verified at **50.34 s** on a relocated Release Windows SDK (`AMD Radeon RX 7900 XT`, Spec 0226).
- [x] **2 complete projects:** official `Ruins Adventure` (`examples/csharp/RuinsAdventure/`) plus independent external timed-racing game `TimedRacing` (`examples/csharp/TimedRacing/`) built solely from public SDKs and [docs/sdk-quickstart.md](sdk-quickstart.md).
- [x] **Fully offline playable:** zero-SDK published `TimedRacing.exe` and `RuinsAdventure.exe` clear end-to-end replays with relocated SDK & source deleted and zero network/NuGet access (`VVL_HITS=0`).

### Why Local C# Execution Is Needed Beyond Today's Remote C# SDK

Today's `Atlantis C# SDK` connects over loopback TCP (`atlantis.remote/1`) to
query state, author scenes, and capture frames — ideal for Editor, CLI, and
MCP automation. Phase 01 additionally requires games to own startup, fixed-step
updates, collision/trigger callbacks, and shutdown locally in-process with exact
script line numbers on failure, so players launch standalone packages with no
Editor or MCP session attached.

---

## 3. Phase 01 Development Milestones (`M1–M4`)

Start by making a minimal standalone project bootable, editable, and
packageable (`M1`), then develop local gameplay/simulation (`M2A`) and
project-aware content tools (`M2B`) in parallel before merging into the full
game (`M3`) and validating with an external developer (`M4`).

```mermaid
flowchart TD
    A["M1: Standalone Project & Packaging"] --> B["M2A: Gameplay & Simulation"]
    A --> C["M2B: Project Content Tools"]
    B --> D["M3: Complete Vertical-Slice Game"]
    C --> D
    D --> E["M4: External Developer Validation"]
```

| Milestone | Scope | Exit Gate |
| --- | --- | --- |
| **M1 · Project & Packaging** *(Delivered: Specs 0203, 0205, 0206)* | Precompiled Windows engine distribution (`atlantis_windows_sdk_dist`), C# project template, shared project manifest (`atlantis.project.json`), local C# host (`atlantis_runtime_capi` + `Atlantis.Engine`), and unified `atlantis_project` CLI (`create / build / run / test / publish`). | Completed and verified: create standalone project, edit pure C# cube logic without recompiling C++, and launch the published player with zero SDK installed. |
| **M2A · Playable Prototype** *(Delivered: Specs 0207, 0208)* | **0207 (M2A-1, Merged):** Batched World C ABI v1.1, render-rate `OnUpdate`, declarative `InputActionMap`, deterministic input recording/replay, and three-way frame timing attribution. **0208 (M2A-2, Merged):** Zero-NuGet `[AtlantisComponent]` Source Generator with C11 layout verification, deterministic collision/character controller/triggers, and standalone `RuinsPrototype` broken-bridge exit gate. | Completed and verified: character falls and retries from checkpoint, jumps across broken bridge, collects crystal at most once, and reproduces bit-identically across headless, live Vulkan, and relocated SDK replay (`0` loop allocations). |
| **M2B · Content Tools** *(Delivered: Specs 0209, 0210)* | **0209 (M2B-1, Merged):** CMake-free glTF import/reimport (`atlantis_project import-gltf`), offline broken-reference & deletion-impact diagnostics (`atlantis_project check`), and zero-load PE `Atlantis.GameplaySchema` metadata. **0210 (M2B-2, Merged):** Editor `--project` manifest workflow, zero-load Inspector Gameplay Schema panel, Editor broken-reference issues with click-to-select nodes, and isolated Playtest edit-state restoration. | Completed and verified: reimporting glTF keeps references valid; exiting isolated Playtest restores edit state; deleting a referenced asset pinpoints the exact live Hierarchy node. |
| **M3 · Complete Sample (`Ruins Adventure`)** *(Delivered: Specs 0211, 0213, 0215, 0216)* | Merge M2A + M2B; **0211 (M3-1, Merged):** glTF skeletal skinning & scene animation pipeline (`.askin`/`.aanim`, host-coherent per-instance skinning, C ABI v1.2 + `IAnimationView`); **0213 (M3-2, Merged):** 2D HUD/menus overlay (`drawHudOverlay` + `HudHost`) & dynamic `XAudio2_9.dll` audio (`AudioHost`, C ABI v1.3 + `IHudView`/`IAudioView`/`MenuScreen`); **0215 (M3-3, Merged):** runtime save/load (`atlantis.save/1`) & transactional catalog scene switching/restart (C ABI v1.4 + `ISceneManager`/`ISaveStore`); **0216 (M3-4, Merged):** complete `Ruins Adventure` sample, local replay gate & report-only timing baselines. | Completed and verified: title-to-victory vertical slice, save/continue/restart parity across Headless, Live Vulkan, and zero-SDK Release package (`VVL_HITS=0`), with published startup/tail/memory baselines. |
| **M4 · External Validation & Data-Driven Gameplay** *(Delivered: Specs 0218, 0219, 0221, 0222, 0223, 0225, 0226)* | **0218 (M4-1, Merged):** per-scene component persistence (`atlantis.scene_components/1`), zero-load validation, AOT-safe generated binders & prepare-then-commit binding; **0219 (M4-2, Merged):** entity lifecycle (`Spawn`/`Destroy`/`Active`), monotonic generations (`EntityRef`), additive C ABI v1.5 & FIFO deferred `IEntityCommands` (replacing `Y = -1000` in `RuinsAdventure`); **0221 (M4-3, Merged):** scene-driven `BoxCollider`/`TriggerBox` & transform-synced `PhysicsWorld` (deleting `BuildPhysics()`/`CrystalX` in `RuinsAdventure`); **0222 (M4-4, Merged):** `--project` Editor Inspector Gameplay Component authoring (`Add`/`Remove`/field edit/Entity picker/interleaved Undo/atomic save); **0223 (M4-5, Merged):** incremental dev cook/build/component stamp caching, `--no-restore` C# incremental builds, `atlantis.iteration_report/1` timing & structured compiler/runtime `file:line` diagnostics across `project_cli` and `Atlantis.Editor`; **0225 (M4-6, Merged):** gameplay scale stress benchmarks (1K/10K/100K entities, 10K projectiles/events, 1K/10K triggers & scene components, 1K spawn/destroy, soak), GC/boundary attribution & report-only Release baselines; **0226 (M4-7, Merged):** external timed-racing game (`TimedRacing`), [sdk-quickstart.md](sdk-quickstart.md), `50.34 s` relocated-SDK walkthrough & zero-SDK ship validation on frozen `src/`. | Completed and verified: external developer modified `RacerTuningConfig` with zero C# recompile (`buildCached=true`, lap `7.80 s -> 7.55 s`), swapped glTF prop with stable GUIDs, diagnosed `CS1002` at `file:line:col`, and ran zero-SDK `TimedRacing.exe` (`VVL_HITS=0`, `0` GC) after deleting SDK & source. |

### Completed M1 Specs & M2A Progression

1. **[Spec 0203](specs/0203-standalone-project-and-binary-distribution.md) (Merged)** — Project manifest (`atlantis.project.json`), engine version pinning, Windows SDK staging, and `atlantis_doctor`.
2. **[Spec 0205](specs/0205-managed-csharp-runtime-host.md) (Merged)** — Thin pure-C11 `atlantis_runtime_capi`, three-assembly split (`Launcher` / `Atlantis.Engine` / `GameLogic`), `FixedTick` ordering, file:line exception diagnostics, and clean Vulkan teardown.
3. **[Spec 0206](specs/0206-project-build-test-publish-cli.md) (Merged)** — `atlantis_project` CLI (`create`, `build`, `run`, `test`, `publish`) and zero-SDK standalone Windows player packaging, completing the M1 acceptance task.

4. **[Spec 0207](specs/0207-m2a-batched-capi-input-actions-and-replay.md) (Merged)** — Additive `atlantis_runtime_capi` v1.1 batched transforms, `IGameModule.OnUpdate` + `InterpolationAlpha`, declarative `InputActionMap`, sparse `atlantis.input_replay/1` + headless `ReplayRunner`, and three-way `atlantis.game_timing/1`.

5. **[Spec 0208](specs/0208-m2a-component-generator-physics-character-triggers.md) (Merged)** — Zero-NuGet Roslyn `[AtlantisComponent]` Source Generator with C11 layout parity & `atlantis.gameplay_schema/1`, dense `ComponentStore`, deterministic `PhysicsWorld`/`CharacterController`/`TriggerVolume`, and standalone `examples/csharp/RuinsPrototype/` completing the M2A exit gate.

6. **[Spec 0209](specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md) (Merged)** — CMake-free `gltf_import` cooking & `atlantis_project import-gltf [--reimport]`, offline reference graph & `atlantis_project check [--impact]` (`atlantis.project_diagnostics/1`), and compile-time PE `AssemblyMetadata("Atlantis.GameplaySchema")` + zero-load `GameplaySchemaReader`.

7. **[Spec 0210](specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md) (Merged)** — Editor `--project` manifest workflow, contract-only zero-load PE Gameplay Schema panel, broken-reference & deletion-impact issues navigation + glTF reimport UI, and isolated standalone Playtest with verified Edit-state restoration, completing M2B.

8. **[Spec 0211](specs/0211-m3-gltf-skeletal-skinning-and-animation.md) (M3-1, Merged)** — Companion `.askin`/`.aanim` codecs & deterministic evaluator in `AssetSystem`, glTF 2.0 skin/animation export in `gltf_importer`, host-coherent 60-byte per-instance skinning & rigid-node animation in `RuntimeHost`, and additive `atlantis_runtime_capi` v1.2 + `Atlantis.Engine` `IAnimationView`.

9. **[Spec 0213](specs/0213-m3-hud-menus-and-windows-audio.md) (M3-2, Merged)** — RenderGraph 2D HUD overlay (`Renderer::drawHudOverlay` reusing `editor_ui.slang` + `HudHost` 8×8 bitmap atlas), dynamic `XAudio2_9.dll` PCM `.wav` SFX/BGM `AudioHost` with silent fallback, additive `atlantis_runtime_capi` v1.3 + `Atlantis.Engine` `IHudView`/`IAudioView`/`MenuScreen`, and `atlantis_project publish` `assets/audio/` staging.

10. **[Spec 0215](specs/0215-m3-runtime-save-load-and-scene-switching.md) (M3-3, Merged)** — Transactional catalog scene switching & clean restart in `RuntimeHost`, pure-managed AOT-safe `atlantis.save/1` store (SHA-256 + atomic `.tmp`/`.bak`), additive `atlantis_runtime_capi` v1.4 + `Atlantis.Engine` `ISceneManager`/`ISaveStore`/`OnSceneLoaded`, and `--save-dir` CLI support.

11. **[Spec 0216](specs/0216-m3-ruins-adventure-sample-replay-and-baselines.md) (M3-4, Merged)** — Standalone `examples/csharp/RuinsAdventure/` sample game, committed replays with local CTest replay gate, additive allocation-free `atlantis.game_timing/1` fields, and report-only Release baseline, completing M3.

12. **[Spec 0218](specs/0218-m4-gameplay-component-scene-serialization.md) (M4-1, Merged)** — Per-scene `atlantis.scene_components/1` sidecar serialization, zero-load PE schema validation (`GSC001`–`GSC007`), AOT-safe source-generated binders, prepare-then-commit scene binding, and `RuinsAdventure` Checkpoint A/B no-recompile migration.

13. **[Spec 0219](specs/0219-m4-entity-lifecycle-and-deferred-commands.md) (M4-2, Merged)** — Runtime-owned entity `Spawn`/`Destroy`/`Active` with monotonic incarnation generations (`EntityRef`), additive `atlantis_runtime_capi` v1.5, FIFO deferred `IEntityCommands` with automatic `ComponentStore` cleanup, and `RuinsAdventure` crystal active migration.

14. **[Spec 0221](specs/0221-m4-scene-driven-colliders-and-triggers.md) (M4-3, Merged)** — Built-in C11-blittable `BoxCollider`/`TriggerBox` components, zero-allocation batched `PhysicsWorld.SyncFromScene` with ADR-0050 tight AABBs & active-state sync, and removal of `BuildPhysics()`/`CrystalX` in `RuinsAdventure`.

15. **[Spec 0222](specs/0222-m4-editor-inspector-component-authoring.md) (M4-4, Merged)** — `--project` Editor Inspector Gameplay Component authoring (`Add`/`Remove`/typed fields/Entity picker/interleaved Undo/atomic sidecar save) strictly in `src/editor_app/` with zero C++/protocol/`Atlantis.Engine` changes.

16. **[Spec 0223](specs/0223-m4-fast-iteration-and-script-diagnostics.md) (M4-5, Merged)** — Incremental dev cook/build/component stamp caching, `--no-restore` C# incremental build with fallback, `atlantis.iteration_report/1` timing & structured `file:line` compiler/runtime diagnostics across `project_cli` and `Atlantis.Editor`.

17. **[Spec 0225](specs/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md) (M4-6, Merged)** — Additive Gen0/1/2 GC attribution in `atlantis.game_timing/1`, reproducible `gameplay-bench` scale stress matrix (1K/10K/100K entities, 10K projectiles/events, 1K/10K triggers & scene components, 1K spawn/destroy, soak), and report-only `atlantis.gameplay_benchmark/1` Release baselines.

18. **[Spec 0226](specs/0226-m4-external-timed-racing-validation.md) (M4-7, Merged)** — Standalone second-genre `TimedRacing` sample strictly on frozen public SDK (`src/` untouched), [sdk-quickstart.md](sdk-quickstart.md), `50.34 s` relocated-SDK walkthrough, zero-SDK published ship parity (`VVL=0`, `0` GC), and M5 friction log, completing **M4 (Phase 01)**.

19. **[Spec 0227](specs/0227-m5-batched-native-boundary-and-streaming-sidecar.md) (M5-1, Merged)** — O(1) `RuntimeWorldAccess` hash index & owner direct bulk transforms (`live_batch_transform_10k` `166.1 -> 1.25 ms/f`), additive C ABI v1.6 FIFO lifecycle batch (`live_spawn_destroy_1k` `1,923 -> 0.94 ms/f`) & batched `get_entity_states` (`TimedRacing` `boundaryMs` `21.6 -> 5.18 ms`), and single-pass streaming `Utf8JsonReader` sidecar decoding (`scene_components_10k` `186.6 ms / 114.6 MB -> 27.4 ms / 16.3 MB`, `0` GCs).

20. **[Spec 0229](specs/0229-m5-queries-system-scheduler-and-event-bus.md) (M5-2, Merged)** — Pure-managed integer-slot sparse-set `ComponentStore` with zero-alloc `Query<T1..T4>` / `.Without<T>` (`headless_multicomp_query_100k` `11.80 -> 0.248 ms/f`, `0 B`), deterministic serial `IGameSystem` / `SystemScheduler` / `SystemGameModule`, and host-owned zero-alloc `IEventBus` (`IGameContext.Events`, `0 B/tick`) with zero C++/C ABI changes.

21. **[Spec 0231](specs/0231-m5-entity-behaviour-and-gameplay-profiler.md) (M5-3, Merged)** — Reflection-free `EntityBehaviour` + batched `BehaviourHost` layered over `SystemScheduler` (`GetEntityStates` 1 call/tick, deterministic teardown, `0 B/tick`) and opt-in zero-alloc per-system `GameplayProfiler` emitting `atlantis.gameplay_profile/1` with slow-frame hotspot attribution (zero C++/C ABI changes).

22. **[Spec 0232](specs/0232-m5-animation-state-machine-and-async-assets.md) (M5-4, Merged)** — Reflection-free `AnimationGraph`/`AnimatorHost` (`0 B/tick`) emitting zero-alloc `AnimationEvent`s onto `EventBus`, plus lazy two-stage `AsyncAssetLoader` (`Mesh`/`Material`/`Scene` CPU worker + budgeted frame-thread commit, cancel, scene-switch auto-cancel, ref-counted release) via additive C ABI v1.7 and `IGameContext.Assets`.

23. **[Spec 0233](specs/0233-m5-sdk-polish-and-phase02-readiness.md) (M5-5, Merged)** — Structured Phase 02 `IPlaytestTrace` (`atlantis.playtest_trace/1`) & automatic `GameHost` profile/trace export, `atlantis_project` `--profile-json`/`--trace-json`/`--fail-on-assertion`, `atlantis_doctor` `runtime_capi` ABI check, modernized `templates/blank_csharp/`, and refreshed `docs/sdk-quickstart.md` (zero C++ runtime/renderer changes).

24. **[Spec 0235](specs/0235-m5-android-csharp-host-and-apk.md) (M5-6, Implementing)** — Managed `.NET for Android` (`net10.0-android`) host + `libatlantis_runtime_capi.so` (`arm64-v8a`, C ABI v1.8), multi-touch & virtual controls, `OnPause`/`OnResume` suspension, NDK AAudio backend, `atlantis_doctor --android`, and `atlantis_project publish --target android`.

Next up for **M5**: [Spec 0235](specs/0235-m5-android-csharp-host-and-apk.md) (M5-6, completing M5).

---

## 4. Runtime Architecture, Managed Host Direction & Data Flow

Atlantis retains its C++20 core, Vulkan/RenderGraph renderer, and uniform public
interfaces (`atlantis.remote/1` for external clients). Per
[ADR 0243](adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md),
local C# gameplay runs under **Option A** (managed `.NET` host P/Invoking a
thin, versioned native C ABI shared library `atlantis_runtime_capi`), while
`atlantis_runtime.exe` stays pure C++ for Edit mode, benchmarks, performance
gates, and existing CTests. Solid lines below denote Phase 01 core scope;
dashed lines denote future-phase integrations.

```mermaid
flowchart TD
    A["Developer: Editor & Managed C# Host"] --> P["Public Interfaces (C ABI + atlantis.remote/1)"]
    B["AI Agent: CLI & MCP"] --> P
    C["Simulation & Eval: Python"] -.-> P
    P --> R["Atlantis Runtime (ECS, Identity, Rules, Save/Replay)"]
    R --> S["Game Simulation (FixedTick, Physics, Animation, Audio)"]
    R --> G["Real-Time Rendering (RenderGraph -> RHI -> Vulkan)"]
    R -.-> M["Generative Service (Phase 03)"]
```

### Managed Three-Assembly Split (ADR 0243 D2 & ADR 0248)

- **`Launcher`:** Thin platform entrypoint (`Program.cs` on Windows; future AOT shell on iOS).
- **`Atlantis.Engine` (AOT-safe base):** Sole managed assembly declaring `[LibraryImport]` P/Invokes and native callbacks into `atlantis_runtime_capi` (quarantined under `Native/`), exposing batched `Span` world APIs, `OnFixedTick`/`OnUpdate`, `InputActionMap`, replay, and three-way timing attribution while preserving public APIs against IL trimming.
- **`GameLogic` (pure managed):** Gameplay code calling only managed `Atlantis.Engine` APIs — zero direct P/Invoke and zero raw native pointers. Edit mode reads a build-time static `gameplay_schema.json` instead of loading user DLLs; Editor Playtest launches the game as an isolated child process and kills it on Stop.

Per [ADR 0248](adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md) D4, the three-assembly split stays runtime-agnostic across CoreCLR, Mono, and Native AOT. For future iOS work, `.NET 11` CoreCLR (ReadyToRun + CoreCLR Interpreter) is the primary evaluation path (with `.NET 10` Mono AOT + Interpreter as the comparison baseline; Mono-only `UseInterpreter`/`MtouchInterpreter` flags do not apply to CoreCLR). Future iOS validation must separately verify (1) in-bundle interpreted IL, (2) loading build-time-unknown external assemblies on ARM64 Release hardware, and (3) Apple App Store compliance (§3.3.1 B / §2.5.2 — App Store builds ship code in-bundle by default; cold-start version selection retains built-in fallback and safe save rollback). Direct native ECS Chunk `Span<T>` views, multi-threaded C# Jobs (P1), and restricted Gameplay Kernel VMs (P2) remain explicitly data-gated until real profiling justifies them.

### Execution Boundary & Crystal Data Flow

Per-frame movement, collision, and scoring execute locally in fixed steps;
Editor and MCP batch queries, mutations, and captures over `atlantis.remote/1`.

1. **Designer places a crystal:** Scene source records stable `EntityGuid`, transform, and pickup metadata; agents check document revision before batch edits to avoid clobbering manual work.
2. **Player triggers pickup:** Local `GameLogic` checks the crystal GUID during `FixedTick`, updates inventory, and emits an event consumed independently by HUD, audio, and visuals.
3. **Reloading after exit:** Runtime save data stores collected crystal GUIDs and checkpoint state; reloading restores progress while keeping all 10 initial crystals intact in the authored scene source.

### Headless Verification Tiers

- **Pure-logic tests:** Execute deterministic `FixedTick` runs without a GPU, asserting entity state and event sequences.
- **Offscreen image tests:** Capture fixed viewpoints on a designated GPU to verify materials, exposure, and occlusion.
- **Replay consistency:** Guarantee deterministic key outcomes for identical build/config first, then expand cross-platform verification incrementally.

---

## 5. Phase 02 (AI Auto-Playtest) & Phase 03 (Interactive World Model)

### Phase 02 · Agent Gameplay Modification & Automated Playtesting

> Example task: *"Add a 90-second timed route while keeping the original route intact."*

An agent extracts rules and acceptance criteria from design dialogue, edits C#
gameplay and scenes on a project copy, executes deterministic input runs with
event/capture evidence, repairs failures, and submits reviewable diffs.

```mermaid
flowchart TD
    A["Extract Rules & Acceptance Criteria"] --> B["Modify Project Copy (C# & Scene)"]
    B --> C["Run Simulated Inputs & Record Events"]
    C --> D{"Both New & Original Routes Pass?"}
    D -->|"No"| E["Inspect Replay & Fix"]
    E --> C
    D -->|"Yes"| F["Submit Diff & Test Evidence"]
    F --> G["Human Reviews & Merges"]
```

- **Acceptance criteria:** Failing to reach the exit within 90s on the timed route fails the run; clearing the original route after >90s with all 10 crystals still succeeds.
- **Illustrative failure mode:** Player crosses the exit at 89s, but the victory animation finishes past 90s and triggers timeout failure. Replay event ordering exposes `GoalReached` preceding `TimerExpired`; locking outcome on goal entry resolves the race, re-verified at 89s, exactly 90s, and untimed modes.
- **Evaluation protocol:** Fix project commit, model, tool permissions, and time budget across repeated benchmark tasks; track first-pass success rate, post-repair pass rate, wall time, and human interventions.
- **Deliverables:** Code/scene diff · input replay log · state assertions · key screenshots.

### Phase 03 · World-Model Area Expansion with Runtime Authority

> Example task: *"The player enters a new area holding 6 crystals; the model generates an underground ruin while Runtime verifies collision, reachability, and resource budgets."*

```mermaid
flowchart TD
    A["Read Save State & Region Budget"] --> B["Request Generated Region"]
    B --> C{"Returned On Time & Passed Checks?"}
    C -->|"Yes"| D["Persist & Load Generated Region"]
    C -->|"No"| E["Fallback to Authored Prefab Region"]
    D --> F["Verify Remaining 4 Crystals Reachable"]
    E --> F
    F --> G["Save & Reload, Verify Player Progress"]
```

- **Acceptance criteria:** Reloading preserves all 6 collected crystals, the remaining 4 crystals are reachable, and re-entering the region never respawns already-collected items.
- **Staged integration order:** (1) import model-exported static geometry as ordinary assets; (2) asynchronous runtime region requests with validation and prefab fallback; (3) guide neural/generative visual output using RenderGraph G-Buffer depth, normals, motion vectors, and camera pose while validating temporal stability and latency. **Runtime always remains authoritative for collision, scoring, and save state.**
- **Evaluation protocol:** Benchmark generation latency, peak VRAM, fallback rate, and clear rate against authored prefab levels; persist generated assets with version and content hash so reloads deterministically restore accepted regions.
- **Deliverables:** Region asset bundle · reachability report · performance log · verified save file.

---

## 6. Platforms, Open-Source Entry Points & Scope Discipline

### Platform Priorities (Aligned with `AGENTS.md` & ADR 0243)

| Platform / Surface | Scope | Admission Criteria |
| --- | --- | --- |
| **Windows (x64)** | **Phase 01 primary platform:** precompiled Editor, C# templates, Vulkan Forward/Deferred Runtime, `atlantis_runtime_capi`, and standalone game packages. | Prioritize removing real onboarding, debugging, and packaging blockers observed by external developers. |
| **Android** | **Secondary mobile platform (shipped native Vulkan baseline):** validate touch input, pause/resume, memory footprint, and APK packaging for sample gameplay. | Measure startup, frame times, and memory on target hardware before locking mobile visual presets. |
| **iOS** | **Future target (not started):** graphics backend (MoltenVK vs. native Metal) remains undecided; managed three-assembly split stays runtime-agnostic across `.NET 11` CoreCLR (ReadyToRun + CoreCLR Interpreter, primary future candidate) and `.NET 10` Mono AOT + Interpreter (comparison baseline), with cold-start rollback and App Store §2.5.2/§3.3.1 B compliance evaluated separately ([ADR 0248](adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md)). | Defer design until Windows + Android game loop is proven; requires dedicated platform/graphics Spec + ADR. |
| **Linux (`linux-x64`, Headless & AI Ecosystem)** | **Supported secondary platform (Stage 1, Spec 0327 / ADR 0361):** native C++20 build, Forward/Deferred/Compute offscreen Vulkan rendering (`lavapipe` & hardware ICDs, `VVL=0`), `atlantis_runtime --headless`, `libatlantis_runtime_capi.so`, CLI/tools, `.NET 10` SDK, `Atlantis.Mcp`, and `atlantis_linux_sdk_dist`. | Desktop windowing (X11/Wayland WSI), Linux audio backends, and Linux `Atlantis.Editor` remain deferred to follow-up Specs. |
| **Web** | **Deferred future candidate:** lightweight glTF preview (Three.js) or full playtest (WebGPU + WASM + C#). | Evaluate bundle size, load time, and device coverage only when browser playability becomes an active milestone. |

### Three Open-Source Entry Points

| Audience | Goal | Practice |
| --- | --- | --- |
| **Developers** | Play first, then modify | Ship a playable demo package alongside full source; starter guide walks through changing the crystal target from 10 to 8, repackaging, and sharing. |
| **AI Agents** | Discoverable & verifiable | Templates bundle a project-level `AGENTS.md`, versioned APIs, runnable examples, and common failure guides; CI verifies tutorial commands. |
| **Contributors** | Low-friction first PR | Samples and docs use lightweight PRs; core engine architecture retains full Spec + Plan + ADR governance. |

### Release Retrospectives & Engineering Trade-Offs

Track four concrete health metrics across releases: new-user time-to-first-edit,
independent external games shipped, returning teams, and AI agent task pass
rate. Let real failure cases drive priority.

Defer GPU-driven rendering or advanced lighting overhauls until real games hit
sustained bottlenecks. Add second graphics backends only when target platforms
require them. Prototype multiplayer networking, UGC sandboxes, 3DGS, and neural
rendering as isolated verifiable samples — never let unverified tech gate Phase
01 deliverables.

---

## 7. Explicitly Deferred or Off-Limits Without a Dedicated Spec/ADR

The following must not be designed, scaffolded, or implicitly decided ahead of
their own approved Spec and ADR:

- **Linux desktop windowing (X11/Wayland WSI), Linux hardware audio backends, Linux `Atlantis.Editor`, and CI YAML workflows** — deferred beyond Stage 1 Linux Headless support ([Spec 0327](specs/0327-linux-headless-platform-and-ai-ecosystem.md) / [ADR 0361](adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md)) to dedicated Specs/ADRs.
- **Direct3D 12, Metal, and WebGPU RHI backends** — Vulkan remains the sole Phase 01 RHI backend ([ADR-0037](adr/0037-long-term-device-backend-extensibility-without-phase1-scaffolding.md)).
- **iOS graphics backend choice** (MoltenVK vs. native Metal) — explicitly undecided ([ADR-0005](adr/0005-platform-module-multi-os-windowing.md)).
- **GPU-driven rendering, neural rendering/shading, 3D Gaussian Splatting, and Phase 03 world-model inference services** — must not shape Phase 01 abstractions beyond approved specs.
- **Multiplayer replication and UGC scripting VMs** (e.g., Luau / WASM sandbox).
- **Third-party physics, audio, and GPU memory allocator choices** — deferred to their dedicated specs/ADRs ([ADR-0015](adr/0015-vulkan-memory-allocation-deferred.md)).

---

## 8. Blueprint Maintenance Rules

- Update roadmap status only after the backing Spec, Plan, ADR, or
  implementation PR merges — never speculatively.
- **This document grants no architectural approval.** Only a Human-Review
  approved Spec/Plan or `Accepted` ADR changes governance state.
- Keep detailed per-spec status in [docs/specs/README.md](specs/README.md) and
  as-built module facts in [docs/architecture/](architecture/); link rather
  than duplicating history here.
- Any reordering or scope expansion that alters platform policy, module
  boundaries, or governance requires a reviewed Spec/ADR per
  [AGENTS.md](../AGENTS.md).
