# Spec 0277 — Animation V1 A3: Controller Assets, Override Maps, Packaging, Graph Editor & CLI/MCP Co-Authoring

- **Status:** Approved
- **Author:** Antigravity
- **Created:** 2026-12-22
- **Plan:** [Plan 0277](../plans/0277-animation-v1-a3-controller-graph-and-coauthoring.md)
- **ADR:** [ADR 0314](../adr/0314-compiled-animation-controller-package-and-shared-coauthoring-session.md)
- **Joint Human Review:** Approved (user directive, 2026-12-22, Animation V1 Plan A3 following merged A2 PR #689 `a4f7bd94`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Problem

Animation V1 A0–A2 delivered deterministic clocks, persistent `ClipId` libraries, multi-part sharing, and isolated Clip Preview, but animators and AI Agents still cannot author, compile, package, simulate, and co-edit complete discrete state-machine controllers (`Idle -> Walk -> Run`) end to end across Editor, CLI, MCP, and standalone Runtime packages.

## Goals

- **R1 — Override Maps, Bindings, Managed Compiler & Standalone Package (`Atlantis.Animation.Authoring`):**
  - Define versioned `AnimatorOverrideMapDocument` (`atlantis.anim_override/1`, same-skeleton clip substitution preserving normalized exit times) and `AnimatorBindingDocument` (`atlantis.anim_binding/1`, character root entity -> controller, skeleton, parts, override map, default param overrides).
  - Implement `AnimationControllerCompiler` validating dangling edges, missing defaults, parameter types, unreachable states, shadowed transitions, and whole-chain binding/clip dependencies, emitting compact `CompiledAnimationController` (`atlantis.anim_compiled/1`) and standalone `AnimationPackageManifest` (`atlantis.anim_package/1`).
  - Provide `CreateLocomotionTemplate` generating an `Idle -> Walk -> Run` controller with automatic node layout while preserving existing layout on edits.
- **R2 — Runtime Compiled Graph Loader (`Atlantis.Engine`, Zero Authoring Reference):**
  - Implement `AnimationGraphLoader` loading `atlantis.anim_compiled/1` and `atlantis.anim_package/1` directly into the existing immutable `AnimationGraph` (via `AnimationGraphBuilder`) with zero reference to `Atlantis.Animation.Authoring` (ADR 0308).
  - Verify existing hand-written `AnimationGraphBuilder` stays unchanged, packaged controllers run without Editor/GLB sources, and two entity instances sharing one compiled graph run independently.
- **R3 — Shared Loopback Session, Deterministic Simulator, CLI & Mode-Gated MCP (`Atlantis.Animation.Authoring`, `Atlantis.Animation.Cli`, `Atlantis.Mcp`):**
  - Implement `AnimationControllerSimulator` (pure-managed fixed-step evaluation matching A0 rules with per-tick active state, events, and per-edge condition explanations).
  - Implement loopback single-writer `AnimationAuthoringServer` / `AnimationAuthoringClient` (`atlantis.anim.authoring/1`) mirroring `UiAuthoringServer`.
  - Add zero-NuGet `Atlantis.Animation.Cli` (`describe`, `validate`, `compile`, `package`, `simulate`, `commit`) supporting standalone `--dir` and live Editor `--session`.
  - Add mode-gated `AnimToolRegistry` (`--anim-session` / `--anim-dir`) in `Atlantis.Mcp` exposing `anim.*` tools without altering 3D `ToolRegistry` or 9-tool `UiToolRegistry`.
- **R4 — Controller Graph Editor Model & Avalonia Controller Tab (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
  - Add Avalonia-free `AnimationControllerWorkspaceModel` owning `AnimationAuthoringSession` + loopback server, 1-drag = 1-undo node positioning (layout-only, `ComputeSemanticHash` invariant), real transition evaluation order display, live parameter simulation with active state highlight, override/binding checks, and package export.
  - Enable the `Controller` tab in `AnimationEditorWindow` (state graph canvas, parameter sliders/triggers, clip-to-state creation, transition inspector, live active-state highlight, and live handoff with CLI/MCP).

## Non-Goals

- 1D Blend Trees & shared gait phase (`A4`), UpperBody masks/sockets (`A5`), live Playtest ring-buffer debugger & full end-to-end sample polish (`A6`).
- C++ runtime, C ABI v1.13, `.askin`/`.aanim` binary format, RHI/Renderer/Vulkan shader, or NuGet package changes.

## Architectural Impact

- **ADR:** [ADR 0314](../adr/0314-compiled-animation-controller-package-and-shared-coauthoring-session.md) (Accepted).
- **Module Boundaries:** `Atlantis.Engine` never references `Atlantis.Animation.Authoring` or `Atlantis.Animation.Cli` (enforced by `tests/csharp/check_csharp_rules.cmake`); `Atlantis.Editor.Model` remains strictly Avalonia-free; `Atlantis.Mcp` keeps its pinned 1-package allow-list and isolates `anim.*` behind explicit CLI mode flags.
