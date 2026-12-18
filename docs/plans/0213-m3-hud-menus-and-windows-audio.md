# Plan 0213: 2D HUD & Menu Overlay + Windows Audio (SFX/BGM) (M3-2)

- **Spec:** [Spec 0213](../specs/0213-m3-hud-menus-and-windows-audio.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0213 R1–R4 (M3-2): RenderGraph 2D HUD overlay reusing `editor_ui.slang`, dynamic Windows `XAudio2_9.dll` PCM `.wav` SFX/BGM audio host with silent fallback, additive `atlantis_runtime_capi` v1.3, managed `Atlantis.Engine` `IHudView`/`IAudioView`/`MenuScreen` + headless runners, and `atlantis_project publish` audio asset staging.

## Milestones

1. **M1 — Renderer HUD Pass & `RuntimeHost` `HudHost` (R1):**
   - Add `HudOverlayResources` and `Renderer::drawHudOverlay(...)` (`AttachmentLoad::Load`, reusing `editor_ui.slang` and `UiDrawList`) in `src/renderer/`.
   - Add `hud_host.h/.cpp` in `src/runtime/` with embedded 96-glyph 8×8 ASCII bitmap atlas, flat `HudCommand` -> `UiDrawList` tessellation, lazy GPU resource allocation, and safe teardown.
   - Hook `RuntimeApplication` (`runtime_application.h/.cpp`, `frame_capture.cpp`, `CMakeLists.txt`) to draw HUD after scene/viewport overlay only when non-empty.
2. **M2 — `RuntimeHost` `AudioHost` (`.wav` PCM + Dynamic `XAudio2_9.dll`, R2):**
   - Add `audio_host.h/.cpp` in `src/runtime/` implementing strict little-endian `.wav` PCM decode + dynamic `XAudio2_9.dll` 16-voice SFX / looping BGM / 3-bus volume engine with graceful silent fallback and clean shutdown in `RuntimeApplication::shutdown()`.
   - Update `src/tools/project_cli/src/project_cli.cpp` so `atlantis_project publish` copies optional `assets/audio/` into published packages.
3. **M3 — Additive `atlantis_runtime_capi` v1.3 & `Atlantis.Engine` HUD/Audio/Menus (R3–R4):**
   - Bump `atlantis_runtime_capi.h` to v1.3.0 and implement viewport extent, HUD batch, and audio exports in `runtime_capi.cpp`.
   - Add `HudTypes.cs` (`IHudView`, `HeadlessHudView`, `MenuScreen`/`MenuButton`), `AudioTypes.cs` (`IAudioView`, `HeadlessAudioView`), wire `IGameContext.Hud`/`Audio`, `GameHost.cs` single-batch HUD flush, `InputReplay.cs`, and quarantined `Native/` bindings (`ExpectedAbiMinor = 3u`).
4. **M4 — Tests, VVL, Relocated SDK E2E, Performance Check & Docs:**
   - Add GPU-free `.wav`/`AudioHost`/`HudHost` unit tests in `tests/runtime/hud_audio_tests.cpp`.
   - Extend `tests/runtime/capi/` (C11 v1.3 + live Vulkan HUD & audio) and `tests/csharp/Atlantis.Engine.Tests/` (`hud-audio-headless` + `live-hud-audio` verifying HUD PNG pixel diff & `.wav` playback with `VVL_HITS=0`).
   - Run relocated SDK `create` -> `test --json` -> `publish` E2E (`VVL_HITS=0`), run performance gate/benchmark check, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/renderer/include/atlantis/renderer/ui_overlay.h`, `src/renderer/include/atlantis/renderer/renderer.h`, `src/renderer/src/ui_overlay.cpp` (modified)
- `src/runtime/CMakeLists.txt` (modified)
- `src/runtime/include/atlantis/runtime/hud_host.h`, `src/runtime/src/hud_host.cpp` (new)
- `src/runtime/include/atlantis/runtime/audio_host.h`, `src/runtime/src/audio_host.cpp` (new)
- `src/runtime/include/atlantis/runtime/runtime_application.h`, `src/runtime/src/runtime_application.cpp`, `src/runtime/src/frame_capture.cpp` (modified)
- `src/runtime/capi/include/atlantis/runtime_capi/atlantis_runtime_capi.h`, `src/runtime/capi/src/runtime_capi.cpp` (modified)
- `src/tools/project_cli/src/project_cli.cpp` (modified)
- `src/csharp/Atlantis.Engine/HudTypes.cs`, `src/csharp/Atlantis.Engine/AudioTypes.cs` (new)
- `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/InputReplay.cs` (modified)
- `src/csharp/Atlantis.Engine/Native/NativeTypes.cs`, `src/csharp/Atlantis.Engine/Native/NativeMethods.cs`, `src/csharp/Atlantis.Engine/Native/NativeRuntimeBridge.cs` (modified)
- `tests/runtime/CMakeLists.txt`, `tests/runtime/hud_audio_tests.cpp` (new/modified)
- `tests/runtime/capi/capi_header_c11_test.c`, `tests/runtime/capi/runtime_capi_tests.cpp` (modified)
- `tests/csharp/CMakeLists.txt`, `tests/csharp/Atlantis.Engine.Tests/Program.cs` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/editor_app/`, `src/tools/asset_cooker/`, or `shaders/`.

## Verification Checklist

- [ ] `atlantis_runtime_tests` passes 100% (`.wav` codec, `AudioHost` bus/fallback, `HudHost` tessellation).
- [ ] `ctest -R "^runtime_capi:"` & `ctest -L csharp` pass 100% (`csharp: rules`, C11 v1.3 conformance, headless `MenuScreen`/`Hud`/`Audio`, live Vulkan HUD PNG pixel proof + `.wav` SFX/BGM playback, `VVL_HITS=0`).
- [ ] Relocated SDK E2E (`atlantis_project create` -> add `.wav` + HUD -> `test --json` -> `publish` verifying `assets/audio/` packaged) passes cleanly (`VVL_HITS=0`).
- [ ] Performance gate: `atlantis_runtime --gate --applies` checked; Release Bistro benchmark/gate check recorded confirming zero static-scene regression.

## Rollback & Definition of Done

Revert the implementation PR commit; `drawHudOverlay`, `HudHost`, `AudioHost`, and C ABI v1.3 are strictly additive with zero shader or static-scene changes. See [definition-of-done.md](../process/definition-of-done.md).
