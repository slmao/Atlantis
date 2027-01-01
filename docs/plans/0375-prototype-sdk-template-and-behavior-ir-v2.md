# Plan 0375: Standalone Three.js Prototype SDK, Copyable Template & Behavior IR v2

- **Spec:** [Spec 0375](../specs/0375-prototype-sdk-template-and-behavior-ir-v2.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** Approved by slmao (Spec 0375, Plan 0375, ADR 0405)

## Milestones & Sequencing

`M1` → `M2` → `M3` → `M4`:
1. **M1 (`Spec R2`):** Extend `Atlantis.Rules.Core` (`BehaviorIrModels.cs`, `BehaviorIrCodec.cs`, `BehaviorIrEngine.cs`) with `atlantis.behavior_ir/2` (`enterZone` inverse-OBB segment test, `xorshift64star` PRNG, `actorTypes`, `{tick, sequence}` input stream, `presentation`/`input`, `UpgradeV1ToV2`) while keeping v1 100% intact.
2. **M2 (`Spec R1`):** Build self-contained `templates/threejs_prototype/` (`package.json`, `package-lock.json`, `src/sdk/{define_prototype,behavior_ir_v2,validate,export_bundle}.ts`, sample starter scene/rules, `AI_PROMPT_TEMPLATE.md`) mirroring C# v2 semantics identically.
3. **M3 (`Spec R3`):** Update `Atlantis.PrototypeBridge` (`PrototypeManifestModels.cs`, `PrototypeProjectScaffolder.cs`, `ParityGateVerifier.cs`) to accept v1/v2 IR, optional presentation/input descriptors, and bind v2 inputs in generated `CreateDefaultInputActions()` with zero per-game branches.
4. **M4 (`Spec R4`):** Add `PB-31`–`PB-38` in `Atlantis.PrototypeBridge.Tests` + empty-dir template-to-native end-to-end smoke, run full C#/Python/governance regression, and open PR.

## Files / Modules Touched

- **Docs:** `docs/specs/0375-*.md`, `docs/plans/0375-*.md`, `docs/adr/0405-*.md`, `docs/specs/README.md`.
- **New Template & SDK:** `templates/threejs_prototype/{package.json,package-lock.json,tsconfig.json,index.html,AI_PROMPT_TEMPLATE.md,src/sdk/*.ts,src/main.ts,src/prototype.ts,src/cli_*.ts,gameplay/**}`.
- **Modified C# & Tests:** `src/csharp/Atlantis.Rules.Core/{BehaviorIrModels,BehaviorIrCodec,BehaviorIrEngine}.cs`, `src/csharp/Atlantis.PrototypeBridge/{PrototypeManifestModels,PrototypeProjectScaffolder,ParityGateVerifier}.cs`, `tests/csharp/Atlantis.PrototypeBridge.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`.

## Verification Checklist

- [x] Empty-dir template flow: copy `templates/threejs_prototype/` to two distinct temp paths → `npm ci`, `typecheck`, `validate`, `export-bundle` (12 byte-identical files) → `import-prototype` → `dotnet build` → `verify-parity --strict` PASS (`4/4` policies, `0` divergent ticks).
- [x] Unit & parity suites: `PB-01..PB-38` (Release & Debug), `Rules` (31/31), `Experiment` (EX-01..07), `Playtest` (76/76), `WebExport` (133/133), `self_test.py --fast-ci`, `ablation_self_test.py`.
- [x] Governance: `check_csharp_rules.cmake`, `check_editor_app_packages.cmake`, `--gate --applies` (`false`), `git diff --check`, Markdown links (`0` broken); Linux CI verified on PR.

## Rollback & Definition of Done

Revert PR cleanly (zero C++/shader/C ABI/NuGet edits; v1 IR and `BeaconRelay`/`PulseCorridor` remain unchanged). Follows [definition-of-done.md](../process/definition-of-done.md).
