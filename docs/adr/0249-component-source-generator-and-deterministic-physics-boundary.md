# ADR 0249: Zero-NuGet `[AtlantisComponent]` Source Generator and Pure-Managed Deterministic Physics/Character Boundary

- **Status:** Proposed
- **Date:** 2026-12-18
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0208](../specs/0208-m2a-component-generator-physics-character-triggers.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

Milestone M2A ([docs/project-blueprint.md](../project-blueprint.md) §3) requires:
1. A pure-value `[AtlantisComponent]` contract for `GameLogic` with compile-time safety, C11/C++ ABI layout parity, dense storage, and a static `atlantis.gameplay_schema/1` JSON artifact for M2B's out-of-process Editor Inspector (which must never load user DLLs into the Editor process per [ADR 0243](0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md)).
2. Deterministic collision, capsule character locomotion, and `Enter`/`Stay`/`Exit` trigger volumes sufficient to complete M2A's broken-bridge exit gate (*"jump across a broken bridge, collect a crystal once, retry after falling, and reproduce from a recorded input file"*).

Two hard architectural constraints govern this decision:
- **Zero NuGet ([ADR-0113](0113-dotnet-toolchain-and-build-integration.md) D3):** `NuGet.config` clears all package sources and forbids `PackageReference` everywhere, including Roslyn analyzer projects.
- **Deferred Third-Party Physics ([docs/project-blueprint.md](../project-blueprint.md) §7):** Selecting and vendoring a third-party native physics SDK (such as Jolt Physics) is explicitly deferred until rigid-body dynamics genuinely require it, and M2A requires exact bit-identical replay parity between zero-GPU headless `ReplayRunner` tests and live Vulkan `GameHost.Run` runs.

## Decision

1. **Zero-NuGet Roslyn Incremental Generator (`Atlantis.Engine.Generators`) & Blittable Layout Contract:**
   - Implement `Atlantis.Engine.Generators` (`src/csharp/Atlantis.Engine.Generators/`, `net10.0`) as a pure-managed Roslyn `IIncrementalGenerator` referencing only the pinned `.NET 10` SDK's bundled Roslyn assemblies (`$(MSBuildToolsPath)\Roslyn\bincore\Microsoft.CodeAnalysis*.dll`, `Private="false"`), staged into `<sdk>/sdk/dotnet/Atlantis.Engine.Generators.dll` and attached automatically via `<Analyzer Include="..." />` in `Atlantis.Sdk.props`.
   - Restrict `[AtlantisComponent]` strictly to non-generic, non-empty `partial struct`s whose fields are C11-blittable scalar/engine value types (`ATL001`–`ATL004` compile-time errors; managed references and ambiguous-width `bool` are rejected in favor of `byte`).
   - Emit `[StructLayout(LayoutKind.Sequential)]`, precomputed C11 natural-alignment `ComponentLayoutDescriptor`, runtime `ComponentLayout.VerifyLayout<T>` (verified via pure-managed `Unsafe.SizeOf<T>()` + `Marshal.OffsetOf<T>`), and assembly-level static `atlantis.gameplay_schema/1` JSON export (`ExportSchemaJson()`), paired with dense unmanaged `ComponentStore` on `IGameContext.Components`.

2. **Pure-Managed Deterministic Collision, Capsule Character Controller, and Trigger Layer in `Atlantis.Engine`:**
   - Implement static AABB collision (`PhysicsWorld`), `Raycast`, `OverlapBox`, deterministic `TriggerVolume` (`Enter`/`Stay`/`Exit`), and kinematic capsule `CharacterController` (gravity, coyote time, jump buffer, step-up, wall slide, checkpoint `Teleport`) purely in BCL-only managed `Atlantis.Engine` with zero `unsafe` code, zero native C++ changes, and zero third-party physics dependencies.
   - Defer third-party native rigid-body physics integration (e.g., Jolt behind `atlantis_runtime_capi`) to a dedicated future spec/ADR only when dynamic rigid bodies, joints, or complex convex/mesh collisions are required.

3. **Canonical M2A Exit-Gate Prototype Project (`examples/csharp/RuinsPrototype/`):**
   - Deliver the M2A broken-bridge prototype as a standalone Atlantis project (`atlantis.project.json`, zero engine C++ coupling) with a committed `atlantis.input_replay/1` file verified identically across zero-GPU headless `ReplayRunner`, live Vulkan `GameHost.Run`, and relocated `atlantis_project test --replay`.

## Consequences

### Positive

- Preserves 100% offline, zero-NuGet builds and strict `Native/` interop quarantine (`csharp: rules` unchanged).
- Catches managed references and non-blittable `bool` fields in `[AtlantisComponent]` at compile time while guaranteeing exact C11/C++ ABI struct layout parity for future native ECS interoperability (P1 if ever needed) and reflection-free Native AOT / IL trimming.
- Produces `atlantis.gameplay_schema/1` statically at build/startup time without loading user assemblies into the Editor, directly unblocking M2B Inspector integration.
- Guarantees bit-identical physics, character movement, and trigger event sequences between headless unit tests (`ReplayRunner`) and live Vulkan sessions (`GameHost.Run`), with zero C++ runtime/renderer churn.

### Negative / Trade-offs

- `Atlantis.Engine.Generators.csproj` relies on the `.NET 10` SDK's standard `$(MSBuildToolsPath)\Roslyn\bincore\` layout; major `.NET` SDK upgrades must re-verify that path (already guarded by `global.json` and CTest compile probes).
- M2A's pure-managed `PhysicsWorld` covers static AABBs, capsule character locomotion, raycasts, and trigger volumes only; dynamic rigid-body physics, angled ramp mesh collisions, and joints require a future dedicated physics spec/ADR.

## Alternatives Considered

- **Bundle Jolt Physics in C++ for M2A:** Rejected; introduces a large third-party C++ dependency, C ABI surface expansion, and headless/live parity complexity before rigid-body dynamics are needed.
- **Acquire `Microsoft.CodeAnalysis.CSharp` via NuGet:** Rejected; violates ADR-0113 D3 (`NuGet.config` clears all package sources).
- **Runtime Reflection Component Discovery:** Rejected; misses compile-time safety (`ATL001`–`ATL004`), conflicts with Native AOT / IL trimming, and forces runtime metadata overhead.
