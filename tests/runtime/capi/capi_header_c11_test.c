/* Strict C11 header conformance check for atlantis_runtime_capi.h (Spec 0205 R1). */
#include <atlantis/runtime_capi/atlantis_runtime_capi.h>

#include <stddef.h>

int atlantis_capi_c11_check_abi_header(void) {
  uint32_t major = 0, minor = 0, patch = 0;
  atlantis_rt_abi_version(&major, &minor, &patch);
  if (major != ATLANTIS_CAPI_VERSION_MAJOR) return 1;
  if (minor != ATLANTIS_CAPI_VERSION_MINOR || minor < 2u) return 6;
  if (sizeof(AtlantisGuid) != 16u) return 2;
  if (offsetof(AtlantisRuntimeConfig, struct_size) != 0u) return 3;
  if (offsetof(AtlantisTransform, struct_size) != 0u) return 4;
  if (offsetof(AtlantisInputSnapshot, struct_size) != 0u) return 5;
  if (offsetof(AtlantisAnimationClipInfo, struct_size) != 0u) return 9;
  if (offsetof(AtlantisAnimationState, struct_size) != 0u) return 10;
  /* Reference v1.1 batched and v1.2 animation function pointers to verify C11 prototype linkage. */
  if (&atlantis_rt_get_entity_transforms == NULL) return 7;
  if (&atlantis_rt_set_entity_transforms == NULL) return 8;
  if (&atlantis_rt_get_animation_clip_count == NULL) return 11;
  if (&atlantis_rt_get_animation_clip_info == NULL) return 12;
  if (&atlantis_rt_play_animation == NULL) return 13;
  if (&atlantis_rt_stop_animation == NULL) return 14;
  if (&atlantis_rt_step_animations == NULL) return 15;
  if (&atlantis_rt_get_animation_state == NULL) return 16;
  return 0;
}
