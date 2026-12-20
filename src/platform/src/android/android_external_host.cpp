#include "android_external_host.h"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <mutex>
#include <utility>

namespace atlantis::platform::android_detail {

namespace {

struct ExternalHostState {
  std::atomic<bool> enabled{false};
  std::mutex queueMutex;
  std::vector<PlatformEvent> queue;
  std::mutex ackMutex;
  std::condition_variable ackCv;
  bool surfaceDestroyPending = false;
  bool surfaceDestroyAcked = false;
};

ExternalHostState& hostState() {
  static ExternalHostState instance;
  return instance;
}

}  // namespace

void enableAndroidExternalHost() { hostState().enabled.store(true, std::memory_order_release); }

bool isAndroidExternalHostEnabled() noexcept { return hostState().enabled.load(std::memory_order_acquire); }

void pushExternalPlatformEvent(PlatformEvent event) {
  auto& s = hostState();
  std::lock_guard<std::mutex> lock(s.queueMutex);
  s.queue.push_back(std::move(event));
}

void drainExternalPlatformEvents(std::vector<PlatformEvent>& out) {
  auto& s = hostState();
  std::lock_guard<std::mutex> lock(s.queueMutex);
  if (s.queue.empty()) return;
  out.insert(out.end(), std::make_move_iterator(s.queue.begin()), std::make_move_iterator(s.queue.end()));
  s.queue.clear();
}

void beginSurfaceDestroyedWait() {
  auto& s = hostState();
  std::lock_guard<std::mutex> lock(s.ackMutex);
  s.surfaceDestroyPending = true;
  s.surfaceDestroyAcked = false;
}

bool waitSurfaceDestroyedAck(std::uint32_t timeoutMs) {
  auto& s = hostState();
  std::unique_lock<std::mutex> lock(s.ackMutex);
  const bool acked = s.ackCv.wait_for(lock, std::chrono::milliseconds(timeoutMs), [&] { return s.surfaceDestroyAcked; });
  s.surfaceDestroyPending = false;
  return acked;
}

void notifySurfaceDestroyedAck() {
  auto& s = hostState();
  {
    std::lock_guard<std::mutex> lock(s.ackMutex);
    if (!s.surfaceDestroyPending) return;
    s.surfaceDestroyAcked = true;
  }
  s.ackCv.notify_all();
}

void resetAndroidExternalHostForTest() {
  auto& s = hostState();
  s.enabled.store(false, std::memory_order_release);
  {
    std::lock_guard<std::mutex> lock(s.queueMutex);
    s.queue.clear();
  }
  {
    std::lock_guard<std::mutex> lock(s.ackMutex);
    s.surfaceDestroyPending = false;
    s.surfaceDestroyAcked = false;
  }
}

}  // namespace atlantis::platform::android_detail
