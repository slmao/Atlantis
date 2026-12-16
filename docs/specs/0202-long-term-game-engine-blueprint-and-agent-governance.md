# Spec 0202: Long-Term Game Engine Blueprint and Agent Governance Refinement

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-17
- **Related Plan(s):** [Plan 0202](../plans/0202-long-term-game-engine-blueprint-and-agent-governance.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Update Atlantis's long-term project blueprint and AI-agent operating rules to reflect the engine's as-built baseline through Spec 0201 and its next strategic trajectory: evolving from a rendering-engine foundation into a complete open-source 3D game engine (`Phase 01`), AI-assisted gameplay authoring and automated playtesting (`Phase 02`), and Runtime-governed interactive generative worlds (`Phase 03`). This spec records the managed C# local gameplay hosting direction (Option A with a three-assembly split preserving future iOS hot-update viability), keeps Atlantis's current platform policy intact (Windows primary, Android secondary, future iOS; Linux deferred until a Phase 02 governance review), and tightens `AGENTS.md` with explicit single-line comment concision and strict Spec/Plan scope containment rules.

## Motivation / Problem Statement

1. **Stale Blueprint:** [docs/project-blueprint.md](../project-blueprint.md) still frames Atlantis as an early Phase 1 rendering-only prototype (Specs 0001–0025), stating that ECS, gameplay language, and editor tooling are unchosen — even though Atlantis has already delivered 201 specs covering Vulkan Forward/Deferred PBR, RenderGraph, ECS, Authoring→Bake separation, `atlantis.remote/1`, C++/C# SDKs, CLI, MCP, and a full Windows Avalonia Editor.
2. **Missing Game-Shipping North Star:** Without a concrete end-to-end vertical slice and milestone breakdown (`M1–M4`), upcoming specs risk drifting into isolated rendering or editor features rather than converging on standalone playable games, deterministic simulation/replay, and AI-verifiable workflows.
3. **Unresolved Local C# Execution Direction:** Today's `Atlantis C# SDK` operates out-of-process over loopback TCP JSON-lines (`atlantis.remote/1`), which fits Editor/CLI/MCP but cannot drive per-frame local character movement, collision callbacks, or standalone game distribution. Recording the host direction up front prevents divergent assumptions across the first three M1 specs.
4. **Agent Code Hygiene:** As AI agents take on larger cross-module slices, `AGENTS.md` needs two explicit, unmistakable guardrails: keep generated code comments concise (prefer one line) and strictly confine generated code to the approved Spec and Plan scope without silent expansion.

## Goals

- Realign [docs/project-blueprint.md](../project-blueprint.md) around the three-phase roadmap (`Phase 01` Complete Open-Source 3D Game Engine → `Phase 02` AI Authoring & Auto-Playtest → `Phase 03` Interactive Generative World), validated by the `Ruins Adventure` vertical slice (M1–M4, including glTF skeletal skinning in M3) and an independent M4 external timed-racing game.
- Record the long-term local C# gameplay hosting direction (Option A: managed `.NET` host P/Invoking a thin, versioned native C ABI shared library `atlantis_runtime_capi`, with a three-assembly split keeping `GameLogic` pure managed and future iOS Mono AOT + Interpreter hot-update viable) in [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md).
- Preserve current platform governance: Windows primary, Android secondary mobile, iOS future (graphics backend undecided, C# hot-update path preserved); Linux remains excluded in Phase 01 (deferred to a Phase 02 review); Web remains a deferred future candidate.
- Add explicit single-line code-comment concision and strict Spec/Plan scope-containment rules to [AGENTS.md](../../AGENTS.md), and align its project positioning and phase constraints with the updated blueprint without relaxing the Golden Rule or architecture invariants.

## Non-Goals

- Does **not** authorize implementing any C++/C# runtime code, `atlantis_runtime_capi`, project manifest, physics, skeletal animation, audio, in-game HUD, input replay, Linux CI, iOS backend, Web backend, or world-model service. Every milestone named in the blueprint still requires its own Spec → Plan → ADR (where architectural) → Human Review.
- Does **not** modify any existing CMake target, module boundary, wire protocol, or previously `Accepted` ADR.
- Does **not** open Linux build/CI support or Web backend scaffolding in Phase 01.

## Requirements

### Functional

- **R1 (Three-Phase Blueprint Navigation):** Rewrite [docs/project-blueprint.md](../project-blueprint.md) as a concise, English navigation document retaining the "navigation, not authority" banner and covering:
  - Phase 01–03 roadmap and acceptance criteria (`Ruins Adventure`, `<= 10 min` first-edit target, 2 projects including external game, offline playability);
  - Milestones `M1`, `M2A`, `M2B`, `M3` (explicitly including glTF skeletal skinning animation alongside scene mechanisms), and `M4`, plus the first three candidate Specs (`Standalone Project & Binary Distribution`, `Local C# Gameplay Execution`, `Project Build, Test & Package CLI`) sharing one M1 acceptance task;
  - Runtime architecture, data flow, and headless test tiers;
  - Phase 02 AI playtest loop/evaluation and Phase 03 Runtime-governed world-model integration/fallback;
  - Platform priority table aligned with R3, open-source entry points, deferred/off-limits list, and maintenance rules.
- **R2 (Directional ADR):** Author [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md) recording the three-phase game-engine pivot and the managed C# host direction (Option A + thin `atlantis_runtime_capi` + three-assembly split `Launcher` / AOT-safe `Atlantis.Engine` / pure managed `GameLogic` + build-time static gameplay schema).
- **R3 (Platform Policy Continuity):** Keep `Windows` (primary), `Android` (secondary mobile), and `iOS` (future, graphics backend undecided, Mono AOT + Interpreter C# hot-update viability preserved). Keep `Linux` excluded in Phase 01 (explicitly deferred to a Phase 02 governance review) and `Web` marked as a future candidate only.
- **R4 (`AGENTS.md` Governance Updates):** Update [AGENTS.md](../../AGENTS.md) to:
  1. State explicitly that generated code comments should be kept concise — preferably a single line stating *why*, reserving multi-line comments strictly for required public-API contracts or complex synchronization/lifetime invariants;
  2. State explicitly that generated code must stay tightly bounded to the approved Spec and Plan scope (requirements, APIs, and expected files) with no silent scope expansion or unrequested helpers/features;
  3. Align the project positioning sentence and Phase constraints section with the three-phase blueprint while preserving the Golden Rule, Vulkan-only Phase 01 rendering constraint, Linux exclusion, and all existing architecture principles and module boundaries.
- **R5 (Registry Entry):** Register Spec 0202, Plan 0202, and ADR 0243 in [docs/specs/README.md](README.md).

### Non-functional

- **Single authoritative home:** Keep architectural rationale in ADR 0243, normative rules in `AGENTS.md`, and roadmap navigation in `docs/project-blueprint.md` without duplicating historical per-spec implementation journals.
- **Zero code/build impact:** Documentation and governance files only; zero changes to `src/`, `tests/`, `shaders/`, `assets/`, or `CMakeLists.txt`.

## Proposed Design

Deliver this governance alignment as one cohesive reviewing PR containing:
1. This Spec (`0202`) and [Plan 0202](../plans/0202-long-term-game-engine-blueprint-and-agent-governance.md);
2. [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md);
3. Targeted updates to [AGENTS.md](../../AGENTS.md);
4. Full replacement of stale [docs/project-blueprint.md](../project-blueprint.md) with the concise updated roadmap;
5. Registry row `0202` in [docs/specs/README.md](README.md).

Upon Human Review and merge of this PR, Spec 0202 and Plan 0202 become `Approved`, ADR 0243 becomes `Accepted`, and the updated blueprint and `AGENTS.md` rules take immediate effect as the navigation and governance baseline for upcoming M1 specs.

## Architectural Impact

**Yes — directional architectural and governance decisions.** Recorded in [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md):
- Evolves Atlantis's long-term product direction from a rendering-only Phase 1 scope to a three-phase open-source 3D game engine roadmap (`Phase 01–03`);
- Establishes the directional architecture for local C# gameplay execution (Option A: managed `.NET` host P/Invoking a thin native `atlantis_runtime_capi` shared library with a three-assembly split and build-time static gameplay schema), binding future M1/M2A specs without authorizing premature scaffolding today.

## Alternatives Considered

- **Split governance into two sequential PRs (`AGENTS.md` + blueprint first, C# host ADR later):** Rejected because the blueprint's M1 starter specs (`Standalone Project & Binary Distribution`, `Local C# Gameplay Execution`, `Build & Test CLI`) directly depend on knowing whether the game executable is a managed `.NET` host or a native `hostfxr`-embedding binary; recording the direction now prevents false starts.
- **Open Linux headless CI immediately in Phase 01:** Rejected per maintainer ruling — Windows and Android remain the Phase 01 targets; any Linux CI expansion is deferred to a Phase 02 governance review.
- **Embed `.NET` (`hostfxr`) inside `atlantis_runtime.exe` (Option B):** Evaluated and rejected in [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md).

## Testing & Verification Plan

Documentation-only governance change (per `AGENTS.md` verification rules, no engine rebuild is required):
- Verify all relative Markdown links across `AGENTS.md`, `docs/project-blueprint.md`, `docs/specs/0202-*.md`, `docs/plans/0202-*.md`, `docs/adr/0243-*.md`, and `docs/specs/README.md` resolve to existing files in the repository.
- Verify `git diff --cached --check` reports zero whitespace or conflict-marker errors.
- Verify no files outside the planned documentation/governance paths are modified (`git status --short`).
- Verify Mermaid diagram syntax in `docs/project-blueprint.md` uses only supported flowchart types with quoted labels.

## Risks & Open Questions

- **M2A/M3 Subsystem Scope Creep:** Physics, glTF skeletal skinning, audio, in-game HUD, input mapping, and runtime save/load are six new subsystems. Mitigated by requiring each subsystem to pass its own focused Spec/Plan/ADR review sized strictly to `Ruins Adventure` and external M4 reuse.
- **Historical Blueprint Links:** Older specs/plans link to `docs/project-blueprint.md` by file path (not fragile section anchors except one historical line reference in Spec 0050). Retaining the path `docs/project-blueprint.md` preserves every link.

## Out of Scope / Future Work

- Drafting the first three M1 Specs (`Standalone Project & Binary Distribution`, `Local C# Gameplay Execution`, `Project Build, Test & Package CLI`).
- Selecting concrete third-party physics or audio libraries (deferred to M2A/M3 specs + ADRs).
- Updating GitHub Wiki pages (performed after this PR is merged to `main`).
