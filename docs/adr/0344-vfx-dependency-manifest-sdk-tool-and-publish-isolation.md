# ADR 0344: VFX Dependency Manifest, Isolated `sdk.tools.vfxTool` Staging & `atlantis_project` Publish Isolation

- **Status:** Accepted
- **Date:** 2026-12-25
- **Deciders:** slmao
- **Acceptance:** 2026-12-25 (joint Human Review sign-off by slmao)
- **Related Spec:** [Spec 0310](../specs/0310-vfx-project-packaging-release-check-and-publish-integration.md)
- **Related Plan:** [Plan 0310](../plans/0310-vfx-project-packaging-release-check-and-publish-integration.md)
- **Extends:** [ADR 0286](0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md), [ADR 0327](0327-vfx-asset-program-cpu-evaluator-instanced-rendering-and-coauthoring.md), [ADR 0331](0331-vfx-custom-mesh-local-lights-gpu-compute-and-depth-collision.md), [ADR 0332](0332-vfx-indirect-compaction-hot-reload-and-v1-release-acceptance.md), [ADR 0337](0337-vfx-gpu-pool-freelist-migration-early-fallback-and-60hz-contract.md), [ADR 0339](0339-four-tier-animation-verification-and-project-publish-integration.md)

Record one decision and its rationale. Follow the [ADR lifecycle](README.md); keep approval discussion and execution evidence in PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

After Specs 0291–0296, 0298, 0302, 0304, and 0307, Atlantis's VFX system compiles `.vfx.json` authoring files into deterministic `.avfx` v5 binaries, audits desktop/mobile budgets, and runs inside a redesigned VFX Studio. However, unlike UI (`uiTool`, ADR 0286) and Animation (`animTool`, ADR 0339), VFX had no SDK tool staging entry, no deterministic package/dependency manifest isolating StaticMesh GUIDs and texture-slot requirements, no standalone isolated-package release-check gate, and no integration into `atlantis_project check/build/run/test/publish` or published-bundle leak prevention. Meanwhile, `Atlantis.Engine` must remain strictly decoupled from `Atlantis.Vfx.Authoring` and `Atlantis.Vfx.Cli`, and `.avfx` v5 binary layout and C ABI `v1.21` must stay unchanged.

## Decision

### D1 — Tool-Layer `atlantis.vfx_package/1`, `atlantis.vfx_dependencies/1` & `atlantis.vfx_release_check/1`
- Keep all VFX project validation, deterministic packaging, dependency manifests, and isolated release checks in `Atlantis.Vfx.Authoring` (`VfxPackageBuilder`) and `Atlantis.Vfx.Cli` (`validate --dir`, `package`, `release-check`).
- `BuildPackage` compiles project `*.vfx.json` files into `<safeId>.avfx` (`v5`) under `cooked/vfx_package/`, emits `vfx_package.manifest.json` (`atlantis.vfx_package/1`) and `vfx_dependencies.json` (`atlantis.vfx_dependencies/1`) with a canonical SHA-256 `dependencyDigest` covering per-effect `.avfx` hashes, semantic hashes, resolved StaticMesh GUIDs, and texture-slot references, and never copies `.vfx.json` sources or authoring binaries into the package directory.
- `VerifyIsolatedPackage` (`atlantis.vfx_release_check/1`) verifies manifest/digest integrity, `.avfx` v5 binary header/SHA-256 parity, cooked StaticMesh artifact presence (when `--cooked-catalog` or adjacent `../asset_catalog.txt` is present), tier budget compliance (`desktop` vs `mobile`), and zero leaked `.vfx.json` / `Atlantis.Vfx.Authoring*` / `Atlantis.Vfx.Cli*` files — with zero dependence on the original source project directory.

### D2 — Isolated `sdk.tools.vfxTool` Staging & `atlantis_project` Lifecycle Integration
- Mirror `uiTool` (ADR 0286) and `animTool` (ADR 0339): stage `Atlantis.Vfx.Cli.dll` + `Atlantis.Vfx.Authoring.dll` into isolated `sdk/dotnet/vfx_tool/` and declare optional `tools.vfxTool` in `sdk_manifest.json` (`SdkToolsPaths::vfxTool`).
- Wire `atlantis_project` across all project commands whenever `assets/**/*.vfx.json` exist:
  - `check`: runs `vfxTool validate --dir <projectRoot>`, reports `vfxHealthy` & `vfxDiagnostics` in `--json`, and folds into `overallHealthy`.
  - `build` / `run` / `test`: incrementally builds `cooked/vfx_package/` with `.atlantis_vfx_stamp` caching (recording `vfxMs` & `vfxCached` in `atlantis.iteration_report/1`).
  - `publish`: fresh-builds `cooked/vfx_package/` (`--tier desktop` on Windows, `--tier mobile` on Android) with `--cooked-catalog`, executes `vfxTool release-check --isolated-package` against the staged bundle, emits `"vfxPackage": "cooked/vfx_package/vfx_package.manifest.json"` in `package_manifest.json`, and enforces `findForbiddenPublishedAuthoringBinary` (extended to reject `Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, and `*.vfx.json`).

### D3 — Non-Mutating Directory Release Audit in `Atlantis.Editor.Model`
- `VfxEditorWorkspaceModel.RunDirectoryReleaseCheck` delegates directly to `VfxReleaseAuditor.RunReleaseAudit` for on-disk project directories while keeping `Atlantis.Editor.Model` Avalonia-free and leaving open in-memory drafts and undo history untouched.

## Consequences

### Positive
- Published Windows and Android bundles are guaranteed self-contained for VFX (verified `.avfx` v5 binaries, verified cooked StaticMesh dependencies, verified desktop/mobile budgets) and guaranteed free of `Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, and raw `*.vfx.json` authoring leaks.
- Incremental local iteration stays fast via `.atlantis_vfx_stamp` caching and explicit `vfxMs`/`vfxCached` telemetry.
- Zero coupling added to `Atlantis.Engine`, C++ Vulkan renderer/shaders, C ABI, or NuGet dependencies.

### Negative / Trade-offs
- Adds an optional `tools.vfxTool` field to `sdk_manifest.json`, additive `vfxMs`/`vfxCached` fields to `atlantis.iteration_report/1`, and an additive `"vfxPackage"` field to `package_manifest.json` (all backward-compatible).
- Android `publish` will fail fast if a project ships `GpuCompute` or over-budget mobile VFX assets without mobile-tier tuning; this is intentional to prevent shipping broken mobile VFX.

## Alternatives Considered

- **Validating VFX inside C++ `atlantis_asset_cooker`:** Rejected because the C++ cooker operates single-file without 60 Hz deterministic simulation, overdraw budget evaluation, or isolated multi-asset dependency digests; keeping project-level VFX packaging in `vfxTool` aligns cleanly with `uiTool` and `animTool`.
- **Placing `Atlantis.Vfx.Authoring.dll` in shared `sdk/dotnet/`:** Rejected to prevent accidental gameplay-assembly linkage or unintended copying during `dotnet publish`.
