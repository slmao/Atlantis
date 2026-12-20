# Plan 0238: UI Runtime Core (Layout, CJK `.afont`, Input & Timing) and Native Batched Vulkan Rendering (UI-M2)

- **Spec:** [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0237 + Plan 0237 + ADR 0278 and Spec 0238 + Plan 0238 + ADR 0279 jointly for continuous M1+M2 implementation)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md) across five ordered milestones: `.afont` baking (`Stb::Stb`), CJK text/layout/batch core (`Atlantis.Ui.Core`), input/focus/replay (`Atlantis.Engine`), 8-slot Vulkan RenderGraph pass + C ABI v1.9, and GPU/golden/perf verification.

## Milestones

1. **M1 — `.afont` Baker & CJK Text (`R1`):** `src/tools/font_baker/` (`stb_truetype.h` + `stb_image_write.h`), `tests/tools/font_baker/`, minimal open-license/synthetic CJK fixture, and `Atlantis.Ui.Core/Text/` (`UiFontMetrics`, `UiTextLayout`).
2. **M2 — Retained Tree, Layout & Zero-Alloc Batches (`R2`):** `SafeAreaInsets`, `UiViewportTransform`, `UiLayoutEngine` (`Free`/`Stack`/`ClipRect`), dirty flags, `UiInstance`, and reusable-buffer `UiBatchBuilder` (`0 B/frame`).
3. **M3 — Input Routing, Pause & Replay (`R3`):** `UiInputRouter` (hit-test, capture/bubble, multi-touch, focus/modal trap), `UiRuntimeHost` (`IGameContext.Ui`), FixedTick `UiActionQueue`, Gameplay-vs-OS pause & `Esc` de-dup, and additive `InputReplay`/`PlaytestTrace` fields.
4. **M4 — Native `ui_batch.slang`, `UiRenderHost` & C ABI v1.9 (`R4`):** `shaders/ui_batch/ui_batch.slang` (`GROUPS core runtime android`, `SAMPLER_COUNT 8`), `Renderer::drawUiBatches` (`AttachmentLoad::Load`, `AlphaBlend` + `PremultipliedAlpha`), generational `RuntimeHost::UiRenderHost` wired into `runFrame()` + `frame_capture.cpp`, C ABI v1.9 + `Native/` bindings, and SDK staging of `Atlantis.Ui.Core.dll`.
5. **M5 — Verification & Docs (`R1`–`R4`):** C++/C ABI tests, headless & live C# suites (`1280×720`, `1920×1080`, `2340×1080` safe area), image regression goldens (`VVL_HITS=0`), `atlantis_runtime --gate --json`, and doc sync.

## Files Touched (expected)

- `src/tools/font_baker/` (new: `CMakeLists.txt`, `font_baker.h/.cpp`, `main.cpp`), root `CMakeLists.txt`
- `src/csharp/Atlantis.Ui.Core/` (new: `Text/UiFontMetrics.cs`, `Text/UiTextLayout.cs`, `Layout/UiViewportTransform.cs`, `Layout/UiLayoutEngine.cs`, `Runtime/UiInstance.cs`, `Runtime/UiBatchBuilder.cs`, `Runtime/UiInputRouter.cs`, `Runtime/UiActionQueue.cs`)
- `src/csharp/Atlantis.Engine/`: `UiRuntimeHost.cs` (new), `Interfaces.cs`, `GameHost.cs`, `InputReplay.cs`, `PlaytestTrace.cs`, `Native/NativeTypes.cs`, `Native/NativeMethods.cs`, `Native/NativeRuntimeBridge.cs`
- `shaders/ui_batch/ui_batch.slang` (new), `shaders/CMakeLists.txt`
- `src/renderer/include/atlantis/renderer/ui_overlay.h`, `renderer.h`, `src/renderer/src/ui_overlay.cpp`
- `src/runtime/CMakeLists.txt`, `include/atlantis/runtime/ui_render_host.h` (new), `src/ui_render_host.cpp` (new), `include/atlantis/runtime/runtime_application.h`, `src/runtime_application.cpp`, `src/frame_capture.cpp`
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp`
- `cmake/stage_windows_sdk.cmake`, `cmake/templates/Atlantis.Sdk.props.in`
- `tests/tools/font_baker/` (new), `tests/runtime/ui_render_tests.cpp` (new), `tests/runtime/capi/capi_header_c11_test.c`, `runtime_capi_tests.cpp`, `tests/csharp/Atlantis.Ui.Tests/`, `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`, `tests/image_regression/`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/world/`, `src/editor_app/`, `src/mcp/`, `src/runtime/src/hud_host.cpp`, `NuGet.config`, or `tests/performance/baselines/`.

## Sequencing

Requires [Spec 0237](0237-ui-document-schema-and-authoring-foundation.md) first. M1 → M2 (M4 parallel once C ABI v1.9 & `UiBatchFrame` freeze) → M3 → M5.

## Verification Checklist

- [x] C++ tests: `atlantis_font_baker_tests` (2/2), `UiRenderHost`/`HudHost` (3/3), `atlantis_runtime_capi_tests` + `capi_header_c11_test` (6/6) pass 100%.
- [x] Headless C# (`T02`, `T03`, `T08` logic): `csharp: rules`, `ui-layout-cjk-input` (`0 B/frame` steady state, 100-cycle dispose clean), `ui-replay-safe-area` pass 100% (`68/68` `ctest -L csharp`).
- [x] Live Vulkan & Image Regression (`T08`, `T09`): `live-ui-batches`, `ui_batch_gpu_tests` (`1280×720`, `1920×1080`, `2340×1080` safe area, 9-texture multi-group split, premultiplied alpha, scissor clip), existing `161` goldens (`162 passed, 1 skipped`, `219,510` assertions) & `live-hud-audio` pass with `VVL_HITS=0`.
- [x] Performance gate: Release `build-prof` (`PROFILING=ON, TRACY=OFF`) `atlantis_runtime --gate --json` executed (`conformant: true`, `verdict: "incomparable"`, `exit_code: 5` due to host driver `2.0.424` vs committed baseline); `runFrame()` 6-line diff enumerated; `Atlantis.Ui.Authoring.dll` excluded from SDK staging.

## Rollback & Definition of Done

Revert the PR commit (strictly additive, gated by `!uiRenderHost_.hasBatches()`). See [definition-of-done.md](../process/definition-of-done.md).
