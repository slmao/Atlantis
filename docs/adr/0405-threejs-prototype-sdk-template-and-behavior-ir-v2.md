# ADR 0405: Standalone Three.js Prototype SDK, Copyable Template & Behavior IR v2

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** slmao
- **Acceptance:** Accepted by slmao alongside Spec 0375 and Plan 0375
- **Related Spec:** [Spec 0375](../specs/0375-prototype-sdk-template-and-behavior-ir-v2.md)
- **Extends:** [ADR 0400](0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md), [ADR 0403](0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md)

## Context

`PulseCorridor` proved zero-translation migration via `atlantis.behavior_ir/1`, but authoring new prototypes (such as 1,000-unit `HarborRush`) still required copying internal repo scripts, lacked a reusable SDK/validator/exporter template, and needed trigger-zone settlement (`enterZone`), deterministic PRNG, multi-archetype actors, and discrete input/presentation descriptors.

## Decision

- **D1 — Self-Contained Copyable Template (`templates/threejs_prototype/`):** Ship a zero-repo-coupling Three.js prototype template with typed `definePrototype()`, static `.validate()`, decoupled browser `.play()` vs offline `.exportBundle(outDir)` (path-independent deterministic output + `export_report.json`), and `AI_PROMPT_TEMPLATE.md`.
- **D2 — Strictly Additive `atlantis.behavior_ir/2`:** Preserve v1 parsing/execution intact and add `UpgradeV1ToV2()`. v2 adds explicit `goalX`/`enterZone` trigger rules (inverse-world-matrix local OBB, inclusive continuous segment test, singular-transform refusal `[BIR_SINGULAR_TRANSFORM]`, `(priority DESC, zoneId ASC)` tie-break, `oneShot` single-count), `xorshift64star` PRNG, `actorTypes`, canonical `{tick, sequence, actionId, value}` input streams, fixed per-tick event commit order, and declarative `presentation`/`input` descriptors (non-Turing-complete; arbitrary scripts and `ShaderMaterial` rejected fail-closed).
- **D3 — Generic Bridge Consumption:** `Atlantis.Rules.Core` and `Atlantis.PrototypeBridge` consume v1/v2 IR and optional `presentation`/`input` data generically without per-game codegen or C++/C ABI changes.

## Consequences

- **Positive:** Designers and AI agents author/validate/export new Three.js prototypes from an isolated template folder and migrate zero-edit to Atlantis; unblocks `HarborRush` (M3) without engine forks.
- **Trade-offs:** Dual-runtime maintenance between C# (`BehaviorIrEngine`) and TS (`behavior_ir_v2.ts`), mitigated by mirrored lockstep tests (`PB-31`–`PB-38`).

## Alternatives Considered

- *Monorepo-only workspace package referencing `examples/threejs_prototypes/shared`:* rejected (breaks standalone copy-to-empty-directory workflow).
- *Mutating `atlantis.behavior_ir/1` in place for `enterZone` and PRNG:* rejected (breaks v1 immutability and existing `PulseCorridor` fixtures).
- *Embedding JS expressions inside IR rules:* rejected (violates deterministic cross-engine safety and static analysis).
