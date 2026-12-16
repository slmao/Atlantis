# ADR 0243: Three-Phase Game Engine Blueprint and Managed C# Host Direction

- **Status:** Proposed
- **Date:** 2026-12-17
- **Deciders:** slmao (Human Review pending)
- **Acceptance:** pending reviewing PR
- **Related Spec:** [Spec 0202](../specs/0202-long-term-game-engine-blueprint-and-agent-governance.md)

Record one directional architecture decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

By Spec 0201, Atlantis has moved well beyond its original Phase 1 rendering-only
bootstrap: the repository now ships a Vulkan Forward + Windows Deferred PBR
renderer, RenderGraph, Slang shader pipeline, deterministic binary assets and
glTF 2.0 importer, Archetype/Chunk ECS, Authoring→Bake→Runtime separation,
`atlantis.remote/1`, C++ and C# SDKs, standalone CLI, MCP server, and a
polished out-of-process Windows Avalonia Editor.

To turn this foundation into an open-source 3D game engine that independent
developers and AI agents can ship real games on — and eventually integrate
world-model generation safely — two directional decisions are required before
drafting the next wave of implementation specs:

1. **Product Roadmap & Platform Scope:** Aligning the project around a
   concrete vertical-slice game (`Ruins Adventure`) across three phases while
   keeping platform scope disciplined (`Windows` primary, `Android` secondary
   mobile, `iOS` future, and keeping `Linux` out of Phase 01 until a Phase 02
   governance review).
2. **Local C# Gameplay Execution Model:** Atlantis's existing `Atlantis C# SDK`
   communicates out-of-process over loopback TCP JSON-lines
   (`atlantis.remote/1`), which is ideal for Editor, CLI, and MCP automation
   but unsuitable for 60Hz+ per-frame local character movement, collision
   callbacks, input sampling, and standalone player distribution. Future M1
   specs (`Standalone Project & Binary Distribution`, `Local C# Gameplay
   Execution`, `Build & Test CLI`) must agree on whether a shipped C# game is
   a managed `.NET` host P/Invoking a native engine library (**Option A**) or
   a native `atlantis_runtime.exe` embedding CoreCLR via `hostfxr` (**Option B**),
   and must not paint the engine into a corner if future iOS releases require
   C# gameplay hot-updates under Apple's W^X (no-JIT) policy.

## Decision

### D1 — Three-Phase Game Engine Blueprint

Atlantis adopts a three-phase directional roadmap navigated by
[docs/project-blueprint.md](../project-blueprint.md):

- **Phase 01 — Complete Open-Source 3D Game Engine:** Deliver a precompiled
  Windows engine distribution, standalone project/build/package workflow,
  local C# gameplay runtime, physics/character control/triggers, glTF skeletal
  skinning and scene animations, audio, in-game UI/HUD, input replay, and
  save/load — validated end-to-end by an official vertical-slice game
  (`Ruins Adventure`, Milestones `M1–M4`) and an independent external
  timed-racing game (`M4`).
- **Phase 02 — AI-Assisted Development & Automated Playtesting:** Enable AI
  agents to accept design changes, modify a project copy (C# gameplay and
  scenes), run deterministic fixed-step playtests with input recording, event
  assertions, and targeted captures, self-repair failures, and submit
  reviewable diffs and test evidence through the same public interfaces.
- **Phase 03 — Interactive Generative World (World Model):** Allow generative
  models to expand playable areas while `Atlantis Runtime` retains strict
  authority over collision, reachability validation, scoring, save state, and
  deterministic fallback to authored prefab areas ([ADR-0033](0033-runtime-authority-and-client-boundary.md)).

Platform policy remains: **Windows** (primary), **Android** (secondary mobile),
and **iOS** (future, graphics backend undecided). **Linux** remains excluded
from Phase 01 source, build, and CI scope; any Linux headless-CI support
requires an explicit Phase 02 governance review. **Web** remains a deferred
future candidate. Naming any milestone or future workload here authorizes no
code until its own Spec, Plan, and (where architectural) ADR are approved.

### D2 — Managed C# Host + Thin Native C ABI Direction (Option A)

For local C# gameplay execution (to be specified concretely in upcoming M1/M2A
specs), Atlantis selects **Option A (Managed `.NET` Host calling a thin native
C ABI)** over embedding `.NET` (`hostfxr`) inside `atlantis_runtime.exe`:

1. **Native Boundary (`atlantis_runtime_capi`):** Keep `atlantis_runtime.exe`
   pure C++20 with zero `.NET` dependency (continuing to serve Edit mode,
   headless scene runs, benchmarks, performance gates, and existing CTests).
   Expose local gameplay hosting through a thin, versioned C ABI shared
   library (`atlantis_runtime_capi`, built over `Atlantis::RuntimeHost` and
   `atlantis_remote_server`) supporting fixed-step ticks, input/replay,
   simulation/ECS access, optional `--parent-window` embedding for Editor
   Playtest, and optional `--remote-port` attachment so CLI/MCP/Editor interact
   with a running C# game through the same `atlantis.remote/1` surface.
2. **Three-Assembly Managed Split (iOS Hot-Update Readiness):** Structure C#
   game projects into three distinct layers from M1 onward:
   - **`Launcher`:** Thin platform entrypoint (`Program.cs` on Windows; future
     AOT shell on iOS).
   - **`Atlantis.Engine` (AOT-safe base):** The sole managed assembly permitted
     to declare `[LibraryImport]` P/Invokes or `[UnmanagedCallersOnly]` native
     callbacks against `atlantis_runtime_capi` (with IL trimming roots
     preserving its public surface).
   - **`GameLogic` (pure managed):** Contains gameplay code calling only
     managed `Atlantis.Engine` APIs — zero direct P/Invoke and zero raw native
     pointers. On Windows this runs with fast CoreCLR JIT and native F5
     debugging; on future iOS builds using `.NET for iOS` Mono AOT +
     Interpreter (`UseInterpreter=true`), `GameLogic.dll` can be loaded at
     startup from storage without JIT or W^X violations while heavy engine work
     remains native C++ / Full-AOT.
3. **Process-Isolated Editor Playtest & Static Edit-Mode Schema:** Edit mode
   never loads or executes user C# assemblies inside the Editor or Edit-mode
   Runtime. Game builds emit a deterministic static gameplay schema (via
   build-time source generation/metadata extraction) for Inspector editing;
   Playtest launches the game host as an isolated child process and terminates
   it on Stop, eliminating `AssemblyLoadContext` unload leaks and Windows DLL
   locks.

## Consequences

### Positive

- **Zero-friction developer workflow (`<= 10 min` M1 goal):** Game projects are
  standard `.NET` projects with native `dotnet build / run / test / publish`
  and first-class F5 debugging with exact C# stack traces.
- **Pure C++ engine build:** Native engine modules and `atlantis_runtime.exe`
  stay 100% free of `.NET` / `hostfxr` build dependencies.
- **Clean Playtest isolation:** Broken user C# code or static state cannot
  corrupt or lock the out-of-process Avalonia Editor or its `AuthoringSession`.
- **Future mobile & AI portability:** Aligns directly with Microsoft's
  officially supported `.NET for Android` and `.NET for iOS` (Mono AOT +
  Interpreter) hosting model, and provides a language-neutral C ABI that future
  Python simulation harnesses can bind directly if needed.

### Negative / Trade-offs

- **Two runtime artifacts on disk:** Distributions include both
  `atlantis_runtime.exe` (Edit/headless tool host) and
  `atlantis_runtime_capi.dll` (loaded by C# game hosts), requiring disciplined
  C ABI versioning.
- **C ABI boundary discipline:** Per-frame calls cross P/Invoke (`[LibraryImport]`
  + blittable structs + batched spans), requiring careful data-oriented API
  design rather than chatty per-field native calls.
- **Deferred iOS packaging verification:** iOS Mono AOT + Interpreter hot-update
  readiness is preserved architecturally by the three-assembly split, but actual
  iOS runtime packaging remains unverified until an iOS spec is approved (and
  remains subject to App Store Review Guideline 2.5.2 operational boundaries).

## Alternatives Considered

- **Option B — Native `atlantis_runtime.exe` embeds CoreCLR via `hostfxr`:**
  Rejected. Requires bundling and probing `nethost`/`hostfxr` inside C++,
  degrades F5 debugging/packaging UX (`Game.dll` cannot run directly via
  `dotnet run`), risks `AssemblyLoadContext` unload leaks and DLL locks if a
  process is reused, and is unsupported on iOS/Android where desktop `hostfxr`
  is unavailable (forcing either custom Mono C embedding or NativeAOT, which
  precludes C# hot-update).
- **NativeAOT-only C# gameplay:** Rejected as the sole execution path because
  NativeAOT slows iterative builds and omits a CIL interpreter, preventing iOS
  C# hot-update. The C ABI boundary still permits optional NativeAOT targets
  where hot-update is not needed.
- **Run local gameplay over existing `atlantis.remote/1` TCP JSON-lines:**
  Rejected for per-frame gameplay due to serialization/IPC latency, absence of
  synchronous physics/collision hooks, and inability to ship a self-contained
  single-process game. `atlantis.remote/1` remains the uniform external control
  and automation surface.
- **Open Linux headless CI immediately in Phase 01:** Rejected by maintainer
  ruling to keep Phase 01 focused on Windows + Android; revisit in Phase 02.
