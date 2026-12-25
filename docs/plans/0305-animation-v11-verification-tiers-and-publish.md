# Plan 0305: Animation V1.1 Batch 3 — Four-Tier Verification Evidence, Release Check, `atlantis_project` Publish Integration & Version-Matched Debug Reports

- **Spec:** [Spec 0305](../specs/0305-animation-v11-verification-tiers-and-publish.md)
- **ADR:** [ADR 0339](../adr/0339-four-tier-animation-verification-and-project-publish-integration.md)
- **Status:** Approved
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Author:** AI Agent (directed by slmao)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Deliver four-tier verification provenance, strict release checks with `atlantis.anim_dependencies/1`, `atlantis_project` `check`/`build`/`run`/`test`/`publish` animation packaging (Windows & Android) with authoring-binary isolation, and version-matched Editor Debug report imports.

## Tasks & Sequencing

1. **M1 — Four-Tier Verification Model, Strict Leak Gate, Unsupported Script Diagnostics & `atlantis.anim_dependencies/1` (`Atlantis.Animation.Authoring`):**
   - Extend `AnimationVerificationReport.cs` (`AnimVerificationTier`, `AnimVerificationDivergence`, provenance fields, separated `AllowUnmeasuredPose` vs `RequireZeroOutOfMaskDelta`, strict `AssetPose`/`IsolatedPublish` asset/binding/mask/track validation).
   - Diagnose unsupported `AnimInputActionKind` values (`SetActive` / out-of-range) in `AnimationControllerSimulator.cs` (and `AnimationInputScript.cs` if needed).
   - Emit `anim_dependencies.json` (`atlantis.anim_dependencies/1`) and deterministic `DependencyDigest` from `AnimationControllerCompiler.cs` (`BuildPackage`) / `AnimationControllerAssets.cs`.
2. **M2 — `Atlantis.Animation.Cli` `release-check`, `--tier`, `(SourceGuid, ClipId)` Replay & Isolated Package Check (`Atlantis.Animation.Cli`):**
   - Upgrade `EnginePackageReplayRunner.cs` to pass `(ClipId, SourceGuid)`, diagnose unsupported script actions, support `allowSyntheticFallback`, and verify isolated package directories (`ReplayIsolatedPackage`).
   - Add `release-check` command and `--tier logic|replay|asset-pose|release` / `--isolated-package` flags to `src/csharp/Atlantis.Animation.Cli/Program.cs`.
3. **M3 — `sdk.tools.animTool`, SDK Staging & `atlantis_project` `check`/`build`/`run`/`test`/`publish` Integration (C++ + CMake):**
   - Add optional `tools.animTool` to `sdk_manifest.h/.cpp` and stage `sdk/dotnet/anim_tool/` in `cmake/AtlantisDistribution.cmake` & `cmake/stage_windows_sdk.cmake`.
   - Integrate `hasProjectAnimationAssets`, `computeAnimCacheStamp`, `isAnimCacheFresh`, `runAnimCliCheck`, `runAnimCliBuildPackage`, and `runAnimCliReleaseCheck` into `project_cli.h/.cpp` across `check`, `build`, `run`, `test`, and Windows/Android `publish`, enforcing zero `Atlantis.Animation.Authoring*` / `Atlantis.Animation.Cli*` binaries in published output.
4. **M4 — Version- & Provenance-Matched Debug Report Import (`Atlantis.Editor.Model`):**
   - Update `AnimationControllerWorkspaceModel.cs` with `AnimDebugReportMatchStatus`, `ReportMatchStatus`, `ReportMismatchSummary`, `IsHistoricalReadOnlyReport`, provenance matching in `ImportVerificationReport` / `EnterPlaytestObservation`, and configurable `RunLocalVerification`.
5. **M5 — Tests & Full Verification:**
   - Add C# tests in `tests/csharp/Atlantis.Animation.Tests/Program.cs` (four-tier evidence, missing track/library/binding/mask failures vs. pure logic pass, `--allow-unmeasured-pose` still failing measured leak, unsupported `SetActive` diagnostic, isolated moved-project publish replay).
   - Add Editor model tests in `src/editor_app/tests/Atlantis.Editor.Tests/` (matched vs. mismatched document/version/dependency report import).
   - Add C++ tests in `tests/tools/project_model/project_model_tests.cpp` (`tools.animTool`) and `tests/tools/project_cli/project_cli_tests.cpp` (`computeAnimCacheStamp`, `isAnimCacheFresh`, `IterationTimingReport` anim fields, authoring-binary check).
   - Build & run all C++ and C# test suites + policy checks cleanly.

## Files Touched

- `src/csharp/Atlantis.Animation.Authoring/AnimationVerificationReport.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerSimulator.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerAssets.cs`
- `src/csharp/Atlantis.Animation.Authoring/AnimationControllerCompiler.cs`
- `src/csharp/Atlantis.Animation.Cli/EnginePackageReplayRunner.cs`
- `src/csharp/Atlantis.Animation.Cli/Program.cs`
- `src/editor_app/Atlantis.Editor.Model/AnimationEditor/AnimationControllerWorkspaceModel.cs`
- `src/tools/project_model/include/atlantis/tools/project_model/sdk_manifest.h`
- `src/tools/project_model/src/sdk_manifest.cpp`
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`
- `src/tools/project_cli/src/project_cli.cpp`
- `cmake/AtlantisDistribution.cmake`
- `cmake/stage_windows_sdk.cmake`
- `tests/csharp/Atlantis.Animation.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/AnimationEditorTests.cs` (or existing animation editor test file)
- `tests/tools/project_model/project_model_tests.cpp`
- `tests/tools/project_cli/project_cli_tests.cpp`
- `docs/specs/0305-animation-v11-verification-tiers-and-publish.md`, `docs/adr/0339-four-tier-animation-verification-and-project-publish-integration.md`, `docs/plans/0305-animation-v11-verification-tiers-and-publish.md`, `docs/specs/README.md`

## Verification Checklist

- [x] C++ Release build (`atlantis_project_model_tests`, `atlantis_project_cli_tests`, `atlantis_project`) succeeds via `-- /m:1 /nr:false` with 0 errors.
- [x] C++ tests pass (`atlantis_project_model_tests`: 204/204, `atlantis_project_cli_tests`: 291/291).
- [x] C# Release out-of-tree build (`Atlantis.Animation.Cli`, `Atlantis.Animation.Tests`, `Atlantis.Editor.Tests`) succeeds with 0 warnings, 0 errors, and 0 stray `bin`/`obj`.
- [x] `Atlantis.Animation.Tests all --cli-dll ...`, `Atlantis.Editor.Tests --repo` (1870/1870), `csharp: rules`, `editor_app: package policy` (+ negative cases), and `git diff --check` pass cleanly.

## Rollback & Definition of Done

Revert the PR commit(s); `.askin`/`.aanim` v1 formats, C ABI `v1.21`, shaders, `Atlantis.Engine` dependencies, and NuGet packages are untouched. See [definition-of-done.md](../process/definition-of-done.md).
