# ADR 0339 — Four-Tier Animation Verification Evidence, `atlantis.anim_dependencies/1` & `atlantis_project` Publish Integration

- **Status:** Accepted
- **Date:** 2026-12-25
- **Accepted:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Spec:** [Spec 0305](../specs/0305-animation-v11-verification-tiers-and-publish.md)
- **Plan:** [Plan 0305](../plans/0305-animation-v11-verification-tiers-and-publish.md)
- **Extends:** [ADR 0286](0286-ui-project-packaging-sdk-cli-and-authoring-isolation.md), [ADR 0314](0314-compiled-animation-controller-package-and-shared-coauthoring-session.md), [ADR 0322](0322-playtest-ring-diagnostics-and-headless-verification-report.md), [ADR 0335](0335-unified-animation-project-index-and-clipmeta-canonical-policy.md), [ADR 0338](0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md)

## Context

In V1/A6, `batch-verify` returned `ok=true` and `packageReplayed=true` even when no `.animlib.json` or `.aanim` tracks existed because `EnginePackageReplayRunner` synthesized fallback `1.0 s` clips. Simultaneously, `--allow-unmeasured-pose` disabled `RequireZeroOutOfMaskDelta` entirely (waiving real measured mask leaks), unsupported script actions like `SetActive` were silently ignored, `atlantis_project` had no animation check/cook/publish integration parallel to `uiTool`, and Editor Debug report imports attached any report onto the active local graph without checking version or dependency identity.

## Decisions

### D1 — Explicit Four-Tier Evidence Model & Orthogonal Failure Gates
- Verification reports (`atlantis.anim_verification_report/1`) record both `requestedTier` and `achievedTier` across `LogicSimulation < PackageReplay < AssetPose < IsolatedPublish`, plus `scriptId`, `scriptSchemaVersion`, `fixedDeltaSeconds`, `dependencyDigest`, `firstDivergence`, and per-character `controllerSemanticHash` / `syntheticClipFallbackUsed`.
- `AllowUnmeasuredPose` governs whether missing pose data fails a check; `RequireZeroOutOfMaskDelta` independently fails any measured out-of-mask delta `> 1e-6f`.
- Unsupported script actions (`AnimInputActionKind.SetActive` in pure controller verification or unknown enum values) are diagnosed as blocking errors rather than silently dropped.

### D2 — Tool-Layer `atlantis.anim_dependencies/1` & Isolated `sdk.tools.animTool`
- Preserving the strict boundary that `Atlantis.Engine` never references `Atlantis.Animation.Authoring`, `BuildPackage` emits `anim_dependencies.json` (`atlantis.anim_dependencies/1`) beside `anim_package.manifest.json` in `cooked/anim_package/`.
- `sdk_manifest.json` gains optional `tools.animTool` (staged into isolated `sdk/dotnet/anim_tool/` matching `uiTool` / ADR 0286). `atlantis_project check/build/run/test/publish` invokes `animTool` automatically when project animation assets exist, caches builds via `.atlantis_anim_stamp`, runs isolated-package release validation during `publish`, and rejects any `Atlantis.Animation.Authoring*` or `Atlantis.Animation.Cli*` assembly in published output.

### D3 — Provenance-Guarded Debug Report Observation
- `AnimationControllerWorkspaceModel` validates imported report `(DocumentId, Character/Entity, ControllerSemanticHash, DependencyDigest)` against the open document. Mismatched reports open strictly as read-only historical views (`IsHistoricalReadOnlyReport = true`) with an explicit mismatch reason instead of highlighting stale ticks on the active graph.

## Consequences

- **Positive:** Pure logic tests remain lightweight and fast, while release checks and `atlantis_project publish` guarantee real, self-contained animation packages with zero authoring binaries shipped and zero false-green reports.
- **Negative / Trade-offs:** Adds an optional `tools.animTool` field to `sdk_manifest.json` and additive provenance fields on `atlantis.anim_verification_report/1` (all backward-compatible).

## Alternatives Considered

- **Checking `.aanim` tracks inside `Atlantis.Engine.AnimationGraphLoader`:** Rejected because it would couple runtime `Atlantis.Engine` to authoring-time directory discovery and `.animlib.json` schemas; keeping dependency manifests and release verification in the tool/authoring layer preserves ADR 0314 boundaries.
- **Making all `batch-verify` runs require `.aanim` tracks by default:** Rejected because pure graph-logic tests (and existing A3–A6 unit suites) legitimately test controller transitions without binary art tracks; explicit tiers keep both workflows clean and unambiguous.
