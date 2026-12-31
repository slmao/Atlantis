#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <atlantis/asset_system/animation_artifact.h>
#include <atlantis/asset_system/asset_catalog.h>
#include <atlantis/asset_system/asset_guid.h>
#include <atlantis/asset_system/cook.h>
#include <atlantis/asset_system/cook_scene.h>
#include <atlantis/asset_system/mesh_artifact.h>
#include <atlantis/asset_system/scene_artifact.h>
#include <atlantis/asset_system/skeleton_library.h>
#include <atlantis/asset_system/vfx_artifact.h>
#include <atlantis/platform/platform_event.h>
#include <catch2/catch_approx.hpp>
#include <catch2/catch_test_macros.hpp>

#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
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
  CHECK(atlantis_rt_create_ex(&missingCatalog, nullptr, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Spec 0286 R1/R2: C ABI v1.18 AtlantisRenderOptions strict validation.
  AtlantisRenderOptions badRenderSize{};
  badRenderSize.struct_size = 8u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badRenderSize, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("struct_size") != std::string::npos);

  // Spec 0317 R1: C ABI v1.24 specular_gi_mode (offset 12) strict validation.
  AtlantisRenderOptions badSpecularGi{};
  badSpecularGi.struct_size = sizeof(AtlantisRenderOptions);
  badSpecularGi.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  badSpecularGi.specular_gi_mode = 2u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badSpecularGi, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("specular_gi_mode") != std::string::npos);

  AtlantisRenderOptions specOnDefault{};
  specOnDefault.struct_size = sizeof(AtlantisRenderOptions);
  specOnDefault.render_path = ATLANTIS_RENDER_PATH_DEFAULT;
  specOnDefault.specular_gi_mode = ATLANTIS_SPECULAR_GI_HYBRID;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &specOnDefault, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  AtlantisRenderOptions specOnForward{};
  specOnForward.struct_size = sizeof(AtlantisRenderOptions);
  specOnForward.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  specOnForward.specular_gi_mode = ATLANTIS_SPECULAR_GI_HYBRID;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &specOnForward, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  // Spec 0338 R4: C ABI v1.28 gi_quality_tier (offset 28) validation & mutual exclusion.
  AtlantisRenderOptions badTier{};
  badTier.struct_size = sizeof(AtlantisRenderOptions);
  badTier.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  badTier.gi_quality_tier = 5u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badTier, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("gi_quality_tier") != std::string::npos);

  AtlantisRenderOptions tierConflictDiff{};
  tierConflictDiff.struct_size = sizeof(AtlantisRenderOptions);
  tierConflictDiff.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  tierConflictDiff.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_WORLD;
  tierConflictDiff.gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &tierConflictDiff, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("cannot be combined") != std::string::npos);

  AtlantisRenderOptions tierConflictSpec{};
  tierConflictSpec.struct_size = sizeof(AtlantisRenderOptions);
  tierConflictSpec.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  tierConflictSpec.specular_gi_mode = ATLANTIS_SPECULAR_GI_HYBRID;
  tierConflictSpec.gi_quality_tier = ATLANTIS_GI_QUALITY_MEDIUM;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &tierConflictSpec, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("cannot be combined") != std::string::npos);

  AtlantisRenderOptions lowOnForward{};
  lowOnForward.struct_size = sizeof(AtlantisRenderOptions);
  lowOnForward.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  lowOnForward.gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &lowOnForward, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("catalog_path") != std::string::npos);

  AtlantisRenderOptions tierOnForward{};
  tierOnForward.struct_size = sizeof(AtlantisRenderOptions);
  tierOnForward.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  tierOnForward.gi_quality_tier = ATLANTIS_GI_QUALITY_MEDIUM;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &tierOnForward, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  // Prefix-size compatibility: v1.24 (16 B) and v1.26 (28 B) structs pass struct_size validation.
  AtlantisRenderOptions v124Prefix{};
  v124Prefix.struct_size = static_cast<uint32_t>(offsetof(AtlantisRenderOptions, flags));
  CHECK(atlantis_rt_create_ex(&missingCatalog, &v124Prefix, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("catalog_path") != std::string::npos);

  AtlantisRenderOptions v126Prefix{};
  v126Prefix.struct_size = static_cast<uint32_t>(offsetof(AtlantisRenderOptions, gi_quality_tier));
  CHECK(atlantis_rt_create_ex(&missingCatalog, &v126Prefix, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("catalog_path") != std::string::npos);

  AtlantisRenderOptions badRenderPath{};
  badRenderPath.struct_size = sizeof(AtlantisRenderOptions);
  badRenderPath.render_path = 99u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badRenderPath, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRenderOptions badGiMode{};
  badGiMode.struct_size = sizeof(AtlantisRenderOptions);
  badGiMode.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  badGiMode.diffuse_gi_mode = 99u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badGiMode, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRenderOptions giOnDefault{};
  giOnDefault.struct_size = sizeof(AtlantisRenderOptions);
  giOnDefault.render_path = ATLANTIS_RENDER_PATH_DEFAULT;
  giOnDefault.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_WORLD;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &giOnDefault, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("catalog_path") != std::string::npos);

  AtlantisRenderOptions giOnForward{};
  giOnForward.struct_size = sizeof(AtlantisRenderOptions);
  giOnForward.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  giOnForward.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_HYBRID;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &giOnForward, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  // Spec 0304 R1: C ABI v1.22 ATLANTIS_DIFFUSE_GI_PROBE_SURFEL requires DEFERRED; >3 rejected.
  AtlantisRenderOptions surfelOnDefault{};
  surfelOnDefault.struct_size = sizeof(AtlantisRenderOptions);
  surfelOnDefault.render_path = ATLANTIS_RENDER_PATH_DEFAULT;
  surfelOnDefault.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_SURFEL;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &surfelOnDefault, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  AtlantisRenderOptions surfelOnForward{};
  surfelOnForward.struct_size = sizeof(AtlantisRenderOptions);
  surfelOnForward.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  surfelOnForward.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_SURFEL;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &surfelOnForward, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("DEFERRED") != std::string::npos);

  AtlantisRenderOptions surfelOutOfRange{};
  surfelOutOfRange.struct_size = sizeof(AtlantisRenderOptions);
  surfelOutOfRange.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  surfelOutOfRange.diffuse_gi_mode = 4u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &surfelOutOfRange, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Spec 0327 R4 / ADR 0361 D4: C ABI v1.26 headless option validation and v1.24 16-byte struct compatibility.
  AtlantisRenderOptions badFlags{};
  badFlags.struct_size = sizeof(AtlantisRenderOptions);
  badFlags.flags = 0x80u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badFlags, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("flags") != std::string::npos);

  AtlantisRenderOptions badDims{};
  badDims.struct_size = sizeof(AtlantisRenderOptions);
  badDims.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  badDims.headless_width = 640u;
  badDims.headless_height = 0u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &badDims, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("dimensions") != std::string::npos);

  AtlantisRenderOptions legacyV124{};
  legacyV124.struct_size = 16u;
  CHECK(atlantis_rt_create_ex(&missingCatalog, &legacyV124, &rt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(std::string(atlantis_rt_last_error()).find("catalog_path") != std::string::npos);

  CHECK(atlantis_rt_should_continue(nullptr) == 0u);
  CHECK(atlantis_rt_apply_world_commands(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_run_frame(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_shutdown(nullptr) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(nullptr);

  // Spec 0211 R4: v1.2 animation ABI validation errors on null handles.
  const AtlantisGuid sampleGuid = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");
  uint32_t clipCount = 0;
  AtlantisAnimationClipInfo clipInfo{};
  clipInfo.struct_size = sizeof(AtlantisAnimationClipInfo);
  AtlantisAnimationState animState{};
  animState.struct_size = sizeof(AtlantisAnimationState);
  CHECK(atlantis_rt_get_animation_clip_count(nullptr, &sampleGuid, &clipCount) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_animation_clip_info(nullptr, &sampleGuid, 0u, &clipInfo) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_play_animation(nullptr, &sampleGuid, "Walk", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationPlayBatchItem batchItem{};
  batchItem.entity = sampleGuid;
  batchItem.clip_index = 0u;
  batchItem.start_time_seconds = 0.0f;
  batchItem.speed = 1.0f;
  batchItem.blend_duration_seconds = 0.0f;
  batchItem.loop = 1u;
  CHECK(atlantis_rt_play_animation_batch(nullptr, &batchItem, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(sizeof(AtlantisAnimationPoseSample) == 16u);
  CHECK(sizeof(AtlantisAnimationPoseCommand) == 96u);
  AtlantisAnimationPoseCommand poseCmd{};
  poseCmd.struct_size = sizeof(AtlantisAnimationPoseCommand);
  poseCmd.entity = sampleGuid;
  poseCmd.sample_count = 1u;
  poseCmd.samples[0] = {0u, 0.0f, 1.0f, ATLANTIS_ANIM_POSE_SAMPLE_LOOP};
  CHECK(atlantis_rt_submit_animation_poses(nullptr, &poseCmd, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  // Spec 0282 A5 R1: C ABI v1.16 struct sizes and null-handle guards.
  CHECK(sizeof(AtlantisAnimationJointInfo) == 140u);
  CHECK(sizeof(AtlantisAnimationLayeredPoseCommand) == 144u);
  CHECK(sizeof(AtlantisAnimationSocketDesc) == 128u);
  CHECK(sizeof(AtlantisAnimationSocketPose) == 112u);
  AtlantisAnimationJointInfo jInfo{};
  jInfo.struct_size = sizeof(AtlantisAnimationJointInfo);
  CHECK(atlantis_rt_get_animation_joint_info(nullptr, &sampleGuid, 0u, &jInfo) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  float maskW[2] = {0.0f, 1.0f};
  CHECK(atlantis_rt_set_animation_bone_mask(nullptr, 1u, maskW, 2u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationLayeredPoseCommand lCmd{};
  lCmd.struct_size = sizeof(AtlantisAnimationLayeredPoseCommand);
  CHECK(atlantis_rt_submit_animation_layered_poses(nullptr, &lCmd, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationSocketDesc sDesc{};
  sDesc.struct_size = sizeof(AtlantisAnimationSocketDesc);
  CHECK(atlantis_rt_set_animation_socket(nullptr, &sDesc) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationSocketPose sPose{};
  sPose.struct_size = sizeof(AtlantisAnimationSocketPose);
  CHECK(atlantis_rt_get_animation_socket_pose(nullptr, &sampleGuid, "Hand", &sPose) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_remove_animation_socket(nullptr, &sampleGuid, "Hand") == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_attach_entity_to_socket(nullptr, &sampleGuid, "Hand", &sampleGuid) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_stop_animation(nullptr, &sampleGuid) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_step_animations(nullptr, 0.016f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_animation_state(nullptr, &sampleGuid, &animState) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Spec 0213 R3: v1.3 HUD & audio ABI validation errors on null handles.
  uint32_t vw = 0, vh = 0, clipId = 0;
  AtlantisHudCommand hudCmd{};
  hudCmd.struct_size = sizeof(AtlantisHudCommand);
  AtlantisAudioStatus audSt{};
  audSt.struct_size = sizeof(AtlantisAudioStatus);
  CHECK(atlantis_rt_get_viewport_extent(nullptr, &vw, &vh) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_hud_commands(nullptr, &hudCmd, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_load_wav(nullptr, "a.wav", &clipId) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_unload(nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_play_sfx(nullptr, 1u, 1.0f, 1.0f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_play_sfx_panned(nullptr, 1u, 1.0f, 1.0f, -0.5f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_play_bgm(nullptr, 1u, 1u, 1.0f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_stop_bgm(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_set_bus_volume(nullptr, ATLANTIS_AUDIO_BUS_MASTER, 0.5f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_get_status(nullptr, &audSt) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Spec 0219 R2: v1.5 entity lifecycle ABI validation errors on null handles.
  uint8_t alive = 0u, active = 0u;
  uint64_t gen = 0u;
  AtlantisSpawnEntityDesc spawnDesc{};
  spawnDesc.struct_size = sizeof(AtlantisSpawnEntityDesc);
  spawnDesc.transform.struct_size = sizeof(AtlantisTransform);
  CHECK(atlantis_rt_get_entity_generation(nullptr, &sampleGuid, &alive, &gen) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_entity_active(nullptr, &sampleGuid, &active) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_entity_active(nullptr, &sampleGuid, 0u, 0u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_spawn_entity(nullptr, &spawnDesc, &gen) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_destroy_entity(nullptr, &sampleGuid, 0u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  uint8_t stateFlag = 0u;
  AtlantisLifecycleCommand lcCmd{};
  lcCmd.struct_size = sizeof(AtlantisLifecycleCommand);
  CHECK(atlantis_rt_get_entity_states(nullptr, &sampleGuid, &stateFlag, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_execute_lifecycle_batch(nullptr, &lcCmd, &stateFlag, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Spec 0235 R1: v1.8 touch, lifecycle, and Android surface ABI validation errors.
  AtlantisTouchSnapshot touchSnap{};
  touchSnap.struct_size = sizeof(AtlantisTouchSnapshot);
  uint32_t lcFlags = 0u;
  CHECK(atlantis_rt_poll_touches(nullptr, 1u, &touchSnap) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_inject_touch(nullptr, 1, ATLANTIS_TOUCH_BEGAN, 10.0f, 20.0f, 1.0f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_lifecycle_state(nullptr, &lcFlags) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_notify_lifecycle(nullptr, ATLANTIS_LIFECYCLE_EVENT_PAUSE) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_android_attach_surface(nullptr, nullptr) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_android_surface_changed(1280u, 720u) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_android_detach_surface() == ATLANTIS_RESULT_REFUSED);

  // Spec 0278 R4: v1.14 VFX ABI validation errors on null handles.
  uint32_t vfxProg = 0u, vfxTex = 0u;
  AtlantisVfxStats vfxSt{};
  vfxSt.struct_size = sizeof(AtlantisVfxStats);
  AtlantisVfxCommand vfxCmd{};
  vfxCmd.struct_size = sizeof(AtlantisVfxCommand);
  CHECK(atlantis_rt_vfx_register_program_avfx(nullptr, nullptr, 0u, &vfxProg) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_register_program_asset(nullptr, nullptr, &vfxProg) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_release_program(nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_upload_texture_rgba8(nullptr, 4u, 4u, nullptr, 0u, ATLANTIS_UI_FILTER_LINEAR, &vfxTex) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_release_texture(nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_submit_commands(nullptr, &vfxCmd, 1u, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_vfx_get_stats(nullptr, &vfxSt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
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

  // Spec 0207 R1: v1.1 batched get/set across 5 nodes, count==0 no-op, and atomic rollback on unknown GUID.
  CHECK(atlantis_rt_get_entity_transforms(rt, nullptr, nullptr, 0u) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_set_entity_transforms(rt, nullptr, nullptr, 0u) == ATLANTIS_RESULT_OK);
  const AtlantisGuid batchGuids[5] = {
      makeGuid("05a37f62-c177-43db-a171-5a974592ae42"),
      makeGuid("d4727d10-a3f2-4a31-a7c1-1038edfcda2a"),
      makeGuid("844a8520-eb3b-421b-bc90-59c35315b8b3"),
      makeGuid("19979950-9982-4da7-897a-3b2e43c13cfd"),
      makeGuid("874649ec-0eec-48b3-aeba-5bea7494b7db"),
  };
  AtlantisTransform batchRead[5]{};
  for (auto& t : batchRead) t.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transforms(rt, batchGuids, batchRead, 5u) == ATLANTIS_RESULT_OK);
  for (uint32_t i = 0; i < 5u; ++i) batchRead[i].position[1] = 2.0f + static_cast<float>(i);
  REQUIRE(atlantis_rt_set_entity_transforms(rt, batchGuids, batchRead, 5u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_apply_world_commands(rt) == ATLANTIS_RESULT_OK);
  AtlantisTransform batchVerify[5]{};
  for (auto& t : batchVerify) t.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transforms(rt, batchGuids, batchVerify, 5u) == ATLANTIS_RESULT_OK);
  for (uint32_t i = 0; i < 5u; ++i) {
    CHECK(batchVerify[i].position[1] == Catch::Approx(2.0f + static_cast<float>(i)).margin(1e-5f));
  }
  const AtlantisGuid badBatchGuids[2] = {batchGuids[0], missingGuid};
  AtlantisTransform badBatchTr[2] = {batchVerify[0], batchVerify[1]};
  badBatchTr[0].position[1] = 99.0f;
  CHECK(atlantis_rt_set_entity_transforms(rt, badBatchGuids, badBatchTr, 2u) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_apply_world_commands(rt) == ATLANTIS_RESULT_OK);
  AtlantisTransform stillIntact{};
  stillIntact.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &batchGuids[0], &stillIntact) == ATLANTIS_RESULT_OK);
  CHECK(stillIntact.position[1] == Catch::Approx(2.0f).margin(1e-5f));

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

TEST_CASE("live Vulkan runtime C ABI v1.2 skinned and rigid scene-node animation playback",
          "[runtime_capi][gpu][animation]") {
  namespace fs = std::filesystem;
  using namespace atlantis::asset_system;

  const fs::path tmpDir = fs::temp_directory_path() / "atlantis_capi_anim_v12_test";
  std::error_code ec;
  fs::remove_all(tmpDir, ec);
  REQUIRE(fs::create_directories(tmpDir, ec));

  const auto writeFile = [](const fs::path& p, std::span<const std::byte> data) {
    std::ofstream out(p, std::ios::binary);
    REQUIRE(out.is_open());
    out.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(out.good());
  };
  const auto writeText = [](const fs::path& p, const std::string& text) {
    std::ofstream out(p, std::ios::binary);
    REQUIRE(out.is_open());
    out.write(text.data(), static_cast<std::streamsize>(text.size()));
    REQUIRE(out.good());
  };

  // Cook a simple 4-vertex quad mesh twice: one with .askin+.aanim (skinned) and one with .aanim (rigid).
  const std::string quadSrc =
      "atlantis_static_mesh_source_version: 3\n"
      "vertex_count: 4\n"
      "index_count: 6\n"
      "vertex: -0.5 0.0 0.0 1.0 0.2 0.2 0.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.5 0.0 0.0 1.0 0.2 0.2 1.0 0.0 0.0 0.0 1.0\n"
      "vertex: 0.5 1.0 0.0 0.2 0.8 1.0 1.0 1.0 0.0 0.0 1.0\n"
      "vertex: -0.5 1.0 0.0 0.2 0.8 1.0 0.0 1.0 0.0 0.0 1.0\n"
      "index: 0 1 2\n"
      "index: 0 2 3\n";
  const fs::path quadSrcPath = tmpDir / "quad.mesh.txt";
  writeText(quadSrcPath, quadSrc);

  const AssetGuid skinMeshGuid = parseAssetGuid("211c0000-0000-4000-8000-000000000001").value();
  const AssetGuid rigidMeshGuid = parseAssetGuid("211c0000-0000-4000-8000-000000000002").value();
  const AssetGuid sceneGuid = parseAssetGuid("211c0000-0000-4000-8000-000000000003").value();

  const fs::path skinMeshPath = tmpDir / "hero.amesh";
  const fs::path skinMetaPath = tmpDir / "hero.amesh.meta.txt";
  const fs::path rigidMeshPath = tmpDir / "prop.amesh";
  const fs::path rigidMetaPath = tmpDir / "prop.amesh.meta.txt";
  REQUIRE(cookStaticMesh(quadSrcPath.string(), "meshes/hero.mesh.txt", skinMeshGuid, skinMeshPath.string(),
                         skinMetaPath.string())
              .isOk());
  REQUIRE(cookStaticMesh(quadSrcPath.string(), "meshes/prop.mesh.txt", rigidMeshGuid, rigidMeshPath.string(),
                         rigidMetaPath.string())
              .isOk());

  // Companion .askin + .aanim for skinned mesh (2 joints, Wave & Idle clips).
  SkinAssetData skin;
  skin.meshAssetId = assetKey(skinMeshGuid);
  skin.joints.push_back(SkinJoint{.name = "Root", .parentIndex = -1});
  SkinJoint tip{.name = "Tip", .parentIndex = 0, .bindTranslation = {0.0f, 1.0f, 0.0f}};
  tip.inverseBindMatrix[13] = -1.0f;
  skin.joints.push_back(tip);
  skin.vertices = {
      SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{0, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
      SkinVertexInfluence{{1, 0, 0, 0}, {1.0f, 0.0f, 0.0f, 0.0f}},
  };
  const auto encodedSkin = encodeSkinArtifact(skin);
  REQUIRE(encodedSkin.isOk());
  writeFile(fs::path(skinMeshPath.string() + ".askin"), encodedSkin.value());

  AnimationClipSet skinClips;
  skinClips.clips.push_back(AnimationClip{
      .name = "Wave",
      .durationSeconds = 1.0f,
      .channels = {AnimationChannel{
          .targetKind = AnimationTargetKind::SkinJoint,
          .targetJointIndex = 1,
          .property = AnimationProperty::Translation,
          .interpolation = AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f},
          .values = {0.0f, 1.0f, 0.0f, 1.5f, 1.0f, 0.0f},
      }},
  });
  skinClips.clips.push_back(AnimationClip{
      .name = "Idle",
      .durationSeconds = 1.0f,
      .channels = {AnimationChannel{
          .targetKind = AnimationTargetKind::SkinJoint,
          .targetJointIndex = 1,
          .property = AnimationProperty::Translation,
          .interpolation = AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f},
          .values = {0.0f, 1.0f, 0.0f, 0.0f, 1.0f, 0.0f},
      }},
  });
  const auto encodedSkinClips = encodeAnimationArtifact(skinClips);
  REQUIRE(encodedSkinClips.isOk());
  writeFile(fs::path(skinMeshPath.string() + ".aanim"), encodedSkinClips.value());

  // Companion hero.animlib.json for C ABI v1.21 clip identity query test (Spec 0303 R4).
  AnimationLibraryManifest heroLib;
  heroLib.sourceGuid = "211c0000-0000-4000-8000-00000000aaaa";
  heroLib.skeleton = buildSkeletonDescriptor("hero", skin.joints);
  heroLib.parts.push_back(AnimationLibraryPart{
      .meshAssetGuid = toString(skinMeshGuid),
      .baseName = "hero",
      .paletteShareGroup = 0u,
      .compatible = true,
      .jointRemap = {0, 1},
  });
  heroLib.clips.push_back(AnimationLibraryClip{
      .clipId = "clip_capi_hero_wave",
      .sourceKey = "Wave",
      .name = "Wave",
      .durationSeconds = 1.0f,
      .skeletonSignature = heroLib.skeleton.signature,
      .channelCount = 1u,
      .targetKind = "skinned",
      .sourceClipIndex = 0u,
      .artifactPath = "hero.amesh.aanim",
  });
  heroLib.clips.push_back(AnimationLibraryClip{
      .clipId = "clip_capi_hero_idle",
      .sourceKey = "Idle",
      .name = "Idle",
      .durationSeconds = 1.0f,
      .skeletonSignature = heroLib.skeleton.signature,
      .channelCount = 1u,
      .targetKind = "skinned",
      .sourceClipIndex = 1u,
      .artifactPath = "hero.amesh.aanim",
  });
  writeText(tmpDir / "hero.animlib.json", serializeAnimationLibraryManifest(heroLib));

  // Companion .aanim for rigid animated mesh (Slide clip moving X 0 -> 2 over 1s).
  AnimationClipSet rigidClips;
  rigidClips.clips.push_back(AnimationClip{
      .name = "Slide",
      .durationSeconds = 1.0f,
      .channels = {AnimationChannel{
          .targetKind = AnimationTargetKind::SceneNode,
          .targetNodeName = "Crystal",
          .property = AnimationProperty::Translation,
          .interpolation = AnimationInterpolation::Linear,
          .times = {0.0f, 1.0f},
          .values = {0.0f, 0.0f, 0.0f, 2.0f, 0.0f, 0.0f},
      }},
  });
  const auto encodedRigidClips = encodeAnimationArtifact(rigidClips);
  REQUIRE(encodedRigidClips.isOk());
  writeFile(fs::path(rigidMeshPath.string() + ".aanim"), encodedRigidClips.value());

  // Cook scene placing skinned Hero, rigid Crystal, and active camera.
  const std::string sceneSrc =
      "atlantis_scene_source_version: 7\n"
      "node_count: 3\n"
      "active_camera: 3\n"
      "node: node_id=1 guid=211c0000-0000-4000-8000-000000000101 parent=none position=-0.8 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=211c0000-0000-4000-8000-000000000001\n"
      "node: node_id=2 guid=211c0000-0000-4000-8000-000000000102 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=211c0000-0000-4000-8000-000000000002\n"
      "node: node_id=3 guid=211c0000-0000-4000-8000-000000000103 parent=none position=0.0 0.5 3.5 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n";
  const auto cookedScene = cookSceneSource(sceneSrc, sceneGuid);
  REQUIRE(cookedScene.isOk());
  const fs::path sceneArtPath = tmpDir / "anim.ascene";
  const fs::path sceneMetaPath = tmpDir / "anim.ascene.meta.txt";
  REQUIRE(writeCookedScene(cookedScene.value(), sceneArtPath.string(), sceneMetaPath.string()).isOk());

  // Assemble catalog.
  std::vector<AssetCatalogRecord> records = {
      AssetCatalogRecord{
          .guid = skinMeshGuid,
          .assetId = assetKey(skinMeshGuid),
          .type = CatalogAssetType::Mesh,
          .source = CatalogSourceId{CatalogRoot::Assets, "meshes/hero.mesh.txt", ""},
          .artifact = "hero.amesh",
          .metadata = "hero.amesh.meta.txt",
          .artifactSchema = kMeshArtifactSchemaVersion,
          .tool = std::string(kImporterVersion),
      },
      AssetCatalogRecord{
          .guid = rigidMeshGuid,
          .assetId = assetKey(rigidMeshGuid),
          .type = CatalogAssetType::Mesh,
          .source = CatalogSourceId{CatalogRoot::Assets, "meshes/prop.mesh.txt", ""},
          .artifact = "prop.amesh",
          .metadata = "prop.amesh.meta.txt",
          .artifactSchema = kMeshArtifactSchemaVersion,
          .tool = std::string(kImporterVersion),
      },
      AssetCatalogRecord{
          .guid = sceneGuid,
          .assetId = assetKey(sceneGuid),
          .type = CatalogAssetType::Scene,
          .source = CatalogSourceId{CatalogRoot::Assets, "scenes/anim.scene.txt", ""},
          .artifact = "anim.ascene",
          .metadata = "anim.ascene.meta.txt",
          .artifactSchema = kSceneArtifactSchemaVersion,
          .tool = std::string(kSceneCookerVersion),
      },
  };
  const fs::path catalogPath = tmpDir / "asset_catalog.txt";
  writeText(catalogPath, serializeAssetCatalog(records));
  const std::string catalogStr = catalogPath.generic_string();

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Atlantis CAPI Anim v1.2 Test";
  cfg.catalog_path = catalogStr.c_str();
  cfg.scene_guid = makeGuid("211c0000-0000-4000-8000-000000000003");
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRuntime* rt = nullptr;
  const int32_t rc = atlantis_rt_create(&cfg, &rt);
  INFO("last_error=" << atlantis_rt_last_error());
  REQUIRE(rc == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  const AtlantisGuid heroGuid = makeGuid("211c0000-0000-4000-8000-000000000101");
  const AtlantisGuid rigidGuid = makeGuid("211c0000-0000-4000-8000-000000000102");

  // Query clip metadata on skinned & rigid entities.
  uint32_t heroClips = 0, rigidClipCount = 0;
  REQUIRE(atlantis_rt_get_animation_clip_count(rt, &heroGuid, &heroClips) == ATLANTIS_RESULT_OK);
  CHECK(heroClips == 2u);
  REQUIRE(atlantis_rt_get_animation_clip_count(rt, &rigidGuid, &rigidClipCount) == ATLANTIS_RESULT_OK);
  CHECK(rigidClipCount == 1u);

  AtlantisAnimationClipInfo info{};
  info.struct_size = sizeof(AtlantisAnimationClipInfo);
  REQUIRE(atlantis_rt_get_animation_clip_info(rt, &heroGuid, 0u, &info) == ATLANTIS_RESULT_OK);
  CHECK(std::string(info.name) == "Wave");
  CHECK(info.duration_seconds == Catch::Approx(1.0f));
  CHECK(info.is_skinned == 1u);
  CHECK(info.joint_count == 2u);

  // Spec 0303 R4 / ADR 0338 D3: C ABI v1.21 additive clip identity query (AtlantisAnimationClipInfo stays frozen).
  char clipIdBuf[64]{};
  char srcGuidBuf[64]{};
  REQUIRE(atlantis_rt_animation_get_clip_identity(rt, &heroGuid, 0u, clipIdBuf, sizeof(clipIdBuf), srcGuidBuf,
                                                  sizeof(srcGuidBuf)) == ATLANTIS_RESULT_OK);
  CHECK(std::string(clipIdBuf) == "clip_capi_hero_wave");
  CHECK(std::string(srcGuidBuf) == "211c0000-0000-4000-8000-00000000aaaa");
  REQUIRE(atlantis_rt_animation_get_clip_identity(rt, &heroGuid, 1u, clipIdBuf, sizeof(clipIdBuf), nullptr, 0u) ==
          ATLANTIS_RESULT_OK);
  CHECK(std::string(clipIdBuf) == "clip_capi_hero_idle");
  CHECK(atlantis_rt_animation_get_clip_identity(rt, &heroGuid, 0u, clipIdBuf, 0u, nullptr, 0u) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_animation_get_clip_identity(rt, &heroGuid, 99u, clipIdBuf, sizeof(clipIdBuf), srcGuidBuf,
                                                sizeof(srcGuidBuf)) == ATLANTIS_RESULT_NOT_FOUND);

  // Struct-size and invalid argument validation.
  AtlantisAnimationClipInfo badInfo{};
  badInfo.struct_size = 4u;
  CHECK(atlantis_rt_get_animation_clip_info(rt, &heroGuid, 0u, &badInfo) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_step_animations(rt, -0.1f) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_play_animation(rt, &heroGuid, "NonExistent", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_NOT_FOUND);

  // Start playback on both skinned and rigid entities, draw at t=0, step to t=0.5s, draw again.
  REQUIRE(atlantis_rt_play_animation(rt, &heroGuid, "Wave", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_play_animation(rt, &rigidGuid, "Slide", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Spec 0311 R4 / ADR 0345 D4: C ABI v1.23 additive animation runtime telemetry validation.
  AtlantisAnimationStats badAnimStats{};
  badAnimStats.struct_size = 8u;
  CHECK(atlantis_rt_animation_get_stats(nullptr, &badAnimStats) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_animation_get_stats(rt, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_animation_get_stats(rt, &badAnimStats) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationStats animStats{};
  animStats.struct_size = sizeof(AtlantisAnimationStats);
  REQUIRE(atlantis_rt_animation_get_stats(rt, &animStats) == ATLANTIS_RESULT_OK);
  CHECK(animStats.active_roots >= 1u);
  CHECK(animStats.total_pose_evaluations >= 1u);
  CHECK(animStats.palette_capacity_bytes > 0u);

  REQUIRE(atlantis_rt_step_animations(rt, 0.5f) == ATLANTIS_RESULT_OK);
  AtlantisAnimationState state{};
  state.struct_size = sizeof(AtlantisAnimationState);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.playing == 1u);
  CHECK(state.time_seconds == Catch::Approx(0.5f).margin(1e-4f));

  // Verify rigid scene-node transform moved along +X to ~1.0 at t=0.5s.
  AtlantisTransform rigidTr{};
  rigidTr.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &rigidGuid, &rigidTr) == ATLANTIS_RESULT_OK);
  CHECK(rigidTr.position[0] == Catch::Approx(1.0f).margin(1e-4f));

  // Cross-fade Hero to Idle, step, draw, and stop cleanly.
  REQUIRE(atlantis_rt_play_animation(rt, &heroGuid, "Idle", 1u, 1.0f, 0.25f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_step_animations(rt, 0.1f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_stop_animation(rt, &heroGuid) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.playing == 0u);

  // Spec 0251 R5: C ABI v1.11 PlayBatch validation, phase offset, restart_if_same_clip, and 24-entity crowd instancing.
  CHECK(atlantis_rt_play_animation_batch(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_play_animation_batch(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationPlayBatchItem badBatchItem{heroGuid, 0u, -0.1f, 1.0f, 0.0f, 1u, 0u, {0u, 0u}};
  CHECK(atlantis_rt_play_animation_batch(rt, &badBatchItem, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAnimationPlayBatchItem badClipItem{heroGuid, 99u, 0.0f, 1.0f, 0.0f, 1u, 0u, {0u, 0u}};
  CHECK(atlantis_rt_play_animation_batch(rt, &badClipItem, 1u) == ATLANTIS_RESULT_NOT_FOUND);

  // Phase offset start_time_seconds=0.35s, then same-clip update with restart_if_same_clip=0 vs 1.
  AtlantisAnimationPlayBatchItem heroPhaseItem{heroGuid, 0u, 0.35f, 1.0f, 0.0f, 1u, 1u, {0u, 0u}};
  REQUIRE(atlantis_rt_play_animation_batch(rt, &heroPhaseItem, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.playing == 1u);
  CHECK(state.clip_index == 0u);
  CHECK(state.time_seconds == Catch::Approx(0.35f).margin(1e-4f));

  AtlantisAnimationPlayBatchItem heroNoRestart{heroGuid, 0u, 0.0f, 1.5f, 0.0f, 1u, 0u, {0u, 0u}};
  REQUIRE(atlantis_rt_play_animation_batch(rt, &heroNoRestart, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.time_seconds == Catch::Approx(0.35f).margin(1e-4f));
  CHECK(state.speed == Catch::Approx(1.5f).margin(1e-4f));

  AtlantisAnimationPlayBatchItem heroRestart{heroGuid, 0u, 0.1f, 1.0f, 0.0f, 1u, 1u, {0u, 0u}};
  REQUIRE(atlantis_rt_play_animation_batch(rt, &heroRestart, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.time_seconds == Catch::Approx(0.1f).margin(1e-4f));

  // Spawn 24 skinned crowd entities (> kCrowdPoseCacheThreshold=16), drive via one PlayBatch, verify coalesced draws!
  std::vector<AtlantisGuid> crowdGuids;
  std::vector<AtlantisAnimationPlayBatchItem> crowdBatch;
  crowdGuids.reserve(24);
  crowdBatch.reserve(24);
  AtlantisGuid rawSkinMeshGuid{};
  std::memcpy(rawSkinMeshGuid.bytes, skinMeshGuid.bytes.data(), 16);
  for (uint32_t i = 0; i < 24u; ++i) {
    char guidStr[40];
    std::snprintf(guidStr, sizeof(guidStr), "211d0000-0000-4000-8000-%012u", i + 10u);
    const AtlantisGuid g = makeGuid(guidStr);
    crowdGuids.push_back(g);
    AtlantisSpawnEntityDesc desc{};
    desc.struct_size = sizeof(AtlantisSpawnEntityDesc);
    desc.entity_guid = g;
    desc.transform.struct_size = sizeof(AtlantisTransform);
    desc.transform.position[0] = -2.0f + 0.18f * static_cast<float>(i);
    desc.transform.position[1] = 0.0f;
    desc.transform.position[2] = -2.5f;
    desc.transform.scale[0] = desc.transform.scale[1] = desc.transform.scale[2] = 0.35f;
    desc.has_mesh = 1u;
    desc.mesh_guid = rawSkinMeshGuid;
    desc.active = 1u;
    uint64_t gen = 0;
    REQUIRE(atlantis_rt_spawn_entity(rt, &desc, &gen) == ATLANTIS_RESULT_OK);
    crowdBatch.push_back(AtlantisAnimationPlayBatchItem{
        g, i % 2u, 0.04f * static_cast<float>(i), 1.0f, 0.0f, 1u, 1u, {0u, 0u}});
  }
  REQUIRE(atlantis_rt_play_animation_batch(rt, crowdBatch.data(), static_cast<uint32_t>(crowdBatch.size())) ==
          ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_step_animations(rt, 0.05f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // All 25 skinned entities (hero + 24 crowd) share one mesh & material -> coalesced to <= 2 main draws (1 skinned + 1 rigid).
  AtlantisRenderStats stats{};
  stats.struct_size = sizeof(AtlantisRenderStats);
  REQUIRE(atlantis_rt_get_render_stats(rt, &stats) == ATLANTIS_RESULT_OK);
  CHECK(stats.submitted_draw_items == 26u);
  CHECK(stats.main_pass_draws <= 2u);

  // Capture PNG at t0 and t1 to verify GPU vertex skinning updates rendered pixels cleanly under Fatal VVL.
  const fs::path png0 = tmpDir / "skin_t0.png";
  const fs::path png1 = tmpDir / "skin_t1.png";
  uint32_t capW = 0, capH = 0;
  REQUIRE(atlantis_rt_capture_frame_png(rt, png0.string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  REQUIRE(atlantis_rt_step_animations(rt, 0.45f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_capture_frame_png(rt, png1.string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(fs::file_size(png0) > 100u);
  CHECK(fs::file_size(png1) > 100u);

  // Spec 0279 R1: C ABI v1.14 live Vulkan batched pose submission coexisting with 24 cached crowd units.
  AtlantisAnimationPoseCommand poseCmd{};
  poseCmd.struct_size = sizeof(AtlantisAnimationPoseCommand);
  poseCmd.entity = heroGuid;
  poseCmd.sample_count = 2u;
  poseCmd.flags = ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC;
  poseCmd.samples[0] = {0u, 0.40f, 0.5f, ATLANTIS_ANIM_POSE_SAMPLE_LOOP};
  poseCmd.samples[1] = {1u, 0.40f, 0.5f, ATLANTIS_ANIM_POSE_SAMPLE_LOOP};
  REQUIRE(atlantis_rt_submit_animation_poses(rt, &poseCmd, 1u) == ATLANTIS_RESULT_OK);
  // Direct play conflict guard while pose-driven; step_animations leaves explicit pose time untouched.
  CHECK(atlantis_rt_play_animation(rt, &heroGuid, "Wave", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_step_animations(rt, 0.1f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_state(rt, &heroGuid, &state) == ATLANTIS_RESULT_OK);
  CHECK(state.time_seconds == Catch::Approx(0.40f).margin(1e-4f));
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  // Release explicit pose mode cleanly via sample_count == 0; direct playback resumes.
  AtlantisAnimationPoseCommand releaseCmd{};
  releaseCmd.struct_size = sizeof(AtlantisAnimationPoseCommand);
  releaseCmd.entity = heroGuid;
  releaseCmd.sample_count = 0u;
  REQUIRE(atlantis_rt_submit_animation_poses(rt, &releaseCmd, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_play_animation(rt, &heroGuid, "Wave", 1u, 1.0f, 0.0f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Spec 0282 A5 R1: C ABI v1.16 live Vulkan joint query, masked layered pose, bone socket & prop attachment under Fatal VVL.
  AtlantisAnimationJointInfo j0{}, j1{};
  j0.struct_size = sizeof(AtlantisAnimationJointInfo);
  j1.struct_size = sizeof(AtlantisAnimationJointInfo);
  REQUIRE(atlantis_rt_get_animation_joint_info(rt, &heroGuid, 0u, &j0) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_animation_joint_info(rt, &heroGuid, 1u, &j1) == ATLANTIS_RESULT_OK);
  CHECK(std::string(j0.name) == "Root");
  CHECK(j0.parent_index == -1);
  CHECK(std::string(j1.name) == "Tip");
  CHECK(j1.parent_index == 0);

  const float tipOnlyMask[2] = {0.0f, 1.0f};
  REQUIRE(atlantis_rt_set_animation_bone_mask(rt, 1u, tipOnlyMask, 2u) == ATLANTIS_RESULT_OK);
  AtlantisAnimationLayeredPoseCommand layeredCmd{};
  layeredCmd.struct_size = sizeof(AtlantisAnimationLayeredPoseCommand);
  layeredCmd.entity = heroGuid;
  layeredCmd.base_sample_count = 1u;
  layeredCmd.flags = ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC;
  layeredCmd.base_samples[0] = {1u, 0.0f, 1.0f, ATLANTIS_ANIM_POSE_SAMPLE_LOOP};    // Idle (Tip X = 0.0)
  layeredCmd.overlay_sample_count = 1u;
  layeredCmd.overlay_mask_id = 1u;
  layeredCmd.overlay_weight = 1.0f;
  layeredCmd.overlay_mode = ATLANTIS_ANIM_OVERLAY_MODE_OVERRIDE;
  layeredCmd.overlay_samples[0] = {0u, 1.0f, 1.0f, 0u};                             // Wave @ t=1.0 (Tip X = 1.5)
  REQUIRE(atlantis_rt_submit_animation_layered_poses(rt, &layeredCmd, 1u) == ATLANTIS_RESULT_OK);

  AtlantisAnimationSocketDesc sockDesc{};
  sockDesc.struct_size = sizeof(AtlantisAnimationSocketDesc);
  sockDesc.entity = heroGuid;
  std::memcpy(sockDesc.socket_name, "TipSocket", 10u);
  sockDesc.joint_index = 1u;
  sockDesc.local_position[0] = 0.0f;
  sockDesc.local_position[1] = 0.25f;
  sockDesc.local_position[2] = 0.0f;
  sockDesc.local_rotation_xyzw[3] = 1.0f;
  sockDesc.local_scale[0] = sockDesc.local_scale[1] = sockDesc.local_scale[2] = 1.0f;
  REQUIRE(atlantis_rt_set_animation_socket(rt, &sockDesc) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_attach_entity_to_socket(rt, &heroGuid, "TipSocket", &rigidGuid) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Hero world X = -0.8, Tip overlay Wave(1.0) = (1.5, 1.0, 0), local offset = (0, 0.25, 0) -> socket = (0.7, 1.25, 0)!
  AtlantisAnimationSocketPose sockPose{};
  sockPose.struct_size = sizeof(AtlantisAnimationSocketPose);
  REQUIRE(atlantis_rt_get_animation_socket_pose(rt, &heroGuid, "TipSocket", &sockPose) == ATLANTIS_RESULT_OK);
  CHECK(sockPose.valid == 1u);
  CHECK(sockPose.transform.position[0] == Catch::Approx(0.7f).margin(1e-3f));
  CHECK(sockPose.transform.position[1] == Catch::Approx(1.25f).margin(1e-3f));
  // Attached prop entity automatically synced to exact socket world transform during run_frame()!
  REQUIRE(atlantis_rt_get_entity_transform(rt, &rigidGuid, &rigidTr) == ATLANTIS_RESULT_OK);
  CHECK(rigidTr.position[0] == Catch::Approx(0.7f).margin(1e-3f));
  CHECK(rigidTr.position[1] == Catch::Approx(1.25f).margin(1e-3f));
  REQUIRE(atlantis_rt_attach_entity_to_socket(rt, nullptr, nullptr, &rigidGuid) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_remove_animation_socket(rt, &heroGuid, "TipSocket") == ATLANTIS_RESULT_OK);

  // Destroying a skinned entity needs no per-entity buffer teardown or waitIdle.
  REQUIRE(atlantis_rt_destroy_entity(rt, &crowdGuids.front(), 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
  fs::remove_all(tmpDir, ec);
}

TEST_CASE("live Vulkan runtime C ABI v1.3 HUD overlay and WAV audio playback", "[runtime_capi][gpu][hud_audio]") {
  namespace fs = std::filesystem;
  const fs::path tmpDir = fs::temp_directory_path() / "atlantis_capi_hud_audio_v13";
  std::error_code ec;
  fs::remove_all(tmpDir, ec);
  REQUIRE(fs::create_directories(tmpDir, ec));

  // Write a tiny valid 16-bit mono PCM WAV file (256 samples at 22050 Hz).
  const fs::path wavPath = tmpDir / "beep.wav";
  {
    std::vector<uint8_t> wav(44u + 512u, 0u);
    std::memcpy(wav.data() + 0, "RIFF", 4);
    const uint32_t riffSz = static_cast<uint32_t>(wav.size() - 8u);
    std::memcpy(wav.data() + 4, &riffSz, 4);
    std::memcpy(wav.data() + 8, "WAVEfmt ", 8);
    const uint32_t fmtSz = 16u, sr = 22050u, byteRate = 44100u, dataSz = 512u;
    const uint16_t pcm = 1u, ch = 1u, align = 2u, bits = 16u;
    std::memcpy(wav.data() + 16, &fmtSz, 4);
    std::memcpy(wav.data() + 20, &pcm, 2);
    std::memcpy(wav.data() + 22, &ch, 2);
    std::memcpy(wav.data() + 24, &sr, 4);
    std::memcpy(wav.data() + 28, &byteRate, 4);
    std::memcpy(wav.data() + 32, &align, 2);
    std::memcpy(wav.data() + 34, &bits, 2);
    std::memcpy(wav.data() + 36, "data", 4);
    std::memcpy(wav.data() + 40, &dataSz, 4);
    std::ofstream out(wavPath, std::ios::binary);
    REQUIRE(out.is_open());
    out.write(reinterpret_cast<const char*>(wav.data()), static_cast<std::streamsize>(wav.size()));
  }

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Atlantis CAPI HUD+Audio v1.3 Test";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create(&cfg, &rt) == ATLANTIS_RESULT_OK);

  // Spec 0243 R2/R3: before frame 0 renders, stats report frame_index == 0 and capture returns REFUSED.
  {
    AtlantisRenderStats preStats{};
    preStats.struct_size = sizeof(AtlantisRenderStats);
    REQUIRE(atlantis_rt_get_render_stats(rt, &preStats) == ATLANTIS_RESULT_OK);
    CHECK(preStats.frame_index == 0u);
    CHECK(preStats.active_present_mode == ATLANTIS_PRESENT_MODE_FIFO);
    CHECK(atlantis_rt_capture_frame_png(rt, "pre_frame.png", nullptr, nullptr) == ATLANTIS_RESULT_REFUSED);
  }

  uint32_t vw = 0, vh = 0;
  REQUIRE(atlantis_rt_get_viewport_extent(rt, &vw, &vh) == ATLANTIS_RESULT_OK);
  CHECK(vw > 0u);
  CHECK(vh > 0u);

  AtlantisHudCommand cmds[2]{};
  cmds[0].struct_size = sizeof(AtlantisHudCommand);
  cmds[0].kind = ATLANTIS_HUD_RECT;
  cmds[0].x = 24.0f; cmds[0].y = 24.0f; cmds[0].w = 240.0f; cmds[0].h = 64.0f;
  cmds[0].thickness_or_scale = 1.0f;
  cmds[0].color[0] = 0.1f; cmds[0].color[1] = 0.2f; cmds[0].color[2] = 0.3f; cmds[0].color[3] = 0.9f;

  cmds[1].struct_size = sizeof(AtlantisHudCommand);
  cmds[1].kind = ATLANTIS_HUD_TEXT;
  cmds[1].x = 36.0f; cmds[1].y = 44.0f; cmds[1].thickness_or_scale = 2.0f;
  cmds[1].color[0] = 1.0f; cmds[1].color[1] = 1.0f; cmds[1].color[2] = 1.0f; cmds[1].color[3] = 1.0f;
  std::memcpy(cmds[1].text_utf8, "CRYSTALS: 3/10", 15);

  REQUIRE(atlantis_rt_set_hud_commands(rt, cmds, 2u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_hud_commands(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Audio WAV load, volume buses, SFX/BGM playback, status, stop, unload.
  const std::string wavStr = wavPath.generic_string();
  uint32_t clipId = 0u;
  REQUIRE(atlantis_rt_audio_load_wav(rt, wavStr.c_str(), &clipId) == ATLANTIS_RESULT_OK);
  CHECK(clipId != 0u);
  REQUIRE(atlantis_rt_audio_set_bus_volume(rt, ATLANTIS_AUDIO_BUS_MASTER, 0.15f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_set_bus_volume(rt, ATLANTIS_AUDIO_BUS_SFX, 0.5f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_set_bus_volume(rt, ATLANTIS_AUDIO_BUS_BGM, 0.4f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_play_sfx(rt, clipId, 0.8f, 1.0f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_play_sfx_panned(rt, clipId, 0.8f, 1.0f, -0.6f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_play_sfx_panned(rt, clipId, 0.8f, 1.0f, 0.6f) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_audio_play_sfx_panned(rt, clipId, 0.8f, 1.0f, std::numeric_limits<float>::quiet_NaN()) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_audio_play_sfx_panned(rt, 999999u, 0.8f, 1.0f, 0.5f) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_audio_play_bgm(rt, clipId, 1u, 0.5f) == ATLANTIS_RESULT_OK);

  AtlantisAudioStatus st{};
  st.struct_size = sizeof(AtlantisAudioStatus);
  REQUIRE(atlantis_rt_audio_get_status(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(st.bgm_playing == 1u);
  CHECK(st.master_volume == Catch::Approx(0.15f));
  CHECK(st.sfx_volume == Catch::Approx(0.5f));
  CHECK(st.bgm_volume == Catch::Approx(0.4f));

  REQUIRE(atlantis_rt_audio_stop_bgm(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_audio_get_status(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(st.bgm_playing == 0u);
  REQUIRE(atlantis_rt_audio_unload(rt, clipId) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
  fs::remove_all(tmpDir, ec);
}

TEST_CASE("live Vulkan runtime C ABI v1.4 catalog scene switch and clean restart", "[runtime_capi][gpu][scene_switch]") {
  const AtlantisGuid sceneA = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  const AtlantisGuid sceneB = makeGuid("263b35a6-e487-4380-aa77-5591d9911611");  // scenes/emissive_demo.scene.txt
  const AtlantisGuid unknownScene = makeGuid("21500000-0000-4000-8000-00000000dead");
  const AtlantisGuid entityA = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");  // initial (-1.3, 1.0, 1.3)
  const AtlantisGuid entityB = makeGuid("4212ffad-ebb0-48b8-a406-94896199afd0");  // initial (-4.4, 0.0, 0.0)

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Atlantis CAPI Scene Switch v1.4 Test";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = sceneA;
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create(&cfg, &rt) == ATLANTIS_RESULT_OK);

  // Spec 0243 R2/R3: before frame 0 renders, stats report frame_index == 0 and capture returns REFUSED.
  {
    AtlantisRenderStats preStats{};
    preStats.struct_size = sizeof(AtlantisRenderStats);
    REQUIRE(atlantis_rt_get_render_stats(rt, &preStats) == ATLANTIS_RESULT_OK);
    CHECK(preStats.frame_index == 0u);
    CHECK(preStats.active_present_mode == ATLANTIS_PRESENT_MODE_FIFO);
    CHECK(atlantis_rt_capture_frame_png(rt, "pre_frame.png", nullptr, nullptr) == ATLANTIS_RESULT_REFUSED);
  }

  AtlantisSceneState st{};
  st.struct_size = sizeof(AtlantisSceneState);
  REQUIRE(atlantis_rt_get_scene_state(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(std::memcmp(st.scene_guid.bytes, sceneA.bytes, 16) == 0);
  CHECK(st.generation == 0u);

  // Struct-size and catalog membership validation.
  AtlantisSceneState badSt{};
  badSt.struct_size = 4u;
  CHECK(atlantis_rt_get_scene_state(rt, &badSt) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  uint8_t found = 0u;
  REQUIRE(atlantis_rt_has_scene(rt, &sceneA, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 1u);
  REQUIRE(atlantis_rt_has_scene(rt, &sceneB, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 1u);
  REQUIRE(atlantis_rt_has_scene(rt, &unknownScene, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 0u);

  // Mutate Scene A entity, draw a frame, then switch to Scene B.
  AtlantisTransform moved{};
  moved.struct_size = sizeof(AtlantisTransform);
  moved.position[0] = 9.5f; moved.position[1] = 4.0f; moved.position[2] = -2.0f;
  moved.scale[0] = 1.0f; moved.scale[1] = 1.0f; moved.scale[2] = 1.0f;
  REQUIRE(atlantis_rt_set_entity_transform(rt, &entityA, &moved) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_apply_world_commands(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_load_scene(rt, &sceneB) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_scene_state(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(std::memcmp(st.scene_guid.bytes, sceneB.bytes, 16) == 0);
  CHECK(st.generation == 1u);
  REQUIRE(atlantis_rt_find_entity(rt, &entityA, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 0u);
  REQUIRE(atlantis_rt_find_entity(rt, &entityB, &found) == ATLANTIS_RESULT_OK);
  CHECK(found == 1u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Failed switch must leave Scene B intact with generation unchanged.
  CHECK(atlantis_rt_load_scene(rt, &unknownScene) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_get_scene_state(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(std::memcmp(st.scene_guid.bytes, sceneB.bytes, 16) == 0);
  CHECK(st.generation == 1u);

  // Switch back to Scene A and verify pristine authored position restored.
  REQUIRE(atlantis_rt_load_scene(rt, &sceneA) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_scene_state(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(std::memcmp(st.scene_guid.bytes, sceneA.bytes, 16) == 0);
  CHECK(st.generation == 2u);
  AtlantisTransform restored{};
  restored.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &entityA, &restored) == ATLANTIS_RESULT_OK);
  CHECK(restored.position[0] == Catch::Approx(-1.3f).margin(1e-4f));
  CHECK(restored.position[1] == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(restored.position[2] == Catch::Approx(1.3f).margin(1e-4f));

  // Mutate again and perform clean restart (reload same Scene A).
  REQUIRE(atlantis_rt_set_entity_transform(rt, &entityA, &moved) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_apply_world_commands(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_load_scene(rt, &sceneA) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_scene_state(rt, &st) == ATLANTIS_RESULT_OK);
  CHECK(st.generation == 3u);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &entityA, &restored) == ATLANTIS_RESULT_OK);
  CHECK(restored.position[0] == Catch::Approx(-1.3f).margin(1e-4f));
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("live Vulkan runtime C ABI v1.5 entity lifecycle, active state, and generation checks",
          "[runtime_capi][gpu][entity_lifecycle]") {
  const AtlantisGuid sceneA = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  const AtlantisGuid existingEntity = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");
  const AtlantisGuid missingEntity = makeGuid("21900000-0000-4000-8000-00000000dead");
  const AtlantisGuid spawnedGuid = makeGuid("21900000-0000-4000-8000-000000000001");
  const AtlantisGuid inactiveSpawnGuid = makeGuid("21900000-0000-4000-8000-000000000002");

  // Locate a valid Mesh AssetGuid from the catalog and the scene's active camera EntityGuid.
  const auto catalog = atlantis::asset_system::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(catalog.isOk());
  AtlantisGuid catalogMeshGuid{};
  bool foundMesh = false;
  for (const auto& rec : catalog.value().records()) {
    if (rec.type == atlantis::asset_system::CatalogAssetType::Mesh) {
      for (std::size_t i = 0; i < 16; ++i) catalogMeshGuid.bytes[i] = static_cast<uint8_t>(rec.guid.bytes[i]);
      foundMesh = true;
      break;
    }
  }
  REQUIRE(foundMesh);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Atlantis CAPI Lifecycle v1.5 Test";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = sceneA;
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create(&cfg, &rt) == ATLANTIS_RESULT_OK);

  // Spec 0243 R2/R3: before frame 0 renders, stats report frame_index == 0 and capture returns REFUSED.
  {
    AtlantisRenderStats preStats{};
    preStats.struct_size = sizeof(AtlantisRenderStats);
    REQUIRE(atlantis_rt_get_render_stats(rt, &preStats) == ATLANTIS_RESULT_OK);
    CHECK(preStats.frame_index == 0u);
    CHECK(preStats.active_present_mode == ATLANTIS_PRESENT_MODE_FIFO);
    CHECK(atlantis_rt_capture_frame_png(rt, "pre_frame.png", nullptr, nullptr) == ATLANTIS_RESULT_REFUSED);
  }

  // Initial seeded entity has generation >= 1 and active == 1; unknown entity is not alive.
  uint8_t alive = 0u, active = 0u;
  uint64_t initialGen = 0u;
  REQUIRE(atlantis_rt_get_entity_generation(rt, &existingEntity, &alive, &initialGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 1u);
  CHECK(initialGen >= 1u);
  REQUIRE(atlantis_rt_get_entity_active(rt, &existingEntity, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 1u);

  uint64_t missingGen = 99u;
  REQUIRE(atlantis_rt_get_entity_generation(rt, &missingEntity, &alive, &missingGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 0u);
  CHECK(missingGen == 0u);
  CHECK(atlantis_rt_get_entity_active(rt, &missingEntity, &active) == ATLANTIS_RESULT_NOT_FOUND);

  // Active toggle validates generation and skips inactive renderables cleanly during Vulkan frames.
  CHECK(atlantis_rt_set_entity_active(rt, &existingEntity, 0u, initialGen + 99u) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(atlantis_rt_set_entity_active(rt, &existingEntity, 0u, initialGen) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_active(rt, &existingEntity, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 0u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_entity_active(rt, &existingEntity, 1u, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_active(rt, &existingEntity, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 1u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Spawn dynamic mesh entity, verify transform, active state, and Vulkan frame rendering.
  AtlantisSpawnEntityDesc desc{};
  desc.struct_size = sizeof(AtlantisSpawnEntityDesc);
  desc.entity_guid = spawnedGuid;
  desc.transform.struct_size = sizeof(AtlantisTransform);
  desc.transform.position[0] = 1.25f;
  desc.transform.position[1] = 0.75f;
  desc.transform.position[2] = -0.5f;
  desc.transform.scale[0] = 1.0f;
  desc.transform.scale[1] = 1.0f;
  desc.transform.scale[2] = 1.0f;
  desc.has_mesh = 1u;
  desc.active = 1u;
  desc.mesh_guid = catalogMeshGuid;

  uint64_t spawnGen1 = 0u;
  REQUIRE(atlantis_rt_spawn_entity(rt, &desc, &spawnGen1) == ATLANTIS_RESULT_OK);
  CHECK(spawnGen1 > initialGen);
  REQUIRE(atlantis_rt_get_entity_generation(rt, &spawnedGuid, &alive, &missingGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 1u);
  CHECK(missingGen == spawnGen1);
  REQUIRE(atlantis_rt_get_entity_active(rt, &spawnedGuid, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 1u);
  AtlantisTransform spawnedTr{};
  spawnedTr.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &spawnedGuid, &spawnedTr) == ATLANTIS_RESULT_OK);
  CHECK(spawnedTr.position[0] == Catch::Approx(1.25f).margin(1e-5f));
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Duplicate GUID, unknown catalog mesh, and bad struct_size must be refused without mutating state.
  CHECK(atlantis_rt_spawn_entity(rt, &desc, &missingGen) == ATLANTIS_RESULT_REFUSED);
  AtlantisSpawnEntityDesc badMeshDesc = desc;
  badMeshDesc.entity_guid = makeGuid("21900000-0000-4000-8000-000000000099");
  badMeshDesc.mesh_guid = missingEntity;
  CHECK(atlantis_rt_spawn_entity(rt, &badMeshDesc, &missingGen) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_get_entity_generation(rt, &badMeshDesc.entity_guid, &alive, &missingGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 0u);

  // Spawn an initially inactive entity, verify inactive flag, then activate it.
  AtlantisSpawnEntityDesc inactiveDesc = desc;
  inactiveDesc.entity_guid = inactiveSpawnGuid;
  inactiveDesc.active = 0u;
  uint64_t inactiveGen = 0u;
  REQUIRE(atlantis_rt_spawn_entity(rt, &inactiveDesc, &inactiveGen) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_active(rt, &inactiveSpawnGuid, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 0u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Destroy rejects stale generation, succeeds on matching generation, and re-spawn increments generation.
  CHECK(atlantis_rt_destroy_entity(rt, &spawnedGuid, spawnGen1 + 1u) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(atlantis_rt_destroy_entity(rt, &spawnedGuid, spawnGen1) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_generation(rt, &spawnedGuid, &alive, &missingGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 0u);
  CHECK(missingGen == 0u);
  CHECK(atlantis_rt_destroy_entity(rt, &spawnedGuid, 0u) == ATLANTIS_RESULT_NOT_FOUND);

  uint64_t spawnGen2 = 0u;
  REQUIRE(atlantis_rt_spawn_entity(rt, &desc, &spawnGen2) == ATLANTIS_RESULT_OK);
  CHECK(spawnGen2 > spawnGen1);
  // Stale handle (spawnGen1) must not mutate or destroy the new entity sharing spawnedGuid.
  CHECK(atlantis_rt_set_entity_active(rt, &spawnedGuid, 0u, spawnGen1) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_destroy_entity(rt, &spawnedGuid, spawnGen1) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(atlantis_rt_get_entity_active(rt, &spawnedGuid, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 1u);

  // Refusal to destroy active camera entity (node 8 of integrated_showcase_demo).
  const AtlantisGuid activeCam = makeGuid("49cb0605-ee2a-4a3b-a0e7-2e1139d11828");
  uint8_t camAlive = 0u;
  uint64_t camGen = 0u;
  REQUIRE(atlantis_rt_get_entity_generation(rt, &activeCam, &camAlive, &camGen) == ATLANTIS_RESULT_OK);
  REQUIRE(camAlive == 1u);
  CHECK(atlantis_rt_destroy_entity(rt, &activeCam, 0u) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_destroy_entity(rt, &activeCam, camGen) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(atlantis_rt_get_entity_generation(rt, &activeCam, &camAlive, &camGen) == ATLANTIS_RESULT_OK);
  CHECK(camAlive == 1u);

  // Scene reload resets inactive state and retires pre-reload generations.
  REQUIRE(atlantis_rt_set_entity_active(rt, &existingEntity, 0u, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_load_scene(rt, &sceneA) == ATLANTIS_RESULT_OK);
  uint64_t reloadedGen = 0u;
  REQUIRE(atlantis_rt_get_entity_generation(rt, &existingEntity, &alive, &reloadedGen) == ATLANTIS_RESULT_OK);
  CHECK(alive == 1u);
  CHECK(reloadedGen > spawnGen2);
  REQUIRE(atlantis_rt_get_entity_active(rt, &existingEntity, &active) == ATLANTIS_RESULT_OK);
  CHECK(active == 1u);
  CHECK(atlantis_rt_set_entity_active(rt, &existingEntity, 0u, initialGen) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Spec 0227 R2/R3: v1.6 batched FIFO lifecycle (Spawn -> CheckExists -> SetActive -> Destroy -> Re-Spawn) & state query.
  const AtlantisGuid batchSpawnA = makeGuid("22700000-0000-4000-8000-000000000001");
  const AtlantisGuid batchSpawnB = makeGuid("22700000-0000-4000-8000-000000000002");
  AtlantisTransform batchTr{};
  batchTr.struct_size = sizeof(AtlantisTransform);
  batchTr.position[0] = 3.0f;
  batchTr.position[1] = 1.5f;
  batchTr.position[2] = -2.0f;
  batchTr.scale[0] = 1.0f;
  batchTr.scale[1] = 1.0f;
  batchTr.scale[2] = 1.0f;

  AtlantisLifecycleCommand batchOps[7]{};
  for (auto& op : batchOps) op.struct_size = sizeof(AtlantisLifecycleCommand);
  batchOps[0].kind = ATLANTIS_LIFECYCLE_SPAWN;
  batchOps[0].entity_guid = batchSpawnA;
  batchOps[0].transform = batchTr;
  batchOps[0].active = 1u;
  batchOps[1].kind = ATLANTIS_LIFECYCLE_SPAWN;
  batchOps[1].entity_guid = batchSpawnB;
  batchOps[1].transform = batchTr;
  batchOps[1].active = 0u;
  batchOps[2].kind = ATLANTIS_LIFECYCLE_CHECK_EXISTS;
  batchOps[2].entity_guid = batchSpawnA;
  batchOps[3].kind = ATLANTIS_LIFECYCLE_DESTROY;
  batchOps[3].entity_guid = batchSpawnA;
  batchOps[4].kind = ATLANTIS_LIFECYCLE_CHECK_EXISTS;
  batchOps[4].entity_guid = batchSpawnA;
  batchOps[5].kind = ATLANTIS_LIFECYCLE_DESTROY;
  batchOps[5].entity_guid = activeCam;  // protected active camera must be refused
  batchOps[6].kind = ATLANTIS_LIFECYCLE_SET_ACTIVE;
  batchOps[6].entity_guid = batchSpawnB;
  batchOps[6].active = 1u;

  uint8_t applied[7]{};
  REQUIRE(atlantis_rt_execute_lifecycle_batch(rt, batchOps, applied, 7u) == ATLANTIS_RESULT_OK);
  CHECK(applied[0] == 1u);
  CHECK(applied[1] == 1u);
  CHECK(applied[2] == 1u);
  CHECK(applied[3] == 1u);
  CHECK(applied[4] == 0u);
  CHECK(applied[5] == 0u);
  CHECK(applied[6] == 1u);

  const AtlantisGuid stateGuids[3] = {batchSpawnA, batchSpawnB, existingEntity};
  uint8_t stateFlags[3]{};
  AtlantisTransform stateTrs[3]{};
  for (auto& t : stateTrs) t.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_states(rt, stateGuids, stateFlags, stateTrs, 3u) == ATLANTIS_RESULT_OK);
  CHECK(stateFlags[0] == 0u);
  CHECK(stateFlags[1] == (ATLANTIS_ENTITY_STATE_EXISTS | ATLANTIS_ENTITY_STATE_ACTIVE));
  CHECK(stateTrs[1].position[0] == Catch::Approx(3.0f).margin(1e-5f));
  CHECK(stateFlags[2] == (ATLANTIS_ENTITY_STATE_EXISTS | ATLANTIS_ENTITY_STATE_ACTIVE));

  // Spec 0235 R1: live C ABI v1.8 multi-touch edge lifecycle and pause/resume flags.
  uint32_t lcFlags = 0u;
  REQUIRE(atlantis_rt_get_lifecycle_state(rt, &lcFlags) == ATLANTIS_RESULT_OK);
  CHECK((lcFlags & ATLANTIS_LIFECYCLE_PAUSED) == 0u);
  CHECK((lcFlags & ATLANTIS_LIFECYCLE_SURFACE_READY) != 0u);

  REQUIRE(atlantis_rt_inject_touch(rt, 7, ATLANTIS_TOUCH_BEGAN, 100.0f, 200.0f, 0.9f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_inject_touch(rt, 8, ATLANTIS_TOUCH_BEGAN, 500.0f, 300.0f, 1.0f) == ATLANTIS_RESULT_OK);
  AtlantisTouchSnapshot tSnap{};
  tSnap.struct_size = sizeof(AtlantisTouchSnapshot);
  REQUIRE(atlantis_rt_poll_touches(rt, 1u, &tSnap) == ATLANTIS_RESULT_OK);
  REQUIRE(tSnap.count == 2u);
  CHECK(tSnap.touches[0].touch_id == 7);
  CHECK(tSnap.touches[0].phase == ATLANTIS_TOUCH_BEGAN);
  REQUIRE(atlantis_rt_inject_touch(rt, 7, ATLANTIS_TOUCH_MOVED, 125.0f, 210.0f, 0.9f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_inject_touch(rt, 8, ATLANTIS_TOUCH_ENDED, 500.0f, 300.0f, 0.0f) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_poll_touches(rt, 1u, &tSnap) == ATLANTIS_RESULT_OK);
  REQUIRE(tSnap.count == 2u);
  CHECK(tSnap.touches[0].phase == ATLANTIS_TOUCH_MOVED);
  CHECK(tSnap.touches[0].dx == Catch::Approx(25.0f));
  CHECK(tSnap.touches[1].phase == ATLANTIS_TOUCH_ENDED);

  // Pause clears active touches and sets PAUSED; Resume clears PAUSED.
  REQUIRE(atlantis_rt_notify_lifecycle(rt, ATLANTIS_LIFECYCLE_EVENT_PAUSE) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_lifecycle_state(rt, &lcFlags) == ATLANTIS_RESULT_OK);
  CHECK((lcFlags & ATLANTIS_LIFECYCLE_PAUSED) != 0u);
  REQUIRE(atlantis_rt_poll_touches(rt, 1u, &tSnap) == ATLANTIS_RESULT_OK);
  CHECK(tSnap.count == 0u);
  REQUIRE(atlantis_rt_notify_lifecycle(rt, ATLANTIS_LIFECYCLE_EVENT_RESUME) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_lifecycle_state(rt, &lcFlags) == ATLANTIS_RESULT_OK);
  CHECK((lcFlags & ATLANTIS_LIFECYCLE_PAUSED) == 0u);

  // Spec 0238 R4: live C ABI v1.9 batched UI texture upload, submission, safe-area override, and VVL-clean draw.
  AtlantisSafeAreaInsets sa{};
  sa.struct_size = sizeof(AtlantisSafeAreaInsets);
  REQUIRE(atlantis_rt_get_safe_area_insets(rt, &sa) == ATLANTIS_RESULT_OK);
  CHECK(sa.left == Catch::Approx(0.0f));
  AtlantisSafeAreaInsets saOverride{sizeof(AtlantisSafeAreaInsets), 48.0f, 12.0f, 48.0f, 24.0f};
  REQUIRE(atlantis_rt_set_safe_area_insets_override(rt, 1u, &saOverride) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_safe_area_insets(rt, &sa) == ATLANTIS_RESULT_OK);
  CHECK(sa.left == Catch::Approx(48.0f));
  CHECK(sa.bottom == Catch::Approx(24.0f));
  REQUIRE(atlantis_rt_set_safe_area_insets_override(rt, 0u, nullptr) == ATLANTIS_RESULT_OK);

  const uint8_t texPixels[4 * 4 * 4] = {
      255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
      255, 255, 255, 255, 64,  200, 255, 255, 64,  200, 255, 255, 255, 255, 255, 255,
      255, 255, 255, 255, 64,  200, 255, 255, 64,  200, 255, 255, 255, 255, 255, 255,
      255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
  };
  uint32_t uiTex = 0u;
  REQUIRE(atlantis_rt_ui_upload_texture_rgba8(rt, 4u, 4u, texPixels, sizeof(texPixels), ATLANTIS_UI_FILTER_LINEAR,
                                              &uiTex) == ATLANTIS_RESULT_OK);
  REQUIRE(uiTex != 0u);
  const AtlantisUiVertex uiVerts[4] = {
      {24.0f, 24.0f, 0.0f, 0.0f, 1.0f, 1.0f, 1.0f, 0.9f},
      {224.0f, 24.0f, 1.0f, 0.0f, 1.0f, 1.0f, 1.0f, 0.9f},
      {224.0f, 84.0f, 1.0f, 1.0f, 1.0f, 1.0f, 1.0f, 0.9f},
      {24.0f, 84.0f, 0.0f, 1.0f, 1.0f, 1.0f, 1.0f, 0.9f},
  };
  const uint32_t uiIdxs[6] = {0u, 1u, 2u, 0u, 2u, 3u};
  const AtlantisUiBatchCommand uiBatch = {0u, 6u, uiTex, ATLANTIS_UI_BLEND_ALPHA, 24, 24, 200u, 60u};
  const AtlantisUiBatchSubmission uiSub = {sizeof(AtlantisUiBatchSubmission), 1280u, 720u, 4u, uiVerts, 6u, 1u, uiIdxs,
                                           &uiBatch};
  REQUIRE(atlantis_rt_ui_submit_batches(rt, &uiSub) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Spec 0243 R1-R3: C ABI v1.10 present mode, frame GPU timing, render stats, and atomic PNG capture.
  CHECK(atlantis_rt_set_present_mode(rt, 99u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_capture_frame_png(rt, "", nullptr, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  REQUIRE(atlantis_rt_set_gpu_timing_enabled(rt, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_present_mode(rt, ATLANTIS_PRESENT_MODE_IMMEDIATE) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  AtlantisRenderStats renderStats{};
  renderStats.struct_size = sizeof(AtlantisRenderStats);
  REQUIRE(atlantis_rt_get_render_stats(rt, &renderStats) == ATLANTIS_RESULT_OK);
  CHECK(renderStats.frame_index >= 2u);
  CHECK(renderStats.viewport_width > 0u);
  CHECK(renderStats.viewport_height > 0u);
  CHECK(renderStats.submitted_draw_items > 0u);
  CHECK(renderStats.main_pass_draws > 0u);
  CHECK(renderStats.ui_batch_count == 1u);
  CHECK(renderStats.cpu_frame_ms >= 0.0f);
  CHECK(renderStats.cpu_record_submit_ms >= 0.0f);
  CHECK(renderStats.present_wait_ms >= 0.0f);
  CHECK((renderStats.active_present_mode == ATLANTIS_PRESENT_MODE_IMMEDIATE ||
         renderStats.active_present_mode == ATLANTIS_PRESENT_MODE_MAILBOX ||
         renderStats.active_present_mode == ATLANTIS_PRESENT_MODE_FIFO));
  if (renderStats.gpu_timing_supported != 0u) {
    CHECK(renderStats.gpu_timing_valid == 1u);
    CHECK(renderStats.gpu_frame_ms >= 0.0f);
  }

  const std::filesystem::path capDir =
      std::filesystem::temp_directory_path() / "atlantis_capi_spec0243_capture";
  std::error_code capEc;
  std::filesystem::remove_all(capDir, capEc);
  const std::filesystem::path capPng = capDir / "sub" / "frame_ui.png";
  uint32_t capW = 0u, capH = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, capPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(capW == renderStats.viewport_width);
  CHECK(capH == renderStats.viewport_height);
  {
    std::ifstream in(capPng, std::ios::binary);
    REQUIRE(in.good());
    std::array<unsigned char, 8> sig{};
    in.read(reinterpret_cast<char*>(sig.data()), static_cast<std::streamsize>(sig.size()));
    const std::array<unsigned char, 8> kPngSig{0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A};
    CHECK(sig == kPngSig);
  }
  std::filesystem::remove_all(capDir, capEc);

  REQUIRE(atlantis_rt_set_present_mode(rt, ATLANTIS_PRESENT_MODE_FIFO) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_render_stats(rt, &renderStats) == ATLANTIS_RESULT_OK);
  CHECK(renderStats.active_present_mode == ATLANTIS_PRESENT_MODE_FIFO);

  REQUIRE(atlantis_rt_ui_submit_batches(rt, nullptr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_ui_release_texture(rt, uiTex) == ATLANTIS_RESULT_OK);

  // Spec 0274 R5: C ABI v1.13 projected ground decals texture upload/release, validation, live render & PNG capture.
  uint32_t decalTex = 0u;
  CHECK(atlantis_rt_decal_upload_texture_rgba8(rt, 0u, 4u, texPixels, sizeof(texPixels), ATLANTIS_UI_FILTER_LINEAR,
                                               &decalTex) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_decal_release_texture(rt, 0u) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_decal_upload_texture_rgba8(rt, 4u, 4u, texPixels, sizeof(texPixels), ATLANTIS_UI_FILTER_LINEAR,
                                                 &decalTex) == ATLANTIS_RESULT_OK);
  REQUIRE(decalTex != 0u);

  AtlantisProjectedDecal badDecal{};
  badDecal.struct_size = 4u;  // wrong struct_size
  CHECK(atlantis_rt_set_projected_decals(rt, &badDecal, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_projected_decals(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisProjectedDecal decals[2]{};
  decals[0].struct_size = sizeof(AtlantisProjectedDecal);
  decals[0].position[0] = 0.0f; decals[0].position[1] = 0.0f; decals[0].position[2] = 0.0f;
  decals[0].half_extents[0] = 2.0f; decals[0].half_extents[1] = 1.5f; decals[0].half_extents[2] = 2.0f;
  decals[0].color[0] = 0.2f; decals[0].color[1] = 1.6f; decals[0].color[2] = 0.3f; decals[0].color[3] = 0.9f;
  decals[0].shape_params[0] = 0.32f; decals[0].shape_params[1] = 12.0f; decals[0].shape_params[2] = 0.0f;
  decals[0].normal_fade_min = 0.25f;
  decals[0].vertical_fade = 0.15f;
  decals[0].uv_scale[0] = 1.0f; decals[0].uv_scale[1] = 1.0f;
  decals[0].shape = ATLANTIS_DECAL_SHAPE_DASHED_RING;
  decals[0].blend_mode = ATLANTIS_DECAL_BLEND_ALPHA;
  decals[0].texture_handle = 0u;
  decals[0].sort_order = 0;

  decals[1] = decals[0];
  decals[1].position[0] = 1.5f;
  decals[1].shape = ATLANTIS_DECAL_SHAPE_QUAD;
  decals[1].blend_mode = ATLANTIS_DECAL_BLEND_ADDITIVE;
  decals[1].texture_handle = decalTex;
  decals[1].sort_order = 10;

  REQUIRE(atlantis_rt_set_projected_decals(rt, decals, 2u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const std::filesystem::path decalCapPng = capDir / "frame_decals.png";
  REQUIRE(atlantis_rt_capture_frame_png(rt, decalCapPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  std::filesystem::remove_all(capDir, capEc);

  REQUIRE(atlantis_rt_set_projected_decals(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_decal_release_texture(rt, decalTex) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_decal_release_texture(rt, decalTex) == ATLANTIS_RESULT_NOT_FOUND);

  // Spec 0281 R4: C ABI v1.15 water surfaces validation, live render, PNG capture & clear.
  AtlantisWaterSurface badWater{};
  badWater.struct_size = 4u;
  CHECK(atlantis_rt_set_water_surfaces(rt, &badWater, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_water_surfaces(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisWaterSurface water{};
  water.struct_size = sizeof(AtlantisWaterSurface);
  water.position[0] = 0.0f; water.position[1] = -0.25f; water.position[2] = 0.0f;
  water.half_extents[0] = 6.0f; water.half_extents[1] = 6.0f;
  water.shallow_color[0] = 0.08f; water.shallow_color[1] = 0.36f; water.shallow_color[2] = 0.40f;
  water.shallow_depth_meters = 1.4f;
  water.deep_color[0] = 0.02f; water.deep_color[1] = 0.09f; water.deep_color[2] = 0.16f;
  water.max_opacity = 0.94f;
  water.foam_color[0] = 0.84f; water.foam_color[1] = 0.90f; water.foam_color[2] = 0.94f;
  water.foam_intensity = 0.85f;
  water.depth_absorption = 0.72f;
  water.foam_depth_meters = 0.65f;
  water.foam_scale = 0.38f;
  water.shore_wash_speed = 2.2f;
  water.wave_scale = 0.32f;
  water.wave_strength = 0.28f;
  water.wave_speed = 1.15f;
  water.vertex_wave_amplitude = 0.04f;
  water.flow_direction[0] = 0.0f; water.flow_direction[1] = -1.0f;
  water.refraction_strength = 0.018f;
  water.fresnel_bias = 0.02f;
  water.roughness = 0.08f;
  water.sun_specular_strength = 1.35f;
  water.time_seconds = 1.25f;
  water.edge_fade_depth = 0.14f;
  water.sort_order = 0;

  REQUIRE(atlantis_rt_set_water_surfaces(rt, &water, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const std::filesystem::path waterCapPng = capDir / "frame_water.png";
  REQUIRE(atlantis_rt_capture_frame_png(rt, waterCapPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  std::filesystem::remove_all(capDir, capEc);

  REQUIRE(atlantis_rt_set_water_surfaces(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);

  // Spec 0314 R3: C ABI v1.24 water surfaces v2 (inline SSR + IBL reflection) validation, live frame & clear.
  AtlantisWaterSurfaceV2 badWaterV2{};
  badWaterV2.struct_size = 8u;
  CHECK(atlantis_rt_set_water_surfaces_v2(rt, &badWaterV2, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_water_surfaces_v2(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisWaterSurfaceV2 waterV2{};
  waterV2.struct_size = sizeof(AtlantisWaterSurfaceV2);
  waterV2.position[0] = 0.0f; waterV2.position[1] = -0.25f; waterV2.position[2] = 0.0f;
  waterV2.half_extents[0] = 6.0f; waterV2.half_extents[1] = 6.0f;
  waterV2.shallow_color[0] = 0.09f; waterV2.shallow_color[1] = 0.24f; waterV2.shallow_color[2] = 0.28f;
  waterV2.shallow_depth_meters = 1.6f;
  waterV2.deep_color[0] = 0.03f; waterV2.deep_color[1] = 0.08f; waterV2.deep_color[2] = 0.13f;
  waterV2.max_opacity = 0.96f;
  waterV2.foam_color[0] = 0.84f; waterV2.foam_color[1] = 0.88f; waterV2.foam_color[2] = 0.90f;
  waterV2.foam_intensity = 0.55f;
  waterV2.depth_absorption = 0.78f;
  waterV2.foam_depth_meters = 0.55f;
  waterV2.foam_scale = 0.34f;
  waterV2.shore_wash_speed = 1.6f;
  waterV2.wave_scale = 0.24f;
  waterV2.wave_strength = 0.20f;
  waterV2.wave_speed = 0.90f;
  waterV2.vertex_wave_amplitude = 0.02f;
  waterV2.flow_direction[0] = 0.0f; waterV2.flow_direction[1] = -1.0f;
  waterV2.refraction_strength = 0.014f;
  waterV2.fresnel_bias = 0.22f;
  waterV2.roughness = 0.06f;
  waterV2.sun_specular_strength = 1.25f;
  waterV2.time_seconds = 1.25f;
  waterV2.edge_fade_depth = 0.16f;
  waterV2.sort_order = 0;
  waterV2.reflection_strength = 1.5f;  // out of [0, 1] -> rejected
  waterV2.reflection_max_distance = 65.0f;
  waterV2.reflection_thickness = 1.4f;
  waterV2.reflection_distortion = 0.28f;
  CHECK(atlantis_rt_set_water_surfaces_v2(rt, &waterV2, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  waterV2.reflection_strength = 0.85f;
  REQUIRE(atlantis_rt_set_water_surfaces_v2(rt, &waterV2, 1u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_water_surfaces_v2(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);

  // Spec 0283 R4: C ABI v1.17 MeshLodGroup registration, bias, stats, live render, PNG capture & unregister.
  AtlantisMeshLodGroupDesc badLod{};
  badLod.struct_size = 8u;
  CHECK(atlantis_rt_lod_register_mesh_group(rt, &badLod) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_lod_set_global_bias(rt, 99.0f, -1) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_lod_set_global_bias(rt, 0.0f, 5) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisLodStats badLodStats{};
  badLodStats.struct_size = 4u;
  CHECK(atlantis_rt_lod_get_stats(rt, &badLodStats) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  const auto lodCatalog = atlantis::asset_system::loadAssetCatalog(ATLANTIS_ASSET_CATALOG_PATH);
  REQUIRE(lodCatalog.isOk());
  std::vector<AtlantisGuid> lodMeshGuids;
  for (const auto& rec : lodCatalog.value().records()) {
    if (rec.type == atlantis::asset_system::CatalogAssetType::Mesh) {
      AtlantisGuid g{};
      for (std::size_t i = 0; i < 16; ++i) g.bytes[i] = static_cast<uint8_t>(rec.guid.bytes[i]);
      lodMeshGuids.push_back(g);
      if (lodMeshGuids.size() >= 2u) break;
    }
  }
  REQUIRE(lodMeshGuids.size() >= 2u);

  AtlantisMeshLodGroupDesc lodDesc{};
  lodDesc.struct_size = sizeof(AtlantisMeshLodGroupDesc);
  lodDesc.base_mesh_guid = lodMeshGuids[0];
  lodDesc.level_mesh_guids[0] = lodMeshGuids[0];
  lodDesc.level_mesh_guids[1] = lodMeshGuids[1];
  lodDesc.min_screen_heights[0] = 0.25f;
  lodDesc.min_screen_heights[1] = 0.0f;
  lodDesc.level_count = 2u;
  lodDesc.shadow_lod_bias = 1u;
  lodDesc.hysteresis = 0.02f;
  lodDesc.cull_screen_height = 0.0f;
  lodDesc.bounding_radius_override = 1.0f;

  REQUIRE(atlantis_rt_lod_register_mesh_group(rt, &lodDesc) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_lod_set_global_bias(rt, 0.5f, 1) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  AtlantisLodStats lodStats{};
  lodStats.struct_size = sizeof(AtlantisLodStats);
  REQUIRE(atlantis_rt_lod_get_stats(rt, &lodStats) == ATLANTIS_RESULT_OK);
  CHECK(lodStats.registered_groups == 1u);
  CHECK(lodStats.global_lod_bias == 0.5f);
  CHECK(lodStats.forced_lod == 1);

  const std::filesystem::path lodCapPng = capDir / "frame_lod.png";
  std::filesystem::create_directories(capDir, capEc);
  REQUIRE(atlantis_rt_capture_frame_png(rt, lodCapPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  std::filesystem::remove_all(capDir, capEc);

  REQUIRE(atlantis_rt_lod_unregister_mesh_group(rt, &lodMeshGuids[0]) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_lod_unregister_mesh_group(rt, &lodMeshGuids[0]) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_rt_lod_set_global_bias(rt, 0.0f, -1) == ATLANTIS_RESULT_OK);

  // Spec 0287 R4: C ABI v1.19 VFX program/texture registration, batched commands, live render & PNG capture.
  {
    const auto impactAvfx = atlantis::asset_system::encodeVfxArtifact(atlantis::asset_system::makeImpactMetalProgram());
    REQUIRE(impactAvfx.isOk());
    uint32_t vfxProg = 0u;
    const uint8_t badAvfx[4] = {'N', 'O', 'P', 'E'};
    CHECK(atlantis_rt_vfx_register_program_avfx(rt, badAvfx, sizeof(badAvfx), &vfxProg) ==
          ATLANTIS_RESULT_INVALID_ARGUMENT);
    REQUIRE(atlantis_rt_vfx_register_program_avfx(
                rt, reinterpret_cast<const uint8_t*>(impactAvfx.value().data()),
                static_cast<uint32_t>(impactAvfx.value().size()), &vfxProg) == ATLANTIS_RESULT_OK);
    REQUIRE(vfxProg != 0u);

    uint32_t vfxTex = 0u;
    REQUIRE(atlantis_rt_vfx_upload_texture_rgba8(rt, 4u, 4u, texPixels, sizeof(texPixels), ATLANTIS_UI_FILTER_LINEAR,
                                                 &vfxTex) == ATLANTIS_RESULT_OK);
    REQUIRE(vfxTex != 0u);

    AtlantisVfxCommand cmds[3]{};
    cmds[0].struct_size = sizeof(AtlantisVfxCommand);
    cmds[0].kind = ATLANTIS_VFX_CMD_PLAY_ONESHOT;
    cmds[0].program_handle = vfxProg;
    cmds[0].use_seed_override = 1u;
    cmds[0].seed = 42u;
    cmds[0].position[0] = 0.0f; cmds[0].position[1] = 1.0f; cmds[0].position[2] = 0.0f;
    cmds[0].normal[0] = 0.0f; cmds[0].normal[1] = 1.0f; cmds[0].normal[2] = 0.0f;
    cmds[0].scale = 1.0f;

    cmds[1].struct_size = sizeof(AtlantisVfxCommand);
    cmds[1].kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    cmds[1].step_ticks = 1u;  // evaluates tick 0 -> 73 particles

    cmds[2].struct_size = sizeof(AtlantisVfxCommand);
    cmds[2].kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    cmds[2].step_ticks = 10u;  // advances to tick 10 -> 72 particles

    AtlantisVfxCommandResult res[3]{};
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, cmds, 3u, res) == ATLANTIS_RESULT_OK);
    CHECK(res[0].result == ATLANTIS_RESULT_OK);
    CHECK(res[0].instance_handle != 0u);
    CHECK(res[1].result == ATLANTIS_RESULT_OK);
    CHECK(res[2].result == ATLANTIS_RESULT_OK);

    AtlantisVfxStats vfxStats{};
    vfxStats.struct_size = sizeof(AtlantisVfxStats);
    REQUIRE(atlantis_rt_vfx_get_stats(rt, &vfxStats) == ATLANTIS_RESULT_OK);
    CHECK(vfxStats.active_instances == 1u);
    CHECK(vfxStats.live_particles == 72u);

    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const std::filesystem::path vfxCapPng = capDir / "frame_vfx.png";
    std::filesystem::create_directories(capDir, capEc);
    REQUIRE(atlantis_rt_capture_frame_png(rt, vfxCapPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
    CHECK(capW > 0u);
    CHECK(capH > 0u);
    std::filesystem::remove_all(capDir, capEc);

    AtlantisVfxCommand clearCmd{};
    clearCmd.struct_size = sizeof(AtlantisVfxCommand);
    clearCmd.kind = ATLANTIS_VFX_CMD_CLEAR_ALL;
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &clearCmd, 1u, nullptr) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_get_stats(rt, &vfxStats) == ATLANTIS_RESULT_OK);
    CHECK(vfxStats.active_instances == 0u);
    CHECK(vfxStats.live_particles == 0u);

    REQUIRE(atlantis_rt_vfx_release_texture(rt, vfxTex) == ATLANTIS_RESULT_OK);
    CHECK(atlantis_rt_vfx_release_texture(rt, vfxTex) == ATLANTIS_RESULT_NOT_FOUND);
    REQUIRE(atlantis_rt_vfx_release_program(rt, vfxProg) == ATLANTIS_RESULT_OK);
    CHECK(atlantis_rt_vfx_release_program(rt, vfxProg) == ATLANTIS_RESULT_NOT_FOUND);

    // Spec 0285 R1/R5: register cooked type=vfx catalog asset (assets:vfx/impact_metal.vfx.json) by GUID, step & render!
    const auto impactGuid = atlantis::asset_system::parseAssetGuid("a1f20285-0001-4a2b-8c3d-100000000001").value();
    AtlantisGuid capiImpactGuid{};
    std::memcpy(capiImpactGuid.bytes, impactGuid.bytes.data(), 16u);
    uint32_t catalogProg = 0u;
    REQUIRE(atlantis_rt_vfx_register_program_asset(rt, &capiImpactGuid, &catalogProg) == ATLANTIS_RESULT_OK);
    CHECK(catalogProg != 0u);
    cmds[0].program_handle = catalogProg;
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, cmds, 2u, res) == ATLANTIS_RESULT_OK);
    CHECK(res[0].result == ATLANTIS_RESULT_OK);
    CHECK(res[0].instance_handle != 0u);
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &clearCmd, 1u, nullptr) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_release_program(rt, catalogProg) == ATLANTIS_RESULT_OK);

    // Spec 0289 R1/R3/R5: register cooked .avfx v3 catalog asset (assets:vfx/firework_burst.vfx.json),
    // step past tick 18 to trigger OnDeath sub-emitters (24 sub_sparks + 8 lit/fogged smoke_puff = 32 live), and render!
    const auto fireworkGuid = atlantis::asset_system::parseAssetGuid("a1f20287-0001-4a2b-8c3d-100000000001").value();
    AtlantisGuid capiFireworkGuid{};
    std::memcpy(capiFireworkGuid.bytes, fireworkGuid.bytes.data(), 16u);
    uint32_t fireworkProg = 0u;
    REQUIRE(atlantis_rt_vfx_register_program_asset(rt, &capiFireworkGuid, &fireworkProg) == ATLANTIS_RESULT_OK);
    CHECK(fireworkProg != 0u);
    AtlantisVfxCommand fwCmds[2]{};
    fwCmds[0].struct_size = sizeof(AtlantisVfxCommand);
    fwCmds[0].kind = ATLANTIS_VFX_CMD_PLAY_ONESHOT;
    fwCmds[0].program_handle = fireworkProg;
    fwCmds[0].position[1] = 1.0f;
    fwCmds[0].normal[1] = 1.0f;
    fwCmds[0].scale = 1.0f;
    fwCmds[1].struct_size = sizeof(AtlantisVfxCommand);
    fwCmds[1].kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    fwCmds[1].step_ticks = 19u;  // evaluates ticks 0..18 -> shell dies at tick 18 -> 32 child particles!
    AtlantisVfxCommandResult fwRes[2]{};
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, fwCmds, 2u, fwRes) == ATLANTIS_RESULT_OK);
    CHECK(fwRes[0].result == ATLANTIS_RESULT_OK);
    CHECK(fwRes[0].instance_handle != 0u);
    AtlantisVfxStats fwStats{};
    fwStats.struct_size = sizeof(AtlantisVfxStats);
    REQUIRE(atlantis_rt_vfx_get_stats(rt, &fwStats) == ATLANTIS_RESULT_OK);
    CHECK(fwStats.live_particles == 32u);
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &clearCmd, 1u, nullptr) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_release_program(rt, fireworkProg) == ATLANTIS_RESULT_OK);

    // Spec 0290 R1/R2/R3: register cooked .avfx v4 debris_shatter (3D Shard Mesh + Bounce + OnCollision sub-emitters),
    // step past ground bounce, render live frame + PNG capture with VVL=0, then test entity-attached VFX lifecycle!
    const auto debrisGuid = atlantis::asset_system::parseAssetGuid("a1f20290-0002-4a2b-8c3d-100000000002").value();
    AtlantisGuid capiDebrisGuid{};
    std::memcpy(capiDebrisGuid.bytes, debrisGuid.bytes.data(), 16u);
    uint32_t debrisProg = 0u;
    REQUIRE(atlantis_rt_vfx_register_program_asset(rt, &capiDebrisGuid, &debrisProg) == ATLANTIS_RESULT_OK);
    CHECK(debrisProg != 0u);
    AtlantisVfxCommand debCmds[2]{};
    debCmds[0].struct_size = sizeof(AtlantisVfxCommand);
    debCmds[0].kind = ATLANTIS_VFX_CMD_PLAY_ONESHOT;
    debCmds[0].program_handle = debrisProg;
    debCmds[0].normal[1] = 1.0f;
    debCmds[0].scale = 1.0f;
    debCmds[1].struct_size = sizeof(AtlantisVfxCommand);
    debCmds[1].kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    debCmds[1].step_ticks = 56u;  // rock shards bounce on y=0 and spawn OnCollision sparks + dust!
    AtlantisVfxCommandResult debRes[2]{};
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, debCmds, 2u, debRes) == ATLANTIS_RESULT_OK);
    CHECK(debRes[0].result == ATLANTIS_RESULT_OK);
    AtlantisVfxStats debStats{};
    debStats.struct_size = sizeof(AtlantisVfxStats);
    REQUIRE(atlantis_rt_vfx_get_stats(rt, &debStats) == ATLANTIS_RESULT_OK);
    CHECK(debStats.live_particles > 20u);  // 20 bouncing 3D shards + OnCollision sub-emitter sparks/dust!
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const std::filesystem::path meshCapPng = capDir / "frame_vfx_f4_mesh.png";
    std::filesystem::create_directories(capDir, capEc);
    REQUIRE(atlantis_rt_capture_frame_png(rt, meshCapPng.generic_string().c_str(), &capW, &capH) == ATLANTIS_RESULT_OK);
    CHECK(capW > 0u);
    CHECK(capH > 0u);
    std::filesystem::remove_all(capDir, capEc);
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &clearCmd, 1u, nullptr) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_vfx_release_program(rt, debrisProg) == ATLANTIS_RESULT_OK);

    // Spec 0290 R3: Entity-attached VFX tracks moving entity and auto-drains when host entity is destroyed!
    const auto ribbonGuid = atlantis::asset_system::parseAssetGuid("a1f20285-0002-4a2b-8c3d-100000000002").value();
    AtlantisGuid capiRibbonGuid{};
    std::memcpy(capiRibbonGuid.bytes, ribbonGuid.bytes.data(), 16u);
    uint32_t ribbonProg = 0u;
    REQUIRE(atlantis_rt_vfx_register_program_asset(rt, &capiRibbonGuid, &ribbonProg) == ATLANTIS_RESULT_OK);

    const AtlantisGuid hostEntGuid = makeGuid("f4e02900-0001-4a2b-8c3d-100000000001");
    AtlantisSpawnEntityDesc spawnDesc{};
    spawnDesc.struct_size = sizeof(AtlantisSpawnEntityDesc);
    spawnDesc.entity_guid = hostEntGuid;
    spawnDesc.transform.struct_size = sizeof(AtlantisTransform);
    spawnDesc.transform.position[0] = 0.0f;
    spawnDesc.transform.position[1] = 1.0f;
    spawnDesc.transform.position[2] = 0.0f;
    spawnDesc.transform.scale[0] = 1.0f;
    spawnDesc.transform.scale[1] = 1.0f;
    spawnDesc.transform.scale[2] = 1.0f;
    spawnDesc.active = 1u;
    uint64_t spawnedGen = 0u;
    REQUIRE(atlantis_rt_spawn_entity(rt, &spawnDesc, &spawnedGen) == ATLANTIS_RESULT_OK);

    AtlantisVfxCommand playRib{};
    playRib.struct_size = sizeof(AtlantisVfxCommand);
    playRib.kind = ATLANTIS_VFX_CMD_PLAY_LOOPING;
    playRib.program_handle = ribbonProg;
    playRib.normal[1] = 1.0f;
    playRib.scale = 1.0f;
    AtlantisVfxCommandResult playRibRes{};
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &playRib, 1u, &playRibRes) == ATLANTIS_RESULT_OK);
    REQUIRE(playRibRes.result == ATLANTIS_RESULT_OK);
    REQUIRE(playRibRes.instance_handle != 0u);

    AtlantisVfxCommand attachCmd{};
    attachCmd.struct_size = sizeof(AtlantisVfxCommand);
    attachCmd.kind = ATLANTIS_VFX_CMD_ATTACH_ENTITY;
    attachCmd.instance_handle = playRibRes.instance_handle;
    std::memcpy(attachCmd.param_id, hostEntGuid.bytes, 16u);
    attachCmd.position[1] = 0.5f;  // local offset +0.5 Y
    attachCmd.scale = 1.0f;
    attachCmd.use_seed_override = 1u;  // followRotation = true
    attachCmd.stop_mode = 1u;          // autoDrainOnDestroy = true
    AtlantisVfxCommandResult attachRes{};
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &attachCmd, 1u, &attachRes) == ATLANTIS_RESULT_OK);
    CHECK(attachRes.result == ATLANTIS_RESULT_OK);

    // Move host entity across 4 steps -> attached ribbon samples moving trail points cleanly.
    AtlantisVfxCommand stepOne{};
    stepOne.struct_size = sizeof(AtlantisVfxCommand);
    stepOne.kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    stepOne.step_ticks = 1u;
    for (int s = 0; s < 4; ++s) {
      AtlantisTransform tr{};
      tr.struct_size = sizeof(AtlantisTransform);
      tr.position[0] = static_cast<float>(s) * 0.6f;
      tr.position[1] = 1.0f;
      tr.position[2] = 0.0f;
      tr.scale[0] = 1.0f; tr.scale[1] = 1.0f; tr.scale[2] = 1.0f;
      REQUIRE(atlantis_rt_set_entity_transform(rt, &hostEntGuid, &tr) == ATLANTIS_RESULT_OK);
      REQUIRE(atlantis_rt_vfx_submit_commands(rt, &stepOne, 1u, nullptr) == ATLANTIS_RESULT_OK);
    }
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

    // Destroy host entity -> next VFX step automatically transitions attached instance to Drain and finishes after tail expires.
    uint8_t entAlive = 0u;
    uint64_t entGen = 0u;
    REQUIRE(atlantis_rt_get_entity_generation(rt, &hostEntGuid, &entAlive, &entGen) == ATLANTIS_RESULT_OK);
    CHECK(entAlive == 1u);
    REQUIRE(atlantis_rt_destroy_entity(rt, &hostEntGuid, entGen) == ATLANTIS_RESULT_OK);
    AtlantisVfxCommand drainSteps{};
    drainSteps.struct_size = sizeof(AtlantisVfxCommand);
    drainSteps.kind = ATLANTIS_VFX_CMD_STEP_TICKS;
    drainSteps.step_ticks = 45u;
    REQUIRE(atlantis_rt_vfx_submit_commands(rt, &drainSteps, 1u, nullptr) == ATLANTIS_RESULT_OK);
    AtlantisVfxStats afterDrain{};
    afterDrain.struct_size = sizeof(AtlantisVfxStats);
    REQUIRE(atlantis_rt_vfx_get_stats(rt, &afterDrain) == ATLANTIS_RESULT_OK);
    CHECK(afterDrain.active_instances == 0u);
    REQUIRE(atlantis_rt_vfx_release_program(rt, ribbonProg) == ATLANTIS_RESULT_OK);

    // Spec 0291 F5: Register & run official catalog assets gpu_ember_storm (GPU Compute + Depth Collision)
    // and custom_mesh_barrage (Custom StaticMesh dimpled sphere + local lights) live on Vulkan GPU (VVL=0).
    for (const char* f5GuidStr : {"a1f20291-0001-4a2b-8c3d-100000000001", "a1f20291-0002-4a2b-8c3d-100000000002"}) {
      const auto f5Guid = atlantis::asset_system::parseAssetGuid(f5GuidStr).value();
      AtlantisGuid capiF5Guid{};
      std::memcpy(capiF5Guid.bytes, f5Guid.bytes.data(), 16u);
      uint32_t f5Prog = 0u;
      REQUIRE(atlantis_rt_vfx_register_program_asset(rt, &capiF5Guid, &f5Prog) == ATLANTIS_RESULT_OK);
      REQUIRE(f5Prog != 0u);

      AtlantisVfxCommand f5Cmds[2]{};
      f5Cmds[0].struct_size = sizeof(AtlantisVfxCommand);
      f5Cmds[0].kind = ATLANTIS_VFX_CMD_PLAY_ONESHOT;
      f5Cmds[0].program_handle = f5Prog;
      f5Cmds[0].position[1] = 0.5f;
      f5Cmds[0].normal[1] = 1.0f;
      f5Cmds[0].scale = 1.0f;
      f5Cmds[1].struct_size = sizeof(AtlantisVfxCommand);
      f5Cmds[1].kind = ATLANTIS_VFX_CMD_STEP_TICKS;
      f5Cmds[1].step_ticks = 20u;
      AtlantisVfxCommandResult f5Res[2]{};
      REQUIRE(atlantis_rt_vfx_submit_commands(rt, f5Cmds, 2u, f5Res) == ATLANTIS_RESULT_OK);
      CHECK(f5Res[0].result == ATLANTIS_RESULT_OK);
      REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
      REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
      REQUIRE(atlantis_rt_vfx_submit_commands(rt, &clearCmd, 1u, nullptr) == ATLANTIS_RESULT_OK);
      REQUIRE(atlantis_rt_vfx_release_program(rt, f5Prog) == ATLANTIS_RESULT_OK);
    }
  }

  // Spec 0298 R4: C ABI v1.20 dynamic Point/Spot lights, AtmosphereOverride, GlobalWind, MeshWindProfile, and PNG capture.
  AtlantisDynamicLight badLight{};
  badLight.struct_size = 8u;
  CHECK(atlantis_rt_set_dynamic_lights(rt, &badLight, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_dynamic_lights(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_dynamic_lights(rt, &badLight, ATLANTIS_DYNAMIC_LIGHT_MAX_COUNT + 1u) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisAtmosphereOverride badAtmo{};
  badAtmo.struct_size = 8u;
  CHECK(atlantis_rt_set_atmosphere_override(rt, &badAtmo) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisGlobalWind badWind{};
  badWind.struct_size = 8u;
  CHECK(atlantis_rt_wind_set_global(rt, &badWind) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisMeshWindProfile badWindProf{};
  badWindProf.struct_size = 8u;
  CHECK(atlantis_rt_wind_register_mesh_profile(rt, &badWindProf) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_wind_unregister_mesh_profile(rt, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisDynamicLight dynLights[2]{};
  dynLights[0].struct_size = sizeof(AtlantisDynamicLight);
  dynLights[0].kind = ATLANTIS_DYNAMIC_LIGHT_POINT;
  dynLights[0].position[0] = -1.5f; dynLights[0].position[1] = 1.2f; dynLights[0].position[2] = 0.0f;
  dynLights[0].range = 8.0f;
  dynLights[0].color[0] = 1.0f; dynLights[0].color[1] = 0.6f; dynLights[0].color[2] = 0.25f;
  dynLights[0].intensity = 6.0f;
  dynLights[0].priority = 5;

  dynLights[1].struct_size = sizeof(AtlantisDynamicLight);
  dynLights[1].kind = ATLANTIS_DYNAMIC_LIGHT_SPOT;
  dynLights[1].position[0] = 1.5f; dynLights[1].position[1] = 2.0f; dynLights[1].position[2] = 0.5f;
  dynLights[1].range = 10.0f;
  dynLights[1].color[0] = 0.25f; dynLights[1].color[1] = 0.5f; dynLights[1].color[2] = 1.0f;
  dynLights[1].intensity = 10.0f;
  dynLights[1].direction[0] = 0.0f; dynLights[1].direction[1] = -1.0f; dynLights[1].direction[2] = 0.0f;
  dynLights[1].inner_cone_radians = 0.25f;
  dynLights[1].outer_cone_radians = 0.50f;
  dynLights[1].priority = 10;

  REQUIRE(atlantis_rt_set_dynamic_lights(rt, dynLights, 2u) == ATLANTIS_RESULT_OK);

  AtlantisAtmosphereOverride atmo{};
  atmo.struct_size = sizeof(AtlantisAtmosphereOverride);
  atmo.override_sun_color_intensity = 1u;
  atmo.sun_color[0] = 1.0f; atmo.sun_color[1] = 0.9f; atmo.sun_color[2] = 0.7f;
  atmo.sun_intensity = 2.0f;
  atmo.override_sun_direction = 1u;
  atmo.sun_direction[0] = 0.2f; atmo.sun_direction[1] = -1.0f; atmo.sun_direction[2] = -0.3f;
  atmo.override_fog = 1u;
  atmo.fog_color[0] = 0.4f; atmo.fog_color[1] = 0.55f; atmo.fog_color[2] = 0.7f;
  atmo.fog_density = 0.03f;
  atmo.fog_height = 2.0f;
  atmo.fog_height_falloff = 0.1f;
  atmo.fog_max_opacity = 0.6f;
  REQUIRE(atlantis_rt_set_atmosphere_override(rt, &atmo) == ATLANTIS_RESULT_OK);

  // Spec 0315 R4: C ABI v1.24 directional screen-space contact shadows validation, live frame & nullptr reset.
  AtlantisContactShadowSettings badCs{};
  badCs.struct_size = 8u;
  CHECK(atlantis_rt_set_contact_shadows(rt, &badCs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisContactShadowSettings cs{};
  cs.struct_size = sizeof(AtlantisContactShadowSettings);
  cs.strength = 0.72f;
  cs.length_meters = 0.85f;
  cs.thickness_meters = 0.28f;
  cs.distance_scale = 0.014f;
  cs.flags = 1u;  // reserved non-zero flags -> rejected
  CHECK(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  cs.flags = 0u;
  cs.strength = 1.5f;  // out of [0, 1] -> rejected
  CHECK(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  cs.strength = 0.72f;
  REQUIRE(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_OK);

  AtlantisGlobalWind wind{};
  wind.struct_size = sizeof(AtlantisGlobalWind);
  wind.direction_xz[0] = 1.0f; wind.direction_xz[1] = 0.5f;
  wind.strength = 1.2f;
  wind.time_seconds = 1.5f;
  wind.gust_frequency = 1.4f;
  wind.gust_spatial_scale = 0.25f;
  wind.flutter_strength = 0.18f;
  wind.height_scale = 1.5f;
  REQUIRE(atlantis_rt_wind_set_global(rt, &wind) == ATLANTIS_RESULT_OK);

  AtlantisMeshWindProfile windProf{};
  windProf.struct_size = sizeof(AtlantisMeshWindProfile);
  windProf.base_mesh_guid = lodMeshGuids[0];
  windProf.amplitude = 0.25f;
  windProf.height_anchor = 0.2f;
  windProf.frequency_scale = 1.1f;
  REQUIRE(atlantis_rt_wind_register_mesh_profile(rt, &windProf) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  const std::filesystem::path lightWindCapPng = capDir / "frame_light_wind.png";
  std::filesystem::create_directories(capDir, capEc);
  REQUIRE(atlantis_rt_capture_frame_png(rt, lightWindCapPng.generic_string().c_str(), &capW, &capH) ==
          ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  std::filesystem::remove_all(capDir, capEc);

  REQUIRE(atlantis_rt_set_dynamic_lights(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_atmosphere_override(rt, nullptr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_contact_shadows(rt, nullptr) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_wind_set_global(rt, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  wind.strength = 0.0f;
  REQUIRE(atlantis_rt_wind_set_global(rt, &wind) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_wind_unregister_mesh_profile(rt, &lodMeshGuids[0]) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_rt_wind_unregister_mesh_profile(rt, &lodMeshGuids[0]) == ATLANTIS_RESULT_NOT_FOUND);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

namespace {

void verifyDeferredCreateAndCapture(uint32_t diffuseGiMode, const char* tag,
                                    uint32_t specularGiMode = ATLANTIS_SPECULAR_GI_OFF) {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = tag;
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.diffuse_gi_mode = diffuseGiMode;
  opts.specular_gi_mode = specularGiMode;

  AtlantisRuntime* rt = nullptr;
  const int32_t rc = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("tag=" << tag << " last_error=" << atlantis_rt_last_error());
  REQUIRE(rc == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);
  REQUIRE(atlantis_rt_should_continue(rt) == 1u);

  for (int i = 0; i < 3; ++i) {
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  }

  const std::filesystem::path capDir =
      std::filesystem::temp_directory_path() / (std::string("atlantis_capi_spec0286_") + tag);
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  const std::filesystem::path capPng = capDir / "frame.png";

  uint32_t capW = 0u, capH = 0u;
  const int32_t capRc = atlantis_rt_capture_frame_png(rt, capPng.generic_string().c_str(), &capW, &capH);
  INFO("capture last_error=" << atlantis_rt_last_error());
  REQUIRE(capRc == ATLANTIS_RESULT_OK);
  CHECK(capW > 0u);
  CHECK(capH > 0u);
  {
    std::ifstream in(capPng, std::ios::binary);
    REQUIRE(in.good());
    std::array<unsigned char, 8> sig{};
    in.read(reinterpret_cast<char*>(sig.data()), static_cast<std::streamsize>(sig.size()));
    const std::array<unsigned char, 8> kPngSig{0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A};
    CHECK(sig == kPngSig);
  }
  std::filesystem::remove_all(capDir, ec);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

}  // namespace

TEST_CASE("Spec 0286 C ABI v1.18 live Vulkan Deferred Legacy creation and PNG capture",
          "[runtime_capi][gpu]") {
  verifyDeferredCreateAndCapture(ATLANTIS_DIFFUSE_GI_LEGACY, "deferred_legacy");
}

TEST_CASE("Spec 0286 C ABI v1.18 live Vulkan Deferred ProbeHybrid creation and PNG capture",
          "[runtime_capi][gpu]") {
  verifyDeferredCreateAndCapture(ATLANTIS_DIFFUSE_GI_PROBE_HYBRID, "deferred_probe_hybrid");
}

TEST_CASE("Spec 0304 C ABI v1.22 live Vulkan Deferred ProbeSurfel with dynamic Spot/Point lights & AtmosphereOverride",
          "[runtime_capi][gpu]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "deferred_probe_surfel_dynamic_lights";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_PROBE_SURFEL;
  opts.specular_gi_mode = ATLANTIS_SPECULAR_GI_OFF;

  AtlantisRuntime* rt = nullptr;
  const int32_t rc = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error=" << atlantis_rt_last_error());
  REQUIRE(rc == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);
  REQUIRE(atlantis_rt_should_continue(rt) == 1u);

  // Warmup baseline frames under static lighting.
  for (int i = 0; i < 4; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const std::filesystem::path capDir =
      std::filesystem::temp_directory_path() / "atlantis_capi_spec0304_probe_surfel";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  const std::filesystem::path basePng = capDir / "base.png";
  const std::filesystem::path litPng = capDir / "dynamic_spot_atmo.png";

  uint32_t w0 = 0u, h0 = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, basePng.generic_string().c_str(), &w0, &h0) == ATLANTIS_RESULT_OK);
  CHECK(w0 > 0u);
  CHECK(h0 > 0u);

  // Step change: inject a warm dynamic Point light + cyan Spot light + AtmosphereOverride, run 6 frames.
  std::array<AtlantisDynamicLight, 2> dynLights{};
  dynLights[0].struct_size = sizeof(AtlantisDynamicLight);
  dynLights[0].kind = ATLANTIS_DYNAMIC_LIGHT_POINT;
  dynLights[0].position[0] = 0.0f;
  dynLights[0].position[1] = 2.0f;
  dynLights[0].position[2] = 1.5f;
  dynLights[0].range = 12.0f;
  dynLights[0].color[0] = 1.0f;
  dynLights[0].color[1] = 0.55f;
  dynLights[0].color[2] = 0.15f;
  dynLights[0].intensity = 18.0f;

  dynLights[1].struct_size = sizeof(AtlantisDynamicLight);
  dynLights[1].kind = ATLANTIS_DYNAMIC_LIGHT_SPOT;
  dynLights[1].position[0] = 1.5f;
  dynLights[1].position[1] = 2.5f;
  dynLights[1].position[2] = 2.5f;
  dynLights[1].range = 14.0f;
  dynLights[1].color[0] = 0.25f;
  dynLights[1].color[1] = 0.90f;
  dynLights[1].color[2] = 1.0f;
  dynLights[1].intensity = 24.0f;
  dynLights[1].direction[0] = -0.35f;
  dynLights[1].direction[1] = -0.65f;
  dynLights[1].direction[2] = -0.67f;
  dynLights[1].inner_cone_radians = 0.30f;
  dynLights[1].outer_cone_radians = 0.60f;
  REQUIRE(atlantis_rt_set_dynamic_lights(rt, dynLights.data(), static_cast<uint32_t>(dynLights.size())) ==
          ATLANTIS_RESULT_OK);

  AtlantisAtmosphereOverride atmo{};
  atmo.struct_size = sizeof(AtlantisAtmosphereOverride);
  atmo.override_sun_color_intensity = 1u;
  atmo.override_sun_direction = 1u;
  atmo.sun_color[0] = 1.0f;
  atmo.sun_color[1] = 0.72f;
  atmo.sun_color[2] = 0.42f;
  atmo.sun_intensity = 6.0f;
  atmo.sun_direction[0] = 0.45f;
  atmo.sun_direction[1] = -0.75f;
  atmo.sun_direction[2] = -0.48f;
  REQUIRE(atlantis_rt_set_atmosphere_override(rt, &atmo) == ATLANTIS_RESULT_OK);

  // Spec 0315 R4: C ABI v1.24 directional screen-space contact shadows validation, live frame & nullptr reset.
  AtlantisContactShadowSettings badCs{};
  badCs.struct_size = 8u;
  CHECK(atlantis_rt_set_contact_shadows(rt, &badCs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisContactShadowSettings cs{};
  cs.struct_size = sizeof(AtlantisContactShadowSettings);
  cs.strength = 0.72f;
  cs.length_meters = 0.85f;
  cs.thickness_meters = 0.28f;
  cs.distance_scale = 0.014f;
  cs.flags = 1u;  // reserved non-zero flags -> rejected
  CHECK(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  cs.flags = 0u;
  cs.strength = 1.5f;  // out of [0, 1] -> rejected
  CHECK(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  cs.strength = 0.72f;
  REQUIRE(atlantis_rt_set_contact_shadows(rt, &cs) == ATLANTIS_RESULT_OK);

  for (int i = 0; i < 6; ++i) {
    // Also exercise smooth Continuous motion on frames 3..5.
    if (i >= 3) {
      dynLights[1].position[0] -= 0.08f;
      REQUIRE(atlantis_rt_set_dynamic_lights(rt, dynLights.data(), static_cast<uint32_t>(dynLights.size())) ==
              ATLANTIS_RESULT_OK);
    }
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  }

  uint32_t w1 = 0u, h1 = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, litPng.generic_string().c_str(), &w1, &h1) == ATLANTIS_RESULT_OK);
  CHECK(w1 == w0);
  CHECK(h1 == h0);
  {
    auto readAll = [](const std::filesystem::path& p) {
      std::ifstream in(p, std::ios::binary);
      return std::vector<unsigned char>(std::istreambuf_iterator<char>(in), {});
    };
    const auto bytes0 = readAll(basePng);
    const auto bytes1 = readAll(litPng);
    REQUIRE(bytes0.size() > 64u);
    REQUIRE(bytes1.size() > 64u);
    const std::array<unsigned char, 8> kPngSig{0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A};
    CHECK(std::equal(kPngSig.begin(), kPngSig.end(), bytes1.begin()));
    CHECK(bytes0 != bytes1);
  }
  std::filesystem::remove_all(capDir, ec);

  REQUIRE(atlantis_rt_set_dynamic_lights(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_atmosphere_override(rt, nullptr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_contact_shadows(rt, nullptr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0317 C ABI v1.24 live Vulkan Deferred Legacy + SpecularGi Hybrid creation and PNG capture",
          "[runtime_capi][gpu]") {
  verifyDeferredCreateAndCapture(ATLANTIS_DIFFUSE_GI_LEGACY, "deferred_legacy_spec_hybrid",
                                 ATLANTIS_SPECULAR_GI_HYBRID);
}

TEST_CASE("Spec 0317 C ABI v1.24 live Vulkan Deferred ProbeSurfel + SpecularGi Hybrid creation and PNG capture",
          "[runtime_capi][gpu]") {
  verifyDeferredCreateAndCapture(ATLANTIS_DIFFUSE_GI_PROBE_SURFEL, "deferred_surfel_spec_hybrid",
                                 ATLANTIS_SPECULAR_GI_HYBRID);
}

TEST_CASE("Spec 0327 C ABI v1.26 live headless Vulkan creation, stepping, and PNG capture",
          "[runtime_capi][gpu][headless]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI Headless Smoke";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);
  CHECK(atlantis_rt_should_continue(rt) == 1u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_capi_headless_v126";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  const auto outPng = (capDir / "frame.png").generic_string();
  uint32_t outW = 0u, outH = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, outPng.c_str(), &outW, &outH) == ATLANTIS_RESULT_OK);
  CHECK(outW == 320u);
  CHECK(outH == 180u);
  CHECK(std::filesystem::is_regular_file(outPng, ec));
  CHECK(std::filesystem::file_size(outPng, ec) > 64u);
  std::filesystem::remove_all(capDir, ec);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0338 C ABI v1.28 live headless Deferred GI quality tier switching (Off <-> Low <-> Medium <-> High)",
          "[runtime_capi][gpu][headless]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI GI Quality Tiers";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  // Cold-boot Deferred with GiQualityTier::Off, then cycle live across all tiers & capture PNG under Fatal-VVL.
  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_OFF;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  uint32_t activeTier = 99u;
  REQUIRE(atlantis_rt_get_gi_quality_tier(rt, &activeTier) == ATLANTIS_RESULT_OK);
  CHECK(activeTier == ATLANTIS_GI_QUALITY_OFF);
  CHECK(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_DEFAULT) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_gi_quality_tier(rt, 99u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const uint32_t sequence[] = {
      ATLANTIS_GI_QUALITY_LOW,
      ATLANTIS_GI_QUALITY_MEDIUM,
      ATLANTIS_GI_QUALITY_HIGH,
      ATLANTIS_GI_QUALITY_OFF,
      ATLANTIS_GI_QUALITY_MEDIUM,
  };
  for (uint32_t tier : sequence) {
    REQUIRE(atlantis_rt_set_gi_quality_tier(rt, tier) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_get_gi_quality_tier(rt, &activeTier) == ATLANTIS_RESULT_OK);
    CHECK(activeTier == tier);
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  }

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_capi_gi_tiers_v128";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  const auto outPng = (capDir / "medium.png").generic_string();
  uint32_t outW = 0u, outH = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, outPng.c_str(), &outW, &outH) == ATLANTIS_RESULT_OK);
  CHECK(outW == 320u);
  CHECK(outH == 180u);
  CHECK(std::filesystem::file_size(outPng, ec) > 64u);
  std::filesystem::remove_all(capDir, ec);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0345 C ABI Forward headless runtime admits Low ProbeWorld GI, live Off<->Low switching & refuses Medium..High",
          "[runtime_capi][gpu][headless]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI GI Forward Low";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_OFF;

  AtlantisRuntime* fwd = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &fwd) == ATLANTIS_RESULT_OK);
  REQUIRE(fwd != nullptr);
  CHECK(atlantis_rt_set_gi_quality_tier(fwd, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 2; ++i) REQUIRE(atlantis_rt_run_frame(fwd) == ATLANTIS_RESULT_OK);
  const auto offPng = std::filesystem::temp_directory_path() / "atlantis_capi_fwd_gi_off.png";
  const auto lowPng = std::filesystem::temp_directory_path() / "atlantis_capi_fwd_gi_low.png";
  std::error_code ec;
  std::filesystem::remove(offPng, ec);
  std::filesystem::remove(lowPng, ec);
  uint32_t outW = 0u, outH = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(fwd, offPng.string().c_str(), &outW, &outH) == ATLANTIS_RESULT_OK);
  CHECK((outW == 320u && outH == 180u));

  // Spec 0345 R3: live Off -> Low switch succeeds on Forward; Medium/High remain refused.
  REQUIRE(atlantis_rt_set_gi_quality_tier(fwd, ATLANTIS_GI_QUALITY_LOW) == ATLANTIS_RESULT_OK);
  uint32_t activeTier = 0u;
  REQUIRE(atlantis_rt_get_gi_quality_tier(fwd, &activeTier) == ATLANTIS_RESULT_OK);
  CHECK(activeTier == ATLANTIS_GI_QUALITY_LOW);
  // Warm green emissive card drives unmistakable Forward ProbeWorld GI bounce.
  AtlantisAreaLight card{};
  card.struct_size = sizeof(AtlantisAreaLight);
  card.flags = ATLANTIS_AREA_LIGHT_FLAG_AFFECT_GI | ATLANTIS_AREA_LIGHT_FLAG_TWO_SIDED;
  card.position[0] = 0.0f;
  card.position[1] = 1.2f;
  card.position[2] = 0.0f;
  card.range = 8.0f;
  card.right[0] = 1.0f;
  card.half_width = 1.5f;
  card.up[2] = 1.0f;
  card.half_height = 1.5f;
  card.color[0] = 0.1f;
  card.color[1] = 1.0f;
  card.color[2] = 0.1f;
  card.intensity = 14.0f;
  REQUIRE(atlantis_rt_set_area_lights(fwd, &card, 1u) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 8; ++i) REQUIRE(atlantis_rt_run_frame(fwd) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_capture_frame_png(fwd, lowPng.string().c_str(), &outW, &outH) == ATLANTIS_RESULT_OK);
  CHECK((outW == 320u && outH == 180u));
  CHECK(std::filesystem::file_size(offPng) > 100U);
  CHECK(std::filesystem::file_size(lowPng) > 100U);
  {
    std::ifstream fOff(offPng, std::ios::binary);
    std::ifstream fLow(lowPng, std::ios::binary);
    std::vector<char> bOff((std::istreambuf_iterator<char>(fOff)), {});
    std::vector<char> bLow((std::istreambuf_iterator<char>(fLow)), {});
    CHECK(bOff != bLow);
  }
  CHECK(atlantis_rt_set_gi_quality_tier(fwd, ATLANTIS_GI_QUALITY_MEDIUM) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_set_gi_quality_tier(fwd, ATLANTIS_GI_QUALITY_HIGH) == ATLANTIS_RESULT_REFUSED);
  CHECK(atlantis_rt_set_gi_quality_tier(fwd, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(fwd) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_request_close(fwd) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(fwd) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(fwd);
  std::filesystem::remove(offPng, ec);
  std::filesystem::remove(lowPng, ec);
}

TEST_CASE("Spec 0345 C ABI Forward headless runtime direct startup with Low ProbeWorld GI",
          "[runtime_capi][gpu][headless]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI GI Forward Direct Low";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;

  AtlantisRuntime* fwdDirect = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &fwdDirect) == ATLANTIS_RESULT_OK);
  REQUIRE(fwdDirect != nullptr);
  uint32_t activeTier = 0u;
  REQUIRE(atlantis_rt_get_gi_quality_tier(fwdDirect, &activeTier) == ATLANTIS_RESULT_OK);
  CHECK(activeTier == ATLANTIS_GI_QUALITY_LOW);
  for (int i = 0; i < 3; ++i) REQUIRE(atlantis_rt_run_frame(fwdDirect) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_request_close(fwdDirect) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(fwdDirect) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(fwdDirect);
}

TEST_CASE("Spec 0340 C ABI v1.30 runtime per-entity emissive override & incremental GI",
          "[runtime_capi][gpu][headless]") {
  const AtlantisGuid cubeGuid = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");
  const AtlantisGuid missingGuid = makeGuid("99999999-9999-4999-8999-999999999999");
  const AtlantisGuid nilGuid{};
  const float redEmissive[3] = {12.0f, 0.2f, 0.2f};
  uint8_t hasOverride = 99u;
  float outRgb[3] = {-1.0f, -1.0f, -1.0f};

  // Null runtime handle checks.
  CHECK(atlantis_rt_set_entity_emissive(nullptr, &cubeGuid, redEmissive) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_entity_emissive(nullptr, &cubeGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI Dynamic Emissive GI";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_HIGH;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  // Validation checks: nil GUID, NaN, negative, > 1000, missing GUID.
  CHECK(atlantis_rt_set_entity_emissive(rt, nullptr, redEmissive) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_entity_emissive(rt, &nilGuid, redEmissive) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  const float nanRgb[3] = {std::numeric_limits<float>::quiet_NaN(), 0.0f, 0.0f};
  const float negRgb[3] = {-0.1f, 0.0f, 0.0f};
  const float hugeRgb[3] = {1000.5f, 0.0f, 0.0f};
  CHECK(atlantis_rt_set_entity_emissive(rt, &cubeGuid, nanRgb) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_entity_emissive(rt, &cubeGuid, negRgb) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_entity_emissive(rt, &cubeGuid, hugeRgb) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_entity_emissive(rt, &missingGuid, redEmissive) == ATLANTIS_RESULT_NOT_FOUND);
  CHECK(atlantis_rt_get_entity_emissive(rt, &missingGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_NOT_FOUND);

  // Initial state: no override.
  REQUIRE(atlantis_rt_get_entity_emissive(rt, &cubeGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_OK);
  CHECK(hasOverride == 0u);
  CHECK(outRgb[0] == Catch::Approx(0.0f));
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_capi_emissive_gi_v130";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);

  auto readBytes = [](const std::filesystem::path& p) {
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  // Set bright red emissive override (exercises MaterialOnly incremental surface cache upload + in-frame Transfer).
  REQUIRE(atlantis_rt_set_entity_emissive(rt, &cubeGuid, redEmissive) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_emissive(rt, &cubeGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_OK);
  CHECK(hasOverride == 1u);
  CHECK(outRgb[0] == Catch::Approx(12.0f));
  CHECK(outRgb[1] == Catch::Approx(0.2f));
  CHECK(outRgb[2] == Catch::Approx(0.2f));
  for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const auto pngOn = capDir / "emissive_on.png";
  uint32_t wOn = 0u, hOn = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, pngOn.generic_string().c_str(), &wOn, &hOn) == ATLANTIS_RESULT_OK);
  CHECK(wOn == 320u);
  CHECK(hOn == 180u);

  // Move cube slightly (exercises IncrementalGeometry dirty-column voxelizer + dirty-AABB roma_rotate under VVL).
  AtlantisTransform tr{};
  tr.struct_size = sizeof(AtlantisTransform);
  REQUIRE(atlantis_rt_get_entity_transform(rt, &cubeGuid, &tr) == ATLANTIS_RESULT_OK);
  tr.position[0] += 0.35f;
  REQUIRE(atlantis_rt_set_entity_transform(rt, &cubeGuid, &tr) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  // Clear emissive override (nullptr), verify getter & PNG delta.
  REQUIRE(atlantis_rt_set_entity_emissive(rt, &cubeGuid, nullptr) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_emissive(rt, &cubeGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_OK);
  CHECK(hasOverride == 0u);
  CHECK(outRgb[0] == Catch::Approx(0.0f));
  for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  const auto pngOff = capDir / "emissive_off.png";
  uint32_t wOff = 0u, hOff = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, pngOff.generic_string().c_str(), &wOff, &hOff) == ATLANTIS_RESULT_OK);
  CHECK(wOff == 320u);
  CHECK(hOff == 180u);
  CHECK(readBytes(pngOn) != readBytes(pngOff));

  // Scene reload clears per-entity emissive overrides.
  REQUIRE(atlantis_rt_set_entity_emissive(rt, &cubeGuid, redEmissive) == ATLANTIS_RESULT_OK);
  const AtlantisGuid sceneGuid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  REQUIRE(atlantis_rt_load_scene(rt, &sceneGuid) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_emissive(rt, &cubeGuid, &hasOverride, outRgb) == ATLANTIS_RESULT_OK);
  CHECK(hasOverride == 0u);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  std::filesystem::remove_all(capDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0342 C ABI v1.32 local Area Lights & pure GI Emissive Cards live headless Deferred",
          "[runtime_capi][gpu][headless]") {
  AtlantisAreaLight rectLight{};
  rectLight.struct_size = sizeof(AtlantisAreaLight);
  rectLight.flags = ATLANTIS_AREA_LIGHT_FLAG_AFFECT_DIRECT | ATLANTIS_AREA_LIGHT_FLAG_AFFECT_GI |
                    ATLANTIS_AREA_LIGHT_FLAG_TWO_SIDED;
  rectLight.position[0] = -1.3f;
  rectLight.position[1] = 2.6f;
  rectLight.position[2] = 1.3f;
  rectLight.range = 12.0f;
  rectLight.right[0] = 1.0f;
  rectLight.half_width = 1.2f;
  rectLight.up[2] = -1.0f;
  rectLight.half_height = 0.8f;
  rectLight.color[0] = 1.0f;
  rectLight.color[1] = 0.25f;
  rectLight.color[2] = 0.10f;
  rectLight.intensity = 10.0f;

  CHECK(atlantis_rt_set_area_lights(nullptr, &rectLight, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI Area Lights & Emissive Cards";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_HIGH;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  // Strict validation checks.
  CHECK(atlantis_rt_set_area_lights(rt, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_set_area_lights(rt, &rectLight, ATLANTIS_AREA_LIGHT_MAX_COUNT + 1u) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);
  AtlantisAreaLight bad = rectLight;
  bad.struct_size = 16u;
  CHECK(atlantis_rt_set_area_lights(rt, &bad, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = rectLight;
  bad.reserved = 1u;
  CHECK(atlantis_rt_set_area_lights(rt, &bad, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = rectLight;
  bad.up[0] = 1.0f;
  bad.up[2] = 0.0f;  // collinear with right
  CHECK(atlantis_rt_set_area_lights(rt, &bad, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = rectLight;
  bad.flags = 0x80u;
  CHECK(atlantis_rt_set_area_lights(rt, &bad, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_capi_area_lights_v131";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  auto readBytes = [](const std::filesystem::path& p) {
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  for (int i = 0; i < 4; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  const auto pngBase = capDir / "base.png";
  uint32_t w = 0u, h = 0u;
  REQUIRE(atlantis_rt_capture_frame_png(rt, pngBase.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
  CHECK(w == 320u);
  CHECK(h == 180u);

  // 1. Analytic Rect Area Light (AffectDirect | AffectGi).
  REQUIRE(atlantis_rt_set_area_lights(rt, &rectLight, 1u) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  const auto pngArea = capDir / "area.png";
  REQUIRE(atlantis_rt_capture_frame_png(rt, pngArea.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
  CHECK(readBytes(pngArea) != readBytes(pngBase));

  // 2. Pure GI Emissive Card (AffectGi | TwoSided, no AffectDirect) -> Wave 15A incremental Surface Cache update.
  AtlantisAreaLight card = rectLight;
  card.flags = ATLANTIS_AREA_LIGHT_FLAG_AFFECT_GI | ATLANTIS_AREA_LIGHT_FLAG_TWO_SIDED;
  card.color[0] = 0.1f;
  card.color[1] = 1.0f;
  card.color[2] = 0.2f;
  card.intensity = 12.0f;
  REQUIRE(atlantis_rt_set_area_lights(rt, &card, 1u) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  const auto pngCard = capDir / "card.png";
  REQUIRE(atlantis_rt_capture_frame_png(rt, pngCard.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
  CHECK(readBytes(pngCard) != readBytes(pngArea));

  // 3. Clear & scene reload clean under Fatal-VVL.
  REQUIRE(atlantis_rt_set_area_lights(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  const AtlantisGuid sceneGuid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  REQUIRE(atlantis_rt_load_scene(rt, &sceneGuid) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  std::filesystem::remove_all(capDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0346 scene-authored Area Lights, Pure GI Emissive Cards & Renderable emissive overrides",
          "[runtime_capi][gpu][headless][spec0346]") {
  const auto buildRoot = std::filesystem::path(ATLANTIS_ASSET_CATALOG_PATH).parent_path();
  const auto workDir = buildRoot / "_tmp_spec0346_v24";
  const auto catalogPath = buildRoot / "_tmp_spec0346_v24_catalog.txt";
  std::error_code ec;
  std::filesystem::remove_all(workDir, ec);
  std::filesystem::remove(catalogPath, ec);
  std::filesystem::create_directories(workDir, ec);

  const std::string baseNodes =
      "node: node_id=1 guid=627b2d92-1854-4e38-9e92-537136c50c88 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 "
      "scale=1.0 1.0 1.0 mesh=caa7dc9c-6c16-4f93-bdec-53ac93791e16 material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=2 guid=05a37f62-c177-43db-a171-5a974592ae42 parent=none position=-1.3 1.0 1.3 rotation=0.0 0.0 0.0 "
      "scale=1.0 1.0 1.0 mesh=da09198f-d590-44f3-9049-ba5b43fe76cd material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=3 guid=49cb0605-ee2a-4a3b-a0e7-2e1139d11828 parent=none position=0.0 4.5 7.5 rotation=-0.4636476 "
      "0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n";

  struct SceneDef {
    const char* name;
    const char* guidText;
    uint32_t sourceSchema;
    uint32_t artifactSchema;
    std::string source;
  };
  const std::vector<SceneDef> scenes = {
      {"base", "34603460-0001-4346-8346-000000000001", 7u, 7u,
       "atlantis_scene_source_version: 7\nnode_count: 3\nactive_camera: 3\n" + baseNodes},
      {"area", "34603460-0002-4346-8346-000000000002", 27u, 24u,
       "atlantis_scene_source_version: 27\nnode_count: 4\nactive_camera: 3\n" + baseNodes +
           "node: node_id=4 guid=34603460-00a1-4346-8346-0000000000a1 parent=none position=-1.3 2.6 1.3 "
           "rotation=-1.5707963 0.0 0.0 scale=1.0 1.0 1.0 light=area color=1.0 0.25 0.1 intensity=12.0 range=12.0 "
           "area_size=2.4 1.6 area_two_sided=1\n"},
      {"card", "34603460-0003-4346-8346-000000000003", 27u, 24u,
       "atlantis_scene_source_version: 27\nnode_count: 4\nactive_camera: 3\n" + baseNodes +
           "node: node_id=4 guid=34603460-00a2-4346-8346-0000000000a2 parent=none position=-1.3 2.6 1.3 "
           "rotation=-1.5707963 0.0 0.0 scale=1.0 1.0 1.0 light=area color=0.1 1.0 0.2 intensity=14.0 range=12.0 "
           "area_size=2.4 1.6 area_two_sided=1 area_mode=gi_only\n"},
      {"emissive", "34603460-0004-4346-8346-000000000004", 27u, 24u,
       "atlantis_scene_source_version: 27\nnode_count: 3\nactive_camera: 3\n"
       "node: node_id=1 guid=627b2d92-1854-4e38-9e92-537136c50c88 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 "
       "scale=1.0 1.0 1.0 mesh=caa7dc9c-6c16-4f93-bdec-53ac93791e16 material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
       "node: node_id=2 guid=05a37f62-c177-43db-a171-5a974592ae42 parent=none position=-1.3 1.0 1.3 rotation=0.0 0.0 0.0 "
       "scale=1.0 1.0 1.0 mesh=da09198f-d590-44f3-9049-ba5b43fe76cd material=1542b95d-74b5-48ba-82be-eddbe2843129 "
       "emissive_override=1 12.0 1.0 0.5\n"
       "node: node_id=3 guid=49cb0605-ee2a-4a3b-a0e7-2e1139d11828 parent=none position=0.0 4.5 7.5 rotation=-0.4636476 "
       "0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.0472 camera_near_z=0.1 camera_far_z=100.0\n"},
  };

  std::string origCatalogText;
  {
    std::ifstream in(ATLANTIS_ASSET_CATALOG_PATH, std::ios::binary);
    REQUIRE(in.good());
    origCatalogText.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  }
  auto parsedRecords = atlantis::asset_system::parseAssetCatalogRecords(origCatalogText);
  REQUIRE(parsedRecords.isOk());
  auto records = std::move(parsedRecords.value());
  const std::vector<atlantis::asset_system::AssetGuid> deps = {
      atlantis::asset_system::parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129").value(),
      atlantis::asset_system::parseAssetGuid("caa7dc9c-6c16-4f93-bdec-53ac93791e16").value(),
      atlantis::asset_system::parseAssetGuid("da09198f-d590-44f3-9049-ba5b43fe76cd").value(),
  };
  for (const auto& s : scenes) {
    const auto srcPath = workDir / (std::string(s.name) + ".scene.txt");
    const auto artPath = workDir / (std::string(s.name) + ".ascene");
    const auto metaPath = workDir / (std::string(s.name) + ".ascene.meta.txt");
    {
      std::ofstream out(srcPath, std::ios::binary | std::ios::trunc);
      out << s.source;
    }
    const auto guid = atlantis::asset_system::parseAssetGuid(s.guidText);
    REQUIRE(guid.isOk());
    REQUIRE(atlantis::asset_system::cookScene(srcPath.string(), guid.value(), artPath.string(), metaPath.string()).isOk());
    atlantis::asset_system::AssetCatalogRecord rec{};
    rec.guid = guid.value();
    rec.assetId = atlantis::asset_system::assetKey(guid.value());
    rec.type = atlantis::asset_system::CatalogAssetType::Scene;
    rec.source = {atlantis::asset_system::CatalogRoot::Assets, "scenes/test_spec0346_" + std::string(s.name) + ".scene.txt", ""};
    rec.artifact = "_tmp_spec0346_v24/" + std::string(s.name) + ".ascene";
    rec.metadata = "_tmp_spec0346_v24/" + std::string(s.name) + ".ascene.meta.txt";
    rec.artifactSchema = s.artifactSchema;
    rec.sourceSchema = s.sourceSchema;
    rec.tool = "atlantis-asset-cooker/1";
    rec.dependencies = deps;
    records.push_back(std::move(rec));
  }
  {
    std::ofstream out(catalogPath, std::ios::binary | std::ios::trunc);
    out << atlantis::asset_system::serializeAssetCatalog(std::move(records));
  }

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI Spec 0346 Scene Area & Emissive";
  const std::string catalogStr = catalogPath.generic_string();
  cfg.catalog_path = catalogStr.c_str();
  cfg.scene_guid = makeGuid(scenes[0].guidText);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_HIGH;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  auto capture = [&](const char* tag) {
    for (int i = 0; i < 6; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = workDir / (std::string(tag) + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    CHECK(w == 320u);
    CHECK(h == 180u);
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  const std::string pngBase = capture("base");

  const AtlantisGuid areaScene = makeGuid(scenes[1].guidText);
  REQUIRE(atlantis_rt_load_scene(rt, &areaScene) == ATLANTIS_RESULT_OK);
  const std::string pngArea = capture("area");
  CHECK(pngArea != pngBase);

  const AtlantisGuid cardScene = makeGuid(scenes[2].guidText);
  REQUIRE(atlantis_rt_load_scene(rt, &cardScene) == ATLANTIS_RESULT_OK);
  const std::string pngCard = capture("card");
  CHECK(pngCard != pngBase);
  CHECK(pngCard != pngArea);

  const AtlantisGuid emissiveScene = makeGuid(scenes[3].guidText);
  REQUIRE(atlantis_rt_load_scene(rt, &emissiveScene) == ATLANTIS_RESULT_OK);
  const std::string pngSceneEmissive = capture("scene_emissive");
  CHECK(pngSceneEmissive != pngBase);

  // C ABI per-entity override takes precedence over scene-authored Renderable emissive override.
  const AtlantisGuid sphereGuid = makeGuid("05a37f62-c177-43db-a171-5a974592ae42");
  const float cyan[3] = {0.2f, 10.0f, 14.0f};
  REQUIRE(atlantis_rt_set_entity_emissive(rt, &sphereGuid, cyan) == ATLANTIS_RESULT_OK);
  const std::string pngCapiOverride = capture("capi_override");
  CHECK(pngCapiOverride != pngSceneEmissive);

  // Clearing C ABI override falls back cleanly to the scene-authored emissive override.
  REQUIRE(atlantis_rt_set_entity_emissive(rt, &sphereGuid, nullptr) == ATLANTIS_RESULT_OK);
  const std::string pngRestored = capture("restored");
  CHECK(pngRestored != pngCapiOverride);

  std::filesystem::remove_all(workDir, ec);
  std::filesystem::remove(catalogPath, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Standalone C ABI v1.34 3D physics world runs zero-GPU with atomic faults and buffer reread",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  AtlantisPhysicsWorld* world = nullptr;
  AtlantisPhysicsWorldConfigV1 badCfg{};
  badCfg.struct_size = 8u;
  CHECK(atlantis_physics_world_create(&badCfg, &world) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(world == nullptr);

  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[0] = 0.0f;
  cfg.gravity[1] = -9.81f;
  cfg.gravity[2] = 0.0f;
  cfg.max_bodies = 16u;
  cfg.max_body_pairs = 128u;
  cfg.max_contact_constraints = 128u;
  cfg.temp_allocator_bytes = 256u * 1024u;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);
  REQUIRE(world != nullptr);

  auto makeBox = [](uint8_t motion, float x, float y, float z, float hx, float hy, float hz, float mass,
                    uint8_t tag) {
    AtlantisPhysicsCommandV1 c{};
    c.struct_size = sizeof(AtlantisPhysicsCommandV1);
    c.kind = ATLANTIS_PHYSICS_CMD_CREATE_BOX_BODY;
    c.entity_guid.bytes[0] = 0x34u;
    c.entity_guid.bytes[15] = tag;
    c.entity_generation = 7u;
    c.motion_type = motion;
    c.allow_sleep = 1u;
    c.enabled = 1u;
    c.mass = mass;
    c.position[0] = x;
    c.position[1] = y;
    c.position[2] = z;
    c.rotation[3] = 1.0f;
    c.half_extents[0] = hx;
    c.half_extents[1] = hy;
    c.half_extents[2] = hz;
    c.scale[0] = 1.0f;
    c.scale[1] = 1.0f;
    c.scale[2] = 1.0f;
    c.friction = 0.5f;
    c.linear_damping = 0.05f;
    c.angular_damping = 0.05f;
    return c;
  };

  // Atomic failure index check: cmd[0] valid, cmd[1] invalid negative half-extent -> zero mutation.
  AtlantisPhysicsCommandV1 badBatch[2] = {
      makeBox(ATLANTIS_PHYSICS_MOTION_STATIC, 0.0f, -0.5f, 0.0f, 10.0f, 0.5f, 10.0f, 0.0f, 1u),
      makeBox(ATLANTIS_PHYSICS_MOTION_DYNAMIC, 0.0f, 5.0f, 0.0f, -1.0f, 0.5f, 0.5f, 1.0f, 2u),
  };
  uint32_t failedIndex = 99u;
  CHECK(atlantis_physics_apply_commands(world, badBatch, 2u, nullptr, &failedIndex) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(failedIndex == 1u);

  AtlantisPhysicsWorldStatsV1 stats{};
  stats.struct_size = sizeof(AtlantisPhysicsWorldStatsV1);
  REQUIRE(atlantis_physics_world_get_stats(world, &stats) == ATLANTIS_RESULT_OK);
  CHECK(stats.live_bodies == 0u);

  // Create floor + dynamic box and step once.
  AtlantisPhysicsCommandV1 goodBatch[2] = {
      makeBox(ATLANTIS_PHYSICS_MOTION_STATIC, 0.0f, -0.5f, 0.0f, 10.0f, 0.5f, 10.0f, 0.0f, 1u),
      makeBox(ATLANTIS_PHYSICS_MOTION_DYNAMIC, 0.0f, 5.0f, 0.0f, 0.5f, 0.5f, 0.5f, 1.0f, 2u),
  };
  AtlantisPhysicsBodyHandle handles[2]{};
  REQUIRE(atlantis_physics_apply_commands(world, goodBatch, 2u, handles, &failedIndex) == ATLANTIS_RESULT_OK);
  CHECK(handles[0].world_id != 0u);
  CHECK(handles[1].world_id == handles[0].world_id);
  CHECK(handles[1].generation != 0u);

  REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, 1u) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_physics_step(world, 1.0f / 60.0f, 1u) == ATLANTIS_RESULT_REFUSED);

  // Buffer-too-small reread must report out_required without re-simulating.
  uint32_t count = 99u;
  uint32_t required = 0u;
  CHECK(atlantis_physics_read_changes(world, nullptr, 0u, &count, &required) == ATLANTIS_RESULT_REFUSED);
  CHECK(count == 0u);
  CHECK(required == 1u);

  AtlantisPhysicsBodyStateV1 state{};
  REQUIRE(atlantis_physics_read_changes(world, &state, 1u, &count, &required) == ATLANTIS_RESULT_OK);
  CHECK(count == 1u);
  CHECK(required == 1u);
  CHECK(state.handle.slot == handles[1].slot);
  CHECK(state.handle.generation == handles[1].generation);
  CHECK(state.entity_guid.bytes[15] == 2u);
  CHECK(state.entity_generation == 7u);
  CHECK(state.position[1] < 5.0f);

  REQUIRE(atlantis_physics_world_get_stats(world, &stats) == ATLANTIS_RESULT_OK);
  CHECK(stats.live_bodies == 2u);
  CHECK(stats.step_count == 1u);

  atlantis_physics_world_destroy(world);
}

TEST_CASE("Standalone C ABI v1.35 3D physics V2 commands, queries & events work zero-GPU with reread safety",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[0] = 0.0f;
  cfg.gravity[1] = -9.81f;
  cfg.gravity[2] = 0.0f;
  cfg.max_bodies = 32u;
  cfg.max_body_pairs = 256u;
  cfg.max_contact_constraints = 256u;
  cfg.temp_allocator_bytes = 256u * 1024u;

  AtlantisPhysicsWorld* world = nullptr;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);
  REQUIRE(world != nullptr);

  auto makeV2 = [](uint8_t motion, uint8_t shape, float x, float y, float z, float p0, float p1, float p2,
                   uint32_t layer, uint32_t mask, uint8_t extraFlags, uint8_t tag, uint32_t tagId) {
    AtlantisPhysicsCommandV2 c{};
    c.struct_size = sizeof(AtlantisPhysicsCommandV2);
    c.kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
    c.entity_guid.bytes[0] = 0x35u;
    c.entity_guid.bytes[15] = tag;
    c.entity_generation = 3u;
    c.motion_type = motion;
    c.shape_kind = shape;
    c.motion_quality = ATLANTIS_PHYSICS_QUALITY_DISCRETE;
    c.flags = static_cast<uint8_t>(ATLANTIS_PHYSICS_CMD_V2_FLAG_ALLOW_SLEEP | ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED |
                                   extraFlags);
    c.layer_bits = layer;
    c.collision_mask = mask;
    c.tag_id = tagId;
    c.collider_id = tag;
    c.mass = (motion == ATLANTIS_PHYSICS_MOTION_DYNAMIC) ? 1.0f : 0.0f;
    c.gravity_factor = 1.0f;
    c.friction = 0.5f;
    c.linear_damping = 0.05f;
    c.angular_damping = 0.05f;
    c.position[0] = x;
    c.position[1] = y;
    c.position[2] = z;
    c.rotation[3] = 1.0f;
    c.shape_params[0] = p0;
    c.shape_params[1] = p1;
    c.shape_params[2] = p2;
    c.scale[0] = 1.0f;
    c.scale[1] = 1.0f;
    c.scale[2] = 1.0f;
    return c;
  };

  // Fault check: LinearCast CCD on Static body refused at exact index 1 with zero partial mutation.
  AtlantisPhysicsCommandV2 badV2[2] = {
      makeV2(ATLANTIS_PHYSICS_MOTION_STATIC, ATLANTIS_PHYSICS_SHAPE_BOX, 0.0f, -0.5f, 0.0f, 10.0f, 0.5f, 10.0f, 1u,
             0xFFFFFFFFu, 0u, 1u, 0u),
      makeV2(ATLANTIS_PHYSICS_MOTION_STATIC, ATLANTIS_PHYSICS_SHAPE_SPHERE, 0.0f, 1.0f, 0.0f, 0.5f, 0.0f, 0.0f, 1u,
             0xFFFFFFFFu, 0u, 2u, 0u),
  };
  badV2[1].motion_quality = ATLANTIS_PHYSICS_QUALITY_LINEAR_CAST;
  uint32_t failedIdx = 99u;
  CHECK(atlantis_physics_apply_commands_v2(world, badV2, 2u, nullptr, &failedIdx) == ATLANTIS_RESULT_REFUSED);
  CHECK(failedIdx == 1u);

  // Create floor, trigger zone (tagId=55), and falling sphere overlapping trigger immediately.
  AtlantisPhysicsCommandV2 goodV2[3] = {
      makeV2(ATLANTIS_PHYSICS_MOTION_STATIC, ATLANTIS_PHYSICS_SHAPE_BOX, 0.0f, -0.5f, 0.0f, 10.0f, 0.5f, 10.0f,
             1u << 0, 0xFFFFFFFFu, 0u, 1u, 10u),
      makeV2(ATLANTIS_PHYSICS_MOTION_STATIC, ATLANTIS_PHYSICS_SHAPE_BOX, 0.0f, 1.0f, 0.0f, 2.0f, 1.0f, 2.0f, 1u << 2,
             0xFFFFFFFFu, ATLANTIS_PHYSICS_CMD_V2_FLAG_IS_TRIGGER, 2u, 55u),
      makeV2(ATLANTIS_PHYSICS_MOTION_DYNAMIC, ATLANTIS_PHYSICS_SHAPE_SPHERE, 0.0f, 1.0f, 0.0f, 0.5f, 0.0f, 0.0f,
             1u << 1, 0xFFFFFFFFu, 0u, 3u, 30u),
  };
  AtlantisPhysicsBodyHandle handles[3]{};
  REQUIRE(atlantis_physics_apply_commands_v2(world, goodV2, 3u, handles, &failedIdx) == ATLANTIS_RESULT_OK);

  // Query batch: raycast down excluding triggers hits sphere; including triggers hits trigger box first.
  AtlantisPhysicsQueryV1 queries[2]{};
  for (int i = 0; i < 2; ++i) {
    queries[i].struct_size = sizeof(AtlantisPhysicsQueryV1);
    queries[i].kind = ATLANTIS_PHYSICS_QUERY_RAYCAST;
    queries[i].layer_mask = 0xFFFFFFFFu;
    queries[i].max_distance = 10.0f;
    queries[i].origin[1] = 5.0f;
    queries[i].direction[1] = -1.0f;
    queries[i].rotation[3] = 1.0f;
  }
  queries[0].flags = ATLANTIS_PHYSICS_QUERY_FLAG_CLOSEST_ONLY | ATLANTIS_PHYSICS_QUERY_FLAG_IGNORE_BACKFACES;
  queries[1].flags = ATLANTIS_PHYSICS_QUERY_FLAG_CLOSEST_ONLY | ATLANTIS_PHYSICS_QUERY_FLAG_INCLUDE_TRIGGERS |
                     ATLANTIS_PHYSICS_QUERY_FLAG_IGNORE_BACKFACES;

  AtlantisPhysicsQueryRangeV1 ranges[2]{};
  uint32_t hitCount = 0u, reqHits = 0u;
  CHECK(atlantis_physics_query_batch(world, queries, 2u, nullptr, 0u, ranges, &hitCount, &reqHits) ==
        ATLANTIS_RESULT_REFUSED);
  CHECK(reqHits == 2u);

  AtlantisPhysicsQueryHitV1 hits[2]{};
  REQUIRE(atlantis_physics_query_batch(world, queries, 2u, hits, 2u, ranges, &hitCount, &reqHits) ==
          ATLANTIS_RESULT_OK);
  REQUIRE(hitCount == 2u);
  CHECK(hits[0].entity_guid.bytes[15] == 3u);
  CHECK(hits[1].entity_guid.bytes[15] == 2u);
  CHECK((hits[1].flags & ATLANTIS_PHYSICS_QUERY_HIT_FLAG_IS_TRIGGER) == ATLANTIS_PHYSICS_QUERY_HIT_FLAG_IS_TRIGGER);

  // Step once -> TriggerEnter event buffered; verify BufferTooSmall reread without re-simulating.
  REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, 1u) == ATLANTIS_RESULT_OK);
  uint32_t evCount = 0u, evReq = 0u;
  CHECK(atlantis_physics_read_events(world, nullptr, 0u, &evCount, &evReq) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(evReq >= 1u);

  std::vector<AtlantisPhysicsEventV1> events(evReq);
  REQUIRE(atlantis_physics_read_events(world, events.data(), evReq, &evCount, &evReq) == ATLANTIS_RESULT_OK);
  REQUIRE(evCount == events.size());
  bool sawTrigEnter = false;
  for (const auto& e : events) {
    if (e.kind == ATLANTIS_PHYSICS_EVENT_TRIGGER_ENTER && e.tag_id_a == 55u && e.entity_b_guid.bytes[15] == 3u) {
      sawTrigEnter = true;
    }
  }
  CHECK(sawTrigEnter);

  atlantis_physics_world_destroy(world);
}

TEST_CASE("Spec 0349 C ABI v1.36 Deferred ProbeSurfel Froxel Volumetric Fog, god-rays, local beams & GI coupling",
          "[runtime_capi][spec0349]") {
  auto makeFog = [](bool enabled, float density) {
    AtlantisVolumetricFogV1 f{};
    f.struct_size = sizeof(AtlantisVolumetricFogV1);
    f.enabled = enabled ? 1u : 0u;
    f.density = density;
    f.anisotropy = 0.65f;
    f.albedo_rgb[0] = 0.92f;
    f.albedo_rgb[1] = 0.94f;
    f.albedo_rgb[2] = 0.96f;
    f.extinction_scale = 1.0f;
    f.height_base = -2.0f;
    f.height_falloff = 0.05f;
    f.max_distance = 48.0f;
    f.gi_contribution = 0.0f;
    f.sun_scattering_scale = 2.0f;
    f.local_light_scattering_scale = 0.0f;
    f.temporal_blend = 0.0f;
    f.affect_sky = 1.0f;
    return f;
  };

  const AtlantisVolumetricFogV1 sampleFog = makeFog(true, 0.05f);
  CHECK(atlantis_rt_set_volumetric_fog(nullptr, &sampleFog) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_clear_volumetric_fog(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Spec 0349 Deferred Volumetric Fog";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_HIGH;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  // Strict C ABI argument validation leaves state unchanged.
  AtlantisVolumetricFogV1 bad = sampleFog;
  bad.struct_size = 16u;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.enabled = 2u;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.flags = 1u;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.density = -0.05f;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.anisotropy = 0.95f;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.max_distance = 4.0f;
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = sampleFog;
  bad.density = std::numeric_limits<float>::quiet_NaN();
  CHECK(atlantis_rt_set_volumetric_fog(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_spec0349_deferred_volfog";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  auto capture = [&](const char* tag, int stepFrames = 3) {
    for (int i = 0; i < stepFrames; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = capDir / (std::string(tag) + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    CHECK(w == 320u);
    CHECK(h == 180u);
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  // 1. Bit-exact zero-density identity & clear restoration on deterministic Deferred (GI Off).
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  const std::string pngDetBase = capture("det_base", 2);
  const AtlantisVolumetricFogV1 zeroFog = makeFog(true, 0.0f);
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &zeroFog) == ATLANTIS_RESULT_OK);
  const std::string pngZero = capture("zero", 2);
  CHECK((pngZero == pngDetBase));

  // Switch back to ProbeSurfel High GI for full GI + volumetric lighting tests.
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_HIGH) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_clear_volumetric_fog(rt) == ATLANTIS_RESULT_OK);
  const std::string pngBase = capture("base", 4);

  // 2. Directional sun scattering + HG anisotropy difference (forward vs backward phase).
  AtlantisVolumetricFogV1 sunFwd = makeFog(true, 0.06f);
  sunFwd.anisotropy = 0.75f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &sunFwd) == ATLANTIS_RESULT_OK);
  const std::string pngSunFwd = capture("sun_fwd", 3);
  CHECK((pngSunFwd != pngBase));

  AtlantisVolumetricFogV1 sunBack = sunFwd;
  sunBack.anisotropy = -0.35f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &sunBack) == ATLANTIS_RESULT_OK);
  const std::string pngSunBack = capture("sun_back", 3);
  CHECK((pngSunBack != pngSunFwd));

  // 3. Local Spot cone beam & Area light volumetric scattering.
  AtlantisVolumetricFogV1 localFog = makeFog(true, 0.08f);
  localFog.sun_scattering_scale = 0.0f;
  localFog.local_light_scattering_scale = 4.0f;
  localFog.gi_contribution = 0.0f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &localFog) == ATLANTIS_RESULT_OK);
  const std::string pngLocalDark = capture("local_dark", 3);

  AtlantisDynamicLight spot{};
  spot.struct_size = sizeof(AtlantisDynamicLight);
  spot.kind = ATLANTIS_DYNAMIC_LIGHT_SPOT;
  spot.position[0] = 0.0f;
  spot.position[1] = 3.0f;
  spot.position[2] = 2.0f;
  spot.direction[0] = 0.0f;
  spot.direction[1] = -0.8f;
  spot.direction[2] = -0.6f;
  spot.color[0] = 1.0f;
  spot.color[1] = 0.45f;
  spot.color[2] = 0.15f;
  spot.intensity = 40.0f;
  spot.range = 16.0f;
  spot.inner_cone_radians = 0.25f;
  spot.outer_cone_radians = 0.55f;
  REQUIRE(atlantis_rt_set_dynamic_lights(rt, &spot, 1u) == ATLANTIS_RESULT_OK);
  const std::string pngSpotBeam = capture("spot_beam", 3);
  CHECK((pngSpotBeam != pngLocalDark));
  REQUIRE(atlantis_rt_set_dynamic_lights(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);

  AtlantisAreaLight area{};
  area.struct_size = sizeof(AtlantisAreaLight);
  area.flags = ATLANTIS_AREA_LIGHT_FLAG_AFFECT_DIRECT | ATLANTIS_AREA_LIGHT_FLAG_AFFECT_GI |
               ATLANTIS_AREA_LIGHT_FLAG_TWO_SIDED;
  area.position[0] = 0.0f;
  area.position[1] = 2.5f;
  area.position[2] = 1.5f;
  area.range = 14.0f;
  area.right[0] = 1.0f;
  area.half_width = 1.2f;
  area.up[2] = -1.0f;
  area.half_height = 0.8f;
  area.color[0] = 0.15f;
  area.color[1] = 0.85f;
  area.color[2] = 1.0f;
  area.intensity = 24.0f;
  REQUIRE(atlantis_rt_set_area_lights(rt, &area, 1u) == ATLANTIS_RESULT_OK);
  const std::string pngAreaFog = capture("area_fog", 3);
  CHECK((pngAreaFog != pngLocalDark));
  REQUIRE(atlantis_rt_set_area_lights(rt, nullptr, 0u) == ATLANTIS_RESULT_OK);

  // 4. WorldProbe GI coupling + temporal accumulation stepping (Fatal-VVL clean).
  AtlantisVolumetricFogV1 giFog = makeFog(true, 0.08f);
  giFog.sun_scattering_scale = 0.0f;
  giFog.local_light_scattering_scale = 0.0f;
  giFog.gi_contribution = 2.5f;
  giFog.temporal_blend = 0.85f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &giFog) == ATLANTIS_RESULT_OK);
  const std::string pngGiFog = capture("gi_fog", 4);
  CHECK((pngGiFog != pngLocalDark));

  // 5. Clear disables passes and restores deterministic baseline cleanly.
  REQUIRE(atlantis_rt_clear_volumetric_fog(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  const std::string pngCleared = capture("cleared", 2);
  CHECK((pngCleared == pngDetBase));

  std::filesystem::remove_all(capDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0349 C ABI v1.36 Forward headless Froxel Volumetric Fog with ProbeWorld Low GI",
          "[runtime_capi][spec0349][forward]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Spec 0349 Forward Volumetric Fog";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_spec0349_forward_volfog";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  auto capture = [&](const char* tag) {
    for (int i = 0; i < 3; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = capDir / (std::string(tag) + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  // Verify bit-exact identity on deterministic Forward Legacy (GI Off), then test Forward ProbeWorld Low + Fog.
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  const std::string pngFwdDetBase = capture("fwd_det_base");

  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_LOW) == ATLANTIS_RESULT_OK);
  const std::string pngBase = capture("fwd_base");
  AtlantisVolumetricFogV1 fog{};
  fog.struct_size = sizeof(AtlantisVolumetricFogV1);
  fog.enabled = 1u;
  fog.density = 0.06f;
  fog.anisotropy = 0.70f;
  fog.albedo_rgb[0] = 0.90f;
  fog.albedo_rgb[1] = 0.92f;
  fog.albedo_rgb[2] = 0.96f;
  fog.extinction_scale = 1.0f;
  fog.height_base = -2.0f;
  fog.height_falloff = 0.05f;
  fog.max_distance = 48.0f;
  fog.gi_contribution = 1.25f;
  fog.sun_scattering_scale = 2.0f;
  fog.local_light_scattering_scale = 1.0f;
  fog.temporal_blend = 0.80f;
  fog.affect_sky = 1.0f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &fog) == ATLANTIS_RESULT_OK);
  const std::string pngFog = capture("fwd_fog");
  CHECK((pngFog != pngBase));

  // Also test Forward Legacy (GI Off) + Volumetric Fog directly via captureForward path.
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  const std::string pngFwdLegacyFog = capture("fwd_legacy_fog");
  CHECK((pngFwdLegacyFog != pngFwdDetBase));

  REQUIRE(atlantis_rt_clear_volumetric_fog(rt) == ATLANTIS_RESULT_OK);
  const std::string pngCleared = capture("fwd_cleared");
  CHECK((pngCleared == pngFwdDetBase));

  std::filesystem::remove_all(capDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Standalone C ABI v1.37 3D physics complex shapes, cooking, V3 LocalCenter/scale & debug lines work zero-GPU",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  uint32_t major = 0u, minor = 0u, patch = 0u;
  atlantis_rt_abi_version(&major, &minor, &patch);
  CHECK(major == 1u);
  CHECK(minor >= 37u);

  // 1. Cook a ConvexHull cube via C ABI v1.37 (BufferTooSmall reread + deterministic bytes).
  const float verts[24] = {
      -0.5f, -0.5f, -0.5f, 0.5f, -0.5f, -0.5f, 0.5f, 0.5f, -0.5f, -0.5f, 0.5f, -0.5f,
      -0.5f, -0.5f,  0.5f, 0.5f, -0.5f,  0.5f, 0.5f, 0.5f,  0.5f, -0.5f, 0.5f,  0.5f,
  };
  AtlantisPhysicsShapeCookDescV1 cookDesc{};
  cookDesc.struct_size = sizeof(AtlantisPhysicsShapeCookDescV1);
  cookDesc.shape_kind = ATLANTIS_PHYSICS_SHAPE_CONVEX_HULL;
  cookDesc.vertex_float_count = 24u;
  cookDesc.vertices_xyz = verts;
  cookDesc.convex_hull_max_error = 0.02f;
  cookDesc.simplify_target_ratio = 1.0f;
  cookDesc.source_content_sha256[0] = 0x5Au;

  uint32_t outSize = 0u, required = 0u;
  CHECK(atlantis_physics_cook_shape(&cookDesc, nullptr, 0u, &outSize, &required) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(required > 104u);

  std::vector<uint8_t> blob(required);
  REQUIRE(atlantis_physics_cook_shape(&cookDesc, blob.data(), required, &outSize, &required) == ATLANTIS_RESULT_OK);
  CHECK(outSize == required);

  // 2. Restore blob into world, spawn Dynamic scaled + offset ConvexHull via CommandV3, and extract debug lines.
  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[1] = -9.81f;
  cfg.max_bodies = 32u;
  cfg.max_body_pairs = 256u;
  cfg.max_contact_constraints = 256u;
  cfg.temp_allocator_bytes = 256u * 1024u;

  AtlantisPhysicsWorld* world = nullptr;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);

  AtlantisPhysicsShapeHandle hullHandle{};
  REQUIRE(atlantis_physics_shape_create_from_blob(world, blob.data(), outSize, &hullHandle) == ATLANTIS_RESULT_OK);
  CHECK(hullHandle.generation != 0u);

  // Corrupt blob rejected cleanly.
  std::vector<uint8_t> corruptBlob = blob;
  corruptBlob.back() ^= 0x55u;
  AtlantisPhysicsShapeHandle badShape{};
  CHECK(atlantis_physics_shape_create_from_blob(world, corruptBlob.data(), outSize, &badShape) ==
        ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisPhysicsCommandV3 cmds[2]{};
  cmds[0].struct_size = sizeof(AtlantisPhysicsCommandV3);
  cmds[0].kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
  cmds[0].entity_guid.bytes[15] = 1u;
  cmds[0].entity_generation = 1u;
  cmds[0].motion_type = ATLANTIS_PHYSICS_MOTION_STATIC;
  cmds[0].shape_kind = ATLANTIS_PHYSICS_SHAPE_BOX;
  cmds[0].flags = ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED;
  cmds[0].layer_bits = 1u;
  cmds[0].collision_mask = 0xFFFFFFFFu;
  cmds[0].position[1] = -1.0f;
  cmds[0].rotation[3] = 1.0f;
  cmds[0].shape_params[0] = 10.0f;
  cmds[0].shape_params[1] = 1.0f;
  cmds[0].shape_params[2] = 10.0f;
  cmds[0].scale[0] = 1.0f;
  cmds[0].scale[1] = 1.0f;
  cmds[0].scale[2] = 1.0f;

  cmds[1] = cmds[0];
  cmds[1].entity_guid.bytes[15] = 2u;
  cmds[1].motion_type = ATLANTIS_PHYSICS_MOTION_DYNAMIC;
  cmds[1].shape_kind = ATLANTIS_PHYSICS_SHAPE_CONVEX_HULL;
  cmds[1].shape_handle = hullHandle;
  cmds[1].flags = ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED | ATLANTIS_PHYSICS_CMD_V2_FLAG_ALLOW_SLEEP;
  cmds[1].mass = 1.0f;
  cmds[1].gravity_factor = 1.0f;
  cmds[1].friction = 0.5f;
  cmds[1].position[1] = 3.0f;
  cmds[1].local_center[1] = 0.5f;
  cmds[1].scale[0] = 2.0f;
  cmds[1].scale[1] = 1.0f;
  cmds[1].scale[2] = 1.5f;

  AtlantisPhysicsBodyHandle handles[2]{};
  uint32_t failedIdx = 99u;
  REQUIRE(atlantis_physics_apply_commands_v3(world, cmds, 2u, handles, &failedIdx) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_physics_shape_destroy(world, hullHandle) == ATLANTIS_RESULT_OK);

  AtlantisPhysicsDebugDrawOptionsV1 dbgOpts{};
  dbgOpts.struct_size = sizeof(AtlantisPhysicsDebugDrawOptionsV1);
  dbgOpts.flags = ATLANTIS_PHYSICS_DEBUG_FLAG_SOLID_BODIES | ATLANTIS_PHYSICS_DEBUG_FLAG_CENTER_OF_MASS;
  dbgOpts.max_segments = 4096u;

  uint32_t lineCount = 0u, lineReq = 0u;
  CHECK(atlantis_physics_extract_debug_lines(world, &dbgOpts, nullptr, 0u, &lineCount, &lineReq) ==
        ATLANTIS_RESULT_REFUSED);
  REQUIRE(lineReq > 12u);

  std::vector<AtlantisDebugLineV1> lines(lineReq);
  REQUIRE(atlantis_physics_extract_debug_lines(world, &dbgOpts, lines.data(), lineReq, &lineCount, &lineReq) ==
          ATLANTIS_RESULT_OK);
  CHECK(lineCount == lineReq);

  atlantis_physics_world_destroy(world);
}

namespace {
void runSpec0352OpenWorldCheck(uint32_t renderPath, uint32_t giTier, const char* prefix) {
  const auto buildRoot = std::filesystem::path(ATLANTIS_ASSET_CATALOG_PATH).parent_path();
  const auto workDir = buildRoot / (std::string("_tmp_spec0352_") + prefix);
  const auto catalogPath = buildRoot / (std::string("_tmp_spec0352_") + prefix + "_catalog.txt");
  std::error_code ec;
  std::filesystem::remove_all(workDir, ec);
  std::filesystem::remove(catalogPath, ec);
  std::filesystem::create_directories(workDir, ec);

  // 160 m x 160 m open-world ground slab + camera at (0, 2, 0) looking at z = -48 m (> 32 m Far cascade & > 6 m Low Near).
  const std::string commonNodes =
      "node: node_id=1 guid=35203520-0001-4352-8352-000000000001 parent=none position=0.0 -0.5 0.0 "
      "rotation=0.0 0.0 0.0 scale=160.0 1.0 160.0 mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b "
      "material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=2 guid=35203520-0002-4352-8352-000000000002 parent=none position=0.0 2.0 0.0 "
      "rotation=-0.04 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=0.95 camera_near_z=0.2 camera_far_z=250.0\n";

  // Cave/overhang at z = -48 m (x in [-12, +12], roof at y = 6..8 m, tall walls on left/right/back).
  const std::string caveNodes =
      "node: node_id=3 guid=35203520-0003-4352-8352-000000000003 parent=none position=0.0 7.0 -48.0 "
      "rotation=0.0 0.0 0.0 scale=24.0 2.0 24.0 mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b "
      "material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=4 guid=35203520-0004-4352-8352-000000000004 parent=none position=-11.0 3.5 -48.0 "
      "rotation=0.0 0.0 0.0 scale=2.0 7.0 24.0 mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b "
      "material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=5 guid=35203520-0005-4352-8352-000000000005 parent=none position=11.0 3.5 -48.0 "
      "rotation=0.0 0.0 0.0 scale=2.0 7.0 24.0 mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b "
      "material=1542b95d-74b5-48ba-82be-eddbe2843129\n"
      "node: node_id=6 guid=35203520-0006-4352-8352-000000000006 parent=none position=0.0 3.5 -59.0 "
      "rotation=0.0 0.0 0.0 scale=24.0 7.0 2.0 mesh=3b9b8177-eac1-4139-b203-a49d5577eb3b "
      "material=1542b95d-74b5-48ba-82be-eddbe2843129\n";

  struct SceneDef {
    const char* name;
    const char* guidText;
    std::string source;
  };
  const std::vector<SceneDef> scenes = {
      {"cave", "35203520-00a1-4352-8352-0000000000a1",
       "atlantis_scene_source_version: 7\nnode_count: 6\nactive_camera: 2\n" + commonNodes + caveNodes},
      {"plateau", "35203520-00a2-4352-8352-0000000000a2",
       "atlantis_scene_source_version: 7\nnode_count: 2\nactive_camera: 2\n" + commonNodes},
  };

  std::string origCatalogText;
  {
    std::ifstream in(ATLANTIS_ASSET_CATALOG_PATH, std::ios::binary);
    REQUIRE(in.good());
    origCatalogText.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  }
  auto parsedRecords = atlantis::asset_system::parseAssetCatalogRecords(origCatalogText);
  REQUIRE(parsedRecords.isOk());
  auto records = std::move(parsedRecords.value());
  const std::vector<atlantis::asset_system::AssetGuid> deps = {
      atlantis::asset_system::parseAssetGuid("1542b95d-74b5-48ba-82be-eddbe2843129").value(),
      atlantis::asset_system::parseAssetGuid("3b9b8177-eac1-4139-b203-a49d5577eb3b").value(),
  };
  const std::string relDir = std::string("_tmp_spec0352_") + prefix;
  for (const auto& s : scenes) {
    const auto srcPath = workDir / (std::string(s.name) + ".scene.txt");
    const auto artPath = workDir / (std::string(s.name) + ".ascene");
    const auto metaPath = workDir / (std::string(s.name) + ".ascene.meta.txt");
    {
      std::ofstream out(srcPath, std::ios::binary | std::ios::trunc);
      out << s.source;
    }
    const auto guid = atlantis::asset_system::parseAssetGuid(s.guidText);
    REQUIRE(guid.isOk());
    REQUIRE(atlantis::asset_system::cookScene(srcPath.string(), guid.value(), artPath.string(), metaPath.string()).isOk());
    atlantis::asset_system::AssetCatalogRecord rec{};
    rec.guid = guid.value();
    rec.assetId = atlantis::asset_system::assetKey(guid.value());
    rec.type = atlantis::asset_system::CatalogAssetType::Scene;
    rec.source = {atlantis::asset_system::CatalogRoot::Assets, "scenes/test_spec0352_" + std::string(s.name) + ".scene.txt", ""};
    rec.artifact = relDir + "/" + std::string(s.name) + ".ascene";
    rec.metadata = relDir + "/" + std::string(s.name) + ".ascene.meta.txt";
    rec.artifactSchema = 7u;
    rec.sourceSchema = 7u;
    rec.tool = "atlantis-asset-cooker/1";
    rec.dependencies = deps;
    records.push_back(std::move(rec));
  }
  {
    std::ofstream out(catalogPath, std::ios::binary | std::ios::trunc);
    out << atlantis::asset_system::serializeAssetCatalog(std::move(records));
  }

  const std::string catalogStr = catalogPath.generic_string();
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = prefix;
  cfg.catalog_path = catalogStr.c_str();
  cfg.scene_guid = makeGuid(scenes[0].guidText);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = renderPath;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = giTier;

  AtlantisRuntime* rt = nullptr;
  const auto createRes = atlantis_rt_create_ex(&cfg, &opts, &rt);
  INFO("last_error: " << (atlantis_rt_last_error() ? atlantis_rt_last_error() : ""));
  REQUIRE(createRes == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  auto capture = [&](const char* tag) {
    for (int i = 0; i < 4; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = workDir / (std::string(prefix) + "_" + tag + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  // 1. 48 m cave with Far-Field Sky GI active vs GI Off (unoccluded sky SH leak).
  const std::string pngCaveGi = capture("cave_gi");
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, ATLANTIS_GI_QUALITY_OFF) == ATLANTIS_RESULT_OK);
  const std::string pngCaveOff = capture("cave_off");
  CHECK((pngCaveGi != pngCaveOff));

  // 2. Re-enable GI + Volumetric Fog coupling at 48 m (Fatal-VVL clean).
  REQUIRE(atlantis_rt_set_gi_quality_tier(rt, giTier) == ATLANTIS_RESULT_OK);
  AtlantisVolumetricFogV1 fog{};
  fog.struct_size = sizeof(AtlantisVolumetricFogV1);
  fog.enabled = 1u;
  fog.density = 0.025f;
  fog.anisotropy = 0.65f;
  fog.albedo_rgb[0] = 0.90f;
  fog.albedo_rgb[1] = 0.92f;
  fog.albedo_rgb[2] = 0.96f;
  fog.extinction_scale = 1.0f;
  fog.height_base = 0.0f;
  fog.height_falloff = 0.05f;
  fog.max_distance = 120.0f;
  fog.gi_contribution = 1.5f;
  fog.sun_scattering_scale = 1.0f;
  fog.local_light_scattering_scale = 1.0f;
  fog.temporal_blend = 0.80f;
  fog.affect_sky = 1.0f;
  REQUIRE(atlantis_rt_set_volumetric_fog(rt, &fog) == ATLANTIS_RESULT_OK);
  const std::string pngCaveFog = capture("cave_fog");
  CHECK((pngCaveFog != pngCaveGi));
  REQUIRE(atlantis_rt_clear_volumetric_fog(rt) == ATLANTIS_RESULT_OK);

  // 3. Switch cleanly to open-plateau scene (rebuilds Far-Field without stale cave overhang).
  const AtlantisGuid plateauGuid = makeGuid(scenes[1].guidText);
  REQUIRE(atlantis_rt_load_scene(rt, &plateauGuid) == ATLANTIS_RESULT_OK);
  const std::string pngPlateauGi = capture("plateau_gi");
  CHECK((pngPlateauGi != pngCaveGi));

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
  std::filesystem::remove_all(workDir, ec);
  std::filesystem::remove(catalogPath, ec);
}
}  // namespace

TEST_CASE("Spec 0352 Large-World Far-Field Sky Visibility & Long-Range GI (Deferred High + Volumetric Fog)",
          "[runtime_capi][gpu][headless][spec0352]") {
  runSpec0352OpenWorldCheck(ATLANTIS_RENDER_PATH_DEFERRED, ATLANTIS_GI_QUALITY_HIGH, "def_high");
}

TEST_CASE("Spec 0352 Large-World Far-Field Sky Visibility & Long-Range GI (Forward Low mobileLocal64)",
          "[runtime_capi][gpu][headless][spec0352][forward]") {
  runSpec0352OpenWorldCheck(ATLANTIS_RENDER_PATH_FORWARD, ATLANTIS_GI_QUALITY_LOW, "fwd_low");
}

TEST_CASE("Standalone C ABI v1.39 3D physics character controller lifecycle, controls, teleport & reread work zero-GPU",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  uint32_t major = 0u, minor = 0u, patch = 0u;
  atlantis_rt_abi_version(&major, &minor, &patch);
  CHECK(major == 1u);
  CHECK(minor >= 39u);

  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[1] = -9.81f;
  cfg.max_bodies = 32u;
  cfg.max_body_pairs = 256u;
  cfg.max_contact_constraints = 256u;
  cfg.temp_allocator_bytes = 256u * 1024u;

  AtlantisPhysicsWorld* world = nullptr;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);

  // Static floor at y=0 (top face).
  AtlantisPhysicsCommandV3 floorCmd{};
  floorCmd.struct_size = sizeof(AtlantisPhysicsCommandV3);
  floorCmd.kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
  floorCmd.entity_guid.bytes[15] = 1u;
  floorCmd.entity_generation = 1u;
  floorCmd.motion_type = ATLANTIS_PHYSICS_MOTION_STATIC;
  floorCmd.shape_kind = ATLANTIS_PHYSICS_SHAPE_BOX;
  floorCmd.flags = ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED;
  floorCmd.layer_bits = 1u;
  floorCmd.collision_mask = 0xFFFFFFFFu;
  floorCmd.position[1] = -0.5f;
  floorCmd.rotation[3] = 1.0f;
  floorCmd.shape_params[0] = 20.0f;
  floorCmd.shape_params[1] = 0.5f;
  floorCmd.shape_params[2] = 20.0f;
  floorCmd.scale[0] = 1.0f;
  floorCmd.scale[1] = 1.0f;
  floorCmd.scale[2] = 1.0f;
  AtlantisPhysicsBodyHandle floorHandle{};
  REQUIRE(atlantis_physics_apply_commands_v3(world, &floorCmd, 1u, &floorHandle, nullptr) == ATLANTIS_RESULT_OK);

  // Reject bad struct_size and bad reserved cleanly.
  AtlantisPhysicsCharacterCreateDescV1 desc{};
  desc.struct_size = 16u;
  AtlantisPhysicsCharacterHandle ch{};
  CHECK(atlantis_physics_character_create(world, &desc, &ch) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  desc = AtlantisPhysicsCharacterCreateDescV1{};
  desc.struct_size = sizeof(AtlantisPhysicsCharacterCreateDescV1);
  desc.flags = ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_ENABLE_INNER_BODY |
               ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_INHERIT_GROUND_VELOCITY |
               ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_PUSH_DYNAMIC_BODIES |
               ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_SYNC_TRANSFORM_TO_WORLD;
  desc.entity.bytes[0] = 0x39u;
  desc.entity.bytes[15] = 2u;
  desc.entity_generation = 4u;
  desc.position[1] = 0.05f;
  desc.rotation[3] = 1.0f;
  desc.radius = 0.35f;
  desc.height = 1.80f;
  desc.mass = 70.0f;
  desc.max_strength = 150.0f;
  desc.max_slope_radians = 0.78539816f;
  desc.max_step_height = 0.40f;
  desc.stick_to_floor_step_down = 0.50f;
  desc.character_padding = 0.02f;
  desc.predictive_contact_distance = 0.10f;
  desc.penetration_recovery_speed = 1.0f;
  desc.layer_bits = 2u;
  desc.collision_mask = 0xFFFFFFFFu;
  desc.tag_id = 88u;
  desc.collider_id = 1u;
  REQUIRE(atlantis_physics_character_create(world, &desc, &ch) == ATLANTIS_RESULT_OK);
  CHECK(ch.generation != 0u);

  // Atomic batch validation on set_controls: index 1 invalid handle fails with zero mutation.
  AtlantisPhysicsCharacterControlV1 badCtrls[2]{};
  badCtrls[0].struct_size = sizeof(AtlantisPhysicsCharacterControlV1);
  badCtrls[0].character = ch;
  badCtrls[0].desired_velocity[0] = 4.0f;
  badCtrls[0].gravity_factor = 1.0f;
  badCtrls[0].air_control = 0.35f;
  badCtrls[0].facing_rotation[3] = 1.0f;
  badCtrls[0].jump_speed = 7.0f;
  badCtrls[1] = badCtrls[0];
  badCtrls[1].character.slot = 999u;
  uint32_t failedIdx = 99u;
  CHECK(atlantis_physics_character_set_controls(world, badCtrls, 2u, &failedIdx) == ATLANTIS_RESULT_NOT_FOUND);
  CHECK(failedIdx == 1u);

  // Valid movement across 20 ticks.
  for (uint64_t tick = 1u; tick <= 20u; ++tick) {
    AtlantisPhysicsCharacterControlV1 ctrl = badCtrls[0];
    REQUIRE(atlantis_physics_character_set_controls(world, &ctrl, 1u, &failedIdx) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, tick) == ATLANTIS_RESULT_OK);
  }

  // Buffer-too-small reread safety on read_states.
  uint32_t stateCount = 99u, stateReq = 0u;
  CHECK(atlantis_physics_character_read_states(world, nullptr, 0u, &stateCount, &stateReq) == ATLANTIS_RESULT_REFUSED);
  CHECK(stateCount == 0u);
  CHECK(stateReq == 1u);

  AtlantisPhysicsCharacterStateV1 st{};
  REQUIRE(atlantis_physics_character_read_states(world, &st, 1u, &stateCount, &stateReq) == ATLANTIS_RESULT_OK);
  CHECK(stateCount == 1u);
  CHECK(st.struct_size == sizeof(AtlantisPhysicsCharacterStateV1));
  CHECK(st.ground_state == ATLANTIS_PHYSICS_CHAR_GROUND_ON_GROUND);
  CHECK(st.entity.bytes[15] == 2u);
  CHECK(st.entity_generation == 4u);
  CHECK(st.inner_body.generation != 0u);
  CHECK(st.position[0] > 1.0f);
  CHECK(st.actual_displacement[0] > 0.04f);

  // Teleport and verify refreshed pose.
  AtlantisPhysicsCharacterTeleportV1 tp{};
  tp.struct_size = sizeof(AtlantisPhysicsCharacterTeleportV1);
  tp.flags = ATLANTIS_PHYSICS_CHAR_TP_FLAG_CLEAR_VELOCITY | ATLANTIS_PHYSICS_CHAR_TP_FLAG_RESET_TIMERS;
  tp.character = ch;
  tp.position[0] = -4.0f;
  tp.position[1] = 0.0f;
  tp.rotation[3] = 1.0f;
  REQUIRE(atlantis_physics_character_teleport(world, &tp) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, 21u) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_physics_character_read_states(world, &st, 1u, &stateCount, &stateReq) == ATLANTIS_RESULT_OK);
  CHECK(st.position[0] < -3.9f);
  CHECK((st.flags & ATLANTIS_PHYSICS_CHAR_STATE_FLAG_TELEPORTED) != 0u);

  REQUIRE(atlantis_physics_character_destroy(world, ch) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_physics_character_destroy(world, ch) == ATLANTIS_RESULT_NOT_FOUND);
  atlantis_physics_world_destroy(world);
}

TEST_CASE("Spec 0356 C ABI v1.40 procedural sky atmosphere & cloud shadows validation and headless capture",
          "[runtime_capi][spec0356]") {
  auto makeSky = [](uint32_t flags) {
    AtlantisSkyAtmosphereV1 s{};
    s.struct_size = sizeof(AtlantisSkyAtmosphereV1);
    s.flags = flags;
    s.turbidity = 2.6f;
    s.rayleigh_scale = 1.05f;
    s.mie_scale = 1.1f;
    s.mie_g = 0.78f;
    s.sun_disk_intensity = 22.0f;
    s.sun_disk_angular_radius_deg = 0.7f;
    s.exposure = 1.05f;
    s.zenith_tint[0] = 0.85f;
    s.zenith_tint[1] = 0.94f;
    s.zenith_tint[2] = 1.06f;
    s.ground_horizon_blend = 0.18f;
    s.horizon_tint[0] = 0.95f;
    s.horizon_tint[1] = 0.84f;
    s.horizon_tint[2] = 0.72f;
    s.cloud_layer_opacity = 0.85f;
    s.ground_albedo[0] = 0.15f;
    s.ground_albedo[1] = 0.15f;
    s.ground_albedo[2] = 0.13f;
    s.cloud_silver_lining = 0.9f;
    s.cloud_coverage = 0.48f;
    s.cloud_shadow_strength = 0.55f;
    s.cloud_scale_meters = 180.0f;
    s.cloud_sharpness = 2.4f;
    s.cloud_altitude_meters = 420.0f;
    s.cloud_wind_offset_xz[0] = 14.0f;
    s.cloud_wind_offset_xz[1] = -8.0f;
    return s;
  };

  const AtlantisSkyAtmosphereV1 validSky =
      makeSky(ATLANTIS_SKY_ATMOSPHERE_FLAG_ENABLED | ATLANTIS_SKY_ATMOSPHERE_FLAG_DRIVE_AMBIENT_SH);
  CHECK(atlantis_rt_set_sky_atmosphere(nullptr, &validSky) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_clear_sky_atmosphere(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "Spec 0356 Procedural Sky C ABI";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.diffuse_gi_mode = ATLANTIS_DIFFUSE_GI_LEGACY;
  opts.specular_gi_mode = ATLANTIS_SPECULAR_GI_OFF;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 160u;
  opts.headless_height = 90u;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &rt) == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  AtlantisSkyAtmosphereV1 bad = validSky;
  bad.struct_size = 32u;
  CHECK(atlantis_rt_set_sky_atmosphere(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = validSky;
  bad.flags = 0xFFu;
  CHECK(atlantis_rt_set_sky_atmosphere(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = validSky;
  bad.turbidity = 0.2f;
  CHECK(atlantis_rt_set_sky_atmosphere(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = validSky;
  bad.cloud_scale_meters = 0.5f;
  CHECK(atlantis_rt_set_sky_atmosphere(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  const auto capDir = std::filesystem::temp_directory_path() / "atlantis_spec0356_capi_sky";
  std::error_code ec;
  std::filesystem::remove_all(capDir, ec);
  std::filesystem::create_directories(capDir, ec);
  auto capture = [&](const char* tag) {
    REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = capDir / (std::string(tag) + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    CHECK(w == 160u);
    CHECK(h == 90u);
    std::ifstream in(p, std::ios::binary);
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };

  const std::string pngBase = capture("base");
  REQUIRE(atlantis_rt_set_sky_atmosphere(rt, &validSky) == ATLANTIS_RESULT_OK);
  const std::string pngSky = capture("sky");
  CHECK(pngSky != pngBase);

  REQUIRE(atlantis_rt_clear_sky_atmosphere(rt) == ATLANTIS_RESULT_OK);
  const std::string pngCleared = capture("cleared");
  CHECK(pngCleared == pngBase);

  std::filesystem::remove_all(capDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0358 C ABI v1.41 GI visual debug views & live AtlantisGiStatsV1 telemetry (Deferred High & Forward Low)",
          "[runtime_capi][gpu][headless][spec0358]") {
  const auto runCheck = [](uint32_t renderPath, uint32_t giTier, const char* tag) {
    AtlantisRuntimeConfig cfg{};
    cfg.struct_size = sizeof(AtlantisRuntimeConfig);
    cfg.application_name = tag;
    cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
    cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
    cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
    cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
    cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
    cfg.enable_validation_layers = 1u;

    AtlantisRenderOptions opts{};
    opts.struct_size = sizeof(AtlantisRenderOptions);
    opts.render_path = renderPath;
    opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
    opts.headless_width = 320u;
    opts.headless_height = 180u;
    opts.gi_quality_tier = giTier;

    AtlantisRuntime* rt = nullptr;
    REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &rt) == ATLANTIS_RESULT_OK);
    REQUIRE(rt != nullptr);

    // Argument validation checks.
    CHECK(atlantis_rt_set_gi_debug_view(rt, 99u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
    CHECK(atlantis_rt_get_gi_debug_view(rt, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
    AtlantisGiStatsV1 badStats{};
    badStats.struct_size = 8u;
    CHECK(atlantis_rt_get_gi_stats(rt, &badStats) == ATLANTIS_RESULT_INVALID_ARGUMENT);

    const auto workDir = std::filesystem::path(ATLANTIS_ASSET_CATALOG_PATH).parent_path() / (std::string("_tmp_spec0358_") + tag);
    std::error_code ec;
    std::filesystem::remove_all(workDir, ec);
    std::filesystem::create_directories(workDir, ec);
    auto capture = [&](const char* name) {
      for (int i = 0; i < 2; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
      const auto p = workDir / (std::string(name) + ".png");
      uint32_t w = 0u, h = 0u;
      REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
      std::ifstream in(p, std::ios::binary);
      REQUIRE(in.good());
      return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    };

    const std::string pngOff = capture("off");
    uint32_t dv = 99u;
    REQUIRE(atlantis_rt_get_gi_debug_view(rt, &dv) == ATLANTIS_RESULT_OK);
    CHECK(dv == ATLANTIS_GI_DEBUG_VIEW_OFF);

    AtlantisGiStatsV1 stats{};
    stats.struct_size = sizeof(AtlantisGiStatsV1);
    REQUIRE(atlantis_rt_get_gi_stats(rt, &stats) == ATLANTIS_RESULT_OK);
    CHECK(stats.render_path == (renderPath == ATLANTIS_RENDER_PATH_DEFERRED ? 1u : 0u));
    CHECK(stats.gi_quality_tier == giTier);
    CHECK(stats.debug_view == ATLANTIS_GI_DEBUG_VIEW_OFF);
    CHECK(stats.diffuse_gi_vram_bytes > 0u);
    if (renderPath == ATLANTIS_RENDER_PATH_DEFERRED) {
      CHECK(stats.diffuse_gi_vram_bytes <= 20ULL * 1024ULL * 1024ULL);
      CHECK(stats.specular_gi_vram_bytes > 0u);
      CHECK((stats.active_flags & ATLANTIS_GI_STAT_FLAG_SURFEL) != 0u);
      CHECK((stats.active_flags & ATLANTIS_GI_STAT_FLAG_SPECULAR_GI) != 0u);
    } else {
      CHECK(stats.diffuse_gi_vram_bytes < 3ULL * 1024ULL * 1024ULL);
      CHECK(stats.specular_gi_vram_bytes == 0u);
      CHECK((stats.active_flags & ATLANTIS_GI_STAT_FLAG_FORWARD_PROBE) != 0u);
    }

    REQUIRE(atlantis_rt_set_gi_debug_view(rt, ATLANTIS_GI_DEBUG_VIEW_CASCADE_COVERAGE) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_get_gi_debug_view(rt, &dv) == ATLANTIS_RESULT_OK);
    CHECK(dv == ATLANTIS_GI_DEBUG_VIEW_CASCADE_COVERAGE);
    const std::string pngCascade = capture("cascade");
    CHECK(pngCascade != pngOff);

    if (renderPath == ATLANTIS_RENDER_PATH_DEFERRED) {
      REQUIRE(atlantis_rt_set_gi_debug_view(rt, ATLANTIS_GI_DEBUG_VIEW_SPECULAR_HIT_SOURCE) == ATLANTIS_RESULT_OK);
      const std::string pngSpecHit = capture("spec_hit");
      CHECK(pngSpecHit != pngOff);
      CHECK(pngSpecHit != pngCascade);
    }

    REQUIRE(atlantis_rt_set_gi_debug_view(rt, ATLANTIS_GI_DEBUG_VIEW_OFF) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_get_gi_stats(rt, &stats) == ATLANTIS_RESULT_OK);
    CHECK(stats.debug_view == ATLANTIS_GI_DEBUG_VIEW_OFF);

    std::filesystem::remove_all(workDir, ec);
    REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
    atlantis_rt_destroy(rt);
  };

  runCheck(ATLANTIS_RENDER_PATH_DEFERRED, ATLANTIS_GI_QUALITY_HIGH, "def_high");
}

TEST_CASE("Spec 0358 C ABI v1.41 GI visual debug views & telemetry (Forward Low mobileLocal64)",
          "[runtime_capi][gpu][headless][spec0358][forward]") {
  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "spec0358_fwd_low";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 320u;
  opts.headless_height = 180u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_LOW;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &rt) == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);
  for (int i = 0; i < 2; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  AtlantisGiStatsV1 stats{};
  stats.struct_size = sizeof(AtlantisGiStatsV1);
  REQUIRE(atlantis_rt_get_gi_stats(rt, &stats) == ATLANTIS_RESULT_OK);
  CHECK(stats.render_path == 0u);
  CHECK(stats.gi_quality_tier == ATLANTIS_GI_QUALITY_LOW);
  CHECK(stats.diffuse_gi_vram_bytes > 0u);
  CHECK(stats.diffuse_gi_vram_bytes < 3ULL * 1024ULL * 1024ULL);
  CHECK(stats.specular_gi_vram_bytes == 0u);
  CHECK((stats.active_flags & ATLANTIS_GI_STAT_FLAG_FORWARD_PROBE) != 0u);

  const auto workDir = std::filesystem::path(ATLANTIS_ASSET_CATALOG_PATH).parent_path() / "_tmp_spec0358_fwd_low";
  std::error_code ec;
  std::filesystem::remove_all(workDir, ec);
  std::filesystem::create_directories(workDir, ec);
  auto cap = [&](const char* name) {
    for (int i = 0; i < 2; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
    const auto p = workDir / (std::string(name) + ".png");
    uint32_t w = 0u, h = 0u;
    REQUIRE(atlantis_rt_capture_frame_png(rt, p.generic_string().c_str(), &w, &h) == ATLANTIS_RESULT_OK);
    std::ifstream in(p, std::ios::binary);
    REQUIRE(in.good());
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  };
  const std::string pngOff = cap("off");
  REQUIRE(atlantis_rt_set_gi_debug_view(rt, ATLANTIS_GI_DEBUG_VIEW_CASCADE_COVERAGE) == ATLANTIS_RESULT_OK);
  const std::string pngCascade = cap("cascade");
  CHECK(pngCascade != pngOff);

  std::filesystem::remove_all(workDir, ec);
  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Standalone C ABI v1.42 3D physics joints lifecycle, motor controls, break detection & reread work zero-GPU",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  uint32_t major = 0u, minor = 0u, patch = 0u;
  atlantis_rt_abi_version(&major, &minor, &patch);
  CHECK(major == 1u);
  CHECK(minor >= 42u);

  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[1] = -9.81f;
  cfg.max_bodies = 32u;
  cfg.max_body_pairs = 256u;
  cfg.max_contact_constraints = 256u;
  cfg.temp_allocator_bytes = 256u * 1024u;

  AtlantisPhysicsWorld* world = nullptr;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);

  // Create two dynamic bodies: [0] hinged door anchored to world, [1] breakable hanging block.
  AtlantisPhysicsCommandV3 cmds[2]{};
  for (int i = 0; i < 2; ++i) {
    cmds[i].struct_size = sizeof(AtlantisPhysicsCommandV3);
    cmds[i].kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
    cmds[i].entity_guid.bytes[0] = 0x40u;
    cmds[i].entity_guid.bytes[15] = static_cast<uint8_t>(i + 1);
    cmds[i].entity_generation = 5u;
    cmds[i].motion_type = ATLANTIS_PHYSICS_MOTION_DYNAMIC;
    cmds[i].shape_kind = ATLANTIS_PHYSICS_SHAPE_BOX;
    cmds[i].flags = ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED;
    cmds[i].layer_bits = 1u;
    cmds[i].collision_mask = 0xFFFFFFFFu;
    cmds[i].mass = 4.0f;
    cmds[i].gravity_factor = (i == 0) ? 0.0f : 1.0f;
    cmds[i].rotation[3] = 1.0f;
    cmds[i].shape_params[0] = 0.5f;
    cmds[i].shape_params[1] = 0.5f;
    cmds[i].shape_params[2] = 0.1f;
    cmds[i].scale[0] = 1.0f;
    cmds[i].scale[1] = 1.0f;
    cmds[i].scale[2] = 1.0f;
  }
  cmds[0].position[0] = 0.0f;
  cmds[0].position[1] = 1.0f;
  cmds[0].local_center[0] = 0.5f;
  cmds[1].position[0] = 4.0f;
  cmds[1].position[1] = 3.0f;
  AtlantisPhysicsBodyHandle bodies[2]{};
  REQUIRE(atlantis_physics_apply_commands_v3(world, cmds, 2u, bodies, nullptr) == ATLANTIS_RESULT_OK);

  // Bad struct_size refused cleanly.
  AtlantisPhysicsJointCreateDescV1 badDesc{};
  badDesc.struct_size = 16u;
  AtlantisPhysicsJointHandle badJ{};
  CHECK(atlantis_physics_joint_create(world, &badDesc, &badJ) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // World-anchored Hinge joint on door [0].
  AtlantisPhysicsJointCreateDescV1 hinge{};
  hinge.struct_size = sizeof(AtlantisPhysicsJointCreateDescV1);
  hinge.kind = ATLANTIS_PHYSICS_JOINT_KIND_HINGE;
  hinge.space = ATLANTIS_PHYSICS_JOINT_SPACE_LOCAL_TO_ENTITY;
  hinge.flags = ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_ENABLED |
                ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_DISABLE_CONNECTED_COLLISION;
  hinge.body_b = bodies[0];
  hinge.anchor_a[1] = 1.0f;
  hinge.axis_a[1] = 1.0f;
  hinge.normal_a[0] = 1.0f;
  hinge.axis_b[1] = 1.0f;
  hinge.normal_b[0] = 1.0f;
  hinge.limits_min[0] = -0.1f;
  hinge.limits_max[0] = 1.5707963f;
  hinge.motor_frequency = 6.0f;
  hinge.motor_damping = 1.0f;
  hinge.motor_max_torque = 120.0f;
  hinge.tag_id = 701u;
  AtlantisPhysicsJointHandle hingeH{};
  REQUIRE(atlantis_physics_joint_create(world, &hinge, &hingeH) == ATLANTIS_RESULT_OK);

  // Breakable Fixed joint holding block [1] against gravity (weight ~39.2 N, break_force = 20 N -> snaps immediately!).
  AtlantisPhysicsJointCreateDescV1 fixed{};
  fixed.struct_size = sizeof(AtlantisPhysicsJointCreateDescV1);
  fixed.kind = ATLANTIS_PHYSICS_JOINT_KIND_FIXED;
  fixed.space = ATLANTIS_PHYSICS_JOINT_SPACE_WORLD;
  fixed.flags = ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_ENABLED | ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_AUTO_DETECT_ANCHOR;
  fixed.body_b = bodies[1];
  fixed.break_force = 20.0f;
  fixed.tag_id = 702u;
  AtlantisPhysicsJointHandle fixedH{};
  REQUIRE(atlantis_physics_joint_create(world, &fixed, &fixedH) == ATLANTIS_RESULT_OK);

  // Atomic batch validation on set_controls: index 1 stale handle fails with zero partial mutation.
  AtlantisPhysicsJointControlV1 badCtrls[2]{};
  badCtrls[0].struct_size = sizeof(AtlantisPhysicsJointControlV1);
  badCtrls[0].flags = ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_MOTOR | ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_WAKE_BODIES;
  badCtrls[0].joint = hingeH;
  badCtrls[0].motor_states[0] = ATLANTIS_PHYSICS_MOTOR_VELOCITY;
  badCtrls[0].target_angular_scalar = 2.5f;
  badCtrls[1] = badCtrls[0];
  badCtrls[1].joint.slot = 999u;
  uint32_t failedIdx = 99u;
  CHECK(atlantis_physics_joint_set_controls(world, badCtrls, 2u, &failedIdx) == ATLANTIS_RESULT_NOT_FOUND);
  CHECK(failedIdx == 1u);

  // Apply valid motor control and step 30 ticks.
  REQUIRE(atlantis_physics_joint_set_controls(world, &badCtrls[0], 1u, &failedIdx) == ATLANTIS_RESULT_OK);
  bool sawBreak = false;
  AtlantisPhysicsJointStateV1 states[2]{};
  uint32_t stCount = 0u, stReq = 0u;
  for (uint64_t tick = 1u; tick <= 30u; ++tick) {
    REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, tick) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_physics_joint_read_states(world, states, 2u, &stCount, &stReq) == ATLANTIS_RESULT_OK);
    REQUIRE(stCount == 2u);
    if ((states[1].flags & ATLANTIS_PHYSICS_JOINT_STATE_FLAG_JUST_BROKE) != 0u) {
      sawBreak = true;
      CHECK(states[1].tag_id == 702u);
      CHECK(states[1].entity_b.bytes[15] == 2u);
      CHECK(states[1].entity_b_generation == 5u);
    }
  }
  CHECK(sawBreak);
  CHECK(states[0].current_angle > 0.5f);

  // Buffer-too-small reread safety.
  CHECK(atlantis_physics_joint_read_states(world, nullptr, 0u, &stCount, &stReq) == ATLANTIS_RESULT_REFUSED);
  CHECK(stCount == 0u);
  CHECK(stReq == 2u);

  REQUIRE(atlantis_physics_joint_destroy(world, hingeH) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_physics_joint_destroy(world, hingeH) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_physics_joint_destroy(world, fixedH) == ATLANTIS_RESULT_OK);
  atlantis_physics_world_destroy(world);
}

TEST_CASE("Standalone C ABI v1.43 3D physics ragdoll & wheeled vehicle lifecycle, controls, debug lines work zero-GPU",
          "[runtime_capi][physics3d]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  uint32_t major = 0u, minor = 0u, patch = 0u;
  atlantis_rt_abi_version(&major, &minor, &patch);
  CHECK(major == 1u);
  CHECK(minor >= 43u);

  AtlantisPhysicsWorldConfigV1 cfg{};
  cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV1);
  cfg.gravity[1] = -9.81f;
  cfg.max_bodies = 64u;
  cfg.max_body_pairs = 512u;
  cfg.max_contact_constraints = 512u;
  cfg.temp_allocator_bytes = 512u * 1024u;

  AtlantisPhysicsWorld* world = nullptr;
  REQUIRE(atlantis_physics_world_create(&cfg, &world) == ATLANTIS_RESULT_OK);

  // Create static floor and dynamic vehicle chassis.
  AtlantisPhysicsCommandV3 cmds[2]{};
  for (int i = 0; i < 2; ++i) {
    cmds[i].struct_size = sizeof(AtlantisPhysicsCommandV3);
    cmds[i].kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
    cmds[i].entity_guid.bytes[0] = 0x43u;
    cmds[i].entity_guid.bytes[15] = static_cast<uint8_t>(i + 1);
    cmds[i].entity_generation = 7u;
    cmds[i].shape_kind = ATLANTIS_PHYSICS_SHAPE_BOX;
    cmds[i].flags = ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED;
    cmds[i].layer_bits = (i == 0) ? 1u : 2u;
    cmds[i].collision_mask = 0xFFFFFFFFu;
    cmds[i].gravity_factor = 1.0f;
    cmds[i].friction = 0.85f;
    cmds[i].rotation[3] = 1.0f;
    cmds[i].scale[0] = 1.0f;
    cmds[i].scale[1] = 1.0f;
    cmds[i].scale[2] = 1.0f;
  }
  cmds[0].motion_type = ATLANTIS_PHYSICS_MOTION_STATIC;
  cmds[0].position[1] = -0.5f;
  cmds[0].shape_params[0] = 100.0f;
  cmds[0].shape_params[1] = 0.5f;
  cmds[0].shape_params[2] = 100.0f;
  cmds[1].motion_type = ATLANTIS_PHYSICS_MOTION_DYNAMIC;
  cmds[1].position[1] = 0.95f;
  cmds[1].local_center[1] = -0.35f;
  cmds[1].shape_params[0] = 0.95f;
  cmds[1].shape_params[1] = 0.35f;
  cmds[1].shape_params[2] = 2.15f;
  cmds[1].mass = 1350.0f;
  AtlantisPhysicsBodyHandle bodies[2]{};
  REQUIRE(atlantis_physics_apply_commands_v3(world, cmds, 2u, bodies, nullptr) == ATLANTIS_RESULT_OK);

  // Create 3-part articulated ragdoll.
  AtlantisPhysicsRagdollPartDescV1 parts[3]{};
  for (int i = 0; i < 3; ++i) {
    parts[i].struct_size = sizeof(AtlantisPhysicsRagdollPartDescV1);
    parts[i].entity.bytes[0] = 0x44u;
    parts[i].entity.bytes[15] = static_cast<uint8_t>(i + 1);
    parts[i].entity_generation = 3u;
    parts[i].parent_index = i - 1;
    parts[i].joint_kind = (i == 0) ? ATLANTIS_PHYSICS_RAGDOLL_JOINT_NONE : ATLANTIS_PHYSICS_RAGDOLL_JOINT_SWING_TWIST;
    parts[i].shape_kind = ATLANTIS_PHYSICS_SHAPE_BOX;
    parts[i].position[0] = 8.0f;
    parts[i].position[1] = 1.0f + 0.35f * static_cast<float>(i);
    parts[i].rotation[3] = 1.0f;
    parts[i].shape_params[0] = 0.16f;
    parts[i].shape_params[1] = 0.15f;
    parts[i].shape_params[2] = 0.12f;
    parts[i].mass = 8.0f;
    parts[i].friction = 0.5f;
    parts[i].joint_position[0] = 8.0f;
    parts[i].joint_position[1] = 0.85f + 0.35f * static_cast<float>(i);
    parts[i].joint_twist_axis[1] = 1.0f;
    parts[i].joint_plane_axis[0] = 1.0f;
    parts[i].normal_half_cone_radians = 0.5f;
    parts[i].plane_half_cone_radians = 0.5f;
    parts[i].twist_min_radians = -0.4f;
    parts[i].twist_max_radians = 0.4f;
    parts[i].motor_frequency = 8.0f;
    parts[i].motor_damping = 1.0f;
    parts[i].motor_max_torque = 120.0f;
    parts[i].layer_bits = 4u;
    parts[i].collision_mask = 0xFFFFFFFFu;
  }
  AtlantisPhysicsRagdollCreateDescV1 rDesc{};
  rDesc.struct_size = sizeof(AtlantisPhysicsRagdollCreateDescV1);
  rDesc.flags = ATLANTIS_PHYSICS_RAGDOLL_CREATE_FLAG_DISABLE_PARENT_CHILD_COLLISION |
                ATLANTIS_PHYSICS_RAGDOLL_CREATE_FLAG_STABILIZE;
  rDesc.initial_mode = ATLANTIS_PHYSICS_RAGDOLL_MODE_DYNAMIC;
  rDesc.tag_id = 801u;
  rDesc.part_count = 3u;
  rDesc.parts = parts;
  AtlantisPhysicsRagdollHandle rH{};
  REQUIRE(atlantis_physics_ragdoll_create(world, &rDesc, &rH) == ATLANTIS_RESULT_OK);

  const float imp[3] = {45.0f, 5.0f, 0.0f};
  REQUIRE(atlantis_physics_ragdoll_add_impulse(world, rH, 2, imp) == ATLANTIS_RESULT_OK);

  // Create 4-wheel vehicle on chassis bodies[1].
  AtlantisPhysicsVehicleWheelDescV1 wheels[4]{};
  const float wx[4] = {-0.95f, 0.95f, -0.95f, 0.95f};
  const float wz[4] = {1.45f, 1.45f, -1.45f, -1.45f};
  for (int i = 0; i < 4; ++i) {
    wheels[i].struct_size = sizeof(AtlantisPhysicsVehicleWheelDescV1);
    wheels[i].visual_entity.bytes[0] = 0x45u;
    wheels[i].visual_entity.bytes[15] = static_cast<uint8_t>(i + 1);
    wheels[i].visual_entity_generation = 9u;
    wheels[i].position[0] = wx[i];
    wheels[i].position[1] = -0.15f;
    wheels[i].position[2] = wz[i];
    wheels[i].suspension_force_point[0] = wx[i];
    wheels[i].suspension_force_point[1] = -0.15f;
    wheels[i].suspension_force_point[2] = wz[i];
    wheels[i].suspension_direction[1] = -1.0f;
    wheels[i].steering_axis[1] = 1.0f;
    wheels[i].wheel_up[1] = 1.0f;
    wheels[i].wheel_forward[2] = 1.0f;
    wheels[i].suspension_min_length = 0.15f;
    wheels[i].suspension_max_length = 0.55f;
    wheels[i].suspension_preload_length = 0.05f;
    wheels[i].suspension_frequency = 1.8f;
    wheels[i].suspension_damping = 0.65f;
    wheels[i].radius = 0.36f;
    wheels[i].width = 0.24f;
    wheels[i].inertia = 0.9f;
    wheels[i].angular_damping = 0.2f;
    wheels[i].max_steer_angle_radians = (i < 2) ? 0.5f : 0.0f;
    wheels[i].max_brake_torque = 1800.0f;
    wheels[i].max_hand_brake_torque = (i >= 2) ? 3500.0f : 0.0f;
    wheels[i].longitudinal_friction_scale = 1.2f;
    wheels[i].lateral_friction_scale = 1.3f;
  }
  AtlantisPhysicsVehicleCreateDescV1 vDesc{};
  vDesc.struct_size = sizeof(AtlantisPhysicsVehicleCreateDescV1);
  vDesc.flags = ATLANTIS_PHYSICS_VEHICLE_CREATE_FLAG_ENABLED;
  vDesc.chassis_body = bodies[1];
  vDesc.tag_id = 802u;
  vDesc.collision_tester_kind = ATLANTIS_PHYSICS_VEHICLE_TESTER_CAST_CYLINDER;
  vDesc.wheel_collision_mask = 1u;
  vDesc.transmission_mode = ATLANTIS_PHYSICS_VEHICLE_TRANSMISSION_AUTO;
  vDesc.up[1] = 1.0f;
  vDesc.forward[2] = 1.0f;
  vDesc.max_pitch_roll_angle_radians = 1.0472f;
  vDesc.collision_tester_radius = 0.28f;
  vDesc.engine_max_torque = 550.0f;
  vDesc.engine_min_rpm = 1000.0f;
  vDesc.engine_max_rpm = 6500.0f;
  vDesc.engine_inertia = 0.5f;
  vDesc.engine_angular_damping = 0.2f;
  vDesc.shift_up_rpm = 4200.0f;
  vDesc.shift_down_rpm = 2000.0f;
  vDesc.clutch_strength = 10.0f;
  vDesc.switch_time = 0.2f;
  vDesc.differential_limited_slip_ratio = 1.4f;
  vDesc.differential_count = 1u;
  vDesc.differentials[0] = {2, 3, 3.42f, 0.5f, 1.4f, 1.0f};
  vDesc.anti_roll_bar_count = 2u;
  vDesc.anti_roll_bars[0] = {0, 1, 1200.0f};
  vDesc.anti_roll_bars[1] = {2, 3, 1200.0f};
  vDesc.wheel_count = 4u;
  vDesc.wheels = wheels;
  AtlantisPhysicsVehicleHandle vH{};
  REQUIRE(atlantis_physics_vehicle_create(world, &vDesc, &vH) == ATLANTIS_RESULT_OK);

  for (uint64_t tick = 1u; tick <= 90u; ++tick) {
    AtlantisPhysicsVehicleControlV1 vc{};
    vc.struct_size = sizeof(AtlantisPhysicsVehicleControlV1);
    vc.flags = ATLANTIS_PHYSICS_VEHICLE_CTRL_FLAG_SET_DRIVER_INPUT | ATLANTIS_PHYSICS_VEHICLE_CTRL_FLAG_WAKE_BODY;
    vc.vehicle = vH;
    vc.forward = (tick > 20u) ? 1.0f : 0.0f;
    uint32_t failed = 0u;
    REQUIRE(atlantis_physics_vehicle_set_controls(world, &vc, 1u, &failed) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_physics_step(world, 1.0f / 60.0f, tick) == ATLANTIS_RESULT_OK);
  }

  AtlantisPhysicsRagdollPartStateV1 rStates[3]{};
  uint32_t rCount = 0u, rReq = 0u;
  REQUIRE(atlantis_physics_ragdoll_read_poses(world, rH, rStates, 3u, &rCount, &rReq) == ATLANTIS_RESULT_OK);
  REQUIRE(rCount == 3u);
  CHECK(rStates[2].position[0] > 8.1f);

  AtlantisPhysicsVehicleStateV1 vStates[2]{};
  uint32_t vCount = 0u, vReq = 0u;
  REQUIRE(atlantis_physics_vehicle_read_states(world, vStates, 2u, &vCount, &vReq) == ATLANTIS_RESULT_OK);
  REQUIRE(vCount == 1u);
  CHECK(vStates[0].grounded_wheel_count == 4u);
  CHECK(vStates[0].forward_speed_meters_per_second > 3.0f);

  AtlantisPhysicsVehicleWheelStateV1 wStates[4]{};
  uint32_t wCount = 0u, wReq = 0u;
  REQUIRE(atlantis_physics_vehicle_read_wheel_states(world, vH, wStates, 4u, &wCount, &wReq) == ATLANTIS_RESULT_OK);
  REQUIRE(wCount == 4u);
  CHECK((wStates[0].flags & ATLANTIS_PHYSICS_WHEEL_STATE_FLAG_HAS_CONTACT) != 0u);

  AtlantisPhysicsDebugDrawOptionsV1 dbgOpt{sizeof(AtlantisPhysicsDebugDrawOptionsV1),
                                           ATLANTIS_PHYSICS_DEBUG_FLAG_VEHICLES, 4096u, 0u};
  std::vector<AtlantisDebugLineV1> dbgLines(2048u);
  uint32_t dbgCount = 0u, dbgReq = 0u;
  REQUIRE(atlantis_physics_extract_debug_lines(world, &dbgOpt, dbgLines.data(),
                                               static_cast<uint32_t>(dbgLines.size()), &dbgCount, &dbgReq) ==
          ATLANTIS_RESULT_OK);
  CHECK(dbgCount >= 64u);

  REQUIRE(atlantis_physics_vehicle_destroy(world, vH) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_physics_vehicle_destroy(world, vH) == ATLANTIS_RESULT_NOT_FOUND);
  REQUIRE(atlantis_physics_ragdoll_destroy(world, rH) == ATLANTIS_RESULT_OK);
  CHECK(atlantis_physics_ragdoll_destroy(world, rH) == ATLANTIS_RESULT_NOT_FOUND);
  atlantis_physics_world_destroy(world);
}

TEST_CASE("Spec 0360 C ABI v1.44 surface realism validation and live headless Deferred round-trip",
          "[runtime_capi][gpu][headless][spec0360]") {
  AtlantisSurfaceRealismV1 valid{};
  valid.struct_size = sizeof(AtlantisSurfaceRealismV1);
  valid.flags = 0u;
  valid.shadow_softness_tan = 0.028f;
  valid.shadow_max_penumbra_texels = 6.0f;
  valid.foliage_translucency = 0.65f;
  valid.water_rain_intensity = 1.1f;

  CHECK(atlantis_rt_set_surface_realism(nullptr, &valid) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_clear_surface_realism(nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI Surface Realism v1.44";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = makeGuid(ATLANTIS_CAPI_DEFAULT_SCENE_GUID);
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_DEFERRED;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 256u;
  opts.headless_height = 144u;
  opts.gi_quality_tier = ATLANTIS_GI_QUALITY_OFF;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &rt) == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  CHECK(atlantis_rt_set_surface_realism(rt, nullptr) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  auto bad = valid;
  bad.struct_size = 8u;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = valid;
  bad.flags = 1u;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = valid;
  bad.shadow_softness_tan = 0.25f;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = valid;
  bad.shadow_max_penumbra_texels = 0.5f;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = valid;
  bad.foliage_translucency = -0.1f;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  bad = valid;
  bad.water_rain_intensity = 2.5f;
  CHECK(atlantis_rt_set_surface_realism(rt, &bad) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  REQUIRE(atlantis_rt_set_surface_realism(rt, &valid) == ATLANTIS_RESULT_OK);
  for (int i = 0; i < 2; ++i) REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_clear_surface_realism(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_run_frame(rt) == ATLANTIS_RESULT_OK);

  REQUIRE(atlantis_rt_request_close(rt) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}

TEST_CASE("Spec 0361 C ABI v1.45 standalone zero-GPU multithreading, snapshots & batch AI worlds",
          "[runtime_capi][physics3d][p5]") {
  REQUIRE(atlantis_physics_is_available() == 1u);

  // 1. Static build provenance works with world == nullptr.
  AtlantisPhysicsDeterminismInfoV1 buildInfo{};
  buildInfo.struct_size = sizeof(AtlantisPhysicsDeterminismInfoV1);
  REQUIRE(atlantis_physics_get_determinism_info(nullptr, &buildInfo) == ATLANTIS_RESULT_OK);
  CHECK(buildInfo.jolt_version_major == 5u);
  CHECK(buildInfo.jolt_version_minor == 7u);
  CHECK(buildInfo.worker_thread_count == 0u);
  CHECK((buildInfo.flags & ATLANTIS_PHYSICS_DETERMINISM_FLAG_CROSS_PLATFORM) != 0u);
  CHECK(std::string(buildInfo.jolt_commit_sha) == "cf16769bb0ede9c45d57d06068ff0689e9702f5c");

  // 2. Standalone 0T vs 4T world_create_v2 + snapshot save/restore roundtrip.
  const auto makeWorld = [](uint32_t workers) -> AtlantisPhysicsWorld* {
    AtlantisPhysicsWorldConfigV2 cfg{};
    cfg.struct_size = sizeof(AtlantisPhysicsWorldConfigV2);
    cfg.gravity[1] = -9.81f;
    cfg.max_bodies = 256u;
    cfg.max_body_pairs = 1024u;
    cfg.max_contact_constraints = 1024u;
    cfg.temp_allocator_bytes = 2u * 1024u * 1024u;
    cfg.worker_thread_count = workers;
    AtlantisPhysicsWorld* w = nullptr;
    REQUIRE(atlantis_physics_world_create_v2(&cfg, &w) == ATLANTIS_RESULT_OK);
    REQUIRE(w != nullptr);
    return w;
  };

  AtlantisPhysicsWorld* w0 = makeWorld(0u);
  AtlantisPhysicsWorld* w4 = makeWorld(4u);
  AtlantisPhysicsDeterminismInfoV1 w4Info{};
  REQUIRE(atlantis_physics_get_determinism_info(w4, &w4Info) == ATLANTIS_RESULT_OK);
  CHECK(w4Info.worker_thread_count == 4u);

  const auto populateTwoBoxes = [](AtlantisPhysicsWorld* w, AtlantisPhysicsBodyHandle outH[2]) {
    AtlantisPhysicsCommandV2 cmds[2]{};
    for (int i = 0; i < 2; ++i) {
      cmds[i].struct_size = sizeof(AtlantisPhysicsCommandV2);
      cmds[i].kind = ATLANTIS_PHYSICS_CMD_CREATE_BODY;
      cmds[i].entity_guid.bytes[15] = static_cast<uint8_t>(i + 1);
      cmds[i].entity_generation = 1u;
      cmds[i].motion_type =
          static_cast<uint8_t>((i == 0) ? ATLANTIS_PHYSICS_MOTION_STATIC : ATLANTIS_PHYSICS_MOTION_DYNAMIC);
      cmds[i].shape_kind = static_cast<uint8_t>(ATLANTIS_PHYSICS_SHAPE_BOX);
      cmds[i].flags = 0x03u;  // enabled + allow_sleep
      cmds[i].layer_bits = 1u;
      cmds[i].collision_mask = 0xFFFFFFFFu;
      cmds[i].mass = (i == 0) ? 0.0f : 2.0f;
      cmds[i].gravity_factor = 1.0f;
      cmds[i].friction = 0.5f;
      cmds[i].position[1] = (i == 0) ? -0.5f : 3.5f;
      cmds[i].rotation[3] = 1.0f;
      cmds[i].shape_params[0] = (i == 0) ? 20.0f : 0.5f;
      cmds[i].shape_params[1] = 0.5f;
      cmds[i].shape_params[2] = (i == 0) ? 20.0f : 0.5f;
      cmds[i].scale[0] = cmds[i].scale[1] = cmds[i].scale[2] = 1.0f;
    }
    uint32_t failed = 0u;
    REQUIRE(atlantis_physics_apply_commands_v2(w, cmds, 2u, outH, &failed) == ATLANTIS_RESULT_OK);
  };

  AtlantisPhysicsBodyHandle h0[2]{}, h4[2]{};
  populateTwoBoxes(w0, h0);
  populateTwoBoxes(w4, h4);
  for (uint64_t t = 1u; t <= 40u; ++t) {
    REQUIRE(atlantis_physics_step(w0, 1.0f / 60.0f, t) == ATLANTIS_RESULT_OK);
    REQUIRE(atlantis_physics_step(w4, 1.0f / 60.0f, t) == ATLANTIS_RESULT_OK);
  }
  uint64_t d0 = 0u, d4 = 0u;
  REQUIRE(atlantis_physics_world_compute_digest(w0, &d0) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_physics_world_compute_digest(w4, &d4) == ATLANTIS_RESULT_OK);
  CHECK(d0 == d4);

  // Snapshot size query -> save -> step -> restore -> exact re-step parity.
  uint32_t snapSize = 0u, snapReq = 0u;
  CHECK(atlantis_physics_snapshot_save(w0, nullptr, 0u, &snapSize, &snapReq) == ATLANTIS_RESULT_REFUSED);
  REQUIRE(snapReq > 64u);
  std::vector<uint8_t> snap(snapReq);
  REQUIRE(atlantis_physics_snapshot_save(w0, snap.data(), snapReq, &snapSize, &snapReq) == ATLANTIS_RESULT_OK);
  REQUIRE(snapSize == snapReq);

  for (uint64_t t = 41u; t <= 80u; ++t) {
    REQUIRE(atlantis_physics_step(w0, 1.0f / 60.0f, t) == ATLANTIS_RESULT_OK);
  }
  uint64_t d80Ref = 0u;
  REQUIRE(atlantis_physics_world_compute_digest(w0, &d80Ref) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_physics_snapshot_restore(w0, snap.data(), snapSize) == ATLANTIS_RESULT_OK);
  for (uint64_t t = 41u; t <= 80u; ++t) {
    REQUIRE(atlantis_physics_step(w0, 1.0f / 60.0f, t) == ATLANTIS_RESULT_OK);
  }
  uint64_t d80Replayed = 0u;
  REQUIRE(atlantis_physics_world_compute_digest(w0, &d80Replayed) == ATLANTIS_RESULT_OK);
  CHECK(d80Replayed == d80Ref);

  atlantis_physics_world_destroy(w0);
  atlantis_physics_world_destroy(w4);

  // 3. Batch AI worlds: 8 parallel worlds, ownedByBatch destroy guard, broadcast snapshot restore.
  AtlantisPhysicsBatchConfigV1 bCfg{};
  bCfg.struct_size = sizeof(AtlantisPhysicsBatchConfigV1);
  bCfg.world_count = 8u;
  bCfg.batch_worker_threads = 4u;
  bCfg.world_config.struct_size = sizeof(AtlantisPhysicsWorldConfigV2);
  bCfg.world_config.gravity[1] = -9.81f;
  bCfg.world_config.max_bodies = 128u;
  bCfg.world_config.max_body_pairs = 512u;
  bCfg.world_config.max_contact_constraints = 512u;
  bCfg.world_config.temp_allocator_bytes = 1024u * 1024u;
  AtlantisPhysicsBatch* batch = nullptr;
  REQUIRE(atlantis_physics_batch_create(&bCfg, &batch) == ATLANTIS_RESULT_OK);
  REQUIRE(batch != nullptr);

  AtlantisPhysicsWorld* bw0 = nullptr;
  REQUIRE(atlantis_physics_batch_get_world(batch, 0u, &bw0) == ATLANTIS_RESULT_OK);
  REQUIRE(bw0 != nullptr);
  // Attempting to destroy a batch-owned world directly must be safely refused without freeing.
  atlantis_physics_world_destroy(bw0);
  CHECK(atlantis_rt_last_error() != nullptr);

  for (uint32_t i = 0u; i < 8u; ++i) {
    AtlantisPhysicsWorld* bw = nullptr;
    REQUIRE(atlantis_physics_batch_get_world(batch, i, &bw) == ATLANTIS_RESULT_OK);
    AtlantisPhysicsBodyHandle bh[2]{};
    populateTwoBoxes(bw, bh);
  }
  uint32_t bSnapSize = 0u, bSnapReq = 0u;
  (void)atlantis_physics_snapshot_save(bw0, nullptr, 0u, &bSnapSize, &bSnapReq);
  std::vector<uint8_t> bSnap(bSnapReq);
  REQUIRE(atlantis_physics_snapshot_save(bw0, bSnap.data(), bSnapReq, &bSnapSize, &bSnapReq) == ATLANTIS_RESULT_OK);

  uint32_t stepped = 0u;
  for (uint64_t t = 1u; t <= 30u; ++t) {
    REQUIRE(atlantis_physics_batch_step(batch, 1.0f / 60.0f, t, nullptr, 0u, &stepped) == ATLANTIS_RESULT_OK);
    REQUIRE(stepped == 8u);
  }
  uint64_t digests1[8]{};
  uint32_t dCount = 0u;
  REQUIRE(atlantis_physics_batch_compute_digests(batch, digests1, 8u, &dCount) == ATLANTIS_RESULT_OK);
  REQUIRE(dCount == 8u);
  for (uint32_t i = 1u; i < 8u; ++i) CHECK(digests1[i] == digests1[0]);

  const uint8_t* ptrs[1] = {bSnap.data()};
  const uint32_t sizes[1] = {bSnapSize};
  uint32_t restored = 0u;
  REQUIRE(atlantis_physics_batch_restore_snapshots(batch, ptrs, sizes, 1u, &restored) == ATLANTIS_RESULT_OK);
  REQUIRE(restored == 8u);

  for (uint64_t t = 1u; t <= 30u; ++t) {
    REQUIRE(atlantis_physics_batch_step(batch, 1.0f / 60.0f, t, nullptr, 0u, &stepped) == ATLANTIS_RESULT_OK);
  }
  uint64_t digests2[8]{};
  REQUIRE(atlantis_physics_batch_compute_digests(batch, digests2, 8u, &dCount) == ATLANTIS_RESULT_OK);
  for (uint32_t i = 0u; i < 8u; ++i) CHECK(digests2[i] == digests1[i]);

  atlantis_physics_batch_destroy(batch);
}

TEST_CASE("Spec 0364 C ABI v1.46 live headless batched entity binding states & hierarchy",
          "[runtime_capi][gpu][headless][physics3d][spec0364]") {
  const AtlantisGuid worldScene = makeGuid("f8b9b61e-16e2-412c-9f7d-a8450fdf218f");
  const AtlantisGuid rootNode1 = makeGuid("b9c197ee-eca7-4f98-9439-601b0621d4f6");
  const AtlantisGuid parentNode3 = makeGuid("c63c51d7-4cd0-45c2-9777-07a75c953baf");
  const AtlantisGuid childNode4 = makeGuid("91e1d0f0-6485-4fd8-a08d-489665d02ac5");
  const AtlantisGuid missingGuid = makeGuid("36400000-0000-4000-8000-00000000dead");
  const AtlantisGuid dynGuid = makeGuid("36400000-0000-4000-8000-000000000001");

  AtlantisRuntimeConfig cfg{};
  cfg.struct_size = sizeof(AtlantisRuntimeConfig);
  cfg.application_name = "CAPI v1.46 Batch Binding States";
  cfg.catalog_path = ATLANTIS_ASSET_CATALOG_PATH;
  cfg.scene_guid = worldScene;
  cfg.shader_manifest_path = ATLANTIS_CAPI_SHADER_MANIFEST_PATH;
  cfg.default_environment_path = ATLANTIS_CAPI_ENV_ARTIFACT_PATH;
  cfg.default_environment_meta_path = ATLANTIS_CAPI_ENV_METADATA_PATH;
  cfg.enable_validation_layers = 1u;

  AtlantisRenderOptions opts{};
  opts.struct_size = sizeof(AtlantisRenderOptions);
  opts.render_path = ATLANTIS_RENDER_PATH_FORWARD;
  opts.flags = ATLANTIS_RENDER_OPTION_HEADLESS;
  opts.headless_width = 160u;
  opts.headless_height = 90u;

  AtlantisRuntime* rt = nullptr;
  REQUIRE(atlantis_rt_create_ex(&cfg, &opts, &rt) == ATLANTIS_RESULT_OK);
  REQUIRE(rt != nullptr);

  // Argument validation & zero-count no-op.
  CHECK(atlantis_rt_get_entity_binding_states(nullptr, &rootNode1, nullptr, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);
  CHECK(atlantis_rt_get_entity_binding_states(rt, nullptr, nullptr, 0u) == ATLANTIS_RESULT_OK);
  AtlantisEntityBindingStateV1 badOut{};
  badOut.struct_size = 4u;
  CHECK(atlantis_rt_get_entity_binding_states(rt, &rootNode1, &badOut, 1u) == ATLANTIS_RESULT_INVALID_ARGUMENT);

  // Mixed single-call query: root, parent, parented child, missing entity.
  const AtlantisGuid batchGuids[4] = {rootNode1, parentNode3, childNode4, missingGuid};
  AtlantisEntityBindingStateV1 states[4]{};
  for (auto& s : states) s.struct_size = sizeof(AtlantisEntityBindingStateV1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, batchGuids, states, 4u) == ATLANTIS_RESULT_OK);

  CHECK(states[0].flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE));
  CHECK(states[0].generation >= 1u);
  CHECK(states[1].flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE));
  CHECK(states[1].generation >= 1u);
  CHECK(states[2].flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE |
                            ATLANTIS_ENTITY_BINDING_FLAG_HAS_PARENT |
                            ATLANTIS_ENTITY_BINDING_FLAG_HAS_PARENT_WORLD_MATRIX));
  CHECK(states[2].generation >= 1u);
  CHECK(std::memcmp(states[2].parent_guid.bytes, parentNode3.bytes, 16u) == 0);
  // world_scene node 3 initial position = (1.0, -0.5, 0.0) in column-major translation [12..14].
  CHECK(states[2].parent_world_col_major[12] == Catch::Approx(1.0f).margin(1e-4f));
  CHECK(states[2].parent_world_col_major[13] == Catch::Approx(-0.5f).margin(1e-4f));
  CHECK(states[2].parent_world_col_major[14] == Catch::Approx(0.0f).margin(1e-4f));
  CHECK(states[3].flags == 0u);
  CHECK(states[3].generation == 0u);

  // Move parent node 3 and verify child's parent_world_col_major updates immediately on next query.
  AtlantisTransform movedParent{};
  movedParent.struct_size = sizeof(AtlantisTransform);
  movedParent.position[0] = 7.5f;
  movedParent.position[1] = 2.25f;
  movedParent.position[2] = -4.0f;
  movedParent.scale[0] = movedParent.scale[1] = movedParent.scale[2] = 1.0f;
  REQUIRE(atlantis_rt_set_entity_transform(rt, &parentNode3, &movedParent) == ATLANTIS_RESULT_OK);

  AtlantisEntityBindingStateV1 childMoved{};
  childMoved.struct_size = sizeof(AtlantisEntityBindingStateV1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, &childNode4, &childMoved, 1u) == ATLANTIS_RESULT_OK);
  CHECK((childMoved.flags & ATLANTIS_ENTITY_BINDING_FLAG_HAS_PARENT_WORLD_MATRIX) != 0u);
  CHECK(childMoved.parent_world_col_major[12] == Catch::Approx(7.5f).margin(1e-4f));
  CHECK(childMoved.parent_world_col_major[13] == Catch::Approx(2.25f).margin(1e-4f));
  CHECK(childMoved.parent_world_col_major[14] == Catch::Approx(-4.0f).margin(1e-4f));

  // Inactive flag reflects atlantis_rt_set_entity_active cleanly.
  REQUIRE(atlantis_rt_set_entity_active(rt, &rootNode1, 0u, states[0].generation) == ATLANTIS_RESULT_OK);
  AtlantisEntityBindingStateV1 rootInactive{};
  rootInactive.struct_size = sizeof(AtlantisEntityBindingStateV1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, &rootNode1, &rootInactive, 1u) == ATLANTIS_RESULT_OK);
  CHECK(rootInactive.flags == ATLANTIS_ENTITY_BINDING_FLAG_EXISTS);
  CHECK(rootInactive.generation == states[0].generation);

  // Spawn -> destroy -> respawn increments generation cleanly.
  AtlantisSpawnEntityDesc spawnDesc{};
  spawnDesc.struct_size = sizeof(AtlantisSpawnEntityDesc);
  spawnDesc.entity_guid = dynGuid;
  spawnDesc.transform.struct_size = sizeof(AtlantisTransform);
  spawnDesc.transform.scale[0] = spawnDesc.transform.scale[1] = spawnDesc.transform.scale[2] = 1.0f;
  spawnDesc.active = 1u;
  uint64_t gen1 = 0u, gen2 = 0u;
  REQUIRE(atlantis_rt_spawn_entity(rt, &spawnDesc, &gen1) == ATLANTIS_RESULT_OK);
  AtlantisEntityBindingStateV1 dynSt{};
  dynSt.struct_size = sizeof(AtlantisEntityBindingStateV1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, &dynGuid, &dynSt, 1u) == ATLANTIS_RESULT_OK);
  CHECK(dynSt.flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE));
  CHECK(dynSt.generation == gen1);

  REQUIRE(atlantis_rt_destroy_entity(rt, &dynGuid, gen1) == ATLANTIS_RESULT_OK);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, &dynGuid, &dynSt, 1u) == ATLANTIS_RESULT_OK);
  CHECK(dynSt.flags == 0u);
  CHECK(dynSt.generation == 0u);

  REQUIRE(atlantis_rt_spawn_entity(rt, &spawnDesc, &gen2) == ATLANTIS_RESULT_OK);
  CHECK(gen2 > gen1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, &dynGuid, &dynSt, 1u) == ATLANTIS_RESULT_OK);
  CHECK(dynSt.flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE));
  CHECK(dynSt.generation == gen2);

  // Destroying parentNode3 clears HAS_PARENT on surviving childNode4 cleanly while retiring parentNode3.
  REQUIRE(atlantis_rt_destroy_entity(rt, &parentNode3, states[1].generation) == ATLANTIS_RESULT_OK);
  const AtlantisGuid postDestroyGuids[2] = {parentNode3, childNode4};
  AtlantisEntityBindingStateV1 postDestroy[2]{};
  for (auto& s : postDestroy) s.struct_size = sizeof(AtlantisEntityBindingStateV1);
  REQUIRE(atlantis_rt_get_entity_binding_states(rt, postDestroyGuids, postDestroy, 2u) == ATLANTIS_RESULT_OK);
  CHECK(postDestroy[0].flags == 0u);
  CHECK(postDestroy[0].generation == 0u);
  CHECK(postDestroy[1].flags == (ATLANTIS_ENTITY_BINDING_FLAG_EXISTS | ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE));
  CHECK(postDestroy[1].generation == states[2].generation);

  REQUIRE(atlantis_rt_shutdown(rt) == ATLANTIS_RESULT_OK);
  atlantis_rt_destroy(rt);
}
