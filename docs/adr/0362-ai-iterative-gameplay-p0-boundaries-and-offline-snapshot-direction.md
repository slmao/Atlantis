# ADR 0362: AI-Iterative Gameplay P0 Boundaries, Offline Snapshot Workspace & Verification-First Direction

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao
- **Acceptance:** Approved by human reviewer (slmao, 2026-12-27) alongside Spec 0328 and Plan 0328
- **Related Spec:** [Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)
- **Related Plan:** [Plan 0328](../plans/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)
- **Related ADRs:** [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md) (`ADR 0361` Linux headless in-flight on separate branch)

## Context

Phase 01 delivered Atlantis's Vulkan renderer, managed C# host (`Atlantis.Engine` + `atlantis_runtime_capi`), project CLI, deterministic replays, `PlaytestTrace`, and single-writer co-authoring loops. Before evaluating Phase 02's 30-round AI iteration thesis (`Tidefront`, Atlantis vs. Three.js), P0 must avoid two failure modes:

1. **Premature platform build-out:** Building global capability catalogs, generic rule VMs, TS AST sandboxes, or live multi-session distributed Undo before proving the acceptance oracle cannot pass broken candidates.
2. **Trivialized protection scope:** Making the 3D scene read-only so only a wave JSON is editable, which fails to test fine-grained `EntityGuid` protection beside writable scene neighbors.

## Decision

### D1 — Verification-First P0 Sequencing (`P0-A → P0-B → P0-C`)
Each milestone is independently vetoable and requires its own Spec/Plan before coding:
- **`P0-A` ([Spec 0328](../specs/0328-p0a-tidefront-verification-oracle-and-fault-injection.md)):** Minimal public-SDK `Tidefront` sample, unfakeable verification oracle, published Windows delivery proof, and 10-case fault-injection gate — zero `src/` edits.
- **`P0-B` (future Spec):** Isolated single-writer offline snapshot workspace supporting bounded wave + neighbor-scene patches, single-reference atomic activation, rollback, and CLI/MCP submission sharing one C# validator.
- **`P0-C` (future Spec):** Pre-registered paired 30-round continuous iteration benchmark (Atlantis vs. equivalent-baseline Three.js) with injected human edits (rounds 5/12/20), full failure/rescue accounting, and primary metric `(Rounds 21–30 total delivery time) / (independently verified successful tasks)`.

### D2 — Authoritative C# Mechanisms & Pure Data Rules
- Compiled C# (`GameLogic`) owns gameplay mechanics; variation (waves, bounded neighbor layout) is strictly validated pure data consumed by C# handlers.
- **No TypeScript AST compiler, JS sandbox, or Node requirement in `P0-A`/`P0-B`.**
- **Next-match-only activation in P0:** All gameplay rule bundles bind atomically before world creation on the next match/run; no mid-match migration and no author-declared `affectsOutcome: false` bypass.

### D3 — Cross-Domain Protection via Offline Immutable Snapshots
- P0 pairs locked hand-placed turrets (protecting base pose, ancestors, components, deletion) with explicitly writable adjacent scene objects.
- Protection policies and oracles are owned by the trusted harness outside agent write permissions; client-reported `actor`/`owner` fields are advisory only.
- Cross-domain atomicity (`P0-B`) uses offline immutable snapshot directories + single active-version reference switch under one writer — never sequential live online applies with compensating Undo.
- `.scene.txt` grammar and `ValidatedSceneData` binary layout remain unchanged; protection metadata lives in a versioned, digest-bound sidecar.

### D4 — Engine Boundary Preservation & Evidence Separation
- Zero edits to `RHI`, `Vulkan Backend`, `RenderGraph`, `Renderer`, `Shader System`, `Platform`, `atlantis_runtime_capi`, `atlantis.remote/1`, or `Atlantis.Engine`'s dependency closure (zero NuGet, AOT-safe, zero `*.Authoring` references).
- Verification strictly separates **Static Pre-check**, **Tier A** (headless semantics), **Tier B1** (native `GameHost` parity, provenance readback, non-timed capture), and **Tier B2** (clean interleaved device timing) with `PASS` / `FAIL` / `INCONCLUSIVE` verdicts; open-loop replay and closed-loop policies are reported separately.

### D5 — Evidence Gates for Deferred P1/P2 Work
Deferred to separate Specs/ADRs only when triggered: shared `Atlantis.Rules.Core` (only after 2 games share semantics; `GameLogic → Engine + Rules.Core`), lightweight TS builder (only after A/B ablation proves net cost reduction per verified task with zero quality regression), Three.js `WebExporter` / auto-projected Editor panels (P1 after `P0-C`), QuickJS / Python simulation / iOS / consoles (P2).

## Consequences

- **Positive:** Zero engine `src/` churn in `P0-A`; unfakeable oracle proven before authoring tooling; genuine fine-grained 3D protection tested without online distributed-Undo complexity.
- **Negative / Trade-offs:** TypeScript authoring ROI is deferred to a post-`P0-B` ablation; `P0-B` proves offline workspace atomicity rather than live multi-process Avalonia Editor concurrent Undo.

## Alternatives Considered

- **Up-front 5-subsystem horizontal build (`CapabilityCatalog`, generic `Rules.*`, TS AST sandbox, generic `CandidateRunner`, `Tidefront`):** Rejected — high speculative scope, dependency inversion risk, insecure Node `vm` isolation, and delayed oracle validation.
- **Read-only scene + wave JSON only:** Rejected for 30-round scope — fails to differentiate Atlantis from Three.js on fine-grained 3D scene protection.
- **Online cross-session transactions across live C++/C# authoring servers:** Rejected — high protocol and crash-recovery cost unnecessary for P0 validation.
