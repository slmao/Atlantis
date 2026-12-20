# Spec 0238: UI Runtime Core (Layout, CJK `.afont`, Input & Timing) and Native Batched Vulkan Rendering (UI-M2)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0238](../plans/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)
- **Approval:** slmao, 2026-12-20 (joint M1+M2 human sign-off authorizing implementation)
- **Related ADR(s):** [ADR 0108](../adr/0108-editor-host-and-viewport-composition.md), [ADR 0133](../adr/0133-attachment-load-after-the-scene.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0258](../adr/0258-physical-transparent-rendering-backface-culling-and-premultiplied-alpha.md), [ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md), [ADR 0276](../adr/0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M2** on top of [Spec 0237](0237-ui-document-schema-and-authoring-foundation.md): deterministic `.afont` baking (`Stb::Stb` `stb_truetype.h`) + pure-managed CJK wrapping, retained `UiInstance` layout/hit/zero-alloc batch builder in `Atlantis.Ui.Core`, multi-touch/focus/FixedTick input & replay integration in `Atlantis.Engine`, and VVL-clean 8-slot RenderGraph UI batch rendering (`ui_batch.slang`, `Renderer::drawUiBatches`, `UiRenderHost`) via additive C ABI v1.9 (`1.9.0`) alongside untouched `IHudView`/`HudHost`.

## Problem & Goals

- `HudHost` ([Spec 0213](0213-m3-hud-menus-and-windows-audio.md)) only supports an 8×8 ASCII atlas, full-screen scissor, and 127-byte UTF-8 text; `RuinsAdventure`'s 34-char subtitle overflows its 480 px panel by 80 px.
- `VulkanCommandList` binds one `VkDescriptorSet` per pipeline without `UPDATE_AFTER_BIND` (`kMaxTextureBindingSlots = 10`), prohibiting mid-recording descriptor updates.
- **Goals:** One deterministic C# UI layout/text/hit/batch kernel driving a VVL-clean Vulkan RenderGraph pass across `1280×720`, `1920×1080`, and safe-area `2340×1080`, zero empty-UI overhead, zero legacy HUD regressions, and zero new third-party dependencies.

## Non-Goals

- No Avalonia UI canvas (UI-M3), component expansion/themes/controllers or full game migration (UI-M4), MCP tools (UI-M5), or `ScrollView` inertia/transitions/`atlantis_project` UI pipeline (UI-M6).
- No runtime TTF rasterization, HarfBuzz shaping, MSDF shaders, RHI/Vulkan Backend modifications, or changes to legacy `IHudView`/`MenuScreen`/`HudHost`.

## Requirements

- **R1 — Deterministic `.afont` Baking (`Stb::Stb`) & Pure-Managed CJK Text Layout:**
  - Add `atlantis_font_baker` (`src/tools/font_baker/`, linking existing `Stb::Stb` for `stb_truetype.h` + `stb_image_write.h`) generating deterministic `<name>.afont.json` (`schema: "atlantis.afont/1"`, license metadata, pixel size, line metrics, tofu glyph, sorted codepoint table, SHA-256) and RGBA8 PNG atlas page(s) (`(0,0)` on page 0 = opaque white pixel; glyph RGB = `255` with coverage alpha).
  - Commit a minimal open-license/synthetic ASCII+CJK test fixture under `tests/csharp/Atlantis.Ui.Tests/Fixtures/` (zero proprietary OS font redistribution).
  - `UiFontMetrics` & `UiTextLayout` in `Atlantis.Ui.Core` (`InvariantGlobalization=true` safe): deterministic `MeasureText`/`LayoutLines`, ASCII word wrap + long-word break, CJK char wrap with 避头 (`、。，．！？；：）」』】》〉…—`) and 避尾 (`（「『【《〈`) punctuation prohibition, ordered fallback fonts → tofu glyph, and `MissingGlyph` diagnostics.

- **R2 — Retained `UiInstance`, Safe-Area Coordinate Mapping, Closed Layout & Zero-Alloc Batches:**
  - `UiInstance`: `Create` → `AttachViewport(w, h, safeArea)` → `Update` → `BuildBatches` → `Dispose`; independent per-instance state and clean callback/handle teardown (`T03`).
  - Top-left origin, `SafeAreaInsets` inner rect, `reference` canvas with `contain` (`s = min(innerW/refW, innerH/refH)`, centered) / `stretch` / `none`, exact inverse screen↔UI pointer mapping (points outside content rect never hit, `T08`).
  - Closed v1 layout: `Free` (`anchor` + `inset` + `size`) and `Stack` (`Horizontal`/`Vertical`, `padding`, `gap`, `alignItems`, `justifyContent`, child `grow`/`minSize`/`maxSize`/`margin`), intersected `clipContent` scissor propagation, single-writer `LayoutControlledProperty` error.
  - Separated `Layout` / `Visual` / `Input` dirty flags; cached geometry when clean; `UiBatchBuilder` emits into caller-owned reusable `UiBatchFrame` buffers (`0 B/frame` steady state) supporting solid quads, borders, textured images, 9-slice, progress bars, glyphs, and adjacent compatible-batch coalescing preserving paint order.

- **R3 — Input Routing, Focus, Multi-Touch, FixedTick Timing & Replay Extensions:**
  - `UiInputRouter` over `IInputState` (pointer, wheel, keys, Spec 0235 `Touches`): reverse paint-order hit-test, capture→target→bubble, event consumption blocking `InputActionMap`/scene bleed-through (`T08`), per-`touchId` capture (`MaxTouches = 10`) cancelled on focus loss/dispose, keyboard/gamepad directional focus + modal focus trap & restore.
  - Gameplay `UiActionEvent`s enqueue to a bounded FIFO consumed once per `FixedTick`; hover/visual states update in `OnUpdate`. Separate **OS Lifecycle Pause** (`NativeLifecycleFlags.Paused`, suspends UI & audio) from **Gameplay Pause** (UI remains interactive; pause button + `Esc` de-duplicated to one action, `T08`).
  - Backward-compatible optional `uiEnv` (`viewport`, `safeArea`, `locale`, `scale`, `fontDigest`, `packageDigest`) in `atlantis.input_replay/1` and hit-tested `nodeId` verification in `atlantis.playtest_trace/1`.

- **R4 — Native `ui_batch.slang`, `Renderer::drawUiBatches`, `UiRenderHost` & Additive C ABI v1.9:**
  - Register `shaders/ui_batch/ui_batch.slang` in `shaders/CMakeLists.txt` (`ID ui_batch`, `UNIFORM_STAGES none`, `SAMPLER_COUNT 8`, 16-byte push constant `{ scaleX, scaleY, linearizeVertexColor, textureSlot }`, `GROUPS core runtime android`, `UiVertex` layout). Slot `0` = internal 1×1 white texture; slots `1..7` = active glyph/image textures.
  - `Renderer::drawUiBatches()` (`AttachmentLoad::Load`, `AlphaBlend` & `PremultipliedAlpha` pipelines) executes sequential RenderGraph passes per ≤ 7-texture `UiBatchGroup` so no bound `VkDescriptorSet` is ever updated mid-recording (within `kMaxTextureBindingSlots = 10`, zero RHI changes).
  - `RuntimeHost::UiRenderHost`: generational texture handles, strict finite/bounds/handle validation (`ATLANTIS_RESULT_INVALID_ARGUMENT` on malformed submission without mutating GPU state), zero-cost skip when `!hasBatches()` (`T09`), wired identically into `RuntimeApplication::runFrame()` (lines enumerated in PR) and `frame_capture.cpp`, `waitIdle()`-safe resource retirement; untouched `HudHost`.
  - Additive C11 **C ABI v1.9 (`1.9.0`)** (`struct_size`-guarded): `AtlantisSafeAreaInsets`, `AtlantisUiVertex`, `AtlantisUiBatchCommand`, `AtlantisUiBatchSubmission`, `atlantis_rt_ui_upload_texture_rgba8`, `atlantis_rt_ui_release_texture`, `atlantis_rt_ui_submit_batches`, `atlantis_rt_get_safe_area_insets`, `atlantis_rt_set_safe_area_insets_override`; quarantined `Native/` wrappers + `IGameContext.Ui`.
  - Stage `Atlantis.Ui.Core.dll` (never `Atlantis.Ui.Authoring.dll`) in `cmake/stage_windows_sdk.cmake` and `Atlantis.Sdk.props.in`.

- **Non-Functional:** `0` passes/draws when empty; `1` P/Invoke/frame & `0 B/frame` steady-state allocations for dynamic HUD; bounded VRAM across 100 reloads; `VVL_HITS=0`; Windows & Android Vulkan parity.

## Architectural Impact

**Yes** — [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md) (Accepted): `Stb::Stb` `.afont` baking, 8-slot `ui_batch.slang` RenderGraph pass, generational `UiRenderHost` + additive C ABI v1.9, and Gameplay-vs-OS pause separation.

## Alternatives Considered

- **FreeType + HarfBuzz C++ deps:** Rejected for v1 — heavy dependencies and breaks zero-P/Invoke headless/editor layout parity.
- **Vulkan `UPDATE_AFTER_BIND` / bindless in RHI:** Rejected for v1 — invasive RHI/Android risk unnecessary when 8-slot grouping covers 2D UI cleanly.
- **Replace `HudHost` immediately:** Rejected — breaks existing samples before UI-M4 migration.

## Verification Plan

1. C++ tests: `atlantis_font_baker_tests`, `atlantis_runtime_ui_render_tests`, `atlantis_runtime_capi_tests`, `capi_header_c11_test`.
2. Headless C# (`T02`, `T03`, `T08` logic): 34-char subtitle + CJK 避头/避尾 wrap, safe-area inverse transform, `LayoutControlledProperty`, multi-touch capture/cancel, modal focus, pause de-dup, `0 B/frame` batching, 100-cycle dispose leak test.
3. Live Vulkan & Image Regression (`T08`, `T09`): `1280×720`, `1920×1080`, `2340×1080` safe-area goldens, existing `161/161` goldens + `live-hud-audio`, `VVL_HITS=0`.
4. Performance gate: `atlantis_runtime --gate --applies` + `atlantis_runtime --gate --json` (zero empty-UI regression) + `runFrame()` diff enumeration.

## Risks & Future Work

- Dynamic user-typed CJK input & complex shaping (HarfBuzz/MSDF) stay future follow-up Specs; keep committed CJK test font `< 200 KB` (OFL-1.1 or synthetic).
- Unblocks UI-M3 (Avalonia canvas over `UiBatchBuilder` + `.afont`) and UI-M4 (Components/Themes/Samples).
