#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/platform/platform_event.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <string>
#include <thread>

extern "C" int atlantis_capi_c11_check_abi_header(void);

namespace {

[[nodiscard]] AtlantisGuid makeGuid(std::string_view text) {
  const auto parsed = atlantis::asset_system::parseAssetGuid(text);
  REQUIRE(parsed.isOk());
  AtlantisGuid out{};
  for (std::size_t i = 0; i < 16; ++i) out.bytes[i] = static_cast<uint8_t>(parsed.value().bytes[i]);
  return out;
}

[[nodiscard]] bool bitSet(const uint64_t mask[2], uint16_t key) {
  return (mask[key / 64u] & (uint64_t{1} << (key % 64u))) != 0u;
}

}  // namespace

TEST_CASE("C11 header conformance and ABI validation errors", "[runtime_capi]") {
  CHECK(atlantis_capi_c11_check_abi_header() == 0);

  uint32_t major = 0, minor = 0, patch = 0;
  atlantis_rt_abi_version(&major, &minor, &patch);
  CHECK(major == ATLANTIS_CAPI_VERSION_MAJOR);
  CHECK(minor == ATLANTIS_CAPI_VERSION_MINOR);
  CHECK(patch == ATLANTIS_CAPI_VERSION_PATCH);

  AtlantisRuntime* rt = nullptr;
  CHECK(atlantis_rt_create(nullptr, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("struct_size") != std::string::npos);

  AtlantisRuntimeConfig badSize{};
  badSize.struct_size = 4u;
  CHECK(atlantis_rt_create(&badSize, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(rt == nullptr);

  AtlantisRuntimeConfig missingCatalog{};
  missingCatalog.struct_size = sizeof(AtlantisRuntimeConfig);
  CHECK(atlantis_rt_create(&missingCatalog, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  CHECK(atlantis_rt_should_continue(nullptr) == 0u);
  CHECK(atlantis_rt_apply_world_commands(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_run_frame(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_shutdown(nullptr) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(nullptr);
}

TEST_CASE("live Vulkan runtime lifecycle, atomic Transform+WorldMatrix, input, remote, and thread guard",
          "[runtime_capi][gpu]") {
  const std::filesystem::path sessionFile =
      std::filesystem::temp_directory_path() / "atlantis_capi_test_session.json";
  std::error_code ec;
  std::filesystem::remove(sessionFile, ec);
  const std::string sessionText = sessionFile.generic_string();

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Atlantis CAPI Smoke";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;
  cfg.enable_remote = 1u;
  cfg.remote_port = 0u;
  cfg.session_file_path = sessionText.c_str();

  AtlantisRuntime* rt = nullptr;
  const int32_t createRc = atlantis_rt_create(&cfg, &rt);
  INFO("last_error=" << atlantis_rt_last_error());
  REQUIRE(createRc == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);
  CHECK(atlantis_rt_should_continue(rt) == 1u);
  CHECK(std::filesystem::is_regular_file(sessionFile, ec));

  // Verify entity lookup for known node 2 and unknown GUID.
  const AtlantisGuid cubeGuid = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");
  const AtlantisGuid missingGuid = makeGuid("99999999-9999-4999-8999-999999999999");
  uint8_t found = 0u;
  REQUIRE(atlantis_rt_find_entity(rt, &cubeGuid, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 1u);
  REQUIRE(atlantis_rt_find_entity(rt, &missingGuid, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 0u);

  // Verify Transform read and atomic Transform + WorldMatrix write round-trip.
  AtlantisTransform tr{};
  tr.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &cubeGuid, &tr) == ATLANTIS_RESULT_OK);
  CHECK(tr.position[0] == Catch::Approx(-1.3f).margin(1e-4f));
  CHECK(tr.position[1] == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(tr.position[2] == Catch::Approx(1.3f).margin(1e-4f));

  const float halfPi = 1.57079632679f;
  tr.position[0] = 2.5f;
  tr.position[1] = 1.25f;
  tr.position[2] = -0.75f;
  tr.euler_radians[0] = 0.0f;
  tr.euler_radians[1] = halfPi;
  tr.euler_radians[2] = 0.0f;
  tr.scale[0] = 2.0f;
  tr.scale[1] = 1.0f;
  tr.scale[2] = 1.0f;
  REQUIRE(atlantis_rt_set_entity_transform(rt, &cubeGuid, &tr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_apply_world_commands(rt) == ATLANTIS_RESULT_OK);

  AtlantisTransform readBack{};
  readBack.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &cubeGuid, &readBack) == ATLANTIS_RESULT_OK);
  CHECK(readBack.position[0] == Catch::Approx(2.5f).margin(1e-5f));
  CHECK(readBack.position[1] == Catch::Approx(1.25f).margin(1e-5f));
  CHECK(readBack.position[2] == Catch::Approx(-0.75f).margin(1e-5f));

  float worldMat[16]{};
  REQUIRE(atlantis_rt_get_entity_world_matrix(rt, &cubeGuid, worldMat) == ATLANTIS_RESULT_OK);
  // Ry(pi/2) * S(2,1,1) maps local +X to (0, 0, -2) in column 0 and translation to column 3.
  CHECK(worldMat[0] == Catch::Approx(0.0f).margin(1e-5f));
  CHECK(worldMat[2] == Catch::Approx(-2.0f).margin(1e-5f));
  CHECK(worldMat[12] == Catch::Approx(2.5f).margin(1e-5f));
  CHECK(worldMat[13] == Catch::Approx(1.25f).margin(1e-5f));
  CHECK(worldMat[14] == Catch::Approx(-0.75f).margin(1e-5f));
  CHECK(worldMat[15] == Catch::Approx(1.0f).margin(1e-5f));

  // Verify non-finite values are rejected cleanly.
  AtlantisTransform badTr = tr;
  badTr.position[0] = std::nanf("");
  CHECK(atlantis_rt_set_entity_transform(rt, &cubeGuid, &badTr) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Verify synthetic input injection and single-consumption edge semantics.
  const uint16_t keyW = static_cast<uint16_t>(atlantis::platform::Key::W);
  REQUIRE(atlantis_rt_inject_key(rt, keyW, 1u) == ATLANTIS_RESULT_OK);
  AtlantisInputSnapshot snap{};
  snap.struct_size = sizeof(AtlantisInputSnapshot);
  REQUIRE(atlantis_rt_poll_input(rt, 0u, &snap) == ATLANTIS_RESULT_OK);
  CHECK(bitSet(snap.keys_down, keyW));
  CHECK(bitSet(snap.keys_pressed, keyW));
  REQUIRE(atlantis_rt_poll_input(rt, 1u, &snap) == ATLANTIS_RESULT_OK);
  CHECK(bitSet(snap.keys_down, keyW));
  CHECK(bitSet(snap.keys_pressed, keyW));
  REQUIRE(atlantis_rt_poll_input(rt, 1u, &snap) == ATLANTIS_RESULT_OK);
  CHECK(bitSet(snap.keys_down, keyW));
  CHECK_FALSE(bitSet(snap.keys_pressed, keyW));

  REQUIRE(atlantis_rt_inject_key(rt, keyW, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_poll_input(rt, 1u, &snap) == ATLANTIS_RESULT_OK);
  CHECK_FALSE(bitSet(snap.keys_down, keyW));
  CHECK(bitSet(snap.keys_released, keyW));

  // Verify cross-thread calls are refused cleanly.
  int32_t crossThreadRc = ATLANTIS_RESULT_OK;
  std::thread worker([&] {
    uint8_t dummy = 0u;
    crossThreadRc = atlantis_rt_find_entity(rt, &cubeGuid, &dummy);
  });
  worker.join();
  CHECK(crossThreadRc == ATLANTIS_RESULT_REFUSED);

  // Run frames and verify requestClose + idempotent shutdown + session file cleanup.
  for (int i = 0; i < 3 && atlantis_rt_should_continue(rt) != 0u; ++i) {
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  }
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_should_continue(rt) == 0u);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  CHECK_FALSE(std::filesystem::exists(sessionFile, ec));
  atlantis_rt_destroy(rt);
}
