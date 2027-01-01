# ADR 0400: Closed Declarative Behavior IR (`atlantis.behavior_ir/1`), Runtime-Safe Executor & Zero-Translation Bridge

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0368 and Plan 0368
- **Related Spec:** [Spec 0368](../specs/0368-declarative-behavior-ir-and-zero-translation-native-bridge.md)

## Context

[ADR 0399](0399-threejs-prototype-contract-native-bridge-and-parity-trace-gate.md) established **Path A** (`atlantis.threejs_prototype/1`, `Atlantis.PrototypeBridge`, and `verify-parity`), reserving `"behaviorIr": null` for a future zero-translation path (**Path B**). To let constrained Three.js prototypes run natively on Atlantis Vulkan + .NET 10 with **zero manual or AI code porting**, we must decide: (1) the expressiveness and safety boundary of the cross-engine behavior IR, (2) where the C# IR executor lives without violating `ForbiddenPublishedBinaries` runtime quarantine, and (3) whether to execute IR data directly at runtime or emit generated C# logic code.

## Decision

### D1 — Closed, Non-Turing-Complete `atlantis.behavior_ir/1` Activating the Reserved `behaviorIr` Slot
- Extend `atlantis.threejs_prototype/1` additively: `"behaviorIr": null` (or omitted) retains Path A behavior unchanged; `"behaviorIr": "<relative-path.json>"` activates Path B zero-translation mode.
- Restrict `atlantis.behavior_ir/1` to a closed, strictly typed, finite-value gameplay vocabulary (bounded integer state variables, schedule-driven actor spawning/movement, periodic entity-anchored emitters, cooldown-gated input/policy actions, spatial trigger boxes mapped to `Atlantis.Engine.TriggerBox`, and observed parity entities) — zero arbitrary scripting, zero dynamic reflection, zero `eval`.

### D2 — Host `BehaviorIrCodec` & `BehaviorIrEngine` Inside Runtime-Safe `Atlantis.Rules.Core`
- Place `BehaviorIrModels.cs`, `BehaviorIrCodec.cs`, and `BehaviorIrEngine.cs` in `src/csharp/Atlantis.Rules.Core/` (already zero-NuGet, runtime-safe, and shared by both `GameLogic` assemblies and authoring tools per ADR 0385 D1).
- Keep `Atlantis.PrototypeBridge.dll` strictly authoring-only and quarantined in `ExperimentWorkspace.ForbiddenPublishedBinaries`; generated Path B `<Name>.GameLogic.csproj` assemblies reference only `Atlantis.Gameplay`, `Atlantis.Engine`, and `Atlantis.Rules.Core`.
- Provide a mirrored zero-dependency pure-TypeScript executor (`examples/threejs_prototypes/shared/behavior_ir_runtime.ts`) implementing identical FP64 tick order and SHA-256 checkpoint hashing.

### D3 — Data-Driven Runtime Execution over C# Code Generation for IR Semantics
- Scaffold thin zero-edit `<Name>Simulation.cs` and `<Name>Module.cs` wrappers that load `gameplay/behavior/behavior_ir.json` and delegate stepping to `BehaviorIrEngine`, rather than emitting bespoke C# codegen templates per IR node.
- Preserve `verify-parity` (`atlantis.parity_trace/1`) as the mandatory equivalence gate proving exact 0-tick alignment between Three.js and native Atlantis execution.

## Consequences

### Positive
- Prototypes authored within `atlantis.behavior_ir/1` migrate from Three.js to native Atlantis Vulkan + .NET 10 in one command (`import-prototype`) with **zero C# lines written or translated**.
- Single data-driven C# executor avoids generator template drift, supports future live IR tuning without recompiling `GameLogic.dll`, and keeps published runtimes free of any authoring/bridge assemblies.
- 100% backward compatible with Path A (`BeaconRelay`) for custom gameplay logic outside the declarative IR.

### Negative / Trade-offs
- Expressiveness of zero-translation prototypes is bounded by `atlantis.behavior_ir/1` until additive IR revisions (e.g. Jolt impulse rules or UI bindings) are specified.
- Dual C# and TS executors must maintain lockstep semantics, mitigated directly by `verify-parity` and `PB-08`–`PB-13` automated tests.

## Alternatives Considered

- **Emit custom generated C# simulation source from `behavior_ir.json`:** Rejected — harder to maintain semantic parity across codegen branches and blocks data-only IR iteration.
- **Embed a JS/TS runtime (QuickJS/Jint/Node) in `Atlantis.Engine`:** Rejected — violates ADR 0362 D2/D5 and zero-NuGet runtime constraints.
