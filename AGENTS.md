# AGENTS.md — Operating Rules for AI Agents in Atlantis

This file is the canonical, tool-agnostic operating manual for any AI agent
(Claude, Codex, Copilot Workspace, or otherwise) working in this repository.
Tool-specific files (e.g. `CLAUDE.md`) exist only to point back here and add
tool-specific notes — they must never restate or fork these rules.

If you are an AI agent and you have not read this file yet this session,
read it before touching any file.

## The Golden Rule

**AI agents must not make uncontrolled architectural decisions.**

Atlantis is a long-term open-source 3D game and rendering engine. Its value
depends on the coherence of its architecture over years, not the speed of any
single change. An agent that quietly picks an abstraction, a threading model,
a dependency, or a module boundary — even a "reasonable" one — can lock in a
decision nobody reviewed. That is the single failure mode this document exists
to prevent.

Every significant piece of work follows one path, no exceptions:

```
Spec  →  Plan  →  Human Review  →  Implementation  →  Verification  →  PR  →  Merge
```

## What counts as "significant"

Requires the full Spec → Plan → Implementation → Verification → PR path:

- Anything that introduces or changes a public API, module boundary, or
  subsystem (RHI, render graph, memory model, threading model, etc.)
- Anything that adds a new dependency (library, tool, SDK)
- Anything that changes the build system, CI, or repository structure
- Any new rendering feature, backend behavior, or data format
- Any change to process/governance docs in this repository

Does **not** require a spec (still needs a PR and normal review):

- Typo fixes, comment fixes, formatting
- Fixing an already-agreed-upon bug with no design implication
- Editing an existing spec/plan/ADR draft before it is approved

When in doubt, treat it as significant. Escalate to the human instead of
guessing.

## The workflow, stage by stage

1. **Spec** (`docs/specs/`) — Problem, goals/non-goals, requirements, proposed
   design, and an explicit **Architectural Impact** section. If the spec
   touches architecture, it must name the ADR that will be written. A spec
   is not implementation-ready until a human has approved it. Use
   [docs/specs/template.md](docs/specs/template.md).

2. **Plan** (`docs/plans/`) — Turns the spec into an ordered, reviewable
   task breakdown: files/modules touched, sequencing, and a verification
   checklist that maps back to the spec. A plan is not implementation-ready
   until a human has approved it. Spec and Plan may be drafted together and
   submitted in one reviewing PR. Use [docs/plans/template.md](docs/plans/template.md).

3. **Human Review** — The explicit gate between planning and coding: a
   human has read the spec and plan together and signed off that
   implementation may begin. This is a distinct checkpoint, not implied by
   the individual spec/plan approvals above — an agent does not start
   Implementation on its own judgment that "the spec and plan look
   approved enough." One explicit joint sign-off may approve both documents
   and authorize implementation through verification and a review-ready PR;
   separate sequential approval ceremonies are not required. Honor any
   explicit merge prerequisite, checkpoint, scope limit, budget or stop.

4. **ADR** (`docs/adr/`) — Any architectural decision identified by a spec gets
   its own ADR: context, decision, consequences, alternatives considered.
   ADRs are the permanent record of *why*; specs and plans may be
   superseded, ADRs are not silently rewritten. Use
   [docs/adr/template.md](docs/adr/template.md). An ADR is drafted alongside the spec
   that identifies the decision (see [docs/specs/template.md](docs/specs/template.md)
   Architectural Impact section) and must reach `Accepted` before or during
   Human Review — not discovered as a gap during implementation.

5. **Implementation** — Code written strictly against the approved Spec and
   Plan; never expand generated code beyond the approved requirements, APIs,
   and file list. Classify and record deviations using the execution rules
   below. Stop dependent work for a design change; continue independent
   authorized work. A deviation that changes architecture means back to step 1.
   Do not modify the spec to make implementation easier; a spec that turns out
   to be wrong gets a revision or follow-up spec, reviewed like any other
   change, not a silent edit to match what got built. Do not fold in unrelated
   refactoring, speculative helpers, or opportunistic cleanup — a plan's file
   list and requirements define the hard ceiling of the change.

6. **Verification** — Executed against the plan's verification checklist
   and [docs/process/testing-strategy.md](docs/process/testing-strategy.md).
   Vulkan Validation Layers must run clean; see
   [docs/process/definition-of-done.md](docs/process/definition-of-done.md).
   Build and run relevant tests after meaningful implementation changes,
   and complete every remaining applicable gate for the final candidate.
   Verification is not optional or assumed-passing; evidence reuse follows
   the execution rules below.

7. **PR → Merge** — A PR is opened using the repository's
   [PR template](.github/PULL_REQUEST_TEMPLATE.md), linking the spec, plan,
   and any ADRs. See [docs/process/git-workflow.md](docs/process/git-workflow.md).
   An agent never merges its own PR to `main` and never pushes directly to
   `main`. A human reviews and merges.

## Execution and feature convergence

- **Stay strictly inside Spec and Plan scope.** Keep all generated code tightly
  bounded to the approved Spec requirements, interfaces, and Plan file list. Do
  not silently expand scope, introduce unrequested options/abstractions/helpers,
  or perform out-of-scope refactors; record any needed extra capability as a
  follow-up instead of building it in.
- **Continue under one authorization.** After the joint review and required
  merge, carry the approved feature through implementation, verification and
  a review-ready PR. Milestones are progress reports, not new permission
  gates, unless the human explicitly made them gates. Do not infer new stops.
- **Fix ordinary errors within scope.** Repair implementation bugs, failing
  tests and disposable helper/fixture errors without another Spec or approval
  when contracts, acceptance semantics, dependencies, boundaries and protected
  paths are unchanged. Preserve failures and explain reruns. Ordinary offline
  retesting is distinct from performance sampling: explicit measurement
  protocols, budgets and stop conditions remain binding.
- **Keep small adjustments small.** Report routine implementation choices in
  the PR. A necessary file-list or sequencing adjustment that changes no
  contract, architecture, dependency, build/CI behavior, data format, governance
  or acceptance criterion needs one explicit human approval in that PR, not a
  new Spec/Plan pair. Link that adjustment without rewriting approved history.
  Changes in those protected categories require a reviewed revision/follow-up
  and the applicable ADR decision. Ask about the specific unresolved change;
  do not stop unrelated authorized work.
- **Verify the affected behavior.** Map requirements to checks in the Plan.
  Run focused build/tests after meaningful changes and all remaining required
  checks for the final candidate. Reuse results only when the relevant source,
  tests, dependencies, build inputs, assets and environment are unchanged;
  cite revision, configuration and evidence in the PR. Reassess affected checks
  after integration or changed inputs. Uncertain provenance is not reusable.
  Documentation-only changes need document checks, not an unrelated engine
  rebuild. Do not silently reduce an explicitly approved verification list.
- **Converge on the approved acceptance criteria.** Do not add diagnostic
  tools, elaborate evidence frameworks or extra proof obligations as implicit
  prerequisites. Develop only the minimal helpers needed for required checks;
  broader investigation is a separate scoped task. Distinguish a product
  regression, a pre-existing/base failure, an environment refusal and a helper
  defect using evidence, and state uncertainty. Report a blocker with a
  concrete next decision; do not create repeated status-only proposals.
  Independent work may continue, but unresolved required gates are not a pass.
- **Preserve in-flight decisions.** These defaults do not reset closed budgets,
  remove explicit human holds, resume stopped measurements or waive existing
  failures. The owner may consolidate execution-only holds in one PR instruction;
  changing acceptance criteria still requires design review. Performance
  applicability, protocol, baseline rules, Vulkan/golden checks and human merge
  remain in force. Do not reinterpret a selected performance gate as optional
  merely because a matched file is a build file.

## Phase 1 constraints (do not silently expand these)

See [docs/project-blueprint.md](docs/project-blueprint.md) and
[ADR 0243](docs/adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)
for the three-phase game-engine roadmap (Phase 01 Complete Open-Source 3D Game
Engine → Phase 02 AI Authoring & Playtest → Phase 03 Interactive Generative
World) and the managed C# local-gameplay host direction (Option A +
three-assembly split). Every concrete milestone still requires its own Spec →
Plan → Human Review.

- Language: C++20 (native engine); C# / .NET 10 (Editor App, C# SDK, MCP, and
  future managed gameplay projects per ADR 0243)
- Build: CMake
- Graphics backend: **Vulkan only** — do not scaffold for other backends
  behind the RHI "for later"; the RHI must stay backend-independent in
  interface, but no second backend gets implemented in Phase 1
- Render Graph is the central rendering abstraction — do not bypass it
  with ad hoc direct-submission code paths
- Sequencing: **windowed rendering ships first.** Headless rendering and
  image regression testing follow once the windowed/swapchain path works —
  they are still Phase 1 scope, not deferred to a future phase, but they
  are not the first milestone. Don't block the windowed path on headless
  infrastructure, and don't skip headless once windowed is working — see
  [docs/process/testing-strategy.md](docs/process/testing-strategy.md).
- **Target platforms — Primary: Windows (`win-x64`) and Android (`arm64-v8a`). Secondary: Linux (`linux-x64`, Headless & AI Ecosystem)** per [Spec 0327](docs/specs/0327-linux-headless-platform-and-ai-ecosystem.md) and [ADR 0361](docs/adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md) (native C++20 libraries, Forward/Deferred/Compute offscreen Vulkan rendering, `atlantis_runtime --headless`, `libatlantis_runtime_capi.so`, CLI/tools, `.NET 10` SDK, `Atlantis.Mcp`, and `atlantis_linux_sdk_dist`; Linux desktop X11/Wayland WSI, hardware audio backends, and Linux `Atlantis.Editor` remain deferred to dedicated follow-up Specs). **Future: iOS** (not started, not designed; graphics backend MoltenVK vs. native Metal remains undecided; future managed C# hosting keeps `.NET for iOS` Mono AOT + Interpreter hot-update viability per ADR 0243). **Web** is a deferred future candidate and must not shape Phase 1 abstractions.
- **Linux Stage 1 scope discipline:** Linux builds must remain headless-only and free of X11/Wayland/desktop-windowing or new third-party dependencies — except the narrowly approved CPU-only Jolt Physics static library per [ADR 0378](docs/adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md) D5 — until a Stage 2 Linux desktop Spec is approved; see [docs/process/ci-strategy.md](docs/process/ci-strategy.md) and [docs/process/linux-wsl-setup.md](docs/process/linux-wsl-setup.md).
- **CI:** Automated Linux headless CI (`.github/workflows/linux-ci.yml`, `ubuntu-24.04` + GCC 13 + Mesa `lavapipe` + Fatal VVL + relocated SDK Tier 3) is active per [Spec 0333](docs/specs/0333-linux-headless-ci-pipeline.md) and [ADR 0367](docs/adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md); Windows and Android CI remain deferred to dedicated Specs. See [docs/process/ci-strategy.md](docs/process/ci-strategy.md).
- GPU-driven rendering, neural rendering/shading, 3D Gaussian Splatting,
  and world-model workloads are **future phases**. Do not start
  implementing them, and do not let them shape Phase 1 abstractions beyond
  what an approved spec explicitly calls for. If you see a clean
  opportunity to "future-proof" for one of these, write it up as a spec
  question instead of coding it in.

## Architecture principles

These hold across every subsystem and every phase; a spec may add detail,
none should ever need to contradict these:

- **RHI is backend-agnostic in interface; Vulkan is Phase 1's only
  implementation.** Do not scaffold for a second backend "for later" — see
  Phase 1 constraints above.
- **Render Graph is the mandatory path for GPU work.** No subsystem
  submits ad hoc, hand-scheduled GPU work outside it.
- **The Renderer does not fundamentally depend on Window, Platform, or
  Swapchain.** It consumes RHI + Render Graph + a `RenderTarget` handed to
  it by its caller, nothing more. See Module Boundaries below.
- **Platform-specific code stays outside the core Renderer, on every
  target.** Win32, Android NDK, and (future) iOS/UIKit APIs are owned by
  the Atlantis Platform module, never referenced by Renderer or
  RenderGraph.
- **Windowed and headless rendering share the same Renderer/RHI stack.**
  Headless is a second way to produce a `RenderTarget`, not a fork of the
  rendering code.
- **No speculative abstraction.** GPU-driven rendering, neural rendering/
  shading, 3D Gaussian Splatting, and world-model workloads are future
  phases; do not let them shape Phase 1 interfaces beyond what an approved
  spec explicitly calls for.
- **Every module boundary, public API shape, threading model, and
  dependency choice is a reviewed decision**, recorded in a spec/ADR — see
  the Golden Rule.

## Module boundaries

Top-level modules: **Atlantis Core, Atlantis Physics, Atlantis Platform, Atlantis RHI,
Atlantis Vulkan Backend, Atlantis RenderGraph, Atlantis Renderer, Atlantis
Shader System, Atlantis Asset System, Atlantis World, Atlantis Connection,
Atlantis Authoring, Atlantis Remote, Atlantis CLI, Atlantis Editor, Atlantis
Gameplay SDK, Atlantis Runtime, Atlantis Tools**, and — managed, outside the native module
graph — **Atlantis C# SDK**, **Atlantis Editor App** and **Atlantis MCP**.
Atlantis MCP (Specs 0070/0071, ADR-0138) is a managed stdio client of the C#
SDK only, with its own pinned-package allow-list, closed exact/composed tools
and explicit `authoring.drain_failures` settlement before apply; it adds no
native, protocol or SDK capability (details in
[module_boundaries.md](docs/architecture/module_boundaries.md#atlantis-mcp)).
Atlantis Asset System (Spec 0012, `Approved`; extended by Spec 0015,
`Approved`, with a second asset type, scene graphs) depends on Atlantis
Core only — no RHI, Renderer, Shader System, or Atlantis World
dependency (the last verified by an include-scanning test since Spec
0015: AssetSystem must never depend on World, ADR-0053); a composition
root outside the module (a test, an example, or Atlantis Runtime, which
now does this in practice — see below) loads its CPU-side asset data
and is itself responsible for constructing any GPU resource from it.
Since Spec 0065 (with its Corrections; ADR-0129, ADR-0131 amended) its scene
serializer is lossless: `serializeSceneSource()` writes every float in its
shortest round-trip form and a camera's fog or bloom group unless it equals the
no-group default, compared bit for bit, so parsing the text gives back every
value. `cookSceneSource()` cooks text in memory through the build's own parse
and checks, and `cookSceneToMemory()` cooks an authoring document through that
text path, refusing one its text cannot represent
(`NotRepresentableInSource`); `decodeScene()` over the resulting `CookedScene`
is still the only constructor of `ValidatedSceneData`. Minting a GUID moved
here from the cooker (`guid_mint.h`, Plan 0065 J8) and is still the one minting
code (ADR-0097 D1). See [ADR-0043](docs/adr/0043-asset-system-module-boundary.md) and
[ADR-0052](docs/adr/0052-scene-asset-module-boundary-and-ownership.md)–[ADR-0054](docs/adr/0054-scene-loading-transactional-instantiation-contract.md).

**Atlantis World** (Spec 0014, `Approved`) is Atlantis's in-memory,
multi-entity scene module — `atlantis::world::World`, an index+generation-
handle slot map (`EntityId`, stable per-`World`-instance identity token)
owning `Transform`/optional `Camera`/optional `Renderable` component data
and an atomic parent/child hierarchy, plus its own TRS/matrix math
contract. It depends on Atlantis Core and, narrowly, Atlantis Asset
System — `AssetId` in component data, and, in `scene_instantiation.h`,
`ecs/entity_guid_map.h` and `access/runtime_world_access.h` alone,
`ValidatedSceneData` and `EntityGuid` (the
`SceneEntityMap` of
[ADR-0097](docs/adr/0097-guid-keyed-asset-and-entity-identity.md) D5, and the
creation-time `EntityGuidMap` of Spec 0050, and the GUID-addressed operation
boundary of Spec 0052, which also takes the scene grammar's point-light limit;
no component type, `EntityId` or
other World header names a GUID) — no RHI,
Renderer, RenderGraph, Shader System, Vulkan Backend, Platform, Runtime, or
Tools dependency in either direction. `World` never returns a reference or pointer into its own
internal storage; every accessor is by value. See
[ADR-0048](docs/adr/0048-world-scene-module-boundary-and-ownership.md)–[ADR-0051](docs/adr/0051-world-to-renderer-extraction-and-asset-resolution-boundary.md).

Atlantis Connection (Spec 0054, `Approved`) is the one client connection to a
running Runtime World: the `RuntimeConnection` interface (exactly Query /
Command / Event / Transaction, in Atlantis World's access value types), its
InProcess endpoint and the client text forms. It depends on Atlantis Core and
Atlantis World's public access and schema headers only. Atlantis CLI (Spec
0054) is a client of it and nothing else: it links Atlantis Connection only
and includes no Runtime, ECS, Platform, RHI or Renderer header (checked by
`tests/cli/cli_boundary_tests.cpp`). Neither depends on Runtime; Runtime owns
the endpoint and its executable hosts the CLI. Since Spec 0065 (ADR-0130)
Connection has a second interface, `AuthoringConnection`: the same four
concepts over the authoring document instead of the Runtime World, with closed
command, event and refusal sets (the events include `Applied{generation}`, the
Runtime's reload of an applied document), plus `open`, `apply` and `save`; its
dependency statement gains one Asset System header,
`atlantis/asset_system/scene_property_address.h` (the CLI boundary test's
allow-list). The CLI's `scene` group is a client of it; `scene apply` while the
Runtime is paused returns its pending outcome at once. See
[ADR-0105](docs/adr/0105-runtime-connection-and-cli-client.md) and
[ADR-0130](docs/adr/0130-authoring-access-interface-and-module-boundary.md).
Spec 0083 / [ADR-0144](docs/adr/0144-correlated-authoring-apply-outcomes.md)
adds tracked apply and read-only outcome lookup to AuthoringConnection.
Authoring owns document revisions and bounded outcome metadata; Runtime
reports the correlated swap result at the existing frame boundary. The same
receipt/status values serve CLI, both SDKs, MCP and Editor App; legacy apply
and Applied events retain their shape. Editor App keeps document history
after a reload failure and lets the user retry the latest document explicitly.

Since Spec 0081 (ADR-0143), Connection also owns the read-only `AssetConnection`
(`asset_connection.h`, `connection::assets` values), using the existing Asset GUID
value header. The executable-private `AssetHost` projects the cooked catalog once
at the first valid query and retains success/empty/failure until restart, outside
RuntimeHost and the scene/frame path. Remote `assets.list/get`, CLI `asset list/get`
(including `--exec`), native `gameplay::Assets`, managed `RemoteSession.Assets`, MCP's
two exact tools and Editor App's Assets tab share it. No editor-only channel or
asset writes; see [ADR-0143](docs/adr/0143-shared-cooked-asset-catalog-queries.md)
and [module boundaries](docs/architecture/module_boundaries.md#atlantis-connection).

Atlantis Authoring (Spec 0065, `Approved`; `src/authoring/`, namespace
`atlantis::authoring`) owns the authoring document while it is edited: one
`AuthoringSession` with at most one open document (a hand-authored scene's
source, or an imported scene's generated source), which every client edits
through an `AuthoringConnection`. A transaction is applied to a copy, validated
by `sceneSchema()` and the build's in-memory cook, and kept whole or refused
whole; apply cooks the document in memory and hands the decoded scene to the
host's sink; save writes a hand-authored source atomically (an imported scene is
never saved). It depends on Atlantis Asset System and Atlantis Connection only,
and includes no Runtime, ECS, Platform, RHI, Renderer, Vulkan or OS header
(checked by `tests/authoring/authoring_boundary_tests.cpp`). The
`atlantis_runtime` executable alone hosts it (`src/runtime/authoring_host.*`,
executable-private like `editor_attachment.*`), never `atlantis_runtime_host`;
Android builds the library but hosts no session. See
[ADR-0129](docs/adr/0129-authoring-document-ownership.md)–[ADR-0131](docs/adr/0131-authoring-apply-and-runtime-scene-reload.md).

Atlantis Remote (Spec 0055, `Approved`) makes a running Runtime attachable: a
loopback-TCP, JSON-lines RPC whose payload is exactly Atlantis Connection's
`RuntimeConnection` and `RuntimeControl` calls — it adds no semantics. It
depends on Atlantis Connection only, and includes no Runtime, ECS, Platform,
RHI or Renderer header. Its client half (`atlantis_remote_client`) is linked by
the `atlantis` executable (`atlantis_cli_app`, built in `src/cli/` beside the
Atlantis CLI library, whose own link list stays Atlantis Connection only) and,
since Spec 0057, by the `atlantis_gameplay_demo` example; its
server half (`atlantis_remote_server`) by the `atlantis_runtime` executable
only, never by `atlantis_runtime_host`. Like the Vulkan Backend's private WSI
code, its OS socket code is private to the module: one private header with
one translation unit per OS under `src/remote/src/os/`, and no OS type in any
public header (checked by `tests/remote/remote_boundary_tests.cpp`).
Platform's charter and the rule that only Runtime depends on Platform are
unchanged. Since Spec 0058 the protocol, `atlantis.remote/1`, has a
reference document
([docs/architecture/remote_protocol.md](docs/architecture/remote_protocol.md),
descriptive: where it and the code differ, the code is right and the
document is fixed) and a second implementation, Atlantis C# SDK; conformance
vectors generated by the C++ codec (`tests/csharp/conformance/`) keep the two
byte-identical. Changing the protocol's behaviour still needs a Spec and an
ADR superseding ADR-0106. Since Spec 0064 (ADR-0128, superseding ADR-0106 D3 in
part) `RuntimeControl` has two more calls, carried by the wire and exposed alike
by the CLI and both SDKs: `setViewportCamera` (a camera the Runtime draws from
instead of the scene's; cleared when the client that set it disconnects) and
`raycast` (the nearest Renderable a world ray hits; `NoGeometry` when the
Runtime keeps no pick geometry). They are control calls, not World verbs.
Since Spec 0065 (ADR-0130 D3) the wire also carries `AuthoringConnection` as
`authoring.*` (additive; `NoAuthoring` from a Runtime serving no session), and
`control.status` carries `sceneGeneration`. Since Spec 0066 (ADR-0132)
`RuntimeControl` has `setViewportOverlay`, carried by the wire and exposed by the
CLI (`runtime overlay set|select|clear`, `runtime step --capture --with-overlay`)
and Atlantis C# SDK: a client's Viewport overlay (Atlantis Connection's
`ViewportOverlay`, `viewport_overlay.h` — a selection the Runtime outlines from
the entities' meshes, and groups of segments, triangles and points from a closed
set, each group world or screen-constant, each primitive depth-tested or on top),
one per client within fixed limits (`InvalidRequest` over them, nothing
changed). The Runtime draws the union of every client's overlay, and a client's
overlay goes when it disconnects (Remote's server forms the union). A capture
shows no overlay unless its step request asks (`withOverlay`), and then only the
requester's own. Since Spec 0192 ([ADR-0233](docs/adr/0233-runtime-renderdoc-capture-control-and-boundary.md))
`RuntimeStatus` carries `renderDocAttached` (omitted when `false`) and
`RuntimeControl` carries frame-parked `captureRenderDoc` (`control.captureRenderDoc`,
CLI `runtime capture-renderdoc`, C# SDK `ControlSession.CaptureRenderDoc`), backed
by an executable-private zero-link Windows RenderDoc In-Application API bridge
(`src/runtime/renderdoc_capture.*`, never linked into `atlantis_runtime_host`,
zero RHI/Vulkan Backend coupling). See
[ADR-0106](docs/adr/0106-attachable-runtime-transport-and-control.md),
[ADR-0128](docs/adr/0128-remote-viewport-camera-and-raycast.md),
[ADR-0130](docs/adr/0130-authoring-access-interface-and-module-boundary.md),
[ADR-0132](docs/adr/0132-viewport-overlay-surface.md) and
[ADR-0233](docs/adr/0233-runtime-renderdoc-capture-control-and-boundary.md).

Atlantis Editor (Spec 0056, `Approved`) is one more ordinary client of a
running Runtime: Hierarchy, a schema-generated Inspector, a Viewport and a
Transform Gizmo, reaching the World only through `RuntimeConnection` and the
Runtime's lifecycle only through `RuntimeControl`. It links Atlantis
Connection and its UI library (Dear ImGui, core only, pinned; no stock backend)
only, and includes no Runtime, ECS, Platform, RHI, Renderer, Vulkan or OS
header; UI-library headers appear only under `src/editor/src/view/`, so its
public headers and models are UI-free (all checked by
`tests/editor/editor_boundary_tests.cpp`). Its input is plain values the host
derives from Platform's input events; its output is an engine-neutral UI draw
list the host hands to Renderer's overlay pass. The `atlantis_runtime`
executable hosts it (`--editor`) through an executable-private adapter
(`src/runtime/editor_attachment.*`); `atlantis_runtime_host` never links it.
Android builds the library but hosts no editor. Since Spec 0062 (E1, ADR-0123)
the editor camera is the editor's own state, never written to the World: the
host also gives it the scene camera's pose and lens and the answers to its pick
request and bounds subject, and takes back the Viewport camera, a pick request
(a world ray) and a bounds subject — plain values, request/response, one frame
deferred. Picking and bounds are `RuntimeApplication` services
(`pickRenderable()`, `renderableLocalBounds()`) over CPU mesh geometry kept only
under `BootstrapConfig::retainPickGeometry` (set by `--editor`, and since Spec
0064 by `--listen` unless `--no-pick-geometry`); they are not World verbs, and
over Atlantis Remote only `RuntimeControl::raycast` reaches picking (ADR-0128).
Since Spec 0064 (ADR-0125 D4) Atlantis Editor is frozen at E2 as the in-process
debug tool: bug fixes and changes forced by shared-surface Specs only; product
editor work targets Atlantis Editor App. Since Spec 0063
(E2, ADR-0124) its edits are Editor Transactions (a whole Gizmo drag or one
Inspector edit, addressed by Spec 0049 R7's `scene::PropertyAddress` — the one
Asset System header its include allow-list adds beside `asset_guid.h`), kept in a
client-side, per-session undo/redo history that writes forward through an
edit-target interface (one implementation, over `RuntimeConnection`) — no World
verb, no Runtime change. See
[ADR-0107](docs/adr/0107-editor-ui-library-selection.md)–[ADR-0109](docs/adr/0109-platform-input-events.md),
[ADR-0123](docs/adr/0123-editor-viewport-camera-and-picking-host-services.md)
and [ADR-0124](docs/adr/0124-editor-transaction-and-client-side-undo.md).

Atlantis Gameplay SDK (Spec 0057, `Approved`) is a client library over
`RuntimeConnection`: a reflective layer (types and fields by name or id,
component operations, transactions, subscriptions) and a typed layer
generated from the schema. It links Atlantis Connection only and includes no
World component, schema-table, ECS, Runtime, Platform, RHI, Renderer, Vulkan,
Remote or OS header, and nothing in it names a byte offset (checked by
`tests/gameplay_sdk/gameplay_sdk_boundary_tests.cpp`). Its typed bindings are
generated by the host-only Tools program `atlantis_sdk_codegen` from the
hand-authored descriptor tables and committed
(`src/gameplay_sdk/include/atlantis/gameplay/generated/`), kept current by a
staleness test; edit the table and regenerate, never the generated header.
Game logic runs in the client's own control flow: the SDK adds no callback,
scheduler, clock or plugin loading to the Runtime, and no custom components.
Nothing in the engine links it; Android builds the library. See
[ADR-0110](docs/adr/0110-gameplay-sdk-client-library-and-execution-model.md)
and [ADR-0111](docs/adr/0111-schema-generated-typed-bindings.md).

Atlantis C# SDK (Spec 0058, `Approved`) is the Gameplay SDK's model for
.NET: a managed client library (`src/csharp/Atlantis.Gameplay/`, namespace
`Atlantis.Gameplay`) with the same reflective and typed layers, speaking
`atlantis.remote/1` itself over loopback TCP. It is **not a C++ module and
not in the native dependency graph**: nothing native links it, and it calls
nothing native — it is coupled to the engine only through the protocol and
the generated bindings. It is managed code only (no P/Invoke, no native
library, no `unsafe`), targets .NET 10 with the SDK pinned by `global.json`
(10.0.1xx band), and takes zero NuGet packages (`NuGet.config` clears every
source); all three are checked by `tests/csharp/check_csharp_rules.cmake`.
Its typed bindings (`Generated/World.g.cs`) are written by
`atlantis_sdk_codegen --lang csharp` and committed with `eol=lf`, kept
current by a staleness test; edit the descriptor table and regenerate, never
the generated file. CMake builds it with `dotnet build` only when a .NET
10.0.1xx SDK is found (`cmake/AtlantisDotnet.cmake`; `ATLANTIS_REQUIRE_CSHARP`
makes its absence an error); Android never declares a C# target. Since Spec
0065 (Q8, G-b) `RemoteSession.Authoring` is a reflective `AuthoringSession`
(namespace `Atlantis.Gameplay.Authoring` for its values): scene components and
fields by name or id through the authoring schema, values as `PropertyValue`;
there are no typed bindings of the scene components and `atlantis_sdk_codegen`
is unchanged. See
[ADR-0112](docs/adr/0112-csharp-gameplay-client-transport-and-bindings.md)
and [ADR-0113](docs/adr/0113-dotnet-toolchain-and-build-integration.md).

Atlantis Editor App (Spec 0064, `Approved`; Phase 1 prototype) is the product
editor: a separate .NET 10 Avalonia application (`src/editor_app/`, namespace
`Atlantis.Editor`), **not in the native dependency graph**. Its only engine
access is Atlantis C# SDK (a project reference) over `atlantis.remote/1`; it
links no native engine code, loads nothing into the Runtime and has no host
interface of its own — it starts `atlantis_runtime` as any user would. Every
capability it needs is a call of the shared client surface, added for the wire,
the CLI and both SDKs in the same Spec; there is no editor-only method, channel
or file. Its OS calls (`user32`) are on its own windows and the Runtime's hosted
child only, never engine code. It embeds the Viewport through Platform's
child-window mode (below) and receives the Runtime's forwarded input (ADR-0126,
V-a with route R-a, adopted at the Phase 1 checkpoint and kept by Spec 0066's
input investigation). Since Spec 0066 a pick outlines the hit entity and draws a
translate Gizmo at its translation through `SetViewportOverlay`; a miss clears
both. Since Spec 0068 (ADR-0135–ADR-0137) it is the authoring editor: its
models live in a headless C# library (`Atlantis.Editor.Model`, no Avalonia, no
package) — E1/E2's models ported and held to the C++ by generated conformance
vectors (ADR-0137), beside new C# models with no C++ reference — and its
editing is two-document (ADR-0135): a drag previews on the Runtime World, every
committed edit is one authoring transaction with its apply, coalesced, and the
editor's own history (ADR-0136, structural records included) refuses steps
whose document changed elsewhere, surviving applies and clearing on
`DocumentReopened`; the panels are the Hierarchy, the reflective Inspector,
Gizmo editing and apply/save/play. Still no editor-only method, channel or file.
**Its NuGet packages are allowed under ADR-0127** (Atlantis MCP has its own
allow-list under ADR-0138): only packages on
`src/editor_app/allowed_packages.txt`, each pinned exactly in
`src/editor_app/Directory.Packages.props`, with committed `packages.lock.json`
files, locked-mode restore, its own `NuGet.config` (nuget.org, or
`ATLANTIS_NUGET_OFFLINE_FEED`), all checked by
`cmake/check_editor_app_packages.cmake`; the C# SDK's zero-NuGet rule is
unchanged. CMake declares it only with `ATLANTIS_BUILD_EDITOR_APP=ON` (default
`OFF`) and a .NET 10.0.1xx SDK; Android never. See
[ADR-0125](docs/adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md)–[ADR-0128](docs/adr/0128-remote-viewport-camera-and-raycast.md)
and [ADR-0135](docs/adr/0135-two-document-edit-and-apply.md)–[ADR-0137](docs/adr/0137-csharp-model-port-held-by-vectors.md).

Atlantis Runtime (Spec 0013, `Approved`; extended by Spec 0014,
`Approved`, and Spec 0015, `Approved`) is the actual composition root — a private
`atlantis_runtime_host` static library plus a thin `atlantis_runtime`
Windows executable, composing Platform, RHI, Vulkan Backend, Renderer,
Shader System, Asset System, and World into one fixed startup → windowed
frame loop → shutdown lifecycle. It also owns the InProcess endpoint of Atlantis
Connection (Spec 0054), and the `atlantis_runtime` executable hosts Atlantis
CLI (`--exec`). Since Spec 0055 it implements `RuntimeControl`
(`RuntimeControlHost`; pause holds command application in the one named line
of `runFrame()`, ADR-0106 D4 — since Spec 0065 the scene reload swap point is
held with it), captures frames (offscreen re-render and
readback, PNG through the existing `Stb::Stb`), and the `atlantis_runtime`
executable serves Atlantis Remote clients with `--listen` (no socket without
it). Since Spec 0056 `RuntimeApplication` accepts a frame overlay
(`FrameOverlay`, `attachOverlay()`): while one is attached, `runFrame()`
differs in exactly four named places (ADR-0108 D4) — the scene renders into a
sampleable offscreen Viewport target and the overlay's UI is drawn over the
swapchain image — and the `atlantis_runtime` executable alone links Atlantis
Editor to host it (`--editor`). Since Spec 0062 a fifth named place (ADR-0123
D1) draws the Viewport from the overlay's camera when it supplies a usable one
(exposure, fog and bloom stay the active camera's); the capture path follows
the drawn camera. Since Spec 0064 (ADR-0128 D1) the same place also draws from
a `RuntimeControl` camera when no overlay supplies one, and `atlantis_runtime
--parent-window <HWND>` (command line only, not with `--editor`) runs the
Runtime in Platform's child-window mode, its child's handle published in the
session file's `window` field (ADR-0126 D2/D3). Since Spec 0065 (ADR-0131 and
its amendments) Runtime can replace its scene: `requestSceneReload()` (the
authoring session's sink; only an explicit apply calls it) stores one pending
reload, which `runFrame()` performs at a named swap point right after the
frame's command application and under the same condition, so a pause holds it
with the commands and the held commands apply to the old World first. The swap
is all or nothing: the new scene's assets resolved reusing what is loaded, a new
bake and World access, the InProcess endpoint re-bound (the old World's queued
events and failures delivered, never dropped; no command may be pending), and,
after `waitIdle()`, every resource the new scene no longer references released.
`RuntimeStatus.sceneGeneration` counts the swaps. Since Spec 0066 (ADR-0132 D4)
`RuntimeControlHost` hands the clients' Viewport overlay to `RuntimeApplication`,
which builds the overlay's pipelines at the first non-empty overlay (never at
startup), resolves its selection each frame through the bake's GUID map, and
draws it at one further named place of `runFrame()`, right after `drawFrame()` and
before the editor's UI pass, through Renderer's second overlay input
(`Renderer::drawViewportOverlay()`, RenderGraph passes after the scene's). With
an overlay to draw, `drawFrame()` stops in `ColorAttachmentOutput` and the overlay
continues from the end states `drawFrame()` now returns, loading the target and
the frame's depth (ADR-0133: a RenderGraph binding may load an attachment instead
of clearing it; every other binding still clears); without one the call is
unchanged. A capture's re-render draws only the overlay its step request carries.
The `atlantis_runtime`
executable creates the authoring session lazily, at the first `authoring.*`
request under `--listen` or `scene` command under `--exec`, and finds the
scene's source through the committed catalog source and the build's generated
import sources — paths compiled in, a development tree only (ADR-0129).
Since Spec 0194 ([ADR-0235](docs/adr/0235-runtime-dynamic-catalog-and-scene-loading.md)),
`atlantis_runtime`'s executable-private CLI also accepts `--catalog <path>` +
`--scene-guid <guid>` (or `--scene-guid <guid>` alone against the active
catalog) with fail-fast pre-GPU `type=scene` validation; external `--catalog`
runs keep `AuthoringHost` disabled (`NoAuthoring`) by default unless explicit
paired `--catalog-source <path>` + `--assets-root <dir>` are supplied (also
required for write/project flags on external catalogs), and Windows Editor's
`Saved Scenes` builds target `--target atlantis_asset_catalog` (receipt v3,
skipping `atlantis_runtime` and shader compilation) and launch/switch on the
Editor's own `atlantis_runtime.exe` with `--catalog`/`--catalog-source` cleanup
protection (`--benchmark`, `--gate`, and `--canary` stay closed to whitelisted
scenes).
Runtime owns the loaded scene's bake
output (`world::BakedScene`, Spec 0051) and is the sole place a
`World`-driven scene is turned into `atlantis::renderer::DrawItem`s, via a
Runtime-private extraction adapter (`scene_extraction.h`/`.cpp`) — not a
public API, not shared with any
other module. `atlantis_runtime_host` exists solely for testability (its
own GPU-independent lifecycle/error-classification tests) and is not a
dependency any other top-level module may take. See
[ADR-0046](docs/adr/0046-runtime-composition-ownership-and-frame-lifecycle.md),
[ADR-0047](docs/adr/0047-runtime-host-executable-library-structure-and-test-boundary.md),
and
[ADR-0051](docs/adr/0051-world-to-renderer-extraction-and-asset-resolution-boundary.md).

**Profiling and benchmarking** (Spec 0059, `Approved`; ADR-0114..0117; operator
note [docs/process/profiling.md](docs/process/profiling.md)). Instrumentation
goes through the one Core header `atlantis/profile.h` (`ATL_PROFILE_*` macros
that expand to `((void)0)`, arguments unevaluated, unless `ATLANTIS_PROFILING`
is on; never put a side effect in a macro argument). `ATLANTIS_PROFILING`
(default `OFF`), `ATLANTIS_PROFILING_TRACY` (default `ON`, effective only with
profiling) and `ATLANTIS_GPU_MARKERS` (default `ON` on Windows) are the only
switches, all forced `OFF` on Android; a default build fetches and changes
nothing. Tracy (v0.14.1, ADR-0116) is a dependency of a profiling build only,
fetched by pinned URL and SHA-256, linked privately by Core and one Vulkan
Backend file, loopback-only; no other module names a Tracy or Vulkan profiling
type. `atlantis_runtime --benchmark <scene> [--warmup N] [--frames N]
[--resolution WxH] [--variant V] [--json] [--output P] [--baseline P] [--series]
[--gpu-timing=on|off]` writes the `atlantis.benchmark/1` document and is
executable-private; a performance number is never a test verdict. Since Spec 0060
(ADR-0118/ADR-0119) `atlantis_runtime --gate` is the executable-private,
Windows-only performance regression gate that launches child `--benchmark`
processes and judges them against a committed per-hardware-profile baseline
under `tests/performance/baselines/` (operator note
[docs/process/performance-contract.md](docs/process/performance-contract.md));
it adds no module, no dependency and no public API. The
`runFrame()` diff guard now reads: identical to its base text except added
`ATL_PROFILE_*` lines, `debugName` members and, since Spec 0061 Stage 2
(PR #266), the ten lines of the cluster-mask build and region write
(`runtime_application.cpp:1734–1743` since Spec 0066, under the `ClusterBuild`
zone), since Spec 0062 the three camera lines of place 5
(`runtime_application.cpp:1590–1592`: the `frameCamera` choice — since Spec 0064
also taking the `RuntimeControl` camera — and the two reads that take it),
since Spec 0064 the one line of the `SurfaceCreated` branch that records the
window handle (`runtime_application.cpp:1343`), since Spec 0065 the four
lines of the scene reload swap point right after the `World` zone
(`runtime_application.cpp:1322–1325`: its comment and
`if (pendingSceneReload_.has_value() && !commandsHeld_) performPendingSceneReload();`)
since Spec 0066 the fourteen lines of the Viewport overlay's named place
(`runtime_application.cpp:1982–1991`: its comment, the scene's final state, the
overlay's draw list, and the `drawFrame()` call's first two lines, which keep its
returned end states and stop in `ColorAttachmentOutput` when an overlay follows;
and `2012–2015`: the `drawViewportOverlayInto()` call)
and, since Spec 0067 (ADR-0134 D2), the ten lines of the lit-entity skip in the
extraction loop (`runtime_application.cpp:1915–1920`: its comment; `1927–1928`:
the `checkInvertibleNormalTransform()` call and its test; `1933–1934`: the
skip's log message);
a further frame-path change enumerates its `runFrame()` lines in its PR.

**Atlantis Platform** is the per-OS windowing/surface/lifecycle
abstraction — it is to *operating systems* what RHI is to *graphics
backends*: an interface with concrete per-OS implementations (Windows
Platform, Android Platform, Linux Headless Platform per ADR 0361, and — future, not implemented — iOS
Platform). It owns Win32/Android NDK/(future) UIKit/Linux WSI types so nothing else
has to. Since Spec 0056 its events include pointer, wheel, key and text input
as plain values (Windows emits them; Android none in v1; ADR-0109) — no
other module reads OS input. Since Spec 0064 (ADR-0126 D1) Windows Platform has
a child-window mode: given `WindowOptions::parent`, it creates its window
`WS_CHILD` under that borrowed handle at the parent's client size (and reports
that extent right after `SurfaceCreated`), never takes activation, re-posts
pointer, wheel and key messages to the parent, and reports the parent's loss as
a close request. It still owns and destroys the child (ADR-0013); Android
ignores the field.

The hard boundary rule: **Renderer must not directly depend on Win32, the
Android NDK, GLFW/SDL, `VkSurfaceKHR`, or `VkSwapchainKHR`** (or any `Vk*`
type, or the Vulkan Backend module directly). It depends only on RHI,
RenderGraph, and Core. Only the Vulkan Backend module may include Vulkan
headers. Platform-specific window creation, destruction, and event-loop
handling belong solely to the Atlantis Platform module. A graphics
backend may additionally have a **private WSI boundary** including the
OS headers its own graphics API's platform-surface extension requires
(for Vulkan: `vulkan_win32.h`/`vulkan_android.h` and the OS SDK headers
those declarations need) — strictly to consume Platform's
`NativeWindowHandle` (borrowed, not owned) and produce a `VkSurfaceKHR`;
those OS-specific types stay private to that WSI boundary and never reach
RHI's public API, Renderer, or RenderGraph. See
[ADR-0005](docs/adr/0005-platform-module-multi-os-windowing.md).
**RHI does not depend on Atlantis Platform either** — it receives an
opaque native-surface handle (produced by Platform, threaded through
Runtime) at `Presentation`-creation time and never references Platform's
types, keeping Platform and RHI siblings composed by Runtime rather than
coupled to each other.

Full per-module responsibility/dependency/ownership detail — drafted as a
`PROPOSED`, not-yet-approved architecture baseline — lives in
[docs/architecture/module_boundaries.md](docs/architecture/module_boundaries.md),
with the boundary decisions themselves recorded in
[ADR-0001](docs/adr/0001-rhi-backend-independence.md),
[ADR-0002](docs/adr/0002-presentation-rendertarget-unification.md), and
[ADR-0005](docs/adr/0005-platform-module-multi-os-windowing.md) (all
`Proposed`, not `Accepted`). Treat that document as the detailed
reference; this section is the summary an agent should hold in mind by
default.

## C++ coding conventions

- **Standard:** C++20. Do not rely on compiler-specific extensions.
- **Files:** one primary type (or tightly-coupled cluster) per header/
  source pair; `snake_case.h` / `snake_case.cpp`; `#pragma once` header
  guards.
- **Naming (proposed default — confirm before the first real module
  lands):** types/classes/structs/enums in `PascalCase`; functions and
  methods in `camelCase`; member variables in `camelCase` with a trailing
  underscore (`value_`); constants and enumerators in `PascalCase`;
  namespaces in `lower_snake_case` (`atlantis`, `atlantis::rhi`,
  `atlantis::rg`, `atlantis::platform`, ...) mirroring the module list
  above.
- **Formatting:** no `clang-format` configuration exists yet (tracked as
  an open question in [docs/process/ci-strategy.md](docs/process/ci-strategy.md));
  until one is checked in, match surrounding code rather than inventing a
  new style per file.
- **Includes:** own header first, then C++ standard library, then
  third-party, then project headers, each group blank-line separated. No
  `using namespace` in headers.
- **`auto`:** prefer explicit types in public API signatures (return types,
  parameters); `auto` is fine for local variables where the type is
  obvious from the initializer (iterators, lambdas).
- **Ownership types over raw ownership:** no raw `new`/`delete` outside an
  allocator's own implementation; prefer RAII types, smart pointers, and
  standard containers.

## Error handling

- **Programmer errors are assertions, not error returns.** A violated
  precondition/invariant fails fast (assert/abort in debug); it is not
  silently handled or swallowed.
- **Recoverable runtime errors use explicit result/error types, not
  exceptions**, in Core, RHI, RenderGraph, Renderer, and Runtime — this
  matches Vulkan's own error model (`VkResult`) and keeps the render path
  exception-free. Whether offline tooling (Shader System compilation,
  asset pipeline, Tools) may use exceptions is left to that module's own
  spec — it is not part of the render path.
- **Every `VkResult` is checked.** No Vulkan call's return value is
  discarded, including ones "expected" to always succeed.
- Vulkan Validation Layer output is treated as an error, not advisory
  logging — see Vulkan-specific rules below.

## Ownership and lifetime rules

- **RAII by default.** Every resource (heap memory, GPU handle, file
  handle, thread) has one clear owner type responsible for its release.
- **Borrowed access never implies ownership transfer.** Passing a raw
  pointer/reference/view means "you may use this, you do not own it."
  Ownership transfer is expressed by moving an owning type or returning by
  value, never implied by convention alone.
- **No global mutable engine-state singletons** (no global `Device`, no
  global `RenderTarget`, no global scene state). Ownership lives in the
  composition root (Runtime) and is threaded down explicitly. A narrowly-
  scoped, deliberate exception may exist for logging/diagnostics
  infrastructure in Core — that is a stated exception, not a precedent for
  further singletons. There are two: the log sink and, since Spec 0059
  (ADR-0114 D5), the profiling recorder (`atlantis/profile_recorder.h`),
  which holds measurements only, never influences engine behavior and is
  frame-thread-only.
- Subsystem-specific ownership models (e.g., how RHI resources and
  `RenderTarget`s are owned) are decided by that subsystem's own spec/ADR,
  not invented ad hoc in implementation — see
  [ADR-0003](docs/adr/0003-resource-rendertarget-ownership-model.md) (currently
  `Proposed`) for the RHI baseline.

## Threading rules

- **Phase 1 baseline is single-threaded frame orchestration**: Runtime's
  event loop, `Presentation` acquire/present, RenderGraph construction, and
  RHI command recording all happen on one logical thread. See
  [docs/architecture/threading.md](docs/architecture/threading.md) and
  [ADR-0004](docs/adr/0004-phase1-threading-baseline.md) (both `Proposed`).
- **Every type used across threads documents its thread-safety contract**
  at its public API — one line in the header ("not thread-safe", "safe for
  concurrent reads", etc.) is enough, but silence is not an acceptable
  contract.
- Do not add multi-threaded submission, a job/task system, or lock-free
  data structures ahead of a spec that actually needs them — see
  Architecture principles (no speculative abstraction).

## Vulkan-specific rules

- **Validation Layers are always enabled** in debug builds and in any CI
  job that touches a GPU. A validation error or warning fails the build/
  test, it is not logged and ignored — see
  [docs/process/ci-strategy.md](docs/process/ci-strategy.md) and
  [docs/process/testing-strategy.md](docs/process/testing-strategy.md).
- **Only the Vulkan Backend module may include Vulkan headers or reference
  `Vk*` types.** See [ADR-0001](docs/adr/0001-rhi-backend-independence.md).
- **No global `VkInstance`/`VkDevice` singleton.** These are owned by the
  RHI `Device` construction path and passed down explicitly.
- **No direct `vkCmd*` calls outside the Vulkan Backend's `CommandList`
  implementation.** All command recording goes through RHI/RenderGraph.
- **Swapchain (`VkSwapchainKHR`) lifetime and recreation logic lives
  entirely inside the `Presentation` implementation** — see
  [ADR-0002](docs/adr/0002-presentation-rendertarget-unification.md). Renderer
  never sees a swapchain object.
- **Platform-specific WSI surface creation** (`vkCreateWin32SurfaceKHR` /
  `VK_KHR_win32_surface` on Windows, `vkCreateAndroidSurfaceKHR` /
  `VK_KHR_android_surface` on Android) happens inside the Vulkan Backend's
  `Presentation` implementation, consuming the opaque native handle
  Atlantis Platform produced — never inside Atlantis Platform itself, and
  never inside Renderer. Headless device creation (`enablePresentation = false`,
  ADR 0361) omits `VK_KHR_surface`, platform surface extensions, and
  `VK_KHR_swapchain` entirely so offscreen Vulkan rendering works on headless
  Linux (including Mesa `lavapipe`) and Windows without a display server.
  Future Linux desktop WSI (`VK_KHR_xcb_surface` / `VK_KHR_wayland_surface`)
  and iOS/MoltenVK (`VK_MVK_ios_surface` / `VK_EXT_metal_surface`) follow the
  same pattern once approved; not implemented now.
- GPU memory management strategy (VMA vs. a hand-rolled suballocator) is
  **not yet decided** — an open question for the RHI/Vulkan Backend spec,
  not to be picked implicitly by whichever code needs an allocation first.

## Testing requirements

- Every new piece of GPU-independent logic (render graph scheduling, RHI
  bookkeeping, math/containers) gets unit tests that run without a Vulkan
  device — see [docs/process/testing-strategy.md](docs/process/testing-strategy.md).
- Any change to rendered output requires image regression tests — the
  harness exists (Spec 0011, `Approved`, `tests/image_regression/`); any
  golden-image diffs in the PR were reviewed by a human, not
  auto-accepted, and categorized per
  [ADR-0042](docs/adr/0042-image-regression-testing-comparison-methodology-and-test-ownership-boundary.md)'s
  golden-update-reason rule. This is currently a **local/manual** gate —
  no CI pipeline exists yet — so it's run and reported by whoever opens
  the PR, alongside a clean Vulkan Validation Layers run.
- A change to the frame path - the paths in
  [tests/performance/applicability.txt](tests/performance/applicability.txt),
  which `atlantis_runtime --gate --applies` evaluates - runs the performance
  gate (`atlantis_runtime --gate --json`, Spec 0060, ADR-0118/ADR-0119,
  operator note [docs/process/performance-contract.md](docs/process/performance-contract.md))
  and reports its verdict, or states N/A with the reason (no baseline for the
  machine's hardware profile is `incomparable`, not a pass). Like image
  regression it is a **local/manual** gate: no CI runs it and no CTest asserts a
  measured time. A committed baseline under `tests/performance/baselines/` is
  changed only by a dedicated, human-reviewed PR that names one reason
  category (performance change, reference-environment change, approved
  rebaseline, initial baseline). **An agent never records, refreshes or
  commits a baseline without an explicit human instruction**, and never edits
  the policy numbers in `tests/performance/gate_policy.json` to make a gate
  pass.
- No PR merges with failing tests, or with validation-layer warnings/
  errors on any GPU-touching path.
- Build and run focused tests after meaningful implementation changes, and
  complete the final applicable checklist. Reuse unaffected evidence only
  under Execution and feature convergence; no automatic full-suite rerun for
  a documentation-only update or unchanged input.

## Git workflow

- `main` is protected: no direct pushes or commits by anyone, human or
  agent. All changes land via PR, cut from a branch off `main`.
- Branch prefixes: `spec/`, `plan/`, `feature/`, `fix/`, `docs/`, `chore/`
  — `<slug>` matches the corresponding spec/plan filename for
  traceability. Commit messages use
  [Conventional Commits](https://www.conventionalcommits.org/) prefixes
  (`feat:`, `fix:`, `docs:`, `refactor:`, `test:`, `chore:`, `spec:`,
  `plan:`, `adr:`).
- An agent opens PRs but never merges them, and never pushes to `main`.
  Full detail: [docs/process/git-workflow.md](docs/process/git-workflow.md).

## Repository map

- [README.md](README.md) — project overview
- [docs/](docs/) — architecture records (as-built) and process docs
- [docs/specs/](docs/specs/) — proposed work, pre-implementation
- [docs/plans/](docs/plans/) — approved implementation plans
- [docs/adr/](docs/adr/) — architectural decision records
- `src/`, `tests/` — currently empty placeholders; their internal structure
  is itself an architectural decision and will be established by the first
  approved spec + plan + ADR, not invented ahead of time

## Documentation and code comments

Applies repository-wide. Rationale: [Spec 0004](docs/specs/0004-context-efficiency-guidelines.md)
and [Spec 0033](docs/specs/0033-documentation-lifecycle-and-compaction.md).

**Documentation:**

- Each information class has one authoritative home:

  | Information | Home |
  |---|---|
  | Problem, scope, requirements, non-goals | Approved Spec |
  | Architectural decision and rationale | Accepted ADR |
  | Implementation order, expected files, verification mapping | Approved Plan |
  | Review discussion and approval evidence | Reviewing PR |
  | Implementation deviations, commands, results, hardware, test counts | Implementation PR |
  | As-built architecture | `docs/architecture/` and current source |
  | Repository-wide governance and coding rules | This file |

- Other documents use a short summary and a link. Repeat a repository rule
  only to state a narrower, feature-specific constraint. Requirements should
  not be restated as duplicate design, review-decision, and acceptance lists.
- Navigation documents (README, blueprint, registries) contain current index,
  status, dependency, and roadmap information with evidence links. Update stale
  entries in place; keep review transcripts, implementation logs, and historical
  priority-change narration in Git/PR history.
- Approval metadata contains status and a concise reviewer/date/PR reference.
  Record the distinct joint Spec+Plan review once in the Plan, naming both
  documents and linking the evidence; the workflow gates above remain binding.
  Specs, Plans, and ADRs do not become implementation journals.
- Plans describe ordered changes and verification. Complete source files,
  implementation-ready function bodies, large candidate diffs, and exhaustive
  test inventories belong in code and PRs. Small pseudocode or normative layout
  fragments are appropriate when needed to resolve an ambiguity.
- Draft corrections are folded into the text. After approval and implementation
  start, semantic changes require reviewed revisions/follow-up Specs/Plans.
  Nonsemantic file-list/sequencing adjustments use the narrow PR approval rule
  in Execution and feature convergence; keep the original documents intact.
  Changed architectural decisions require superseding ADRs; Accepted ADRs are not
  rewritten or compacted in place.
- Editorial compaction of completed Specs/Plans requires a reviewed Plan naming
  the files, preserved semantics and links, and a reference to the compaction PR.
  In-flight work is excluded. Spec 0033's pilot must be accepted before later
  Plans propose broader batches; no unattended historical rewrite is authorized.
- Read documentation proportional to the task. Required task reading and this
  file's full-read requirement remain in force.
- Concision never justifies omitting required requirements, constraints,
  rationale, risks, verification, or governance status. Preserve public-API
  contracts completely. Compactness is a review judgment, with no mechanical
  line, word, token, size, or comment-density threshold.

**Code comments:**

- **Keep generated code comments concise — prefer a single line.** Omit
  comments whenever clear naming, structure, and types already convey the
  intent. When a comment is needed, distill it to one tight line stating *why*;
  use multi-line comments only when a required public-API contract or complex
  synchronization/lifetime invariant genuinely cannot fit on one line.
- A comment explains what the code cannot: non-obvious rationale,
  invariants, ownership/lifetime/borrowing rules, thread-safety
  contracts, protocol/platform requirements, or easy-to-misuse
  behavior — not what clear naming, structure, and types already say.
  Prefer a better name, type, or a small extracted function before
  reaching for a comment.
- Required public-API contract documentation — thread-safety (see
  Threading rules), ownership/lifetime (see Ownership and lifetime
  rules), error semantics (see Error handling) — stays fully
  documented; this narrows *how* it is written, never *whether*.
- Complex algorithms, Vulkan synchronization, WSI boundary code,
  resource lifetime, and non-obvious workarounds keep comments
  sufficient to understand them, with a link to the backing spec/ADR
  where one exists.
- Update or remove a comment in the same change that makes it stale —
  a stale comment is worse than none.
- Never trade correctness or completeness of a documented contract for
  brevity.

## Definition of Done

See [docs/process/definition-of-done.md](docs/process/definition-of-done.md).
No PR is complete until every applicable item is checked.

## When you're unsure

Escalate the concrete unresolved architectural, scope or acceptance decision
with evidence and a recommendation. Continue independent authorized work.
Ordinary implementation and helper repairs within the approved boundaries
do not require a new permission request.
