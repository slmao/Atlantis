# ADR 0342 — Unified Animation Co-Authoring Review Handoff, Multi-Document Session Routing & Explicit Preview Source Separation

- **Status:** Accepted
- **Date:** 2026-12-25
- **Accepted:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Spec:** [Spec 0308](../specs/0308-animation-v11-studio-agent-coauthoring-parity.md)
- **Plan:** [Plan 0308](../plans/0308-animation-v11-studio-agent-coauthoring-parity.md)
- **Extends:** [ADR 0313](0313-isolated-clip-preview-sampling-and-versioned-clip-metadata.md), [ADR 0314](0314-compiled-animation-controller-package-and-shared-coauthoring-session.md), [ADR 0319](0319-masked-overlay-slot-sockets-and-capi-v1-16.md), [ADR 0335](0335-unified-animation-project-index-and-clipmeta-canonical-policy.md), [ADR 0338](0338-end-to-end-clipid-identity-external-clip-loading-and-capi-v1-21.md), [ADR 0339](0339-four-tier-animation-verification-and-project-publish-integration.md)

## Context

Animation V1 already provides a single-writer loopback `AnimationAuthoringServer`, a closed 11-tool `anim.*` MCP tier, and 23 controller `AnimOperationKind`s. However, four gaps block true Human–Agent co-authoring parity in V1.1:
1. `anim.describe` only summarizes library counts (not clip IDs, source GUIDs, durations, skeleton bones, or legal operation schemas), forcing agents to guess IDs.
2. Clip Metadata, Bindings, and Override Maps are outside the loopback session's unified revision/policy/selective-undo/save flow, and `LocalDirectoryAnimMcpBackend` does not forward clip metadata into simulation/compare.
3. Agents have no structured way to hand a compared candidate proposal (`Run` tick delta, duplicate-event check) into Studio's Review UI for human accept/reject/selective-undo without widening the MCP tool list.
4. Standalone `--anim <dir>` silently falls back to `BootstrapShowcaseWorkspace` and substitutes synthetic `ShowcasePoseEvaluator` math whenever a project is missing a clip or controller, hiding broken project assets.

## Decisions

### D1 — Additive `documentKind` Routing & `stageForReview` Within the Closed 11-Tool MCP Tier
- Keep the closed 11-tool `anim.*` MCP registry (`AnimToolRegistry`) and 23 controller `AnimOperationKind`s unchanged.
- Extend `AnimationAuthoringServer` additively:
  - `anim.describe` includes per-library clips & skeleton bones, `operationKinds`, effective `allowedScope`, and open Clip/Binding/Override summaries.
  - Optional `documentKind` (`"controller"` default, `"clip"`, `"binding"`, `"override"`) routes `anim.read`, `anim.previewDiff`, `anim.commit`, `anim.undo`, `anim.redo`, and `anim.save` through the same single-writer lock, optimistic revision, idempotent `requestId`, policy mode, and `AllowAiDiskSave` guard (`AnimationAssetDocumentSession` for Binding/Override beside `AnimationClipMetadataSession` and `AnimationAuthoringSession`).
  - `anim.compare` adds `stateFirstEntryDiffs` and optional `stageForReview: true` (matching UI's `ui.preview_diff` review-staging pattern, ADR 0312), delivering reviewed proposals into `AnimationControllerWorkspaceModel` with stale-revision conflict detection and 1-click selective undo.

### D2 — Explicit `AnimPreviewSourceKind` Without Silent Showcase Substitution
- Every animation workspace explicitly reports `AnimPreviewSourceKind` (`None`, `DemoShowcase`, `BindPose`, `RealTrack`, `RuntimePreview`) and structured `MissingAssetPrompts`.
- Opening a real project path (`--anim <dir_or_file>`) never invokes `BootstrapShowcaseWorkspace` or replaces `_poseEvaluator` with `ShowcasePoseEvaluator`. Showcase demo data loads only on explicit `--anim-demo` or pathless launch (`--anim` / `--anim-smoke`).

## Consequences

- **Positive:** Human and Agent operate on the exact same clips, controllers, bindings, overrides, events, locks, and history; Studio Review shows concrete behavior diffs (`Run` entry tick delta, duplicate-event count) and never masks missing project assets behind fake demo playback.
- **Negative / Trade-offs:** Adds a small pure-managed `AnimationAssetDocumentSession` and additive JSON fields on `anim.describe` / `anim.compare` (all backward-compatible with existing clients).

## Alternatives Considered

- **Adding separate MCP tools (`anim.clip_*`, `anim.binding_*`, `anim.stage_proposal`):** Rejected to preserve the closed 11-tool `anim.*` tier and avoid tool proliferation; `documentKind` and `stageForReview` match Atlantis's established UI co-authoring design (ADR 0312).
- **Allowing partial fallback to demo evaluator on real projects when `.aanim` is missing:** Rejected because animators must immediately know whether they are viewing bind pose vs. real `.aanim` tracks vs. showcase demo data.
