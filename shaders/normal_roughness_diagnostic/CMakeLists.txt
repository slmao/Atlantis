set(diagnostic_output_dir "${CMAKE_BINARY_DIR}/shaders/normal_roughness_diagnostic")
foreach(mode IN ITEMS shading_normal roughness)
  # Both variants use the object-to-world push range. The unbound variant
  # needs only the vertex camera uniform, matching the shadow-cast layout.
  atlantis_add_slang_shader_pair(
    NAME normal_roughness_${mode}
    SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/${mode}.slang
    VERTEX_ENTRY vertexMain
    FRAGMENT_ENTRY fragmentMain
    OUTPUT_DIR ${diagnostic_output_dir}
    EXPECTED_CONTRACT shadow-cast
  )
  atlantis_add_slang_shader_pair(
    NAME normal_roughness_${mode}_map
    SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/${mode}_map.slang
    VERTEX_ENTRY vertexMain
    FRAGMENT_ENTRY fragmentMain
    OUTPUT_DIR ${diagnostic_output_dir}
    EXPECTED_CONTRACT textured-material
    SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/${mode}.slang
  )
endforeach()

set(ATLANTIS_NORMAL_ROUGHNESS_SHADER_OUTPUT_DIR "${diagnostic_output_dir}" PARENT_SCOPE)
