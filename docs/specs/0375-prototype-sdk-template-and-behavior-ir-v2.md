# Spec 0375: Standalone Three.js Prototype SDK, Copyable Template & Behavior IR v2

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2027-01-01
- **Related Plan(s):** [Plan 0375](../plans/0375-prototype-sdk-template-and-behavior-ir-v2.md)
- **Approval:** Approved by slmao (joint review of Spec 0375, Plan 0375, ADR 0405)
- **Related ADR(s):** [ADR 0405](../adr/0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md) (Accepted; extends [ADR 0400](../adr/0400-declarative-behavior-ir-shared-runtime-and-zero-translation-bridge.md) & [ADR 0403](../adr/0403-shared-runtime-data-packaging-multi-primitive-ingest-and-parity-trace-v2.md))

## Summary

Deliver **BR-P1A**: (1) a self-contained, copyable Three.js prototype template (`templates/threejs_prototype/`) with a typed `definePrototype()` SDK, static validator, decoupled browser `play()` vs offline `exportBundle()`, and AI authoring prompt template; and (2) backward-compatible `atlantis.behavior_ir/2` adding explicit `goalX`/`enterZone` segment-OBB triggers, deterministic PRNG, multi-archetype actors, canonical discrete input streams, and manifest-backed presentation/input mappings consumed generically by `Atlantis.PrototypeBridge`.

## Non-Goals

- Implementing the 1,000-unit `HarborRush` showcase (M3 / BR-P1B), auto-optimization `O1–O5` (M4 / BR-P2), or real-device A/B benchmarks (M5 / BR-P3).
- Translating arbitrary `ShaderMaterial`, custom JS/TS script expressions, or unapproved engine subsystems (unsupported features must be listed in `export_report.json` or rejected fail-closed).
- Any edits to C++ `src/`, `shaders/`, C ABI, `src/editor_app/`, or `NuGet.config`.

## Requirements

- **R1 — Self-Contained Three.js Prototype SDK & Template (`ADR 0405 D1`):**
  - Create `templates/threejs_prototype/` with zero parent-repo relative imports so copying to any empty directory runs `npm ci && npm run typecheck && npm run validate && npm run export-bundle` end-to-end.
  - Expose typed `definePrototype({ name, tickRateHz, totalTicks, ... })` with `.bind(nodeName, object3D, { entityGuid, role })`, `.useRules({ schedule, protection, behavior, presentation?, input? })`, `.play({ renderer, scene, camera })` (fixed-step browser loop), `.validate()` (static schema/range/binding/unsupported-feature diagnostics), and `.exportBundle(outDir)` (deterministic normalized output invariant to absolute `outDir`, emitting manifest, glTF, rules, IR, optional presentation/input, v2 golden traces, and `export_report.json`).
  - Include `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md` locking allowed APIs, forbidden patterns, output layout, acceptance commands, and diagnostic format.
- **R2 — Declarative `atlantis.behavior_ir/2` Dual Runtime (`ADR 0405 D2`):**
  - Preserve `atlantis.behavior_ir/1` decoding/execution unchanged (`BeaconRelay` & `PulseCorridor` unaffected) and provide a deterministic `UpgradeV1ToV2()` converter.
  - Support explicit breach/trigger mode (`goalX` or `enterZone` with `zoneId`, local OBB, `layerMask`, `oneShot`, `priority`): evaluate in local zone space via inverse 4×4 world matrix, reject singular transforms (`[BIR_SINGULAR_TRANSFORM]`), use inclusive continuous segment-vs-OBB intersection (`prev -> next`), break overlapping ties by `(priority DESC, zoneId ASC)`, and never double-count a triggered event.
  - Support optional deterministic PRNG (`xorshift64star`, explicit safe-integer seed; wall-clock/FPS/`Math.random` forbidden), multi-archetype `actorTypes`, canonical `{ tick, sequence, actionId, value }` input streams, and canonical per-tick commit order (`Spawn → Input/Action → Emitters → Kill → Move & Goal/Zone → Win/Loss → Digest`).
  - Support optional declarative `presentation` (archetype → mesh/material slot, HUD bindings, hit VFX/audio IDs) and `input` (keyboard/pointer/touch → `actionId`) descriptors without silent dropping of required unsupported features.
- **R3 — Generic `Atlantis.PrototypeBridge` Consumption (`ADR 0405 D3`):**
  - `BehaviorIrCodec`/`BehaviorIrEngine` (`Atlantis.Rules.Core`) and `PrototypeProjectScaffolder` (`Atlantis.PrototypeBridge`) consume v1 and v2 IR generically (zero per-game branches), stage optional `presentation`/`input` via `runtimeData`, persist `TriggerBox` sidecars, and bind v2 `input` actions in generated `CreateDefaultInputActions()`.
- **R4 — Verification:**
  - Copy `templates/threejs_prototype/` to a clean temp directory outside the repo, execute `npm ci → typecheck → validate → export-bundle → import-prototype → dotnet build → verify-parity --strict`, and verify byte-identical normalized bundles across two distinct absolute paths.
  - Add `PB-31`–`PB-38` covering v2 codec/bounds/upgrade, continuous segment-vs-OBB `enterZone` (fast tunneling, inclusive boundary, overlapping priority tie-break, `oneShot` no-double-count, singular matrix refusal), deterministic `xorshift64star` PRNG, canonical `{tick, sequence}` input streams, same-tick kill+breach+zone edge cases, unsupported-feature reporting, and v1 backward compatibility.

## Architectural Impact

**Yes** — see [ADR 0405](../adr/0405-threejs-prototype-sdk-template-and-behavior-ir-v2.md) (Accepted).
