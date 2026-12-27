#include <atlantis/platform/platform.h>

#include <atlantis/assert.h>

#include <csignal>
#include <vector>

namespace atlantis::platform {

namespace {

volatile std::sig_atomic_t g_signalQuit = 0;

void handleTerminationSignal(int) noexcept { g_signalQuit = 1; }

// Process-wide headless Linux Platform state (Spec 0327 / ADR 0361 D2).
struct HeadlessLinuxState {
  bool initialized = false;
  bool shouldQuit = false;
  bool signalQuitEmitted = false;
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
  g_state.signalQuitEmitted = false;
  g_signalQuit = 0;
  std::signal(SIGTERM, &handleTerminationSignal);
  std::signal(SIGINT, &handleTerminationSignal);
  g_state.initialized = true;
  return atlantis::Result<std::monostate, PlatformError>::Ok(std::monostate{});
}

std::span<const PlatformEvent> processEvents() {
  if (g_signalQuit != 0 && !g_state.signalQuitEmitted) {
    g_state.signalQuitEmitted = true;
    g_state.shouldQuit = true;
    g_state.pendingEvents.push_back(Quit{});
  }
  g_state.drainedEvents.clear();
  g_state.drainedEvents.swap(g_state.pendingEvents);
  return std::span<const PlatformEvent>(g_state.drainedEvents);
}

bool shouldQuit() { return g_state.shouldQuit || g_signalQuit != 0; }

void shutdown() {
  if (!g_state.initialized) return;
  std::signal(SIGTERM, SIG_DFL);
  std::signal(SIGINT, SIG_DFL);
  g_state.shouldQuit = true;
  g_state.pendingEvents.push_back(Quit{});
  g_state.initialized = false;
}

PlatformKind currentPlatform() { return PlatformKind::Linux; }

}  // namespace atlantis::platform
