foreach(stage IN ITEMS ambient_occlusion ambient_occlusion_resolve)
  atlantis_add_slang_shader_pair(
    NAME ${stage}
    SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/${stage}.slang
    VERTEX_ENTRY vertexMain
    FRAGMENT_ENTRY fragmentMain
    OUTPUT_DIR ${CMAKE_BINARY_DIR}/shaders/ambient_occlusion
    EXPECTED_CONTRACT ${stage}
    SOURCE_DEPENDENCY ${CMAKE_CURRENT_SOURCE_DIR}/ambient_occlusion.slang
  )
endforeach()
