# ADR 0346: Zero-Authoring Runtime `VfxPackageLoader` in `Atlantis.Engine` & Official Sample Integration

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** slmao
- **Acceptance:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related Spec:** [Spec 0312](../specs/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md)
- **Related Plan:** [Plan 0312](../plans/0312-vfx-runtime-package-loader-and-ruins-adventure-integration.md)
- **Extends:** [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0331](0331-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md), [ADR 0344](0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

[ADR 0344](0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md) established the tool-side `atlantis.vfx_package/1` package format (`cooked/vfx_package/vfx_package.manifest.json`, `vfx_dependencies.json`, `<safeId>.avfx`) and guaranteed that `Atlantis.Vfx.Authoring.dll`, `Atlantis.Vfx.Cli.dll`, and raw `*.vfx.json` sources never ship in published games. However, gameplay projects built strictly against the public SDK (`Atlantis.Engine` + `Atlantis.Gameplay`) lacked a runtime loader to consume `atlantis.vfx_package/1` cleanly, `ReplayRunner.RunHeadless` could not inject a `HeadlessVfxView` for deterministic replay assertions, and no official sample exercised the full authoring → `atlantis_project` → standalone runtime Vulkan VFX pipeline.

## Decision

### D1 — Pure-Runtime `VfxPackageLoader` / `LoadedVfxPackage` in `Atlantis.Engine`
- Add `VfxPackageLoader`, `VfxPackageCatalog`, `VfxPackageEffectMetadata`, and `LoadedVfxPackage` directly in `Atlantis.Engine` (`src/csharp/Atlantis.Engine/VfxPackageLoader.cs`), mirroring `AnimationGraphLoader` ([ADR 0314](0314-compiled-animation-controller-package-and-shared-coauthoring-session.md)) with **zero** project reference to `Atlantis.Vfx.Authoring`, zero NuGet dependencies, and zero `unsafe` / P/Invoke code.
- Enforce strict runtime safety on load: schema check (`atlantis.vfx_package/1`, `avfxVersion == 5`), safe relative artifact path containment inside `packageDirectory`, `.avfx` v5 + 60 Hz header verification, optional SHA-256 bit-match (`verifySha256 = true` by default), transactional rollback of registered `VfxProgramHandle`s on partial failure, and idempotent `Dispose()` cleanup.
- Provide `TryLoadAndRegister` so modules gracefully skip registration when running on `EmptyVfxView` or when no package directory exists, while still failing loudly if an existing package manifest or `.avfx` artifact is tampered or corrupt.

### D2 — Additive `IVfxView` Injection on `ReplayRunner.RunHeadless`
- Extend both `ReplayRunner.RunHeadless` overloads with an optional trailing `IVfxView? vfx = null` parameter wired into `HeadlessContext.Vfx` (`vfx ?? EmptyVfxView.Instance`), keeping zero allocations for existing callers while enabling deterministic VFX assertions in headless replay tests.

### D3 — Official `RuinsAdventure` Cross-Subsystem VFX Integration
- Author 5 desktop- and mobile-budget-compliant `.vfx.json` assets under `examples/csharp/RuinsAdventure/assets/vfx/` (including custom StaticMesh shards referencing `RuinsAdventure`'s catalog mesh `21600000-0000-4000-8000-000000000003`, entity-attached Ribbon trail, swirling vortex checkpoint, respawn puff, and sub-emitter victory fireworks).
- Drive VFX strictly as a decoupled presentation layer inside `RuinsAdventureModule` via `VfxPackageLoader`, preserving bit-identical physics/replay determinism, `GameLogic`'s zero-P/Invoke boundary, and dual Windows (`desktop`) + Android (`mobile`) publish compliance.

## Consequences

### Positive
- Completes the end-to-end VFX loop from Studio/JSON authoring through `atlantis_project check/build/publish` into zero-authoring standalone Vulkan games without adding a single assembly reference or C ABI symbol.
- `RuinsAdventure` now exercises Scenes + Components + UI + Animation + Audio + **VFX** together in one published sample, continuously guarding cross-subsystem coexistence.

### Negative / Trade-offs
- Adds a small JSON manifest parser (`System.Text.Json`) inside `Atlantis.Engine/VfxPackageLoader.cs` duplicating only the read-only `atlantis.vfx_package/1` schema contract (deliberately decoupled from `Atlantis.Vfx.Authoring`, identical to `AnimationGraphLoader`).

## Alternatives Considered

- **Sharing a new `Atlantis.Vfx.Core` assembly between `Atlantis.Engine` and `Atlantis.Vfx.Authoring`:** Rejected because `VfxPackageLoader` only needs ~250 lines of read-only manifest JSON + `.avfx` header/SHA validation; adding a new managed assembly to SDK props, CMake staging, and project templates is unnecessary overhead when `AnimationGraphLoader` already proves the in-`Atlantis.Engine` pattern cleanly.
- **Loading raw `.vfx.json` at runtime in `RuinsAdventure`:** Rejected because it would violate ADR 0344 publish isolation (raw `.vfx.json` and `Atlantis.Vfx.Authoring.dll` are forbidden in published bundles).
