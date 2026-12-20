/* Strict C11 header conformance check for atlantis_runtime_capi.h (Spec 0205 R1). */
#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <stddef.h>

int atlantis_capi_c11_check_abi_header(void) {
  uint32_t major = 0, minor = 0, patch = 0;
  atlantis_rt_abi_version(&major, &minor, &patch);
  if (major != ATLANTIS_CAPI_VERSION_MAJOR) return 1;
  if (minor != ATLANTIS_CAPI_VERSION_MINOR || minor < 11u) return 6;
  if (sizeof(AtlantisGuid) != 16u) return 2;
  if (sizeof(AtlantisAnimationPlayBatchItem) != 36u) return 68;
  if (offsetof(AtlantisAnimationPlayBatchItem, entity) != 0u) return 69;
  if (offsetof(AtlantisAnimationPlayBatchItem, clip_index) != 16u) return 70;
  if (offsetof(AtlantisAnimationPlayBatchItem, start_time_seconds) != 20u) return 71;
  if (offsetof(AtlantisAnimationPlayBatchItem, speed) != 24u) return 72;
  if (offsetof(AtlantisAnimationPlayBatchItem, blend_duration_seconds) != 28u) return 73;
  if (offsetof(AtlantisAnimationPlayBatchItem, loop) != 32u) return 74;
  if (offsetof(AtlantisAnimationPlayBatchItem, restart_if_same_clip) != 33u) return 75;
  if (offsetof(AtlantisRuntimeConfig, struct_size) != 0u) return 3;
  if (offsetof(AtlantisTransform, struct_size) != 0u) return 4;
  if (offsetof(AtlantisInputSnapshot, struct_size) != 0u) return 5;
  if (offsetof(AtlantisAnimationClipInfo, struct_size) != 0u) return 9;
  if (offsetof(AtlantisAnimationState, struct_size) != 0u) return 10;
  if (offsetof(AtlantisHudCommand, struct_size) != 0u) return 17;
  if (offsetof(AtlantisAudioStatus, struct_size) != 0u) return 18;
  if (sizeof(AtlantisSceneState) != 32u) return 28;
  if (offsetof(AtlantisSceneState, struct_size) != 0u) return 29;
  if (sizeof(AtlantisSpawnEntityDesc) != 96u) return 33;
  if (offsetof(AtlantisSpawnEntityDesc, struct_size) != 0u) return 34;
  if (offsetof(AtlantisTouchPoint, struct_size) != 0u) return 40;
  if (sizeof(AtlantisTouchPoint) != 32u) return 41;
  if (offsetof(AtlantisTouchSnapshot, struct_size) != 0u) return 42;
  if (offsetof(AtlantisSafeAreaInsets, struct_size) != 0u) return 50;
  if (sizeof(AtlantisSafeAreaInsets) != 20u) return 51;
  if (sizeof(AtlantisUiVertex) != 32u) return 52;
  if (sizeof(AtlantisUiBatchCommand) != 32u) return 53;
  if (offsetof(AtlantisUiBatchSubmission, struct_size) != 0u) return 54;
  if (offsetof(AtlantisRenderStats, struct_size) != 0u) return 60;
  if (sizeof(AtlantisRenderStats) != 80u) return 61;
  if (offsetof(AtlantisRenderStats, frame_index) != 8u) return 62;
  if (offsetof(AtlantisRenderStats, gpu_frame_ms) != 76u) return 63;
  /* Reference v1.1-v1.8 function pointers for C11 linkage verification. */
  if (&atlantis_rt_get_entity_transforms == NULL) return 7;
  if (&atlantis_rt_set_entity_transforms == NULL) return 8;
  if (&atlantis_rt_get_animation_clip_count == NULL) return 11;
  if (&atlantis_rt_get_animation_clip_info == NULL) return 12;
  if (&atlantis_rt_play_animation == NULL) return 13;
  if (&atlantis_rt_stop_animation == NULL) return 14;
  if (&atlantis_rt_step_animations == NULL) return 15;
  if (&atlantis_rt_get_animation_state == NULL) return 16;
  if (&atlantis_rt_get_viewport_extent == NULL) return 19;
  if (&atlantis_rt_set_hud_commands == NULL) return 20;
  if (&atlantis_rt_audio_load_wav == NULL) return 21;
  if (&atlantis_rt_audio_unload == NULL) return 22;
  if (&atlantis_rt_audio_play_sfx == NULL) return 23;
  if (&atlantis_rt_audio_play_bgm == NULL) return 24;
  if (&atlantis_rt_audio_stop_bgm == NULL) return 25;
  if (&atlantis_rt_audio_set_bus_volume == NULL) return 26;
  if (&atlantis_rt_audio_get_status == NULL) return 27;
  if (&atlantis_rt_get_scene_state == NULL) return 30;
  if (&atlantis_rt_has_scene == NULL) return 31;
  if (&atlantis_rt_load_scene == NULL) return 32;
  if (&atlantis_rt_get_entity_generation == NULL) return 35;
  if (&atlantis_rt_get_entity_active == NULL) return 36;
  if (&atlantis_rt_set_entity_active == NULL) return 37;
  if (&atlantis_rt_spawn_entity == NULL) return 38;
  if (&atlantis_rt_destroy_entity == NULL) return 39;
  if (&atlantis_rt_poll_touches == NULL) return 43;
  if (&atlantis_rt_inject_touch == NULL) return 44;
  if (&atlantis_rt_get_lifecycle_state == NULL) return 45;
  if (&atlantis_rt_notify_lifecycle == NULL) return 46;
  if (&atlantis_rt_android_attach_surface == NULL) return 47;
  if (&atlantis_rt_android_surface_changed == NULL) return 48;
  if (&atlantis_rt_android_detach_surface == NULL) return 49;
  if (&atlantis_rt_ui_upload_texture_rgba8 == NULL) return 55;
  if (&atlantis_rt_ui_release_texture == NULL) return 56;
  if (&atlantis_rt_ui_submit_batches == NULL) return 57;
  if (&atlantis_rt_get_safe_area_insets == NULL) return 58;
  if (&atlantis_rt_set_safe_area_insets_override == NULL) return 59;
  if (&atlantis_rt_set_present_mode == NULL) return 64;
  if (&atlantis_rt_set_gpu_timing_enabled == NULL) return 65;
  if (&atlantis_rt_get_render_stats == NULL) return 66;
  if (&atlantis_rt_capture_frame_png == NULL) return 67;
  if (&atlantis_rt_play_animation_batch == NULL) return 76;
  return 0;
}
