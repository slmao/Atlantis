# ADR 0399: Three.js Prototype Bundle Contract, Managed Native Bridge & Multi-Policy Parity Gate

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by human reviewer (slmao, 2027-01-01) alongside Spec 0367 and Plan 0367
- **Related Spec:** [Spec 0367](../specs/0367-threejs-prototype-to-atlantis-native-bridge-and-parity-gate.md)

## Context

Rapid gameplay prototyping in Three.js benefits from browser immediacy, while production shipping in Atlantis requires Vulkan RenderGraph rendering, zero-alloc .NET 10 ECS (`Atlantis.Engine`), and deterministic protection/playtest/review workflows (`P0–P2`). Arbitrary Three.js source files cannot be losslessly transpiled into native ECS, yet assets (glTF 2.0), scene hierarchies, entity GUID bindings, `Atlantis.Rules.Core` schedules/protection policies, and project scaffolds are purely declarative data. We need an explicit architectural boundary for **Path A** (automated asset/rule/scaffold migration + AI-assisted pure-logic porting gated by deterministic parity) that cleanly accommodates a future **Path B** (declarative cross-engine behavior IR) without rewriting the ingestion layer or polluting runtime assemblies.

## Decision

### D1 — Standardize `atlantis.threejs_prototype/1` & `atlantis.parity_trace/1` as the Cross-Engine Handoff Boundary
- Require Three.js prototypes targeting Atlantis migration to separate pure-logic fixed-step simulation (`simulation.ts`) from Three.js rendering, package assets as Khronos-valid glTF 2.0, express schedules/protection via `Atlantis.Rules.Core` (`atlantis.rules.schedule/1`, `atlantis.rules.protection/1`), and export multi-policy golden traces (`atlantis.parity_trace/1`).
- Reserve an optional `"behaviorIr": null` field in `atlantis.threejs_prototype/1` (rejected fail-closed if non-null in Path A) so Path B can introduce declarative physics/input/state-machine/UI IR additively on top of the exact same importer and parity gate.

### D2 — Isolate Bridge Tooling in a Zero-NuGet Authoring Library (`Atlantis.PrototypeBridge`)
- Create `src/csharp/Atlantis.PrototypeBridge/` (depending only on `Atlantis.Gameplay`, `Atlantis.Rules.Core`, `Atlantis.Experiment.Authoring`, and `Atlantis.WebExport.Authoring`; zero `Atlantis.Engine` or NuGet dependencies) and expose `import-prototype` and `verify-parity` through `Atlantis.Experiment.Cli`.
- Add `Atlantis.PrototypeBridge.dll` to `ExperimentWorkspace.ForbiddenPublishedBinaries`; scaffolded native game projects (`GameLogic.csproj`) may reference only `Atlantis.Gameplay`, `Atlantis.Engine`, and `Atlantis.Rules.Core`.
- Support dual glTF ingestion: delegate to native `atlantis_gltf_importer` when provided, and reuse `Atlantis.WebExport.Authoring`'s pure-managed glTF codecs for GPU/native-free deterministic C# testing and lightweight scene scaffolding.

### D3 — Enforce Deterministic Multi-Policy Equivalence (`verify-parity`) Before Native Promotion
- Treat Three.js golden traces as the acceptance oracle for AI-ported C# gameplay logic: `verify-parity` requires exact policy coverage, provenance digest matching, exact integer counters, position tolerance (`--epsilon`), and matching SHA-256 checkpoint/final digests, pinpointing the first divergent `(policy, tick, field)` on failure.

## Consequences

### Positive
- Automates 100% of mechanical migration (glTF assets, hierarchy/GUIDs, rules/protection, `atlantis.project.json`, `GameLogic` scaffold, and parity harness) with zero C++ engine or NuGet changes.
- Eliminates silent logic drift during TS → C# porting via objective multi-policy tick-level verification.
- Migrated projects immediately inherit Atlantis's native Vulkan runtime and entire P0–P2 AI authoring, playtest, review, and publishing stack, while preserving a clean upgrade path to Path B.

### Negative / Trade-offs
- Prototypes must follow the constrained contract (pure-logic `simulation.ts`, glTF 2.0, `Atlantis.Rules.Core` schemas) rather than arbitrary monolithic Three.js scripts.
- Custom gameplay logic still requires AI/human porting from TS to C# until Path B's declarative behavior IR ships.

## Alternatives Considered

- **Embed a JS/TS engine or build an arbitrary Three.js-to-C# transpiler:** Rejected — contradicts ADR 0362 D2/D5, introduces heavy runtime/compiler coupling, and cannot guarantee zero-alloc native ECS performance.
- **Jump straight to Path B (full Physics/UI/Behavior IR) without Path A:** Rejected — over-specifies an unproven cross-engine DSL before validating asset/scene/rule ingestion and multi-policy parity on a real Three.js-first prototype.
