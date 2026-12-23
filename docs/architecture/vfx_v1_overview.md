# Atlantis VFX V1 Architecture & Authoring Overview (Stages F0–F6)

This document summarizes the completed **Atlantis VFX V1** subsystem delivered across **Specs 0291, 0292, 0293, 0294, 0295, and 0296** (**ADRs 0327, 0328, 0329, 0330, 0331, and 0332**).

## 1. End-to-End Architecture

```mermaid
flowchart LR
    Src["*.vfx.json (atlantis.vfx/1)"] --> Cooker["C++ asset_cooker / C# VfxBinaryCompiler"]
    Cooker --> Avfx[".avfx v5 Binary (SHA-256 identical)"]
    Avfx --> Host["Runtime VfxHost + VfxEvaluator (60 Hz fixed-step)"]
    Catalog["AssetCatalog (StaticMesh / Textures)"] --> Host
    Host --> Blend["RenderGraph drawBlends (Hard Sprites, Ribbons, 3D Meshes)"]
    Host --> Soft["RenderGraph vfx_soft_particles (Depth Soft Fade)"]
    Host --> GpuSim["RenderGraph vfx_gpu_indirect_reset -> vfx_gpu_sim -> vfx_gpu_particles"]
    Editor["Avalonia VfxEditorWindow / CLI / MCP"] -->|"Atomic hot-reload .avfx"| Host
```

## 2. Module Ownership & Boundaries

| Module | Responsibilities | Key Constraints |
| --- | --- | --- |
| **Atlantis Asset System** | `.avfx` v5 codec (backward-compatible v1–v5), `.vfx.json` parser, `cookVfx` / `loadVfxProgram`, validation rules | Depends on `Atlantis::Core` only; zero RHI/Renderer/World deps |
| **Atlantis RHI & Vulkan Backend** | `VertexStorageRead`, `IndirectArgumentRead`, `BufferPurpose::IndirectStorage`, `drawIndexedIndirect` | Backend-agnostic RHI; Vulkan-only Phase 1; `VVL=0` |
| **Atlantis Renderer** | `vfx_particles` (hard/soft/ribbon/3D mesh/GPU compute indirect passes) integrated cleanly into RenderGraph | Mandatory RenderGraph path; 0 B / 0 passes when unused |
| **Atlantis Runtime** | `VfxEvaluator` (deterministic 60 Hz CPU sim + O(1) GPU offload tracker), `VfxHost` (lazy GPU pools, custom StaticMesh cache, `reloadProgramAvfx`), C ABI v1.19, executable-private `--vfx-preview` live hot-reload | `atlantis_runtime_host` remains CLI-free; automatic CPU fallback on non-compute/headless targets |
| **Atlantis C# Authoring / CLI / Editor / MCP** | `VfxDocument`, `VfxBinaryCompiler` (byte-exact v5 parity), `VfxCpuSimulator`, `VfxAuthoringSession` (transactions, AI lock/scope, selective undo, curve/gradient/mesh edits), `VfxBatchVerifier` & `VfxReleaseAuditor`, `VfxEditorWindow` (A/B compare, 2D curve canvas, multi-stop RGBA gradient, catalog StaticMesh picker, auto hot-reload) | Zero new NuGet packages; closed 8-tool MCP `vfx.*` surface |

## 3. Feature Matrix (F0–F6)

- **Binary & Authoring Format:** `.avfx` v5 (C++ and C# produce identical SHA-256 bytes across all 7 catalog VFX assets); canonical `.vfx.json` (`atlantis.vfx/1`) with lossless v1–v4 decode compatibility.
- **Simulation (CPU Deterministic):** Fixed 60 Hz stepping, stateless scrub-to-tick parity, inter-emitter RNG isolation, Sub-Emitters (`OnBirth`, `OnDeath`, `OnCollision`, acyclic DAG max depth 2), divergence-free 3D curl turbulence, vortex swirl/pull, analytic plane `Bounce`/`Kill` collision, entity-attached transforms with auto-drain on entity destroy.
- **Simulation (GPU Compute + Indirect Draw):** RenderGraph-native `vfx_gpu_sim.comp.slang` (up to 65,536 slots per emitter) with GPU curl/vortex/plane/4-tap screen-space depth-buffer collision, atomic `InterlockedAdd` alive-list compaction, and `vkCmdDrawIndexedIndirect` drawing exact live counts with zero CPU readback.
- **Rendering & Scene Integration:** Two-pointer back-to-front transparent merging with scene glass on both Forward and Deferred paths; depth-soft particles & ribbons; flipbook frame cross-fade; hardware-instanced 3D procedural (`Cube`, `Octahedron`, `Shard`, `Ring`) and catalog `StaticMesh` particles; shared binding-free SH ambient + directional + 64 local point lights + height fog (`shaders/vfx_common/vfx_lighting.slang`).
- **Co-Authoring & Release Gates:** Transactional human/AI co-editing with locks, budgets, selective undo, interactive curve & multi-stop gradient editing, catalog mesh picker, atomic live `.avfx` hot-reload, `Atlantis.Vfx.Cli batch-verify` & `release-audit`, and dedicated GPU image regression tests.

## 4. Official Catalog VFX Assets (`assets/vfx/`)

1. `impact_metal.vfx.json` — Reference burst flash, stretched sparks, and smoke (Table 8.1 determinism baseline).
2. `ribbon_trail.vfx.json` — Motion-sampled soft ribbon/trail strip.
3. `firework_burst.vfx.json` — Rising shell triggering `OnDeath` sub-emitter sparks and lit/fogged smoke puffs.
4. `arcane_vortex.vfx.json` — Curl turbulence + vortex swirl driving stretched embers and 3D Octahedron/Ring mesh particles.
5. `debris_shatter.vfx.json` — Bouncing 3D shard meshes triggering `OnCollision` sparks and dust puffs.
6. `gpu_ember_storm.vfx.json` — 4,096-slot GPU Compute ember storm with screen-space depth collision + CPU lit ash haze.
7. `custom_mesh_barrage.vfx.json` — Catalog `StaticMesh` (`pbr_dimpled_sphere`) bouncing lit particles + glint sparks.

## 5. Key Commands

```powershell
# Compile .vfx.json -> .avfx v5
dotnet Atlantis.Vfx.Cli.dll compile --file assets/vfx/gpu_ember_storm.vfx.json --out out.avfx

# Batch-verify all VFX assets (compile + simulate + overdraw/tier budget audit)
dotnet Atlantis.Vfx.Cli.dll batch-verify --dir assets/vfx

# Full V1 release audit (compile + catalog GUID resolution + 2-run deterministic hash + budgets)
dotnet Atlantis.Vfx.Cli.dll release-audit --dir assets/vfx --catalog assets/asset_catalog.txt

# Live Vulkan preview with automatic file-watch hot-reload (or deterministic PNG capture)
atlantis_runtime.exe --vfx-preview gpu_ember_storm.avfx
atlantis_runtime.exe --vfx-preview gpu_ember_storm.avfx --vfx-capture-dir captures --vfx-ticks 0,24,48
```
