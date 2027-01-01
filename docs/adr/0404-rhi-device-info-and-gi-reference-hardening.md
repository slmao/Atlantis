# ADR 0404: Read-Only `rhi::DeviceInfo` Provenance & GI Reference Metrology Hardening

- **Status:** Accepted
- **Date:** 2027-01-01
- **Deciders:** Maintainer
- **Acceptance:** Maintainer joint Spec 0374 + ADR 0404 + Plan 0374 sign-off (2027-01-01)
- **Related Spec:** [Spec 0374](../specs/0374-gi-algorithm-reference-wave21d-audit-hardening.md)
- **Extends:** [ADR 0401](0401-gi-algorithm-reference-capture-schema-and-test-boundary.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

An independent adversarial audit of Wave 21A–21C (`aae09844`) verified the linear radiometry and real Surface-Cache/Surfel capture path but identified gating-integrity defects preventing safe automated baseline enforcement:

1. **Missing hardware provenance (`P0-4`):** `atlantis_gi_capture` hardcodes `gpu_name = "vulkan_device"` and empty `driver_info` because `atlantis::rhi::Device` exposes no read-only physical-device metadata outside `#if defined(ATLANTIS_PROFILING)` builds. Hardware-matched baseline validation cannot distinguish real GPUs or driver versions without querying the actual selected device.
2. **Lossy JSON float serialization & non-atomic directory publishing (`P1-4`, `P1-9`):** 15-digit double formatting prevents independent bit-exact FNV-1a `input_id` recomputation from `manifest.json`, and direct writes into existing leaf directories leave prior valid manifests reusable if a subsequent capture fails.
3. **Unenforced expected-item & provenance contracts (`P0-2`, `P0-3`, `P1-8`):** Partial captures can masquerade as `--profile full`, copied seeds can pass as dual-seed `U = 0%`, CPU `direct_mode` is unrecorded, and `active_surfels` from the final frame is copied onto earlier frames.

## Decision

### D1 — Minimal Read-Only `rhi::DeviceInfo` on `atlantis::rhi::Device`

- Add a backend-agnostic value type `DeviceInfo` to `src/rhi/include/atlantis/rhi/types.h`:
  ```cpp
  struct DeviceInfo {
    std::string gpuName{};
    std::string driverInfo{};
    std::string apiVersion{};
    std::uint32_t vendorId = 0;
    std::uint32_t deviceId = 0;
    friend bool operator==(const DeviceInfo&, const DeviceInfo&) = default;
  };
  ```
- Add one non-breaking virtual read-only accessor to `atlantis::rhi::Device` (`src/rhi/include/atlantis/rhi/device.h`), mirroring `computeCapabilities()` and `supportsFrameGpuTiming()`:
  ```cpp
  [[nodiscard]] virtual DeviceInfo deviceInfo() const { return {}; }
  ```
- In `src/vulkan_backend/src/vulkan_device.{h,cpp}`, unconditionally populate `VulkanDevice::deviceInfo_` during `createDevice()` from core `VkPhysicalDeviceProperties` (`deviceName`, `detail::driverVersionText(vendorID, driverVersion)`, `VK_VERSION_MAJOR/MINOR/PATCH(apiVersion)`, `vendorID`, `deviceID`). Reuse these fields when `ATLANTIS_PROFILING` is enabled.
- **Zero rendering side effects:** No new Vulkan extensions, queues, barriers, VRAM allocations, shader changes, or C ABI additions. Existing mock `Device` subclasses inherit the empty default unchanged.

### D2 — Lossless Manifest Serialization, Atomic Staging Publish & Run Contract

- **Lossless numeric round-trip:** `gi_reference_io.cpp` formats all `float` and `double` manifest values with exact shortest IEEE-754 decimal round-trip (`std::to_chars`, `chars_format::general`, normalizing `-0.0` to `0.0`). `compare.py` MUST recompute `input_id` directly from `manifest["input"]` and reject any mismatch or cross-manifest `input` drift.
- **Additive `atlantis.gi_capture/1` generation provenance:** Keep schema identifier `"atlantis.gi_capture/1"` and add `direct_mode` (`"analytic"` | `"cornell-grid4"` | `"area-mc"` on CPU reference manifests) and `diagnostics_replay` (`"independent_replay"` when `ws`/`ww`/`surfel_gi` are captured via separate replay views). `active_surfels` and `surfel_overflow` MUST be read back at each captured frame rather than copied from `stopFrame`.
- **Atomic leaf-bundle staging:** Both `atlantis_gi_reference` and `atlantis_gi_capture` write each leaf output bundle (`ref/<seed>/`, `gpu/<variant>/fNNNN/`, `alignment/`) into a sibling staging directory and swap it atomically into place only after all binaries and `manifest.json` succeed. Any failure cleans up staging and removes any stale `manifest.json` at the target leaf so a failed rerun can never leave a previous valid bundle reusable.
- **Run-scope manifest (`run_manifest.json`):** `run.py` refuses non-empty `--out` directories and unknown `--cases` tokens, writes `run_manifest.json` enumerating every expected case/camera/seed/variant/frame/alignment/diagnostic/control/`T90` target, and `compare.py` enforces built-in `smoke`/`full` completeness matrices plus `run_manifest.json` verification.

## Consequences

### Positive

- Hardware-matched GPU/driver provenance works identically in Debug, Release, Windows, Linux headless, and Mesa `lavapipe` without profiling macros or fragile duplicate device enumeration.
- Eliminates all audited false-pass classes (missing artifacts, subset-as-full, copied seeds, silent area-light truncation, stale manifests, baseline metric omission, and geometry/ray-segment discrepancies).

### Negative / Trade-offs

- Introduces a minimal, narrowly-scoped production header/source edit in `src/rhi/` and `src/vulkan_backend/` (amending ADR 0401's test-only boundary strictly for read-only `rhi::DeviceInfo`); because `src/rhi/**` and `src/vulkan_backend/**` match `tests/performance/applicability.txt`, the verification PR runs `atlantis_runtime --gate --json`.
- `atlantis_gi_capture` reads back the 64 B surfel meta header on every captured frame (at most 12 frames per 32-frame run), adding negligible overhead (`< 1 ms` total) in exchange for exact per-frame surfel counts.

## Alternatives Considered

1. **Test-only duplicate `VkInstance` / `vkEnumeratePhysicalDevices` inside `capture_scene.cpp`:** Rejected — risks selecting a different physical device than `vulkan_backend::createDevice()` on multi-GPU hosts and duplicates vendor driver-version formatting already maintained in `vulkan_device.cpp`.
2. **Expose `VkPhysicalDevice` directly on `rhi::Device`:** Rejected — violates backend-agnostic RHI principles ([AGENTS.md](../../AGENTS.md#architecture-principles)).
3. **Bump capture schema to `atlantis.gi_capture/2`:** Rejected — adding `direct_mode`, `diagnostics_replay`, and lossless decimal digits keeps the wire/binary structure identical and avoids unnecessary churn while strict validators enforce presence on new runs.
