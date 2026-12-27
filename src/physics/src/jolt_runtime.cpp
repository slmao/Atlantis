#include "jolt_runtime.h"

#include <atlantis/log.h>

#include <cstdarg>
#include <cstdio>
#include <mutex>

#if ATLANTIS_PHYSICS_HAS_JOLT
#include <Jolt/Jolt.h>
#include <Jolt/Core/Factory.h>
#include <Jolt/RegisterTypes.h>
#endif

namespace atlantis::physics::detail {

namespace {

std::mutex g_joltRuntimeMutex;
std::weak_ptr<JoltRuntimeLease> g_joltRuntimeWeak;

#if ATLANTIS_PHYSICS_HAS_JOLT
void joltTraceImpl(const char* fmt, ...) {
  char buf[1024];
  va_list args;
  va_start(args, fmt);
  std::vsnprintf(buf, sizeof(buf), fmt, args);
  va_end(args);
  ATLANTIS_LOG_DEBUG("[Jolt] {}", buf);
}

#ifdef JPH_ENABLE_ASSERTS
bool joltAssertFailedImpl(const char* expression, const char* message, const char* file, JPH::uint line) {
  ATLANTIS_LOG_ERROR("[Jolt Assert] {}:{}: ({}) {}", file, line, expression, message != nullptr ? message : "");
  return false;
}
#endif
#endif

}  // namespace

JoltRuntimeLease::JoltRuntimeLease() {
#if ATLANTIS_PHYSICS_HAS_JOLT
  JPH::RegisterDefaultAllocator();
  JPH::Trace = joltTraceImpl;
#ifdef JPH_ENABLE_ASSERTS
  JPH::AssertFailed = joltAssertFailedImpl;
#endif
  JPH::Factory::sInstance = new JPH::Factory();
  JPH::RegisterTypes();
#endif
}

JoltRuntimeLease::~JoltRuntimeLease() {
#if ATLANTIS_PHYSICS_HAS_JOLT
  JPH::UnregisterTypes();
  delete JPH::Factory::sInstance;
  JPH::Factory::sInstance = nullptr;
#endif
}

std::shared_ptr<JoltRuntimeLease> acquireJoltRuntimeLease() {
  std::lock_guard<std::mutex> lock(g_joltRuntimeMutex);
  if (auto existing = g_joltRuntimeWeak.lock()) {
    return existing;
  }
  auto created = std::make_shared<JoltRuntimeLease>();
  g_joltRuntimeWeak = created;
  return created;
}

}  // namespace atlantis::physics::detail
