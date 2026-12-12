# Atlantis

<p align="center">
  <img src="assets/branding/Atlantis_Logo.png" alt="Atlantis logo" width="240"/>
</p>

Atlantis is a C++20 real-time rendering engine for Windows and Android. Its Windows scene editor lets you import textured glTF assets, assemble scenes, adjust lighting and materials, and playtest the result.

**[Documentation Wiki](https://github.com/slmao/Atlantis/wiki)** · **[Editor V1 User Guide](docs/editor/index.html)** · [Build on Windows](#build-on-windows) · [Repository Docs](docs/README.md)

To read the illustrated manual offline, open `docs/editor/index.html` in a browser after cloning the repository.

<p align="center">
  <img src="docs/images/editor_workspace.png" alt="Atlantis Windows Editor showing the Amazon Bistro scene with the blue Vespa selected" width="1000"/>
</p>

<p align="center"><em>Windows Editor featuring the <a href="https://developer.nvidia.com/orca/amazon-lumberyard-bistro">Amazon Bistro</a> reference scene rendered with Vulkan Deferred.</em></p>

## What you can do

- **Render scenes** with Vulkan and a shared RenderGraph for windowed and headless output. The renderer supports metallic–roughness PBR, image-based lighting, directional shadows, transparency, fog, bloom and tone mapping.
- **Author content** in the Windows Editor. Place meshes and Prefabs, edit lights and materials, switch between saved scenes, and walk through the applied scene in first person.
- **Automate the Runtime** through the CLI, C++ and C# SDKs, or MCP. These clients share scene and asset operations. See the [remote protocol](docs/architecture/remote_protocol.md) and [examples](examples/README.md).

## Build on Windows

Install CMake 3.24 or later, an MSVC C++20 toolchain, the Windows SDK and the [Vulkan SDK](https://vulkan.lunarg.com/). For the Editor, also install the .NET SDK specified in [global.json](global.json).

Run these commands in PowerShell from the repository root to launch the bundled showcase.

```powershell
cmake -S . -B build
cmake --build build --config Debug
.\build\src\runtime\Debug\atlantis_runtime.exe --scene integrated_showcase_demo
```

For the **Windows Editor**, follow the [build and launch instructions](docs/editor/index.html#launch), including the `ATLANTIS_BUILD_EDITOR_APP=ON` option. For **Bistro**, run `tools/content/fetch_bistro.ps1`, reconfigure and rebuild, then launch with `--scene bistro`.

## Developer resources

- [Documentation Wiki](https://github.com/slmao/Atlantis/wiki) (engine architecture, rendering features, Windows Editor, CLI, Remote Protocol, SDKs, MCP, and performance gates)
- [Architecture overview](docs/architecture/engine_architecture.md) and [source modules](src/README.md)
- [Test suites and commands](tests/README.md) and [performance gates](docs/process/performance-contract.md)
- [Specification status](docs/specs/README.md), [architecture decisions](docs/adr/) and [contribution workflow](AGENTS.md)
- [V1 CLI and asset workflow examples](https://github.com/slmao/Atlantis/blob/2d55068940ba78a5cf160c5a78afce801d6f7e5c/README.md#register-a-new-static-mesh) (archived reference)

Licensed under the [Apache License 2.0](LICENSE).
