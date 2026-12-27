#pragma once

#include <memory>

namespace atlantis::physics::detail {

// Ref-counted RAII lease keeping process-global Jolt allocator/Factory/type registry alive
// while any PhysicsWorld exists, and unregistering cleanly once the last world is destroyed.
class JoltRuntimeLease {
 public:
  JoltRuntimeLease();
  ~JoltRuntimeLease();
  JoltRuntimeLease(const JoltRuntimeLease&) = delete;
  JoltRuntimeLease& operator=(const JoltRuntimeLease&) = delete;
};

[[nodiscard]] std::shared_ptr<JoltRuntimeLease> acquireJoltRuntimeLease();

}  // namespace atlantis::physics::detail
