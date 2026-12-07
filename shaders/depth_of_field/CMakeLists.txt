atlantis_add_slang_shader_pair(
  NAME depth_of_field
  SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/depth_of_field.slang
  VERTEX_ENTRY vertexMain
  FRAGMENT_ENTRY fragmentMain
  OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/depth_of_field
  EXPECTED_CONTRACT depth_of_field)
