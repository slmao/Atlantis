/* Strict C11 header conformance check for atlantis_runtime_capi.h (Spec 0205 R1). */
#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <stddef.h>

int atlantis_capi_c11_check_abi_header(void) {
  uint32_t major = 0, minor = 0, patch = 0;
  atlantis_rt_abi_version(&major, &minor, &patch);
  if (major != ATLANTIS_CAPI_VERSION_MAJOR) return 1;
  if (minor != ATLANTIS_CAPI_VERSION_MINOR || minor < 4u) return 6;
  if (sizeof(AtlantisGuid) != 16u) return 2;
  if (offsetof(AtlantisRuntimeConfig, struct_size) != 0u) return 3;
  if (offsetof(AtlantisTransform, struct_size) != 0u) return 4;
  if (offsetof(AtlantisInputSnapshot, struct_size) != 0u) return 5;
  if (offsetof(AtlantisAnimationClipInfo, struct_size) != 0u) return 9;
  if (offsetof(AtlantisAnimationState, struct_size) != 0u) return 10;
  if (offsetof(AtlantisHudCommand, struct_size) != 0u) return 17;
  if (offsetof(AtlantisAudioStatus, struct_size) != 0u) return 18;
  if (sizeof(AtlantisSceneState) != 32u) return 28;
  if (offsetof(AtlantisSceneState, struct_size) != 0u) return 29;
  /* Reference v1.1 batched, v1.2 animation, v1.3 HUD/audio, and v1.4 scene function pointers. */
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
  return 0;
}
