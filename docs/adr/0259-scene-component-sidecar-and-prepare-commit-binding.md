# ADR 0259: Per-Scene Component Sidecar Format, Shared Managed Validator, and Prepare-Then-Commit Runtime Binding

- **Status:** Proposed
- **Date:** 2026-12-19
- **Deciders:** slmao
- **Acceptance:** pending
- **Related Spec:** [Spec 0218](../specs/0218-m4-gameplay-component-scene-serialization.md)

Follow the [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

After M3 (`Ruins Adventure`, Spec 0216), `[AtlantisComponent]` initial values remain hardcoded in C# `GameLogic` modules. M4 requires data-driven component initialization that survives scene switches and restarts atomically, validates offline without executing user assemblies, distributes inside zero-SDK published packages, and provides one canonical format for CLI tools, runtime hosts, and the upcoming Editor Inspector — without complicating native `.scene.txt` codecs or bumping `atlantis_runtime_capi` v1.4.

## Decision

1. **Per-Scene Sidecar JSON (`atlantis.scene_components/1`):** Store authored gameplay component initial values in `<project>/gameplay/scenes/<scene-guid>.components.json` (keyed by canonical scene GUID, strict UTF-8 JSON, deterministic canonical serialization, explicit v1 fields, no silent fallback when a declared file is invalid). Native `.scene.txt` remains the sole owner of entity identity, hierarchy, and Transform; sidecars own initial gameplay parameters; `ISaveStore` (`atlantis.save/1`) owns explicit player progress.
2. **Single Pure-Managed Parser/Validator Shared Across CLI, Runtime & Future Editor:** Implement `atlantis.scene_components/1` parsing, canonicalization, and `GSC001`–`GSC007` validation once in `Atlantis.Engine` (reading `Atlantis.GameplaySchema` from PE metadata via `GameplaySchemaReader` with zero `Assembly.Load`). Stage a thin zero-NuGet managed tool (`Atlantis.ComponentsCli`) in the Windows SDK (`sdk_manifest.json` additive optional `tools.componentsTool`) invoked by C++ `atlantis_project check/build/run/test/publish`, rather than duplicating JSON/type validation in C++.
3. **AOT-Safe Source-Generated Binders & Prepare-Then-Commit Scene Switching Without C ABI Expansion:** Extend `Atlantis.Engine.Generators` to emit a static, reflection-free `SceneComponentBinderRegistry` and canonical schema signature digest. Bake authoritative per-scene entity GUID (and initial transform) indices into `cooked/scene_components_manifest.json` (`atlantis.scene_components_manifest/1`) at build/publish time. Both `GameHost` and `ReplayRunner` prepare a temporary `ComponentStore` *before* calling native `RuntimeHost::performSceneSwap` (keeping `atlantis_runtime_capi` at v1.4) and commit via an `O(1)` zero-allocation pool swap only after native swap succeeds, preserving prior scene, components, and generation on any failure.

## Consequences

- **Positive:** Zero changes to native engine libraries or `atlantis_runtime_capi` v1.4; level authors modify component parameters without recompiling `GameLogic.dll`; one validator eliminates format/diagnostic drift across CLI, Headless, Live, published packages, and future Inspector; strict AOT/trim safety and zero steady-state loop allocations are preserved.
- **Trade-offs:** Copying/duplicating a scene to a new GUID requires explicitly copying/remapping its companion sidecar; v1 requires explicit migration on type/field renames and defers nested structs, Prefab overrides, and binary component cooking until measured need arises; `atlantis_project` spawns one fast local `.NET` child process during `check`/`build`/`publish` when sidecars or component validation apply.

## Alternatives Considered

- **Embed gameplay components directly in `.scene.txt`:** Rejected — couples native C++ scene grammar, cooker, and authoring serializers to managed C# component schemas.
- **Add native C ABI v1.5 prepare/commit scene endpoints:** Rejected — cook-time scene entity indices plus existing transactional `RuntimeHost::performSceneSwap` already guarantee pre-swap validation and failure rollback with zero native surface growth.
- **Implement a parallel C++ validator in `project_cli`:** Rejected — splits field-coercion and diagnostic logic across C++ and C#.
- **Dynamic reflection / `Assembly.Load` binding:** Rejected — breaks NativeAOT/trim safety and allows untrusted user code execution during offline `check`.
