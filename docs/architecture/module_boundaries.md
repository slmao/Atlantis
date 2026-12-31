# Module Boundaries

> **Status: PROPOSED — pending spec/ADR approval. Not as-built.** See the
> status note in [overview.md](overview.md) and
> [docs/architecture/README.md](README.md).
>
> **Revised 2026-08-02** for the Windows/Android (primary) + iOS (future)
> platform decision: adds **Atlantis Platform** as a module, and updates
> Renderer/RHI/Vulkan Backend/Runtime boundaries accordingly. Linux is not
> a target platform. See
> [ADR-0005](../adr/0005-platform-module-multi-os-windowing.md).

For a higher-level overview connecting these modules to Atlantis's
conceptual architecture and current build status, see
[engine_architecture.md](engine_architecture.md) — this document remains
the authoritative source for per-module responsibility, dependency, and
ownership detail.

Each module below is documented as: responsibilities, allowed/forbidden
dependencies, ownership, public/private boundary, and future extension
points. None of these modules exist yet — this is the boundary they must
be built against once each gets its own approved spec.

---

## Atlantis Core

**Responsibilities:** math (vectors, matrices, quaternions), containers,
memory allocators, logging, assertions, non-graphics/non-windowing
platform-independent utilities (e.g. time, minimal file I/O abstractions
where they don't require OS-specific windowing/lifecycle knowledge), and the
descriptive schema vocabulary `atlantis::schema` (`TypeId`/`FieldId`,
type/field/enum descriptors; [ADR-0099](../adr/0099-engine-schema-core-and-descriptor-vocabulary.md)),
whose descriptor tables the owning modules author.

**Depends on:** nothing in Atlantis. Standard library and, where an
approved spec calls for it, a small number of foundation-level
third-party libraries (each such addition is itself a "new dependency"
under [AGENTS.md](../../AGENTS.md) and needs its own spec/ADR).

**Depended on by:** every other module.

**Ownership:** Core types are value types or explicitly-owned RAII types;
Core does not define any GPU, windowing, or OS-lifecycle concept and
therefore has no GPU/window/platform lifetime story.

**Public/private boundary:** everything Core exports is meant for reuse
across modules; there is no "internal-only" Core surface by design — if
something is Core-internal, it isn't in Core's public headers.

**Profiling (Spec 0059, ADR-0114):** Core also owns the profiling API
`atlantis/profile.h` (`ATL_PROFILE_*` macros that expand to `((void)0)`, arguments
unevaluated, unless `ATLANTIS_PROFILING` is on), the in-process recorder
(`profile_recorder.h`) and the nearest-rank statistics (`profile_stats.h`). The
recorder is global diagnostics state, frame-thread-only, and the second instance
of the AGENTS.md logging/diagnostics exception (after the log sink); it holds
measurements only and never influences engine behavior. Core links the Tracy
client privately under `ATLANTIS_PROFILING_TRACY` (ADR-0116); no Core header
names a Tracy or Vulkan type.

**Extension points:** allocator strategy, job/task system (if one is
introduced) are both explicitly *not decided here* — flagged as open in
[threading.md](threading.md).

---

## Atlantis Physics

**Status: Approved and implemented (P0 + P1 + P2 + P3 + P4-A + P4-B + P5 + Spec 0364)** ([Spec 0344](../specs/0344-physics3d-jolt-p0-foundation.md), [ADR 0378](../adr/0378-jolt-physics3d-module-capi-and-linux-stage1-amendment.md), [Spec 0348](../specs/0348-physics3d-p1-gameplay-core.md), [ADR 0382](../adr/0382-physics3d-p1-filtering-queries-and-deterministic-events.md), [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md), [ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md), [Spec 0354](../specs/0354-physics3d-p3-character-controller.md), [ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md), [Spec 0356](../specs/0356-physics3d-p4a-joints-and-constraints.md), [ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md), [Spec 0359](../specs/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md), [ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md), [Spec 0361](../specs/0361-physics3d-p5-threading-snapshots-and-batch-ai.md), [ADR 0395](../adr/0395-physics3d-p5-multithreading-snapshots-determinism-and-batch-worlds.md), [Spec 0364](../specs/0364-physics3d-entity-lifecycle-batch-hierarchy-and-snapshot-geometry.md), [ADR 0397](../adr/0397-physics3d-entity-binding-retirement-batch-hierarchy-capi-and-snapshot-geometry-hash.md)).

**Responsibilities:** deterministic CPU-only 3D rigid-body, two-body constraint, articulated ragdoll, wheeled vehicle & virtual character simulation backed privately by pinned Jolt Physics `v5.7.0` (`cmake/AtlantisJolt.cmake`, MIT, `CROSS_PLATFORM_DETERMINISTIC=ON`, `JobSystemSingleThreaded` default with opt-in intra-world `JPH::JobSystemThreadPool` via `workerThreadCount` `1..16` / auto and thread-order-invariant contact reconciliation). Owns ref-counted process-global Jolt allocator/Factory registration, independent per-world `PhysicsSystem` instances, generation-validated `(worldId, slot, generation)` handle tables for bodies, cooked `ShapeHandle`s, `CharacterHandle`s, `JointHandle`s, `RagdollHandle`s, and `VehicleHandle`s, `EntityRef` associations, 3-ObjectLayer BroadPhase mapping + non-truncated 32-bit bidirectional `(layerBits, collisionMask)` filtering (`JPH::CollisionGroup`), ref-counted `OnContactValidate` connected-body & ragdoll-pair collision suppression, atomic pre-validated batch commands (Static/Dynamic/Kinematic Box/Sphere/Capsule/`ConvexHull`/`StaticTriangleMesh`/`HeightField`/`StaticCompound` bodies, `LocalCenter` entity-origin vs COM separation, positive scale & no-shear validation, `LinearCast` CCD, `AddImpulse`, 1-step `AddForce`, `SetVelocity`, deferred `MoveKinematic`, `Teleport`), deterministic `Fixed`/`Hinge`/`Distance`/Spring/`SixDOF` two-body constraints (`JPH::Body::sFixedToWorld` world anchoring, `LocalToEntity` COM compensation, auto-detachment before `DestroyBody`, runtime motors/limits/springs/friction, post-step Lagrange-multiplier break evaluation), stabilized `JPH::Ragdoll` articulated limb hierarchies (`1..64` parts, `SwingTwist`/`Hinge`/`Fixed`, restored 32-bit `BitmaskGroupFilter`, limb query metadata, `Disabled`/`Kinematic`/`Powered`/`Dynamic` pose drive & impulses), `JPH::VehicleConstraint` + `JPH::WheeledVehicleController` (`1..16` wheels, `PhysicsStepListener` lifecycle, trigger-safe 32-bit `VehicleWheelBodyFilter` across `Ray`/`CastSphere`/`CastCylinder`, engine/transmission/differentials/anti-roll, chassis-destroy auto-detachment), feet-anchored `JPH::CharacterVirtual` capsules with deterministic inner rigid-body query/CCD proxies, `CharacterVsCharacterCollisionSimple`, slope clamping, stair step-up, stick-to-floor, moving-platform velocity inheritance, dynamic-body pushing, jump buffer/coyote time, Root Motion displacement consumption & immediate `RefreshContacts` teleport, deterministic offline shape cooking/restoration into versioned `.aphysshape` envelopes (`JPH::Shape::SaveWithChildren`/`sRestoreWithChildren`) with fingerprint/hash invalidation, pure-CPU `extractDebugSegments` (bodies, character capsules without double-drawing inner proxies, `DebugFlagJoints`, and `DebugFlagVehicles`), tick-guarded 4-stage stepping (kinematic/force/ragdoll/vehicle controls -> characters -> `PhysicsSystem::Update` -> post-step break checks & unified deduplicated Contact/Trigger reconciliation), handle-sorted body/character/joint/ragdoll/vehicle state readback (including sleep-transition writeback), batched deterministic spatial queries (`Raycast`, `Overlap`, `ShapeCast`), versioned `APSN` v2 binary state snapshots (`PhysicsSystem` `Global|Bodies|Contacts`, canonical per-slot constraints, `CharacterVirtual`, and Atlantis wrapper/reconciler state) with atomic immutable collision-geometry & structural-binding `topologyHash` rollback (explicitly rejecting v1 blobs), canonical padding-free 64-bit FNV-1a state digest + `PhysicsDeterminismInfo` provenance verified bit-for-bit across Windows x64 MSVC and Linux x64 GCC 13, and inter-world parallel `PhysicsWorldBatch` (`1..256` independent single-threaded worlds across `0..16` persistent C++20 worker threads with selective `activeMask` stepping and parallel broadcast/per-world snapshot reset).

**Depends on:** Atlantis Core only (plus privately linked `Jolt::Jolt` when `ATLANTIS_ENABLE_PHYSICS_JOLT=ON`, and private `Threads::Threads` on POSIX targets — zero OS headers in public headers).

**Depended on by:** `atlantis_runtime_capi` (`src/runtime/capi/`, privately — exposing standalone opaque `AtlantisPhysicsWorld*` and `AtlantisPhysicsBatch*` over C ABI `v1.34`–`v1.45` with 45 `atlantis_physics_*` exports without `AtlantisRuntime*` or Vulkan, RenderGraph debug line submission via `atlantis_rt_set_debug_lines` / `RuntimeApplication::setViewportOverlay`, and additive C ABI `v1.46` `atlantis_rt_get_entity_binding_states` / `AtlantisEntityBindingStateV1` powering `O(1)` `Physics3DHost` Live writeback & ECS generation-bound retirement), `atlantis_asset_cooker_lib` (`src/tools/asset_cooker/`, privately under `ATLANTIS_ENABLE_PHYSICS3D` for offline `cook-physics` shape caching — zero mutual dependency with `Atlantis::AssetSystem`), and `tests/physics/`.

**Forbidden:** zero `<Jolt/...>`, Vulkan, RHI, Renderer, RenderGraph, Platform, AssetSystem, World, Runtime, Editor, or OS headers in `src/physics/include/`; zero graphics/platform/world/runtime dependencies in `src/physics/src/` (verified by `tests/physics/module_boundary_tests.cpp`).

**Public/private boundary:** public headers under `src/physics/include/atlantis/physics/` expose Atlantis value/handle/result types only; Jolt types remain strictly private to `src/physics/src/`.

---

## Atlantis Platform

**Responsibilities:** the per-OS windowing/surface/lifecycle abstraction.
Owns window/view creation and destruction, the OS event/message pump,
input event delivery, and app-lifecycle signaling (e.g. pause/resume,
surface created/destroyed). Exposes an **opaque native surface handle**
to its caller (Runtime) — nothing about that handle's internal shape is
visible outside Platform and whatever RHI/Vulkan Backend code consumes it.

**Concrete implementations (Phase 1 + future):**
- **Windows Platform** — Win32 window + message loop.
- **Android Platform** — Android NDK / `ANativeWindow`, Activity/Surface
  lifecycle callbacks (likely via `android_native_app_glue` or an
  equivalent — not decided by this document).
- **iOS Platform (future, not implemented)** — UIKit `UIView`/
  `CAMetalLayer`. Not started, not designed; named only to communicate
  direction.

**Depends on:** Core, and the target OS's native platform headers
(`Win32`, Android NDK, future UIKit) — each concrete implementation
depends only on *its own* OS's headers, never another OS's.

**Depended on by:** Runtime (owns a Platform instance for the OS being
built for). **Nothing else** — RHI, Vulkan Backend, RenderGraph, and
Renderer never depend on Atlantis Platform. See Forbidden, below.

**Forbidden:** no Vulkan header, no `Vk*` type, anywhere in Platform. No
graphics-API knowledge at all — Platform doesn't know Vulkan exists. No
dependency on RHI, RenderGraph, or Renderer.

**Ownership:** owns the native window/view/surface for its full lifetime,
including OS-driven destruction/recreation (e.g. Android backgrounding).
Runtime owns the Platform instance itself.

**Public/private boundary:** public surface is lifecycle (create/
destroy/pump-events), an opaque native-surface-handle accessor, and
lifecycle event delivery (e.g. "surface became invalid," "app paused").
Since Spec 0056 (ADR-0109) the event set also carries input — pointer move
and button, wheel, a closed Platform-defined key set with modifiers, and text
(one UTF-8 code point per event) — as plain values in framebuffer pixels;
Windows Platform emits them from its message pump, Android Platform none in
v1. No other module reads OS input.
OS-specific types (`HWND`, `ANativeWindow*`, ...) never cross this public
surface — see [resource_lifetime.md](resource_lifetime.md) for how
surface invalidity is expected to propagate.

Since Plan 0059 (ADR-0117 D2) `initialize` has an additive overload taking
`WindowOptions{requestedClientSize}`: Windows Platform creates the window at
exactly that client size (DPI-adjusted, and not clamped to the monitor); Android
Platform ignores it. The original `initialize()` is unchanged. Under profiling,
Windows Platform publishes the display refresh rate into the Core recorder.

Since Spec 0064 ([ADR-0126](../adr/0126-viewport-embedding-and-input-routing.md)
D1) `WindowOptions` also takes `parent`, a borrowed `NativeWindowHandle`:
Windows Platform then creates its window `WS_CHILD | WS_CLIPSIBLINGS` under
that handle at the parent's client size, reports that extent right after
`SurfaceCreated`, never takes activation from its host (`MA_NOACTIVATE`),
re-posts pointer, wheel and key messages to the parent in the parent's client
coordinates (route R-a), reports `WindowResize` when the host resizes it and
`WindowCloseRequested` when the parent is destroyed, and refuses a handle that
is not a window (`WindowCreationFailed`). Ownership is unchanged: Platform
creates, owns and destroys the child and never the parent; Vulkan WSI consumes
the child as any window. Android Platform ignores the field. Only the Windows
translation unit names Win32 types. Since
[Spec 0235](../specs/0235-m5-android-csharp-host-and-apk.md) and
[ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md),
`PlatformEvent` adds `TouchChanged` (`TouchPhase`), and `Atlantis Platform`
adds an NDK-header-free external-host FIFO queue and `SurfaceDestroyed`
acknowledgment barrier (`android_external_host.h/.cpp`, compiled unconditionally
for Windows unit tests) so `android_platform.cpp` supports external managed
`Activity` hosting alongside the unchanged `android_native_app_glue` path.

**Extension points:** iOS Platform (future, not designed). Exact shape of
the opaque native-surface-handle type, and exact shape of lifecycle event
delivery (callback vs. polled-at-frame-boundary vs. queue) are **not
decided by this document** — see
[ADR-0005](../adr/0005-platform-module-multi-os-windowing.md) and
Open Questions in [threading.md](threading.md).

---

## Atlantis RHI

**Responsibilities:** the backend-agnostic Render Hardware Interface —
`Device`, command recording (`CommandList`/`CommandBuffer`), resources
(`Buffer`, `Texture`, `Sampler`), pipeline/pipeline-state objects,
`RenderTarget`, the `Presentation` abstraction, and synchronization
primitives (fence/semaphore-equivalents), all as opaque interfaces/handles.

**Depends on:** Core only.

**Depended on by:** Vulkan Backend (implements it), RenderGraph, Renderer
(both consume it, never the Vulkan Backend directly), Runtime (creates a
`Device` and a `Presentation` instance to wire the frame loop).

**Forbidden:** no `Vk*` type, no Vulkan header, anywhere in RHI's public
surface. No windowing-library type (GLFW/SDL) and **no Atlantis Platform
type** (Win32/Android NDK/future UIKit) anywhere in RHI — `Presentation`
creation accepts an opaque native-surface handle as a parameter, not a
`Platform` object. See
[ADR-0001](../adr/0001-rhi-backend-independence.md).

**Ownership:** RHI defines the *interface* for resource/RenderTarget
lifetime; it does not itself decide caching/pooling policy. See
[resource_lifetime.md](resource_lifetime.md).

**Public/private boundary:** RHI's public surface is the interfaces
listed above. Anything backend-specific (Vulkan object handles, extension
usage, WSI surface-creation calls) is private to Vulkan Backend and never
appears in an RHI header. Since Spec 0056 (ADR-0108 D3) an `OffscreenTarget`
can be created sampleable (`OffscreenTargetCreateParams::sampled`) and its
`RenderTarget` bound as a sampled texture, and a `CommandList` sets a scissor
rectangle (`Rect2D`) and draws an index range with a vertex offset.

Since Plan 0059 (ADR-0115) the interfaces carry additive instrumentation: a
trailing `std::string_view debugName` on the creation parameter structs, and
non-pure `CommandList::beginRegion`/`endRegion`/`setDebugName` (no-ops by
default). Both are present in every build configuration, so no public layout or
virtual set depends on a build option. No Vulkan or Tracy type appears.

Since Spec 0066 ([ADR-0133](../adr/0133-attachment-load-after-the-scene.md)
D1) an attachment can keep what an earlier scope stored instead of being
cleared: `rhi::AttachmentLoad { Clear, Load }` and a six-parameter
`CommandList::beginRendering()` overload choosing it per attachment. The
overload is not pure: by default it forwards both-`Clear` to the four-parameter
call and treats any `Load` as a programmer error, so an implementation that
cannot load stays valid. Loading requires the earlier writes to be made visible
first; RenderGraph records that barrier.

**Extension points:** a second backend (a native Metal backend for future
iOS is the one named candidate — see
[overview.md](overview.md#windowed-vs-headless-the-shared-path-across-platforms))
implementing the same interfaces is the reason this boundary exists, but
is explicitly **out of scope for Phase 1** — do not add abstraction knobs
"for" a backend that isn't being built (per
[AGENTS.md](../../AGENTS.md) Phase 1 constraints).

---

## Atlantis Vulkan Backend

**Responsibilities:** the concrete, sole-for-Phase-1 implementation of
every RHI interface using Vulkan, targeting both Windows and Android.
Owns all `Vk*` objects, all Vulkan extension usage — including the
platform-specific WSI surface extensions (`VK_KHR_win32_surface`,
`VK_KHR_android_surface`) — and the `VkSwapchainKHR`-backed implementation
of RHI's `Presentation` interface.

**Depends on:** RHI (implements its interfaces), Core, the Vulkan SDK/
loader. **Does not depend on Atlantis Platform** — it receives the same
opaque native-surface handle RHI's `Presentation` interface defines
(produced by Platform, passed through Runtime) and internally dispatches
to the correct WSI extension based on which platform/handle variant it
was given.

**Depended on by:** Runtime (only to select/construct the backend at
startup — Runtime talks to it through RHI interfaces afterward, not
concretely). Nothing else depends on it; RenderGraph and Renderer never
reference it.

**Ownership:** owns the lifetime of every native Vulkan object it creates
in service of an RHI handle; when an RHI handle is destroyed, the backend
tears down the corresponding Vulkan object(s).

**Public/private boundary:** its public surface *is* RHI's interfaces
(via implementation) plus whatever narrow construction API Runtime needs
to stand up a `Device`/`Presentation` at startup. No `Vk*` type crosses
that construction API's return values — callers get back RHI handles.

Since Plan 0059 (ADR-0115) the backend alone uses `VK_EXT_debug_utils` (an
optional instance extension, `ATLANTIS_GPU_MARKERS`) to name objects and label
regions, and, under `ATLANTIS_PROFILING`, owns an Atlantis timestamp query pool
and a pipeline-statistics query, read back after the existing per-frame fence
wait (no new wait), and the Tracy Vulkan context. Device and driver metadata
reaches the Core recorder, not an RHI getter. None of it crosses the RHI.

Since Spec 0066 ([ADR-0133](../adr/0133-attachment-load-after-the-scene.md)
D2) the backend overrides the six-parameter `beginRendering()` with
`VK_ATTACHMENT_LOAD_OP_LOAD` for a loading attachment, and its transition table
gains two same-state entries (`ColorAttachmentOutput` → itself,
`DepthAttachmentReadWrite` → itself): memory dependencies without a layout
change, making an earlier scope's attachment writes visible to the load.

**Extension points:** future iOS via MoltenVK would extend this module
with a third WSI path (`VK_MVK_ios_surface`/`VK_EXT_metal_surface`); not
designed, not implemented, not decided over the native-Metal-backend
alternative — see [ADR-0005](../adr/0005-platform-module-multi-os-windowing.md).

---

## Atlantis RenderGraph

**Responsibilities:** the central rendering abstraction — pass
declaration, resource read/write dependency tracking, automatic barrier
and resource-lifetime resolution, execution-order (topological) resolution
of a frame's passes. Per [AGENTS.md](../../AGENTS.md), this is not
optional infrastructure: no ad hoc direct-submission rendering path is
allowed to bypass it.

**Depends on:** RHI, Core.

**Depended on by:** Renderer.

**Forbidden:** no dependency on Vulkan Backend, Atlantis Platform, Win32,
Android NDK, GLFW/SDL, or Runtime.

**Ownership:** owns the per-frame graph data structure (passes + resource
dependency edges) for the duration of a frame's construction and
execution; does not own long-lived GPU resources — those are owned per
[resource_lifetime.md](resource_lifetime.md) and referenced into the graph.

**Public/private boundary:** public surface is pass-declaration and
resource-dependency APIs consumed by Renderer; graph-compilation/
scheduling internals (topological sort, barrier synthesis) are private.

Since Spec 0066 ([ADR-0133](../adr/0133-attachment-load-after-the-scene.md)
D3) a graph can continue what an earlier graph drew:
- a `ResourceBinding` carries `load` (its last member; `Clear` by default, so
  every earlier binding is unchanged), meaningful for a colour target or a depth
  texture: each draw pass using a `Load` binding as its attachment begins with it
  loaded, after a same-state transition `execute()` records so the earlier
  writes are visible;
- a depth binding's `incomingState` is honoured (its `Undefined` default keeps
  the clear-every-frame behaviour), and a `Load` binding whose `incomingState` is
  `Undefined` is a programmer error (there is nothing to load);
- a resource counts as used by any pass that declares it;
- `execute()` returns the state it left each binding in, in binding order, and a
  later graph continuing a resource passes that state as its `incomingState`,
  never a literal one.

Spec 0176 and [ADR 0220](../adr/0220-ordered-three-hdr-attachment-contract.md)
define the ordered three-HDR scope. RenderGraph selects the three RGBA16F
targets from color-write declaration order, validates them and their writable
D32 attachment before transitions, and calls RHI's neutral
`beginThreeColorRendering`. Vulkan holds one layout for native scope/pipeline
matching. The legacy diffuse GI entry forwards to that same layout. Image
ownership remains with the callers that supply the bindings.

**Extension points:** GPU-driven / data-dependent scheduling is a
named future phase (see [AGENTS.md](../../AGENTS.md)) — not designed here,
not to shape this module's Phase 1 shape beyond what an approved spec
calls for.

---

## Atlantis Renderer

**Responsibilities:** frame orchestration built on RenderGraph + RHI.
Receives a `RenderTarget` from its caller each frame and draws into it.

**Depends on:** RHI, RenderGraph, Core.

**Forbidden (explicit, per the task driving this document):** Win32, the
Android NDK, GLFW/SDL or any windowing/platform library, `VkSurfaceKHR`,
`VkSwapchainKHR`, any `Vk*` type, the Vulkan Backend module directly, and
the Atlantis Platform module directly. See
[ADR-0001](../adr/0001-rhi-backend-independence.md),
[ADR-0002](../adr/0002-presentation-rendertarget-unification.md), and
[ADR-0005](../adr/0005-platform-module-multi-os-windowing.md).

**Depended on by:** Runtime.

**Ownership:** does **not** own the `RenderTarget` it draws into — it
borrows a non-owning reference for the duration of a frame. It does not
create, resize, or destroy `RenderTarget`s, and has no way to observe
which OS or Platform implementation produced one. See
[resource_lifetime.md](resource_lifetime.md).

**Public/private boundary:** public surface is "given RHI handles, a
RenderGraph, and a RenderTarget, produce a frame." Scene representation,
material system, and any higher-level submission API are **not designed
yet** — no rendering features are implemented ahead of their own specs
(per [AGENTS.md](../../AGENTS.md)), so this document deliberately does not
invent one.

Since Spec 0056 (ADR-0108 D3) `Renderer::drawOverlay()` draws a
Renderer-owned UI draw list (`renderer::UiDrawList`: textured,
vertex-coloured, scissored triangles sampling a font atlas or a sampled
offscreen Viewport target) as one RenderGraph pass into a `RenderTarget`;
Renderer knows neither the UI library nor the editor. Since
[Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md) and
[ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md),
`Renderer::drawHudOverlay()` adds a second caller-owned `AttachmentLoad::Load`
RenderGraph pass over `UiDrawList` + `HudOverlayResources`, reusing
`shaders/editor_ui/editor_ui.slang` to composite 2D HUD and menus after the
scene without clearing it.

Since Spec 0066 ([ADR-0132](../adr/0132-viewport-overlay-surface.md) D3,
[ADR-0133](../adr/0133-attachment-load-after-the-scene.md) D5) Renderer has a
second overlay input. `Renderer::drawViewportOverlay()` draws a
`ViewportOverlayDrawList` (`atlantis/renderer/viewport_overlay.h`) into the frame
after `drawFrame()`, as RenderGraph passes:
- the selection's draw items into an `Rgba8Unorm` mask at the target's extent,
  in its own graph, then an edge pass compositing the outline over the target;
- the depth-tested primitives against the frame's depth, read only;
- then the on-top ones.

Segments are expanded to screen-space quads in the vertex shader (no wide-lines
feature), points are drawn as screen-space squares, and a screen-constant
group's offsets are scaled at its anchor's view depth from the frame's camera.
`drawFrame()` keeps its parameters and passes and now returns the states it
left its colour target and depth in (`FrameEndStates`). The overlay loads both
from those states, never from literal ones, and leaves the target in the
frame's final state. The caller owns the overlay's pipelines and buffers
(`ViewportOverlayResources`, borrowed); Renderer retains nothing and never
submits.

Since Spec 0164, `drawFrame()` can borrow one local point-shadow atlas and
its caster pipeline. A RenderGraph depth producer fills its six atlas
tiles from opaque geometry before the scene draw samples them. Mesh
creation records conservative bounds for the mesh and contiguous index
spans in large meshes. The atlas producer uses those bounds to keep both
out-of-range geometry and geometry outside each face out of its depth
draws. Runtime resolves the authored scene light to the emitted
point-light slot. [ADR-0206](../adr/0206-scene-owned-point-shadow-selection.md)
and [ADR-0207](../adr/0207-single-point-shadow-depth-atlas.md) define the
selection and rendering contracts.

Since [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md) and
[ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md),
`Renderer` stays the stateless RenderGraph pass-recording core
([ADR-0022](../adr/0022-minimal-renderer-public-api-and-resource-ownership.md))
with a platform-uniform `FrameRenderParams` overload and unconditional public
Deferred types (`atlantis/renderer/deferred_frame.h`), plus pure rendering math
(`atlantis/renderer/temporal_reprojection.h`,
`atlantis/renderer/planar_reflection.h`). Beside `Renderer`, `Atlantis Renderer`
exposes caller-owned, move-only `SceneRenderPipeline` and `SceneRenderView`
(`atlantis/renderer/scene_render_pipeline.h`), which own shared rendering
pipeline objects, material variant pipeline synthesis, and per-view stateful
attachment/effect/Deferred budget orchestration (Deferred G-buffer & live
opaque material pipeline swap/rollback, SSAO, TAA, Forward/Deferred SSGI, DoF,
Planar Reflection, Local Point Shadow, Bloom, Output Transform / Shadow Grade /
Look LUT) while preserving the strict `Core + RHI + RenderGraph` dependency
closure (checked by `tests/renderer/module_boundary_tests.cpp`) and never
calling `Device::submit()`, `Device::waitIdle()`, or `Presentation::present()`,
nor owning swapchain or offscreen output `RenderTarget`s.

**Extension points:** scene/material submission API (future spec);
multi-`RenderTarget` / multi-viewport rendering (future spec).

---

## Atlantis Shader System

**Responsibilities:** shader authoring/compilation/reflection — turning
shader source into a backend-consumable artifact (e.g. SPIR-V) plus
reflection metadata (bindings, push-constant layout) usable to build RHI
pipeline objects.

**Depends on:** Core.

**Depended on by:** Vulkan Backend and/or RHI (for pipeline construction,
exact seam TBD by its own spec), Tools (offline shader compilation).

**Forbidden:** no dependency on Renderer or Atlantis Platform. Shader
System is a producer of artifacts consumed lower in the stack, not a
consumer of frame-level or platform-level concepts.

**Ownership:** owns compiled-artifact lifetime up until it is handed to
RHI/Vulkan Backend for pipeline creation, at which point pipeline-object
lifetime is RHI's concern.

**Public/private boundary:** public surface is "source/asset in, compiled
artifact + reflection metadata out." Compiler internals (parsing,
target-specific codegen) are private.

Spec 0176 and [ADR 0221](../adr/0221-shared-standard-pbr-surface-evaluation.md)
share evaluated standard PBR values and direct-light math in a shader-private
include. Material entry points retain sampling, coverage, resource bindings
and effect output.

Spec 0197 and [ADR 0238](../adr/0238-shader-variant-governance-specialization-constants-and-manifest.md)
consolidate all shader declarations into one declarative registry
(`shaders/CMakeLists.txt`), replace generated/checked-in `#define / #include`
wrapper files with native Slang `-D` defines and fragment-only compilation
sharing base vertex SPIR-V, add Vulkan 1.0 specialization-constant reflection
and RHI pipeline wiring for layout-invariant toggles, and emit a portable
`shader_manifest.json` consumed by `ShaderSystem::loadShaderManifest()`.
`Atlantis Runtime` loads the manifest and passes a `ShaderSystem`-free
`ShaderArtifactTable` into `Atlantis Renderer`, keeping `Atlantis Renderer`'s
link closure strictly `Core + RHI + RenderGraph`.

**Extension points:** shader language choice, hot-reload, and multiple
target profiles are **not decided here** — open questions for that
module's own spec.

---

## Atlantis Asset System

**Status: Approved, implemented and merged** (Spec 0012, ADR-0043/
ADR-0044/ADR-0045, all `Accepted`;
[PR #58](https://github.com/slmao/Atlantis/pull/58)) — the first module
in this document that is genuinely as-built rather than only a
`PROPOSED` draft description; this section states the real, shipped
boundary, not a placeholder. **Extended by Spec 0015 (Scene Asset &
Serialization Foundation, `Approved`), ADR-0052–ADR-0054 (all
`Accepted`) — implemented and merged via
[PR #74](https://github.com/slmao/Atlantis/pull/74) (2026-08-23); the
paragraphs below already describe the extended boundary. Extended again by
Spec 0047 (`Approved`), [ADR-0097](../adr/0097-guid-keyed-asset-and-entity-identity.md)/
[ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md) (both
`Accepted`) — implemented and merged via
[PR #196](https://github.com/slmao/Atlantis/pull/196) (persistent identity and
the asset catalog; see the Responsibilities paragraph below).**

**Responsibilities:** turns checked-in, human-authored authoring source
into a deterministic, versioned runtime artifact plus a metadata
sidecar, and loads that artifact back into CPU-side data. Two asset
types are supported: `atlantis::asset_system::StaticMeshAssetData`
(Spec 0012) and a scene graph
(`atlantis::asset_system::ValidatedSceneData` — node hierarchy,
Transform/Camera/Renderable-shaped DTOs that never name a
`atlantis::world::` type, ADR-0053; Spec 0015). Never constructs a GPU
resource itself.

Since [Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md) and [ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md), Asset System also owns companion `.askin` (v1) and `.aanim` (v1) binary codecs (`animation_artifact.h/.cpp`) and the deterministic CPU pose/clip/cross-fade & 60-byte linear-blend skinning evaluator (`animation_eval.h/.cpp`), Core-only.

Since Spec 0047 it also owns the persistent identity and catalog surface:
`AssetGuid`/`EntityGuid` (128-bit, with their text and binary codecs and the
deterministic derivation ADR-0097 defines), `AssetId` as the GUID's 64-bit key
(`assetKey()`), the committed catalog source (`assets/asset_catalog.txt`), the
build-assembled, GUID-keyed cooked catalog (per-cook fragments merged by
assembly) and its closure catalogs, `AssetCatalog`/`loadAssetCatalog()` — the
Runtime's read side — and the `EntityRef` value type and codecs. These are pure
CPU-side types and files; minting a GUID exists only in the cooker (Tools) —
since Spec 0065 (Plan 0065 J8) the mint itself, `guid_mint.h`, lives in this
module, still the one minting code (ADR-0097 D1), called by the cooker and by
the authoring session's `CreateNode` — and this module still depends on Core
only.

[Spec 0191](../specs/0191-camera-lut-catalog-dependency.md) and
[ADR 0232](../adr/0232-camera-lut-catalog-dependency.md) allow a scene to
depend directly on a registered standalone `.cube` texture. Assembly checks
the cooked camera reference and LUT payload before building closures.
Inactive cameras and zero-strength references retain their tables.
Other scene-to-texture dependencies remain invalid.

Since Spec 0049 it also owns the scene's semantic layer
(`atlantis::asset_system::scene`, [ADR-0100](../adr/0100-scene-semantic-schema-layering-model-and-versioning.md)):
the semantic component types, the authoring scene document, `sceneSchema()`
with its semantic version and fingerprint, and the property address. The scene
source and artifact codecs are serializers below it, mapped to it on their side
and held to it by conformance tests.

Since Spec 0069 / [ADR-0141](../adr/0141-authoring-node-name-storage-and-projection.md),
nodes also hold an owned, bounded UTF-8 display name, independent of GUID identity.
Scene semantic version 2 includes its constraint/fingerprint. Source v8 preserves
quoted names; the reader also accepts v7 as unnamed nodes. Artifact format 7 and
ValidatedSceneData project names away, so a rename does not alter runtime artifact
bytes or add Runtime/World storage. Source mappings remain lossless; no production
artifact-to-authoring reverse API is introduced. Imported original nodes retain
their glTF names; synthetic primitive nodes remain unnamed.

Since Spec 0065 (its first and second Corrections; ADR-0129 and ADR-0131
Accepted Amendments) the source serializer is lossless and there is an
in-memory cook:
- `serializeSceneSource()` writes every float in its shortest round-trip form
  (`std::to_chars`, `-0` kept) and a camera's fog or bloom group unless it
  equals the no-group default, compared bit for bit; parsing its text gives back
  every value, and an unchanged document serializes to the same bytes;
- `cookSceneSource(text, …)` cooks source text in memory through the build's own
  parse and every `cookScene()` check, then `encodeSceneArtifact()`;
  `cookSceneToMemory(document, …)` maps an authoring document to its parsed
  source, serializes it and cooks that text, and refuses a document that does
  not come back unchanged from its own text (`NotRepresentableInSource`), so the
  in-memory artifact equals the build's cook of the saved text by construction;
- `decodeScene(CookedScene)` reads those bytes; `decodeScene()` (from files or
  from a `CookedScene`) is still the only constructor of `ValidatedSceneData`.

**Depends on:** Core only. No RHI, Renderer, RenderGraph, Shader System,
Vulkan Backend, Platform, Tools, or World dependency — verified by an
include-scanning test (`tests/asset_system/module_boundary_tests.cpp`),
not merely stated.

**Depended on by:** Tools (the `atlantis_asset_cooker` CLI entry point)
and, outside this module, any composition root that loads an asset and
then itself constructs GPU resources from the CPU data returned —
`tests/image_regression/fixture/` and Atlantis Runtime (which loads a
real scene asset, not a single hardcoded mesh — see the Atlantis
Runtime section below) and `atlantis::world::instantiateScene()`/
`fromValidatedSceneData()` (Atlantis World, for the CPU-side scene graph
only — World still depends on Asset System only narrowly, per
ADR-0048/ADR-0053/ADR-0097 D5: `AssetId` in its component data and, in
`scene_instantiation.h`, `ecs/entity_guid_map.h` and
`access/runtime_world_access.h` (Spec 0052) alone, `ValidatedSceneData`
and `EntityGuid`; never the reverse). Asset System itself is never
depended on by Renderer, RHI, RenderGraph, or Vulkan Backend, and gains
no dependency from any of them in the other direction either.

**Forbidden:** no RHI, Renderer, RenderGraph, Shader System, Vulkan
Backend, Platform, Tools, or World header anywhere in this module's own
source. No construction of `atlantis::rhi::Buffer` or any other GPU
resource — that is exclusively the composition root's job, using the
module's existing, unmodified `atlantis::renderer::createMesh()`.

**Ownership:** each loaded `StaticMeshAssetData`/decoded
`ValidatedSceneData` is an explicit, caller-held value — never a
global, static, or singleton registry. No in-process asset cache or
database of any kind exists in this module.

**Public/private boundary:** public surface is path normalization,
Asset ID computation, the cooker/loader functions, and each data
format's own parse/serialize functions. The cooker's atomic-write
mechanism and the CMake stamp/`BYPRODUCTS` integration are internal to
the build graph, not part of the runtime-consumed public API.

**Textures (Spec 0016, implemented and merged):** a third asset type,
following the same cook/artifact/metadata-sidecar/load shape mesh and
scene already established --
`texture_types.h`/`texture_artifact.h`/`texture_metadata.h`/
`cook_texture.h`/`load_texture.h`. `cookTexture()` takes already-decoded
pixel bytes and never calls `stbi_load()` itself -- the PNG decode call
lives only in the Tools cooker's own `runCookTextureMode()`
(`src/tools/asset_cooker/`), the sole place this module's own runtime
library boundary is crossed by `stb`; `atlantis_asset_system`'s own
`target_link_libraries` closure never reaches `Stb::Stb`, confirmed via
CMake's own dependency graph, not header-grep alone. `TextureColorSpace`
is this module's own independent enum, never `atlantis::rhi::SampledTextureFormat`
-- the RHI dependency boundary this section states above is unaffected;
a composition root outside Asset System (the fixture) is the only place
that translates one to the other. `cookTexture()` normalizes its own
logical path exactly like `cookStaticMesh()`, so every cooked texture
asset has its own unique, normalized logical path and Asset ID -- a
post-merge Human Review Correction ([PR #79](https://github.com/slmao/Atlantis/pull/79),
[PR #80](https://github.com/slmao/Atlantis/pull/80)) fixed an initial
implementation that let two color-space variants of the same texture
silently share one Asset ID.

**Mesh UV0 (Spec 0017, implemented and merged):** the static mesh
authoring/artifact format bumped to schema version 2 -- every vertex is
now position(3)+color(3)+UV0(2), a fixed 32-byte stride at byte offsets
0/12/24, mandatory for every vertex, no optional/variant layout
([ADR-0058](../adr/0058-static-mesh-uv0-vertex-layout-and-sampling-convention.md)).
Version 1 (24-byte, position+color-only) is rejected outright by both
`parseMeshSource()` and `decodeMeshArtifact()` -- no dual-version
reader, no compatibility migrator. UV is never clamped or flipped by
this module; a caller-supplied vertex-input schema decides which byte
offsets a given shader pipeline actually reads (proven directly against
`Device::createPipeline()`'s own real `VkVertexInputAttributeDescription`
construction, which only ever names an attribute the caller's schema
lists). `minimal_cube`'s own 8-vertex, shared-corner topology carries a
disclosed `(0.0, 0.0)` placeholder UV0 per vertex -- a schema-migration
necessity only, never claimed as a per-face texture unwrap. Two
independent quad mesh assets (`textured_quad_left`, `textured_quad_right`)
are now cooked through this same pipeline and consumed by the textured
image-regression fixture via the real `loadStaticMeshAsset()` path, in
place of that fixture's own former hand-authored vertex/UV arrays.

**Material (Spec 0018, implemented and merged), a fourth asset type,
still Core-only:** a small, versioned DTO — a closed `MaterialKind` enum
(one enumerator this round, `UnlitTextured`), a texture Asset ID, and
`Sampler` parameters (`Filter`/`AddressMode`) mirroring
`atlantis::rhi::SamplerCreateParams` exactly
([ADR-0059](../adr/0059-material-asset-module-boundary-artifact-format-and-shader-identity.md)).
`MaterialAssetData` names no RHI type and no shader path/identifier —
shader identity is a closed, Runtime-private mapping from `MaterialKind`
to a fixed, already-compiled built-in shader pair, never a Shader Asset
Catalog. The 32-byte material artifact embeds no self-Asset-ID (the
texture artifact's own precedent); its embedded texture Asset ID is
value-level only, never existence-checked here — an unresolvable
reference is exclusively a Runtime-side error at scene-load time.
Alongside this, the scene authoring/artifact format bumped to schema
version 2: a node's `Renderable` slot gained an *optional* material
Asset ID beside its existing mandatory mesh Asset ID (the per-node
record widened from 72 to 84 bytes); version 1 is rejected outright, no
dual-version reader
([ADR-0060](../adr/0060-scene-material-binding-and-runtime-transactional-resource-publish.md)).
The per-scene manifest (Spec 0015) gained `MATERIAL_DEPENDENCIES`/
`TEXTURE_DEPENDENCIES` CMake arguments, still the same, unwidened
three-column, build-tree-private, scene-scoped file — never a fourth
"kind" column, since Runtime already knows which Asset ID is which kind
from the scene's own decoded structure. (Retired by Spec 0047: the
per-scene manifest and these CMake arguments are replaced by the assembled
catalog, which records each dependency from the cooked content —
[ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md).) `World::Renderable` widened the
same way, in kind, as `DecodedRenderable` — one more plain, optional
`AssetId` field, no change to `World`'s own dependency closure or
construction of zero Renderer/RHI types.

**Mesh Normal (Spec 0020, implemented and merged):** the static mesh
authoring/artifact format bumped to schema version 3 -- every vertex is
now position(3)+color(3)+UV0(2)+normal(3), a fixed 44-byte stride at
byte offsets 0/12/24/32, mandatory for every vertex, no optional/
variant layout, four named `constexpr` offset constants in
`mesh_artifact.h`
([ADR-0063](../adr/0063-static-mesh-normal-attribute-schema-version-and-convention.md)).
Versions 1 and 2 (24-byte position+color-only, 32-byte pre-normal) are
both rejected outright by both `parseMeshSource()` and
`decodeMeshArtifact()` -- no dual-version reader, no compatibility
migrator. A shared `atlantis::asset_system::detail` numeric pair
independently re-derives each normal's own double-precision
length-squared and checks it against a fixed, inclusive `[0.9801,
1.0201]` tolerance at *both* cook and load time -- the decoder never
trusts the cooker's own already-performed check. The cooker never
auto-generates a normal from position and never normalizes an
author-supplied value; an out-of-tolerance normal is a hard cook-time/
decode-time error (`NonUnitNormal`), not a silent correction.
`minimal_cube`'s own eight corners each carry a real, smooth
(vertex-averaged), sign-matched normal; both `textured_quad` meshes
carry a uniform `(0, 0, 1)`, independently verified by hand
cross-product over both triangles of each quad. This is a normal *data
contract* only (authoring → cook → artifact → load) -- no shader in
this codebase reads the new attribute, and no rendered output changes
as a result; it exists solely as Lighting Foundation's own named, hard
prerequisite (Spec 0019 D1).

**Lighting Foundation (Spec 0019, implemented and merged via
[PR #96](https://github.com/slmao/Atlantis/pull/96)):** `atlantis::world::World`
gains a third optional per-entity component, `Light` (Directional or
Point — a flat DTO, no direction/position of its own, both re-derived
from the owning entity's own current world matrix), mirroring
`Camera`/`Renderable`'s own existing shape exactly
([ADR-0061](../adr/0061-world-light-component-and-scene-lighting-binding-boundary.md)).
The Scene Asset format gains an optional, structurally capped light
node (one Directional, up to four Point) at both the source-grammar and
artifact layers, schema version bumped 2 → 3 the same way Material's
own addition (Spec 0018) bumped it 1 → 2; `MaterialKind` gains a second
enumerator, `LitTextured`. Runtime computes a fixed-size,
`alignas(16)`, 176-byte `FrameLightingData` array exactly once per
session — the first frame `World::updateTransforms()` runs — and
publishes it through the *existing* camera uniform `Buffer` (widened
from 128 to 304 bytes), never a second buffer or a new RHI/Renderer
public API; the one real RHI-internal change is the existing uniform
binding's own Vulkan `stageFlags` widening from vertex-only to
vertex-and-fragment (one value, one line,
[ADR-0062](../adr/0062-runtime-frame-lighting-data-and-rhi-uniform-buffer-stage-visibility.md)).
**Disclosed, real, pre-existing limitation found and not fixed by this
Spec: no runtime light-update capability of any kind** — a
`World::setLight()` call after that one-time capture changed `World`'s
own CPU state only, never reflected in a rendered frame without a full
scene reload. **Fixed by Dynamic Frame Uniform Updates Foundation,
below.** A new `lit_textured` shader
pair applies exact Lambertian diffuse shading against the real,
Spec-0020-sourced per-vertex normal, gated by a conformal-transform
check that affects only `LitTextured`-bound entities, never the unlit
path. *(Since Spec 0067 /
[ADR-0134](../adr/0134-lit-normal-transform-by-cofactor.md): the eleven lit
shaders transform normals by the world 3×3's cofactor, correct for any
invertible matrix, and the conformal check is gone. Only a degenerate world
matrix skips a lit entity, through one predicate,
`checkInvertibleNormalTransform()`, which the frame, the capture path and
picking all call.)* Shadows, PBR, image-based lighting, and post-processing are all
explicitly out of this Spec's own scope (its own Non-Goals) — none of
them exist anywhere in this codebase as a result of this work.
**Disclosed, real, pre-existing limitation found during this Spec's own
final review** (Plan 0018-introduced, unrelated to lighting): the Vulkan
Backend's own `VkDescriptorPool` (`VulkanDevice`, Device-global, fixed
`maxSets = 4`) was sized for Plan 0007's own original "exactly one
Material" assumption, never revisited when Plan 0018 introduced
arbitrary-N-materials support — a real, currently-supported two-
distinct-material color-format change exceeded it, reproduced by a real
GPU regression test. **Fixed by Descriptor Pool Capacity Foundation,
immediately below.** *(Since Spec 0051 /
[ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md):
Runtime no longer runs `World::updateTransforms()`; each Light's world
matrix is resolved when the scene is baked, and its `FrameLightingData` is
extracted every frame from the baked Runtime World — see Atlantis World
and Atlantis Runtime below.)*

**Descriptor Pool Capacity Foundation (Spec 0021, implemented and
merged via [PR #100](https://github.com/slmao/Atlantis/pull/100)):**
`VulkanDevice`'s own single, fixed-capacity `VkDescriptorPool` is
replaced by a private, growable set — a fixed
`std::array<DescriptorPoolEntry, 4>` plus an explicit live count, never
a `std::vector` (this render path must stay exception-free; a
dynamically-growing container risks `std::bad_alloc`/a leak-on-throw
window a fixed array cannot,
[ADR-0064](../adr/0064-vulkan-backend-descriptor-pool-growth-ownership-model.md)).
One shared helper creates both the initial pool (generation 0,
`maxSets = 4`) and every later-grown pool (generations 1-3: `maxSets =
8, 16, 32`, geometric doubling), so they cannot drift apart.
Allocation scans every existing pool in creation order, reusing freed
capacity, before ever growing — only `VK_ERROR_OUT_OF_POOL_MEMORY`/
`VK_ERROR_FRAGMENTED_POOL` are growth-eligible; `VK_ERROR_DEVICE_LOST`/
host-or-device out-of-memory fail immediately, no growth attempted. A
fixed, Plan-time-approved hard ceiling (4 pools, 60 concurrent
descriptor sets total) stops growth from masking a genuine leak as
unbounded allocation. Zero RHI/Renderer/Material public API change;
`VulkanPipeline` needed no modification — its own pre-existing single
`descriptorPool_` field already expressed "the specific pool my one
descriptor set belongs to," only the value threaded into it changed.
**The four-pool/60-concurrent-descriptor-set hard ceiling is a real,
deliberate, disclosed limit, not bindless rendering, not descriptor
indexing, and not unbounded material support** — a future scene
genuinely needing more remains its own, dedicated future finding.

**Dynamic Frame Uniform Updates Foundation (Spec 0022, corrected design,
implemented and merged via [PR #106](https://github.com/slmao/Atlantis/pull/106)):**
closes Lighting Foundation's own disclosed "no runtime light-update
capability" limitation above. `RuntimeApplication`'s own one-time-capture
guard (`lightingDataCaptured_`) is removed; the complete 176-byte
`FrameLightingData` is re-extracted from `World`'s live state and
republished every successful frame, at the exact call point already safe
without any new synchronization primitive or RHI API — this Spec's own
first draft proposed adding one, believing a real Camera/Lighting
write-timing race existed on the windowed path; a pre-drafting Plan
governance gate found that belief false (`VulkanPresentation::acquireNextTarget()`
already contains an unconditional, pre-existing drain, added during Plan
0006's own post-implementation GPU testing for an unrelated hazard, that
already closes it), and the Spec was corrected to this narrower design
before approval. `World::setLight()`, a Light's own local/parent
`Transform`, and Light entity creation/removal are all reflected on the
next successful frame — `World::updateTransforms()` already refreshed
every entity's own cached world matrix unconditionally, every frame,
before this point; only the guard around reading the result was removed.
The Camera(128-byte)/Lighting(176-byte) = 304-byte shared Buffer layout,
the existing uniform binding's own stage visibility, and every other
Spec 0019 decision are unchanged. Zero RHI/Renderer/Material public API
change; zero new synchronization primitive.
[ADR-0065](../adr/0065-explicit-pre-write-submission-drain-for-frame-uniform-safety.md),
which would have recorded the originally-proposed new RHI method, is
`Rejected` — its own Decision was never implemented and must not be read
as a current architectural decision. *(Since Spec 0051 /
[ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md),
recorded as Spec 0022's Correction 2026-10-06: Runtime's frame reads the
baked Runtime World, which has no hierarchy and no per-frame transform pass.
Light component values, world-matrix edits, and Light entity
creation/removal on that world still reach the next frame; a Light's local or
parent `Transform` edit no longer does — hierarchy edits belong to the
authoring stage.)*

**PBR Material Foundation (Direct Lighting) (Spec 0023, implemented and
merged via [PR #111](https://github.com/slmao/Atlantis/pull/111)):**
`MaterialKind` gains a third enumerator, `PbrDirectLit` — a metallic-
roughness Cook-Torrance BRDF (Lambertian diffuse + GGX/Trowbridge-Reitz
normal distribution + Smith-Schlick-GGX geometry with Karis's direct-
lighting `k = (roughness+1)²/8` remap + Schlick Fresnel) for Directional/
Point lights, sharing `UnlitTextured`/`LitTextured`'s own single-texture
Material architecture. The Material artifact/schema bumps to 56 bytes
(`baseColorFactor`/`metallicFactor`/`roughnessFactor`,
[ADR-0066](../adr/0066-pbr-material-asset-parameter-set-and-color-space-contract.md));
the existing push constant widens to 96 bytes with vertex-and-fragment
stage visibility, and the camera uniform buffer extends to 320 bytes via
a new, separate `CameraWorldPositionData` tail appended after the
existing, untouched 304-byte Camera+Lighting region
([ADR-0067](../adr/0067-pbr-direct-lighting-brdf-and-push-constant-contract.md)).
`atlantis::renderer::Material` gains a `MaterialPushConstantLayout`
discriminator (`ObjectToWorldOnly` / `PbrDirectLit`) so
`Renderer::drawFrame()` selects the correct push-constant payload shape
per `DrawItem` via an exhaustive, C4062-guarded switch — no new
`DrawItem` field, no RHI public API change; the Vulkan `stageFlags`
widening is Vulkan-Backend-private, exactly like Spec 0019's own
uniform-binding widening. A base-color texture bound to a `PbrDirectLit`
material must be `Rgba8Srgb` — a Unorm texture fails scene load with
`RuntimeInitError::PbrBaseColorTextureNotSrgb`, checked once at Runtime
scene-load time, never a per-frame check or an assert. `PbrPushConstants`
itself is a private Renderer header
(`src/renderer/src/pbr_push_constants.h`, found and corrected during
this Spec's own final review — an earlier draft had placed it under
Renderer's public `include/`) — it carries no cross-module contract,
unlike `CameraWorldPositionData`, whose own public placement remains
correct. **This is a direct-lighting PBR baseline only, not
Filament-quality PBR** — this Spec's own Non-Goals explicitly exclude
HDR intermediate storage, output transfer/tone-mapping (the existing
hard-clip-only output contract is unchanged), image-based lighting,
shadows, and normal mapping/tangent-space input; none of them exist
anywhere in this codebase as a result of this work.

**Extension points:** a real derived-data cache is named, explicitly
out-of-scope future work in Spec 0012/Spec 0015 — not designed or
scaffolded here. The rename-stable GUID identity scheme and the
cross-session Asset Catalog that Spec 0012/Spec 0015 deferred were delivered
by Spec 0047 ([ADR-0097](../adr/0097-guid-keyed-asset-and-entity-identity.md),
[ADR-0098](../adr/0098-asset-catalog-and-catalog-based-resolution.md)); the
catalog is still a build output, not an asset database.

---

## Atlantis World

**Status: Approved, implemented** (Spec 0014, ADR-0048–ADR-0051, all
`Accepted`; extended by Spec 0050,
[ADR-0101](../adr/0101-runtime-ecs-core-storage-identity-and-placement.md)
`Accepted`, merged [PR #208](https://github.com/slmao/Atlantis/pull/208)) —
this section states the real, built boundary.

**Responsibilities:** Atlantis's in-memory, multi-entity scene. `World`
is a slot map: entity lifecycle (`createEntity()`/`destroyEntity()`, an
index+generation `EntityId` handle formally overflow-safe via permanent
slot retirement at the generation counter's maximum value), a
mandatory `Transform` plus two optional components (`Camera`,
`Renderable`) directly on each entity's own record — `World` itself is
not a type-erased ECS registry — an atomic parent/child hierarchy with cycle
prevention and cascading destroy, and an explicit `updateTransforms()`
producing each entity's own world matrix via a fully iterative
(non-recursive) traversal. `World` never mutates itself automatically;
every state change is caller-driven.

Since Spec 0050 the module also holds `atlantis::world::ecs`
([ADR-0101](../adr/0101-runtime-ecs-core-storage-identity-and-placement.md)),
a single-threaded archetype/chunk entity-component store beside `World`. It
neither replaces nor wraps `World`.
- **Components.** `ecs::World` keys components by `schema::TypeId` through
  explicit `ComponentType<T>` mappings. A component must be trivially
  copyable, trivially destructible and standard-layout, and must be described
  in its module's schema table.
- **Storage and access.** Rows live in 16 KiB chunks per archetype. Point
  access (`get`/`set`) is by value. Mutable-World `query<Ts...>()` preserves
  per-term `T&`/`const T&` access; `queryReadOnly<Ts...>() const` always lends
  const component references, for `T` and `const T` alike, in the same order
  ([ADR-0139](../adr/0139-ecs-const-query-and-logical-iteration-state.md),
  [ADR-0140](../adr/0140-distinct-const-query-entry-point.md)). References last
  for one callback only. Both paths share per-World logical iteration depth:
  structural changes and whole `CommandBuffer::apply` (including set-only
  buffers) are refused until the outermost query exits; deferred recording
  remains allowed and refused buffers retain their commands. Nested queries
  and `get`/`has`/non-structural `set` through a legitimate mutable alias stay
  allowed, so borrowed values are live, not snapshots or write-locked data.
  Const traversal remains single-threaded/not thread-safe, with no concurrent-
  reader guarantee; different Worlds remain independent.
- **Identity.** `ecs::EntityId` follows ADR-0049's handle rules. `EntityGuid`
  binds only at creation (`createEntities()` → `EntityGuidMap`,
  `ecs/entity_guid_map.h`), so the ECS stores no GUID (ADR-0097 D5).
- **Runtime World.** Since Spec 0051
  ([ADR-0102](../adr/0102-authoring-runtime-world-separation-and-scene-bake.md))
  Runtime reads a baked ECS world: `bakeScene()` (`scene_instantiation.h`)
  turns a validated scene into a `BakedScene` — one entity per node, created
  in node order, with its authored components and a bake-resolved
  `WorldMatrix`, and no hierarchy. `world::World` remains the authoring-stage
  world and the bake's hierarchy solver.
- **Operation boundary.** Since Spec 0052
  ([ADR-0103](../adr/0103-runtime-world-operation-boundary.md)),
  `atlantis::world::access::RuntimeWorldAccess` is the Runtime World's public
  operation boundary, the first concrete client boundary of
  [ADR-0033](../adr/0033-runtime-authority-and-client-boundary.md).
  - **Concepts.** It has exactly three: Query (`findEntity`,
    `listComponents`, `getProperty`, and since Spec 0054 `listEntities()`,
    every addressable entity in GUID order), Command (`CreateEntity`,
    `DestroyEntity`, `AddComponent`, `RemoveComponent`, `SetProperty`) and
    Event (`EntityCreated`, `EntityDestroyed`, `ComponentAdded`,
    `ComponentRemoved`, `PropertyChanged`).
  - **Addressing.** Entities and properties are addressed by `EntityGuid` and
    `(EntityGuid, TypeId, FieldId)` against `worldSchema()`; values are a
    `PropertyValue` variant. No ECS handle, archetype or component C++ type
    crosses it.
  - **Ownership.** It borrows the owner's `BakedScene` and keeps its own
    `EntityGuid → EntityId` index (O(1) hash map since Spec 0227 /
    [ADR 0268](../adr/0268-owner-bulk-world-fast-path-and-streaming-sidecar-decoding.md);
    `listEntities()` sorts on demand), seeded from `EntityGuidMap::entries()`,
    so the ECS still stores no GUID. Since Spec 0227, `RuntimeWorldAccess` also
    exposes owner-only value bulk transform reads/writes (`getTransformsDirect`,
    `setTransformsDirect`, atomic validation, direct ECS `Transform`/`WorldMatrix`
    writes with zero client events) and owner batch registration
    (`registerOwnerEntities(const OwnerEntityBindings&)`, `unregisterOwnerEntities`),
    keeping `runtime_world_access.h` free of `ecs::EntityId`.
  - **Field access.** Reads and writes go through the descriptors
    (`byteOffset`), the accessor layer ADR-0099 D5 deferred.
  - **Commands** are submitted, then applied by the owner one by one; a
    refused command has no effect and is reported by ticket. Validation
    covers type, finiteness and three crash guards: the light-count limits,
    and the active camera and its `Camera`/`WorldMatrix`.
  - **Events** come one per successful command, drained by value. This is
    not a reactive ECS.
  - **Transactions.** Since Spec 0053
    ([ADR-0104](../adr/0104-runtime-world-transaction-atomicity.md)),
    `submitTransaction()` submits a group of those commands, applied all or
    nothing at its place in submission order; it returns a
    `TransactionTicket` over the commands' consecutive tickets.
    - **Projected pre-validation.** The whole group is checked first, by the
      same check routine the single-command path uses, against a projection
      of the state the checks read. Only if every command passes is it
      applied.
    - **Rollback is "never started".** An aborted transaction made no ECS
      call: no event, and one failure at its first refused command.
    - No command, event or error kind is added, and Runtime's frame is
      unchanged.
  - **Clients.** Since Spec 0054 a client reaches the boundary through
    Atlantis Connection's `RuntimeConnection`, whose InProcess endpoint is
    the boundary's only drainer (see Atlantis Connection below).
- **Not yet done.** A hierarchy over ECS components, a system scheduler,
  job-system integration and Spec 0050's other exclusions are future Specs.

**Depends on:** Core, and, narrowly, Asset System: the `AssetId` type
named in `Renderable`'s own two public fields (a mandatory `meshAsset` and,
since Spec 0018, an *optional* `materialAsset`), and — in
`scene_instantiation.h` alone, since Spec 0047, and in `ecs/entity_guid_map.h`,
since Spec 0050 — `ValidatedSceneData` and `EntityGuid` (the `SceneEntityMap`
of [ADR-0097](../adr/0097-guid-keyed-asset-and-entity-identity.md) D5 and the
ECS's creation-time `EntityGuidMap`; no component type, `EntityId`,
`ecs::EntityId` or other World header names a GUID, checked by
`tests/world/module_boundary_tests.cpp`). No
RHI, Renderer, RenderGraph, Shader System, Vulkan Backend, Platform,
Runtime, or Tools dependency in either direction — verified by an
include-scanning test (`tests/world/module_boundary_tests.cpp`), not
merely stated.

**Depended on by:** Runtime (the sole real `World` instance's owner) and
`tests/image_regression/`'s own headless fixture (an independent,
duplicated scene-construction/extraction copy, not a shared dependency
edge — see Runtime's own section below).

**Ownership:** `World` owns every entity and component outright; no
reference or pointer into its own internal storage ever crosses its
public API — every accessor returns by value. `EntityId` is a strictly
borrowed, non-owning handle: it carries a private, non-owning reference
to its own issuing `World` instance's heap-allocated, address-stable
identity token (never a writable public field, never serialized,
persisted, or used across a process boundary); a handle used against a
different, live `World` instance is rejected with `WorldError::WrongWorld`,
never silently misapplied to an unrelated entity. `World` itself is
move-constructible, not copyable, not move-assignable; a moved-from
`World` guarantees only that it remains destructible or may be
move-constructed from again.

**Public/private boundary:** public surface is the entity/component
accessor API, `updateTransforms()`/`getWorldMatrix()`, the public value
types (`EntityId`, `Transform`, `Camera`, `Renderable`, `WorldError`),
and, since Spec 0015, `fromValidatedSceneData()`
(`scene_instantiation.h`, deliberately not a `World` member function) —
two-pass, deterministic, genuinely infallible instantiation from Asset
System's own `ValidatedSceneData`, never persisting a scene-local node
index as `EntityId`. Since Spec 0047 the same header also declares
`instantiateScene()` — which returns the `World` together with an immutable
`SceneEntityMap` (`EntityGuid → EntityId`, a snapshot owned by the caller) —
and `fromValidatedSceneData()` is its `.world`, so the two cannot diverge.
`World`, `EntityId` and the components store no GUID; liveness stays World's. The slot map's own internal representation
(`Slot`, the opaque identity-token type) is private to `world.cpp`,
never declared in any public header.

**Extension points:** a rename/save-durable identity scheme and a
Tool/Editor protocol are each named, explicitly out-of-scope future
work in Spec 0014 — not designed or scaffolded here. Scene
serialization itself is Spec 0015's own scope (AssetSystem-owned, not
World-owned — `fromValidatedSceneData()` above is World's own, single,
narrow consumption point of it).

---

## Atlantis Connection

**Status: Approved** (Spec 0054,
[ADR-0105](../adr/0105-runtime-connection-and-cli-client.md)).

**Responsibilities:** the one client connection to a running Runtime World —
`atlantis::connection::RuntimeConnection`, exactly Query / Command / Event /
Transaction over Atlantis World's access value types; its InProcess endpoint
(`InProcessEndpoint`, the boundary's only drainer, with per-connection
pull-only subscriptions and ticket-routed failures); and the client text
forms (`atlantis::connection::text`). A transport (0055) implements the
interface; it does not shape it. Since Spec 0065
([ADR-0130](../adr/0130-authoring-access-interface-and-module-boundary.md) D1)
a second interface, `AuthoringConnection`
(`atlantis/connection/authoring_connection.h`, values in
`atlantis::connection::authoring`): the same four concepts over the authoring
document — Query (the document, its nodes in order, a node's components, a
property by scene address, the active camera, the scene schema), Command (seven,
closed), Event (nine, closed, `Applied{generation}` among them), Transaction —
with a closed refusal set (the addressing errors and the Spec 0049 constraint
names), plus `open`, `apply` and `save`. Atlantis Authoring implements it.
Since Spec 0066 ([ADR-0132](../adr/0132-viewport-overlay-surface.md) D1, D2)
`RuntimeControl` has `setViewportOverlay(std::optional<ViewportOverlay>)`, the
value in `atlantis/connection/viewport_overlay.h`:
- a selection (entity GUIDs the Runtime outlines from their meshes);
- groups of segments, triangles and points from a closed set (straight-alpha
  sRGB colour, `Tested` or `OnTop`, widths and sizes in pixels), each group
  world or screen-constant (an anchor and pixels per unit).

One client's overlay is limited to 256 groups, 65,536 segments, 65,536
triangles, 16,384 points and 256 selected entities (`overlayWithinLimits`).
Remote's server refuses an overlay over a limit, or one not well formed
(`overlayWellFormed`), with `InvalidRequest`, and nothing changes. Runtime's
implementation receives the union, which may exceed one client's limits, so it
checks well-formedness only.
`StepRequest` gains `withOverlay` (what a client asks for its capture) and
`captureOverlay` (the overlay a transport resolved for it; never on the wire).
Since Spec 0192 ([ADR-0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md) D1)
`RuntimeStatus` adds `renderDocAttached` and `RuntimeControl` adds frame-parked
`captureRenderDoc(RenderDocCaptureRequest, callback)` returning a
`RenderDocCaptureReport` (absolute `.rdc` path, frame, sceneGeneration) or typed
`RenderDocCaptureError`.

**Depends on:** Atlantis Core and Atlantis World's public access
(`world/access/*`) and schema (`world/world_schema.h`) headers only, and, since
Spec 0065, the Asset System scene-address value header beside its existing GUID
header (`asset_system/scene_property_address.h`, `asset_system/asset_guid.h`) —
no ECS, Runtime, Platform, RHI or Renderer include (checked by
`tests/cli/cli_boundary_tests.cpp`).

**Depended on by:** Atlantis Runtime (it owns the InProcess endpoint),
Atlantis Remote (its payload), Atlantis Authoring (`AuthoringConnection`'s
implementation, Spec 0065), and clients (Atlantis CLI; since Spec 0057,
Atlantis Gameplay SDK).

Since [Spec 0081](../specs/0081-asset-browser-shared-interface.md) /
[ADR-0143](../adr/0143-shared-cooked-asset-catalog-queries.md), Connection also owns
`AssetConnection` (`asset_connection.h`; values in `connection::assets`): two
read-only cooked-catalog queries, `listAssets` and `getAsset`. It uses Core and the
existing Asset System GUID value header only; no catalog loader or Tools include.
The executable-private `src/runtime/asset_host.*` implements it with Asset System's
existing loader, lazily retaining the first valid query's snapshot or failure for
the Runtime lifetime. It is not part of RuntimeHost or the scene/frame path.
Remote carries `assets.list/get` through an optional provider, the CLI exposes
`asset list/get` (including `--exec`), and both SDKs expose the same facts. Native
`gameplay::Assets` borrows this Connection interface only; managed
`RemoteSession.Assets` is a lazy `AssetSession` with values in
`Atlantis.Gameplay.Assets`. See the [wire contract](remote_protocol.md#52-cooked-asset-queries-spec-0081--adr-0143)
for lifecycle, ownership and failure behavior.

Spec 0091 adds `previewMesh` to the same asset interface. The executable's
`AssetHost` admits the request, resolves it against its existing snapshot and
asks Asset System to check bounded cooked bytes. A private RuntimeHost helper
composes a request-owned Renderer, target and RenderGraph readback on the
existing device; it does not enter the scene frame path. Remote, CLI and both
SDKs share the bounded PNG contract. MCP maps the typed C# result to one image
block and small metadata. The product Editor uses an ordinary SDK connection
on a worker and discards superseded results. See [ADR-0151](../adr/0151-shared-offscreen-mesh-preview.md).
Spec 0142 adds visible Assets row thumbnails through the same Editor
preview slot, with explicit preview priority and guarded automatic demand.
The Editor owns a bounded, Runtime/catalog-scoped cache of scaled images.
See [ADR-0190](../adr/0190-editor-mesh-thumbnail-admission-and-cache.md).

Spec 0092 adds `previewMeshMaterial` through the same clients. AssetHost
validates the pair and the material's single cooked base texture in the
same catalog snapshot. RuntimeHost uploads, draws and reads the image in
one request-owned submission through existing RenderGraph and Renderer
paths. Both previews share the service interval permit and terminal drain.
The Editor shares one intent guard between Assets and the material reference
chooser. See [ADR-0152](../adr/0152-shared-mesh-material-preview.md).

Spec 0161 extends managed glTF registration to one stable-keyed static
PBR bundle. The Windows Runtime host freezes and publishes the complete
input and output closure. The offline glTF importer converts the meshes
and recipes, and cook-manifest mode checks preceding typed texture
outputs before cooking material bindings. The asset catalog recognizes
the derived packed-map role without depending on the importer. Group
query, reimport and placement retain their shared client interfaces.
See [ADR-0203](../adr/0203-managed-textured-gltf-producers.md).

---

## Atlantis Authoring

Spec 0088 adds a Save As snapshot sink. Authoring owns the accepted
document and uses its existing serializer. The Windows executable host
validates and commits the independent source unit. The copy does not
retarget the session. See [ADR-0148](../adr/0148-scene-save-as-and-explicit-launch.md).
Spec 0089 adds a separate creation sink: Authoring serializes and cooks a
fresh camera-only source, and the executable shares the saved-unit publisher
with Save As. Clients explicitly build and launch the new source through the
existing saved slot. See [ADR-0149](../adr/0149-create-hand-authored-scene-through-shared-authoring.md).

**Status: Approved** (Spec 0065, with its three Corrections;
[ADR-0129](../adr/0129-authoring-document-ownership.md),
[ADR-0130](../adr/0130-authoring-access-interface-and-module-boundary.md),
[ADR-0131](../adr/0131-authoring-apply-and-runtime-scene-reload.md), all
`Accepted`, ADR-0129 and ADR-0131 amended).

**Responsibilities:** who owns the authoring document while it is edited
(`atlantis::authoring`, `src/authoring/`):
- `AuthoringSession` — at most one open document, the scene a
  `DocumentSource` names: a hand-authored scene's committed source, or an
  imported scene's generated source (`locateDocument()` finds either through
  the catalog source and the build's import roots);
- every client edits it through an `AuthoringConnection` (`connect()`):
  commands apply when submitted — a transaction to a copy of the document,
  validated by `sceneSchema()` (domains, then constraints) and by the build's
  in-memory cook (`cookSceneToMemory()`), then kept whole or refused whole;
  every connection's subscriptions see every connection's changes;
- Spec 0069 / [ADR-0142](../adr/0142-shared-node-rename-and-history.md) adds the
  closed `SetNodeName`/`NodeNameChanged` operation and `NodeSummary.name` across
  Connection, Remote, CLI and C# authoring clients. The MCP transaction tool
  accepts it through the SDK. Editor App's one Name field and GUID-based labels
  use this same operation; name history and full node-life snapshots restore
  labels and retain existing conflict/lifetime rules. There is no string
  PropertyValue, editor-only channel or in-process editor change;
- apply — cooks and decodes the document in memory and hands the
  `ValidatedSceneData` to the sink its host set (`setSceneSink()`); the host
  reports the Runtime's swap back (`reportApplied(generation)`) and every
  subscription receives `Applied{generation}`;
- save — writes a hand-authored document to its source atomically, through the
  lossless serializer; an imported scene is editable and applyable, never saved.

**Depends on:** Atlantis Asset System and Atlantis Connection only — no
Runtime, ECS, Platform, RHI, Renderer, Vulkan or OS include (checked by
`tests/authoring/authoring_boundary_tests.cpp`).

**Depended on by:** the `atlantis_runtime` executable alone, through the
executable-private `src/runtime/authoring_host.*` (like `editor_attachment.*`):
the session is created at the first `authoring.*` request under `--listen` or
the first `scene` command under `--exec`, and its sink is
`RuntimeApplication::requestSceneReload()`. Never `atlantis_runtime_host`.
Android builds the library but hosts no session. Tests also host it (the second
edit target over `AuthoringConnection`, Spec 0065 R12; the C# fixture server).

**Ownership:** the session owns the document and its connections' state;
connections must not outlive it. Not thread-safe: the host's frame thread,
between frames (ADR-0004).

---

## Atlantis Remote

**Status: Approved** (Spec 0055,
[ADR-0106](../adr/0106-attachable-runtime-transport-and-control.md)).

The shared hosted play view in [ADR-0204](../adr/0204-hosted-playtest-view-ownership.md)
uses the same client surfaces. Remote binds the request to its authenticated
connection. Runtime owns presentation settlement and the transient view.
The Editor owns native input and local edit-state protection.

**Responsibilities:** the attachable-Runtime transport — a loopback-TCP,
JSON-lines RPC (`atlantis.remote/1`) whose payload is exactly
`RuntimeConnection` and `RuntimeControl` calls; the session file. Client half
`atlantis_remote_client` (`RemoteSession`: a `RemoteConnection` and a
`RemoteControl`); server half `atlantis_remote_server` (`RemoteServer`, polled
once per frame, never waiting, one InProcess connection per client). Since
Spec 0064 ([ADR-0128](../adr/0128-remote-viewport-camera-and-raycast.md),
superseding ADR-0106 D3's method list in part) `RuntimeControl` carries two more
calls: `control.setViewportCamera` (a camera the Runtime draws from instead of
the scene's active camera, `null` restoring it; the server clears it when the
client that set it disconnects) and `control.raycast` (the nearest Renderable a
world ray hits, or `NoGeometry` when the Runtime keeps no pick geometry). The
session file gains an optional `window` field (ADR-0126 D3), the Runtime's
child-window handle in child-window mode; the protocol version is unchanged.
Since Spec 0065 ([ADR-0130](../adr/0130-authoring-access-interface-and-module-boundary.md)
D3) the wire also carries `AuthoringConnection` as `authoring.*`, additively:
the server opens a client's authoring connection at its first `authoring.*`
request (`RemoteServer::serveAuthoring()`; `NoAuthoring` when the Runtime serves
no session), the client half exposes it as `RemoteSession::authoring()`, and
`control.status` carries `sceneGeneration` (absent reads 0). Since Spec 0066
([ADR-0132](../adr/0132-viewport-overlay-surface.md) D2)
`control.setViewportOverlay` carries Connection's overlay. The server keeps one
overlay per client and hands the control their union, in client order, on every
change and when a client disconnects. It resolves `control.step`'s `withOverlay`
(absent reads `false`) to the requester's own overlay, so a capture never shows
another client's. Since Spec 0192 ([ADR-0233](../adr/0233-runtime-renderdoc-capture-control-and-boundary.md)
D1) `control.status` advertises `renderDocAttached: true` when RenderDoc is
loaded in the Runtime process and `control.captureRenderDoc` parks one frame
capture (backed by executable-private `src/runtime/renderdoc_capture.*`, never
`atlantis_runtime_host`, zero RHI/Vulkan Backend changes).

**Depends on:** Atlantis Connection only — no Runtime, ECS, Platform, RHI or
Renderer include. Its OS socket code (Winsock / BSD sockets) is private to the
module, as the Vulkan Backend's WSI code is: one private header with one
translation unit per OS under `src/remote/src/os/`, chosen by CMake; no OS type
in any public header (checked by `tests/remote/remote_boundary_tests.cpp`).

**Depended on by:** the `atlantis` executable and, since Spec 0057, the
`atlantis_gameplay_demo` example (client half), and the `atlantis_runtime`
executable (server half); never `atlantis_runtime_host`.

---

## Atlantis CLI

**Status: Approved** (Spec 0054,
[ADR-0105](../adr/0105-runtime-connection-and-cli-client.md)).

**Responsibilities:** the minimal CLI client (`atlantis::cli`, distinct from
`atlantis::runtime::cli`, Runtime's startup flags) — six commands and a
one-command-per-frame script runner over a `RuntimeConnection`. Since Spec 0065
the `scene` group (`open`, `nodes`, `get`, `set`, `create`, `destroy`, `add`,
`remove`, `parent`, `camera`, `apply`, `save`, `tx`) over an
`AuthoringConnection` the host provides, in the same `cli/1` envelopes; `scene
apply` waits for `Applied{generation}` while the Runtime runs and, while it is
paused, returns its pending outcome at once and reports `Applied` after the
command that lets it arrive. Since Spec 0066 the `runtime overlay` group:
- `set <file|->`: an overlay in its wire JSON form;
- `select <guid>...`: a selection-only overlay;
- `clear`.

`runtime step --capture [<path>] --with-overlay` asks for the capture to show
this client's overlay; `--with-overlay` without `--capture` is a usage error.

**Depends on:** Atlantis Connection, and nothing else — it links only
`Atlantis::Connection` and includes no Runtime, ECS, Platform, RHI or
Renderer header (both checked by `tests/cli/cli_boundary_tests.cpp`).

**Depended on by:** the `atlantis_runtime` executable (`--exec`) and the
`atlantis` executable (`atlantis_cli_app`, Spec 0055), which is built in
`src/cli/` and alone also links Atlantis Remote's client half.

---

## Atlantis Editor

**Status: Approved** (Spec 0056,
[ADR-0107](../adr/0107-editor-ui-library-selection.md),
[ADR-0108](../adr/0108-editor-host-and-viewport-composition.md),
[ADR-0109](../adr/0109-platform-input-events.md); Spec 0062,
[ADR-0123](../adr/0123-editor-viewport-camera-and-picking-host-services.md); Spec 0063,
[ADR-0124](../adr/0124-editor-transaction-and-client-side-undo.md)).

**Responsibilities:** the minimal editor (`atlantis::editor`) — a flat
Hierarchy kept current by events, an Inspector generated from the schema's
descriptors, a Viewport showing the Runtime's own rendering, and a Transform
Gizmo writing `WorldMatrix` as one transaction per frame — as one more
ordinary client: every World access through `RuntimeConnection`, play / pause
/ step through `RuntimeControl`. UI-free models (`model/`) under a Dear ImGui
view layer (`src/view/`, one ImGui context per `Editor`). Since Spec 0062 (E1):
an editor camera with orbit, pan, dolly and fly navigation (client state, never
written to the World), Viewport picking (markers for lights and cameras
client-side, geometry through the host), selection sync and the Gizmo's
world/local space and snapping. Since Spec 0063 (E2): Editor Transactions — a
whole Gizmo drag, or one Inspector edit, as one logical edit addressed by Spec
0049 R7's property address — and a client-side, per-session undo/redo history
that writes forward, refuses a step whose values changed elsewhere and drops
entries whose entity or component is gone; it reaches the World only through an
edit-target interface (E2's one implementation is over `RuntimeConnection`).

**Depends on:** Atlantis Connection and the UI library (`ImGui::ImGui`, Dear
ImGui's four core sources, pinned; no stock backend) only — no Runtime, ECS,
Platform, RHI, Renderer, Vulkan or OS include; of the Asset System only
`asset_guid.h` and, since Spec 0063, `scene_property_address.h`; UI-library headers only under
`src/view/` (checked by `tests/editor/editor_boundary_tests.cpp`). Input is
the editor's own plain values; output an engine-neutral UI draw list and the
Viewport size it wants. Since Spec 0062 (ADR-0123 D3) the host also passes in
the scene camera's pose and lens and the answers to the last pick request and
bounds subject, and takes the Viewport camera, a pick request and a bounds
subject back — plain values, one frame deferred, no callback.

**Depended on by:** the `atlantis_runtime` executable (`--editor`), through
the executable-private `src/runtime/editor_attachment.*`; never
`atlantis_runtime_host`. Android builds the library but hosts no editor.

Since Spec 0064 ([ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md)
D4) this module is frozen at E2 as the in-process debug tool: it takes bug
fixes and changes forced by shared-surface Specs only; E3 and later editor
iterations target Atlantis Editor App, and E1/E2's models and ADR-0123/0124
are the reference contracts a C# port keeps.

---

## Atlantis Gameplay SDK

**Status: Approved** (Spec 0057,
[ADR-0110](../adr/0110-gameplay-sdk-client-library-and-execution-model.md),
[ADR-0111](../adr/0111-schema-generated-typed-bindings.md)).

**Responsibilities:** a C++ client library (`atlantis::gameplay`); its World
facade uses one borrowed `RuntimeConnection`, with two layers:
- reflective (`gameplay::World`, `Transaction`, `Subscription`,
  `FailureLog`): types and fields by name (Connection's `text` grammar) or
  id, component reads, the component filter, transactions resolved whole at
  submit, failures by ticket;
- typed, generated from the schema (`generated/world.h`): value structs,
  `int64` enums with the constants' exact values, path-mirroring field
  handles (`fields::Light.intensity`), and a per-type, recursive
  compatibility check against the connection's schema.

Every World operation is a sequence of `RuntimeConnection` calls in the client's
order; refusals stay the boundary's. An optional, transport-neutral
`QueryBatch` serves component reads and the component filter (a Remote
client adapts `RemoteSession`). A multi-leaf read is not a snapshot: it is
consistent only while the Runtime stays paused with no step or resume from
any client and no pending step. Game logic is client-driven: no
Runtime-hosted callback, scheduler, clock or plugin loading, and no custom
components.

**Depends on:** Atlantis Connection only — its includes are the connection,
World's access value types, Core's schema and `Result`, the GUID value
header and its own headers; no World component or schema-table, ECS,
Runtime, Platform, RHI, Renderer, Vulkan, Remote or OS include; no byte
offset named (checked by `tests/gameplay_sdk/gameplay_sdk_boundary_tests.cpp`).
The generated headers are produced by Atlantis Tools' `atlantis_sdk_codegen`
from the hand-authored descriptor tables and committed, with `eol=lf`
(`.gitattributes`); a staleness test fails when they differ from the
generator's output.

Spec 0081 / ADR-0143 also adds `gameplay::Assets`, borrowing an explicit
`AssetConnection&` for the two read-only catalog queries. It owns no transport,
file or World state; [the shared asset boundary](#atlantis-connection) applies.

**Depended on by:** clients — the `atlantis_gameplay_demo` example (with
Atlantis Remote's client half) and tests. Runtime, Remote, the CLI and the
editor do not link it. Android builds the library.

---

## Atlantis C# SDK

**Status: Approved** (Spec 0058,
[ADR-0112](../adr/0112-csharp-gameplay-client-transport-and-bindings.md),
[ADR-0113](../adr/0113-dotnet-toolchain-and-build-integration.md)).

**Responsibilities:** the Gameplay SDK's model for .NET — a managed client
library (`src/csharp/Atlantis.Gameplay/`, namespace `Atlantis.Gameplay`):
- `Remote/`: the session file (since Spec 0064 with its optional `window`),
  the JSON and codec of `atlantis.remote/1` (byte-identical with the C++ codec
  on the conformance vectors), and `RemoteSession` / `RemoteControl` (hello,
  line framing, pipelining; since Spec 0064 `SetViewportCamera` and `Raycast`,
  ADR-0128; since Spec 0066 `SetViewportOverlay` and `StepRequest.WithOverlay`,
  with the overlay records of `Overlay.cs`, ADR-0132);
- the reflective layer (`GameplayWorld`, `Transaction`, `Subscription`,
  `FailureLog`) and the typed layer (`Generated/World.g.cs`: record structs,
  `long` enums, `Field` / `ReadOnlyField` handles, `IComponent<T>` /
  `IEditableComponent<T>` with static members, so no reflection), with the
  same per-type, recursive compatibility check;
- since Spec 0065 (Q8, G-b): `RemoteSession.Authoring`, a reflective
  `AuthoringSession` over `authoring.*` (values in `Atlantis.Gameplay.Authoring`)
  — scene components and fields by name or id through the authoring schema,
  values as `PropertyValue`; no typed bindings of the scene components, and
  `atlantis_sdk_codegen` is unchanged.

Since Spec 0081 / ADR-0143, `RemoteSession.Assets` exposes the lazy
`AssetSession`, with owned catalog values in `Atlantis.Gameplay.Assets` and the
shared in-band/transport distinction described under [Connection](#atlantis-connection).

Name, binding and query refusals are thrown; a command's refusal comes back
by ticket. A multi-leaf read is not a snapshot (the C++ SDK's rule). Not
thread-safe; synchronous.

**Depends on:** the .NET 10 base class library only (SDK pinned by
`global.json`, 10.0.1xx band; zero NuGet). It is coupled to the engine only
through `atlantis.remote/1`
([remote_protocol.md](remote_protocol.md)) and the generated bindings; it
calls nothing native (no P/Invoke, no native library, no `unsafe` — checked,
with zero NuGet and `eol=lf`, by `tests/csharp/check_csharp_rules.cmake`).
**Not a C++ module and not in the native dependency graph.**

**Depended on by:** C# clients — the `GameplayDemo` example
(`examples/csharp/`) and the C# tests. Nothing native links it. CMake builds
it with `dotnet build` only when a .NET 10.0.1xx SDK is found
(`cmake/AtlantisDotnet.cmake`, `ATLANTIS_REQUIRE_CSHARP`); Android never
declares a C# target. Since Spec 0064, Atlantis Editor App references it as a
project (not a package); since Spec 0070, Atlantis MCP does the same. The
SDK's zero-NuGet rule is unchanged.

Since [Spec 0205](../specs/0205-managed-csharp-runtime-host.md) and
[ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), a
sibling managed assembly `Atlantis.Engine` (`src/csharp/Atlantis.Engine/`,
BCL-only / zero NuGet, referencing `Atlantis.Gameplay` for `EntityGuid`/`AssetGuid`,
carrying `AssemblyMetadata("IsTrimmable", "True")`) hosts local in-process C#
gameplay (`IGameModule`, `IGameContext`, `FixedStepLoop`, `GameHost.Run`). All
`[LibraryImport]` P/Invokes and `NativeLibrary` resolution against
`atlantis_runtime_capi` are strictly quarantined under
`src/csharp/Atlantis.Engine/Native/`; `tests/csharp/check_csharp_rules.cmake`
enforces zero NuGet across all projects and zero native interop / `unsafe`
everywhere outside `src/csharp/Atlantis.Engine/Native/` (including
`Atlantis.Gameplay`, `examples/csharp/`, and `templates/blank_csharp/src/`).
Since [Spec 0207](../specs/0207-m2a-batched-capi-input-actions-and-replay.md)
and [ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md),
`Atlantis.Engine` also provides zero-allocation batched `IWorldView.GetTransforms`
/ `SetTransforms` (reusable scratch buffers inside `Native/`), render-rate
`IGameModule.OnUpdate` + `IGameContext.InterpolationAlpha`, declarative
`InputActionMap` / `IInputActions` (JSON v1), sparse deterministic
`atlantis.input_replay/1` recording/playback plus zero-GPU `ReplayRunner`, and
three-way `atlantis.game_timing/1` frame attribution.
Since [Spec 0208](../specs/0208-m2a-component-generator-physics-character-triggers.md)
and [ADR 0249](../adr/0249-component-source-generator-and-deterministic-physics-boundary.md),
`Atlantis.Engine` also owns pure-value `[AtlantisComponent]` metadata,
`ComponentLayout` C11 parity verification, static `atlantis.gameplay_schema/1`
JSON export, dense unmanaged `ComponentStore` (`IGameContext.Components`), and
pure-managed deterministic `PhysicsWorld`, `TriggerVolume` (`Enter`/`Stay`/`Exit`),
and kinematic capsule `CharacterController`, paired with the zero-NuGet Roslyn
incremental generator assembly `Atlantis.Engine.Generators`
(`src/csharp/Atlantis.Engine.Generators/`, referencing only `.NET 10` SDK
bundled Roslyn assemblies, staged into `<sdk>/sdk/dotnet/` and attached via
`Atlantis.Sdk.props`) and the standalone M2A broken-bridge prototype
`examples/csharp/RuinsPrototype/`. Since
[Spec 0209](../specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md)
and [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md),
`Atlantis.Engine.Generators` embeds compact `atlantis.gameplay_schema/1` JSON in
`[assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)]`, and
`Atlantis.Engine` exposes pure-BCL `GameplaySchemaReader` (`PEReader` +
`MetadataReader`, zero `Assembly.Load`, zero file locks). Since
[Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md) and
[ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md),
`Atlantis.Engine` exposes `IGameContext.Animations` (`IAnimationView` +
zero-GPU `HeadlessAnimationView` for `ReplayRunner`), with v1.2 P/Invokes
quarantined under `Native/`. Since
[Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md) and
[ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md),
`Atlantis.Engine` also exposes `IGameContext.Hud` (`IHudView`,
`HudViewExtensions`, `HeadlessHudView`, `MenuScreen`/`MenuButton`) and
`IGameContext.Audio` (`IAudioView`, `HeadlessAudioView`), flushing HUD batches
once per frame before `RunFrame` via v1.3 P/Invokes quarantined under
`Native/`. Since
[Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md) and
[ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md),
`Atlantis.Engine` also exposes `IGameContext.Scenes` (`ISceneManager`,
`HeadlessSceneManager`), `IGameContext.Saves` (`ISaveStore`, pure-managed
AOT-safe `atlantis.save/1` `SaveData` with SHA-256 digest, atomic `.tmp`/`.bak`
`FileSaveStore`, and `MemorySaveStore`), and optional `IGameModule.OnSceneLoaded`
invoked at safe frame boundaries (clearing `Components`/`Hud` while keeping
`TickCount` monotonic), with v1.4 scene P/Invokes quarantined under `Native/`.
Since
[Spec 0216](../specs/0216-m3-ruins-adventure-sample-replay-and-baselines.md) and
[ADR 0257](../adr/0257-ruins-adventure-sample-local-replay-gate-and-additive-game-timing.md),
`Atlantis.Engine` extends `FrameTimingSummary` (`atlantis.game_timing/1`) with
allocation-free additive startup, frame-time percentile (`p50`/`p95`/`p99`/`max`),
and peak working set fields, backed by the standalone `examples/csharp/RuinsAdventure/`
vertical-slice sample and local CTest replay suites (`ruins-adventure-headless`,
`ruins-adventure-live`). Since
[Spec 0218](../specs/0218-m4-gameplay-component-scene-serialization.md) and
[ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md),
`Atlantis.Engine` owns the pure-managed `atlantis.scene_components/1` sidecar
parser, canonicalizer, `GSC001`–`GSC007` validator, `atlantis.scene_components_manifest/1`
codec, and prepare-then-commit `ComponentStore` binding shared by `GameHost`,
`ReplayRunner`, and the SDK-staged zero-NuGet `Atlantis.ComponentsCli` validator,
while `Atlantis.Engine.Generators` emits deterministic AOT-safe static binder
registries (`CreateBinderRegistry()`) with zero C ABI v1.4 changes. Since
[Spec 0219](../specs/0219-m4-entity-lifecycle-and-deferred-commands.md) and
[ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md),
`Atlantis.Engine` adds pure-value `EntityRef(EntityGuid, ulong Generation)`,
backward-compatible `IWorldView` generation/liveness/active queries,
`HeadlessWorldView`, and deterministic FIFO deferred `IGameContext.Commands`
(`IEntityCommands`: `Spawn`, `Destroy`, `SetActive`, `SetComponent<T>`,
`RemoveComponent<T>`) flushed at safe phase boundaries in `GameHost` and
`ReplayRunner` with automatic `ComponentStore.RemoveAll` on destroy, scene-switch
command discard, zero allocations when empty, and v1.5 lifecycle P/Invokes
quarantined under `Native/`. Since
[Spec 0221](../specs/0221-m4-scene-driven-colliders-and-triggers.md) and
[ADR 0262](../adr/0262-builtin-scene-physics-components-and-transform-sync.md),
`Atlantis.Engine` also owns built-in C11-blittable `BoxCollider` (32B) and
`TriggerBox` (36B) components (`BuiltInComponents`, merged automatically into
`AtlantisGeneratedComponents.CreateBinderRegistry()`, `SceneComponents`, and
`Atlantis.ComponentsCli`) plus zero-allocation batched
`PhysicsWorld.SyncFromScene` with ADR-0050 tight AABB and active-state sync
(zero C++ or C ABI v1.5 changes). Since
[Spec 0225](../specs/0225-m4-gameplay-scale-stress-benchmarks-and-attribution.md)
and
[ADR 0266](../adr/0266-reproducible-gameplay-stress-benchmark-harness-and-report-schema.md),
`Atlantis.Engine` extends `FrameTimingSummary` (`atlantis.game_timing/1`) with
zero-allocation additive `gcGen0Collections`/`gcGen1Collections`/
`gcGen2Collections` deltas in `GameHost` and `ReplayRunner`, while
`Atlantis.Engine.Tests` hosts the zero-NuGet deterministic `gameplay-bench`
scale stress matrix (`atlantis.gameplay_benchmark/1`, guarded by
`csharp: engine gameplay-bench-smoke`) with report-only Release baselines under
`tests/csharp/baselines/` (separate from `tests/performance/baselines/`, zero
C++/C ABI changes). Since
[Spec 0226](../specs/0226-m4-external-timed-racing-validation.md) and
[ADR 0267](../adr/0267-m4-external-sdk-validation-and-second-genre-contract.md),
the frozen public M1–M4 SDK contract is independently validated by a second
game genre (`examples/csharp/TimedRacing/`, built exclusively against
`ATLANTIS_SDK_ROOT/sdk/dotnet/Atlantis.Sdk.props` with zero changes under
`src/`), accompanied by [docs/sdk-quickstart.md](../sdk-quickstart.md) and
`timed-racing-headless`/`timed-racing-live` CTests. Since
[Spec 0227](../specs/0227-m5-batched-native-boundary-and-streaming-sidecar.md) and
[ADR 0268](../adr/0268-owner-bulk-world-fast-path-and-streaming-sidecar-decoding.md),
`Atlantis.Engine` consumes additive C ABI v1.6 (`ExpectedAbiMinor = 6u`) for
single-crossing FIFO `EntityCommandBuffer.Flush` (`atlantis_rt_execute_lifecycle_batch`)
and batched `IWorldView.GetEntityStates` (`atlantis_rt_get_entity_states`,
used by `PhysicsWorld.SyncFromScene` with `0 B` steady-state allocations), and
replaces `SceneComponents`'s DOM tree with a single-pass streaming `Utf8JsonReader`
parser plus direct `PrepareFromUtf8` binding while preserving `GSC001`–`GSC007`.
Since [Spec 0229](../specs/0229-m5-queries-system-scheduler-and-event-bus.md) and
[ADR 0270](../adr/0270-sparse-set-queries-deterministic-system-scheduler-and-event-bus.md),
`Atlantis.Engine` upgrades `ComponentStore` to an integer-slot sparse-set with
zero-allocation C# 11 `ref struct` `Query<T1..T4>()` (supporting `.Without<T>()`
and `ForEach<T1..T4>`, driving from the smallest pool) plus `GetRef<T>`, adds
reflection-free deterministic serial scheduling (`SystemPhase`, `IGameSystem`,
`SystemAccessBuilder`, `SystemScheduler`, `SystemGameModule`), and exposes a
host-owned zero-allocation typed `IEventBus` (`EventBus`) on `IGameContext.Events`
advanced before `OnFixedTick` and cleared atomically on committed scene swaps in
both `GameHost` and `ReplayRunner` (zero C++/C ABI/protocol changes).
Since [Spec 0231](../specs/0231-m5-entity-behaviour-and-gameplay-profiler.md) and
[ADR 0272](../adr/0272-lightweight-entity-behaviour-and-per-system-gameplay-profiler.md),
`Atlantis.Engine` layers reflection-free `EntityBehaviour` + batched `BehaviourHost`
(`SystemScheduler.AddBehaviours`, syncing attached entities via at most one
`IWorldView.GetEntityStates` call/tick with `0 B/tick` steady state and deterministic
`(ExecutionOrder, AttachSequence)` lifecycle/teardown) and opt-in zero-allocation
per-system `GameplayProfiler` (`SystemScheduler.Profiler` / `SystemGameModule.Profiler`,
emitting `atlantis.gameplay_profile/1` JSON with slow-frame culprit attribution)
strictly inside `Atlantis.Engine` (zero C++/C ABI/protocol changes).
Since [Spec 0232](../specs/0232-m5-animation-state-machine-and-async-assets.md) and
[ADR 0273](../adr/0273-animation-state-machine-and-two-stage-async-asset-loading.md),
`Atlantis.Engine` adds reflection-free `AnimationGraph`/`AnimatorHost`
(`SystemScheduler.AddAnimators`, syncing `Exists|Active` once/tick via
`GetEntityStates`, publishing zero-alloc `AnimationEvent`/`AnimationStateChangedEvent`
onto `IGameContext.Events`, `0 B/tick` steady state) and `IAssetLoader` on
`IGameContext.Assets` (`LiveAssetLoader` over C ABI v1.7 with budgeted between-frame
commits and lazy deterministic `HeadlessAssetLoader` in `ReplayRunner`).
Since [Spec 0233](../specs/0233-m5-sdk-polish-and-phase02-readiness.md) and
[ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md),
`Atlantis.Engine` adds `IPlaytestTrace` (`PlaytestTrace` / `0 B` `EmptyPlaytestTrace`
on `IGameContext.Trace`, deterministic `atlantis.playtest_trace/1` events/metrics/rule
assertions) and automatic `GameHost` export for `ProfileReportPath`
(`atlantis.gameplay_profile/1` on `SystemGameModule`), `PlaytestTracePath`, and
`FailOnAssertionFailure`, mirrored in `ReplayRunner.RunHeadless(..., trace: ...)` with
bit-identical entries.
Since [Spec 0235](../specs/0235-m5-android-csharp-host-and-apk.md) and
[ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md),
`Atlantis.Engine` adds multi-touch (`TouchPoint`, `IInputState.Touches`, `0 B/tick`
steady state), normalized `[0..1]` virtual touch bindings (`InputActionMap.BindTouchAction` /
`BindTouchStick2D`), optional `InputReplay` touch events, additive `IGameModule`/`IGameSystem`
`OnPause`/`OnResume` hooks, `GameHost` pause suspension/clock-reset and surface-wait loop,
and quarantined C ABI v1.8 bindings (`AndroidRuntimeHostBridge`), paired with the thin
zero-NuGet `net10.0-android` host library `src/csharp/Atlantis.Android/` (`AtlantisGameActivity`,
zero P/Invoke/`unsafe`, staged into `<sdk>/sdk/android/AtlantisGameActivity.cs`).
Since [Spec 0237](../specs/0237-ui-document-schema-and-authoring-foundation.md),
[Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md),
[ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), and
[ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md),
two zero-NuGet managed UI assemblies sit beside `Atlantis.Engine`: `Atlantis.Ui.Core`
(runtime-safe `atlantis.ui/1` codec, widget catalog, `.afont` CJK metrics/layout, safe-area
`Free`/`Stack`/`ClipRect` layout, `UiInstance`, reusable-buffer `0 B/frame` batching, and
multi-touch/focus input routing) and `Atlantis.Ui.Authoring` (editor/CLI-only single-writer
`UiAuthoringSession`, locks/scope, forward-revision undo, and loopback `atlantis.ui_authoring/1`
client/server, plus `Atlantis.Ui.Cli`). `Atlantis.Engine` references `Atlantis.Ui.Core` only
(enforced by `check_csharp_rules.cmake` and SDK staging), exposes `IGameContext.Ui` (`IUiView`),
extends `InputReplay`/`PlaytestTrace` additively, and targets C ABI v1.9 (`ExpectedAbiMinor = 9u`).
Since [Spec 0242](../specs/0242-ui-components-themes-controllers-bindings-and-samples.md) and
[ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md),
`Atlantis.Ui.Core` adds versioned `atlantis.ui_component/1` templates with stable-part overrides
and safe upgrade checks, `atlantis.ui_theme/1` tokens and responsive breakpoints, visual state
controllers with focus recovery, and zero-load `atlantis.ui_catalog/1` + handle-keyed `0 B/frame`
`UiDataContext` bindings; both `RuinsAdventure` and `TimedRacing` migrate onto `IGameContext.Ui`
with `context.Hud.Clear()` single-renderer discipline while keeping legacy `IHudView`/`MenuScreen`
intact.
Since [Spec 0244](../specs/0244-ui-ai-authoring-cli-and-mcp.md)
([ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md)) and
[Spec 0245](../specs/0245-ui-animations-scroll-lists-incremental-build-and-publish.md)
([ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md)),
`Atlantis.Ui.Core` adds visual-channel animations (`ReducedMotion`, `0 B/frame`) and `O(visible)`
virtualized `ScrollView`/`UiVirtualList`, while `Atlantis.Ui.Authoring` adds dry-run semantic/layout
preview diffs (`UiPreviewDiffEngine`) and bounded deterministic scoped auto-repair (`UiAutoRepairEngine`),
shared by `Atlantis.Ui.Cli` (extended with offline `check-project` and atomic `atlantis.ui_package/1`
`build-package`) and `Atlantis.Mcp`.
Since [Spec 0249](../specs/0249-ui-production-stability-and-e2e-acceptance.md) and
[ADR 0290](../adr/0290-ui-unified-validation-preview-atlas-and-authorization-policy.md),
`Atlantis.Ui.Core` adds unified expanded-tree `UiDocumentValidator` and shared `UiProjectDiscovery`,
`Atlantis.Engine` adds zero-NuGet `UiPngDecoder`/`UiAssetTextureResolver` (binding real OFL `.afont`
atlases with deterministic GPU texture release), `Atlantis.Ui.Authoring` adds session-enforced
`UiSessionPolicy` preview-by-default grants, descendant locks, undo/redo conflict guards, and
request-hash-first idempotency (paired with CLI `--file-digest` CAS and Avalonia textured atlas
rendering / UI-thread notification marshaling), with zero C++, shader, C ABI, or NuGet changes.

---

## Atlantis Editor App

**Status: Approved** (Spec 0064, Phase 1 — the investigative prototype;
[ADR-0125](../adr/0125-out-of-process-editor-platform-and-uniform-client-interface.md),
[ADR-0126](../adr/0126-viewport-embedding-and-input-routing.md),
[ADR-0127](../adr/0127-editor-application-managed-dependency-policy.md),
[ADR-0128](../adr/0128-remote-viewport-camera-and-raycast.md);
E3, the authoring editor, by Spec 0068,
[ADR-0135](../adr/0135-two-document-edit-and-apply.md),
[ADR-0136](../adr/0136-structural-edit-records.md) and
[ADR-0137](../adr/0137-csharp-model-port-held-by-vectors.md)).

**Responsibilities:** the product editor — a separate .NET 10 Avalonia
application (`src/editor_app/`, namespace `Atlantis.Editor`) that is one more
ordinary client of a running Runtime. Phase 1 ships the shell: it starts
`atlantis_runtime --listen 0 --session-file <tmp> --parent-window <h>` where
`h` is an editor-owned Win32 window inside an Avalonia `NativeControlHost`,
reads the session file (port, token, child window), sizes the Runtime's child
(`SetWindowPos`, asynchronous), lists the entities, drives a C# port of the E1
editor camera (orbit and dolly; held to the C++ model by
`tests/csharp/conformance/camera_vectors.jsonl`) through `SetViewportCamera`
from the Runtime's forwarded input, and ray-casts a click through `Raycast`.
It also carries the Phase 1 measurements (frame times, input latency, UI
responsiveness) in its status line and `editor.log`. The checkpoint adopted
V-a (child-window embedding) with route R-a (forwarded input); Spec 0066's input
investigation kept R-a (Plan 0066 J8). Since Spec 0066 (R7) a pick also outlines
the hit entity and draws a translate Gizmo at its translation through
`SetViewportOverlay` (`GizmoOverlay`: one screen-constant group of axis segments
with cone tips, on top). A miss clears both; the Gizmo hit-tests and edits
since Spec 0068.

Since Spec 0068 (E3) the app is the authoring editor, over a headless model
library of its own (`src/editor_app/Atlantis.Editor.Model/` — plain .NET, no
Avalonia, no package): E1/E2's models ported to C# and held to the C++ models
by the generated vectors of `tests/csharp/conformance/` (the camera, extended
to the whole model; picking and markers; the Gizmo's math and J2's handle
functions; the world-matrix solve; E2's property-history transcripts), beside
new C# models with no C++ reference (ADR-0137) — the tree Hierarchy, the
reflective Inspector, the selection, the apply controller and the structural
edit records. Its editing is two-document (ADR-0135): a Gizmo drag writes
disposable previews to the Runtime World one transaction per batch (the
dragged node and up to 256 descendants, Plan J3), and every committed edit —
a release, an Inspector commit, a Hierarchy command, an undo or a redo — is
one authoring transaction submitted with its apply (J8), coalesced while one
is in flight. The history is the editor's own (ADR-0136): property records and
structural ones (a node's or component's life with every value, the active
camera, a parent), refused and dropped when the document no longer holds what
the edit left; it survives applies and clears on `DocumentReopened`. Apply,
save and play are always shown: the apply state (including `pending: paused`),
Save with the imported-scene refusal, and Play/Pause/Step through
`RuntimeControl`. The engine, the wire and both SDKs are unchanged by E3.

**Depends on:** Atlantis C# SDK as a project reference, and its NuGet packages
under ADR-0127: only packages on `src/editor_app/allowed_packages.txt` (Phase
1: Avalonia, Avalonia.Desktop, Avalonia.Themes.Fluent, 12.1.4, MIT), each
pinned exactly in `src/editor_app/Directory.Packages.props`, committed
`packages.lock.json` per project, locked-mode restore, its own `NuGet.config`
(sources cleared, nuget.org alone — or the directory in
`ATLANTIS_NUGET_OFFLINE_FEED`, populated from the lock files by
`src/editor_app/populate_offline_feed.cmake`); all checked by
`cmake/check_editor_app_packages.cmake`, whose refusals are themselves tested.
Its only engine access is the C# SDK over `atlantis.remote/1`: it links no
native engine code, loads nothing into the Runtime, has no host interface of
its own, and P/Invokes `user32` only on its own windows and the Runtime's
hosted child (editor-side OS UI work, not engine code — Plan 0064 J5).
**Not a C++ module and not in the native dependency graph.**

**Depended on by:** nothing. CMake declares it (`atlantis_editor_app`, its
tests `atlantis_editor_app_tests`, and the ctest label `editor_app`) only with
`ATLANTIS_BUILD_EDITOR_APP=ON` (default `OFF`) and a .NET 10.0.1xx SDK, from the
root `CMakeLists.txt`; a default configure declares
nothing and fetches no package. Android never declares it.

**Extension points:** Phase 2 and later (E5, E4, E6 in the maintainer's
order; E3, the authoring editor, shipped as Spec 0068) are specified after the
Phase 1 checkpoint; each capability they need is added to the shared client
surface for the wire, the CLI and both SDKs in the same Spec (ADR-0125 D2).

---

The authorized Windows Saved Scenes workspace also opens a saved unit inside the
same Editor through [Spec 0160](../specs/0160-project-workspace-scene-switch.md).
The window owns process staging and publication. Each Runtime still owns its
child window and authoring document. The Editor checks complete existing build
evidence and the candidate's editable source before replacing its active
Worker and native parent. At most two verified build proofs are retained in
one window. The durable receipt remains single-slot. Since
[Spec 0194](../specs/0194-runtime-dynamic-catalog-and-scene-loading.md)
([ADR-0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md)),
`atlantis_runtime` and `Atlantis.Editor` accept executable-private
`--catalog <path>` + `--scene-guid <guid>` (read-only by default; explicit
paired `--catalog-source <path>` + `--assets-root <dir>` for live authoring and
write-gated flags), Saved Scenes builds target `--target atlantis_asset_catalog`
(receipt v3, skipping engine/shader recompilation) and launch/switch on the
Editor's own `atlantis_runtime.exe`, and cleanup process-use checks verify
`--catalog` and `--catalog-source` alongside `--runtime`. Since
[Spec 0210](../specs/0210-m2b-editor-project-workflow-schema-diagnostics-playtest.md)
([ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md)),
`Atlantis.Editor` also accepts `--project <dir>` (auto-resolving sibling SDK
`atlantis_runtime.exe` and `atlantis_project.exe` and delegating build, glTF
import/reimport, and reference checks off the UI thread), inspects
`GameLogic.dll` PE `AssemblyMetadata("Atlantis.GameplaySchema")` via pure-BCL
`PEReader`/`MetadataReader` inside `Atlantis.Editor.Model` without referencing
`Atlantis.Engine` or loading user DLLs, and routes `--project` Play/Stop to an
isolated `atlantis_project run` child process tree with verified
`EditStateSnapshot` restoration. Since
[Spec 0222](../specs/0222-m4-editor-inspector-component-authoring.md)
([ADR 0263](../adr/0263-editor-gameplay-component-sidecar-editing-and-undo.md)),
`Atlantis.Editor.Model` also merges built-in `BoxCollider`/`TriggerBox`
schemas with the PE reader, edits/validates/atomically saves per-scene
`atlantis.scene_components/1` sidecars with read-only malformed/future-file
protection, and coordinates local component undo with remote `EditHistory` via
`CombinedUndoRouter`, while `Atlantis.Editor` renders the `--project`
Inspector **"Gameplay Components"** section with unified `Ctrl+S`/dirty/leave
safety (zero C++, protocol, `Atlantis.Engine`, or NuGet changes). Since
[Spec 0223](../specs/0223-m4-fast-iteration-and-script-diagnostics.md)
([ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md)),
`Atlantis.Editor.Model` also parses `atlantis.iteration_report/1` and structured
MSBuild/runtime `ScriptDiagnostic` records (`file:line:col`) with project-scoped
source path guards, while `Atlantis.Editor` runs `atlantis_project build --json`
and optional Playtest `--iteration-timing-json`, displaying script/Playtest
diagnostics and iteration timing inside `ProjectIssuesPanel` with Copy
`file:line` and safe Open File actions (auto-opening on script build failure or
Playtest exception). See
[ADR-0202](../adr/0202-editor-owned-scene-handoff.md),
[ADR-0235](../adr/0235-runtime-dynamic-catalog-and-scene-loading.md),
[ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md),
[ADR 0263](../adr/0263-editor-gameplay-component-sidecar-editing-and-undo.md), and
[ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md).
Since [Spec 0241](../specs/0241-ui-desktop-editor-workspace-and-preview.md)
([ADR 0282](../adr/0282-ui-editor-model-boundary-combined-undo-and-preview-parity.md)) and
[Spec 0242](../specs/0242-ui-components-themes-controllers-bindings-and-samples.md)
([ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md)),
`Atlantis.Editor.Model` also references pure-managed zero-NuGet `Atlantis.Ui.Core` and
`Atlantis.Ui.Authoring` (zero Avalonia, zero `Atlantis.Engine`, zero `GameLogic.dll` load),
adds `UndoLane.Ui` to `CombinedUndoRouter`, and owns headless `UiEditorWorkspaceModel`
(1-drag=1-tx snap controller, schema-driven inspector, zero-load `ui_catalog.json` loading,
Core-parity `UiInstance` preview with `lastGoodRevision` fallback, loopback `ui-session.json`
hosting, and Playtest draft snapshot/restore), while `Atlantis.Editor` hosts the Avalonia
`UiCanvasControl` + `UiEditorWindow` (`Window -> UI Editor` and standalone `--ui`/`--ui-smoke`)
with `allowed_packages.txt` unchanged.
Since [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md)
([ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) D1, D5),
[Spec 0354](../specs/0354-physics3d-p3-character-controller.md)
([ADR 0388](../adr/0388-physics3d-p3-character-virtual-proxy-step-order-and-root-motion.md) D4),
[Spec 0356](../specs/0356-physics3d-p4a-joints-and-constraints.md)
([ADR 0390](../adr/0390-physics3d-p4a-twobody-constraints-local-entity-space-and-break-events.md) D4), and
[Spec 0359](../specs/0359-physics3d-p4b-ragdoll-and-vehicle-constraint.md)
([ADR 0393](../adr/0393-physics3d-p4b-ragdoll-hierarchy-wheeled-vehicle-and-step-hooks.md) D4),
`Atlantis.Editor.Model` also registers all 13 built-in 3D physics schemas/defaults/validators in
`GameplaySchemaInspectorModel` (including P3 `CharacterController3D` `72 B`, P4-A `FixedJoint3D` `56 B`,
`HingeJoint3D` `112 B`, `DistanceJoint3D` `68 B` with optional nil world-anchor `ConnectedEntity`, and P4-B
`VehicleChassis3D` `84 B`, `VehicleWheel3D` `72 B`) and owns pure-managed zero-Jolt `PhysicsColliderOverlay`
(Box/Sphere/Capsule/Mesh `.amesh`/HeightField/feet-anchored `CharacterController3D` capsule/joint anchor,
hinge axis, limit arc, spring coil, vehicle tire circles, suspension travel struts, steer arrows, and legacy
wireframes, role-colored with red invalid-transform, self-link, `CharacterController3D`+`Rigidbody3D`, or
invalid-vehicle-hierarchy conflict highlight),
while `Atlantis.Editor` exposes typed checkbox/enum-dropdown Inspector controls and a Viewport `Physics Colliders`
toggle composed into `EditorWorker.Viewport.cs` `SendOverlay` (zero Jolt linkage, zero `atlantis.remote/1` or NuGet changes).


## Atlantis MCP

**Status: Approved** ([Spec 0070](../specs/0070-agent-tool-layer.md),
[Spec 0071](../specs/0071-agent-tool-authoring-failures.md),
[ADR-0138](../adr/0138-agent-tool-layer-host.md)); this section describes the
implemented managed host, independently of the document's proposed baseline.

**Responsibilities:** `src/mcp/Atlantis.Mcp/` (`Atlantis.Mcp`) is a console
MCP server over stdio and an ordinary client of one running Runtime. Its
closed tool registry is versioned with `atlantis.remote/1`: 23 exact tools
for World queries/transactions/failures, the authoring document and lifecycle,
and Runtime control; seven convenience tools composing exactly one authoring
transaction; two event drains. The declarations and argument schemas live in
[`ToolRegistry`](../../src/mcp/Atlantis.Mcp/ToolRegistry.cs) and its partial
files, with structural argument checks in
[`ToolSchemas`](../../src/mcp/Atlantis.Mcp/ToolSchemas.cs). The host invents no
command, policy, retry or privileged capability. Schema tools return the
engine's descriptors; document edits reach the Runtime on explicit apply,
whereas World writes are disposable runtime changes.

Wire results retain their original JSON text. With MCP 2026-07-28 and later,
structured content is the same JSON value; for older negotiated revisions,
a non-object value is wrapped as `{"result": <wire value>}` to satisfy MCP's
object-only structured-content shape. Object values, refusal flags and image
blocks are unchanged; this compatibility envelope adds no Atlantis semantics.
Refusals retain their reason strings as MCP tool errors. In particular,
`authoring.drain_failures` forwards `authoring.drainFailures` with `{}`,
returning the complete ordered ticket/error array: an empty array succeeds,
a nonempty array has `isError: true`. Submission tickets do not prove edit
success. Clients submit, explicitly drain their own connection's failures
and correlate tickets, then apply an edit with no refusal. The drain consumes
all outstanding failures on that connection, independently of event drains;
the host does not settle, retry or apply inside a convenience call. A stale
node can produce `UnknownNode`; ordinary overwrites gain no version check or
editor-history conflict semantics.

**Depends on:** Atlantis C# SDK by project reference and the official
`ModelContextProtocol` package, pinned at 2.3.0. ADR-0127's mechanism is
applied to this area's own `src/mcp/allowed_packages.txt`, central exact pins,
committed per-project lock files, locked restore and `NuGet.config`.
`ATLANTIS_NUGET_OFFLINE_FEED` can select a local package feed. The shared
`cmake/check_editor_app_packages.cmake` checks both managed areas with
negative tests; the C# SDK remains zero-NuGet. No native library, Runtime
header, engine plugin or SDK/protocol extension is involved.
**Not a C++ module and not in the native dependency graph.**

**Ownership and lifetime:** one process owns one SDK session and one
unrestricted subscription per event family, created at connect. Their IDs
remain private; `world.drain_events` and `authoring.drain_events` return and
clear the corresponding connection's queue. No subscribe/unsubscribe tools,
push notifications, resources or prompts are exposed. Failed subscriptions
retain their refusal for the drain to report without retry. The internal
`IAtlantisSession` adapter serializes calls to the synchronous, non-thread-safe
SDK session, including the host's liveness checks. The host exits on stdin
closure or session death and opens no listening socket; SDK disconnect owns
subscription cleanup. Stdout carries only MCP; diagnostics go to stderr.

`control.step` with capture preserves the frame report and returned path and
adds the PNG bytes as an MCP image block. Capture is observed after explicit
apply and `Applied{generation}` (step first if the Runtime is paused). An
unreadable capture is a tool error retaining the report, not a fabricated
image or another step.

**Depended on by:** no engine module. CMake declares `atlantis_mcp` and,
with tests enabled, `atlantis_mcp_tests`, only under `ATLANTIS_BUILD_MCP=ON`
(default OFF) with a .NET 10.0.1xx SDK. A default configure declares neither
and restores no MCP package; Android never declares them. Build with
`cmake -S . -B build -DATLANTIS_BUILD_MCP=ON`, then
`cmake --build build --config Debug --target atlantis_mcp_tests`. Configure
Bistro content through the Runtime's existing content option for both live
tests; `ctest --test-dir build -C Debug -L mcp --output-on-failure` runs the
tool, package-policy and available live tests. Only the test target depends
on the native Runtime executable.

An MCP client launches `dotnet <build>/csharp/Debug/Atlantis.Mcp/Atlantis.Mcp.dll`
with optional `--session <path>`; discovery falls back to `ATLANTIS_SESSION`,
then `./.atlantis/runtime.session.json`, relative to the host's working
directory. Start the Runtime separately with `--listen` as for any client.

**Extension points:** new capabilities require the shared wire/CLI/SDK Spec
path of ADR-0125 D2; resources/prompts, push, multiplexing and non-stdio
transports remain outside this host's approved scope.

Spec 0081 adds exactly two read-only MCP tools, `assets.list` and `assets.get`,
using the existing raw SDK request path. The product editor's Assets tab uses the
same managed SDK on its existing worker: local type/source/GUID filters, details,
dependency navigation and clipboard GUID copy, with a first-query snapshot/restart
note and explicit Reload view. `Atlantis.Editor.Model.AssetBrowser` holds UI-free
view state and rejects obsolete callbacks. Asset selection does not change the
Hierarchy or history; reference edits retain the existing Inspector transaction
and undo/redo path. No editor-only channel, asset writer or new package.

Spec 0082 adds an owner-modal generic reference chooser for editable, successfully
read schema-marked AssetGuid fields. It has its own AssetBrowser state on the UI
dispatcher; the existing session worker captures and rechecks the immutable target
before one ordinary Inspector transaction/apply/history operation. Ordered document
events make target invalidation sticky; local request tokens distinguish closed
browser callbacks from an already submitted confirmation. No new wire/SDK call,
metadata, compatibility check, native dependency, worker or history model.
See [Spec 0082](../specs/0082-generic-asset-reference-picker.md).
Since [Spec 0244](../specs/0244-ui-ai-authoring-cli-and-mcp.md) and
[ADR 0285](../adr/0285-ui-mcp-tool-tier-scoped-auto-commit-and-bounded-repair.md),
`Atlantis.Mcp` adds zero-NuGet `<ProjectReference>` to `Atlantis.Ui.Core` and `Atlantis.Ui.Authoring`
(`src/mcp/allowed_packages.txt` stays strictly `ModelContextProtocol` only) and exposes a mode-gated
closed 9-tool `ui.*` tier (`describe`, `read`, `query_layout`, `preview_diff`, `commit`, `undo`, `redo`,
`save`, `validate_and_repair`) when invoked with `--ui-session <ui-session.json>` or `--ui-dir <assets/ui>`
(optionally alongside `--session`), leaving existing `--session`-only 3D MCP tools byte-identical.

---

## Atlantis Runtime

[Spec 0177](../specs/0177-windows-opaque-deferred-prototype.md) and
[ADR 0222](../adr/0222-windows-opaque-deferred-probe.md) add the explicitly built
Windows test executable `atlantis_deferred_opaque_probe`. Its private Runtime
host chooses Forward opaque or Deferred opaque once at startup. Deferred
material realization uses the normal per-material pipeline and texture
ownership, with the record fragment stage selected for standard Opaque and Mask.
The Runtime owns the three RGBA16F targets, sampleable D32 and fullscreen resolve.
The private Renderer borrows those resources for the `OpaqueRecords` and
`DeferredResolve` passes and reuses the ordinary shadow producers and output
transform. The production default is Forward. [Spec 0178](../specs/0178-windows-deferred-frame-integration.md)
adds the explicit Windows `--render-path forward|deferred` launch request and
effective-path log to Runtime and the Editor child launcher. Runtime owns the
admitted resources and material pipeline exchange. Renderer adds the mixed
opaque records, resolve and read-only-depth Forward Blend continuation, then
uses the established Bloom and output chain. Renderer receives borrowed
attachments and records work through RenderGraph. Capture admits independently
with isolated bindings. Typed RHI factories can refuse an optional allocation
ceiling and report padded committed bytes for per-view accounting.
See [ADR 0223](../adr/0223-windows-deferred-view-admission.md),
[ADR 0224](../adr/0224-deferred-frame-continuation.md) and
[ADR 0225](../adr/0225-deferred-allocation-budget.md).
Since [Spec 0196](../specs/0196-renderer-scene-pipeline-orchestration.md) and
[ADR 0237](../adr/0237-renderer-scene-pipeline-and-view-orchestration-boundary.md),
`RuntimeApplication` no longer includes `src/renderer/src/` or implements
Deferred/effect pipeline orchestration directly; instead, it holds
`std::optional<renderer::SceneRenderPipeline> renderPipeline_` and
`renderer::SceneRenderView liveView_` (plus capture-scoped isolated effect
resources in `frame_capture.cpp`), supplying compiled SPIR-V/reflection via
`RenderPipelineShaderSet`, keeping Asset-to-GPU realization, World extraction,
UBO byte-layout writing, `Device::submit()` / `waitIdle()`, `Presentation`, and
PNG capture encoding in `Atlantis Runtime`.

**Status: Approved, implemented** (Spec 0013, ADR-0046/ADR-0047, all
`Accepted`; extended by Spec 0014, ADR-0048–ADR-0051, all `Accepted`) —
this section states the real, built boundary for the Windows windowed
path; Android is implemented (Spec 0034) and was verified with the Bistro
scene (Spec 0046), while iOS remains future, not implemented (see Extension
points). **Further extended by Spec 0015 (`Approved`), ADR-0052–
ADR-0054 (all `Accepted`) — implemented and merged via
[PR #74](https://github.com/slmao/Atlantis/pull/74) (2026-08-23); the
scene-loading description below already reflects that PR's own code.
Further extended again by Spec 0018 (`Approved`), ADR-0059/ADR-0060
(both `Accepted`) — implemented and merged via
[PR #88](https://github.com/slmao/Atlantis/pull/88) (2026-08-28); the
Responsibilities/Ownership descriptions below already reflect that PR's
own code.**

**Responsibilities:** the actual composition root. A private
`atlantis_runtime_host` static library (`Atlantis::RuntimeHost`) owns
the object model, initialization sequence, per-frame orchestration, and
shutdown; a thin `atlantis_runtime` Windows executable contains only the
`main()` entry point that constructs and drives it. Owns a Platform
session for the OS being built (Windows Platform or Android Platform; iOS
not implemented), creates the RHI `Device` and (on the first `SurfaceCreated`
event) `Presentation` via the Vulkan Backend, loads both the
`minimal_mesh` and (Spec 0018) the `MaterialKind::UnlitTextured`
built-in Shader-System-compiled shader pairs, and (since Spec 0047) loads
the assembled asset catalog, resolves the configured scene's GUID through it
(`BootstrapConfig::assetCatalogPath` and `sceneAsset`; type and
artifact-schema checks on every record), decodes its `ValidatedSceneData`,
resolves and loads every distinct mesh it references (in ascending
first-reference order, never `AssetId`-sorted order — a keyed
`meshResourceMap_`, not a single hardcoded asset) — since Spec 0018,
also resolves and loads every distinct material an entity's
`Renderable` names (and each material's own referenced texture,
deduplicated by texture `AssetId`) into two further CPU-only maps, all
published atomically together — and, since Spec 0051, bakes it into the
Runtime World via `atlantis::world::bakeScene()` (a `BakedScene`: an ECS
world, its `EntityGuidMap` and the active camera; the loaded scene's GUID is
kept beside it, and a Runtime-private `resolveEntityRef()` resolves a
persisted `EntityRef` through that map — unknown scene, unknown entity or dead
entity is an explicit error, ADR-0097 D6) — replacing the former fixed,
hardcoded six-entity validation scene Spec 0014 shipped. It owns the
`BakedScene` (on the heap, so its address survives the application's own
move) and, since Spec 0052, the `RuntimeWorldAccess` boundary over it, the
only way a client reaches the Runtime World; since Spec 0054 clients connect
through `openConnection()` (Atlantis Connection's InProcess endpoint over that
boundary, created at the first call), and `atlantis_runtime --exec` runs an
Atlantis CLI script one line after each frame. Each frame: first applies the
commands clients submitted since the previous frame
(`RuntimeWorldAccess::applyPending()`), then collects
the active camera, lights and renderables from the baked world through the
shared `collect*()` functions in `scene_extraction.h` (node order; no
transform pass — the hierarchy was resolved at bake time), extracts the
active camera's view/projection matrices, computes which referenced
materials are not yet GPU-realized and realizes them (only materials the
scene load loaded; since Spec 0052 an entity naming any other material is
skipped as unresolvable rather than aborting the frame. Spec 0018 — a
new, independently-testable `material_realization.h`/`.cpp` module;
each realized material's own texture-upload RenderGraph pass is
recorded into the same `CommandList` the draw graph below also uses,
before it), and builds one `DrawItem` per renderable entity via a
Runtime-private adapter (`scene_extraction.h`/`.cpp` — eye/forward-only
camera extraction, never a right/up column, so it stays correct under a
sheared hierarchy; per-entity mesh `AssetId` resolution against
`meshResourceMap_`'s own key set — a keyed-map membership check,
replacing the project's own former single hardcoded asset comparison;
per-entity material resolution, since Spec 0018, through a priority
chain — a pending format-rebuild candidate, then a material realized
this same frame, then the persistent map — falling back to a single
hardcoded `Material` only when `materialAsset` is absent, and skipping
the entity for this frame only, never substituting the fallback, when
it is present but not yet realized), acquires a `RenderTarget` from
`Presentation`, hands the `DrawItem`s to `Renderer`, submits (one
`CommandList`, one `submit()` covering any upload passes plus the draw),
then presents. On a color-format change, Spec 0018 rebuilds a complete
*candidate* batch (the fallback `Material` plus every existing
per-material entry) without touching the live bundle, records this
frame's own draw graph against the candidate only, and swaps the
candidate in only after this frame's own `submit()` returns `Ok` —
never destroying the old bundle while GPU work that could still
reference it (the previous frame's) might not yet have finished, and
never mixing an old-format `Pipeline` with a new-format `RenderTarget`
on a rebuild failure (an unconditional empty `DrawItem` list for that
one frame instead). Also responds to
Platform-delivered lifecycle events;
Android-specific lifecycle handling (surface destroyed/recreated, app
paused/resumed) remains TBD, see Open Questions in
[threading.md](threading.md).

**Depends on:** Atlantis Platform, RHI (Device + Presentation), Renderer,
Shader System (both targets), Asset System, World, Core, and — since Spec
0054 — Atlantis Connection (`RuntimeApplication` owns the InProcess client
endpoint); the `atlantis_runtime` executable alone also links Atlantis CLI,
which it hosts (`--exec`), and — since Spec 0055 — Atlantis Remote's server
half (`--listen`), and — since Spec 0056 — Atlantis Editor (`--editor`),
attached as the frame's overlay (`FrameOverlay`, ADR-0108 D4; since Spec 0062
the overlay may also supply the Viewport's camera, ADR-0123 D1, and
`RuntimeApplication` answers its picks and bounds over CPU mesh geometry kept
only under `BootstrapConfig::retainPickGeometry`, ADR-0123 D2 — set by
`--editor` and, since Spec 0064, by `--listen` unless `--no-pick-geometry`,
ADR-0128 D2). Since Spec 0064 (ADR-0128 D1) `RuntimeControlHost` also carries
`setViewportCamera` and `raycast`: the control camera is drawn at the same
place 5 when no overlay supplies one, and `raycast` is `pickRenderable()`;
[ADR-0165](../adr/0165-shared-viewport-navigation-query.md) adds an on-demand
read of the active scene camera and selected World bounds through the same
RuntimeControl boundary, using existing retained CPU geometry and live transforms;
and `atlantis_runtime --parent-window <HWND>` (command line only, not with
`--editor`) runs the Runtime in Platform's child-window mode, writing the
session file — with the child's handle in its `window` field — once the first
frame has created the surface (ADR-0126 D2/D3). Since Spec 0065 the
`atlantis_runtime` executable alone also links Atlantis Authoring and hosts its
session (`authoring_host.*`, executable-private), finding the scene's source
through the committed catalog source and the build's generated import sources
(paths compiled in: a development tree only, ADR-0129). Since Spec 0055
`atlantis_runtime_host` also links the existing `Stb::Stb` (PRIVATE; frame
captures written as PNG). **Not** RenderGraph as a link dependency — `Renderer::drawFrame()` already owns RenderGraph
construction/compilation/execution internally; the few one-pass graphs
Runtime records itself (the capture's readback copy, Spec 0055; the overlay's
font-atlas upload, Spec 0056) use the RenderGraph headers Renderer exposes
publicly (a correction to this section's own earlier, `PROPOSED`-era text,
which listed RenderGraph as a direct dependency before any real Runtime code
existed to check that claim against). This is the
**only** module permitted to depend on Atlantis Platform.

**Depended on by:** nothing (it's the executable) — and, per its own
design, `Atlantis::RuntimeHost` specifically is not to be depended on by
any *other* top-level module either, even though it is technically a
linkable library: it exists solely so `tests/runtime/`'s own GPU-
independent lifecycle/error-classification tests can exercise real
composition logic without a device or a window.

**Ownership:** a `PlatformSession` RAII guard (wrapping
`platform::initialize()`/`shutdown()`) is declared as the composition
object's *first* member, so it is destroyed *last* by ordinary C++
reverse-declaration-order destruction — a compiler-enforced guarantee
that the window outlives every GPU resource, not a hand-sequenced
convention. `Device`, `Presentation`, a keyed map of every loaded
`Mesh` (`meshResourceMap_`, since Spec 0015 occupying the single `Mesh`
member's own former declaration slot, so the guarantee below is
unchanged, not newly invented), the camera `Buffer`, the depth
`Texture`, and (since Spec 0018) four material-related members in place
of the former single `Material` — a texture-`AssetId`-keyed
`SampledTexture` map, a material-`AssetId`-keyed `Sampler` map, a
material-`AssetId`-keyed `Material` map, and the single fallback
`Material` — are owned in that reverse order below it, each held as a
`std::unique_ptr<T>` map *value* so a borrowed raw pointer into any of
them is address-stable regardless of map rehash/move; the declaration
order keeps every `SampledTexture`/`Sampler` a `Material` might borrow
destroyed strictly after that `Material`, matching `fallback Material →
per-material Materials → Samplers → SampledTextures → Texture → Buffer
→ Mesh(es) → Presentation → Device → PlatformSession`/window as the
fixed destruction sequence.
`RenderTarget` instances acquired each frame are short-lived and scoped
to that frame — see [resource_lifetime.md](resource_lifetime.md).

**Public/private boundary:** `atlantis_runtime_host` is a private
composition library — not a public dependency surface any other module
may consume, despite being a real, linkable CMake target (see Depended
on by, above). `atlantis_runtime`'s own `main()` (Windows; on Android,
`android_main` in `atlantis_runtime_android`) contains no composition logic of its own beyond building
a fixed configuration from build-tree paths and driving
`atlantis_runtime_host`'s own already-public API.

Since Plan 0059 (ADR-0117) the `atlantis_runtime` executable's startup layer
hosts `--benchmark` (`benchmark_*` sources, private to the executable like
`editor_attachment`, never part of `atlantis_runtime_host`): it requests the
window size, applies a variant through `openConnection()`, runs the measured
loop around `runFrame()` and writes the `atlantis.benchmark/1` document.
`runFrame()` itself gains only `ATL_PROFILE_*` lines; its other text is guarded
unchanged. See [profiling.md](../process/profiling.md).

Since Plan 0060 (Spec 0060, ADR-0118, ADR-0119) the same startup layer hosts `--gate`
(`gate_*` sources, Windows only, private to the executable, never part of
`atlantis_runtime_host`): it launches child `--benchmark` processes (each pinned to
a high priority class with process power throttling off), aggregates their documents
into `atlantis.benchmark.set/1`, compares that to a committed baseline under
`tests/performance/baselines/` with a pure evaluator and prints an
`atlantis.benchmark.gate/1` verdict. It adds no module, no dependency and no public
API, and touches nothing in the frame path. See
[performance-contract.md](../process/performance-contract.md).

Since Spec 0065 ([ADR-0131](../adr/0131-authoring-apply-and-runtime-scene-reload.md)
and its amendments) Runtime can replace its scene:
- `requestSceneReload(ValidatedSceneData)` stores one pending reload (a newer
  request replaces it); only an explicit apply reaches it;
- `runFrame()` performs it at a named swap point right after the frame's
  command application and under the same condition, so a pause holds it with
  the commands; the frame that applies the held commands (a step, or running
  again) applies them to the old World first;
- the swap is all or nothing: the new scene's meshes, materials and textures
  resolved through the catalog reusing everything loaded, a new bake and
  `RuntimeWorldAccess`, `scene_` and the World access swapped together, and the
  InProcess endpoint re-bound — the old World's queued events and failures
  delivered, no command pending, tickets still increasing; then, after
  `waitIdle()`, every resource the new scene no longer references released; on
  any failure nothing is swapped;
- `RuntimeStatus.sceneGeneration` counts the swaps (E2's history clears on its
  change).

Spec 0083 / [ADR-0144](../adr/0144-correlated-authoring-apply-outcomes.md)
tags the same single pending slot with an apply id. Runtime produces the
post-frame outcome; the executable-private bridge publishes it to Authoring
before clients poll. Authoring owns document revisions and bounded result
metadata, with the last successful projection retained separately. Connection
defines the shared receipt/status values; Remote carries them unchanged, and
CLI, the SDKs and MCP expose them. Editor App observes its own receipt over the
C# SDK and suspends automatic apply on failure or uncertain completion.
Document edits and undo/redo remain available; Retry applies the latest document
without replaying a transaction. No new World operation or Editor-only channel
is involved. See [the wire contract](remote_protocol.md#53-correlated-authoring-apply-spec-0083--adr-0144).

Spec 0084 and [ADR-0145](../adr/0145-authoring-asset-reference-target-types.md)
put the expected cooked type on the Asset System's authoring field
descriptors. Core carries the optional token and Authoring publishes the
same descriptors to Remote, CLI, SDKs and MCP. Editor App uses the token
against its existing catalog snapshot to filter candidates. Runtime still
validates the full scene and its dependencies at reload.

Spec 0085 and [ADR-0146](../adr/0146-managed-asset-rebuild-and-generation-publication.md)
add managed rebuild to Connection's asset interface. The Windows Runtime
executable owns the opt-in coordinator and worker. It drives the configured
Tools pipeline in an exclusive staging workspace and publishes complete
generations for explicit startup selection. Remote carries the two
operations to the same CLI, SDK, Editor and MCP clients. RuntimeHost,
Authoring and the frame loop acquire no build or process ownership.

[Spec 0086](../specs/0086-new-asset-import.md) extends the private Windows
asset build coordinator with project-owned glTF registration and shared
import receipts. CMake and Tools still own producer execution. The
Runtime selects a frozen generation for discovery and authoring. Clients
share the same operations through Connection and Remote. See
[ADR-0147](../adr/0147-managed-import-registration-and-publication.md).

[Spec 0094](../specs/0094-basic-material-authoring.md) and
[ADR-0153](../adr/0153-managed-material-authoring-and-draft-preview.md)
extend the same private Windows asset worker with Create, Copy, Edit and
Resume for the basic PBR subset. The worker owns source settlement,
freezes the exact managed source bytes with a generation, and reuses
the existing locks, slot and catalog build. Connection owns the typed
values; Remote, CLI, both SDKs and MCP expose the same four operations.
The Editor holds only its local draft and receipt. Draft preview uses
the 0092 isolated render path and shared permit; it creates no
persistent asset identity and changes neither scene nor active catalog.

[Spec 0095](../specs/0095-texture-import-and-base-color-binding.md) and
[ADR-0154](../adr/0154-managed-base-color-texture-import.md) add a shared
standalone PNG import and status pair. The Windows asset worker owns
registration, publication and bounded verification of frozen producer
evidence. The cooker owns PNG decoding and output formatting. The
material editor binds the activated Texture through the existing GUID
dependency and preview path.

[Spec 0096](../specs/0096-pbr-texture-editing.md) adds an exact shared
recipe for existing normal and emissive slots. Runtime validates the
complete frozen material independently of the client version. Editor
and the other clients use the same authoring worker and receipt history.
The bounded between-frame preview uses the existing shader variants with
request-owned normal and emissive resources. [ADR-0155](../adr/0155-pbr-material-map-authoring.md).

[Spec 0097](../specs/0097-linear-normal-map-import.md) adds managed linear
+Y PNG registration to the same worker. The registered leaf identifies the
immutable role, and normal-bearing generations record it in v5 frozen
evidence. The two client surfaces filter one shared receipt history by kind.
[ADR-0156](../adr/0156-managed-linear-normal-map-import.md).

[Spec 0098](../specs/0098-metallic-roughness-texture.md) adds the managed
metallic-roughness role and a third exact shared material recipe. Asset
System owns the source key and compatible cooked format pairs. Runtime
validates the frozen role, loads the texture and owns resource settlement.
Renderer uses the extra sampler only for mapped opaque direct-lit
materials. Editor, CLI, SDKs and MCP use the shared operations.
See [ADR-0157](../adr/0157-metallic-roughness-texture.md).

[Spec 0099](../specs/0099-occlusion-texture.md) adds the Occlusion texture
role and a fourth closed recipe. Runtime validates the frozen inputs and
realizes AO through RenderGraph with one optional IBL binding. Studio
preview uses request-owned environment resources under the existing
shared admission and drain. [ADR-0158](../adr/0158-occlusion-texture.md).



Since Spec 0066 ([ADR-0132](../adr/0132-viewport-overlay-surface.md) D4,
[ADR-0133](../adr/0133-attachment-load-after-the-scene.md) D5) Runtime draws
the clients' Viewport overlay:
- `RuntimeControlHost::setViewportOverlay` keeps the union it is given
  (well-formedness checked; the per-client limits are Remote's server's) and
  hands it to `RuntimeApplication`;
- the overlay's shaders are loaded and its pipelines built at the first frame
  with a non-empty overlay, never at startup, so startup, Android's packaged
  shaders and every frame without an overlay are unchanged (Plan 0066 J11);
- each such frame resolves the selection through the bake's `EntityGuidMap` to
  draw items at the current `WorldMatrix`; an unknown, destroyed or
  non-Renderable entity is skipped silently;
- it draws at one named place of `runFrame()`, right after `drawFrame()` and
  before the editor's UI pass. With an overlay, `drawFrame()` stops in
  `ColorAttachmentOutput` and `Renderer::drawViewportOverlay()` continues from
  its returned end states to the frame's final state (present source, or
  shader-read under `--editor`); without one, the call is unchanged;
- a capture's re-render draws only its step request's `captureOverlay`, never
  the union.

**Extension points:** the headless entry point (offscreen target
construction instead of Platform/Presentation) remains a future,
unimplemented Runtime-level (or Tools-level) concern that would reuse the
same Renderer/RenderGraph — see
[overview.md](overview.md#windowed-vs-headless-the-shared-path-across-platforms).
Not implemented by Spec 0013, which is windowed-only by explicit design.
Future iOS Runtime entry point: not designed.

Since [Spec 0203](../specs/0203-standalone-project-and-binary-distribution.md)
and [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md),
the `atlantis_runtime` executable startup layer (`src/runtime/cli.*`,
`src/runtime/main.cpp`) also accepts `--shader-manifest`,
`--default-environment`, and `--default-environment-meta`, and auto-discovers a
sibling precompiled SDK layout (`<exe_dir>/../sdk_manifest.json`) when running
outside the CMake build tree, falling back to compile-time `ATLANTIS_RUNTIME_*`
paths inside the build tree. `Atlantis::RuntimeHost` is unchanged.

Since [Spec 0205](../specs/0205-managed-csharp-runtime-host.md) and
[ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md),
Atlantis Runtime also owns a peer Windows shared-library entry point
`atlantis_runtime_capi` (`src/runtime/capi/`, strict C11 header
`atlantis/runtime_capi/atlantis_runtime_capi.h`), linking private
`Atlantis::RuntimeHost` and `Atlantis::RemoteServer` only (preserving
[ADR-0047](../adr/0047-runtime-host-executable-library-structure-and-test-boundary.md)
and keeping `atlantis_runtime.exe` pure C++20). `RuntimeApplication` exposes
three additive hooks (`applyPendingWorldCommands()`, `requestClose()`, and
`setPlatformEventObserver()`); all C ABI world access routes through
`RuntimeConnection`, with `atlantis_rt_set_entity_transform()` updating
`Transform` and `WorldMatrix` atomically per ADR-0050 without altering raw
`Transform` property semantics (ADR-0102 D4). Since
[Spec 0207](../specs/0207-m2a-batched-capi-input-actions-and-replay.md) and
[ADR 0248](../adr/0248-batched-capi-replay-contract-and-dotnet11-mobile-amendment.md),
`atlantis_runtime_capi` is additive v1.1 (`1.1.0`) adding atomic batched
`atlantis_rt_get_entity_transforms()` and `atlantis_rt_set_entity_transforms()`
(submitting one `7 * count` transaction) with zero changes to
`Atlantis::RuntimeHost` or `atlantis_runtime.exe`. Since
[Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md) and
[ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md),
`Atlantis::RuntimeHost` adds `AnimationHost` (`animation_host.h/.cpp`) loading
sibling `.askin`/`.aanim` files and updating lazy per-entity host-coherent
60-byte `renderer::Mesh` vertex buffers plus rigid scene-node transforms (zero
static-mesh overhead, zero shader changes), and `atlantis_runtime_capi` bumps
additively to v1.2 (`1.2.0`) with clip query, play/stop/cross-fade, step, and
state exports. Since
[Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md) and
[ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md),
`Atlantis::RuntimeHost` adds `HudHost` (`hud_host.h/.cpp` — embedded 96-glyph
8×8 ASCII bitmap atlas, flat-command tessellation, lazy per-format pipelines
reusing `editor_ui.slang`, zero cost when empty) and `AudioHost`
(`audio_host.h/.cpp` — pure C++20 little-endian `.wav` PCM loader + dynamically
loaded `XAudio2_9.dll` 16-voice SFX / looping BGM / 3-bus volumes with silent
fallback), and `atlantis_runtime_capi` bumps additively to v1.3 (`1.3.0`) with
viewport extent, HUD batch, and audio exports. Since
[Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md) and
[ADR 0256](../adr/0256-runtime-scene-switching-and-versioned-save-store.md),
`Atlantis::RuntimeHost` factors `performPendingSceneReload()` into a shared
transactional `performSceneSwap()` core adding `hasCatalogScene()` and
`switchToCatalogScene()` (reusing unchanged GPU assets, updating `sceneGuid_`,
incrementing `sceneGeneration_`, clearing `HudHost`, reloading `AnimationHost`,
and leaving `AudioHost` intact), and `atlantis_runtime_capi` bumps additively
to v1.4 (`1.4.0`) with `atlantis_rt_get_scene_state`, `atlantis_rt_has_scene`,
and `atlantis_rt_load_scene`. Since
[Spec 0219](../specs/0219-m4-entity-lifecycle-and-deferred-commands.md) and
[ADR 0260](../adr/0260-runtime-entity-lifecycle-active-state-and-deferred-commands.md),
`Atlantis::RuntimeHost` tracks runtime-owned inactive entities (excluded from
renderable, light, and picking extraction without altering `worldSchema()`) and
monotonic per-entity `uint64_t` incarnation generations with validated
`spawnEntity` (reusing loaded meshes or lazily loading catalog `Mesh`/`Material`),
`destroyEntity` (refusing active-camera destruction and clearing `AnimationHost`
per-entity state), and `setEntityActive`, while `atlantis_runtime_capi` bumps
additively to v1.5 (`1.5.0`) with `AtlantisSpawnEntityDesc` and five lifecycle
exports (`get_entity_generation`, `get_entity_active`, `set_entity_active`,
`spawn_entity`, `destroy_entity`). Since
[Spec 0227](../specs/0227-m5-batched-native-boundary-and-streaming-sidecar.md) and
[ADR 0268](../adr/0268-owner-bulk-world-fast-path-and-streaming-sidecar-decoding.md),
`Atlantis::RuntimeHost` adds O(N) `getEntityTransformsBatch`,
`setEntityTransformsBatch`, `getEntityStatesBatch`, and FIFO
`executeLifecycleBatch` (coalescing `Spawn` via `ecs::createEntities` +
`registerOwnerEntities` and `Destroy` via `unregisterOwnerEntities`), while
`atlantis_runtime_capi` bumps additively to v1.6 (`1.6.0`), routing transform
reads/writes through the direct owner fast path and exporting
`atlantis_rt_get_entity_states` and `atlantis_rt_execute_lifecycle_batch`.
Since [Spec 0232](../specs/0232-m5-animation-state-machine-and-async-assets.md) and
[ADR 0273](../adr/0273-animation-state-machine-and-two-stage-async-asset-loading.md),
`Atlantis::RuntimeHost` adds lazy two-stage `AsyncAssetLoader` (off-thread read-only
`AssetSystem` CPU decode for `Mesh` + `.askin`/`.aanim`/pick geometry, `Material` +
`.atex` textures, and `Scene` preload; budgeted frame-thread GPU commit, dynamic pin
ref-counting, scene-switch auto-cancel, preloaded-scene reuse, safe unreferenced
eviction, and pre-`waitIdle` worker join; dynamic-entity lookup in `AnimationHost`),
and `atlantis_runtime_capi` bumps additively to v1.7 (`1.7.0`) exporting the six
`atlantis_rt_asset_*` functions.
Since [Spec 0235](../specs/0235-m5-android-csharp-host-and-apk.md) and
[ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md),
`AudioHost` adds `setPaused(bool)` (wired to `ApplicationPause`/`ApplicationResume`) and
a built-in NDK AAudio stereo software-mixed PCM backend (`#ifdef __ANDROID__`, zero
third-party dependencies, graceful silent fallback), while `atlantis_runtime_capi` builds
on both Windows (`atlantis_runtime_capi.dll`) and Android `arm64-v8a`
(`libatlantis_runtime_capi.so`, alongside unchanged `atlantis_runtime_android`) and bumps
additively to v1.8 (`1.8.0`) with touch, lifecycle, and Android `ANativeWindow` surface
attach/resize/detach exports.
Since [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md) and
[ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md),
`Renderer` adds `drawUiBatches` (`AttachmentLoad::Load`, `AlphaBlend` + `PremultipliedAlpha`,
8-slot `ui_batch.slang`), `Atlantis::RuntimeHost` adds generational `UiRenderHost` (`ui_render_host.h/.cpp`,
zero-cost empty skip, wired in `runFrame()` and `frame_capture.cpp` alongside untouched `HudHost`),
and `atlantis_runtime_capi` bumps additively to v1.9 (`1.9.0`) with `atlantis_rt_get_safe_area_insets`,
`atlantis_rt_set_safe_area_insets_override`, `atlantis_rt_ui_upload_texture_rgba8`,
`atlantis_rt_ui_release_texture`, and `atlantis_rt_ui_submit_batches`.

---

## Atlantis Tools

**Responsibilities:** offline/developer tooling — the
`atlantis_asset_cooker` CLI entry point (Spec 0012, `Approved`,
implemented; the real cooking logic lives in Atlantis Asset System, not
here), the schema-to-C++ binding generator `atlantis_sdk_codegen` (Spec
0057, ADR-0111: host-only, reads the hand-authored descriptor tables, its
output committed to Atlantis Gameplay SDK; since Spec 0058, ADR-0112 D3,
`--lang csharp` writes the C# bindings committed to Atlantis C# SDK), shader
precompilation CLI, debug-capture glue (e.g. RenderDoc workflow per
[testing-strategy.md](../process/testing-strategy.md)). This narrows an
earlier, more generic "asset processing" phrase now that Spec 0012 has
fixed the actual boundary — Tools hosts the CLI entry point only.

**Depends on:** Core, Shader System, Atlantis Asset System, and other
modules as needed for what a given tool processes.

**Depended on by:** nothing — no runtime module ever depends on Tools.

**Ownership:** each tool owns its own process lifetime; no shared state
with Runtime.

**Public/private boundary:** each tool is its own executable/CLI surface;
no shared "Tools library" API is assumed here.

**Extension points:** left to individual tool specs as they're proposed.
Whether Tools runs on the same target platforms as the engine (Windows/
Android) or is desktop-only (Windows) tooling is not decided here.

Spec 0165 adds one optional planar Blend PBR receiver per scene. Runtime
validates its cooked mesh and material, resolves the marked occurrence in the
current scene generation, and prepares a clipped aperture camera. Renderer
records its HDR/depth producer and the receiving draw in the normal RenderGraph.
Viewport and independent captures own distinct reflection resources. See
[ADR-0208](../adr/0208-single-pane-planar-reflection.md).

Since [Spec 0203](../specs/0203-standalone-project-and-binary-distribution.md)
and [ADR 0244](../adr/0244-standalone-project-manifest-and-sdk-distribution-contract.md),
Tools also owns `atlantis_project_model` (`Atlantis::ProjectModel`, static
library under `src/tools/project_model/`, linking Core, AssetSystem, and
ShaderSystem only — verified by include scan) for parsing and validating
`atlantis.project.json` v1, `sdk_manifest.json` v1, and strict SemVer
compatibility, plus the Windows-only `atlantis_doctor` prerequisite checker
(dynamically probing `vulkan-1.dll`, `.NET 10`, SDK integrity, and project
compatibility). Since
[Spec 0209](../specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md)
and [ADR 0250](../adr/0250-project-gltf-reimport-reference-diagnostics-and-pe-schema.md),
`Atlantis::ProjectModel` also owns `project_diagnostics.h/.cpp` (offline asset
reference graph, deleted-source & broken-reference detection, glTF transitive
deletion-impact analysis, and `atlantis.project_diagnostics/1` JSON over
`Atlantis::AssetSystem`). No runtime or rendering module depends on it.

Since [Spec 0206](../specs/0206-project-build-test-publish-cli.md) and
[ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md),
Tools also owns `atlantis_project_cli_lib` (`Atlantis::ProjectCli`) and the
Windows executable `atlantis_project` (`src/tools/project_cli/`, linking
`Atlantis::ProjectModel` only — verified by include scan) providing `create`,
`build`, `run`, `test`, and `publish` (portable zero-SDK Windows player
packages with `package_manifest.json` v1). Since
[Spec 0207](../specs/0207-m2a-batched-capi-input-actions-and-replay.md),
`atlantis_project run|test` also forwards `--replay`, `--record-replay`, and
`--timing-json` to the built game launcher (`--replay` replaces default
`--frames` in `test`). Since
[Spec 0209](../specs/0209-m2b-gltf-reimport-diagnostics-and-static-schema.md),
`atlantis_project` also cooks `content/` `gltf_import` entries directly via
staged `atlantis_gltf_importer` + `atlantis_asset_cooker --kind=cook-manifest`
with zero CMake, adds `import-gltf [--name <slug>] [--reimport] [--json]`
preserving stable root and derived child GUIDs across reimports, and adds
offline `check [--impact <guid|path>] [--json]` backed by
`Atlantis::ProjectModel`. Since
[Spec 0211](../specs/0211-m3-gltf-skeletal-skinning-and-animation.md) and
[ADR 0252](../adr/0252-companion-skin-animation-artifacts-and-host-skinning-path.md),
`atlantis_gltf_importer` exports optional companion `.amesh.askin`,
`.amesh.aanim`, and `<name>.aanim` files from glTF 2.0 `JOINTS_0`/`WEIGHTS_0`,
`skins`, and `animations` (preserving weights through handedness splits and
leaving non-animated imports byte-identical). Since
[Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md),
`atlantis_project publish` also copies optional `<project>/assets/audio/` into
published standalone packages. Since
[Spec 0215](../specs/0215-m3-runtime-save-load-and-scene-switching.md),
`atlantis_project run|test` and the `blank_csharp` launcher also accept
optional `--save-dir <dir>`. Since
[Spec 0218](../specs/0218-m4-gameplay-component-scene-serialization.md) and
[ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md),
`atlantis_project check|build|run|test|publish` exports per-scene entity GUID
and initial transform indices via `Atlantis::ProjectModel` and delegates
`gameplay/scenes/<scene-guid>.components.json` validation and canonical manifest
staging to SDK-staged `Atlantis.ComponentsCli` (`sdk_manifest.json` optional
`tools.componentsTool`), skipping redundant `dotnet build` when only component
JSON changes and staging `publish` outputs atomically. Since
[Spec 0223](../specs/0223-m4-fast-iteration-and-script-diagnostics.md) and
[ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md),
`atlantis_project build|run|test` also uses deterministic dev input stamps
(`.atlantis_cook_stamp`, `.atlantis_build_stamp_<config>`,
`.atlantis_components_stamp`, bypassed by `--force-cook`, while `publish` and
`import-gltf` always cook fresh), runs `dotnet build --no-restore` when
`project.assets.json` is fresh (auto-falling back on `NETSDK1004`), and emits
structured `atlantis.iteration_report/1` timing and compiler/runtime `file:line`
diagnostics (`build --json`, `--iteration-timing-json <path>`, and additive
`timing`/`diagnostics` in `test --json`). Since
[Spec 0233](../specs/0233-m5-sdk-polish-and-phase02-readiness.md) and
[ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md),
`atlantis_project run|test` also forwards `--profile-json <path>`, `--trace-json <path>`,
and `--fail-on-assertion` (reporting `profileJson`/`traceJson` in `test --json`),
`atlantis_doctor` adds a dynamic `runtime_capi` check probing
`bin/atlantis_runtime_capi.dll` via `atlantis_rt_abi_version` (`>= 1.8.0` since Spec 0235)
plus optional `--android` checks (`android_sdk`, `android_ndk`, `dotnet_android`,
`android_runtime_capi`), `atlantis_project publish` adds `--target windows|android`
(default `windows`) producing atomic `arm64-v8a` APKs over unmodified `GameLogic.csproj`
and optional `sdk_manifest.json` `"android"` staging (`ATLANTIS_ANDROID_CAPI_SO`), and
`templates/blank_csharp/` upgrades `GameModule` onto `SystemGameModule` with Phase 02
trace markers, additive default virtual touch bindings, and launcher flags. `atlantis.exe`
(`src/cli/`) stays strictly unchanged as the `atlantis.remote/1` machine client.
Since [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md) and
[ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md),
Tools also owns offline `atlantis_font_baker` (`src/tools/font_baker/`, linking existing `Stb::Stb`
only) baking deterministic `.afont` JSON metrics + RGBA8 PNG atlases (`--charset-file`, `--size`,
`--padding`, `--atlas-size`).
Since [Spec 0245](../specs/0245-ui-animations-scroll-lists-incremental-build-and-publish.md) and
[ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md),
Windows SDK staging isolates `Atlantis.Ui.Cli` and its authoring dependencies under `sdk/dotnet/ui_tool/`
(exposing optional `sdk_manifest.json` `tools.uiTool`, separated from runtime `sdk/dotnet/Atlantis.Ui.Core.dll`),
and `atlantis_project check|build|run|test|publish` delegates optional `<project>/assets/ui/` validation
and atomic `atlantis.ui_package/1` packaging with `.atlantis_ui_stamp` UI-only caching (skipping `GameLogic`
rebuilds on UI-only edits, skipping non-UI projects, and verifying zero `Atlantis.Ui.Authoring`/`Cli`
binaries in standalone published packages).
Since [Spec 0350](../specs/0350-physics3d-p2-scene-assets-and-editor.md) and
[ADR 0384](../adr/0384-physics3d-p2-scene-binding-cooked-shapes-and-editor-wireframe.md) (D1–D2),
`atlantis_asset_cooker_lib` privately links CPU-only `Atlantis::Physics` (when `ATLANTIS_ENABLE_PHYSICS3D=ON`,
preserving Core-only isolation on both `Atlantis::AssetSystem` and `Atlantis::Physics`) to provide
`--kind=cook-physics`, baking derived `cooked/physics_shapes/*.aphysshape` + `cooked/physics_shapes_manifest.json`
with automatic fingerprint/content/config invalidation and orphan pruning; `Atlantis::ProjectModel` adds optional
`parentGuid` to `SceneNodeIndexEntry` and validates `MeshCollider3D`/`HeightFieldCollider3D` asset references and
deletion impact; and `atlantis_project build|run|test|publish` invokes `cook-physics` automatically.
