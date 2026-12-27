#!/usr/bin/env bash
set -euo pipefail

# Installs or reuses the pinned minimal LunarG Vulkan SDK subset for Linux CI (Spec 0333 / ADR 0367 D1).
SDK_VER="1.4.357.0"
SDK_SHA256="0f09bf6a0625e346bf004be70b92907e934a4c76606b323441b2baf3a5a0e66d"
SDK_URL="https://sdk.lunarg.com/sdk/download/${SDK_VER}/linux/vulkansdk-linux-x86_64-${SDK_VER}.tar.xz"

INSTALL_ROOT="${1:-${VULKAN_SDK_CACHE_DIR:-$HOME/.cache/atlantis-vulkansdk}}"
SDK_X64="${INSTALL_ROOT}/${SDK_VER}/x86_64"

is_sdk_ready() {
  [[ -x "${SDK_X64}/bin/slangc" ]] &&
    [[ -x "${SDK_X64}/bin/spirv-val" ]] &&
    [[ -f "${SDK_X64}/lib/libVkLayer_khronos_validation.so" ]] &&
    [[ -f "${SDK_X64}/share/vulkan/explicit_layer.d/VkLayer_khronos_validation.json" ]] &&
    [[ -f "${SDK_X64}/include/vulkan/vulkan.h" ]]
}

if is_sdk_ready; then
  echo "Vulkan SDK ${SDK_VER} minimal subset already cached at ${SDK_X64}"
else
  mkdir -p "${INSTALL_ROOT}"
  TMP_ARCHIVE="$(mktemp "${TMPDIR:-/tmp}/vulkansdk-${SDK_VER}.XXXXXX.tar.xz")"
  trap 'rm -f "${TMP_ARCHIVE}"' EXIT

  echo "Downloading LunarG Vulkan SDK ${SDK_VER}..."
  curl -fsSL --retry 4 --retry-delay 5 "${SDK_URL}" -o "${TMP_ARCHIVE}"
  echo "${SDK_SHA256}  ${TMP_ARCHIVE}" | sha256sum -c -

  echo "Extracting minimal Vulkan SDK ${SDK_VER} subset to ${INSTALL_ROOT}..."
  rm -rf "${INSTALL_ROOT:?}/${SDK_VER}"
  tar -xf "${TMP_ARCHIVE}" -C "${INSTALL_ROOT}" --wildcards \
    "${SDK_VER}/x86_64/bin/slangc" \
    "${SDK_VER}/x86_64/bin/spirv-val" \
    "${SDK_VER}/x86_64/lib/libslang*" \
    "${SDK_VER}/x86_64/lib/libVkLayer_khronos_validation.so" \
    "${SDK_VER}/x86_64/share/vulkan/explicit_layer.d/VkLayer_khronos_validation.json" \
    "${SDK_VER}/x86_64/include/vulkan" \
    "${SDK_VER}/x86_64/include/vk_video"

  rm -f "${TMP_ARCHIVE}"
  trap - EXIT
  is_sdk_ready || { echo "ERROR: extracted Vulkan SDK subset is incomplete at ${SDK_X64}" >&2; exit 1; }
fi

export VULKAN_SDK="${SDK_X64}"
export PATH="${SDK_X64}/bin:${PATH}"
export LD_LIBRARY_PATH="${SDK_X64}/lib${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}"
export VK_ADD_LAYER_PATH="${SDK_X64}/share/vulkan/explicit_layer.d"

if [[ -n "${GITHUB_ENV:-}" ]]; then
  {
    echo "VULKAN_SDK=${VULKAN_SDK}"
    echo "VK_ADD_LAYER_PATH=${VK_ADD_LAYER_PATH}"
    echo "LD_LIBRARY_PATH=${LD_LIBRARY_PATH}"
  } >> "${GITHUB_ENV}"
fi
if [[ -n "${GITHUB_PATH:-}" ]]; then
  echo "${SDK_X64}/bin" >> "${GITHUB_PATH}"
fi

echo "Vulkan SDK ready: ${VULKAN_SDK}"
slangc -v 2>&1 | head -n 2
spirv-val --version | head -n 1
du -sh "${SDK_X64}"
