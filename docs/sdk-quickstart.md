# Atlantis C# Gameplay SDK Quickstart (Windows)

Build, data-tune, profile, verify, and ship a standalone 3D Windows game using only the precompiled Atlantis Windows SDK (`atlantis-sdk-win-x64`) — no engine source tree, C++ compiler, or CMake required.

## 1. Prerequisites & SDK Health Check

- **OS / GPU:** Windows 10/11 x64 with a Vulkan 1.1+ GPU driver.
- **.NET SDK:** .NET 10.0.1xx SDK (`dotnet --version`).
- **Atlantis SDK:** Extract `atlantis-sdk-win-x64` to any directory and set `ATLANTIS_SDK_ROOT`:

```powershell
$env:ATLANTIS_SDK_ROOT = "C:\path\to\atlantis-sdk-win-x64"
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --json
```

All checks (`sdk`, `runtime_capi`, `vulkan`, `dotnet`) must report `"passed": true` (`runtime_capi` verifies `bin/atlantis_runtime_capi.dll` loads cleanly at ABI `>= 1.7.0`).

## 2. Create or Open a Project

Scaffold a blank C# project or start from the included samples ([TimedRacing](../examples/csharp/TimedRacing/atlantis.project.json), [RuinsAdventure](../examples/csharp/RuinsAdventure/atlantis.project.json)):

```powershell
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" create MyGame --out C:\work\MyGame
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --project C:\work\MyGame --json
```

Project layout:
- `atlantis.project.json` — project manifest (`entryScene`, `entrySceneGuid`, `assetsRoot`, `catalogSource`, `cookedDir`, `gameplay`).
- `assets/` — `asset_catalog.txt`, scenes (`.scene.txt`), meshes (`.mesh.txt`), and PCM `.wav` audio (`assets/audio/`).
- `gameplay/scenes/<scene-guid>.components.json` — scene-persisted gameplay and physics component data (`atlantis.scene_components/1`).
- `src/GameLogic/` — pure-managed `SystemGameModule` library importing `$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props` (zero NuGet, zero `unsafe`/P/Invoke).
- `src/Launcher/` — thin executable host calling `GameHost.Run(new GameModule(), options)`.

Open the project in the Editor (auto-cooks, loads the Gameplay Schema Inspector, and supports Playtest):

```powershell
Atlantis.Editor.exe --project C:\work\MyGame
```

## 3. Authoring Gameplay Components & Scene Physics

Declare custom unmanaged components as `public partial struct` with `[AtlantisComponent]` (Source Generator validates C11 layout parity via `ATL001`–`ATL004`; use `byte` `0`/`1` flags instead of `bool`, and avoid reference types):

```csharp
using Atlantis.Engine;

[AtlantisComponent]
public partial struct RacerTuningConfig
{
    public float MaxSpeed;
    public float Acceleration;
    public float SteeringRate;
    public float Drag;
}
```

Pair custom components with built-in `Atlantis.Engine.BoxCollider` and `Atlantis.Engine.TriggerBox` entries in `gameplay/scenes/<scene-guid>.components.json` (sorted by entity GUID, component type, and field name). In your module:
- Call `Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts()` in `OnStart`.
- Pass `ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry()` in `GameHostOptions`.
- Call `_physics.SyncFromScene(context.World, context.Components, ResolveTriggerTag)` each fixed tick to bind scene transforms and colliders/triggers with zero hardcoded coordinates.
- Read custom component values via `context.Components.TryGet(entityGuid, out RacerTuningConfig tuning)`.

Editing values in `.components.json` updates gameplay behavior with **zero C# recompile** (`build --json` reports `buildCached=true`, `cookCached=true`, `componentsCached=false`).

## 4. M5 Gameplay Architecture (Systems, Queries, Events, Behaviours, Animation & Async Assets)

`Atlantis.Engine` ships a zero-allocation steady-state gameplay stack designed for deterministic 60 Hz simulation:

- **Deterministic Systems (`SystemGameModule` / `IGameSystem`):** Derive `GameModule` from `SystemGameModule` and register systems in `ConfigureSystems(SystemScheduler)` across `FixedPrePhysics`, `FixedSimulation`, `FixedPostPhysics`, and `RenderUpdate` phases with explicit `RunBefore`/`RunAfter` ordering.
- **Multi-Component Queries (`Query<T1..T4>`):** Iterate matching entities by ref (`foreach (var row in context.Components.Query<Velocity, Health>())`) with zero GC allocations per tick; queue deferred structural changes (`Spawn`, `Destroy`, `AddComponent`) on `context.Commands`.
- **Typed Events (`EventBus`):** Publish and consume unmanaged struct events within a tick via `context.Events.Publish(in ev)` and `context.Events.Read<T>()` (drained automatically at each tick boundary).
- **Entity Behaviours (`BehaviourHost` / `EntityBehaviour`):** Attach Unity-style lifecycle scripts (`OnEnable`, `OnStart`, `OnFixedUpdate`, `OnUpdate`, `OnDisable`, `OnDestroy`) and schedule them via `scheduler.AddBehaviours(_behaviours)`.
- **Skeletal Animation (`AnimationGraph` / `AnimatorHost`):** Define parameter-driven state machines with blend transitions and timeline events (`AnimationEvent` emitted on `context.Events`), driven via `scheduler.AddAnimators(_animators)`.
- **Async Asset Streaming (`context.Assets` / `IAssetLoader`):** Preload scenes or stream cooked meshes/materials in the background (`LoadMeshAsync`, `LoadMaterialAsync`, `PreloadSceneAsync`, `GetStatus`, `Cancel`, `Release`) without stalling the frame loop.

## 5. Fast Incremental Iteration & Diagnostics

```powershell
# Build assets, C# logic, and validate scene component sidecars with structured JSON diagnostics
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" build --project C:\work\MyGame --json

# Run interactively or drive a deterministic input replay
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame `
  --replay replays\complete_lap.atlantis-replay.jsonl --timing-json out\timing.json

# Automated replay or uncapped benchmark smoke test (--present-mode fifo|mailbox|immediate)
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" test --project C:\work\MyGame --frames 60 --present-mode immediate --timing-json out\timing.json --json
```

When C# compilation or sidecar validation fails, `build --json` exits `1` and returns structured `diagnostics[]` entries with exact `file`, `line`, `column`, `code`, and `message`.

## 6. Importing & Reimporting glTF / GLB Assets & Standalone Textures

Import a `.gltf` or binary `.glb` asset (including embedded PNG/JPEG textures, skins, and animations) into `content/<slug>/` with deterministic GUIDs, or refresh it in place without breaking scene references:

```powershell
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" import-gltf C:\art\prop.glb --project C:\work\MyGame --name track_prop --json
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" import-gltf C:\art\prop_v2.glb --project C:\work\MyGame --name track_prop --reimport --json
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" check --project C:\work\MyGame --json
```

`--reimport` preserves the root `gltf_import` GUID and existing child asset GUIDs (keep the same `.gltf` or `.glb` format); `check --json` validates the catalog, scene references, and component sidecars (`ok: true`, empty `missingSources`/`brokenReferences`/`componentDiagnostics`).

Standalone `assets/asset_catalog.txt` entries of `type=texture` (`.png`, `.jpg`, `.dds`, `.cube`) and `type=environment` (`.hdr`) cook directly under `atlantis_project build` / `test` / `publish`:
- `.dds` preserves its DXGI header color space; `.cube` cooks as linear (`unorm`).
- `.png`/`.jpg` textures resolve color space from filename suffix (`_unorm`/`_linear` → `unorm`, `_srgb` → `srgb`), else from material reference roles (`normal_map`/`metallic_roughness_map_asset`/`occlusion_map_asset` → `unorm`; color/emissive/unreferenced → `srgb`; mixed color+data references without an explicit suffix fail fast).

## 7. Deterministic Replays, Per-System Profiling & Phase 02 Playtest Trace

Record structured gameplay checkpoints, metrics, and non-throwing rule verdicts directly through `context.Trace` (`IPlaytestTrace`, `0 B` no-op whenever `--trace-json` / `--fail-on-assertion` is omitted):

```csharp
context.Trace.RecordEvent("GoalReached", $"lap={lap}");
context.Trace.RecordMetric("FinishTimeSec", elapsed);
context.Trace.AssertRule("GoalBeforeTimeout", elapsed < 30.0, $"elapsed={elapsed:F2}s");
```

Run one command to capture frame timing (`atlantis.game_timing/1`), per-system CPU/GC profile (`atlantis.gameplay_profile/1` auto-attached on any `SystemGameModule`), and deterministic trace assertions (`atlantis.playtest_trace/1`):

```powershell
# Record sparse input events (atlantis.input_replay/1)
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame --record-replay replays\run.atlantis-replay.jsonl

# Replay on live Vulkan and export timing + per-system profile + structured playtest trace
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" test --project C:\work\MyGame `
  --replay replays\run.atlantis-replay.jsonl `
  --timing-json out\timing.json `
  --profile-json out\profile.json `
  --trace-json out\trace.json `
  --fail-on-assertion --json
```

With `--fail-on-assertion`, `GameHost` exits `1` if any `context.Trace.AssertRule(...)` evaluated to `false` while still writing the full trace JSON for inspection. Because `OnFixedTick` runs at a fixed `60 Hz` step against `InputActionMap`, identical replays produce bit-identical `atlantis.playtest_trace/1` entries across headless tests (`ReplayRunner.RunHeadless(..., trace: trace)`), live Vulkan runs, and published packages.

For live renderer telemetry, runtime present-mode switching, and in-process visual QA screenshots (zero external runtime daemon needed), use `context.Diagnostics` (`IRenderDiagnostics`):
- `context.Diagnostics.LastFrameStats` returns the zero-allocation `RenderFrameStats` snapshot (`MainPassDraws`, `MainPassCulled`, `ShadowPassDraws`, `UiBatchCount`, `ActivePresentMode`, `CpuRecordSubmitMs`, `PresentWaitMs`, and nullable `GpuFrameMs`).
- `context.Diagnostics.SetPresentMode(PresentMode.Immediate)` toggles `Fifo` (VSync default), `Mailbox`, or uncapped `Immediate` (with deterministic fallback) at runtime or via `--present-mode`.
- `context.Diagnostics.CaptureFramePng(path, out width, out height)` flushes pending world commands and writes an atomic UTF-8 PNG capture including active UI/HUD overlays. `atlantis.game_timing/1` also appends `presentMode`, `gpuFrameMeanMs`/`P50`/`P95` (`null` when unsupported), `cpuRecordSubmitMeanMs`, `presentWaitMeanMs`, and `last*`/`peak*` draw counts.

## 8. Publishing a Zero-SDK Standalone Package

Bundle cooked assets, validated sidecars, audio, shaders, `atlantis_runtime_capi.dll`, and the launcher executable into an atomic standalone directory:

```powershell
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project C:\work\MyGame --out C:\dist\MyGame-win-x64 --config Release
```

Add `--self-contained` to bundle the .NET runtime too. The output folder runs completely independently — with `ATLANTIS_SDK_ROOT` unset and no Atlantis SDK or project source directory on the machine:

```powershell
C:\dist\MyGame-win-x64\MyGame.exe
```

## 9. Publishing an Android APK (`arm64-v8a`, API 29+)

With Android SDK (`platforms;android-36`, `build-tools;36.0.0`), NDK `29.0.14206865`, the `.NET 10` `android` workload (`dotnet workload install android`), and an SDK containing `android/arm64-v8a/libatlantis_runtime_capi.so`, the **exact same unmodified `GameLogic`** packages into an installable `arm64-v8a` Android APK (Vulkan Forward + NDK AAudio + multi-touch & virtual controls + background pause/resume):

```powershell
# Verify Android prerequisites and staged arm64-v8a runtime library
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --android --json

# Build and sign an arm64-v8a APK (Debug includes Vulkan Validation Layers; Release omits them)
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project C:\work\MyGame --target android --config Debug --out C:\dist\MyGame-android-arm64

# Install and launch on a connected device or emulator
adb install -r C:\dist\MyGame-android-arm64\MyGame-android-arm64.apk
```

Use `InputActionMap.BindTouchStick2D(...)` and `BindTouchAction(...)` (normalized `[0..1]` screen regions) or inspect `context.Input.Touches` (`0 B/tick`) alongside `IGameModule.OnPause` / `OnResume` for mobile-friendly controls and background suspension.
