# Plan 0394: Behavior IR v3 (`gridAction`) & Path B Host Presentation Pipeline

- **Spec:** [Spec 0394](../specs/0394-behavior-ir-v3-grid-action-and-host-presentation.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved (2027-01-02; Option A — 3 sequential PRs `M1 -> M2 -> M3`, procedural VFX/Audio presets approved)

## Objective

Implement **Spec 0394 / ADR 0417** across three sequential PR milestones (`M1 → M2 → M3`), delivering dual-engine `atlantis.behavior_ir/3` (`gridAction`), full Path B host presentation/VFX/Audio/HUD/assertions, `O1–O5` zero-alloc optimization, SDK/Skill sync, and the 21×13 `Tidegate` reference prototype.

## Milestones / Task Breakdown

1. **M1 (PR 1) — Dual-Engine `gridAction` Kernel, Multi-Key Input & Assertions (`Spec R1–R5, R7`):**
   - Add `GridActionModels.cs`, `GridActionValidator.cs`, `GridActionDistanceField.cs`, `GridActionEngine.cs` in `Atlantis.Rules.Core`; extend `BehaviorIrModels.cs`, `BehaviorIrCodec.cs`, `BehaviorIrEngine.cs` for `v3` parsing/dispatch + additive `BehaviorInputEvent.Phase` + `ruleAssertions` (leaving `v1`/`v2` untouched).
   - Add pure-TS mirror `templates/threejs_prototype/src/sdk/grid_action_v3.ts` and integrate with `behavior_ir_v2.ts` / `define_prototype.ts` (`buildGridSceneNodes`, `v3` validation & export).
   - Add `RC-08..RC-16` unit & cross-runtime TS ↔ C# 0-tick parity tests in `Atlantis.Rules.Tests` (and TS test script) covering every required edge case.
2. **M2 (PR 2) — Path B v3 Host Presentation, VFX/Audio, HUD & Replay/Assertion Bridge (`Spec R6, R7`):**
   - Add `BehaviorIrV3Scaffolder.cs` in `Atlantis.PrototypeBridge`; wire `PrototypeProjectScaffolder.cs` (v3 dispatch, arrow/`Escape` key mapping, `touchStick`, deterministic `preset:*` `.avfx`/PCM `.wav` staging into `runtimeData`), `PrototypeManifestModels.cs`, and `ParityGateVerifier.cs` (additive `parity_trace/2` fields + multi-key `inputStream` strict parity).
   - Wire generated v3 Launcher `--trace-json` / `--fail-on-assertion` to `GameHostOptions` and `context.Trace.AssertRule`; implement pooled 4-way yaw/recoil/blink/beacon sync, dynamic wall `SetActive`, `World.SetEntityEmissive`, `PresentationEvent` queue → `context.Vfx`/`Audio`, and declarative HUD/overlays.
   - Add `PB-69..PB-74` tests in `Atlantis.PrototypeBridge.Tests`.
3. **M3 (PR 3) — `O1–O5` Optimization, Skill Sync & `Tidegate` 21×13 Reference (`Spec R7`):**
   - Enable `O1` zero-alloc compact flat-struct kernel (`0 B/tick` steady-state) in `GridActionEngine.cs` and adapt `OptimizationAnalyzer.cs` / `OptimizationPipeline.cs` for `v3` event-driven termination & multi-key `inputStreams`.
   - Sync `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md` and `.agents/skills/atlantis-threejs-prototype/SKILL.md`.
   - Add 21×13 reference scenario `examples/threejs_prototypes/Tidegate/` (3 waves, multi-entry, single/double breach, shallow-canal & heavy-tank workload, 2 tactical replays) and generated `examples/csharp/Tidegate/`, verifying strict TS ↔ C# 0-tick parity, `O1` `0 B/tick`, live headless Vulkan `VVL = 0`, `--trace-json --fail-on-assertion`, and 10× clean restarts.

## Files / Modules Touched (expected)

- **M1:** `docs/specs/0394-...md`, `docs/plans/0394-...md`, `docs/adr/0417-...md`, `docs/specs/README.md`, `src/csharp/Atlantis.Rules.Core/{BehaviorIrModels.cs,BehaviorIrCodec.cs,BehaviorIrEngine.cs,GridActionModels.cs,GridActionValidator.cs,GridActionDistanceField.cs,GridActionEngine.cs}`, `templates/threejs_prototype/src/sdk/{grid_action_v3.ts,behavior_ir_v2.ts,define_prototype.ts}`, `tests/csharp/Atlantis.Rules.Tests/Program.cs`.
- **M2:** `src/csharp/Atlantis.PrototypeBridge/{PrototypeManifestModels.cs,ParityGateVerifier.cs,PrototypeProjectScaffolder.cs,BehaviorIrV3Scaffolder.cs}`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`.
- **M3:** `src/csharp/Atlantis.Rules.Core/GridActionEngine.cs`, `src/csharp/Atlantis.PrototypeBridge/Optimization/{OptimizationAnalyzer.cs,OptimizationPipeline.cs}`, `templates/threejs_prototype/AI_PROMPT_TEMPLATE.md`, `.agents/skills/atlantis-threejs-prototype/SKILL.md`, `examples/threejs_prototypes/Tidegate/`, `examples/csharp/Tidegate/`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`.
- **Explicitly untouched:** native C++ `src/`, `shaders/`, `src/csharp/Atlantis.Engine/`, `NuGet.config`, `benchmarks/prototype_bridge/p3_config.json`, `BeaconRelay`/`PulseCorridor`/`HarborRush`.

## Sequencing & Dependencies

`M1` (dual-engine deterministic contract) → `M2` (host presentation & trace assertions consuming M1 events/assertions) → `M3` (`O1–O5` optimization, Skill sync & `Tidegate` end-to-end validation).

## Verification Checklist

- [x] **M1:** `Atlantis.Rules.Tests` (`RC-01..RC-16`) + `Atlantis.PrototypeBridge.Tests` (`PB-01..PB-68`) + `templates/threejs_prototype` `tsc` + Node TS↔C# `0-tick` multi-key parity pass 100%; all required edge cases verified.
- [x] **M2:** `PB-69..PB-74` pass (dynamic wall `SetActive`, `SetEntityEmissive`, `HeadlessVfx`/`HeadlessAudio` catch-up drain, declarative HUD, `--trace-json`/`--fail-on-assertion`, strict multi-key parity).
- [x] **M3:** `Tidegate` 21×13 dual-replay TS↔C# `0-tick` strict parity, `O1` `0 B/tick` steady-state, `optimize-verify` PASS, live headless Vulkan `VVL = 0`, 10× clean restarts.
- [x] **Governance:** `BROKEN_LINKS = 0`, `git diff --check` clean, zero C++/Shader/C ABI/`Atlantis.Engine`/`NuGet.config` edits, `Atlantis.Rules.Core` zero-NuGet/zero-`unsafe`/zero-P/Invoke.

## Rollback Plan

Revert M3/M2/M1 PRs cleanly; all `v3` logic is additive and isolated behind `version == 3 && mode == "gridAction"`.

## Definition of Done

Follows [definition-of-done.md](../process/definition-of-done.md); no native performance-gate applicability (pure managed C#/TS/docs).
