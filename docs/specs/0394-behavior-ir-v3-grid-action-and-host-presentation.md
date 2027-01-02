# Spec 0394: Behavior IR v3 (`gridAction`) & Path B Host Presentation Pipeline

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-02
- **Related Plan(s):** [Plan 0394](../plans/0394-behavior-ir-v3-grid-action-and-host-presentation.md)
- **Approval:** Joint human sign-off (2027-01-02; Option A — 3 sequential PRs `M1 -> M2 -> M3`, procedural VFX/Audio presets approved)
- **Related ADR(s):** [ADR 0417](../adr/0417-behavior-ir-v3-fixed-point-grid-action-and-presentation-contract.md) (Accepted; extends [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md), [ADR 0405](../adr/0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md), [ADR 0408](../adr/0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md), [ADR 0409](../adr/0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md))

## Summary

Extend Atlantis's closed, non-Turing-complete Path B declarative IR to `atlantis.behavior_ir/3` with an additive `mode: "gridAction"` tactical grid-action runtime (2D integer fixed-point grid, layered destructible terrain, concurrent multi-key held input & 4-way motor, cardinal swept-segment two-phase projectiles, event-driven wave director + shared 2D reverse-BFS distance field + enemy AI, explicit win/loss lifecycle, deterministic presentation events wired to `Vfx`/`Audio`/`SetActive`/`SetEntityEmissive`/declarative HUD, and declarative rule assertions) while keeping `v1`/`v2` 100% backward-compatible and requiring zero C++/Shader/C ABI/`Atlantis.Engine`/`NuGet.config` edits.

## Motivation / Problem Statement

`atlantis.behavior_ir/2` covers lane-based crowd/defense prototypes (`PulseCorridor`, `HarborRush`), but cannot express top-down grid-action wall-breaching defense games without hand-written C#: `v2` uses floating-point lanes without a 2D tile grid, destructible cover, or BFS routing, and `BuildBehaviorIrV2ModuleCs` consumes only a single `WasActionJustPressed` pulse per tick (`break`), hardcodes `EulerAnglesRadians = Vector3.Zero` and `integrity/TotalTicks` HUD/completion, ignores `hitVfxId`/`hitAudioId`, and lacks `--trace-json`/`--fail-on-assertion`.

## Goals

- 100% zero-edit Path B authoring and migration for top-down 2D grid-action games (`0-tick` TS ↔ C# parity, `0 B/tick` steady-state `O1` allocation, live Vulkan `VVL = 0`).
- Reusable, closed, non-Turing-complete declarative primitives (no arbitrary JS, no reflection, no hardcoded level layouts).
- Single coordinate source for grid obstacles shared across Three.js preview, glTF export, and native Atlantis scenes.

## Non-Goals

- Arbitrary 3D rigid-body physics, diagonal/free-angle steering, navmeshes, networking, or custom GLSL shaders.
- Modifying native C++ runtime, Vulkan backend, shaders, C ABI, `Atlantis.Engine` core interfaces, or `NuGet.config`.
- Changing any existing `v1`/`v2` schema, digest, or `BeaconRelay`/`PulseCorridor`/`HarborRush` behavior.

## Requirements

### Functional

- **R1 — 2D Integer Fixed-Point Grid & Layered Terrain (`ADR 0417 D1/D2`):**
  - `grid`: `cols`, `rows`, `unitsPerCell` (even integer `> 0`, e.g. `240`), `cellSize`, `originWorld[3]`, `hardRects[]`, `destructibleWalls[{ id?, x, y, hp, entityGuid?, meshKey? }]`, `lowBarriers[{ x, y, meshKey? }]`, `core { x, y, hp, halfExtentUnits, entityGuid?, beaconEntityGuid? }`, `playerSpawn { x, y, facing }`, `entries[{ id, x, y, facing, warningEntityGuid? }]`.
  - Per-cell bitmask decouples `BlocksMove (1)` and `BlocksShot (2)`: empty `0`, hard wall `3`, destructible wall `3` while `hp > 0` (cleared to `0` at end of tick when destroyed, effective starting `tick + 1`, restored on reset), low barrier/shallow canal `1`, core `3`.
  - Load-time validation rejects out-of-bounds, overlapping static cells/core/spawn/entries, uneven `unitsPerCell`, invalid wave entry refs, and unreachable core firing set from any wave entry via initial BFS (`[BIR_GRID_*]`).
- **R2 — Concurrent Multi-Key Held Input, `GridTankMotor` & Respawn (`ADR 0417 D2/D4`):**
  - Extend `BehaviorInputEvent` with additive `phase: "press" | "hold" | "release" | "pulse"` (default `"pulse"` for `v2`), and `BehaviorInputBinding` with optional `kind` (`"action" | "moveN" | "moveE" | "moveS" | "moveW" | "fire" | "pause" | "restart" | "exit"`) plus optional `touchStick`.
  - Generated v3 host polls `IsActionPressed` + `WasActionJustPressed`/`WasActionJustReleased` concurrently every tick (supports `W/A/S/D`, arrows, `Space`, `P`, `R`, `Escape`, and touch stick/buttons).
  - `GridTankMotor`: integer `(x, y)`, `Dir4` (`N=0, E=1, S=2, W=3`), `speedUnitsPerTick`, `halfExtentUnits`, `fireCooldownTicks`, `turnBufferTicks`, `centerSnapUnits`, `dirTieOrder` (default `["N","E","S","W"]`). Rules: most-recently-pressed still-held move dir wins (ties by `dirTieOrder`); instant opposite reversal; perpendicular turn snaps cross-axis to cell center when within `centerSnapUnits` and collision-free; zero diagonal movement/speedup; wall-blocked turn still rotates `facing` and permits firing into adjacent wall; travel-axis clipping against `BlocksMove` and living vehicles (ordered by `stableId`).
  - Lives & respawn: `reserveLives`, one-hit destroy when `invulnTicks == 0`, fixed `respawnDelayTicks`, deterministic respawn at `playerSpawn` or nearest unoccupied safe cell in fixed BFS order, `respawnInvulnTicks`.
- **R3 — Cardinal Swept-Segment Projectiles & Two-Phase Collision (`ADR 0417 D2`):**
  - Declarative pooled `projectiles` (`stableId`, `faction`, `x, y, dir, speedUnitsPerTick, maxRangeUnits, traveledUnits, damage, canBreakWalls, active`): no friendly fire, player blocks enemy shots (when `invulnTicks > 0`, enemy shot destroyed without killing player), configurable `canBreakWalls` per faction.
  - Exact integer cardinal swept-segment test (`d ∈ [0, speed]`) across all traversed `BlocksShot` tiles, opposing vehicle AABBs, core AABB, and arena bounds — zero tunneling even at `speed > 2 * unitsPerCell`.
  - Equal-distance tie break strictly `Wall → Vehicle → Core → TargetStableId ASC`.
  - **Two-phase settlement:** Phase A collects all hits against start-of-phase state; Phase B destroys hit/expired projectiles, applies wall damage (at most 1 `WallDestroyed` event per wall per tick even under dual hits; both projectiles destroyed without tunneling; breach effective next tick), applies vehicle damage, and applies core damage.
- **R4 — Event-Driven Wave Director, Shared 2D BFS Distance Field & Enemy AI (`ADR 0417 D3`):**
  - `waveDirector`: ordered `waves[{ id, warningTicks, gapTicks, interWaveTicks, firstEnemyHoldTicks?, spawns[{ entryId, enemyType, count }] }]` (legacy `atTick` preserved for `v1`/`v2`).
  - Supports entry warnings (`warningTicks`), optional `firstEnemyHoldTicks`, clear-gated `interWaveTicks` (starts only after wave spawns finish AND `activeEnemies == 0`), and occupied-entry spawn deferral (delays tick-by-tick without overlap, lost quota, or premature wave end).
  - Shared 2D reverse 4-neighbor BFS distance field seeded from all `!BlocksMove` cells aligned on core row/column with unobstructed `BlocksShot` LOS and Manhattan distance `<= maxRangeCells`; rebuilt **only** on load, wall destruction, and reset.
  - `enemyTypes`: configurable `hp`, `speedUnitsPerTick`, `halfExtentUnits`, `aimTicks`, `shootCooldownTicks`, `maxRangeCells`, `damage`, `reward`, `rerouteWaitTicks`, `presentationKey` (supports slow heavy tanks). AI descends `bfsDist` at cell centers (ties by `dirTieOrder`), waits when next cell is vehicle-occupied and reroutes after `rerouteWaitTicks`, stops and aims (`aimTicks`) when in unobstructed same-axis LOS within range → fires enemy shot → `shootCooldownTicks`; never fires at walls.
- **R5 — Event-Driven Lifecycle (`Playing / Paused / Victory / Defeat`) (`ADR 0417 D3`):**
  - `maxTicks` is replay safety cap only (never grants Victory).
  - **Defeat**: `coreHp <= 0` (`"core_destroyed"`) OR (`!playerAlive && reserveLives == 0`, `"player_out_of_lives"`).
  - **Victory**: all waves spawned AND `activeEnemies == 0` AND `activeEnemyProjectiles == 0` (waits for residual enemy shots).
  - **Same-tick conflict: Defeat precedes Victory.**
  - Pause freezes simulation clock while preserving Resume/Exit; Restart honors `restartPolicy: "postTerminalOnly" | "always"` (plus optional debug restart) and completely resets waves, timers, pools, input held/buffers, event queue, destructible walls, and BFS field.
- **R6 — Generated Host Presentation, Dynamic Terrain, VFX/Audio & Declarative HUD (`ADR 0417 D5`):**
  - `BehaviorIrV3Scaffolder` emits v3 `Module` & `Launcher`: exact 4-way `EulerAnglesRadians.Y` yaw + recoil offset + invulnerability blink + core beacon spin for pooled entities; grid-derived wall/core/entry scene synthesis (`buildGridSceneNodes`) driving `Commands.SetActive` and `World.SetEntityEmissive`; bounded `PresentationEvent` queue drained per render update into `context.Vfx` & `context.Audio` (supporting both `runtimeData` asset paths and deterministic scaffolded `preset:*` `.avfx`/PCM `.wav`); declarative HUD rendering wave, remaining enemies, core HP, reserve lives, score, and pause/victory/defeat overlays.
- **R7 — Multi-Key Parity, Rule Assertions, `O1–O5` & Skill Sync (`ADR 0417 D4/D5`):**
  - Additive optional fields on `atlantis.parity_trace/2` (`inputStreamSha256`, `terminalTick`, `outcome`, `defeatReason`, `assertions`); `verify-parity --strict` validates TS ↔ C# `0-tick` parity across multi-key held streams.
  - Declarative `ruleAssertions[]` evaluated deterministically and forwarded to `context.Trace.AssertRule` with generated Launcher `--trace-json` & `--fail-on-assertion`.
  - `O1` zero-alloc compact flat-struct kernel (`0 B/tick` steady-state), `O2–O5` `OptimizationPipeline` compatibility for event-driven termination, `templates/threejs_prototype/` & `.agents/skills/atlantis-threejs-prototype/SKILL.md` sync, and 21×13 `Tidegate` reference prototype.

### Non-functional

- **Performance & Memory:** `O1` steady-state step allocates `0 B/tick` (preallocated flat struct arrays & BFS ring queue); `Atlantis.Rules.Core` stays zero-NuGet, zero-`unsafe`, zero-P/Invoke; `Atlantis.PrototypeBridge.dll` remains in `ForbiddenPublishedBinaries`.
- **Portability:** Bit-identical integer simulation across Browser JS/TS, Node, Windows x64, Linux x64, and Android `arm64-v8a`.

## Architectural Impact

**Yes** — see [ADR 0417](../adr/0417-behavior-ir-v3-fixed-point-grid-action-and-presentation-contract.md) (Accepted). Zero native C++/Shader/C ABI/`Atlantis.Engine` changes.

## Alternatives Considered

- Extending `v2` floating-point lanes with grid flags (rejected: float drift & `v2` digest risk).
- Embedding a JS/Lua/WASM scripting VM (rejected: violates ADR 0400 closed IR discipline).
- Hand-coding `Tidegate` in Path A C# (rejected: breaks zero-translation Path B goal).

## Testing & Verification Plan

- **M1:** `Atlantis.Rules.Tests` + Node TS parity harness verifying grid validation, pre/post-breach BFS distances, `>2`-cell high-speed bullet anti-tunneling, dual simultaneous wall hits, wall-hugging turns/buffer/snap/wall-fire, residual enemy-shot Victory wait, defeat-first tie break, blocked-entry deferral, 10× clean restarts, and TS ↔ C# `0-tick` multi-key parity; 100% existing `RC-*` & `PB-*` pass.
- **M2:** `Atlantis.PrototypeBridge.Tests` (`PB-69..PB-74`) verifying v3 scaffolding, dynamic wall `SetActive`, `SetEntityEmissive`, `HeadlessVfx`/`HeadlessAudio` multi-tick catch-up drain, declarative HUD, `--trace-json`/`--fail-on-assertion`, and strict multi-key parity.
- **M3:** `Tidegate` 21×13 reference (`flank_no_breach` vs. `center_breach` strict TS ↔ C# 0-tick parity, `O1` `0 B/tick` alloc, `optimize-verify` PASS, live headless Vulkan `VVL = 0`, 10× clean restarts).
