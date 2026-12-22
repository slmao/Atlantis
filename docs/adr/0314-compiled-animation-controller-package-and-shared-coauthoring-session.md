# ADR 0314 — Compiled Animation Controller Package Contract & Shared Loopback Co-Authoring Session

- **Status:** Accepted
- **Date:** 2026-12-22
- **Spec:** [Spec 0277](../specs/0277-animation-v1-a3-controller-graph-and-coauthoring.md)
- **Plan:** [Plan 0277](../plans/0277-animation-v1-a3-controller-graph-and-coauthoring.md)

## Context

Animation V1 A3 requires compiling human/AI-authored `AnimationControllerDocument` graphs, `AnimatorOverrideMapDocument` clip substitutions, and `AnimatorBindingDocument` character bindings into standalone runtime packages loadable by `Atlantis.Engine`, while enabling Editor GUI, CLI, and MCP Agents to edit and simulate the exact same live controller session without introducing circular or authoring dependencies into runtime/game assemblies.

## Decision

1. **Decoupled Runtime Contract (`atlantis.anim_compiled/1` & `atlantis.anim_package/1`):** `AnimationControllerCompiler` (in `Atlantis.Animation.Authoring`) compiles authoring documents + optional override maps + clip metadata events into a compact, self-contained JSON artifact (`atlantis.anim_compiled/1`). `Atlantis.Engine.AnimationGraphLoader` parses this contract directly with `System.Text.Json` and feeds the existing immutable `AnimationGraphBuilder` — keeping `Atlantis.Engine` and game projects 100% free of `Atlantis.Animation.Authoring` / `Atlantis.Animation.Cli` references (ADR 0308).
2. **Single-Writer Loopback Session (`atlantis.anim.authoring/1`):** `AnimationAuthoringServer` mirrors `UiAuthoringServer` (127.0.0.1 ephemeral port, 128-bit session token, JSON-lines over TCP) so Editor, `Atlantis.Animation.Cli`, and `Atlantis.Mcp` serialize all mutations through one `AnimationAuthoringSession` instance with optimistic revisions, idempotent `RequestId`, selective undo, and lock enforcement.
3. **Mode-Gated `anim.*` MCP Tools:** `AnimToolRegistry` in `Atlantis.Mcp` activates strictly when `--anim-session` or `--anim-dir` is supplied, leaving existing 3D scene tools (`ToolRegistry`) and the closed 9-tool `UiToolRegistry` completely untouched, and adding zero NuGet packages.
4. **Pure-Managed Deterministic Simulator:** `AnimationControllerSimulator` runs the exact A0 state-machine rules (AnyState -> priority -> definition order, `ExitTime == 1` & multi-loop wrap, trigger consumption, per-edge condition explanations) so Editor preview, CLI `simulate`, and MCP `anim.simulate`/`anim.inspect` produce identical outputs without spawning a 3D viewport.

## Consequences

- **Positive:** Standalone packages run cleanly with zero Editor/Authoring/GLB dependencies; Human and Agent co-edit and hand off the exact same controller graph seamlessly; layout-only edits leave semantic hashes and compiled runtime artifacts unchanged; zero C++ or C ABI churn.
- **Trade-off:** A3 compiles discrete clip states onto existing `AnimationGraph`; `A4` (1D Blend Trees) and `A5` (UpperBody masks/sockets) will extend `atlantis.anim_compiled/1` additively when runtime multi-clip pose submission lands.
