#ifndef ATLANTIS_RUNTIME_CAPI_H
#define ATLANTIS_RUNTIME_CAPI_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(ATLANTIS_RUNTIME_CAPI_EXPORTS)
#    define ATLANTIS_CAPI_API __declspec(dllexport)
#  else
#    define ATLANTIS_CAPI_API __declspec(dllimport)
#  endif
#else
#  if defined(__GNUC__) || defined(__clang__)
#    define ATLANTIS_CAPI_API __attribute__((visibility("default")))
#  else
#    define ATLANTIS_CAPI_API
#  endif
#endif

#define ATLANTIS_CAPI_VERSION_MAJOR 1u
#define ATLANTIS_CAPI_VERSION_MINOR 46u
#define ATLANTIS_CAPI_VERSION_PATCH 0u

typedef struct AtlantisRuntime AtlantisRuntime;

typedef enum AtlantisResult {
  ATLANTIS_RESULT_OK = 0,
  ATLANTIS_RESULT_INVALID_ARGUMENT = 1,
  ATLANTIS_RESULT_NOT_FOUND = 2,
  ATLANTIS_RESULT_REFUSED = 3,
  ATLANTIS_RESULT_INIT_FAILED = 4,
  ATLANTIS_RESULT_RUNTIME_ERROR = 5,
  ATLANTIS_RESULT_ABI_MISMATCH = 6
} AtlantisResult;

typedef enum AtlantisLogLevel {
  ATLANTIS_LOG_INFO = 0,
  ATLANTIS_LOG_WARN = 1,
  ATLANTIS_LOG_ERROR = 2
} AtlantisLogLevel;

/* 16-byte RFC 9562 GUID in canonical big-endian text byte order. */
typedef struct AtlantisGuid {
  uint8_t bytes[16];
} AtlantisGuid;

typedef struct AtlantisTransform {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float scale[3];
} AtlantisTransform;

typedef struct AtlantisInputSnapshot {
  uint32_t struct_size;
  uint64_t keys_down[2];
  uint64_t keys_pressed[2];
  uint64_t keys_released[2];
  float pointer_x;
  float pointer_y;
  float pointer_dx;
  float pointer_dy;
  float wheel_dx;
  float wheel_dy;
  uint8_t pointer_buttons;
  uint8_t window_focused;
  uint8_t reserved[2];
} AtlantisInputSnapshot;

typedef struct AtlantisAnimationClipInfo {
  uint32_t struct_size;
  char name[128];
  float duration_seconds;
  uint8_t is_skinned;
  uint8_t reserved[3];
  uint32_t joint_count;
} AtlantisAnimationClipInfo;

typedef struct AtlantisAnimationState {
  uint32_t struct_size;
  uint8_t playing;
  uint8_t looping;
  uint8_t reserved[2];
  uint32_t clip_index;
  float time_seconds;
  float duration_seconds;
  float speed;
} AtlantisAnimationState;

/* Batched animation playback item with phase offset (v1.11, Spec 0251 R5, 36 bytes). */
typedef struct AtlantisAnimationPlayBatchItem {
  AtlantisGuid entity;
  uint32_t clip_index;
  float start_time_seconds;
  float speed;
  float blend_duration_seconds;
  uint8_t loop;
  uint8_t restart_if_same_clip;
  uint8_t reserved[2];
} AtlantisAnimationPlayBatchItem;

/* Batched multi-clip absolute-time pose submission (v1.14, Spec 0279 R1 / ADR 0316). */
#define ATLANTIS_ANIM_POSE_MAX_SAMPLES 4u
#define ATLANTIS_ANIM_POSE_SAMPLE_LOOP 1u
#define ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC 1u

typedef struct AtlantisAnimationPoseSample {
  uint32_t clip_index;
  float time_seconds;
  float weight;
  uint32_t flags;
} AtlantisAnimationPoseSample;

typedef struct AtlantisAnimationPoseCommand {
  uint32_t struct_size;
  AtlantisGuid entity;
  uint32_t sample_count; /* 0 releases pose-driven mode; 1..4 blends samples. */
  uint32_t flags;        /* bit 0 = ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC */
  AtlantisAnimationPoseSample samples[ATLANTIS_ANIM_POSE_MAX_SAMPLES];
  uint32_t reserved;
} AtlantisAnimationPoseCommand;

/* Layered masked overlay pose submission, joint queries, and bone sockets (v1.16, Spec 0282 R1 / ADR 0319). */
#define ATLANTIS_ANIM_OVERLAY_MAX_SAMPLES 2u
#define ATLANTIS_ANIM_OVERLAY_MODE_OVERRIDE 0u

typedef struct AtlantisAnimationJointInfo {
  uint32_t struct_size;
  char name[128];
  int32_t parent_index;
  uint32_t reserved;
} AtlantisAnimationJointInfo;

typedef struct AtlantisAnimationLayeredPoseCommand {
  uint32_t struct_size;
  AtlantisGuid entity;
  uint32_t base_sample_count;    /* 0 releases pose-driven mode; 1..4 blends base samples. */
  uint32_t flags;                /* bit 0 = ATLANTIS_ANIM_POSE_CMD_FORCE_DYNAMIC */
  AtlantisAnimationPoseSample base_samples[ATLANTIS_ANIM_POSE_MAX_SAMPLES];
  uint32_t overlay_sample_count; /* 0..2 overlay samples blended via overlay_mode. */
  uint32_t overlay_mask_id;      /* 0 = full-body 1.0; >0 = registered bone mask ID. */
  float overlay_weight;          /* 0..1 layer envelope weight. */
  uint32_t overlay_mode;         /* ATLANTIS_ANIM_OVERLAY_MODE_OVERRIDE (0) */
  AtlantisAnimationPoseSample overlay_samples[ATLANTIS_ANIM_OVERLAY_MAX_SAMPLES];
  uint32_t reserved;
} AtlantisAnimationLayeredPoseCommand;

typedef struct AtlantisAnimationSocketDesc {
  uint32_t struct_size;
  AtlantisGuid entity;
  char socket_name[64];
  uint32_t joint_index;
  float local_position[3];
  float local_rotation_xyzw[4];
  float local_scale[3];
} AtlantisAnimationSocketDesc;

typedef struct AtlantisAnimationSocketPose {
  uint32_t struct_size;
  AtlantisTransform transform;
  float world_matrix[16];
  uint32_t valid;
} AtlantisAnimationSocketPose;

typedef enum AtlantisHudCommandKind {
  ATLANTIS_HUD_RECT = 0,
  ATLANTIS_HUD_OUTLINE = 1,
  ATLANTIS_HUD_TEXT = 2
} AtlantisHudCommandKind;

typedef struct AtlantisHudCommand {
  uint32_t struct_size;
  uint32_t kind;
  float x;
  float y;
  float w;
  float h;
  float thickness_or_scale;
  float color[4];
  char text_utf8[128];
} AtlantisHudCommand;

typedef enum AtlantisAudioBus {
  ATLANTIS_AUDIO_BUS_MASTER = 0,
  ATLANTIS_AUDIO_BUS_SFX = 1,
  ATLANTIS_AUDIO_BUS_BGM = 2
} AtlantisAudioBus;

typedef struct AtlantisAudioStatus {
  uint32_t struct_size;
  uint8_t has_hardware_device;
  uint8_t bgm_playing;
  uint8_t reserved[2];
  uint32_t active_sfx_voices;
  float master_volume;
  float sfx_volume;
  float bgm_volume;
} AtlantisAudioStatus;

typedef struct AtlantisSceneState {
  uint32_t struct_size;
  uint32_t reserved;
  AtlantisGuid scene_guid;
  uint64_t generation;
} AtlantisSceneState;

typedef struct AtlantisSpawnEntityDesc {
  uint32_t struct_size;
  AtlantisGuid entity_guid;
  AtlantisTransform transform;
  uint8_t has_mesh;
  uint8_t has_material;
  uint8_t active;
  uint8_t reserved;
  AtlantisGuid mesh_guid;
  AtlantisGuid material_guid;
} AtlantisSpawnEntityDesc;

typedef enum AtlantisEntityStateFlags {
  ATLANTIS_ENTITY_STATE_EXISTS = 1u << 0,
  ATLANTIS_ENTITY_STATE_ACTIVE = 1u << 1
} AtlantisEntityStateFlags;

typedef enum AtlantisLifecycleCommandKind {
  ATLANTIS_LIFECYCLE_SPAWN = 0,
  ATLANTIS_LIFECYCLE_DESTROY = 1,
  ATLANTIS_LIFECYCLE_SET_ACTIVE = 2,
  ATLANTIS_LIFECYCLE_CHECK_EXISTS = 3
} AtlantisLifecycleCommandKind;

typedef struct AtlantisLifecycleCommand {
  uint32_t struct_size;
  uint32_t kind;
  AtlantisGuid entity_guid;
  uint64_t expected_generation;
  AtlantisTransform transform;
  uint8_t has_mesh;
  uint8_t has_material;
  uint8_t active;
  uint8_t reserved;
  AtlantisGuid mesh_guid;
  AtlantisGuid material_guid;
  uint32_t tail_padding;
} AtlantisLifecycleCommand;

typedef enum AtlantisAsyncAssetKind {
  ATLANTIS_ASYNC_ASSET_MESH = 0,
  ATLANTIS_ASYNC_ASSET_MATERIAL = 1,
  ATLANTIS_ASYNC_ASSET_SCENE = 2
} AtlantisAsyncAssetKind;

typedef enum AtlantisAssetLoadStatus {
  ATLANTIS_ASSET_LOAD_INVALID = 0,
  ATLANTIS_ASSET_LOAD_PENDING = 1,
  ATLANTIS_ASSET_LOAD_LOADING = 2,
  ATLANTIS_ASSET_LOAD_READY = 3,
  ATLANTIS_ASSET_LOAD_FAILED = 4,
  ATLANTIS_ASSET_LOAD_CANCELLED = 5,
  ATLANTIS_ASSET_LOAD_RELEASED = 6
} AtlantisAssetLoadStatus;

/* Multi-touch and lifecycle C ABI v1.8 types (Spec 0235 / ADR 0276). */
#define ATLANTIS_MAX_TOUCHES 10u

typedef enum AtlantisTouchPhase {
  ATLANTIS_TOUCH_BEGAN = 0,
  ATLANTIS_TOUCH_MOVED = 1,
  ATLANTIS_TOUCH_STATIONARY = 2,
  ATLANTIS_TOUCH_ENDED = 3,
  ATLANTIS_TOUCH_CANCELLED = 4
} AtlantisTouchPhase;

typedef struct AtlantisTouchPoint {
  uint32_t struct_size;
  int32_t touch_id;
  uint8_t phase;
  uint8_t reserved[3];
  float x;
  float y;
  float dx;
  float dy;
  float pressure;
} AtlantisTouchPoint;

typedef struct AtlantisTouchSnapshot {
  uint32_t struct_size;
  uint32_t count;
  AtlantisTouchPoint touches[ATLANTIS_MAX_TOUCHES];
} AtlantisTouchSnapshot;

typedef enum AtlantisLifecycleFlags {
  ATLANTIS_LIFECYCLE_PAUSED = 1u << 0,
  ATLANTIS_LIFECYCLE_SURFACE_READY = 1u << 1
} AtlantisLifecycleFlags;

typedef enum AtlantisLifecycleEventKind {
  ATLANTIS_LIFECYCLE_EVENT_PAUSE = 0,
  ATLANTIS_LIFECYCLE_EVENT_RESUME = 1,
  ATLANTIS_LIFECYCLE_EVENT_FOCUS_LOST = 2,
  ATLANTIS_LIFECYCLE_EVENT_FOCUS_GAINED = 3,
  ATLANTIS_LIFECYCLE_EVENT_QUIT = 4
} AtlantisLifecycleEventKind;

/* Batched UI overlay and safe-area C ABI v1.9 types (Spec 0238 / ADR 0279). */
typedef enum AtlantisUiBlendMode {
  ATLANTIS_UI_BLEND_ALPHA = 0,
  ATLANTIS_UI_BLEND_PREMULTIPLIED = 1
} AtlantisUiBlendMode;

typedef enum AtlantisUiTextureFilter {
  ATLANTIS_UI_FILTER_LINEAR = 0,
  ATLANTIS_UI_FILTER_NEAREST = 1
} AtlantisUiTextureFilter;

typedef struct AtlantisSafeAreaInsets {
  uint32_t struct_size;
  float left;
  float top;
  float right;
  float bottom;
} AtlantisSafeAreaInsets;

typedef struct AtlantisUiVertex {
  float x;
  float y;
  float u;
  float v;
  float r;
  float g;
  float b;
  float a;
} AtlantisUiVertex;

typedef struct AtlantisUiBatchCommand {
  uint32_t first_index;
  uint32_t index_count;
  uint32_t texture_handle;
  uint32_t blend_mode;
  int32_t clip_x;
  int32_t clip_y;
  uint32_t clip_width;
  uint32_t clip_height;
} AtlantisUiBatchCommand;

typedef struct AtlantisUiBatchSubmission {
  uint32_t struct_size;
  uint32_t display_width;
  uint32_t display_height;
  uint32_t vertex_count;
  const AtlantisUiVertex* vertices;
  uint32_t index_count;
  uint32_t batch_count;
  const uint32_t* indices;
  const AtlantisUiBatchCommand* batches;
} AtlantisUiBatchSubmission;

/* Present mode, main-view render telemetry, and frame capture C ABI v1.10 types (Spec 0243 / ADR 0284). */
typedef enum AtlantisPresentMode {
  ATLANTIS_PRESENT_MODE_FIFO = 0,
  ATLANTIS_PRESENT_MODE_MAILBOX = 1,
  ATLANTIS_PRESENT_MODE_IMMEDIATE = 2
} AtlantisPresentMode;

typedef struct AtlantisRenderStats {
  uint32_t struct_size;
  uint32_t active_present_mode;
  uint64_t frame_index;
  uint32_t viewport_width;
  uint32_t viewport_height;
  uint32_t submitted_draw_items;
  uint32_t main_pass_draws;
  uint32_t main_pass_culled;
  uint32_t shadow_pass_draws;
  uint32_t shadow_pass_culled;
  uint32_t ui_batch_count;
  uint32_t hud_command_count;
  uint32_t active_directional_lights;
  uint32_t active_point_lights;
  uint8_t gpu_timing_supported;
  uint8_t gpu_timing_valid;
  uint8_t reserved[2];
  float cpu_frame_ms;
  float cpu_record_submit_ms;
  float present_wait_ms;
  float gpu_frame_ms;
} AtlantisRenderStats;

/* Projected ground decals C ABI v1.13 types (Spec 0274 R5 / ADR 0311 D4). */
typedef enum AtlantisDecalShape {
  ATLANTIS_DECAL_SHAPE_QUAD = 0,
  ATLANTIS_DECAL_SHAPE_RING = 1,
  ATLANTIS_DECAL_SHAPE_DASHED_RING = 2,
  ATLANTIS_DECAL_SHAPE_SOFT_DISC = 3,
  ATLANTIS_DECAL_SHAPE_DASHED_STRIP = 4
} AtlantisDecalShape;

typedef enum AtlantisDecalBlendMode {
  ATLANTIS_DECAL_BLEND_ALPHA = 0,
  ATLANTIS_DECAL_BLEND_ADDITIVE = 1
} AtlantisDecalBlendMode;

typedef struct AtlantisProjectedDecal {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float half_extents[3];
  float color[4];
  float shape_params[3];
  float normal_fade_min;
  float vertical_fade;
  float uv_scale[2];
  uint32_t shape;
  uint32_t blend_mode;
  uint32_t texture_handle;
  int32_t sort_order;
} AtlantisProjectedDecal;

/* Water surfaces C ABI v1.15 types (Spec 0281 R4 / ADR 0318 D4). */
typedef struct AtlantisWaterSurface {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float half_extents[2];
  float shallow_color[3];
  float shallow_depth_meters;
  float deep_color[3];
  float max_opacity;
  float foam_color[3];
  float foam_intensity;
  float depth_absorption;
  float foam_depth_meters;
  float foam_scale;
  float shore_wash_speed;
  float wave_scale;
  float wave_strength;
  float wave_speed;
  float vertex_wave_amplitude;
  float flow_direction[2];
  float refraction_strength;
  float fresnel_bias;
  float roughness;
  float sun_specular_strength;
  float time_seconds;
  float edge_fade_depth;
  int32_t sort_order;
} AtlantisWaterSurface;

/* Renderer-native MeshLodGroup C ABI v1.17 types (Spec 0283 R4 / ADR 0320 D4). */
#define ATLANTIS_LOD_MAX_LEVELS 4u

typedef struct AtlantisMeshLodGroupDesc {
  uint32_t struct_size;
  AtlantisGuid base_mesh_guid;
  AtlantisGuid level_mesh_guids[ATLANTIS_LOD_MAX_LEVELS];
  float min_screen_heights[ATLANTIS_LOD_MAX_LEVELS];
  uint32_t level_count;
  uint32_t shadow_lod_bias;
  float hysteresis;
  float cull_screen_height;
  float bounding_radius_override;
} AtlantisMeshLodGroupDesc;

typedef struct AtlantisLodStats {
  uint32_t struct_size;
  uint32_t registered_groups;
  uint32_t primary_lod_counts[ATLANTIS_LOD_MAX_LEVELS];
  uint32_t primary_lod_culled;
  float global_lod_bias;
  int32_t forced_lod;
} AtlantisLodStats;

/* Dynamic local Point/Spot lights, atmosphere overrides & vegetation wind C ABI v1.19 types (Spec 0289 R4 / ADR 0326). */
#define ATLANTIS_DYNAMIC_LIGHT_MAX_COUNT 64u

typedef enum AtlantisDynamicLightKind {
  ATLANTIS_DYNAMIC_LIGHT_POINT = 0,
  ATLANTIS_DYNAMIC_LIGHT_SPOT = 1
} AtlantisDynamicLightKind;

typedef struct AtlantisDynamicLight {
  uint32_t struct_size;
  uint32_t kind;
  float position[3];
  float range;
  float color[3];
  float intensity;
  float direction[3];
  float inner_cone_radians;
  float outer_cone_radians;
  int32_t priority;
} AtlantisDynamicLight;

typedef struct AtlantisAtmosphereOverride {
  uint32_t struct_size;
  uint8_t override_sun_color_intensity;
  uint8_t override_sun_direction;
  uint8_t override_fog;
  uint8_t reserved;
  float sun_color[3];
  float sun_intensity;
  float sun_direction[3];
  float fog_color[3];
  float fog_density;
  float fog_height;
  float fog_height_falloff;
  float fog_max_opacity;
} AtlantisAtmosphereOverride;

typedef struct AtlantisGlobalWind {
  uint32_t struct_size;
  float direction_xz[2];
  float strength;
  float time_seconds;
  float gust_frequency;
  float gust_spatial_scale;
  float flutter_strength;
  float height_scale;
} AtlantisGlobalWind;

typedef struct AtlantisMeshWindProfile {
  uint32_t struct_size;
  AtlantisGuid base_mesh_guid;
  float amplitude;
  float height_anchor;
  float frequency_scale;
} AtlantisMeshWindProfile;

typedef struct AtlantisRuntimeConfig {
  uint32_t struct_size;
  const char* application_name;
  const char* catalog_path;
  AtlantisGuid scene_guid;
  const char* sdk_root;
  const char* shader_manifest_path;
  const char* default_environment_path;
  const char* default_environment_meta_path;
  uint64_t parent_window_handle;
  uint16_t remote_port;
  uint8_t enable_remote;
  uint8_t enable_validation_layers;
  const char* session_file_path;
} AtlantisRuntimeConfig;

/* Startup render-path, diffuse-GI, and specular-GI selection C ABI v1.18/v1.22/v1.24 types (Specs 0286/0313/0317). */
typedef enum AtlantisRenderPath {
  ATLANTIS_RENDER_PATH_DEFAULT = 0,
  ATLANTIS_RENDER_PATH_FORWARD = 1,
  ATLANTIS_RENDER_PATH_DEFERRED = 2
} AtlantisRenderPath;

typedef enum AtlantisDiffuseGiMode {
  ATLANTIS_DIFFUSE_GI_LEGACY = 0,
  ATLANTIS_DIFFUSE_GI_PROBE_WORLD = 1,
  ATLANTIS_DIFFUSE_GI_PROBE_HYBRID = 2,
  ATLANTIS_DIFFUSE_GI_PROBE_SURFEL = 3
} AtlantisDiffuseGiMode;

typedef enum AtlantisSpecularGiMode {
  ATLANTIS_SPECULAR_GI_OFF = 0,
  ATLANTIS_SPECULAR_GI_HYBRID = 1
} AtlantisSpecularGiMode;

/* Unified GI quality tier preset C ABI v1.28 enum (Spec 0338 / ADR 0372 D2). */
typedef enum AtlantisGiQualityTier {
  ATLANTIS_GI_QUALITY_DEFAULT = 0,
  ATLANTIS_GI_QUALITY_OFF = 1,
  ATLANTIS_GI_QUALITY_LOW = 2,
  ATLANTIS_GI_QUALITY_MEDIUM = 3,
  ATLANTIS_GI_QUALITY_HIGH = 4
} AtlantisGiQualityTier;

/* Additive AtlantisRenderOptions::flags bits (C ABI v1.26, Spec 0327 / ADR 0361 D4). */
#define ATLANTIS_RENDER_OPTION_HEADLESS (1u << 0)

typedef struct AtlantisRenderOptions {
  uint32_t struct_size;
  uint32_t render_path;      /* AtlantisRenderPath */
  uint32_t diffuse_gi_mode;  /* AtlantisDiffuseGiMode */
  uint32_t specular_gi_mode; /* AtlantisSpecularGiMode (v1.24; 0 = Off) */
  uint32_t flags;            /* ATLANTIS_RENDER_OPTION_* bitmask (v1.26; 0 = windowed) */
  uint32_t headless_width;   /* 0 = default 1280 when headless (v1.26) */
  uint32_t headless_height;  /* 0 = default 720 when headless (v1.26) */
  uint32_t gi_quality_tier;  /* AtlantisGiQualityTier (v1.28; 0 = Default / explicit modes) */
} AtlantisRenderOptions;

ATLANTIS_CAPI_API void atlantis_rt_abi_version(uint32_t* out_major, uint32_t* out_minor, uint32_t* out_patch);
ATLANTIS_CAPI_API const char* atlantis_rt_last_error(void);
ATLANTIS_CAPI_API void atlantis_rt_log(int32_t level, const char* utf8_message);

ATLANTIS_CAPI_API int32_t atlantis_rt_create(const AtlantisRuntimeConfig* config, AtlantisRuntime** out_rt);
ATLANTIS_CAPI_API uint8_t atlantis_rt_should_continue(const AtlantisRuntime* rt);
ATLANTIS_CAPI_API int32_t atlantis_rt_apply_world_commands(AtlantisRuntime* rt);
ATLANTIS_CAPI_API int32_t atlantis_rt_run_frame(AtlantisRuntime* rt);
ATLANTIS_CAPI_API int32_t atlantis_rt_request_close(AtlantisRuntime* rt);
ATLANTIS_CAPI_API int32_t atlantis_rt_shutdown(AtlantisRuntime* rt);
ATLANTIS_CAPI_API void atlantis_rt_destroy(AtlantisRuntime* rt);

ATLANTIS_CAPI_API int32_t atlantis_rt_find_entity(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                  uint8_t* out_found);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_transform(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                           AtlantisTransform* out_transform);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_entity_transform(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                           const AtlantisTransform* transform);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_transforms(const AtlantisRuntime* rt, const AtlantisGuid* guids,
                                                            AtlantisTransform* out_transforms, uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_entity_transforms(AtlantisRuntime* rt, const AtlantisGuid* guids,
                                                            const AtlantisTransform* transforms, uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_world_matrix(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                              float out_col_major_16[16]);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_entity_world_matrix(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                              const float col_major_16[16]);

ATLANTIS_CAPI_API int32_t atlantis_rt_poll_input(AtlantisRuntime* rt, uint8_t consume_edges,
                                                  AtlantisInputSnapshot* out_snapshot);
ATLANTIS_CAPI_API int32_t atlantis_rt_inject_key(AtlantisRuntime* rt, uint16_t key, uint8_t down);

ATLANTIS_CAPI_API int32_t atlantis_rt_get_animation_clip_count(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                               uint32_t* out_count);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_animation_clip_info(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                              uint32_t clip_index, AtlantisAnimationClipInfo* out_info);
ATLANTIS_CAPI_API int32_t atlantis_rt_play_animation(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                     const char* clip_name_utf8, uint8_t loop, float speed,
                                                     float blend_duration_seconds);
ATLANTIS_CAPI_API int32_t atlantis_rt_stop_animation(AtlantisRuntime* rt, const AtlantisGuid* guid);
ATLANTIS_CAPI_API int32_t atlantis_rt_step_animations(AtlantisRuntime* rt, float delta_seconds);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_animation_state(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                          AtlantisAnimationState* out_state);

ATLANTIS_CAPI_API int32_t atlantis_rt_get_viewport_extent(const AtlantisRuntime* rt, uint32_t* out_width,
                                                          uint32_t* out_height);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_hud_commands(AtlantisRuntime* rt, const AtlantisHudCommand* commands,
                                                       uint32_t count);

ATLANTIS_CAPI_API int32_t atlantis_rt_audio_load_wav(AtlantisRuntime* rt, const char* path_utf8, uint32_t* out_clip_id);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_unload(AtlantisRuntime* rt, uint32_t clip_id);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_play_sfx(AtlantisRuntime* rt, uint32_t clip_id, float volume, float pitch);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_play_bgm(AtlantisRuntime* rt, uint32_t clip_id, uint8_t loop, float volume);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_stop_bgm(AtlantisRuntime* rt);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_set_bus_volume(AtlantisRuntime* rt, uint32_t bus, float volume);
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_get_status(const AtlantisRuntime* rt, AtlantisAudioStatus* out_status);

ATLANTIS_CAPI_API int32_t atlantis_rt_get_scene_state(const AtlantisRuntime* rt, AtlantisSceneState* out_state);
ATLANTIS_CAPI_API int32_t atlantis_rt_has_scene(const AtlantisRuntime* rt, const AtlantisGuid* scene_guid,
                                                uint8_t* out_found);
ATLANTIS_CAPI_API int32_t atlantis_rt_load_scene(AtlantisRuntime* rt, const AtlantisGuid* scene_guid);

ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_generation(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                            uint8_t* out_alive, uint64_t* out_generation);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_active(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                        uint8_t* out_active);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_entity_active(AtlantisRuntime* rt, const AtlantisGuid* guid, uint8_t active,
                                                        uint64_t expected_generation);
ATLANTIS_CAPI_API int32_t atlantis_rt_spawn_entity(AtlantisRuntime* rt, const AtlantisSpawnEntityDesc* desc,
                                                   uint64_t* out_generation);
ATLANTIS_CAPI_API int32_t atlantis_rt_destroy_entity(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                     uint64_t expected_generation);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_states(const AtlantisRuntime* rt, const AtlantisGuid* guids,
                                                        uint8_t* out_flags, AtlantisTransform* out_transforms,
                                                        uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_execute_lifecycle_batch(AtlantisRuntime* rt,
                                                              const AtlantisLifecycleCommand* commands,
                                                              uint8_t* out_applied, uint32_t count);

ATLANTIS_CAPI_API int32_t atlantis_rt_asset_load_async(AtlantisRuntime* rt, const AtlantisGuid* asset_guid,
                                                       uint32_t kind, uint8_t cancel_on_scene_switch,
                                                       uint64_t* out_request_id);
ATLANTIS_CAPI_API int32_t atlantis_rt_asset_pump_loads(AtlantisRuntime* rt, uint32_t max_commits,
                                                       uint32_t* out_committed_count);
ATLANTIS_CAPI_API int32_t atlantis_rt_asset_get_status(const AtlantisRuntime* rt, uint64_t request_id,
                                                       uint32_t* out_status);
ATLANTIS_CAPI_API int32_t atlantis_rt_asset_cancel(AtlantisRuntime* rt, uint64_t request_id, uint8_t* out_cancelled);
ATLANTIS_CAPI_API int32_t atlantis_rt_asset_release(AtlantisRuntime* rt, uint64_t request_id, uint8_t* out_released);
ATLANTIS_CAPI_API int32_t atlantis_rt_asset_is_resident(const AtlantisRuntime* rt, const AtlantisGuid* asset_guid,
                                                        uint32_t kind, uint8_t* out_resident);

/* Multi-touch, pause/resume lifecycle, and Android external-surface C ABI v1.8 hooks (Spec 0235 R1). */
ATLANTIS_CAPI_API int32_t atlantis_rt_poll_touches(AtlantisRuntime* rt, uint8_t consume_edges,
                                                   AtlantisTouchSnapshot* out_touches);
ATLANTIS_CAPI_API int32_t atlantis_rt_inject_touch(AtlantisRuntime* rt, int32_t touch_id, uint8_t phase,
                                                   float x, float y, float pressure);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_lifecycle_state(const AtlantisRuntime* rt, uint32_t* out_flags);
ATLANTIS_CAPI_API int32_t atlantis_rt_notify_lifecycle(AtlantisRuntime* rt, uint32_t event_kind);
ATLANTIS_CAPI_API int32_t atlantis_rt_android_attach_surface(void* jni_env, void* java_surface);
ATLANTIS_CAPI_API int32_t atlantis_rt_android_surface_changed(uint32_t width, uint32_t height);
ATLANTIS_CAPI_API int32_t atlantis_rt_android_detach_surface(void);

/* Batched UI rendering & safe-area C ABI v1.9 hooks (Spec 0238 R4). */
ATLANTIS_CAPI_API int32_t atlantis_rt_ui_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                              const uint8_t* rgba_pixels, uint32_t byte_count,
                                                              uint32_t filter, uint32_t* out_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_ui_release_texture(AtlantisRuntime* rt, uint32_t handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_ui_submit_batches(AtlantisRuntime* rt,
                                                        const AtlantisUiBatchSubmission* submission);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_safe_area_insets(const AtlantisRuntime* rt,
                                                           AtlantisSafeAreaInsets* out_insets);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_safe_area_insets_override(AtlantisRuntime* rt, uint8_t enabled,
                                                                    const AtlantisSafeAreaInsets* insets);

/* Present mode, main-view render telemetry, and PNG frame capture C ABI v1.10 hooks (Spec 0243 R3). */
ATLANTIS_CAPI_API int32_t atlantis_rt_set_present_mode(AtlantisRuntime* rt, uint32_t present_mode);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_gpu_timing_enabled(AtlantisRuntime* rt, uint8_t enabled);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_render_stats(const AtlantisRuntime* rt, AtlantisRenderStats* out_stats);
ATLANTIS_CAPI_API int32_t atlantis_rt_capture_frame_png(AtlantisRuntime* rt, const char* path_utf8,
                                                        uint32_t* out_width, uint32_t* out_height);

/* Batched crowd animation playback with initial phase offset C ABI v1.11 hook (Spec 0251 R5). */
ATLANTIS_CAPI_API int32_t atlantis_rt_play_animation_batch(AtlantisRuntime* rt,
                                                           const AtlantisAnimationPlayBatchItem* items,
                                                           uint32_t count);

/* Stereo-panned one-shot SFX playback C ABI v1.12 hook (Spec 0265 R3 / ADR 0302 D3). */
ATLANTIS_CAPI_API int32_t atlantis_rt_audio_play_sfx_panned(AtlantisRuntime* rt, uint32_t clip_id, float volume,
                                                            float pitch, float pan);

/* Projected ground decals C ABI v1.13 hooks (Spec 0274 R5 / ADR 0311 D4). */
ATLANTIS_CAPI_API int32_t atlantis_rt_decal_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                                 const uint8_t* rgba_pixels, uint32_t byte_count,
                                                                 uint32_t filter, uint32_t* out_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_decal_release_texture(AtlantisRuntime* rt, uint32_t handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_projected_decals(AtlantisRuntime* rt, const AtlantisProjectedDecal* decals,
                                                           uint32_t count);

/* Batched multi-clip absolute-time pose submission C ABI v1.14 hook (Spec 0279 R1 / ADR 0316). */
ATLANTIS_CAPI_API int32_t atlantis_rt_submit_animation_poses(AtlantisRuntime* rt,
                                                             const AtlantisAnimationPoseCommand* commands,
                                                             uint32_t count);

/* Water surfaces C ABI v1.15 hook (Spec 0281 R4 / ADR 0318 D4). */
ATLANTIS_CAPI_API int32_t atlantis_rt_set_water_surfaces(AtlantisRuntime* rt, const AtlantisWaterSurface* surfaces,
                                                         uint32_t count);

/* Masked overlay pose submission, bone masks, joint queries & bone sockets C ABI v1.16 hooks (Spec 0282 R1 / ADR 0319). */
ATLANTIS_CAPI_API int32_t atlantis_rt_get_animation_joint_info(const AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                               uint32_t joint_index,
                                                               AtlantisAnimationJointInfo* out_info);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_animation_bone_mask(AtlantisRuntime* rt, uint32_t mask_id,
                                                              const float* joint_weights, uint32_t joint_count);
ATLANTIS_CAPI_API int32_t atlantis_rt_submit_animation_layered_poses(
    AtlantisRuntime* rt, const AtlantisAnimationLayeredPoseCommand* commands, uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_animation_socket(AtlantisRuntime* rt,
                                                           const AtlantisAnimationSocketDesc* desc);
ATLANTIS_CAPI_API int32_t atlantis_rt_remove_animation_socket(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                              const char* socket_name_utf8);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_animation_socket_pose(AtlantisRuntime* rt, const AtlantisGuid* guid,
                                                                const char* socket_name_utf8,
                                                                AtlantisAnimationSocketPose* out_pose);
ATLANTIS_CAPI_API int32_t atlantis_rt_attach_entity_to_socket(AtlantisRuntime* rt, const AtlantisGuid* host_guid,
                                                              const char* socket_name_utf8,
                                                              const AtlantisGuid* attached_guid);

/* Renderer-native MeshLodGroup C ABI v1.17 hooks (Spec 0283 R4 / ADR 0320 D4). */
ATLANTIS_CAPI_API int32_t atlantis_rt_lod_register_mesh_group(AtlantisRuntime* rt,
                                                              const AtlantisMeshLodGroupDesc* desc);
ATLANTIS_CAPI_API int32_t atlantis_rt_lod_unregister_mesh_group(AtlantisRuntime* rt,
                                                                const AtlantisGuid* base_mesh_guid);
ATLANTIS_CAPI_API int32_t atlantis_rt_lod_set_global_bias(AtlantisRuntime* rt, float lod_bias, int32_t forced_lod);
ATLANTIS_CAPI_API int32_t atlantis_rt_lod_get_stats(const AtlantisRuntime* rt, AtlantisLodStats* out_stats);

/* Startup render-path and diffuse-GI selection C ABI v1.18 hook (Spec 0286 R1 / ADR 0323 D1). */
ATLANTIS_CAPI_API int32_t atlantis_rt_create_ex(const AtlantisRuntimeConfig* config,
                                                const AtlantisRenderOptions* render_options,
                                                AtlantisRuntime** out_rt);

/* Hardware-instanced 3D VFX particle system C ABI v1.19 types & hooks (Spec 0291-0296 / ADR 0327-0332). */
typedef enum AtlantisVfxCommandKind {
  ATLANTIS_VFX_CMD_PLAY_ONESHOT = 0,
  ATLANTIS_VFX_CMD_PLAY_LOOPING = 1,
  ATLANTIS_VFX_CMD_STOP = 2,
  ATLANTIS_VFX_CMD_SET_TRANSFORM = 3,
  ATLANTIS_VFX_CMD_SET_FLOAT_PARAM = 4,
  ATLANTIS_VFX_CMD_SET_COLOR_PARAM = 5,
  ATLANTIS_VFX_CMD_STEP_TICKS = 6,
  ATLANTIS_VFX_CMD_STEP_SECONDS = 7,
  ATLANTIS_VFX_CMD_CLEAR_ALL = 8,
  /* Spec 0294 R3 / ADR 0330 D4: attach/detach VFX instance to a scene EntityGuid (param_id[0..15] = 16 B RFC GUID,
     position[0..2] = local_offset, scale = scale, use_seed_override = follow_rotation, stop_mode = auto_drain_on_destroy). */
  ATLANTIS_VFX_CMD_ATTACH_ENTITY = 9,
  ATLANTIS_VFX_CMD_DETACH_ENTITY = 10
} AtlantisVfxCommandKind;

typedef enum AtlantisVfxStopMode {
  ATLANTIS_VFX_STOP_DRAIN = 0,
  ATLANTIS_VFX_STOP_KILL = 1
} AtlantisVfxStopMode;

typedef struct AtlantisVfxCommand {
  uint32_t struct_size;
  uint32_t kind;
  uint64_t instance_handle;
  uint32_t program_handle;
  uint32_t seed;
  uint8_t use_seed_override;
  uint8_t stop_mode;
  uint8_t reserved[2];
  uint32_t step_ticks;
  float position[3];
  float scale;
  float normal[3];
  float step_seconds;
  float param_values[4];
  char param_id[32];
  uint64_t fixed_tick;
  uint32_t sequence;
  uint32_t tail_padding;
} AtlantisVfxCommand;

typedef struct AtlantisVfxCommandResult {
  uint64_t instance_handle;
  int32_t result;
  uint32_t reserved;
} AtlantisVfxCommandResult;

typedef struct AtlantisVfxStats {
  uint32_t struct_size;
  uint32_t active_instances;
  uint32_t active_emitters;
  uint32_t live_particles;
  uint32_t visible_particles;
  uint32_t culled_particles;
  uint32_t peak_live_particles;
  uint32_t last_blend_runs;
  uint32_t last_additive_batches;
  uint32_t uploaded_bytes;
  uint64_t spawn_rejected;
  uint64_t total_ticks_stepped;
  uint64_t cumulative_particle_ticks;
} AtlantisVfxStats;

ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_register_program_avfx(AtlantisRuntime* rt, const uint8_t* avfx_bytes,
                                                                uint32_t byte_count, uint32_t* out_program_handle);
/* Spec 0292 R5: registers a cooked type=vfx asset directly from the runtime's loaded asset catalog. */
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_register_program_asset(AtlantisRuntime* rt, const AtlantisGuid* vfx_asset_guid,
                                                                 uint32_t* out_program_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_release_program(AtlantisRuntime* rt, uint32_t program_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_upload_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                               const uint8_t* rgba_pixels, uint32_t byte_count,
                                                               uint32_t filter, uint32_t* out_texture_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_release_texture(AtlantisRuntime* rt, uint32_t texture_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_submit_commands(AtlantisRuntime* rt, const AtlantisVfxCommand* commands,
                                                          uint32_t count, AtlantisVfxCommandResult* out_results);
ATLANTIS_CAPI_API int32_t atlantis_rt_vfx_get_stats(const AtlantisRuntime* rt, AtlantisVfxStats* out_stats);

/* Dynamic local Point/Spot lights, atmosphere overrides & vegetation wind C ABI v1.20 hooks (Spec 0298 R4 / ADR 0333). */
ATLANTIS_CAPI_API int32_t atlantis_rt_set_dynamic_lights(AtlantisRuntime* rt, const AtlantisDynamicLight* lights,
                                                         uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_atmosphere_override(AtlantisRuntime* rt,
                                                              const AtlantisAtmosphereOverride* override_desc);
ATLANTIS_CAPI_API int32_t atlantis_rt_wind_set_global(AtlantisRuntime* rt, const AtlantisGlobalWind* wind);
ATLANTIS_CAPI_API int32_t atlantis_rt_wind_register_mesh_profile(AtlantisRuntime* rt,
                                                                 const AtlantisMeshWindProfile* profile);
ATLANTIS_CAPI_API int32_t atlantis_rt_wind_unregister_mesh_profile(AtlantisRuntime* rt,
                                                                   const AtlantisGuid* base_mesh_guid);

/* Additive animation clip identity query C ABI v1.21 (Spec 0303 R4 / ADR 0338 D3). */
ATLANTIS_CAPI_API int32_t atlantis_rt_animation_get_clip_identity(const AtlantisRuntime* rt, const AtlantisGuid* entity,
                                                                  uint32_t clip_index, char* out_clip_id,
                                                                  uint32_t clip_id_cap, char* out_source_guid,
                                                                  uint32_t source_guid_cap);

/* Fixed-size 72-byte animation runtime telemetry snapshot (C ABI v1.23, Spec 0311 R4 / ADR 0345 D4). */
typedef struct AtlantisAnimationStats {
  uint32_t struct_size;
  uint32_t active_roots;
  uint32_t crowd_cached_entities;
  uint32_t shared_palette_parts;
  uint32_t frame_pose_evaluations;
  uint32_t frame_pose_cache_hits;
  uint32_t registered_sockets;
  uint32_t active_socket_attachments;
  uint32_t socket_order_rebuilds;
  uint32_t reserved;
  uint64_t crowd_bake_count;
  uint64_t total_pose_evaluations;
  uint64_t total_pose_cache_hits;
  uint64_t palette_capacity_bytes;
} AtlantisAnimationStats;

ATLANTIS_CAPI_API int32_t atlantis_rt_animation_get_stats(const AtlantisRuntime* rt, AtlantisAnimationStats* out_stats);

/* Water surface inline SSR + IBL reflection descriptor (C ABI v1.25, Spec 0321 R3 / ADR 0355). */
typedef struct AtlantisWaterSurfaceV2 {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float half_extents[2];
  float shallow_color[3];
  float shallow_depth_meters;
  float deep_color[3];
  float max_opacity;
  float foam_color[3];
  float foam_intensity;
  float depth_absorption;
  float foam_depth_meters;
  float foam_scale;
  float shore_wash_speed;
  float wave_scale;
  float wave_strength;
  float wave_speed;
  float vertex_wave_amplitude;
  float flow_direction[2];
  float refraction_strength;
  float fresnel_bias;
  float roughness;
  float sun_specular_strength;
  float time_seconds;
  float edge_fade_depth;
  int32_t sort_order;
  float reflection_strength;
  float reflection_max_distance;
  float reflection_thickness;
  float reflection_distortion;
} AtlantisWaterSurfaceV2;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_water_surfaces_v2(AtlantisRuntime* rt,
                                                            const AtlantisWaterSurfaceV2* surfaces, uint32_t count);

/* Directional screen-space contact shadow descriptor (C ABI v1.25, Spec 0322 R4 / ADR 0356). */
typedef struct AtlantisContactShadowSettings {
  uint32_t struct_size;
  float strength;
  float length_meters;
  float thickness_meters;
  float distance_scale;
  uint32_t flags;
} AtlantisContactShadowSettings;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_contact_shadows(AtlantisRuntime* rt,
                                                          const AtlantisContactShadowSettings* settings);

/* Realistic water surface descriptor: ripple normals, flowmap, planar reflection, shore wetness & caustics (C ABI v1.27, Spec 0335). */
typedef struct AtlantisWaterSurfaceV3 {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float half_extents[2];
  float shallow_color[3];
  float shallow_depth_meters;
  float deep_color[3];
  float max_opacity;
  float foam_color[3];
  float foam_intensity;
  float depth_absorption;
  float foam_depth_meters;
  float foam_scale;
  float shore_wash_speed;
  float wave_scale;
  float wave_strength;
  float wave_speed;
  float vertex_wave_amplitude;
  float flow_direction[2];
  float refraction_strength;
  float fresnel_bias;
  float roughness;
  float sun_specular_strength;
  float time_seconds;
  float edge_fade_depth;
  int32_t sort_order;
  float reflection_strength;
  float reflection_max_distance;
  float reflection_thickness;
  float reflection_distortion;
  float normal_map_scale;
  float normal_map_strength;
  float normal_detail_scale;
  float normal_flow_speed;
  uint32_t normal_map_texture_handle;
  uint32_t flow_map_texture_handle;
  float flow_map_strength;
  float flow_cycle_speed;
  float flow_foam_boost;
  float planar_reflection_strength;
  float planar_reflection_distortion;
  float wetness_height_meters;
  float wetness_darkening;
  float wetness_roughness_cap;
  float caustics_strength;
  float caustics_scale;
} AtlantisWaterSurfaceV3;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_water_surfaces_v3(AtlantisRuntime* rt,
                                                            const AtlantisWaterSurfaceV3* surfaces, uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_register_water_texture_rgba8(AtlantisRuntime* rt, uint32_t width, uint32_t height,
                                                                   const uint8_t* rgba_pixels, uint32_t byte_count,
                                                                   uint32_t flags, uint32_t* out_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_release_water_texture(AtlantisRuntime* rt, uint32_t handle);

/* Live GI quality tier switching & query C ABI v1.28 hooks (Spec 0338 / ADR 0372 D2). */
ATLANTIS_CAPI_API int32_t atlantis_rt_set_gi_quality_tier(AtlantisRuntime* rt, uint32_t gi_quality_tier);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_gi_quality_tier(const AtlantisRuntime* rt, uint32_t* out_gi_quality_tier);

/* Spec 0339 / ADR 0373 (ABI v1.30): Deferred mesh-to-terrain base blending. */
typedef struct AtlantisTerrainBaseBlendV1 {
  uint32_t struct_size;
  float bounds_min_xz[2];
  float bounds_max_xz[2];
  float height_min_y;
  float height_max_y;
  float blend_height_meters;
  float blend_strength;
  float noise_scale;
  float contact_darkening;
  uint32_t width;
  uint32_t height;
  const uint8_t* height_mask_rgba8;
  const uint8_t* albedo_srgb_rgba8;
} AtlantisTerrainBaseBlendV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_terrain_base_blend(AtlantisRuntime* rt,
                                                             const AtlantisTerrainBaseBlendV1* config);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_terrain_base_blend(AtlantisRuntime* rt);

/* Per-entity runtime linear emissive RGB override feeding both G-buffer/Forward shading and incremental GI
   Surface Cache updates (C ABI v1.30, Spec 0340 R3 / ADR 0374 D3). Pass linear_rgb3_or_null = NULL to clear. */
ATLANTIS_CAPI_API int32_t atlantis_rt_set_entity_emissive(AtlantisRuntime* rt, const AtlantisGuid* entity_guid,
                                                          const float* linear_rgb3_or_null);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_emissive(const AtlantisRuntime* rt, const AtlantisGuid* entity_guid,
                                                          uint8_t* out_has_override, float* out_linear_rgb3);

/* Spec 0341 / ADR 0375 (ABI v1.31): GPU-instanced procedural multi-blade foliage scatter. */
typedef struct AtlantisFoliageSpeciesV1 {
  float width_meters;
  float height_min_meters;
  float height_max_meters;
  float fade_start_meters;
  float max_distance_meters;
  float wind_amplitude;
  float root_terrain_blend;
  float density_scale;
  float base_color_linear[3];
  float tip_color_linear[3];
  float roughness;
  uint32_t blade_style;
} AtlantisFoliageSpeciesV1;

typedef struct AtlantisFoliageFieldV1 {
  uint32_t struct_size;
  float bounds_min_xz[2];
  float bounds_max_xz[2];
  float height_min_y;
  float height_max_y;
  float grid_spacing_meters;
  uint32_t grid_half_cells;
  uint32_t max_instances;
  float global_density;
  float normal_up_bias;
  float root_ao;
  float wind_scale;
  uint32_t seed;
  uint32_t width;
  uint32_t height;
  uint32_t reserved;
  AtlantisFoliageSpeciesV1 species[4];
  const uint8_t* height_mask_rgba8;
  const uint8_t* density_rgba8;
  const uint8_t* ground_albedo_srgb_rgba8;
} AtlantisFoliageFieldV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_foliage_field(AtlantisRuntime* rt, const AtlantisFoliageFieldV1* config);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_foliage_field(AtlantisRuntime* rt);

/* Local rectangular Area Lights & pure GI Emissive Cards (C ABI v1.32, Spec 0342 R2-R3 / ADR 0376 D2-D3). */
#define ATLANTIS_AREA_LIGHT_MAX_COUNT 16u
#define ATLANTIS_AREA_LIGHT_FLAG_TWO_SIDED (1u << 0)
#define ATLANTIS_AREA_LIGHT_FLAG_AFFECT_DIRECT (1u << 1)
#define ATLANTIS_AREA_LIGHT_FLAG_AFFECT_GI (1u << 2)

typedef struct AtlantisAreaLight {
  uint32_t struct_size;
  uint32_t flags;
  float position[3];
  float range;
  float right[3];
  float half_width;
  float up[3];
  float half_height;
  float color[3];
  float intensity;
  int32_t priority;
  uint32_t reserved;
} AtlantisAreaLight;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_area_lights(AtlantisRuntime* rt, const AtlantisAreaLight* lights,
                                                      uint32_t count);

/* Spec 0343 / ADR 0377 (ABI v1.33): Filmic tone mapping, analytical color grading & fog sun in-scattering. */
typedef enum AtlantisToneMapOperator {
  ATLANTIS_TONEMAP_REINHARD = 0,
  ATLANTIS_TONEMAP_ACES_FITTED = 1,
  ATLANTIS_TONEMAP_AGX = 2,
} AtlantisToneMapOperator;

typedef struct AtlantisColorGradingV1 {
  uint32_t struct_size;
  uint32_t tone_map_operator; /* AtlantisToneMapOperator */
  float exposure_bias_ev;     /* [-8, +8], default 0.0 */
  float contrast;             /* [0.25, 2.5], default 1.0 */
  float saturation;           /* [0.0, 2.0], default 1.0 */
  float temperature;          /* [-1.0, 1.0], default 0.0 */
  float tint;                 /* [-1.0, 1.0], default 0.0 */
  float agx_punchy;           /* [0.0, 1.0], default 0.0 */
  float lift_rgb[3];          /* [-0.5, 0.5], default {0,0,0} */
  float fog_sun_inscatter;    /* [0.0, 4.0], default 0.0 */
  float gamma_rgb[3];         /* [0.25, 4.0], default {1,1,1} */
  uint32_t flags;             /* reserved = 0 */
  float gain_rgb[3];          /* [0.0, 4.0], default {1,1,1} */
  uint32_t reserved;          /* reserved = 0 */
} AtlantisColorGradingV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_color_grading(AtlantisRuntime* rt, const AtlantisColorGradingV1* settings);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_color_grading(AtlantisRuntime* rt);

/* Standalone 3D Physics World C ABI (v1.34, Spec 0344 R3 / ADR 0378 D3). */
typedef struct AtlantisPhysicsWorld AtlantisPhysicsWorld;

typedef enum AtlantisPhysicsMotionType {
  ATLANTIS_PHYSICS_MOTION_STATIC = 0,
  ATLANTIS_PHYSICS_MOTION_DYNAMIC = 1,
  ATLANTIS_PHYSICS_MOTION_KINEMATIC = 2
} AtlantisPhysicsMotionType;

typedef enum AtlantisPhysicsShapeKind {
  ATLANTIS_PHYSICS_SHAPE_BOX = 1,
  ATLANTIS_PHYSICS_SHAPE_SPHERE = 2,
  ATLANTIS_PHYSICS_SHAPE_CAPSULE = 3,
  ATLANTIS_PHYSICS_SHAPE_CONVEX_HULL = 4,
  ATLANTIS_PHYSICS_SHAPE_TRIANGLE_MESH = 5,
  ATLANTIS_PHYSICS_SHAPE_HEIGHT_FIELD = 6,
  ATLANTIS_PHYSICS_SHAPE_COMPOUND = 7
} AtlantisPhysicsShapeKind;

typedef enum AtlantisPhysicsMotionQuality {
  ATLANTIS_PHYSICS_QUALITY_DISCRETE = 0,
  ATLANTIS_PHYSICS_QUALITY_LINEAR_CAST = 1
} AtlantisPhysicsMotionQuality;

typedef enum AtlantisPhysicsCommandKind {
  ATLANTIS_PHYSICS_CMD_CREATE_BOX_BODY = 1,
  ATLANTIS_PHYSICS_CMD_DESTROY_BODY = 2,
  ATLANTIS_PHYSICS_CMD_SET_BODY_ENABLED = 3,
  ATLANTIS_PHYSICS_CMD_ADD_IMPULSE = 4,
  ATLANTIS_PHYSICS_CMD_TELEPORT = 5,
  ATLANTIS_PHYSICS_CMD_CREATE_BODY = 6,
  ATLANTIS_PHYSICS_CMD_ADD_FORCE = 7,
  ATLANTIS_PHYSICS_CMD_SET_VELOCITY = 8,
  ATLANTIS_PHYSICS_CMD_MOVE_KINEMATIC = 9
} AtlantisPhysicsCommandKind;

#define ATLANTIS_PHYSICS_CMD_V2_FLAG_ALLOW_SLEEP (1u << 0)
#define ATLANTIS_PHYSICS_CMD_V2_FLAG_ENABLED (1u << 1)
#define ATLANTIS_PHYSICS_CMD_V2_FLAG_CLEAR_VELOCITY (1u << 2)
#define ATLANTIS_PHYSICS_CMD_V2_FLAG_IS_TRIGGER (1u << 3)
#define ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_LINEAR_VELOCITY (1u << 4)
#define ATLANTIS_PHYSICS_CMD_V2_FLAG_SET_ANGULAR_VELOCITY (1u << 5)

#define ATLANTIS_PHYSICS_BODY_FLAG_IS_SLEEPING (1u << 0)
#define ATLANTIS_PHYSICS_BODY_FLAG_JUST_SLEPT (1u << 1)
#define ATLANTIS_PHYSICS_BODY_FLAG_TELEPORTED (1u << 2)

typedef struct AtlantisPhysicsBodyHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsBodyHandle;

typedef struct AtlantisPhysicsWorldConfigV1 {
  uint32_t struct_size;
  float gravity[3];
  uint32_t max_bodies;
  uint32_t max_body_pairs;
  uint32_t max_contact_constraints;
  uint32_t temp_allocator_bytes;
} AtlantisPhysicsWorldConfigV1;

typedef struct AtlantisPhysicsCommandV1 {
  uint32_t struct_size;
  uint32_t kind;
  AtlantisPhysicsBodyHandle handle;
  AtlantisGuid entity_guid;
  uint64_t entity_generation;
  uint8_t motion_type;
  uint8_t allow_sleep;
  uint8_t enabled;
  uint8_t clear_velocity;
  float mass;
  float position[3];
  float rotation[4];
  float half_extents[3];
  float scale[3];
  float linear_velocity[3];
  float angular_velocity[3];
  float impulse[3];
  float friction;
  float restitution;
  float linear_damping;
  float angular_damping;
  uint32_t reserved;
  uint32_t reserved2;
} AtlantisPhysicsCommandV1;

typedef struct AtlantisPhysicsBodyStateV1 {
  AtlantisPhysicsBodyHandle handle;
  AtlantisGuid entity_guid;
  uint64_t entity_generation;
  float position[3];
  float rotation[4];
  float linear_velocity[3];
  float angular_velocity[3];
  uint32_t flags;
  uint32_t reserved;
  uint32_t reserved2;
} AtlantisPhysicsBodyStateV1;

typedef struct AtlantisPhysicsWorldStatsV1 {
  uint32_t struct_size;
  uint32_t live_bodies;
  uint32_t active_dynamic_bodies;
  uint32_t max_bodies;
  uint32_t temp_allocator_bytes;
  uint32_t reserved;
  uint64_t step_count;
} AtlantisPhysicsWorldStatsV1;

ATLANTIS_CAPI_API uint8_t atlantis_physics_is_available(void);
ATLANTIS_CAPI_API int32_t atlantis_physics_world_create(const AtlantisPhysicsWorldConfigV1* config,
                                                        AtlantisPhysicsWorld** out_world);
ATLANTIS_CAPI_API void atlantis_physics_world_destroy(AtlantisPhysicsWorld* world);
ATLANTIS_CAPI_API int32_t atlantis_physics_apply_commands(AtlantisPhysicsWorld* world,
                                                          const AtlantisPhysicsCommandV1* commands,
                                                          uint32_t count,
                                                          AtlantisPhysicsBodyHandle* out_handles,
                                                          uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_step(AtlantisPhysicsWorld* world, float fixed_dt, uint64_t tick_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_read_changes(const AtlantisPhysicsWorld* world,
                                                        AtlantisPhysicsBodyStateV1* out_states,
                                                        uint32_t capacity,
                                                        uint32_t* out_count,
                                                        uint32_t* out_required);
ATLANTIS_CAPI_API int32_t atlantis_physics_world_get_stats(const AtlantisPhysicsWorld* world,
                                                           AtlantisPhysicsWorldStatsV1* out_stats);

/* Additive 3D Physics Gameplay Core C ABI (v1.35, Spec 0348 R5 / ADR 0382 D2). */
typedef enum AtlantisPhysicsQueryKind {
  ATLANTIS_PHYSICS_QUERY_RAYCAST = 1,
  ATLANTIS_PHYSICS_QUERY_OVERLAP_SPHERE = 2,
  ATLANTIS_PHYSICS_QUERY_OVERLAP_BOX = 3,
  ATLANTIS_PHYSICS_QUERY_OVERLAP_CAPSULE = 4,
  ATLANTIS_PHYSICS_QUERY_SHAPECAST_SPHERE = 5,
  ATLANTIS_PHYSICS_QUERY_SHAPECAST_BOX = 6,
  ATLANTIS_PHYSICS_QUERY_SHAPECAST_CAPSULE = 7
} AtlantisPhysicsQueryKind;

#define ATLANTIS_PHYSICS_QUERY_FLAG_INCLUDE_TRIGGERS (1u << 0)
#define ATLANTIS_PHYSICS_QUERY_FLAG_CLOSEST_ONLY (1u << 1)
#define ATLANTIS_PHYSICS_QUERY_FLAG_IGNORE_BACKFACES (1u << 2)
#define ATLANTIS_PHYSICS_QUERY_HIT_FLAG_IS_TRIGGER (1u << 0)

typedef enum AtlantisPhysicsEventKind {
  ATLANTIS_PHYSICS_EVENT_CONTACT_ENTER = 1,
  ATLANTIS_PHYSICS_EVENT_CONTACT_STAY = 2,
  ATLANTIS_PHYSICS_EVENT_CONTACT_EXIT = 3,
  ATLANTIS_PHYSICS_EVENT_TRIGGER_ENTER = 4,
  ATLANTIS_PHYSICS_EVENT_TRIGGER_STAY = 5,
  ATLANTIS_PHYSICS_EVENT_TRIGGER_EXIT = 6
} AtlantisPhysicsEventKind;

typedef struct AtlantisPhysicsCommandV2 {
  uint32_t struct_size;
  uint32_t kind;
  AtlantisPhysicsBodyHandle handle;
  AtlantisGuid entity_guid;
  uint64_t entity_generation;
  uint8_t motion_type;
  uint8_t shape_kind;
  uint8_t motion_quality;
  uint8_t flags;
  uint32_t layer_bits;
  uint32_t collision_mask;
  uint32_t tag_id;
  uint32_t collider_id;
  float mass;
  float gravity_factor;
  float friction;
  float restitution;
  float linear_damping;
  float angular_damping;
  float position[3];
  float rotation[4];
  float shape_params[3];
  float scale[3];
  float linear_velocity[3];
  float angular_velocity[3];
  float vector_param[3];
  uint32_t reserved;
} AtlantisPhysicsCommandV2;

typedef struct AtlantisPhysicsQueryV1 {
  uint32_t struct_size;
  uint32_t kind;
  uint32_t layer_mask;
  uint32_t flags;
  uint32_t max_hits;
  float max_distance;
  AtlantisPhysicsBodyHandle ignore_body;
  AtlantisGuid ignore_entity_guid;
  uint64_t ignore_entity_generation;
  float origin[3];
  float direction[3];
  float rotation[4];
  float shape_params[3];
  uint32_t reserved;
} AtlantisPhysicsQueryV1;

typedef struct AtlantisPhysicsQueryHitV1 {
  uint32_t query_index;
  uint32_t flags;
  AtlantisPhysicsBodyHandle body;
  AtlantisGuid entity_guid;
  uint64_t entity_generation;
  uint32_t collider_id;
  uint32_t tag_id;
  uint32_t sub_shape_id;
  float distance;
  float point[3];
  float normal[3];
} AtlantisPhysicsQueryHitV1;

typedef struct AtlantisPhysicsQueryRangeV1 {
  uint32_t offset;
  uint32_t count;
} AtlantisPhysicsQueryRangeV1;

typedef struct AtlantisPhysicsEventV1 {
  uint32_t kind;
  uint32_t flags;
  AtlantisPhysicsBodyHandle body_a;
  AtlantisPhysicsBodyHandle body_b;
  AtlantisGuid entity_a_guid;
  uint64_t entity_a_generation;
  AtlantisGuid entity_b_guid;
  uint64_t entity_b_generation;
  uint32_t tag_id_a;
  uint32_t tag_id_b;
  uint32_t collider_id_a;
  uint32_t collider_id_b;
  float contact_point[3];
  float contact_normal[3];
  float penetration_depth;
  float normal_impulse;
} AtlantisPhysicsEventV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_apply_commands_v2(AtlantisPhysicsWorld* world,
                                                             const AtlantisPhysicsCommandV2* commands,
                                                             uint32_t count,
                                                             AtlantisPhysicsBodyHandle* out_handles,
                                                             uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_query_batch(const AtlantisPhysicsWorld* world,
                                                       const AtlantisPhysicsQueryV1* queries,
                                                       uint32_t query_count,
                                                       AtlantisPhysicsQueryHitV1* out_hits,
                                                       uint32_t hit_capacity,
                                                       AtlantisPhysicsQueryRangeV1* out_ranges,
                                                       uint32_t* out_hit_count,
                                                       uint32_t* out_required_hits);
ATLANTIS_CAPI_API int32_t atlantis_physics_read_events(const AtlantisPhysicsWorld* world,
                                                       AtlantisPhysicsEventV1* out_events,
                                                       uint32_t capacity,
                                                       uint32_t* out_count,
                                                       uint32_t* out_required);

/* Additive Froxel Volumetric Fog & Light Beams C ABI (v1.36, Spec 0349 R3 / ADR 0383 D4). */
typedef struct AtlantisVolumetricFogV1 {
  uint32_t struct_size;
  uint32_t enabled;                     /* 0 = off (zero GPU passes / zero VRAM), 1 = active */
  float density;                        /* extinction sigma_t in 1/m, [0.0, 2.0], default 0.0 */
  float anisotropy;                     /* Henyey-Greenstein g, [-0.9, 0.9], default 0.65 */
  float albedo_rgb[3];                  /* single-scattering albedo, [0.0, 1.0], default {0.9,0.92,0.96} */
  float extinction_scale;               /* [0.1, 4.0], default 1.0 */
  float height_base;                    /* world Y base meters, finite, default 0.0 */
  float height_falloff;                 /* [0.0, 4.0] 1/m (0 = uniform height), default 0.15 */
  float max_distance;                   /* Froxel far plane meters, [8.0, 256.0], default 64.0 */
  float gi_contribution;                /* WorldProbe GI coupling scale, [0.0, 4.0], default 1.0 */
  float sun_scattering_scale;           /* Directional sun god-ray scale, [0.0, 8.0], default 1.0 */
  float local_light_scattering_scale;   /* Point/Spot/Area beam scale, [0.0, 8.0], default 1.0 */
  float temporal_blend;                 /* Temporal reprojection factor, [0.0, 0.95], default 0.85 */
  float affect_sky;                     /* Sky background scattering mix, [0.0, 1.0], default 1.0 */
  float ambient_emission_rgb[3];        /* Optional constant fog emission, [0.0, 10.0], default {0,0,0} */
  uint32_t flags;                       /* reserved = 0 */
} AtlantisVolumetricFogV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_volumetric_fog(AtlantisRuntime* rt,
                                                         const AtlantisVolumetricFogV1* settings);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_volumetric_fog(AtlantisRuntime* rt);

/* Additive 3D Physics P2 Complex Shapes, Offline Cooking & Debug Lines C ABI (v1.37, Spec 0350 R4 / ADR 0384 D4). */
#define ATLANTIS_PHYSICS_DEBUG_FLAG_SOLID_BODIES (1u << 0)
#define ATLANTIS_PHYSICS_DEBUG_FLAG_TRIGGERS (1u << 1)
#define ATLANTIS_PHYSICS_DEBUG_FLAG_SLEEPING (1u << 2)
#define ATLANTIS_PHYSICS_DEBUG_FLAG_CENTER_OF_MASS (1u << 3)

typedef struct AtlantisPhysicsShapeHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsShapeHandle;

typedef struct AtlantisPhysicsSubShapeDescV1 {
  uint32_t struct_size;
  uint32_t shape_kind;
  uint32_t sub_collider_id;
  uint32_t cooked_blob_size;
  const uint8_t* cooked_blob;
  float local_position[3];
  float local_rotation[4];
  float local_scale[3];
  float shape_params[3];
  uint32_t reserved;
} AtlantisPhysicsSubShapeDescV1;

typedef struct AtlantisPhysicsShapeCookDescV1 {
  uint32_t struct_size;
  uint32_t shape_kind;
  uint32_t vertex_float_count;
  uint32_t index_count;
  uint32_t height_sample_count;
  uint32_t height_block_size;
  uint32_t compound_child_count;
  uint32_t reserved;
  const float* vertices_xyz;
  const uint32_t* indices;
  const float* height_samples;
  const AtlantisPhysicsSubShapeDescV1* compound_children;
  float height_offset[3];
  float height_scale[3];
  float convex_hull_max_error;
  float simplify_target_ratio;
  uint8_t source_content_sha256[32];
  uint8_t config_sha256[32];
} AtlantisPhysicsShapeCookDescV1;

typedef struct AtlantisPhysicsCommandV3 {
  uint32_t struct_size;
  uint32_t kind;
  AtlantisPhysicsBodyHandle handle;
  AtlantisGuid entity_guid;
  uint64_t entity_generation;
  AtlantisPhysicsShapeHandle shape_handle;
  uint8_t motion_type;
  uint8_t shape_kind;
  uint8_t motion_quality;
  uint8_t flags;
  uint32_t layer_bits;
  uint32_t collision_mask;
  uint32_t tag_id;
  uint32_t collider_id;
  float mass;
  float gravity_factor;
  float friction;
  float restitution;
  float linear_damping;
  float angular_damping;
  float position[3];
  float rotation[4];
  float local_center[3];
  float shape_params[3];
  float scale[3];
  float linear_velocity[3];
  float angular_velocity[3];
  float vector_param[3];
  uint32_t reserved;
  uint32_t reserved2;
} AtlantisPhysicsCommandV3;

typedef struct AtlantisPhysicsDebugDrawOptionsV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint32_t max_segments;
  uint32_t reserved;
} AtlantisPhysicsDebugDrawOptionsV1;

typedef struct AtlantisDebugLineV1 {
  float a[3];
  float b[3];
  float color[4];
} AtlantisDebugLineV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_cook_shape(const AtlantisPhysicsShapeCookDescV1* desc,
                                                      uint8_t* out_blob,
                                                      uint32_t capacity,
                                                      uint32_t* out_size,
                                                      uint32_t* out_required);
ATLANTIS_CAPI_API int32_t atlantis_physics_shape_create_from_blob(AtlantisPhysicsWorld* world,
                                                                  const uint8_t* blob,
                                                                  uint32_t blob_size,
                                                                  AtlantisPhysicsShapeHandle* out_shape);
ATLANTIS_CAPI_API int32_t atlantis_physics_shape_destroy(AtlantisPhysicsWorld* world,
                                                         AtlantisPhysicsShapeHandle shape);
ATLANTIS_CAPI_API int32_t atlantis_physics_apply_commands_v3(AtlantisPhysicsWorld* world,
                                                             const AtlantisPhysicsCommandV3* commands,
                                                             uint32_t count,
                                                             AtlantisPhysicsBodyHandle* out_handles,
                                                             uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_extract_debug_lines(const AtlantisPhysicsWorld* world,
                                                               const AtlantisPhysicsDebugDrawOptionsV1* options,
                                                               AtlantisDebugLineV1* out_lines,
                                                               uint32_t capacity,
                                                               uint32_t* out_count,
                                                               uint32_t* out_required);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_debug_lines(AtlantisRuntime* rt,
                                                      const AtlantisDebugLineV1* lines,
                                                      uint32_t count);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_parent(const AtlantisRuntime* rt,
                                                        const AtlantisGuid* guid,
                                                        uint8_t* out_has_parent,
                                                        AtlantisGuid* out_parent_guid);

/* Deferred PBR G-Buffer Decals C ABI (v1.38, Spec 0352 R4 / ADR 0386). */
typedef enum AtlantisDecalColorSpace {
  ATLANTIS_DECAL_COLOR_SPACE_SRGB = 0,
  ATLANTIS_DECAL_COLOR_SPACE_LINEAR = 1
} AtlantisDecalColorSpace;

#define ATLANTIS_DECAL_RECEIVER_TERRAIN (1u << 0)
#define ATLANTIS_DECAL_RECEIVER_GEOMETRY (1u << 1)
#define ATLANTIS_DECAL_RECEIVER_FOLIAGE (1u << 2)
#define ATLANTIS_DECAL_RECEIVER_DEFAULT (ATLANTIS_DECAL_RECEIVER_TERRAIN | ATLANTIS_DECAL_RECEIVER_GEOMETRY)

typedef struct AtlantisPbrDecalV1 {
  uint32_t struct_size;
  float position[3];
  float euler_radians[3];
  float half_extents[3];
  float base_color[4];
  float shape_params[3];
  float normal_fade_min;
  float vertical_fade;
  float uv_scale[2];
  float roughness;
  float metallic;
  float ao_strength;
  float normal_strength;
  float albedo_weight;
  float normal_weight;
  float pbr_weight;
  uint32_t shape;
  uint32_t receiver_mask;
  uint32_t albedo_texture;
  uint32_t normal_texture;
  uint32_t arm_texture;
  int32_t sort_order;
} AtlantisPbrDecalV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_decal_upload_texture_rgba8_ex(AtlantisRuntime* rt, uint32_t width,
                                                                    uint32_t height, const uint8_t* rgba_pixels,
                                                                    uint32_t byte_count, uint32_t filter,
                                                                    uint32_t color_space, uint32_t* out_handle);
ATLANTIS_CAPI_API int32_t atlantis_rt_set_pbr_decals(AtlantisRuntime* rt, const AtlantisPbrDecalV1* decals,
                                                     uint32_t count);

/* Additive 3D Physics P3 Character Controller C ABI (v1.39, Spec 0354 R2 / ADR 0388 D3). */
#define ATLANTIS_PHYSICS_CHAR_GROUND_ON_GROUND 0u
#define ATLANTIS_PHYSICS_CHAR_GROUND_ON_STEEP_GROUND 1u
#define ATLANTIS_PHYSICS_CHAR_GROUND_NOT_SUPPORTED 2u
#define ATLANTIS_PHYSICS_CHAR_GROUND_IN_AIR 3u

#define ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_ENABLE_INNER_BODY (1u << 0)
#define ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_ENHANCED_INTERNAL_EDGE (1u << 1)
#define ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_INHERIT_GROUND_VELOCITY (1u << 2)
#define ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_PUSH_DYNAMIC_BODIES (1u << 3)
#define ATLANTIS_PHYSICS_CHAR_CREATE_FLAG_SYNC_TRANSFORM_TO_WORLD (1u << 4)

#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_JUMP_PRESSED (1u << 0)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_JUMP_HELD (1u << 1)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_USE_ROOT_MOTION (1u << 2)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_ROOT_MOTION_INCLUDE_Y (1u << 3)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_APPLY_ROTATION (1u << 4)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_DISABLE_STEP_UP (1u << 5)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_DISABLE_STICK_TO_FLOOR (1u << 6)
#define ATLANTIS_PHYSICS_CHAR_CTRL_FLAG_OVERRIDE_VERTICAL_VELOCITY (1u << 7)

#define ATLANTIS_PHYSICS_CHAR_TP_FLAG_CLEAR_VELOCITY (1u << 0)
#define ATLANTIS_PHYSICS_CHAR_TP_FLAG_APPLY_ROTATION (1u << 1)
#define ATLANTIS_PHYSICS_CHAR_TP_FLAG_RESET_TIMERS (1u << 2)

#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_STEPPED_UP (1u << 0)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_STUCK_TO_FLOOR (1u << 1)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_HIT_WALL (1u << 2)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_HIT_CEILING (1u << 3)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_JUMPED (1u << 4)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_TELEPORTED (1u << 5)
#define ATLANTIS_PHYSICS_CHAR_STATE_FLAG_MAX_HITS_EXCEEDED (1u << 6)

typedef struct AtlantisPhysicsCharacterHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsCharacterHandle;

typedef struct AtlantisPhysicsCharacterCreateDescV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint64_t entity_generation;
  AtlantisGuid entity;
  float position[3];
  float radius;
  float rotation[4];
  float height;
  float mass;
  float max_strength;
  float max_slope_radians;
  float max_step_height;
  float stick_to_floor_step_down;
  float character_padding;
  float predictive_contact_distance;
  float penetration_recovery_speed;
  uint32_t layer_bits;
  uint32_t collision_mask;
  uint32_t tag_id;
  uint32_t collider_id;
  uint32_t reserved;
} AtlantisPhysicsCharacterCreateDescV1;

typedef struct AtlantisPhysicsCharacterControlV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsCharacterHandle character;
  float desired_velocity[3];
  float gravity_factor;
  float root_motion_delta[3];
  float air_control;
  float facing_rotation[4];
  float jump_speed;
  float coyote_time;
  float jump_buffer_time;
  uint32_t reserved;
} AtlantisPhysicsCharacterControlV1;

typedef struct AtlantisPhysicsCharacterTeleportV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsCharacterHandle character;
  float position[3];
  float linear_velocity[3];
  float rotation[4];
} AtlantisPhysicsCharacterTeleportV1;

typedef struct AtlantisPhysicsCharacterStateV1 {
  uint32_t struct_size;
  uint32_t ground_state;
  uint64_t entity_generation;
  uint64_t ground_entity_generation;
  AtlantisGuid entity;
  AtlantisGuid ground_entity;
  AtlantisPhysicsCharacterHandle character;
  AtlantisPhysicsBodyHandle inner_body;
  AtlantisPhysicsBodyHandle ground_body;
  float position[3];
  uint32_t flags;
  float rotation[4];
  float linear_velocity[3];
  uint32_t reserved0;
  float actual_displacement[3];
  uint32_t reserved1;
  float ground_position[3];
  uint32_t reserved2;
  float ground_normal[3];
  uint32_t reserved3;
  float ground_velocity[3];
  uint32_t reserved4;
} AtlantisPhysicsCharacterStateV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_character_create(AtlantisPhysicsWorld* world,
                                                            const AtlantisPhysicsCharacterCreateDescV1* desc,
                                                            AtlantisPhysicsCharacterHandle* out_character);
ATLANTIS_CAPI_API int32_t atlantis_physics_character_destroy(AtlantisPhysicsWorld* world,
                                                             AtlantisPhysicsCharacterHandle character);
ATLANTIS_CAPI_API int32_t atlantis_physics_character_set_controls(AtlantisPhysicsWorld* world,
                                                                  const AtlantisPhysicsCharacterControlV1* controls,
                                                                  uint32_t count,
                                                                  uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_character_teleport(AtlantisPhysicsWorld* world,
                                                              const AtlantisPhysicsCharacterTeleportV1* teleport);
ATLANTIS_CAPI_API int32_t atlantis_physics_character_read_states(const AtlantisPhysicsWorld* world,
                                                                 AtlantisPhysicsCharacterStateV1* out_states,
                                                                 uint32_t capacity,
                                                                 uint32_t* out_count,
                                                                 uint32_t* out_required);

/* Procedural physical sky atmosphere & lockstep drifting cloud shadows C ABI (v1.40, Spec 0356 R3 / ADR 0390). */
#define ATLANTIS_SKY_ATMOSPHERE_FLAG_ENABLED (1u << 0)
#define ATLANTIS_SKY_ATMOSPHERE_FLAG_DRIVE_AMBIENT_SH (1u << 1)

typedef struct AtlantisSkyAtmosphereV1 {
  uint32_t struct_size;
  uint32_t flags;
  float turbidity;
  float rayleigh_scale;
  float mie_scale;
  float mie_g;
  float sun_disk_intensity;
  float sun_disk_angular_radius_deg;
  float exposure;
  float zenith_tint[3];
  float ground_horizon_blend;
  float horizon_tint[3];
  float cloud_layer_opacity;
  float ground_albedo[3];
  float cloud_silver_lining;
  float cloud_coverage;
  float cloud_shadow_strength;
  float cloud_scale_meters;
  float cloud_sharpness;
  float cloud_altitude_meters;
  float cloud_wind_offset_xz[2];
} AtlantisSkyAtmosphereV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_sky_atmosphere(AtlantisRuntime* rt,
                                                         const AtlantisSkyAtmosphereV1* settings);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_sky_atmosphere(AtlantisRuntime* rt);

/* Unified GI visual debug views & read-only telemetry snapshot (C ABI v1.41, Spec 0358 R3 / ADR 0392 D2). */
typedef enum AtlantisGiDebugView {
  ATLANTIS_GI_DEBUG_VIEW_OFF = 0,
  ATLANTIS_GI_DEBUG_VIEW_DIFFUSE_GI_ONLY = 1,
  ATLANTIS_GI_DEBUG_VIEW_WORLD_WEIGHT = 2,
  ATLANTIS_GI_DEBUG_VIEW_SURFEL_WEIGHT = 3,
  ATLANTIS_GI_DEBUG_VIEW_SURFEL_GI_ONLY = 4,
  ATLANTIS_GI_DEBUG_VIEW_CASCADE_COVERAGE = 5,
  ATLANTIS_GI_DEBUG_VIEW_FAR_FIELD_SKY_VIS = 6,
  ATLANTIS_GI_DEBUG_VIEW_SURFEL_BENT_AO = 7,
  ATLANTIS_GI_DEBUG_VIEW_SPECULAR_GI_ONLY = 8,
  ATLANTIS_GI_DEBUG_VIEW_SPECULAR_WEIGHT = 9,
  ATLANTIS_GI_DEBUG_VIEW_SPECULAR_HIT_SOURCE = 10
} AtlantisGiDebugView;

#define ATLANTIS_GI_STAT_FLAG_SURFACE_CACHE (1u << 0)
#define ATLANTIS_GI_STAT_FLAG_FAR_CASCADE (1u << 1)
#define ATLANTIS_GI_STAT_FLAG_FAR_FIELD (1u << 2)
#define ATLANTIS_GI_STAT_FLAG_SURFEL (1u << 3)
#define ATLANTIS_GI_STAT_FLAG_SPECULAR_GI (1u << 4)
#define ATLANTIS_GI_STAT_FLAG_FORWARD_PROBE (1u << 5)

typedef struct AtlantisGiStatsV1 {
  uint32_t struct_size;
  uint32_t render_path;            /* 0 = Forward, 1 = Deferred */
  uint32_t gi_quality_tier;        /* AtlantisGiQualityTier */
  uint32_t diffuse_gi_mode;        /* AtlantisDiffuseGiMode */
  uint32_t specular_gi_mode;       /* AtlantisSpecularGiMode */
  uint32_t debug_view;             /* AtlantisGiDebugView */
  uint32_t active_flags;           /* ATLANTIS_GI_STAT_FLAG_* bitmask */
  uint32_t near_roma_resolution;
  uint64_t diffuse_gi_vram_bytes;
  uint64_t specular_gi_vram_bytes;
  uint32_t near_surface_records;
  uint32_t far_surface_records;
  uint32_t far_field_dim_x;
  uint32_t far_field_dim_z;
  uint32_t far_field_slots;
  uint32_t surfel_capacity;
  uint32_t area_light_count;
  uint32_t reserved;
} AtlantisGiStatsV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_gi_debug_view(AtlantisRuntime* rt, uint32_t debug_view);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_gi_debug_view(const AtlantisRuntime* rt, uint32_t* out_debug_view);
ATLANTIS_CAPI_API int32_t atlantis_rt_get_gi_stats(const AtlantisRuntime* rt, AtlantisGiStatsV1* out_stats);

/* Additive 3D Physics P4-A Two-Body Joint & Constraint C ABI (v1.42, Spec 0356 R2 / ADR 0390 D3). */
#define ATLANTIS_PHYSICS_DEBUG_FLAG_JOINTS (1u << 4)

#define ATLANTIS_PHYSICS_JOINT_KIND_FIXED 1u
#define ATLANTIS_PHYSICS_JOINT_KIND_HINGE 2u
#define ATLANTIS_PHYSICS_JOINT_KIND_DISTANCE 3u
#define ATLANTIS_PHYSICS_JOINT_KIND_SIX_DOF 4u

#define ATLANTIS_PHYSICS_JOINT_SPACE_LOCAL_TO_ENTITY 0u
#define ATLANTIS_PHYSICS_JOINT_SPACE_WORLD 1u

#define ATLANTIS_PHYSICS_SPRING_MODE_FREQUENCY_DAMPING 0u
#define ATLANTIS_PHYSICS_SPRING_MODE_STIFFNESS_DAMPING 1u
#define ATLANTIS_PHYSICS_SPRING_MODE_MASS_NORMALIZED 2u

#define ATLANTIS_PHYSICS_MOTOR_OFF 0u
#define ATLANTIS_PHYSICS_MOTOR_VELOCITY 1u
#define ATLANTIS_PHYSICS_MOTOR_POSITION 2u
#define ATLANTIS_PHYSICS_MOTOR_POSITION_AND_VELOCITY 3u

#define ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_ENABLED (1u << 0)
#define ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_DISABLE_CONNECTED_COLLISION (1u << 1)
#define ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_AUTO_DETECT_ANCHOR (1u << 2)
#define ATLANTIS_PHYSICS_JOINT_CREATE_FLAG_SWING_PYRAMID (1u << 3)

#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_ENABLED (1u << 0)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_ENABLED_VALUE (1u << 1)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_MOTOR (1u << 2)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_LIMITS (1u << 3)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_SPRING (1u << 4)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_SET_FRICTION (1u << 5)
#define ATLANTIS_PHYSICS_JOINT_CTRL_FLAG_WAKE_BODIES (1u << 6)

#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_ENABLED (1u << 0)
#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_BROKEN (1u << 1)
#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_JUST_BROKE (1u << 2)
#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_MOTOR_ACTIVE (1u << 3)
#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_AT_MIN_LIMIT (1u << 4)
#define ATLANTIS_PHYSICS_JOINT_STATE_FLAG_AT_MAX_LIMIT (1u << 5)

typedef struct AtlantisPhysicsJointHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsJointHandle;

typedef struct AtlantisPhysicsJointCreateDescV1 {
  uint32_t struct_size;
  uint32_t kind;
  uint32_t space;
  uint32_t flags;
  AtlantisPhysicsBodyHandle body_a;
  AtlantisPhysicsBodyHandle body_b;
  float anchor_a[3];
  uint32_t tag_id;
  float anchor_b[3];
  uint32_t spring_mode;
  float axis_a[3];
  float motor_frequency;
  float normal_a[3];
  float motor_damping;
  float axis_b[3];
  float motor_max_force;
  float normal_b[3];
  float motor_max_torque;
  float limits_min[6];
  float limits_max[6];
  float spring_frequency[3];
  float break_force;
  float spring_damping[3];
  float break_torque;
  float max_friction[6];
  uint8_t velocity_steps_override;
  uint8_t position_steps_override;
  uint8_t reserved[2];
  uint32_t reserved2;
} AtlantisPhysicsJointCreateDescV1;

typedef struct AtlantisPhysicsJointControlV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsJointHandle joint;
  uint8_t motor_states[6];
  uint8_t spring_mode;
  uint8_t reserved0;
  float target_linear_velocity[3];
  float target_angular_scalar;
  float target_position[3];
  float max_friction_scalar;
  float target_angular_velocity[3];
  float spring_frequency;
  float target_orientation[4];
  float limit_min;
  float limit_max;
  float spring_damping;
  float motor_max_torque_or_force;
} AtlantisPhysicsJointControlV1;

typedef struct AtlantisPhysicsJointStateV1 {
  uint32_t struct_size;
  uint32_t kind;
  uint32_t flags;
  uint32_t tag_id;
  AtlantisPhysicsJointHandle joint;
  AtlantisPhysicsBodyHandle body_a;
  AtlantisPhysicsBodyHandle body_b;
  AtlantisGuid entity_a;
  AtlantisGuid entity_b;
  uint64_t entity_a_generation;
  uint64_t entity_b_generation;
  float current_angle;
  float current_distance;
  float applied_force;
  float applied_torque;
} AtlantisPhysicsJointStateV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_joint_create(AtlantisPhysicsWorld* world,
                                                        const AtlantisPhysicsJointCreateDescV1* desc,
                                                        AtlantisPhysicsJointHandle* out_joint);
ATLANTIS_CAPI_API int32_t atlantis_physics_joint_destroy(AtlantisPhysicsWorld* world,
                                                         AtlantisPhysicsJointHandle joint);
ATLANTIS_CAPI_API int32_t atlantis_physics_joint_set_controls(AtlantisPhysicsWorld* world,
                                                              const AtlantisPhysicsJointControlV1* controls,
                                                              uint32_t count,
                                                              uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_joint_read_states(const AtlantisPhysicsWorld* world,
                                                             AtlantisPhysicsJointStateV1* out_states,
                                                             uint32_t capacity,
                                                             uint32_t* out_count,
                                                             uint32_t* out_required);

/* Additive 3D Physics P4-B Articulated Ragdoll & Wheeled Vehicle C ABI (v1.43, Spec 0359 R1-R3 / ADR 0393). */
#define ATLANTIS_PHYSICS_DEBUG_FLAG_VEHICLES (1u << 5)

#define ATLANTIS_PHYSICS_RAGDOLL_MAX_PARTS 64u
#define ATLANTIS_PHYSICS_RAGDOLL_JOINT_NONE 0u
#define ATLANTIS_PHYSICS_RAGDOLL_JOINT_FIXED 1u
#define ATLANTIS_PHYSICS_RAGDOLL_JOINT_HINGE 2u
#define ATLANTIS_PHYSICS_RAGDOLL_JOINT_SWING_TWIST 3u

#define ATLANTIS_PHYSICS_RAGDOLL_MODE_DISABLED 0u
#define ATLANTIS_PHYSICS_RAGDOLL_MODE_KINEMATIC 1u
#define ATLANTIS_PHYSICS_RAGDOLL_MODE_POWERED 2u
#define ATLANTIS_PHYSICS_RAGDOLL_MODE_DYNAMIC 3u

#define ATLANTIS_PHYSICS_RAGDOLL_CREATE_FLAG_DISABLE_PARENT_CHILD_COLLISION (1u << 0)
#define ATLANTIS_PHYSICS_RAGDOLL_CREATE_FLAG_DISABLE_ALL_SELF_COLLISION (1u << 1)
#define ATLANTIS_PHYSICS_RAGDOLL_CREATE_FLAG_STABILIZE (1u << 2)

#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_SET_MODE (1u << 0)
#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_SET_POSE (1u << 1)
#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_DRIVE_KINEMATICS (1u << 2)
#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_DRIVE_MOTORS (1u << 3)
#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_RESET_WARM_START (1u << 4)
#define ATLANTIS_PHYSICS_RAGDOLL_CTRL_FLAG_WAKE_BODIES (1u << 5)

#define ATLANTIS_PHYSICS_VEHICLE_MAX_WHEELS 16u
#define ATLANTIS_PHYSICS_VEHICLE_MAX_DIFFERENTIALS 4u
#define ATLANTIS_PHYSICS_VEHICLE_MAX_ANTI_ROLL_BARS 4u

#define ATLANTIS_PHYSICS_VEHICLE_TESTER_RAY 0u
#define ATLANTIS_PHYSICS_VEHICLE_TESTER_CAST_SPHERE 1u
#define ATLANTIS_PHYSICS_VEHICLE_TESTER_CAST_CYLINDER 2u

#define ATLANTIS_PHYSICS_VEHICLE_TRANSMISSION_AUTO 0u
#define ATLANTIS_PHYSICS_VEHICLE_TRANSMISSION_MANUAL 1u

#define ATLANTIS_PHYSICS_VEHICLE_CREATE_FLAG_ENABLED (1u << 0)
#define ATLANTIS_PHYSICS_VEHICLE_CREATE_FLAG_ENABLE_SUSPENSION_FORCE_POINT (1u << 1)

#define ATLANTIS_PHYSICS_VEHICLE_CTRL_FLAG_SET_DRIVER_INPUT (1u << 0)
#define ATLANTIS_PHYSICS_VEHICLE_CTRL_FLAG_SET_MANUAL_GEAR (1u << 1)
#define ATLANTIS_PHYSICS_VEHICLE_CTRL_FLAG_WAKE_BODY (1u << 2)

#define ATLANTIS_PHYSICS_VEHICLE_STATE_FLAG_ANY_WHEEL_GROUNDED (1u << 0)
#define ATLANTIS_PHYSICS_VEHICLE_STATE_FLAG_ALL_WHEELS_GROUNDED (1u << 1)
#define ATLANTIS_PHYSICS_VEHICLE_STATE_FLAG_ACTIVE (1u << 2)

#define ATLANTIS_PHYSICS_WHEEL_STATE_FLAG_HAS_CONTACT (1u << 0)
#define ATLANTIS_PHYSICS_WHEEL_STATE_FLAG_HIT_HARD_POINT (1u << 1)

typedef struct AtlantisPhysicsRagdollHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsRagdollHandle;

typedef struct AtlantisPhysicsRagdollPartDescV1 {
  uint32_t struct_size;
  int32_t parent_index;
  uint64_t entity_generation;
  AtlantisGuid entity;
  uint32_t joint_kind;
  uint32_t shape_kind;
  float position[3];
  float mass;
  float rotation[4];
  float shape_params[3];
  float friction;
  float joint_position[3];
  float restitution;
  float joint_twist_axis[3];
  float linear_damping;
  float joint_plane_axis[3];
  float angular_damping;
  float normal_half_cone_radians;
  float plane_half_cone_radians;
  float twist_min_radians;
  float twist_max_radians;
  float motor_frequency;
  float motor_damping;
  float motor_max_torque;
  uint32_t layer_bits;
  uint32_t collision_mask;
  uint32_t reserved;
} AtlantisPhysicsRagdollPartDescV1;

typedef struct AtlantisPhysicsRagdollCreateDescV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint32_t initial_mode;
  uint32_t tag_id;
  uint32_t part_count;
  uint32_t reserved;
  const AtlantisPhysicsRagdollPartDescV1* parts;
} AtlantisPhysicsRagdollCreateDescV1;

typedef struct AtlantisPhysicsRagdollPartPoseV1 {
  float position[3];
  uint32_t reserved;
  float rotation[4];
} AtlantisPhysicsRagdollPartPoseV1;

typedef struct AtlantisPhysicsRagdollControlV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsRagdollHandle ragdoll;
  uint32_t mode;
  float drive_delta_time;
  uint32_t target_pose_count;
  uint32_t reserved;
  const AtlantisPhysicsRagdollPartPoseV1* target_poses;
} AtlantisPhysicsRagdollControlV1;

typedef struct AtlantisPhysicsRagdollPartStateV1 {
  uint32_t struct_size;
  uint32_t part_index;
  uint64_t entity_generation;
  AtlantisPhysicsRagdollHandle ragdoll;
  AtlantisGuid entity;
  float position[3];
  uint32_t flags;
  float rotation[4];
  float linear_velocity[3];
  uint32_t reserved0;
  float angular_velocity[3];
  uint32_t reserved1;
} AtlantisPhysicsRagdollPartStateV1;

typedef struct AtlantisPhysicsVehicleHandle {
  uint32_t world_id;
  uint32_t slot;
  uint32_t generation;
  uint32_t reserved;
} AtlantisPhysicsVehicleHandle;

typedef struct AtlantisPhysicsVehicleWheelDescV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint64_t visual_entity_generation;
  AtlantisGuid visual_entity;
  float position[3];
  float suspension_min_length;
  float suspension_force_point[3];
  float suspension_max_length;
  float suspension_direction[3];
  float suspension_preload_length;
  float steering_axis[3];
  float suspension_frequency;
  float wheel_up[3];
  float suspension_damping;
  float wheel_forward[3];
  float radius;
  float width;
  float inertia;
  float angular_damping;
  float max_steer_angle_radians;
  float max_brake_torque;
  float max_hand_brake_torque;
  float longitudinal_friction_scale;
  float lateral_friction_scale;
} AtlantisPhysicsVehicleWheelDescV1;

typedef struct AtlantisPhysicsVehicleDifferentialDescV1 {
  int32_t left_wheel;
  int32_t right_wheel;
  float differential_ratio;
  float left_right_split;
  float limited_slip_ratio;
  float engine_torque_ratio;
} AtlantisPhysicsVehicleDifferentialDescV1;

typedef struct AtlantisPhysicsVehicleAntiRollBarDescV1 {
  int32_t left_wheel;
  int32_t right_wheel;
  float stiffness;
} AtlantisPhysicsVehicleAntiRollBarDescV1;

typedef struct AtlantisPhysicsVehicleCreateDescV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsBodyHandle chassis_body;
  uint32_t tag_id;
  uint32_t collision_tester_kind;
  uint32_t wheel_collision_mask;
  uint32_t transmission_mode;
  float up[3];
  float max_pitch_roll_angle_radians;
  float forward[3];
  float collision_tester_radius;
  float engine_max_torque;
  float engine_min_rpm;
  float engine_max_rpm;
  float engine_inertia;
  float engine_angular_damping;
  float shift_up_rpm;
  float shift_down_rpm;
  float clutch_strength;
  float switch_time;
  float differential_limited_slip_ratio;
  uint32_t differential_count;
  uint32_t anti_roll_bar_count;
  AtlantisPhysicsVehicleDifferentialDescV1 differentials[4];
  AtlantisPhysicsVehicleAntiRollBarDescV1 anti_roll_bars[4];
  uint32_t wheel_count;
  uint32_t reserved;
  const AtlantisPhysicsVehicleWheelDescV1* wheels;
} AtlantisPhysicsVehicleCreateDescV1;

typedef struct AtlantisPhysicsVehicleControlV1 {
  uint32_t struct_size;
  uint32_t flags;
  AtlantisPhysicsVehicleHandle vehicle;
  float forward;
  float right;
  float brake;
  float hand_brake;
  int32_t manual_gear;
  float clutch_friction;
} AtlantisPhysicsVehicleControlV1;

typedef struct AtlantisPhysicsVehicleStateV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint64_t chassis_entity_generation;
  AtlantisPhysicsVehicleHandle vehicle;
  AtlantisPhysicsBodyHandle chassis_body;
  AtlantisGuid chassis_entity;
  uint32_t tag_id;
  uint32_t wheel_count;
  uint32_t grounded_wheel_count;
  int32_t current_gear;
  float speed_meters_per_second;
  float forward_speed_meters_per_second;
  float engine_rpm;
  uint32_t reserved;
} AtlantisPhysicsVehicleStateV1;

typedef struct AtlantisPhysicsVehicleWheelStateV1 {
  uint32_t struct_size;
  uint32_t wheel_index;
  uint64_t visual_entity_generation;
  uint64_t contact_entity_generation;
  AtlantisPhysicsVehicleHandle vehicle;
  AtlantisGuid visual_entity;
  AtlantisGuid contact_entity;
  float world_position[3];
  uint32_t flags;
  float world_rotation[4];
  float contact_point[3];
  float suspension_length;
  float contact_normal[3];
  float steer_angle_radians;
  float rotation_angle_radians;
  float angular_velocity;
  float longitudinal_slip;
  float lateral_slip;
} AtlantisPhysicsVehicleWheelStateV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_ragdoll_create(AtlantisPhysicsWorld* world,
                                                          const AtlantisPhysicsRagdollCreateDescV1* desc,
                                                          AtlantisPhysicsRagdollHandle* out_ragdoll);
ATLANTIS_CAPI_API int32_t atlantis_physics_ragdoll_destroy(AtlantisPhysicsWorld* world,
                                                           AtlantisPhysicsRagdollHandle ragdoll);
ATLANTIS_CAPI_API int32_t atlantis_physics_ragdoll_set_control(AtlantisPhysicsWorld* world,
                                                               const AtlantisPhysicsRagdollControlV1* control);
ATLANTIS_CAPI_API int32_t atlantis_physics_ragdoll_add_impulse(AtlantisPhysicsWorld* world,
                                                               AtlantisPhysicsRagdollHandle ragdoll,
                                                               int32_t part_index,
                                                               const float impulse[3]);
ATLANTIS_CAPI_API int32_t atlantis_physics_ragdoll_read_poses(const AtlantisPhysicsWorld* world,
                                                              AtlantisPhysicsRagdollHandle ragdoll,
                                                              AtlantisPhysicsRagdollPartStateV1* out_states,
                                                              uint32_t capacity,
                                                              uint32_t* out_count,
                                                              uint32_t* out_required);

ATLANTIS_CAPI_API int32_t atlantis_physics_vehicle_create(AtlantisPhysicsWorld* world,
                                                          const AtlantisPhysicsVehicleCreateDescV1* desc,
                                                          AtlantisPhysicsVehicleHandle* out_vehicle);
ATLANTIS_CAPI_API int32_t atlantis_physics_vehicle_destroy(AtlantisPhysicsWorld* world,
                                                           AtlantisPhysicsVehicleHandle vehicle);
ATLANTIS_CAPI_API int32_t atlantis_physics_vehicle_set_controls(AtlantisPhysicsWorld* world,
                                                                const AtlantisPhysicsVehicleControlV1* controls,
                                                                uint32_t count,
                                                                uint32_t* out_failed_index);
ATLANTIS_CAPI_API int32_t atlantis_physics_vehicle_read_states(const AtlantisPhysicsWorld* world,
                                                               AtlantisPhysicsVehicleStateV1* out_states,
                                                               uint32_t capacity,
                                                               uint32_t* out_count,
                                                               uint32_t* out_required);
ATLANTIS_CAPI_API int32_t atlantis_physics_vehicle_read_wheel_states(const AtlantisPhysicsWorld* world,
                                                                     AtlantisPhysicsVehicleHandle vehicle,
                                                                     AtlantisPhysicsVehicleWheelStateV1* out_wheels,
                                                                     uint32_t capacity,
                                                                     uint32_t* out_count,
                                                                     uint32_t* out_required);

/* Zero-pass surface realism controls: metric PCSS, backlit foliage SSS & water rain ripples (v1.44, Spec 0360 / ADR 0394). */
typedef struct AtlantisSurfaceRealismV1 {
  uint32_t struct_size;
  uint32_t flags;                     /* reserved, must be 0 */
  float shadow_softness_tan;          /* [0.0, 0.15]; 0.0 = exact legacy 5x5 Tent PCF */
  float shadow_max_penumbra_texels;   /* [1.0, 12.0]; default 6.0 */
  float foliage_translucency;         /* [0.0, 2.0]; 0.0 = off */
  float water_rain_intensity;         /* [0.0, 2.0]; 0.0 = off */
} AtlantisSurfaceRealismV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_set_surface_realism(AtlantisRuntime* rt,
                                                          const AtlantisSurfaceRealismV1* settings);
ATLANTIS_CAPI_API int32_t atlantis_rt_clear_surface_realism(AtlantisRuntime* rt);

/* Additive 3D Physics P5 Multithreading, APSN v1 Snapshots, Determinism Digest & Batch AI Worlds C ABI (v1.45, Spec 0361 R5 / ADR 0395 D5). */
typedef struct AtlantisPhysicsBatch AtlantisPhysicsBatch;

#define ATLANTIS_PHYSICS_WORKER_THREADS_AUTO 0xFFFFFFFFu
#define ATLANTIS_PHYSICS_DETERMINISM_FLAG_CROSS_PLATFORM (1u << 0)
#define ATLANTIS_PHYSICS_DETERMINISM_FLAG_DOUBLE_PRECISION (1u << 1)

typedef struct AtlantisPhysicsWorldConfigV2 {
  uint32_t struct_size;
  float gravity[3];
  uint32_t max_bodies;
  uint32_t max_body_pairs;
  uint32_t max_contact_constraints;
  uint32_t temp_allocator_bytes;
  uint32_t worker_thread_count;
  uint32_t reserved;
} AtlantisPhysicsWorldConfigV2;

typedef struct AtlantisPhysicsDeterminismInfoV1 {
  uint32_t struct_size;
  uint32_t jolt_version_major;
  uint32_t jolt_version_minor;
  uint32_t jolt_version_patch;
  uint32_t worker_thread_count;
  uint32_t flags;
  char jolt_commit_sha[48];
  char compiler_id[16];
  char target_arch[16];
  char build_config[16];
  uint32_t reserved[2];
} AtlantisPhysicsDeterminismInfoV1;

typedef struct AtlantisPhysicsBatchConfigV1 {
  uint32_t struct_size;
  uint32_t world_count;
  uint32_t batch_worker_threads;
  uint32_t reserved;
  AtlantisPhysicsWorldConfigV2 world_config;
} AtlantisPhysicsBatchConfigV1;

ATLANTIS_CAPI_API int32_t atlantis_physics_world_create_v2(const AtlantisPhysicsWorldConfigV2* config,
                                                           AtlantisPhysicsWorld** out_world);
ATLANTIS_CAPI_API int32_t atlantis_physics_get_determinism_info(const AtlantisPhysicsWorld* world,
                                                                AtlantisPhysicsDeterminismInfoV1* out_info);
ATLANTIS_CAPI_API int32_t atlantis_physics_world_compute_digest(const AtlantisPhysicsWorld* world,
                                                                uint64_t* out_digest);
ATLANTIS_CAPI_API int32_t atlantis_physics_snapshot_save(const AtlantisPhysicsWorld* world,
                                                         uint8_t* out_bytes,
                                                         uint32_t capacity,
                                                         uint32_t* out_size,
                                                         uint32_t* out_required);
ATLANTIS_CAPI_API int32_t atlantis_physics_snapshot_restore(AtlantisPhysicsWorld* world,
                                                            const uint8_t* bytes,
                                                            uint32_t size);
ATLANTIS_CAPI_API int32_t atlantis_physics_batch_create(const AtlantisPhysicsBatchConfigV1* config,
                                                        AtlantisPhysicsBatch** out_batch);
ATLANTIS_CAPI_API void atlantis_physics_batch_destroy(AtlantisPhysicsBatch* batch);
ATLANTIS_CAPI_API int32_t atlantis_physics_batch_get_world(AtlantisPhysicsBatch* batch,
                                                           uint32_t world_index,
                                                           AtlantisPhysicsWorld** out_world);
ATLANTIS_CAPI_API int32_t atlantis_physics_batch_step(AtlantisPhysicsBatch* batch,
                                                      float fixed_dt,
                                                      uint64_t tick_index,
                                                      const uint8_t* active_mask,
                                                      uint32_t mask_count,
                                                      uint32_t* out_stepped_count);
ATLANTIS_CAPI_API int32_t atlantis_physics_batch_compute_digests(const AtlantisPhysicsBatch* batch,
                                                                 uint64_t* out_digests,
                                                                 uint32_t capacity,
                                                                 uint32_t* out_count);
ATLANTIS_CAPI_API int32_t atlantis_physics_batch_restore_snapshots(AtlantisPhysicsBatch* batch,
                                                                   const uint8_t* const* snapshots,
                                                                   const uint32_t* snapshot_sizes,
                                                                   uint32_t count,
                                                                   uint32_t* out_restored_count);

/* Additive Batched Entity Binding & Hierarchy Query C ABI (v1.46, Spec 0364 R1 / ADR 0397 D1). */
#define ATLANTIS_ENTITY_BINDING_FLAG_EXISTS (1u << 0)
#define ATLANTIS_ENTITY_BINDING_FLAG_ACTIVE (1u << 1)
#define ATLANTIS_ENTITY_BINDING_FLAG_HAS_PARENT (1u << 2)
#define ATLANTIS_ENTITY_BINDING_FLAG_HAS_PARENT_WORLD_MATRIX (1u << 3)

typedef struct AtlantisEntityBindingStateV1 {
  uint32_t struct_size;
  uint32_t flags;
  uint64_t generation;
  AtlantisGuid parent_guid;
  float parent_world_col_major[16];
  uint32_t reserved[2];
} AtlantisEntityBindingStateV1;

ATLANTIS_CAPI_API int32_t atlantis_rt_get_entity_binding_states(const AtlantisRuntime* rt,
                                                                const AtlantisGuid* guids,
                                                                AtlantisEntityBindingStateV1* out_states,
                                                                uint32_t count);

#ifdef __cplusplus
}
#endif

#endif
