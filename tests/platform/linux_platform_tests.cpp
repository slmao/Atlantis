#include <atlantis/platform/platform.h>

#include <catch2/catch_test_macros.hpp>

// Spec 0327 R2 / ADR 0361 D2: single headless Linux Platform lifecycle test.
TEST_CASE("Linux headless Platform lifecycle succeeds without a display server", "[platform][linux]") {
  using namespace atlantis::platform;

  REQUIRE(currentPlatform() == PlatformKind::Linux);

  WindowOptions withParent;
  withParent.parent = NativeWindowHandle{PlatformKind::Linux, reinterpret_cast<void*>(0x1), nullptr};
  auto parentResult = initialize(withParent);
  REQUIRE(parentResult.isErr());
  REQUIRE(parentResult.error().code == PlatformErrorCode::WindowCreationFailed);

  auto initResult = initialize();
  REQUIRE(initResult.isOk());
  REQUIRE_FALSE(shouldQuit());
  REQUIRE(processEvents().empty());

  shutdown();
  REQUIRE(shouldQuit());
  const auto drained = processEvents();
  REQUIRE(drained.size() == 1);
  REQUIRE(std::holds_alternative<Quit>(drained[0]));
  REQUIRE(processEvents().empty());
}
