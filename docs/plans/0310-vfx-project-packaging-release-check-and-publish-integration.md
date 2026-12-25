# Plan 0310: VFX Project Packaging, Dependency Isolation, `release-check` & `atlantis_project` Publish Integration

- **Spec:** [Spec 0310](../specs/0310-vfx-project-packaging-release-check-and-publish-integration.md)
- **ADR:** [ADR 0344](../adr/0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** 2026-12-25 (joint Human Review sign-off by slmao authorizing implementation through verification and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement deterministic VFX package building (`atlantis.vfx_package/1`, `atlantis.vfx_dependencies/1`), standalone isolated-package `release-check` (`atlantis.vfx_release_check/1`), isolated `sdk.tools.vfxTool` SDK staging, `atlantis_project` `check`/`build`/`run`/`test`/`publish` (Windows & Android) integration with authoring/source-leak guards, and directory release-check support in `VfxEditorWorkspaceModel`.

## Milestones / Task Breakdown

1. **M1 — `VfxPackageBuilder` & `Atlantis.Vfx.Cli` Subcommands (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`):**
   - Create `src/csharp/Atlantis.Vfx.Authoring/VfxPackageBuilder.cs` implementing Spec 0310 R1 & R2 (`ValidateDirectory`, `BuildPackage`, `VerifyIsolatedPackage`, `atlantis.vfx_package/1`, `atlantis.vfx_dependencies/1`, `atlantis.vfx_release_check/1`, deterministic `dependencyDigest`, StaticMesh/texture dependency isolation, duplicate-ID/tamper/leak detection, desktop & mobile tier gates).
   - Update `src/csharp/Atlantis.Vfx.Cli/Program.cs` to add directory `validate --dir`, `package`, and `release-check` (`--isolated-package` / `--dir`, `--cooked-catalog`, `--tier`, `--out`) with compact JSON output (`errors[]` / `warnings[]`) while preserving all existing single-file and `--session` commands.
2. **M2 — SDK Staging, `sdk_manifest` & `atlantis_project` Integration (CMake + C++):**
   - Update `cmake/AtlantisDistribution.cmake` and `cmake/stage_windows_sdk.cmake` to depend on `atlantis_csharp_vfx_cli`, stage `Atlantis.Vfx.Cli` + `Atlantis.Vfx.Authoring` into isolated `sdk/dotnet/vfx_tool/`, and emit optional `"vfxTool"` in `sdk_manifest.json`.
   - Update `src/tools/project_model/include/atlantis/tools/project_model/sdk_manifest.h` and `src/tools/project_model/src/sdk_manifest.cpp` to parse and validate optional `tools.vfxTool`.
   - Update `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` and `src/tools/project_cli/src/project_cli.cpp` with `IterationTimingReport` (`vfxMs`, `vfxCached`), `hasProjectVfxAssets`, `computeVfxCacheStamp`, `isVfxCacheFresh`, `runVfxCliCheck`, `runVfxCliBuildPackage`, `runVfxCliIsolatedVerify`, extended `findForbiddenPublishedAuthoringBinary` (`Atlantis.Vfx.Authoring*`, `Atlantis.Vfx.Cli*`, `*.vfx.json`), and full `check` / `build` / `run` / `test` / Windows `publish` (`--tier desktop`) / Android `publish` (`--tier mobile`) integration + `"vfxPackage"` in `package_manifest.json`.
3. **M3 — Editor Model Directory Release Audit (`Atlantis.Editor.Model` + `Atlantis.Editor`):**
   - Update `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs` with `LastDirectoryAuditReport`, optional `VfxAuditEntry.FilePath`, and `RunDirectoryReleaseCheck(...)` (Avalonia-free, non-mutating on open drafts).
   - Update `src/editor_app/Atlantis.Editor/VfxEditor/VfxAuditPanel.cs` so clicking `Edit` on a directory-audited entry opens its on-disk `FilePath`.
4. **M4 — Tests & Full Verification:**
   - Add C# tests in `tests/csharp/Atlantis.Vfx.Tests/Program.cs` covering R1 & R2 (package build, StaticMesh/texture dependency isolation, duplicate IDs, missing/uncooked mesh GUIDs, mobile tier gate, deleted-source isolated package check, `.avfx` tamper, digest mismatch, leaked `.vfx.json` / authoring DLL).
   - Add Editor model tests in `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs` covering R4 (`RunDirectoryReleaseCheck`).
   - Add C++ tests in `tests/tools/project_model/project_model_tests.cpp` (`tools.vfxTool`) and `tests/tools/project_cli/project_cli_tests.cpp` (`computeVfxCacheStamp`, `isVfxCacheFresh`, `IterationTimingReport` VFX fields, `findForbiddenPublishedAuthoringBinary` VFX guards).
   - Build and run all affected C# and C++ targets, smoke tests, and hygiene checks cleanly.

## Files / Modules Touched (expected)

- `src/csharp/Atlantis.Vfx.Authoring/VfxPackageBuilder.cs` (new)
- `src/csharp/Atlantis.Vfx.Cli/Program.cs`
- `cmake/AtlantisDistribution.cmake`
- `cmake/stage_windows_sdk.cmake`
- `src/tools/project_model/include/atlantis/tools/project_model/sdk_manifest.h`
- `src/tools/project_model/src/sdk_manifest.cpp`
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`
- `src/tools/project_cli/src/project_cli.cpp`
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxAuditPanel.cs`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`
- `tests/tools/project_model/project_model_tests.cpp`
- `tests/tools/project_cli/project_cli_tests.cpp`
- `docs/specs/0310-vfx-project-packaging-release-check-and-publish-integration.md`
- `docs/plans/0310-vfx-project-packaging-release-check-and-publish-integration.md`
- `docs/adr/0344-vfx-dependency-manifest-sdk-tool-and-publish-isolation.md`
- `docs/specs/README.md`

## Sequencing & Dependencies

1. Joint Human Review sign-off on Spec 0310 + Plan 0310 + ADR 0344 precedes all code edits.
2. M1 lands first so `Atlantis.Vfx.Cli` (`validate --dir`, `package`, `release-check`) defines the exact CLI contract consumed by M2.
3. M2 and M3 depend on M1 (and are independent of each other).
4. M4 verifies M1–M3 end-to-end across C# and C++ test suites before opening the PR.

## Verification Checklist

- [x] Unit tests (C#): `Atlantis.Vfx.Tests` all 5 suites (`vfx-codec-sim` 90/90, `vfx-session-guards` 30/30, `vfx-review` 75/75, `vfx-selective-undo` 11/11, `vfx-loopback-cli` 40/40 including `validate --dir`, `package`, `release-check --isolated-package` after deleting source project, `.avfx` tamper, digest mismatch, leaked `.vfx.json` / authoring DLL, and mobile tier enforcement) + official 7-asset repo `assets/vfx/` `package` & isolated `release-check` pass 100%.
- [x] Unit tests (Editor): `Atlantis.Editor.Tests --repo` passes 1932/1932 (including `vfx-0310` non-mutating `RunDirectoryReleaseCheck` desktop/mobile tests); `Atlantis.Editor --vfx-smoke` exits 0.
- [x] Unit tests (C++): `atlantis_project_model_tests` (208/208 assertions in 11 test cases) and `atlantis_project_cli_tests` (320/320 assertions in 13 test cases) build cleanly in Release and pass 100% including `tools.vfxTool`, `computeVfxCacheStamp`, `isVfxCacheFresh`, `IterationTimingReport` VFX fields, and VFX authoring/source-leak guards; live `atlantis_project.exe check --json` verified pass (`vfxHealthy:true`) and fail (`vfxHealthy:false`, `UnresolvedCustomMeshGuid`).
- [x] Build hygiene: C# out-of-tree Release builds (`-warnaserror -nr:false --artifacts-path build/csharp_extra`) succeed with 0 warnings, `STRAY_BIN_OBJ=0`, `git diff --check` clean, and `allowed_packages.txt` untouched.
- [x] Vulkan Validation Layers: N/A — zero changes to Vulkan renderer, shaders, RHI, RenderGraph, or C ABI.

## Rollback Plan

Revert the PR commit(s). Because `.avfx` v5 binary layout, C ABI `v1.21`, Vulkan shaders, `Atlantis.Engine` references, and NuGet packages are untouched, rollback cleanly restores pre-0310 behavior with zero data migration.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas beyond N/A GPU/VVL checks (pure tooling/packaging/editor-model change).
