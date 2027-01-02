# ADR 0417: Behavior IR v3 Fixed-Point Grid-Action Kernel & Presentation Event Contract

- **Status:** Accepted
- **Date:** 2027-01-02
- **Deciders:** slmao
- **Acceptance:** Joint human sign-off (2027-01-02; Option A — `M1 -> M2 -> M3` sequential PRs)
- **Related Spec:** [Spec 0394](../specs/0394-behavior-ir-v3-grid-action-and-host-presentation.md)
- **Extends:** [ADR 0400](0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md), [ADR 0405](0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md), [ADR 0408](0408-offline-auto-optimization-pipeline-and-o1-zero-alloc-kernel.md), [ADR 0409](0409-p3-three-verdict-benchmark-visual-gate-and-closed-loop.md)

## Context

Supporting top-down tactical grid-action games (`Tidegate`-class: destructible cover, multi-key held tank motor, swept projectiles, dynamic BFS pathing, event-driven win/loss, and VFX/Audio/HUD feedback) via zero-edit Path B requires bit-exact browser-TS ↔ native-C# determinism (`0-tick` divergence) and `0 B/tick` `O1` steady-state allocation without breaking `v1`/`v2` prototypes or touching native C++/Shader/C ABI/`Atlantis.Engine` code.

## Decision

- **D1 — Additive `atlantis.behavior_ir/3` (`mode: "gridAction"`) in Cohesive Sub-Modules:** Keep `v1`/`v2` schemas, digests, and `BuildBehaviorIrV2ModuleCs` frozen; isolate `v3` grid-action logic in dedicated files (`GridActionModels/Validator/DistanceField/Engine.cs`, `BehaviorIrV3Scaffolder.cs`, `grid_action_v3.ts`) dispatched via `BehaviorIrEngine`.
- **D2 — Pure Integer Fixed-Point Grid & Cardinal Swept-Segment Math:** All grid coordinates, AABB half-extents, speeds, and projectile sweep entry distances use exact 32/64-bit integer arithmetic (`unitsPerCell` even integer; zero floating-point math in simulation or collision). Cardinal swept-segment tests compute exact integer entry distances `d ∈ [0, speed]` with two-phase collect-then-apply settlement and tie-break `Wall → Vehicle → Core → TargetStableId ASC`, preventing TS/C# float drift and multi-cell tunneling.
- **D3 — Dirty-Only Reverse BFS & Explicit Event-Driven Lifecycle:** Maintain one shared 4-neighbor reverse BFS distance field rebuilt strictly on load, wall destruction, and reset using preallocated flat arrays (`0 B/tick`). Replace `TotalTicks`-only completion in `v3` with explicit `Playing / Paused / Victory / Defeat` states (Defeat-first tie break; Victory waits for `activeEnemyProjectiles == 0`; `maxTicks` is replay safety cap only).
- **D4 — Multi-Key Held Input & Backward-Compatible `parity_trace/2` Extensions:** Extend `BehaviorInputEvent` with additive `phase` (`press | hold | release | pulse`, defaulting to `pulse`) and `atlantis.parity_trace/2` with additive optional fields (`inputStreamSha256`, `terminalTick`, `outcome`, `defeatReason`, `assertions`), keeping existing `v1`/`v2` parity and P3 tools compatible.
- **D5 — Single-Source Grid Scene Synthesis & Bounded Presentation Event Queue:** Generate Three.js/glTF obstacle/core/entry nodes directly from `grid` JSON (`buildGridSceneNodes`) to eliminate duplicate coordinates; emit bounded value-type `PresentationEvent` structs drained by generated v3 hosts into existing `IGameContext` surfaces (`Commands.SetActive`, `World.SetEntityEmissive`, `Vfx`, `Audio`, `Hud`, `Trace.AssertRule`) with optional deterministic scaffolded `preset:*` `.avfx`/PCM `.wav` assets staged into `runtimeData`.

## Consequences

### Positive

- Zero JS/TS ↔ C# floating-point divergence, zero bullet tunneling at arbitrary speed, `0 B/tick` `O1` steady-state, zero C++/Shader/ABI blast radius, and modular files without bloating `BehaviorIrEngine.cs` or `PrototypeProjectScaffolder.cs`.

### Negative / Trade-offs

- Requires keeping the pure-TS mirror (`grid_action_v3.ts`) locked in step with `GridActionEngine.cs` (enforced by automated 0-tick cross-runtime parity tests).
- Fixed-point motor is strictly cardinal (4-way); free-angle 3D steering remains future work.

## Alternatives Considered

- *Floating-point 2D grid physics with epsilon tolerances:* rejected — cannot guarantee bit-exact TS/C# parity on edge-grazing turns and swept collisions.
- *Bumping to `atlantis.parity_trace/3`:* rejected — unnecessary churn to `ParityGateVerifier` and P3 tooling when additive optional fields on `atlantis.parity_trace/2` preserve strict checking and backward compatibility.
