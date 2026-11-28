set(diagnostic_output_dir "${CMAKE_BINARY_DIR}/shaders/metallic_environment_diagnostic")

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl/pbr_ibl.slang
)

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl_occlusion
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl_occlusion.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-occlusion-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl/pbr_ibl.slang
)

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl_occlusion_packed
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl_occlusion_packed.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-occlusion-packed-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl/pbr_ibl.slang
)

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl_normal_map
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl_normal_map.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-normal-map-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl_normal_map/pbr_ibl_normal_map.slang
)

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl_normal_map_occlusion
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl_normal_map_occlusion.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-normal-map-occlusion-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl_normal_map/pbr_ibl_normal_map.slang
)

atlantis_add_slang_shader_pair(
  NAME without_specular_pbr_ibl_normal_map_occlusion_packed
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/without_specular_pbr_ibl_normal_map_occlusion_packed.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT pbr-ibl-normal-map-occlusion-packed-without-specular
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/../pbr_ibl_normal_map/pbr_ibl_normal_map.slang
)

atlantis_add_slang_shader_pair(
  NAME metallic
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/metallic.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT shadow-cast
)

atlantis_add_slang_shader_pair(
  NAME metallic_map
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/metallic_map.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${diagnostic_output_dir}
  EXPECTED_CONTRACT textured-material
  SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/metallic.slang
)

set(ATLANTIS_METALLIC_ENVIRONMENT_SHADER_OUTPUT_DIR "${diagnostic_output_dir}" PARENT_SCOPE)
set(ATLANTIS_METALLIC_ENVIRONMENT_SHADER_TARGETS
  without_specular_pbr_ibl_shaders
  without_specular_pbr_ibl_occlusion_shaders
  without_specular_pbr_ibl_occlusion_packed_shaders
  without_specular_pbr_ibl_normal_map_shaders
  without_specular_pbr_ibl_normal_map_occlusion_shaders
  without_specular_pbr_ibl_normal_map_occlusion_packed_shaders
  metallic_shaders
  metallic_map_shaders PARENT_SCOPE)
