<div align="right">📚 <a href="https://github.com/slmao/Atlantis/wiki"><strong>Wiki (English)</strong></a> &nbsp;·&nbsp; 🌐 <a href="https://github.com/slmao/Atlantis/wiki/Home-zh"><strong>中文文档</strong></a></div>

<div align="center">
  <img src="assets/branding/Atlantis_Banner.png" alt="Atlantis — An open-source 3D game engine built for AI agents to create, playtest, and iterate on games" width="960"/>
  <p><strong>An open-source 3D game engine built for AI agents to create, playtest, and iterate on games.</strong></p>
  <p>
    <img src="https://img.shields.io/badge/C%2B%2B-20-00599C?style=flat-square&logo=cplusplus&logoColor=white" alt="C++20"/>
    <img src="https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10"/>
    <img src="https://img.shields.io/badge/Graphics-Vulkan_RenderGraph-AC162C?style=flat-square&logo=vulkan&logoColor=white" alt="Vulkan RenderGraph"/>
    <img src="https://img.shields.io/badge/Platforms-Windows_%C2%B7_Android_%C2%B7_Linux-1F6FEB?style=flat-square" alt="Platforms"/>
    <a href="https://github.com/slmao/Atlantis/actions/workflows/linux-ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/slmao/Atlantis/linux-ci.yml?branch=main&style=flat-square&label=Linux%20CI" alt="Linux CI"/></a>
    <img src="https://img.shields.io/badge/Validation-VVL_%3D_0-238636?style=flat-square" alt="VVL=0"/>
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache_2.0-4C566A?style=flat-square" alt="Apache 2.0"/></a>
  </p>
  <p>
    <a href="#quick-start"><strong>🚀 Quick Start</strong></a> &nbsp;·&nbsp;
    <a href="https://github.com/slmao/Atlantis/wiki/Scene-Editor"><strong>🎬 Scene Editor</strong></a> &nbsp;·&nbsp;
    <a href="https://github.com/slmao/Atlantis/wiki/UI-Editor"><strong>🧩 UI Editor</strong></a> &nbsp;·&nbsp;
    <a href="https://github.com/slmao/Atlantis/wiki/VFX-Editor"><strong>✨ VFX Editor</strong></a> &nbsp;·&nbsp;
    <a href="https://github.com/slmao/Atlantis/wiki/Animation-Editor"><strong>🦴 Animation Editor</strong></a> &nbsp;·&nbsp;
    <a href="https://github.com/slmao/Atlantis/wiki/MCP-Server"><strong>🤖 MCP Server</strong></a>
  </p>
</div>

**Atlantis** is a modular, Vulkan-first 3D game and rendering engine combining a **C++20 RenderGraph HDR renderer**, a zero-NuGet **.NET 10 managed gameplay runtime** (`atlantis_runtime_capi`), an out-of-process **Avalonia Studio Editor Suite** (Scene, Material, UI, VFX & Animation), and machine-operable automation protocols (`atlantis.remote/1`, CLI, SDKs & MCP). See the [Project Blueprint](docs/project-blueprint.md) for the three-phase roadmap (`Phase 01` Complete 3D Engine → `Phase 02` AI Authoring & Playtest → `Phase 03` Interactive Generative World).

---

## Vulkan Rendering Showcase

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_exterior_corner.webp" alt="Amazon Bistro exterior corner overlook rendered live in Atlantis Vulkan Deferred" width="480"/><br/>
      <strong>Exterior — Corner Overlook</strong><br/>
      <sub>4-Cascade CSM · IBL v3 · Temporal GTAO &amp; TAA</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_exterior_arcade.webp" alt="Amazon Bistro sunlit terrace arcade rendered live in Atlantis Vulkan Deferred" width="480"/><br/>
      <strong>Exterior — Terrace Arcade</strong><br/>
      <sub>Full-Res Temporal GTAO · Multi-Bounce Temporal SSGI</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_interior_bar.webp" alt="Amazon Bistro interior bar rendered live in Atlantis Vulkan Deferred" width="480"/><br/>
      <strong>Interior — Bistro Bar</strong><br/>
      <sub>Multi-Light PBR · Physical Glass · HDR Bloom</sub>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_interior_dining.webp" alt="Amazon Bistro interior dining hall rendered live in Atlantis Vulkan Deferred" width="480"/><br/>
      <strong>Interior — Dining Hall</strong><br/>
      <sub>Contact AO · Transparency · 3D Look LUT Output</sub>
    </td>
  </tr>
</table>

<p align="center">
  <img src="docs/images/bistro/bistro_unity_comparison.webp" alt="Side-by-side comparison of Unity 6.3 LTS HDRP and Atlantis Vulkan Deferred on Exterior and Interior Bistro" width="960"/>
</p>
<p align="center">
  <sub>Live 1920×1080 equal-exposure (<code>dEV = 0</code>) renders of <a href="https://developer.nvidia.com/orca/amazon-lumberyard-bistro">Amazon Bistro</a> vs. Unity 6.3 LTS HDRP: 5-view mean MAE <code>7.30 / 255</code> (Interior <code>4.93 / 255</code>), live GTAO correlation <code>0.955–0.985</code>. See <a href="https://github.com/slmao/Atlantis/wiki/Rendering-Features">Rendering Features</a>.</sub>
</p>

---

## Avalonia Studio Editor Suite

`Atlantis.Editor.exe` is an out-of-process **.NET 10 Avalonia** desktop suite embedding the live Vulkan viewport over `atlantis.remote/1` — zero native engine linkage, zero editor-only backdoors, and four integrated standalone Studios:

<p align="center">
  <img src="https://raw.githubusercontent.com/wiki/slmao/Atlantis/images/scene-editor/scene_workspace_annotated.webp" alt="Atlantis Windows Scene Editor annotated workspace running Amazon Bistro on Vulkan Deferred" width="960"/>
</p>
<p align="center">
  <sub><strong>Scene Editor &amp; Material Studio</strong> — Embedded Vulkan viewport, Hierarchy folding, Gizmos &amp; axis scrubbing, 5-slot PBR Material Studio, GI/Post-Processing &amp; RenderDoc capture (<a href="https://github.com/slmao/Atlantis/wiki/Scene-Editor">Manual</a> · <a href="https://github.com/slmao/Atlantis/wiki/Scene-Editor-zh">中文手册</a>).</sub>
</p>

<table>
  <tr>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/wiki/slmao/Atlantis/images/scene-editor/demo_material_studio.webp" alt="Material Studio live PBR preview, 9 Quick Presets, and 5 Texture Map slots" width="460"/><br/>
      <strong>Material Studio (<code>--material</code>)</strong><br/>
      <sub>Live PBR preview · 9 presets · 5 texture slots · <a href="https://github.com/slmao/Atlantis/wiki/Scene-Editor#6-material-studio-textures--render-states">Guide</a></sub>
    </td>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/wiki/slmao/Atlantis/images/ui/demo_m71_part_drag.webp" alt="Studio UI Editor live component part drag and snap overrides" width="460"/><br/>
      <strong>UI Editor (<code>--ui</code>)</strong><br/>
      <sub>17 widgets · <code>0 B/f</code> · OFL CJK · Batch &amp; Review · <a href="https://github.com/slmao/Atlantis/wiki/UI-Editor">Manual</a></sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/wiki/slmao/Atlantis/images/vfx-editor/demo_vfx_playback_orbit.webp" alt="Studio VFX Editor 60 Hz deterministic Firework Burst playback and 3D orbit" width="460"/><br/>
      <strong>VFX Editor (<code>--vfx</code>)</strong><br/>
      <sub>60 Hz deterministic · 2D curves · Compare A/B · Audit · <a href="https://github.com/slmao/Atlantis/wiki/VFX-Editor">Manual</a></sub>
    </td>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/wiki/slmao/Atlantis/images/animation-editor/demo_anim_controller_sim.webp" alt="Studio Animation Editor Bezier State Graph and Live Pose PiP" width="460"/><br/>
      <strong>Animation Editor (<code>--anim</code>)</strong><br/>
      <sub>FK Clip timeline · 1D Blend · Masks/Sockets · Debug · <a href="https://github.com/slmao/Atlantis/wiki/Animation-Editor">Manual</a></sub>
    </td>
  </tr>
</table>

---

## Core Capabilities

<table>
  <tr>
    <td valign="top" width="50%">
      <strong>🔥 Vulkan RenderGraph HDR Pipeline</strong><br/>
      Shared windowed &amp; headless HDR pipeline (Forward + Windows Deferred): Burley/Smith-Joint GGX PBR (Clearcoat, Sheen, Anisotropy), IBL v3, 4-cascade CSM (<code>5×5</code> Tent PCF), Full-Res Temporal GTAO, Multi-Bounce Temporal SSGI, Perceptual Variance TAA, Far DoF, Planar Reflection, Physical Transparency, HDR Bloom, 3D Look LUTs, GPU Instancing, GPU Skeletal Skinning &amp; batched 2D <code>UiOverlayPass</code>.
    </td>
    <td valign="top" width="50%">
      <strong>⚡ .NET 10 Gameplay &amp; Zero-Alloc Subsystems</strong><br/>
      Local C11 ABI (<code>atlantis_runtime_capi</code> v1.23) hosting zero-NuGet <code>Atlantis.Engine</code> (<code>[AtlantisComponent]</code>, sparse-set ECS, Physics, Audio), declarative <strong>UI System</strong> (17 widgets, <code>0 B/f</code> 1,000-item virtual scroll), deterministic <strong>Animation V1/V1.1</strong> (1D Blend, Bone Masks, <code>0 B</code> pre-IBM Sockets, 1,000-crowd GPU SSBO), and <code>atlantis_project</code> zero-SDK Windows &amp; Android publishing.
    </td>
  </tr>
  <tr>
    <td valign="top" width="50%">
      <strong>🎨 Out-of-Process Multi-Studio Authoring</strong><br/>
      Import textured glTF assets, build scenes &amp; Prefabs, edit PBR materials/textures, craft responsive EN/zh-CN UIs, author 60 Hz VFX with Mobile budget audits, tune skeletal state machines, capture one-click RenderDoc frames (<kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd>), and Playtest directly without touching authoring undo history.
    </td>
    <td valign="top" width="50%">
      <strong>🤖 Uniform CLI, SDKs &amp; AI MCP Ecosystem</strong><br/>
      Standalone <code>atlantis</code> CLI, <code>Atlantis.Ui.Cli</code>, <code>Atlantis.Animation.Cli</code>, C++/C# SDKs, and <strong><code>atlantis-mcp</code></strong> (3D scene + closed 9-tool <code>ui.*</code> + 11-tool <code>anim.*</code> tiers) share the same single-writer fail-closed contracts, fatal Vulkan Validation Layers (<code>VVL = 0</code>), and hardware-profiled <code>--gate</code> performance checks.
    </td>
  </tr>
</table>

---

## Platform Support

| Platform | Status | Graphics, Tooling & Packaging |
|---|---|---|
| **Windows (`win-x64`)** | **Primary — Shipped** | Vulkan (`VK_KHR_win32_surface`), Forward + Deferred, full Avalonia Studio Suite, CLI, SDKs, MCP, zero-SDK standalone publish & `--gate`. |
| **Android (`arm64-v8a`)** | **Primary — Shipped** | Vulkan (`VK_KHR_android_surface`), Forward path, NDK AAudio, managed `Atlantis.Android` (`net10.0-android`) host & `atlantis_project publish --target android` APK. |
| **Linux (`linux-x64`)** | **Secondary — Shipped (Headless & CI)** | WSI-free offscreen Vulkan Forward/Deferred/Compute (`atlantis_runtime --headless`), `libatlantis_runtime_capi.so`, CLI/tools, `.NET 10` SDK, `Atlantis.Mcp`, `atlantis_linux_sdk_dist` & automated GitHub Actions CI (`ubuntu-24.04` + Mesa `lavapipe` + Fatal VVL; see [Linux Setup](docs/process/linux-wsl-setup.md)). |
| **iOS** | **Future — Not Started** | `Platform`/`RHI` boundaries preserved; MoltenVK vs. native Metal undecided; three-assembly C# split preserves `.NET for iOS` Mono AOT + Interpreter viability. |

---

## Quick Start

### Prerequisites (Windows)

- **CMake 3.24+**, **MSVC (C++20)** + Windows SDK, and the **[Vulkan SDK](https://vulkan.lunarg.com/)** (`VULKAN_SDK` set with `slangc` & `spirv-val`).
- **.NET 10 SDK** matching [global.json](global.json) (for the Windows Editor, C# gameplay runtime, SDKs & MCP).

### Build & Launch Runtime Showcase

```powershell
cmake -S . -B build
cmake --build build --config Release
.\build\src\runtime\Release\atlantis_runtime.exe --scene integrated_showcase_demo
```

### Build & Launch the Windows Studio Editor Suite

```powershell
cmake -S . -B build-editor -DATLANTIS_BUILD_EDITOR_APP=ON
cmake --build build-editor --config Release

# Scene Editor (for Bistro, run tools/content/fetch_bistro.ps1 first and pass --scene bistro --render-path deferred)
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe `
  --runtime .\build-editor\src\runtime\Release\atlantis_runtime.exe --scene integrated_showcase_demo

# Standalone Studios (no 3D runtime required)
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe --material .\assets\materials\showcase_marble_polished.material.txt
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe --ui .\examples\csharp\RpgInventory\assets\ui\inventory_screen.ui.json
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe --vfx .\examples\csharp\RuinsAdventure\assets\vfx\victory_fireworks.vfx.json
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe --anim --anim-demo --anim-tab controller
```

<details>
<summary><strong>More Workflows: Standalone C# Games (<code>atlantis_project</code>) &amp; Linux Headless Build</strong></summary>

<br/>

**Run a standalone C# 3D game project (zero CMake per game):**

```powershell
.\build-editor\csharp\Release\Atlantis.Editor\Atlantis.Editor.exe --project .\examples\csharp\RuinsAdventure
```

**Build & test Linux Headless (`ubuntu-24.04` + GCC 13 + Mesa `lavapipe`):**

```bash
cmake -S . -B build-linux -DCMAKE_BUILD_TYPE=Release
cmake --build build-linux --parallel
ctest --test-dir build-linux --output-on-failure
```

See [Getting Started](https://github.com/slmao/Atlantis/wiki/Getting-Started) and [Linux / WSL Setup](docs/process/linux-wsl-setup.md) for complete build flags and Android APK packaging.

</details>

---

## Documentation & Developer Resources

| Wiki Guides *(English & 中文)* | Authoritative Repository Docs |
| :--- | :--- |
| **[Wiki Home](https://github.com/slmao/Atlantis/wiki)** · **[中文首页](https://github.com/slmao/Atlantis/wiki/Home-zh)** | **[Repository Docs Index](docs/README.md)** · **[Project Blueprint](docs/project-blueprint.md)** |
| **[Getting Started](https://github.com/slmao/Atlantis/wiki/Getting-Started)** · **[Rendering Features](https://github.com/slmao/Atlantis/wiki/Rendering-Features)** | **[Engine Architecture](docs/architecture/engine_architecture.md)** · **[Source Modules](src/README.md)** |
| **[Scene Editor](https://github.com/slmao/Atlantis/wiki/Scene-Editor)** · **[UI Editor](https://github.com/slmao/Atlantis/wiki/UI-Editor)** · **[VFX Editor](https://github.com/slmao/Atlantis/wiki/VFX-Editor)** · **[Anim Editor](https://github.com/slmao/Atlantis/wiki/Animation-Editor)** | **[Remote Protocol](docs/architecture/remote_protocol.md)** · **[Examples](examples/README.md)** |
| **[UI System](https://github.com/slmao/Atlantis/wiki/UI-System)** · **[Animation System](https://github.com/slmao/Atlantis/wiki/Animation-System)** · **[RPG Sample](https://github.com/slmao/Atlantis/wiki/RPG-Inventory-Sample)** | **[Test Suites](tests/README.md)** · **[Performance Contract](docs/process/performance-contract.md)** |
| **[CLI Reference](https://github.com/slmao/Atlantis/wiki/Runtime-and-CLI-Reference)** · **[Remote & SDKs](https://github.com/slmao/Atlantis/wiki/Remote-Protocol-and-SDKs)** · **[MCP Server](https://github.com/slmao/Atlantis/wiki/MCP-Server)** | **[Spec Registry](docs/specs/README.md)** · **[ADRs](docs/adr/)** · **[Operating Rules (`AGENTS.md`)](AGENTS.md)** |

---

<div align="center">
  <sub>Licensed under the <a href="LICENSE">Apache License 2.0</a> · Archived V1 CLI &amp; asset reference: <a href="https://github.com/slmao/Atlantis/blob/2d55068940ba78a5cf160c5a78afce801d6f7e5c/README.md#register-a-new-static-mesh">v1 README</a></sub>
</div>
