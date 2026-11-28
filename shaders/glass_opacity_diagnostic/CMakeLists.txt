atlantis_add_slang_shader_pair(
  NAME glass_opacity_diagnostic
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/glass_opacity_diagnostic.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/glass_opacity_diagnostic
  EXPECTED_CONTRACT textured-material
)
set(ATLANTIS_glass_opacity_diagnostic_SHADER_OUTPUT_DIR
    "${ATLANTIS_glass_opacity_diagnostic_SHADER_OUTPUT_DIR}" PARENT_SCOPE)
