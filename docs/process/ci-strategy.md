# CI Strategy

This document defines Atlantis's CI policy and current automation status across platforms. Adding new CI workflows or changing runner/dependency architecture still requires a reviewed Spec + Plan + ADR per [AGENTS.md](../../AGENTS.md).

> **Revised 2026-12-27 (Spec 0333 / ADR 0367):** Automated **Linux headless CI** (`.github/workflows/linux-ci.yml` + `tools/ci/linux/*.sh`) is now active on GitHub-hosted `ubuntu-24.04` runners (`GCC 13`, Ninja, `ccache`, pinned LunarG Vulkan SDK `1.4.357.0`, Mesa `lavapipe`, mandatory `ATLANTIS_VVL_FATAL=1`, `.NET 10` SDK, and Phase 1 `FetchContent` source caching). **Windows CI** (including hardware golden regression and Bistro performance gates) and **Android NDK CI** remain local/manual until their dedicated Specs are approved.

## Current CI Coverage

- **Linux (`ubuntu-24.04`, active — [Spec 0333](../specs/0333-linux-headless-ci-pipeline.md) / [ADR 0367](../adr/0367-linux-headless-ci-pipeline-and-fetchcontent-caching.md)):**
  - `classify` + `docs-hygiene`: fast doc-only PR path (`git diff --check`, `bash -n`, relative Markdown links) without unnecessary engine rebuilds.
  - `linux-debug-verify`: Debug GCC 13 `-Wall -Wextra -Werror` build, Tier 1 (`ctest -LE gpu`), and Tier 2 (`DISPLAY` unset, `ATLANTIS_VVL_FATAL=1`, `VVL = 0` on Mesa `lavapipe`: `vulkan_backend_gpu`, `runtime_gpu`, `runtime_capi`, live `--headless` CLI PNG self-replay + `--vfx-preview`, `image_regression *byte-identical*` 16/16, C# Engine live). Failure artifacts (`LastTest.log`, diagnostic PNGs) upload automatically (`retention-days: 7`).
  - `linux-release-sdk`: Release `atlantis_linux_sdk_dist` + `atlantis_mcp` + Tier 3 relocated SDK `atlantis_doctor`, `RuinsAdventure` / `TimedRacing` deterministic replays, and zero-SDK published execution (`VVL = 0`).
  - `linux-ci-gate`: single aggregator status check suitable as a required check on `main` once branch protection is configured (human action, see [git-workflow.md](git-workflow.md)).
- **Windows & Android (local/manual until dedicated CI Specs):**
  - Windowed rendering, hardware-GPU `tests/image_regression/` golden comparisons ([testing-strategy.md](testing-strategy.md#golden-images)), Bistro performance gates, `Atlantis.Editor`, `atlantis_windows_sdk_dist`, and Android `arm64-v8a` builds remain locally verified per PR.

## Phase 1 Dependency Strategy (Decided — ADR 0367 D2)

- Native C++ third-party dependencies remain managed via Atlantis's pinned CMake `FetchContent` modules (`cmake/Atlantis*.cmake`) with `FETCHCONTENT_BASE_DIR` cached in CI by hash of `cmake/Atlantis*.cmake` — no vcpkg, Conan, or git submodules in Phase 1.
- Managed `.NET 10` dependencies remain governed by `global.json`, zero-NuGet SDK rules, and `packages.lock.json` allow-lists.

## Open Questions for Future CI Specs

- **Windows CI & GPU access:** GitHub `windows-latest` build/unit/SDK CI vs. self-hosted real-GPU Windows runner for hardware golden comparisons and Bistro performance gates; MSVC vs. Clang-cl matrix.
- **Android CI:** Linux-hosted Android NDK `arm64-v8a` cross-compilation (`atlantis_runtime_host` + `atlantis_runtime_capi` + APK build) vs. emulator/device runs.
- **Linux Clang & Static Analysis:** Adding a secondary Linux Clang build job and optional `clang-format` / `clang-tidy` enforcement.

## Not yet in scope

GPU-driven rendering, neural rendering/shading, 3D Gaussian Splatting, and world-model workloads remain future phases and must not shape Phase 1 CI ahead of their own Specs.
