# Spec 0213: 2D HUD & Menu Overlay + Windows Audio (SFX/BGM) (M3-2)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-19
- **Related Plan(s):** [Plan 0213](../plans/0213-m3-hud-menus-and-windows-audio.md)
- **Approval:** pending
- **Related ADR(s):** [ADR-0108](../adr/0108-editor-host-and-viewport-composition.md), [ADR-0133](../adr/0133-attachment-load-after-the-scene.md), [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0246](../adr/0246-runtime-capi-and-managed-engine-host-boundary.md), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M3-2** (2D HUD/menus & Windows audio foundation for `Ruins Adventure`) across `Renderer`, `RuntimeHost`, `atlantis_runtime_capi` v1.3, `Atlantis.Engine`, and `atlantis_project publish` — with **zero new shaders**, **zero external dependencies**, and **zero overhead when unused**:
1. **2D HUD RenderGraph Overlay (`R1`):** Add an additive `AttachmentLoad::Load` pass `Renderer::drawHudOverlay` reusing `shaders/editor_ui/editor_ui.slang`, plus `HudHost` in `RuntimeHost` with an embedded 8×8 ASCII bitmap atlas + white texel, lazy GPU allocation, and offscreen capture support.
2. **Windows PCM `.wav` Audio Engine (`R2`):** Add `AudioHost` in `RuntimeHost` with a pure C++20 little-endian `.wav` PCM decoder and dynamic `XAudio2_9.dll` backend (16 concurrent SFX voices, looping BGM voice, `Master`/`Sfx`/`Bgm` volume buses, graceful silent fallback when no audio endpoint exists or on non-Windows).
3. **Additive `atlantis_runtime_capi` v1.3 (`R3`):** Bump `ATLANTIS_CAPI_VERSION_MINOR` to `3u` exposing viewport extent query, batched per-frame `AtlantisHudCommand` submission, and audio load/unload/play/stop/bus/status APIs.
4. **Managed `IHudView`, `IAudioView`, Menu Helpers & Audio Packaging (`R4`):** Expose `IGameContext.Hud` and `IGameContext.Audio` in `Atlantis.Engine` (batched 1-crossing HUD flush before `RunFrame`, pure-managed `MenuScreen` mouse+keyboard button controller, zero-GPU `HeadlessHudView`/`HeadlessAudioView` for `ReplayRunner`), and stage optional `assets/audio/` in `atlantis_project publish`.

## Problem & Goals

- Games built on `Atlantis.Engine` currently have no way to draw 2D HUD text, progress bars, or clickable Title/Pause/Victory menus, nor play SFX or looping BGM.
- Adding a third-party UI or audio library (FreeType, OpenAL, miniaudio, SDL_mixer) would expand supply-chain surface and build complexity unnecessarily for Phase 01.

**Goals:** Enable interactive Title/Pause/Result menus, HUD counters/bars, polyphonic SFX, and looping BGM cleanly from pure C# gameplay code, verifiable in headless replays, live Vulkan captures, and published zero-SDK Windows packages.

## Non-Goals

- No TrueType font shaping/SDF rendering, rich layout engine, or animated 2D sprites/atlases (Phase 01 HUD uses crisp integer-scaled built-in ASCII bitmap text + styled rects/outlines/bars).
- No compressed audio codecs (`.ogg`/`.mp3`), 3D spatialization, DSP effects, or Android audio backend in M3-2 (Android builds keep the clean silent `AudioHost` seam).
- No runtime save/load or scene switching (M3-3, Spec 0214) and no edits to `RHI`, `VulkanBackend`, `RenderGraph`, `AssetSystem`, `World`, `Connection`, `Remote`, `Authoring`, `Editor`, `asset_cooker`, or `shaders/`.

## Requirements

- **R1 — 2D HUD Overlay Pass (`src/renderer/`, `src/runtime/`):**
  - Add `Renderer::drawHudOverlay(commandList, target, incomingState, finalState, list, resources)` in `ui_overlay.h/.cpp` + `renderer.h` using `AttachmentLoad::Load` (ADR-0133) over existing `UiDrawList` and `shaders/editor_ui/editor_ui.slang` (binding `fontAtlas` to slots 0 and 1, `textureSlot = 0`).
  - Add `HudHost` (`hud_host.h/.cpp`) converting flat `HudCommand` entries (`FilledRect`, `OutlineRect`, `Text` with clip rect & sRGB RGBA) into `UiDrawList` via an embedded 96-glyph 8×8 ASCII bitmap atlas (`128×64` RGBA8, `(0,0)` solid white). Lazily allocate GPU resources on first non-empty HUD frame; when empty, record zero passes and zero GPU work. Draw HUD in both live frames (`runtime_application.cpp`) and offscreen captures (`frame_capture.cpp`).
- **R2 — Windows Audio Host (`src/runtime/`):**
  - Add `AudioHost` (`audio_host.h/.cpp`) with strict little-endian `.wav` PCM loader (8/16-bit integer & 32-bit float PCM, mono/stereo, bounded size, malformed rejection).
  - On Windows (`_WIN32`), load `XAudio2_9.dll` dynamically via `LoadLibraryW`/`GetProcAddress` (zero link-time failure, COM-safe teardown in `RuntimeApplication::shutdown()`), supporting up to 16 concurrent polyphonic SFX voices, 1 looping/stoppable BGM voice, and clamped `[0,1]` `Master`/`Sfx`/`Bgm` volume buses. Automatically fall back to a deterministic software silent backend when no audio output device is present (e.g., headless CI) or on non-Windows.
- **R3 — Additive `atlantis_runtime_capi` v1.3 (`src/runtime/capi/`):**
  - Bump `ATLANTIS_CAPI_VERSION_MINOR` to `3u` with `struct_size`-validated `AtlantisHudCommand` (`kind`, `x/y/w/h`, `thickness_or_scale`, `color[4]`, `text_utf8[128]`), `AtlantisAudioStatus`, and functions: `atlantis_rt_get_viewport_extent`, `atlantis_rt_set_hud_commands`, `atlantis_rt_audio_load_wav`, `atlantis_rt_audio_unload`, `atlantis_rt_audio_play_sfx`, `atlantis_rt_audio_play_bgm`, `atlantis_rt_audio_stop_bgm`, `atlantis_rt_audio_set_bus_volume`, `atlantis_rt_audio_get_status`.
- **R4 — Managed `IHudView`, `IAudioView`, Menu Helpers & Packaging (`src/csharp/Atlantis.Engine/`, `src/tools/project_cli/`):**
  - Expose `IGameContext.Hud` (`IHudView`: viewport size, `Clear`, `DrawRect`, `DrawOutline`, `DrawText`, `DrawProgressBar`, automatic single-batch flush in `GameHost` before `RunFrame`) and `IGameContext.Audio` (`IAudioView`: `LoadWav`, `Unload`, `PlaySfx`, `PlayBgm`, `StopBgm`, `SetBusVolume`, `GetStatus`), with all `[LibraryImport]` declarations quarantined under `Native/`.
  - Provide pure-managed `MenuScreen` / `MenuButton` helper in `HudTypes.cs` supporting keyboard (`Up`/`Down`/`Enter`) + mouse hover/click selection, plus `HeadlessHudView` and `HeadlessAudioView` wired into `ReplayRunner.RunHeadless`.
  - Update `atlantis_project publish` (`project_cli.cpp`) to copy optional `<project>/assets/audio/` into `<out>/assets/audio/` so standalone published packages include `.wav` assets.

## Design

```mermaid
flowchart TD
    CS["C# GameLogic (Hud + MenuScreen + Audio)"] -->|"C ABI v1.3 (1 HUD batch/frame)"| CAPI["atlantis_runtime_capi v1.3"]
    CAPI --> HUD["RuntimeHost::HudHost (8x8 Atlas -> UiDrawList)"]
    CAPI --> AUD["RuntimeHost::AudioHost (.wav PCM -> XAudio2_9 / Silent)"]
    HUD -->|"AttachmentLoad::Load (editor_ui.slang)"| REN["Renderer::drawHudOverlay (RenderGraph)"]
    REN --> SWAP["Swapchain / Capture PNG"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md) (reusing `editor_ui.slang` via `AttachmentLoad::Load` RenderGraph HUD pass with embedded bitmap atlas, dynamic `XAudio2_9.dll` audio host with silent fallback, and additive `atlantis_runtime_capi` v1.3).

## Alternatives Considered

- **Embed Dear ImGui into `Atlantis::RuntimeHost` for game HUDs:** Rejected — violates ADR-0108 (keeps UI libraries out of `RuntimeHost`) and adds unnecessary state/style complexity for simple Phase 01 HUD/menus.
- **Link third-party audio SDK (`miniaudio`/`OpenAL`/`FMOD`):** Rejected — introduces external dependency governance overhead when Windows 10/11 ships `XAudio2_9.dll` natively and PCM `.wav` decoding is ~80 lines of C++20.
- **Direct Win32 GDI/Direct2D HUD overlay outside RenderGraph:** Rejected — violates `AGENTS.md` (Render Graph is the mandatory path for GPU work) and breaks offscreen captures.

## Verification Plan

1. **Runtime Unit Tests (`atlantis_runtime_tests`):** `.wav` PCM parser valid/malformed/bounded tests, `AudioHost` state/bus/fallback tests, and `HudHost` vertex/glyph/scissor generation tests (GPU-free).
2. **C ABI v1.3 & Managed C# Tests (`runtime_capi`, `ctest -L csharp`):** C11 header v1.3 conformance, ABI validation errors, `csharp: rules`, headless `HeadlessHudView`/`HeadlessAudioView`/`MenuScreen` tests, and live Vulkan `live-hud-audio` verifying HUD pixels appear in captured PNG (`hudOff` vs `hudOn` pixel diff) + real `.wav` SFX/BGM load/play/bus/teardown (`VVL_HITS=0`).
3. **Relocated SDK E2E:** `atlantis_project create` -> add `.wav` under `assets/audio/` + HUD/audio C# code -> `test --json` & `publish` verifying `assets/audio/` ships cleanly (`VVL_HITS=0`).
4. **Performance Gate:** Run `atlantis_runtime --gate --applies` and Release Bistro benchmark/gate check confirming zero static-scene regression when HUD is empty.
