# ADR 0279: Deterministic `.afont` Baking (`Stb::Stb`), 8-Slot RenderGraph UI Batching, and Additive C ABI v1.9

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M1+M2 human sign-off)
- **Related Spec:** [Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md)
- **Extends:** [ADR 0108](0108-editor-host-and-viewport-composition.md), [ADR 0133](0133-attachment-load-after-the-scene.md), [ADR 0246](0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0254](0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0276](0276-android-managed-csharp-host-touch-lifecycle-and-apk-packaging.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

[Spec 0238](../specs/0238-ui-runtime-layout-cjk-input-and-batched-rendering.md) must deliver CJK typography, multi-texture UI batching, safe-area layout, and input routing under four repository constraints: (1) zero NuGet/P/Invoke in `Atlantis.Ui.Core` + `InvariantGlobalization=true`, while `Stb::Stb` already fetches `stb_truetype.h`; (2) `VulkanCommandList` binds one `VkDescriptorSet` per pipeline without `UPDATE_AFTER_BIND` (`kMaxTextureBindingSlots = 10`); (3) legacy `IHudView`/`HudHost` must remain untouched with zero empty-UI cost; and (4) Spec 0235's OS background pause (`NativeLifecycleFlags.Paused`) must stay distinct from interactive gameplay pause menus, with `SafeAreaInsets` missing from C ABI v1.8.

## Decision

1. **Offline `.afont` Baking (`Stb::Stb`) + Pure-C# CJK Wrapping:** Build `atlantis_font_baker` using existing `Stb::Stb` (`stb_truetype.h` + `stb_image_write.h`) to output `atlantis.afont/1` metrics + RGBA8 PNG pages (`(0,0)` white pixel, license metadata). `Atlantis.Ui.Core` measures and wraps ASCII/CJK text (with 避头/避尾 punctuation rules and fallback) without OS ICU, guaranteeing identical layout across headless tests, Avalonia, Windows, and Android.
2. **8-Slot `ui_batch.slang` + `Renderer::drawUiBatches`:** Register `ui_batch.slang` (`GROUPS core runtime android`, `SAMPLER_COUNT 8`, push-constant `textureSlot`; slot 0 = 1×1 white, slots 1..7 = glyph/UI textures) with `AttachmentLoad::Load` and `AlphaBlend`/`PremultipliedAlpha` pipelines. Frames exceeding 7 textures split into sequential `UiBatchGroup` passes — zero mid-recording descriptor updates, zero RHI/Vulkan Backend changes.
3. **Generational `UiRenderHost` & Additive C ABI v1.9 (`1.9.0`):** Add `UiRenderHost` beside untouched `HudHost` (zero-cost skip when empty, parity across `runFrame()` and `frame_capture.cpp`, finite/bounds/generation checks, `waitIdle()` teardown). Extend C ABI additively to `1.9.0` (textures, batches, `SafeAreaInsets`) and stage `Atlantis.Ui.Core.dll` only in the Windows SDK.
4. **Pause Separation & Zero-Alloc Runtime:** Separate OS lifecycle pause from Gameplay Pause; queue gameplay `UiActionEvent`s for single-consumption in `FixedTick`, update visuals in `OnUpdate`, and emit `UiBatchFrame` into reusable buffers (`0 B/frame`).

## Consequences

- **Positive:** Zero new third-party deps; zero RHI/Vulkan Backend/legacy HUD churn; bit-identical layout across headless/Editor/Windows/Android; `0` empty-UI frame cost.
- **Trade-offs:** Static `.afont` requires declared/harvested charsets (dynamic user CJK input & HarfBuzz/MSDF deferred to follow-up Specs); frames with `> 7` simultaneous UI textures incur extra sub-passes.

## Alternatives Considered

- **FreeType + HarfBuzz C++ deps:** Rejected — heavy dependencies and breaks zero-P/Invoke layout parity.
- **Vulkan `UPDATE_AFTER_BIND` / bindless in RHI:** Rejected — unnecessary RHI/Android complexity for 2D UI.
- **Reuse 2-slot `editor_ui.slang`:** Rejected — cannot bind multiple font/sprite atlases in one batch pass.
