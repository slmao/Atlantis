add_library(atlantis_vulkan_backend STATIC
  src/vulkan_result.cpp
  src/validation.cpp
  src/vulkan_instance.cpp
  src/instance_api_version.cpp
  src/vulkan_device.cpp
  src/hdr_color_target_capability.cpp
  src/shadow_map_capability.cpp
  src/vulkan_descriptor_pool_growth.cpp
  src/device_extension_list.cpp
  src/dynamic_rendering_entry_points.cpp
  src/vulkan_presentation.cpp
  src/vulkan_render_target.cpp
  src/vulkan_command_list.cpp
  src/vulkan_submission_signal.cpp
  src/resource_state_mapping.cpp
  src/vulkan_memory.cpp
  src/dynamic_rendering.cpp
  src/vulkan_buffer.cpp
  src/vulkan_texture.cpp
  src/vulkan_sampled_texture.cpp
  src/sampled_texture_format_mapping.cpp
  src/vulkan_sampler.cpp
  src/vulkan_pipeline.cpp
  src/vulkan_compute_pipeline.cpp
  src/vulkan_offscreen_target.cpp
  src/vulkan_offscreen_render_target.cpp
  src/vulkan_hdr_color_target.cpp
  src/vulkan_shadow_map.cpp
  src/vulkan_debug_utils.cpp
  # Plan 0059 M6 (ADR-0115 D3, ADR-0116 D5): GPU region timestamps and Tracy.
  src/vulkan_gpu_timing.cpp
  src/vulkan_tracy_context.cpp
)
if(WIN32)
  target_sources(atlantis_vulkan_backend PRIVATE src/wsi/win32_surface.cpp)
elseif(ANDROID)
  target_sources(atlantis_vulkan_backend PRIVATE src/wsi/android_surface.cpp)
endif()
add_library(Atlantis::VulkanBackend ALIAS atlantis_vulkan_backend)

target_include_directories(atlantis_vulkan_backend
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_vulkan_backend
  PUBLIC
    Atlantis::RHI
    Atlantis::Core
    Atlantis::Platform
  PRIVATE
    Vulkan::Vulkan
    atlantis_compiler_warnings
)

# Plan 0059 M6 (ADR-0116 D3): the one backend file that includes Tracy's Vulkan header.
if(ATLANTIS_PROFILING AND ATLANTIS_PROFILING_TRACY_EFFECTIVE)
  target_link_libraries(atlantis_vulkan_backend PRIVATE atlantis_tracy)
endif()
