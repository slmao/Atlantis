# Atlantis

<p align="center">
  <img src="assets/branding/Atlantis_Logo.png" alt="Atlantis logo" width="240"/>
</p>

Atlantis is a C++20 real-time rendering engine for Windows and Android. Its Windows scene editor lets you import textured glTF assets, assemble scenes, adjust lighting and materials, and playtest the result.

**[Documentation Wiki](https://github.com/slmao/Atlantis/wiki)** · **[Rendering Features](https://github.com/slmao/Atlantis/wiki/Rendering-Features)** · **[Windows Editor Guide](https://github.com/slmao/Atlantis/wiki/Windows-Editor)** · [Build on Windows](#build-on-windows) · [Repository Docs](docs/README.md)

## Rendering Showcase

<table>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_exterior_corner.webp" alt="Amazon Bistro exterior corner overlook rendered live in Atlantis Vulkan Deferred" width="490"/><br/>
      <em><strong>Exterior — Corner Overlook</strong> (4-Cascade CSM, IBL v3, Temporal GTAO &amp; TAA)</em>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_exterior_arcade.webp" alt="Amazon Bistro sunlit terrace arcade rendered live in Atlantis Vulkan Deferred" width="490"/><br/>
      <em><strong>Exterior — Terrace Arcade</strong> (Full-Res Temporal GTAO &amp; Multi-Bounce SSGI)</em>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_interior_bar.webp" alt="Amazon Bistro interior bar rendered live in Atlantis Vulkan Deferred" width="490"/><br/>
      <em><strong>Interior — Bistro Bar</strong> (Multi-Light PBR, Physical Glass &amp; HDR Bloom)</em>
    </td>
    <td align="center" width="50%">
      <img src="docs/images/bistro/bistro_interior_dining.webp" alt="Amazon Bistro interior dining hall rendered live in Atlantis Vulkan Deferred" width="490"/><br/>
      <em><strong>Interior — Dining Hall</strong> (Contact AO, Transparency &amp; 3D Look LUT Output)</em>
    </td>
  </tr>
</table>

<p align="center"><em>Live 1920×1080 renders of the <a href="https://developer.nvidia.com/orca/amazon-lumberyard-bistro">Amazon Bistro</a> reference scene on Atlantis's Vulkan Deferred pipeline.</em></p>

<p align="center">
  <img src="docs/images/bistro/bistro_unity_comparison.webp" alt="Side-by-side comparison of Unity 6.3 LTS HDRP and Atlantis Vulkan Deferred on Exterior and Interior Bistro" width="1000"/>
</p>

<p align="center"><em>Equal-exposure live captures (<code>dEV = 0</code>) against Unity 6.3 LTS HDRP: 5-view mean MAE <code>7.30 / 255</code> (Interior mean <code>4.93 / 255</code>) and live GTAO correlation <code>0.955–0.985</code>. See <a href="https://github.com/slmao/Atlantis/wiki/Rendering-Features">Rendering Features</a> for the full gallery.</em></p>

## Windows Editor

<p align="center">
  <img src="docs/images/editor_workspace.png" alt="Atlantis Windows Editor showing the Amazon Bistro scene with the blue Vespa selected" width="1000"/>
</p>

<p align="center"><em>Out-of-process Windows Scene Editor featuring the embedded Vulkan viewport, Hierarchy, Inspector, and live authoring workflow.</em></p>

## What you can do

- **Render scenes** with Vulkan and a shared RenderGraph for windowed and headless output. The renderer supports Burley/Smith-Joint GGX PBR, IBL v3, 4-cascade CSM (`5×5` Tent PCF), Full-Res Temporal GTAO, Multi-Bounce Temporal SSGI, Perceptual Variance TAA, physical transparency, fog, HDR bloom, 3D Look LUTs, GPU instancing, and GPU skeletal skinning.
- **Author content** in the Windows Scene & UI Editors. Place meshes and Prefabs, edit lights, materials, post-processing, and declarative UI layouts, switch between saved scenes, and walk through the applied scene in first person.
- **Automate the Runtime** through the CLI, C++ and C# SDKs, or MCP. These clients share scene and asset operations. See the [remote protocol](docs/architecture/remote_protocol.md) and [examples](examples/README.md).

## Build on Windows

Install CMake 3.24 or later, an MSVC C++20 toolchain, the Windows SDK and the [Vulkan SDK](https://vulkan.lunarg.com/). For the Editor, also install the .NET SDK specified in [global.json](global.json).

Run these commands in PowerShell from the repository root to launch the bundled showcase.

```powershell
cmake -S . -B build
cmake --build build --config Debug
.\build\src\runtime\Debug\atlantis_runtime.exe --scene integrated_showcase_demo
```

For the **Windows Editor**, follow the [build and launch instructions](https://github.com/slmao/Atlantis/wiki/Windows-Editor#2-building--launching), including the `ATLANTIS_BUILD_EDITOR_APP=ON` option. For **Bistro**, run `tools/content/fetch_bistro.ps1`, reconfigure and rebuild, then launch with `--scene bistro`.

## Developer resources

- [Documentation Wiki](https://github.com/slmao/Atlantis/wiki) (engine architecture, rendering features, Windows Editor, CLI, Remote Protocol, SDKs, MCP, and performance gates)
- [Architecture overview](docs/architecture/engine_architecture.md) and [source modules](src/README.md)
- [Test suites and commands](tests/README.md) and [performance gates](docs/process/performance-contract.md)
- [Specification status](docs/specs/README.md), [architecture decisions](docs/adr/) and [contribution workflow](AGENTS.md)
- [V1 CLI and asset workflow examples](https://github.com/slmao/Atlantis/blob/2d55068940ba78a5cf160c5a78afce801d6f7e5c/README.md#register-a-new-static-mesh) (archived reference)

Licensed under the [Apache License 2.0](LICENSE).
