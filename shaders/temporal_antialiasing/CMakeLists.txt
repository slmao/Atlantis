foreach(stage IN ITEMS taa_resolve taa_composite)
  atlantis_add_slang_shader_pair(
    NAME ${stage}
    SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/${stage}.slang
    VERTEX_ENTRY vertexMain
    FRAGMENT_ENTRY fragmentMain
    OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/temporal_antialiasing
    EXPECTED_CONTRACT ${stage})
endforeach()
