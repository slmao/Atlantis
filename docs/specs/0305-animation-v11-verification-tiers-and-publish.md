# Spec 0305: Animation V1.1 Batch 3 — Four-Tier Verification Evidence, Release Check, `atlantis_project` Publish Integration & Version-Matched Debug Reports

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-25
- **Approved:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related Plan(s):** [Plan 0305](../plans/0305-animation-v11-verification-tiers-and-publish.md)
- **Related ADR(s):** [ADR 0339](../adr/0339-four-tier-animation-verification-and-project-publish-integration.md) (Accepted; extends ADR 0286, ADR 0314, ADR 0322, ADR 0335, ADR 0338)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Separate animation verification into four explicit evidence tiers (**LogicSimulation**, **PackageReplay**, **AssetPose**, **IsolatedPublish**), add an explicit `Atlantis.Animation.Cli` release-check mode with deterministic dependency manifests (`atlantis.anim_dependencies/1`), integrate animation checking, incremental packaging (`cooked/anim_package`), and Windows/Android publishing (with authoring-binary boundary enforcement) into `atlantis_project`, fix the `--allow-unmeasured-pose` measured-leak bypass and silent unsupported script actions, and guard Editor Debug report imports against document/version/dependency mismatch.

## Goals & Non-Goals

- **Goals:**
  - Make every `atlantis.anim_verification_report/1` explicitly declare `requestedTier`, `achievedTier`, `scriptId`, `scriptSchemaVersion`, `fixedDeltaSeconds`, `dependencyDigest`, `firstDivergence`, and per-character provenance (`controllerSemanticHash`, `controllerRevision`, `syntheticClipFallbackUsed`).
  - Strictly separate missing pose evidence (`AllowUnmeasuredPose`) from measured mask/pose errors (`RequireZeroOutOfMaskDelta`), and diagnose unsupported script actions (`AnimInputActionKind.SetActive` or unknown enum values) instead of silently ignoring them.
  - Provide explicit CLI `release-check` and `--tier logic|replay|asset-pose|release` modes: pure logic tests continue working without art assets, while `asset-pose`/`release` forbids synthetic `1.0 s` clip fallback and fails with exact object ID + remediation suggestion whenever tracks (`.aanim`), libraries (`.animlib.json`), bindings (`.animbinding.json`), or mask dependencies are missing or broken.
  - Emit `anim_dependencies.json` (`atlantis.anim_dependencies/1`) alongside `anim_package.manifest.json`, wire optional `sdk.tools.animTool` into `sdk_manifest.json` + `atlantis_project` (`check`, `build`, `run`, `test`, Windows & Android `publish`), enforce zero `Atlantis.Animation.Authoring`/`Cli` binaries in published output, and verify isolated published packages load/run cleanly after moving or deleting the source project directory.
  - Match imported reports in `AnimationControllerWorkspaceModel` by `(DocumentId, Character/Entity, ControllerSemanticHash, DependencyDigest)`, falling back to a read-only historical snapshot banner on mismatch so stale failures are never highlighted onto a different or edited same-name graph.
- **Non-Goals:**
  - Zero changes to `.askin`/`.aanim` v1 binary formats, Vulkan shaders, RHI/RenderGraph, C ABI `v1.21`, or NuGet packages (`allowed_packages.txt` untouched).
  - Studio graph editing expansion (Batch 4), native socket/skin pose-cache unification (Batch 5), and real skinned `RuinsAdventure` art/sample integration (Batch 6) remain in their own Specs.

## Requirements

1. **R1 (Four-Tier Verification Model, Unmeasured-vs-Measured Separation & Script Action Validation):**
   - Define `AnimVerificationTier` (`LogicSimulation`, `PackageReplay`, `AssetPose`, `IsolatedPublish`) and `AnimVerificationDivergence`.
   - Extend `AnimVerificationReport` and `AnimBatchCharacterVerification` additively with tier, script metadata, `dependencyDigest`, `firstDivergence`, `controllerSemanticHash`, `controllerRevision`, and `syntheticClipFallbackUsed`.
   - Separate `AnimBatchVerifyOptions.AllowUnmeasuredPose` from `RequireZeroOutOfMaskDelta`: allowing unmeasured poses must never waive a measured `outOfMaskMaxDelta > 1e-6f` failure.
   - Diagnose unsupported `AnimInputActionKind` values (including `SetActive` in pure controller simulation/replay and invalid enum values) as blocking `ValidationFailed` diagnostics (`field = "script.action"`) in both `AnimationControllerSimulator` and `EnginePackageReplayRunner`.
2. **R2 (Explicit CLI `release-check`, Strict Asset Evidence & Dependency Manifest):**
   - Upgrade `EnginePackageReplayRunner` to pass `(ClipId, SourceGuid)` to `HeadlessAnimationView.RegisterClip` and accept `allowSyntheticFallback`: when `false` (`AssetPose`/`IsolatedPublish`), missing libraries, missing clips, missing `.aanim` tracks, or missing bindings fail immediately with exact object ID and fix guidance.
   - Emit `anim_dependencies.json` (`atlantis.anim_dependencies/1`) in `AnimationControllerCompiler.BuildPackage` recording controller semantic hashes, bindings, required `(SourceGuid, ClipId, ArtifactPath, SkeletonSignature)`, clip metadata digests, and overall `dependencyDigest`.
   - Add `release-check` (and `--tier logic|replay|asset-pose|release`, `--isolated-package <pkgDir>`) to `Atlantis.Animation.Cli`; keep existing `batch-verify` flags backward-compatible while enforcing `AllowUnmeasuredPose` without bypassing measured leaks.
3. **R3 (`sdk.tools.animTool` & `atlantis_project` `check`/`build`/`run`/`test`/`publish` Integration):**
   - Add optional `tools.animTool` to `SdkToolsPaths` (`sdk_manifest.h/.cpp`) and stage `Atlantis.Animation.Cli` + deps into isolated `sdk/dotnet/anim_tool/` in `cmake/AtlantisDistribution.cmake` & `cmake/stage_windows_sdk.cmake` (mirroring `uiTool` / ADR 0286).
   - Integrate `animTool` into `atlantis_project`:
     - `check`: validate project animation documents when present and emit `animHealthy` & `animDiagnostics` in `--json`.
     - `build` / `run` / `test`: incrementally package `cooked/anim_package/` with `.atlantis_anim_stamp` cache invalidation (recording `animMs` / `animCached` in `IterationTimingReport`).
     - `publish` (Windows & Android): build fresh `cooked/anim_package/` into the isolated publish bundle (`cooked/anim_package`), run isolated package verification, record `"animPackage"` in `package_manifest.json` when present, and reject any `Atlantis.Animation.Authoring*` or `Atlantis.Animation.Cli*` file in published output.
4. **R4 (Version- & Provenance-Matched Debug Report Import in `Atlantis.Editor.Model`):**
   - Add `AnimDebugReportMatchStatus` (`Matched`, `DocumentMismatch`, `VersionMismatch`, `DependencyMismatch`), `ReportMatchStatus`, `ReportMismatchSummary`, and `IsHistoricalReadOnlyReport` to `AnimationControllerWorkspaceModel`.
   - `ImportVerificationReport` / `EnterPlaytestObservation` checks `(DocumentId, Character/Entity, ControllerSemanticHash, DependencyDigest)` against the open controller: mismatches enter a read-only historical report state without mapping/highlighting stale ticks onto the live local graph.
   - `RunLocalVerification` populates full provenance (`ControllerSemanticHash`, `DependencyDigest`, `VerificationTier`) and supports optional tick count override while preserving the 30-tick default.

## Architectural Impact

**Yes** — introduces the formal four-tier verification contract & `atlantis.anim_dependencies/1` manifest, adds optional `sdk.tools.animTool` to `sdk_manifest.json`, and integrates animation validation/packaging/boundary enforcement into `atlantis_project`; recorded in [ADR 0339](../adr/0339-four-tier-animation-verification-and-project-publish-integration.md). Zero changes to `Atlantis.Engine` dependencies, C ABI, shaders, or NuGet packages.

## Verification Plan

1. **C# Tests (`Atlantis.Animation.Tests`):**
   - Deleting `.aanim` tracks, `.animlib.json`, `.animbinding.json`, or bone-mask dependencies each fails `release-check` / `AssetPose` with exact object ID & remediation suggestion, while pure `LogicSimulation` tests still pass.
   - `--allow-unmeasured-pose` allows unmeasured pure-logic checks yet still **fails** when pose IS measured and `outOfMaskMaxDelta > 1e-6f`.
   - Unsupported script action (`SetActive` / invalid enum) fails with structured `script.action` diagnostic.
   - Isolated publish package copied outside the source project directory (with source directory deleted/moved) passes `Atlantis.Animation.Cli release-check --isolated-package` and `AnimationGraphLoader` runtime replay cleanly.
2. **Editor Model Tests (`Atlantis.Editor.Tests`):**
   - Importing a report with matching `(DocumentId, SemanticHash, DependencyDigest)` jumps to the exact failing state/transition/tick; importing a report from a different document or stale semantic hash marks `IsHistoricalReadOnlyReport = true` with `VersionMismatch`/`DocumentMismatch` and does not mis-highlight live graph nodes.
3. **C++ Tool Tests (`atlantis_project_model_tests`, `atlantis_project_cli_tests`):**
   - `sdk_manifest` parses & validates optional `tools.animTool`.
   - `computeAnimCacheStamp` / `isAnimCacheFresh` / `IterationTimingReport` (`animMs`, `animCached`), `atlantis_project check` (`animHealthy`), and publish authoring-binary boundary enforcement.
4. **Policy & Regression Checks:** `Atlantis.Animation.Tests all`, `Atlantis.Editor.Tests --repo`, `csharp: rules`, `editor_app: package policy`, `git diff --check`.
