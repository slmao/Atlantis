# Plan 0226: External Timed-Racing Sample, Public SDK Guide & Zero-SDK Ship Validation (M4-7)

- **Spec:** [Spec 0226](../specs/0226-m4-external-timed-racing-validation.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Complete the **M4 Exit Gate (Spec 0226 R1–R3)** with **zero modifications under `src/`**: build standalone second-genre sample `examples/csharp/TimedRacing/` strictly on public SDK APIs, publish `docs/sdk-quickstart.md`, wire `timed-racing-headless` and `timed-racing-live` CTests, execute the relocated Release SDK timed walkthrough + zero-SDK package verification (`VVL_HITS=0`), and log all observed friction items for M5.

## Milestones

1. **M1 — Standalone `TimedRacing` Project, Data-Driven Circuit & Replays (`R1`):**
   - Create `examples/csharp/TimedRacing/` (`atlantis.project.json`, `ASSET_LICENSES.md`, `assets/`, `gameplay/scenes/<circuit-guid>.components.json`, `src/GameLogic/`, `src/Launcher/`, `replays/{complete_lap,reset_and_beat_record}.atlantis-replay.jsonl`) strictly referencing `ATLANTIS_SDK_ROOT/sdk/dotnet/Atlantis.Sdk.props` with zero repo internals.
   - Implement `RaceGateConfig` + `RacerTuningConfig` `[AtlantisComponent]` structs, scene-driven `BoxCollider`/`TriggerBox` track walls & ordered gates (`0 -> 1 -> 2 -> 3 -> Finish`), instant reset, persistent best-lap `ISaveStore` record, 2D HUD/menus, and PCM `.wav` SFX.
2. **M2 — Public SDK Quickstart & Local CTest Replay Gate (`R2`, `R3`):**
   - Author concise `docs/sdk-quickstart.md` covering only public SDK commands and APIs.
   - Wire `timed-racing-headless` and `timed-racing-live` in `tests/csharp/Atlantis.Engine.Tests/{Atlantis.Engine.Tests.csproj,Program.cs}` and `tests/csharp/CMakeLists.txt`.
3. **M3 — Relocated Release SDK Walkthrough, Zero-SDK Ship & Doc Sync (`R3`):**
   - Run Debug `ctest -L csharp` (`csharp: rules` + all 50 C# suites including `timed-racing-headless` & `timed-racing-live`, `VVL_HITS=0`).
   - Run relocated Release SDK walkthrough in `%TEMP%`: timed clean walkthrough (`< 10 min`), data-only `RacerTuningConfig.MaxSpeed` tuning (`buildCached=true` -> faster lap verified), glTF `import-gltf`/`--reimport` + `check --json`, deliberate compile error diagnosis + fix, and `publish` -> delete SDK & source -> zero-SDK `TimedRacing.exe` replay parity (`VVL_HITS=0`).
   - Commit report-only `examples/csharp/TimedRacing/baselines/<machine>/timed_racing.timing.json`, confirm `atlantis_runtime --gate --applies` is `applies:false` and `src/` diff is empty, record the Friction & Gap Log, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `examples/csharp/TimedRacing/**` (new standalone sample + replays + report-only timing baseline)
- `docs/sdk-quickstart.md` (new public SDK quickstart guide)
- `tests/csharp/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj` (modified)
- `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified)
- `tests/csharp/CMakeLists.txt` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to ANY file under `src/` (C++ engine/runtime/rendering/tools/editor AND `src/csharp/`), `shaders/`, `templates/`, `.github/`, `tests/performance/baselines/`, or any NuGet/lock file. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -L csharp` passes 100% (including `csharp: rules`, `timed-racing-headless`, and `timed-racing-live` with `VVL_HITS=0`).
- [ ] Relocated Release SDK walkthrough passes in `< 10 min`: data-only `RacerTuningConfig` tuning (`buildCached=true` + faster lap), glTF import/reimport (`check --json` healthy), compile-error `file:line` diagnosis + recovery, and zero-SDK `TimedRacing.exe` replay parity (`VVL_HITS=0`) after deleting relocated SDK & project source.
- [ ] Zero files under `src/` touched, `atlantis_runtime --gate --applies` confirms `applies:false`, and M4-7 Friction & Gap Log is recorded in the PR.

## Rollback & Definition of Done

Revert the implementation PR commit; strictly additive sample project, public SDK doc, and CTest coverage with zero engine/SDK modifications. See [definition-of-done.md](../process/definition-of-done.md).
