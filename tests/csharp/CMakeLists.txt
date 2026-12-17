# Plan 0058 M1 (Spec 0058 R6, ruling Q8; J3): the atlantis.remote/1
# conformance vectors -- C++ only, no .NET.
add_subdirectory(conformance)

# Plan 0058 P9 (J9): the C# rules -- no NuGet, no native interop, eol=lf --
# checked with or without .NET.
add_test(NAME "csharp: rules"
  COMMAND ${CMAKE_COMMAND} -DATLANTIS_SOURCE_DIR=${CMAKE_SOURCE_DIR}
          -P ${CMAKE_CURRENT_SOURCE_DIR}/check_csharp_rules.cmake)
set_tests_properties("csharp: rules" PROPERTIES LABELS csharp)

# Plan 0058 P9 (ruling Q7): the C# SDK's tests, one ctest per suite of the
# one test program, against the GPU-free fixture server -- declared only when
# a .NET 10.0.1xx SDK was found (cmake/AtlantisDotnet.cmake).
if(ATLANTIS_CSHARP_ENABLED)
  add_subdirectory(fixture_server)

  # After the library's own target: the test build reuses its outputs.
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay.Tests/Atlantis.Gameplay.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay.Tests"
                "${CMAKE_CURRENT_SOURCE_DIR}/Generated"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_gameplay)
  add_dependencies(atlantis_csharp_tests atlantis_csharp_fixture_server)
  # One `dotnet build` of the shared library at a time: after the demo's.
  if(TARGET atlantis_csharp_gameplay_demo)
    add_dependencies(atlantis_csharp_tests atlantis_csharp_gameplay_demo)
  endif()

  foreach(suite IN ITEMS codec session generated live.connection live.reflective live.typed live.compat live.isolation
                        live.authoring live.assets)
    add_test(NAME "csharp: ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_tests_DLL}" ${suite}
              --repo "${CMAKE_SOURCE_DIR}"
              --fixture-server "$<TARGET_FILE:atlantis_csharp_fixture_server>")
    set_tests_properties("csharp: ${suite}" PROPERTIES LABELS csharp TIMEOUT 600)
  endforeach()

  # Plan 0058 P9 (J5): three compile probes, each with a compiling twin.
  # A refused probe passes only if its build fails with a C# error on its
  # own marked line of probes/Probe.cs. Built against the library's DLL.
  foreach(probe IN ITEMS READONLY_SET READONLY_ADD WRONG_TYPE)
    string(TOLOWER "${probe}" name)
    foreach(variant IN ITEMS fail compile)
      if(variant STREQUAL "fail")
        set(define "PROBE_${probe}")
        set(test "csharp: compile probe ${name} is refused")
      else()
        set(define "PROBE_${probe}_TWIN")
        set(test "csharp: compile probe ${name} twin compiles")
      endif()
      add_test(NAME "${test}"
        COMMAND ${CMAKE_COMMAND} "-DDOTNET=${ATLANTIS_DOTNET}" -DPROBE=${define} -DEXPECT=${variant}
                "-DGAMEPLAY_DLL=${ATLANTIS_CSHARP_GAMEPLAY_DLL}" "-DOUT=${CMAKE_BINARY_DIR}/csharp/probes"
                -P ${CMAKE_CURRENT_SOURCE_DIR}/probes/run_probe.cmake)
      set_tests_properties("${test}" PROPERTIES LABELS csharp RUN_SERIAL TRUE TIMEOUT 600)
    endforeach()
  endforeach()

  # Spec 0205: Atlantis.Engine managed host unit, metadata quarantine, and live Vulkan teardown tests.
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_engine_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/templates/blank_csharp/src/GameLogic"
    DEPENDS atlantis_csharp_engine)
  add_dependencies(atlantis_csharp_engine_tests atlantis_csharp_tests)

  foreach(suite IN ITEMS fixed-step game-module actions-replay)
    add_test(NAME "csharp: engine ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ${suite})
    set_tests_properties("csharp: engine ${suite}" PROPERTIES LABELS csharp TIMEOUT 300)
  endforeach()

  if(WIN32 AND TARGET atlantis_runtime_capi)
    add_custom_target(atlantis_csharp_engine_tests_native ALL
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:atlantis_runtime_capi>"
        "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/Atlantis.Engine.Tests/atlantis_runtime_capi.dll"
      DEPENDS atlantis_runtime_capi atlantis_csharp_engine_tests atlantis_runtime_shaders atlantis_asset_catalog
              ${ATLANTIS_ibl_studio_TARGET}
      COMMENT "Staging atlantis_runtime_capi.dll for Atlantis.Engine.Tests")
    foreach(suite IN ITEMS live-clean live-exception live-update-exception live-batch-record live-replay-verify)
      add_test(NAME "csharp: engine ${suite}"
        COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ${suite}
                --catalog "${ATLANTIS_ASSET_CATALOG_PATH}"
                --scene-guid "${ATLANTIS_integrated_showcase_demo_scene_GUID}"
                --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
                --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
                --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
      set_tests_properties("csharp: engine ${suite}" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)
    endforeach()
  endif()
endif()
