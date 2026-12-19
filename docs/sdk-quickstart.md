# Atlantis C# Gameplay SDK Quickstart (Windows)

Build, data-tune, verify, and ship a standalone 3D Windows game using only the precompiled Atlantis Windows SDK (`atlantis-sdk-win-x64`) — no engine source tree, C++ compiler, or CMake required.

## 1. Prerequisites & SDK Health Check

- **OS / GPU:** Windows 10/11 x64 with a Vulkan 1.1+ GPU driver.
- **.NET SDK:** .NET 10.0.1xx SDK (`dotnet --version`).
- **Atlantis SDK:** Extract `atlantis-sdk-win-x64` to any directory and set `ATLANTIS_SDK_ROOT`:

```powershell
$env:ATLANTIS_SDK_ROOT = "C:\path\to\atlantis-sdk-win-x64"
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --json
```

All checks (`sdk`, `vulkan`, `dotnet`) must report `"passed": true`.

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
- `src/GameLogic/` — pure-managed `IGameModule` library importing `$(ATLANTIS_SDK_ROOT)/sdk/dotnet/Atlantis.Sdk.props` (zero NuGet, zero `unsafe`/P/Invoke).
- `src/Launcher/` — thin executable host calling `GameHost.Run(new MyGameModule(), options)`.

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

Pair custom components with built-in `Atlantis.Engine.BoxCollider` and `Atlantis.Engine.TriggerBox` entries in `gameplay/scenes/<scene-guid>.components.json` (sorted by entity GUID, component type, and field name). In `IGameModule`:
- Call `Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts()` in `OnStart`.
- Pass `ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry()` in `GameHostOptions`.
- Call `_physics.SyncFromScene(context.World, context.Components, ResolveTriggerTag)` each fixed tick to bind scene transforms and colliders/triggers with zero hardcoded coordinates.
- Read custom component values via `context.Components.TryGet(entityGuid, out RacerTuningConfig tuning)`.

Editing values in `.components.json` updates gameplay behavior with **zero C# recompile** (`build --json` reports `buildCached=true`, `cookCached=true`, `componentsCached=false`).

## 4. Fast Incremental Iteration & Diagnostics

```powershell
# Build assets, C# logic, and validate scene component sidecars with structured JSON diagnostics
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" build --project C:\work\MyGame --json

# Run interactively or drive a deterministic input replay
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame `
  --replay replays\complete_lap.atlantis-replay.jsonl --timing-json out\timing.json

# Automated replay or frame-budget smoke test
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" test --project C:\work\MyGame --frames 60 --json
```

When C# compilation or sidecar validation fails, `build --json` exits `1` and returns structured `diagnostics[]` entries with exact `file`, `line`, `column`, `code`, and `message`.

## 5. Importing & Reimporting glTF Assets

Import a `.gltf` asset into `content/<slug>/` with deterministic GUIDs, or refresh it in place without breaking scene references:

```powershell
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" import-gltf C:\art\prop.gltf --project C:\work\MyGame --name track_prop --json
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" import-gltf C:\art\prop_v2.gltf --project C:\work\MyGame --name track_prop --reimport --json
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" check --project C:\work\MyGame --json
```

`--reimport` preserves the root `gltf_import` GUID and existing child asset GUIDs; `check --json` validates the catalog, scene references, and component sidecars (`ok: true`, empty `missingSources`/`brokenReferences`/`componentDiagnostics`).

## 6. Recording & Verifying Deterministic Replays

```powershell
# Record sparse input events (atlantis.input_replay/1)
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" run --project C:\work\MyGame --record-replay replays\run.atlantis-replay.jsonl

# Replay on live Vulkan and capture frame timing metrics
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" test --project C:\work\MyGame `
  --replay replays\run.atlantis-replay.jsonl --timing-json out\run.timing.json --json
```

Because `OnFixedTick` runs at a fixed `60 Hz` step against `InputActionMap`, identical replays produce matching gameplay outcomes across headless tests (`ReplayRunner.RunHeadless`), live Vulkan runs, and published packages.

## 7. Publishing a Zero-SDK Standalone Package

Bundle cooked assets, validated sidecars, audio, shaders, `atlantis_runtime_capi.dll`, and the launcher executable into an atomic standalone directory:

```powershell
& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_project.exe" publish --project C:\work\MyGame --out C:\dist\MyGame-win-x64 --config Release
```

Add `--self-contained` to bundle the .NET runtime too. The output folder runs completely independently — with `ATLANTIS_SDK_ROOT` unset and no Atlantis SDK or project source directory on the machine:

```powershell
C:\dist\MyGame-win-x64\MyGame.exe
```
