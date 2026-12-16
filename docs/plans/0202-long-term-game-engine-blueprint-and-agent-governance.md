# Plan 0202: Long-Term Game Engine Blueprint and Agent Governance Refinement

- **Spec:** [Spec 0202](../specs/0202-long-term-game-engine-blueprint-and-agent-governance.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Update Atlantis's governance baseline (`AGENTS.md`), directional architecture record (`ADR 0243`), and roadmap navigation (`docs/project-blueprint.md`) in one reviewable documentation PR so upcoming M1–M4 specs start from an accurate, maintainer-approved game-engine blueprint.

## Milestones / Task Breakdown

1. **Author directional Spec, Plan, and ADR** — Create Spec 0202, this Plan 0202, and [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) capturing the three-phase roadmap (`Ruins Adventure` + M3 glTF skeletal skinning + external M4 game), platform policy continuity, and Option A managed C# hosting direction with three-assembly split.
2. **Update `AGENTS.md`** — Add the two explicit AI coding rules (single-line comment concision and strict Spec/Plan scope containment) and align project positioning and Phase constraints with the three-phase blueprint while preserving all existing invariants and the Phase 01 Linux exclusion.
3. **Rewrite `docs/project-blueprint.md`** — Replace the obsolete Specs 0001–0025 narrative with the concise three-phase navigation blueprint, retaining the "navigation, not authority" header and maintenance rules.
4. **Update Spec Registry** — Register Spec 0202 / Plan 0202 / ADR 0243 in [docs/specs/README.md](../specs/README.md).
5. **Verify Documentation Integrity & Open PR** — Validate all relative Markdown links, Mermaid blocks, scope containment, and `git diff --cached --check`, then open the governance PR for Human Review.

## Files / Modules Touched (expected)

- `docs/specs/0202-long-term-game-engine-blueprint-and-agent-governance.md` (new)
- `docs/plans/0202-long-term-game-engine-blueprint-and-agent-governance.md` (new)
- `docs/adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md` (new)
- `AGENTS.md` (modified)
- `docs/project-blueprint.md` (rewritten)
- `docs/specs/README.md` (modified — add row `0202`)

No source, test, shader, asset, or build files are touched.

## Sequencing & Dependencies

- Steps 1–4 are authored together in a single reviewing PR because the `AGENTS.md` and `docs/project-blueprint.md` changes depend directly on ADR 0243 reaching `Accepted` during Human Review.
- GitHub Wiki synchronization (`Home.md`, `Development-Workflow.md`) happens after this PR merges to `main`.

## Verification Checklist

- [ ] R1 (`docs/project-blueprint.md`): Contains navigation-not-authority banner, Phases 01–03, `Ruins Adventure` scope, M1–M4 milestones (with M3 glTF skeletal skinning), first three starter Specs, Option A runtime/dataflow diagram, Phase 02/03 evaluation loops, platform table, deferred list, and maintenance rules.
- [ ] R2 (`ADR 0243`): Records D1 (three-phase blueprint) and D2 (Option A managed C# host + `atlantis_runtime_capi` + three-assembly split + static gameplay schema) with consequences and alternatives.
- [ ] R3 (Platform continuity): `Windows` primary, `Android` secondary, `iOS` future (Mono AOT+Interpreter C# hot-update readiness noted), `Linux` excluded in Phase 01 (deferred to Phase 02 review), `Web` deferred candidate — consistent across Spec 0202, ADR 0243, `AGENTS.md`, and `docs/project-blueprint.md`.
- [ ] R4 (`AGENTS.md`): Explicitly states concise single-line code-comment rule and strict Spec/Plan scope-containment rule without weakening public-API contract documentation or Golden Rule gates.
- [ ] R5 (`docs/specs/README.md`): Row `0202` links cleanly to Spec 0202, Plan 0202, and ADR 0243.
- [ ] Document checks: All relative Markdown links resolve to existing files, `git diff --cached --check` passes cleanly, and `git status` shows only the 6 files listed above.

## Rollback Plan

Revert the single governance PR commit via `git revert`; because no code, build, or binary asset files are modified, rollback is instantaneous and side-effect-free.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). Delta: documentation-only governance PR; native/managed builds and Vulkan Validation Layer runs are not applicable per `AGENTS.md` ("Documentation-only changes need document checks, not an unrelated engine rebuild").
