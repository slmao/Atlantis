#pragma once

#include <atlantis/platform/platform_event.h>

#include <cstdint>
#include <vector>

namespace atlantis::platform::android_detail {

// Enables external Activity/SurfaceView event driving instead of android_native_app_glue (Spec 0235 / ADR 0276).
void enableAndroidExternalHost();
[[nodiscard]] bool isAndroidExternalHostEnabled() noexcept;

// Thread-safe FIFO queue feeding platform events from the Android UI thread to the game thread.
void pushExternalPlatformEvent(PlatformEvent event);
void drainExternalPlatformEvents(std::vector<PlatformEvent>& out);

// Synchronizes UI-thread SurfaceDestroyed against game-thread Vulkan Presentation teardown (ADR 0079/0276).
void beginSurfaceDestroyedWait();
[[nodiscard]] bool waitSurfaceDestroyedAck(std::uint32_t timeoutMs);
void notifySurfaceDestroyedAck();

// Clears module-local external host state for isolated unit tests.
void resetAndroidExternalHostForTest();

}  // namespace atlantis::platform::android_detail
