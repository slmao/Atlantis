using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Quarantined [LibraryImport] declarations and DLL resolver for atlantis_runtime_capi (ADR 0246 D3).
internal static unsafe partial class NativeMethods
{
    internal const string LibraryName = "atlantis_runtime_capi";
    internal const uint ExpectedAbiMajor = 1u;
    internal const uint ExpectedAbiMinor = 11u;

    private static readonly object s_resolverLock = new();
    private static bool s_resolverRegistered;
    private static string? s_configuredSdkRoot;

    internal static void ConfigureSdkRoot(string? sdkRoot)
    {
        lock (s_resolverLock)
        {
            s_configuredSdkRoot = string.IsNullOrWhiteSpace(sdkRoot) ? null : sdkRoot;
            if (!s_resolverRegistered)
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, ResolveLibrary);
                s_resolverRegistered = true;
            }
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal)) return nint.Zero;

        string fileName = OperatingSystem.IsWindows() ? "atlantis_runtime_capi.dll" : "libatlantis_runtime_capi.so";
        string? configuredRoot;
        lock (s_resolverLock) configuredRoot = s_configuredSdkRoot;

        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            string candidate = Path.Combine(configuredRoot, "bin", fileName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out nint handle)) return handle;
        }

        string localCandidate = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(localCandidate) && NativeLibrary.TryLoad(localCandidate, out nint localHandle))
            return localHandle;

        string? envSdkRoot = Environment.GetEnvironmentVariable("ATLANTIS_SDK_ROOT");
        if (!string.IsNullOrWhiteSpace(envSdkRoot))
        {
            string envCandidate = Path.Combine(envSdkRoot, "bin", fileName);
            if (File.Exists(envCandidate) && NativeLibrary.TryLoad(envCandidate, out nint envHandle)) return envHandle;
        }

        return nint.Zero;
    }

    [LibraryImport(LibraryName)]
    internal static partial void atlantis_rt_abi_version(out uint major, out uint minor, out uint patch);

    [LibraryImport(LibraryName)]
    internal static partial nint atlantis_rt_last_error();

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void atlantis_rt_log(int level, string message);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_create(in NativeRuntimeConfig config, out nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_create_ex(in NativeRuntimeConfig config, in NativeRenderOptions renderOptions,
                                                      out nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial byte atlantis_rt_should_continue(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_apply_world_commands(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_run_frame(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_request_close(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_shutdown(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial void atlantis_rt_destroy(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_find_entity(nint runtime, in NativeGuid guid, out byte found);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_transform(nint runtime, in NativeGuid guid,
                                                                 ref NativeTransform transform);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_entity_transform(nint runtime, in NativeGuid guid,
                                                                 in NativeTransform transform);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_transforms(nint runtime, NativeGuid* guids,
                                                                  NativeTransform* transforms, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_entity_transforms(nint runtime, NativeGuid* guids,
                                                                  NativeTransform* transforms, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_world_matrix(nint runtime, in NativeGuid guid,
                                                                    float* outColMajor16);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_poll_input(nint runtime, byte consumeEdges,
                                                       ref NativeInputSnapshot snapshot);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_inject_key(nint runtime, ushort key, byte down);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_animation_clip_count(nint runtime, in NativeGuid guid, out uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_animation_clip_info(nint runtime, in NativeGuid guid, uint clipIndex,
                                                                    ref NativeAnimationClipInfo info);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_play_animation(nint runtime, in NativeGuid guid, string clipName,
                                                           byte loop, float speed, float blendDurationSeconds);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_play_animation_batch(nint runtime, NativeAnimationPlayBatchItem* items,
                                                                 uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_stop_animation(nint runtime, in NativeGuid guid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_step_animations(nint runtime, float deltaSeconds);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_animation_state(nint runtime, in NativeGuid guid,
                                                                ref NativeAnimationState state);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_viewport_extent(nint runtime, out uint width, out uint height);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_hud_commands(nint runtime, NativeHudCommand* commands, uint count);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_audio_load_wav(nint runtime, string pathUtf8, out uint clipId);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_unload(nint runtime, uint clipId);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_play_sfx(nint runtime, uint clipId, float volume, float pitch);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_play_sfx_panned(nint runtime, uint clipId, float volume, float pitch, float pan);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_play_bgm(nint runtime, uint clipId, byte loop, float volume);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_stop_bgm(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_set_bus_volume(nint runtime, uint bus, float volume);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_audio_get_status(nint runtime, ref NativeAudioStatus status);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_scene_state(nint runtime, ref NativeSceneState state);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_has_scene(nint runtime, in NativeGuid sceneGuid, out byte found);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_load_scene(nint runtime, in NativeGuid sceneGuid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_generation(nint runtime, in NativeGuid guid,
                                                                  out byte alive, out ulong generation);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_active(nint runtime, in NativeGuid guid, out byte active);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_entity_active(nint runtime, in NativeGuid guid, byte active,
                                                              ulong expectedGeneration);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_spawn_entity(nint runtime, in NativeSpawnEntityDesc desc,
                                                         out ulong generation);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_destroy_entity(nint runtime, in NativeGuid guid, ulong expectedGeneration);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_states(nint runtime, NativeGuid* guids, byte* outFlags,
                                                              NativeTransform* outTransforms, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_execute_lifecycle_batch(nint runtime, NativeLifecycleCommand* commands,
                                                                    byte* outApplied, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_load_async(nint runtime, in NativeGuid assetGuid, uint kind,
                                                             byte cancelOnSceneSwitch, out ulong requestId);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_pump_loads(nint runtime, uint maxCommits, out uint committedCount);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_get_status(nint runtime, ulong requestId, out uint status);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_cancel(nint runtime, ulong requestId, out byte cancelled);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_release(nint runtime, ulong requestId, out byte released);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_asset_is_resident(nint runtime, in NativeGuid assetGuid, uint kind,
                                                              out byte resident);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_poll_touches(nint runtime, byte consumeEdges,
                                                         ref NativeTouchSnapshot touches);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_inject_touch(nint runtime, int touchId, byte phase,
                                                         float x, float y, float pressure);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_lifecycle_state(nint runtime, out uint flags);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_notify_lifecycle(nint runtime, uint eventKind);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_android_attach_surface(nint jniEnv, nint javaSurface);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_android_surface_changed(uint width, uint height);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_android_detach_surface();

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_ui_upload_texture_rgba8(nint runtime, uint width, uint height,
                                                                    byte* rgbaPixels, uint byteCount, uint filter,
                                                                    out uint outHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_ui_release_texture(nint runtime, uint handle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_ui_submit_batches(nint runtime, NativeUiBatchSubmission* submission);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_safe_area_insets(nint runtime, ref NativeSafeAreaInsets outInsets);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_safe_area_insets_override(nint runtime, byte enabled,
                                                                          NativeSafeAreaInsets* insets);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_present_mode(nint runtime, uint presentMode);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_gpu_timing_enabled(nint runtime, byte enabled);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_render_stats(nint runtime, ref NativeRenderStats outStats);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_capture_frame_png(nint runtime, string pathUtf8,
                                                              out uint outWidth, out uint outHeight);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_decal_upload_texture_rgba8(nint runtime, uint width, uint height,
                                                                       byte* rgbaPixels, uint byteCount, uint filter,
                                                                       out uint outHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_decal_upload_texture_rgba8_ex(nint runtime, uint width, uint height,
                                                                          byte* rgbaPixels, uint byteCount, uint filter,
                                                                          uint colorSpace, out uint outHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_decal_release_texture(nint runtime, uint handle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_projected_decals(nint runtime, NativeProjectedDecal* decals, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_pbr_decals(nint runtime, NativePbrDecalV1* decals, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_submit_animation_poses(nint runtime, NativeAnimationPoseCommand* commands, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_water_surfaces(nint runtime, NativeWaterSurface* surfaces, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_animation_joint_info(nint runtime, in NativeGuid guid, uint jointIndex,
                                                                     ref NativeAnimationJointInfo outInfo);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_animation_bone_mask(nint runtime, uint maskId, float* jointWeights,
                                                                    uint jointCount);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_submit_animation_layered_poses(
        nint runtime, NativeAnimationLayeredPoseCommand* commands, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_animation_socket(nint runtime, in NativeAnimationSocketDesc desc);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_remove_animation_socket(nint runtime, in NativeGuid guid, string socketNameUtf8);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_get_animation_socket_pose(nint runtime, in NativeGuid guid, string socketNameUtf8,
                                                                      ref NativeAnimationSocketPose outPose);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int atlantis_rt_attach_entity_to_socket(nint runtime, NativeGuid* hostGuid, string? socketNameUtf8,
                                                                    in NativeGuid attachedGuid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_lod_register_mesh_group(nint runtime, in NativeMeshLodGroupDesc desc);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_lod_unregister_mesh_group(nint runtime, in NativeGuid baseMeshGuid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_lod_set_global_bias(nint runtime, float lodBias, int forcedLod);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_lod_get_stats(nint runtime, ref NativeLodStats outStats);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_register_program_avfx(nint runtime, byte* avfxBytes, uint byteCount,
                                                                      out uint outProgramHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_register_program_asset(nint runtime, in NativeGuid vfxAssetGuid,
                                                                       out uint outProgramHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_release_program(nint runtime, uint programHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_upload_texture_rgba8(nint runtime, uint width, uint height,
                                                                     byte* rgbaPixels, uint byteCount, uint filter,
                                                                     out uint outTextureHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_release_texture(nint runtime, uint textureHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_submit_commands(nint runtime, NativeVfxCommand* commands, uint count,
                                                                NativeVfxCommandResult* outResults);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_vfx_get_stats(nint runtime, ref NativeVfxStats outStats);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_dynamic_lights(nint runtime, NativeDynamicLight* lights, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_atmosphere_override(nint runtime, NativeAtmosphereOverride* overrideDesc);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_wind_set_global(nint runtime, in NativeGlobalWind wind);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_wind_register_mesh_profile(nint runtime, in NativeMeshWindProfile profile);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_wind_unregister_mesh_profile(nint runtime, in NativeGuid baseMeshGuid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_animation_get_clip_identity(nint runtime, in NativeGuid entity, uint clipIndex,
                                                                        byte* outClipId, uint clipIdCap,
                                                                        byte* outSourceGuid, uint sourceGuidCap);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_animation_get_stats(nint runtime, ref NativeAnimationStats outStats);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_water_surfaces_v2(nint runtime, NativeWaterSurfaceV2* surfaces, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_contact_shadows(nint runtime, NativeContactShadowSettings* settings);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_water_surfaces_v3(nint runtime, NativeWaterSurfaceV3* surfaces, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_register_water_texture_rgba8(
        nint runtime, uint width, uint height, byte* rgbaPixels, uint byteCount, uint flags, out uint outHandle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_release_water_texture(nint runtime, uint handle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_gi_quality_tier(nint runtime, uint giQualityTier);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_gi_quality_tier(nint runtime, out uint outGiQualityTier);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_gi_debug_view(nint runtime, uint debugView);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_gi_debug_view(nint runtime, out uint outDebugView);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_gi_stats(nint runtime, ref NativeGiStatsV1 outStats);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_terrain_base_blend(nint runtime, in NativeTerrainBaseBlendV1 config);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_terrain_base_blend(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_entity_emissive(nint runtime, in NativeGuid entity, float* linearRgb3OrNull);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_emissive(nint runtime, in NativeGuid entity,
                                                                out byte outHasOverride, float* outLinearRgb3);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_foliage_field(nint runtime, in NativeFoliageFieldV1 config);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_foliage_field(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_area_lights(nint runtime, NativeAreaLight* lights, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_color_grading(nint runtime, NativeColorGradingV1* settings);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_color_grading(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_volumetric_fog(nint runtime, NativeVolumetricFogV1* settings);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_volumetric_fog(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_sky_atmosphere(nint runtime, NativeSkyAtmosphereV1* settings);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_sky_atmosphere(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_surface_realism(nint runtime, NativeSurfaceRealismV1* settings);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_clear_surface_realism(nint runtime);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_set_debug_lines(nint runtime, NativeDebugLine* lines, uint count);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_parent(nint runtime, in NativeGuid guid,
                                                              out byte outHasParent, out NativeGuid outParentGuid);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_rt_get_entity_binding_states(nint runtime, NativeGuid* guids,
                                                                      NativeEntityBindingStateV1* outStates, uint count);
}
