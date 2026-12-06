foreach(stage IN ITEMS ssgi_trace ssgi_compose)
  atlantis_add_slang_shader_pair(
    NAME ${stage}
    SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/${stage}.slang
    VERTEX_ENTRY vertexMain
    FRAGMENT_ENTRY fragmentMain
    OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/screen_space_diffuse_gi
    EXPECTED_CONTRACT ${stage}
    SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/ssgi_common.slang
  )
endforeach()
