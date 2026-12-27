# Linux & WSL2 Ubuntu 24.04 Setup Guide (Stage 1 Headless)

This guide covers setting up an **Ubuntu 24.04 LTS (`x86_64`)** environment — either native Linux or **WSL2 on Windows 10/11** — to build and verify Atlantis Stage 1 Linux Headless & AI Ecosystem targets ([Spec 0327](../specs/0327-linux-headless-platform-and-ai-ecosystem.md) / [ADR 0361](../adr/0361-linux-headless-platform-policy-and-wsi-free-runtime.md)).

## 1. Enabling WSL2 Ubuntu 24.04 on Windows 10 / 11

Run in an **Administrator PowerShell**:

```powershell
dism.exe /online /enable-feature /featurename:Microsoft-Windows-Subsystem-Linux /all /norestart
dism.exe /online /enable-feature /featurename:VirtualMachinePlatform /all /norestart
```

Reboot Windows, then install Ubuntu 24.04 under WSL2:

```powershell
wsl --set-default-version 2
wsl --install -d Ubuntu-24.04
```

> **Note for Windows 10 (e.g., Build 19045):** WSLg is Windows 11 only, which does **not** affect Stage 1 Linux builds. All headless tests, offscreen Vulkan renders, MCP sessions, and replays run with `DISPLAY` / `WAYLAND_DISPLAY` unset using Mesa `lavapipe`.

> **Filesystem recommendation:** Clone or place the CMake build tree on Linux ext4 (e.g., `~/work/Atlantis` or `-B ~/build/atlantis-linux`) rather than `/mnt/d/...` for much faster builds and exact POSIX symlink/inode semantics (`project_assets_scan.h` tests).

## 2. Installing Ubuntu 24.04 Dependencies

Inside Ubuntu 24.04:

```bash
sudo apt-get update
sudo apt-get install -y \
  build-essential g++ clang cmake ninja-build git curl ca-certificates pkg-config \
  libvulkan-dev vulkan-tools vulkan-validationlayers mesa-vulkan-drivers
```

### Vulkan SDK (`slangc` + `spirv-val` + `VK_LAYER_KHRONOS_validation`)

Install the LunarG Vulkan SDK (`>= 1.3.296.0`, which bundles `slangc` and `spirv-val`) for Ubuntu 24.04 (`noble`) from LunarG's official repository or tarball, then export `VULKAN_SDK` in `~/.bashrc`:

```bash
# Example for tarball install extracted to ~/vulkan-sdk/<version>/x86_64:
export VULKAN_SDK="$HOME/vulkan-sdk/<version>/x86_64"
export PATH="$VULKAN_SDK/bin:$PATH"
export VK_LAYER_PATH="$VULKAN_SDK/share/vulkan/explicit_layer.d"
```

Verify tools and Mesa `lavapipe` software Vulkan:

```bash
slangc -v
spirv-val --version
vulkaninfo --summary
```

### .NET 10 SDK (`10.0.1xx`, matching `global.json`)

Install the `.NET 10.0.1xx` SDK at or above the version pinned in [global.json](../../global.json) (e.g., via Microsoft's official `dotnet-install.sh` or Ubuntu packages):

```bash
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
bash /tmp/dotnet-install.sh --channel 10.0 --install-dir "$HOME/.dotnet"
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"
dotnet --list-sdks
```

## 3. Configure, Build & Test

### Debug (with Fatal Vulkan Validation Layers)

```bash
cmake -S /path/to/Atlantis -B ~/build/atlantis-linux-debug -G Ninja \
  -DCMAKE_BUILD_TYPE=Debug \
  -DATLANTIS_REQUIRE_CSHARP=ON \
  -DATLANTIS_BUILD_MCP=ON
cmake --build ~/build/atlantis-linux-debug -j

# Tier 1: GPU-free unit, boundary, shader, tools, C#, and MCP tests
ctest --test-dir ~/build/atlantis-linux-debug --output-on-failure -LE gpu

# Tier 2: Headless Vulkan + Fatal VVL (no DISPLAY required)
env -u DISPLAY -u WAYLAND_DISPLAY ATLANTIS_VVL_FATAL=1 \
  ctest --test-dir ~/build/atlantis-linux-debug --output-on-failure -L gpu
```

### Release & Linux SDK Distribution

```bash
cmake -S /path/to/Atlantis -B ~/build/atlantis-linux-release -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DATLANTIS_REQUIRE_CSHARP=ON \
  -DATLANTIS_BUILD_MCP=ON
cmake --build ~/build/atlantis-linux-release --target atlantis_linux_sdk_dist -j

# Tier 3: Verify staged Linux SDK with atlantis_doctor
~/build/atlantis-linux-release/dist/atlantis-sdk-linux-x64/bin/atlantis_doctor
```

## 4. Running the Exact Linux CI Scripts Locally

GitHub Actions (`.github/workflows/linux-ci.yml`, [Spec 0333](../specs/0333-linux-headless-ci-pipeline.md)) executes the shared scripts under `tools/ci/linux/`, which can be invoked directly on local Ubuntu 24.04 / WSL2:

```bash
# Install pinned minimal Vulkan SDK subset (optional; skips if already cached)
bash tools/ci/linux/install_vulkan_sdk.sh "$HOME/vulkan-sdk"

# Run the exact CI Tier 1, Tier 2 (Fatal VVL on lavapipe), and Tier 3 checks
bash tools/ci/linux/run_tier1.sh ~/build/atlantis-linux-debug
bash tools/ci/linux/run_tier2.sh ~/build/atlantis-linux-debug
bash tools/ci/linux/run_tier3.sh ~/build/atlantis-linux-release
```
