# Plan 0318: VFX Live Textured Preview (`--vfx-preview` Sidecar & Hot-Reload Sync), Studio Viewport Sprite/Flipbook Sampling & Incremental `project_cli` Cache Stamp

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Date:** 2026-12-26
- **Spec:** [Spec 0318](../specs/0318-vfx-texture-preview-and-incremental-stamp.md)
- **ADR:** [ADR 0352](../adr/0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md) (Accepted)

## Milestones & Ordered Task Breakdown

### M1 — Atomic `.avfx.textures` Sidecar Emitter & Preview Callers (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Editor.Model`, `Atlantis.Editor`)
1. Add `VfxPreviewTextureSidecar` binary writer/validator helper (`ATLVFXT\0`, v1) and update `VfxRuntimePreviewLauncher` (`VfxBatchVerifier.cs`):
   - Extend `WritePreviewAvfx`, `WriteHotReloadAvfx`, and `LaunchPreview` with optional `projectRoot = null`, `catalogPath = null` (backward compatible).
   - Resolve & decode `.png`/`.atex` v3 `Rgba8` textures bound on the document, deduplicate by `(sha256, nearestFilter)`, assign logical slots `1..63` on an in-memory clone before compiling `.avfx` v5, atomically write/delete `<avfxPath>.textures` FIRST, then atomically write `<avfxPath>` SECOND.
2. Update `Atlantis.Vfx.Cli/Program.cs` (`RunPreviewVulkan`) to infer `projectRoot` from `--dir` or `--file` ancestor and forward `(projectRoot, catalogPath)` to `VfxRuntimePreviewLauncher.LaunchPreview`.
3. Update `VfxEditorWorkspaceModel.cs` (`PrepareVulkanPreviewAvfx`, `LaunchLiveVulkanPreview`, `ExportHotReloadAvfx`, `MaybeAutoHotReload`) and `MainWindow.VfxCoediting.cs` (Scene Inspector Vulkan Preview action) to pass project root and catalog path.

### M2 — Executable-Private Sidecar Loader & Atomic Hot-Reload Swap (`src/runtime/`)
1. Add executable-private `src/runtime/vfx_preview_textures.h` and `src/runtime/vfx_preview_textures.cpp`:
   - Strict overflow-safe parser `parseVfxPreviewTextureSidecar` (magic, v1, slot uniqueness `1..63`, dims `1..2048`, reserved flags `== 0`, exact payload length).
   - `uploadAndRebindPreviewTextures(VfxHost&, avfxPath, VfxProgram&, outHandles)` with full rollback on error and clean no-op when `<avfxPath>.textures` is absent.
2. Wire `vfx_preview_textures.cpp` into `atlantis_runtime` (`src/runtime/CMakeLists.txt`) and `atlantis_runtime_tests` (`tests/runtime/CMakeLists.txt`) — NOT `atlantis_runtime_host`.
3. Update `src/runtime/main.cpp` `--vfx-preview` block:
   - Initial textured program registration + `"uploadedTextures"` in `vfx_preview_report.json`.
   - Atomic hot-reload texture swap (upload new -> `reloadProgram` -> release old; rollback new on failure).
   - Clean program-then-texture teardown on exit (`VVL=0`).

### M3 — Studio 3D Viewport Real Texture & Flipbook Frame Rendering (`Atlantis.Vfx.Authoring`, `Atlantis.Editor`)
1. Extend `VfxSimulatedParticle` (`VfxCpuSimulator.cs`) with `NormalizedAge = 0.0f` and `AgeSeconds = 0.0f`, plus `VfxCpuSimulator.EvaluateFlipbookFrame(...)` matching `vfx_evaluator.cpp`.
2. Update `VfxViewportPanel.cs`:
   - Decode & cache `.png`/`.atex` RGBA8 atlases (mtime-keyed, `<= 64×64` per-cell tiles) and bounded LRU `WriteableBitmap` cache (`<= 128` entries, disposed cleanly on eviction and `DetachedFromVisualTree`).
   - Render textured `Billboard`/`StretchedBillboard` sprites with Flipbook frame evaluation + cross-fade, RGB tinting, procedural mask multiplication, rotation, and `NearestNeighbor`/`HighQuality` interpolation; render textured `Ribbon` strips as connected tinted segments; display `[TEX N]` HUD pill.

### M4 — Incremental `project_cli` VFX Texture Cache Stamp & Full Tests
1. Update `computeVfxCacheStamp()` in `src/tools/project_cli/src/project_cli.cpp` (`vfx_stamp_v2`, adding sorted `.png`/`.atex` files under `assets/vfx/`, `assets/textures/`, `content/vfx/`, `content/textures/`).
2. Add tests across all 4 layers:
   - `tests/runtime/vfx_host_tests.cpp` (Catch2: sidecar parse/corrupt/overflow rejection, upload + rebind into `VfxHost`, transactional hot-reload swap & rollback).
   - `tests/tools/project_cli/project_cli_tests.cpp` (Catch2: `.png`/`.atex` cache invalidation, `assets/ui/*.png` non-invalidation, publish leak guard allowing staged `.png`/`.atex`).
   - `tests/csharp/Atlantis.Vfx.Tests/Program.cs` (sidecar emission, atomic write/delete ordering, unresolved/BC7 failure handling, `EvaluateFlipbookFrame` C++ parity, `RuinsAdventure` `crystal_pickup` & `player_trail` preview staging).
   - `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs` (Studio `PrepareVulkanPreviewAvfx` / `ExportHotReloadAvfx` sidecar generation + `EvaluateFlipbookFrame` + `--vfx-smoke`).
3. Live Vulkan end-to-end proof: build `atlantis_runtime` and run `Atlantis.Vfx.Cli preview-vulkan --file examples/csharp/RuinsAdventure/assets/vfx/crystal_pickup.vfx.json --capture-dir <tmp> --ticks 8,18,28` (and `player_trail.vfx.json`) verifying `uploadedTextures == 1`, `VVL=0`, and non-blank rendered captures.
4. Update `docs/specs/README.md` with Spec 0318 row upon approval.

## File List (Hard Ceiling)

### Docs
- `docs/specs/0318-vfx-texture-preview-and-incremental-stamp.md`
- `docs/plans/0318-vfx-texture-preview-and-incremental-stamp.md`
- `docs/adr/0352-vfx-preview-texture-sidecar-and-incremental-cache-stamp.md`
- `docs/specs/README.md`

### Native Runtime & Project CLI (`src/runtime/`, `src/tools/project_cli/`)
- `src/runtime/vfx_preview_textures.h` *(new, executable-private)*
- `src/runtime/vfx_preview_textures.cpp` *(new, executable-private)*
- `src/runtime/main.cpp`
- `src/runtime/CMakeLists.txt`
- `src/tools/project_cli/src/project_cli.cpp`

### Managed Authoring, CLI & Studio (`Atlantis.Vfx.Authoring`, `Atlantis.Vfx.Cli`, `Atlantis.Editor.Model`, `Atlantis.Editor`)
- `src/csharp/Atlantis.Vfx.Authoring/VfxCpuSimulator.cs`
- `src/csharp/Atlantis.Vfx.Authoring/VfxBatchVerifier.cs`
- `src/csharp/Atlantis.Vfx.Cli/Program.cs`
- `src/editor_app/Atlantis.Editor.Model/VfxEditor/VfxEditorWorkspaceModel.cs`
- `src/editor_app/Atlantis.Editor/VfxEditor/VfxViewportPanel.cs`
- `src/editor_app/Atlantis.Editor/MainWindow.VfxCoediting.cs`

### Tests
- `tests/runtime/CMakeLists.txt`
- `tests/runtime/vfx_host_tests.cpp`
- `tests/tools/project_cli/project_cli_tests.cpp`
- `tests/csharp/Atlantis.Vfx.Tests/Program.cs`
- `src/editor_app/tests/Atlantis.Editor.Tests/VfxEditorTests.cs`

## Verification Checklist (Mapped to Spec 0318 Requirements)

- [x] **R2 (`atlantis_runtime_tests`):** Build & run `atlantis_runtime_tests` (`[vfx]` / preview texture sidecar parse, upload, rebind, hot-reload swap & rollback) — 100% pass.
- [x] **R4 (`atlantis_project_cli_tests`):** Build & run `atlantis_project_cli_tests` (`computeVfxCacheStamp` `.png`/`.atex` invalidation, `assets/ui/*.png` non-invalidation, publish leak guard) — 100% pass.
- [x] **R1 / R3 (`Atlantis.Vfx.Tests`):** Build & run all 4 `Atlantis.Vfx.Tests` suites (`-c Release -warnaserror -nr:false --artifacts-path build/csharp_extra`) — 100% pass.
- [x] **R1 / R3 (`Atlantis.Editor.Tests` + `--vfx-smoke`):** Build & run `Atlantis.Editor.Tests --repo <worktree>` and `Atlantis.Editor --vfx-smoke` — 100% pass.
- [x] **R1 / R2 (Live Vulkan `--vfx-preview` End-to-End Proof, `VVL=0`):** Build `atlantis_runtime` and run `Atlantis.Vfx.Cli preview-vulkan` on `RuinsAdventure`'s `crystal_pickup.vfx.json` (Flipbook 4×2 + Soft Fade) and `player_trail.vfx.json` (Textured Soft Ribbon) with `--capture-dir`, confirming `uploadedTextures == 1`, valid captured PNGs, and **`VVL=0`** clean exit.
- [x] **Boundary & Hygiene Checks:** Zero RHI/Vulkan/shader/C ABI/`.avfx` v5/`Atlantis.Engine`/`allowed_packages.txt` changes, `vfx_preview_textures.cpp` NOT in `atlantis_runtime_host`, `STRAY_BIN_OBJ=0`.
