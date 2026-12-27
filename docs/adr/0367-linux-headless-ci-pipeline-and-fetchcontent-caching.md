# ADR 0367: Linux Headless CI Execution Model & Phase 1 FetchContent Caching Policy

- **Status:** Accepted
- **Date:** 2026-12-27
- **Deciders:** slmao (human reviewer), AI Agent (proposer)
- **Acceptance:** Accepted by human reviewer (2026-12-27, joint Spec 0333 + Plan 0333 + ADR 0367 review)
- **Related Spec:** [Spec 0333](../specs/0333-linux-headless-ci-pipeline.md)

Record one decision and its rationale. Follow the
[ADR lifecycle](README.md); keep approval discussion and execution evidence in
PRs. After acceptance, a changed decision requires a new superseding ADR.

## Context

With Stage 1 Linux headless support merged ([Spec 0327](../specs/0327-linux-headless-platform-and-ai-ecosystem.md) / [ADR 0361](0361-linux-headless-platform-policy-and-wsi-free-runtime.md)), Atlantis can build and test all native libraries, Slang shaders, offscreen Forward/Deferred/Compute Vulkan paths, C ABI v1.26, `.NET 10` SDK / `Atlantis.Mcp`, and `atlantis_linux_sdk_dist` on Ubuntu 24.04 without a display server.

[docs/process/ci-strategy.md](../process/ci-strategy.md) requires explicit architectural decisions before introducing `.github/workflows/*.yml`, specifically on:
1. CI runner, compiler, and software Vulkan execution model.
2. Phase 1 third-party dependency management and CI caching strategy.
3. Workflow topology that respects `AGENTS.md`'s doc-only PR rule while supporting GitHub required status checks.

Atlantis is a public GitHub repository (free standard `ubuntu-24.04` runners: 4 vCPU, 16 GB RAM, ~14 GB free root SSD) and already declares all six native C++ third-party dependencies (`Catch2`, `cgltf`, `Dear ImGui`, `stb`, `bc7enc_rdo`, `astc-encoder`, plus opt-in `Tracy`) via pinned CMake `FetchContent` modules under `cmake/Atlantis*.cmake`.

## Decision

1. **D1 — GitHub-Hosted `ubuntu-24.04` + GCC 13 + Mesa `lavapipe` + Fatal VVL:**
   - Linux CI runs on GitHub-hosted `ubuntu-24.04` (`x86_64`) with Ubuntu's system GCC 13 (`-Wall -Wextra -Werror`, C++20), Ninja, `ccache`, `mesa-vulkan-drivers` (`lavapipe`, `DISPLAY`/`WAYLAND_DISPLAY` unset), `.NET 10` SDK installed via `actions/setup-dotnet@v4` from `global.json`, and a SHA-256-verified minimal extraction of pinned LunarG Vulkan SDK `1.4.357.0` (`slangc`, `spirv-val`, `libslang*`, `VK_LAYER_KHRONOS_validation`, headers; ~457 MB uncompressed) cached via `actions/cache@v4`.
   - All GPU, C ABI, CLI/VFX capture, C# Engine live, and Tier 3 replay tests run under mandatory `ATLANTIS_VVL_FATAL=1` (`VVL = 0`). Image regression in Linux CI gates on deterministic self-replay parity (`*byte-identical*` 16/16 + live CLI PNG SHA-256 parity) and uploads diagnostic artifacts on failure; Windows hardware goldens remain untouched ([ADR 0361](0361-linux-headless-platform-policy-and-wsi-free-runtime.md) D6).

2. **D2 — Phase 1 Dependency Strategy: Pinned CMake `FetchContent` + `FETCHCONTENT_BASE_DIR` Caching:**
   - Atlantis retains its existing pinned `cmake/Atlantis*.cmake` `FetchContent` modules for Phase 1 without introducing vcpkg, Conan, or git submodules.
   - CI passes `-DFETCHCONTENT_BASE_DIR=<cache-dir>` and caches `<cache-dir>` via `actions/cache@v4` keyed by `hashFiles('cmake/Atlantis*.cmake')`, preventing repeated upstream archive downloads and eliminating transient GitHub tarball flakiness on warm runs.
   - `.NET` dependencies remain strictly governed by `global.json`, zero-NuGet rules for SDK/Engine/Gameplay, and `packages.lock.json` allow-lists for `Atlantis.Mcp`, cached via `actions/setup-dotnet@v4`.

3. **D3 — Parallel Split Jobs + Shared `tools/ci/linux/` Scripts + Single Required Gate (`linux-ci-gate`):**
   - `.github/workflows/linux-ci.yml` runs `classify` -> `docs-hygiene` (always) plus parallel `linux-debug-verify` (Debug + Tier 1 + Tier 2) and `linux-release-sdk` (Release `atlantis_linux_sdk_dist` + `atlantis_mcp` + Tier 3, skipped on docs-only PRs) -> `linux-ci-gate` (single stable check for GitHub Branch Protection).
   - Workflow steps delegate build/test logic to versioned scripts under `tools/ci/linux/` so WSL2 Ubuntu 24.04 developers execute the exact same verification commands as CI.
   - Workflow uses `permissions: contents: read`, PR concurrency cancellation, and failure-only artifact uploads (`retention-days: 7`).

## Consequences

### Positive

- First automated PR and `main` regression gate for C++20, Slang shaders, Vulkan Validation Layers (`VVL = 0`), C ABI v1.26, `.NET 10` SDK / `Atlantis.Mcp`, and relocated Linux SDK distribution at `$0` infrastructure cost.
- Separate Debug and Release jobs halve PR wall-clock time and stay well within `ubuntu-24.04`'s root SSD budget.
- Zero new package managers or container-registry maintenance; local WSL2 and GitHub Actions share one script layer.
- Docs-only PRs complete in `< 30 s` without blocking future branch protection on `linux-ci-gate`.

### Negative / Trade-offs

- Does not yet gate Windows-only code (`windows_platform.cpp`, `Atlantis.Editor`, Windows hardware goldens, Bistro performance gate) or Android NDK cross-compilation; those require follow-up Windows and Android CI Specs.
- Mesa `lavapipe` catches Vulkan spec/VVL/logic/determinism regressions but cannot validate discrete-GPU performance or Windows hardware golden pixel exactness.
- Upgrading the pinned LunarG Vulkan SDK requires updating the version and SHA-256 in `tools/ci/linux/install_vulkan_sdk.sh` and the workflow cache key.

## Alternatives Considered

- **Pre-built GHCR Docker container image:** Faster cold starts, but requires maintaining a `Dockerfile`, container-publish workflow, GHCR permissions/retention, and two-step updates whenever toolchain versions bump. Caching the 457 MB minimal Vulkan SDK subset + `FETCHCONTENT_BASE_DIR` + `ccache` on stock `ubuntu-24.04` achieves near-identical warm speed with zero registry maintenance.
- **LunarG Ubuntu `noble` apt repository:** Convenient, but automatically floats `slangc` / `VK_LAYER_KHRONOS_validation` versions on upstream releases, risking unannounced CI breaks across unrelated PRs. A SHA-256-pinned tarball matches Atlantis's deterministic toolchain policy.
- **Migrating to vcpkg or Conan:** Adds manifest/bootstrap complexity and duplicates work already solved cleanly by six pinned `FetchContent` modules; unnecessary in Phase 1.
- **Workflow-level `paths-ignore` for docs-only PRs:** Causes GitHub Branch Protection required checks to remain permanently "Expected / Pending" on doc-only PRs. Using `classify` + `linux-ci-gate` skips heavy builds while still reporting a clean green status.
