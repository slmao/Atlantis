#include <atlantis/platform/platform.h>

#include <atlantis/assert.h>

#include <vector>

namespace atlantis::platform {

namespace {

// Process-wide headless Linux Platform state (Spec 0327 / ADR 0361 D2).
struct HeadlessLinuxState {
  bool initialized = false;
  bool shouldQuit = false;
  std::vector<PlatformEvent> pendingEvents;
  std::vector<PlatformEvent> drainedEvents;
};

HeadlessLinuxState g_state;

}  // namespace

atlantis::Result<std::monostate, PlatformError> initialize() { return initialize(WindowOptions{}); }

atlantis::Result<std::monostate, PlatformError> initialize(const WindowOptions& options) {
  ATLANTIS_CHECK_MSG(!g_state.initialized, "platform::initialize() called while already initialized");
  // Child-window embedding is Win32-only; headless Linux has no native window hierarchy.
  if (options.parent.has_value()) {
    return atlantis::Result<std::monostate, PlatformError>::Err(
        PlatformError{PlatformErrorCode::WindowCreationFailed, 0});
  }
  g_state.pendingEvents.clear();
  g_state.drainedEvents.clear();
  g_state.shouldQuit = false;
  g_state.initialized = true;
  return atlantis::Result<std::monostate, PlatformError>::Ok(std::monostate{});
}

std::span<const PlatformEvent> processEvents() {
  g_state.drainedEvents.clear();
  g_state.drainedEvents.swap(g_state.pendingEvents);
  return std::span<const PlatformEvent>(g_state.drainedEvents);
}

bool shouldQuit() { return g_state.shouldQuit; }

void shutdown() {
  if (!g_state.initialized) return;
  g_state.shouldQuit = true;
  g_state.pendingEvents.push_back(Quit{});
  g_state.initialized = false;
}

PlatformKind currentPlatform() { return PlatformKind::Linux; }

}  // namespace atlantis::platform
