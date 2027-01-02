# Plan 0058 M1 (Spec 0058 R6, ruling Q8; J3): the atlantis.remote/1
# conformance vectors -- C++ only, no .NET.
add_subdirectory(conformance)

# Plan 0058 P9 (J9): the C# rules -- no NuGet, no native interop, eol=lf --
# checked with or without .NET.
add_test(NAME "csharp: rules"
  COMMAND ${CMAKE_COMMAND} -DATLANTIS_SOURCE_DIR=${CMAKE_SOURCE_DIR}
          -P ${CMAKE_CURRENT_SOURCE_DIR}/check_csharp_rules.cmake)
set_tests_properties("csharp: rules" PROPERTIES LABELS csharp)

# Spec 0208 R1: pure-C11 sizeof/offsetof layout parity reference check.
add_executable(atlantis_component_layout_c11_test component_layout_c11_test.c)
set_target_properties(atlantis_component_layout_c11_test PROPERTIES C_STANDARD 11 C_STANDARD_REQUIRED ON)
add_test(NAME "csharp: component layout c11" COMMAND $<TARGET_FILE:atlantis_component_layout_c11_test>)
set_tests_properties("csharp: component layout c11" PROPERTIES LABELS csharp)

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

  # Spec 0205/0207/0208: Atlantis.Engine managed host, Source Generator, physics, and M2A prototype tests.
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_engine_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Tests/Atlantis.Engine.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Ui.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine.Generators"
                "${CMAKE_SOURCE_DIR}/templates/blank_csharp/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsPrototype/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventure/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacing/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsPlayground/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventurePhysics3D/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsJointsPlayground/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacingPhysics3D/src/GameLogic"
    DEPENDS atlantis_csharp_engine atlantis_csharp_engine_generators)
  add_dependencies(atlantis_csharp_engine_tests atlantis_csharp_tests)

  # Spec 0208 R2: compile probes verifying ATL001-ATL004 diagnostics from prebuilt Atlantis.Engine.Generators.dll.
  set(_component_probe_cases
    "NON_PARTIAL:fail:ATL001"
    "STRING_FIELD:fail:ATL002"
    "BOOL_FIELD:fail:ATL002"
    "EMPTY_STRUCT:fail:ATL003"
    "AUTO_LAYOUT:fail:ATL004"
    "VALID_TWIN:compile:NONE")
  foreach(_entry IN LISTS _component_probe_cases)
    string(REPLACE ":" ";" _parts "${_entry}")
    list(GET _parts 0 _cname)
    list(GET _parts 1 _cexpect)
    list(GET _parts 2 _cdiag)
    string(TOLOWER "${_cname}" _clower)
    add_test(NAME "csharp: component probe ${_clower}"
      COMMAND ${CMAKE_COMMAND} "-DDOTNET=${ATLANTIS_DOTNET}" "-DPROBE=PROBE_${_cname}"
              "-DEXPECT=${_cexpect}" "-DDIAG=${_cdiag}"
              "-DGAMEPLAY_DLL=${ATLANTIS_CSHARP_GAMEPLAY_DLL}"
              "-DENGINE_DLL=${ATLANTIS_CSHARP_ENGINE_DLL}"
              "-DGENERATORS_DLL=${ATLANTIS_CSHARP_ENGINE_GENERATORS_DLL}"
              "-DOUT=${CMAKE_BINARY_DIR}/csharp/component_probes"
              -P ${CMAKE_CURRENT_SOURCE_DIR}/component_probes/run_component_probe.cmake)
    set_tests_properties("csharp: component probe ${_clower}" PROPERTIES LABELS csharp RUN_SERIAL TRUE TIMEOUT 300)
  endforeach()

  # Spec 0237/0238: zero-NuGet UI Core, Authoring, and CLI test suite.
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_ui_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Tests/Atlantis.Ui.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Ui.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Ui.Authoring"
    DEPENDS atlantis_csharp_ui_authoring atlantis_csharp_ui_cli)
  foreach(suite IN ITEMS ui-codec-schema ui-session-concurrency ui-session-atomicity ui-loopback-cli ui-layout-cjk-input ui-components-themes-bindings ui-ai-preview-repair ui-animations-virtual-list ui-m7-stability)
    add_test(NAME "csharp: ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_ui_tests_DLL}" ${suite}
              --fixtures "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Tests/Fixtures"
              --cli-dll "${ATLANTIS_CSHARP_UI_CLI_DLL}"
      WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}")
    set_tests_properties("csharp: ${suite}" PROPERTIES LABELS csharp TIMEOUT 120)
  endforeach()

  # Spec 0271 / 0273 / 0276 / 0277 / 0279 / 0282 / 0285: zero-NuGet Animation V1 test suite (A0-A6).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_animation_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Tests/Atlantis.Animation.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Animation.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_animation_authoring atlantis_csharp_animation_cli atlantis_csharp_engine)
  foreach(suite IN ITEMS anim-a0-clock-events anim-a0-authoring anim-a1-library anim-a2-clip-events anim-a3-controller-pipeline anim-a4-continuous-locomotion anim-a5-layers-slots-sockets anim-a6-release-acceptance)
    add_test(NAME "csharp: ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_animation_tests_DLL}" ${suite}
              --cli-dll "${ATLANTIS_CSHARP_ANIMATION_CLI_DLL}"
      WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}")
    set_tests_properties("csharp: ${suite}" PROPERTIES LABELS csharp TIMEOUT 120)
  endforeach()

  # Spec 0291: zero-NuGet VFX V1 F0+F1+ Authoring, Simulator, Selective Undo & CLI test suite.
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_vfx_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Tests/Atlantis.Vfx.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Vfx.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
    DEPENDS atlantis_csharp_vfx_authoring atlantis_csharp_vfx_cli atlantis_csharp_engine)
  foreach(suite IN ITEMS vfx-codec-sim vfx-session-guards vfx-review vfx-selective-undo vfx-loopback-cli)
    add_test(NAME "csharp: ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_vfx_tests_DLL}" ${suite}
              --cli-dll "${ATLANTIS_CSHARP_VFX_CLI_DLL}"
      WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}")
    set_tests_properties("csharp: ${suite}" PROPERTIES LABELS csharp TIMEOUT 120)
  endforeach()

  foreach(suite IN ITEMS fixed-step game-module actions-replay components-physics scene-components scene-physics-headless entity-lifecycle-headless query-scheduler-events behaviour-profiler anim-sm-async-assets playtest-trace-polish touch-lifecycle-headless animation-headless hud-audio-headless ui-hud-probe ui-replay-safe-area render-diagnostics render-options lights-and-wind save-scene-headless vfx-headless)
    add_test(NAME "csharp: engine ${suite}"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ${suite})
    set_tests_properties("csharp: engine ${suite}" PROPERTIES LABELS csharp TIMEOUT 300)
  endforeach()

  add_test(NAME "csharp: engine m2a-prototype-headless"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" m2a-prototype-headless
            --prototype-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsPrototype")
  set_tests_properties("csharp: engine m2a-prototype-headless" PROPERTIES LABELS csharp TIMEOUT 300)

  add_test(NAME "csharp: engine ruins-adventure-headless"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ruins-adventure-headless
            --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventure")
  set_tests_properties("csharp: engine ruins-adventure-headless" PROPERTIES LABELS csharp TIMEOUT 300)

  add_test(NAME "csharp: engine timed-racing-headless"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" timed-racing-headless
            --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacing")
  set_tests_properties("csharp: engine timed-racing-headless" PROPERTIES LABELS csharp TIMEOUT 300)

  add_test(NAME "csharp: engine ui-samples-t02-t03"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ui-samples-t02-t03
            --repo "${CMAKE_SOURCE_DIR}")
  set_tests_properties("csharp: engine ui-samples-t02-t03" PROPERTIES LABELS csharp TIMEOUT 300)

  add_test(NAME "csharp: engine ui-m7-runtime"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ui-m7-runtime
            --repo "${CMAKE_SOURCE_DIR}")
  set_tests_properties("csharp: engine ui-m7-runtime" PROPERTIES LABELS csharp TIMEOUT 300)

  add_test(NAME "csharp: engine gameplay-bench-smoke"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" gameplay-bench --mode smoke)
  set_tests_properties("csharp: engine gameplay-bench-smoke" PROPERTIES LABELS csharp TIMEOUT 120)

  if(ATLANTIS_HOST_DESKTOP AND TARGET atlantis_runtime_capi)
    add_custom_target(atlantis_csharp_engine_tests_native ALL
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:atlantis_runtime_capi>"
        "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/Atlantis.Engine.Tests/$<TARGET_FILE_NAME:atlantis_runtime_capi>"
      DEPENDS atlantis_runtime_capi atlantis_csharp_engine_tests atlantis_csharp_components_cli atlantis_asset_cooker atlantis_gltf_importer atlantis_runtime_shaders atlantis_asset_catalog
              ${ATLANTIS_ibl_studio_TARGET}
      COMMENT "Staging $<TARGET_FILE_NAME:atlantis_runtime_capi> for Atlantis.Engine.Tests")
    foreach(suite IN ITEMS live-clean live-exception live-update-exception live-batch-record live-replay-verify live-hud-audio live-ui-batches live-render-diagnostics live-lights-and-wind live-save-scene live-entity-lifecycle live-query-scheduler-events live-behaviour-profiler live-playtest-trace-polish live-touch-lifecycle)
      add_test(NAME "csharp: engine ${suite}"
        COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ${suite}
                --catalog "${ATLANTIS_ASSET_CATALOG_PATH}"
                --scene-guid "${ATLANTIS_integrated_showcase_demo_scene_GUID}"
                --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
                --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
                --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}"
        WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}")
      set_tests_properties("csharp: engine ${suite}" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)
    endforeach()

    add_test(NAME "csharp: engine m2a-prototype-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" m2a-prototype-live
              --prototype-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsPrototype"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine m2a-prototype-live" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    add_test(NAME "csharp: engine ruins-adventure-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" ruins-adventure-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventure"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --importer "$<TARGET_FILE:atlantis_gltf_importer>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine ruins-adventure-live" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    add_test(NAME "csharp: engine timed-racing-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" timed-racing-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacing"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine timed-racing-live" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    add_test(NAME "csharp: engine live-animation"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" live-animation
              --importer "$<TARGET_FILE:atlantis_gltf_importer>"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine live-animation" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    add_test(NAME "csharp: engine live-anim-sm-async-assets"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" live-anim-sm-async-assets
              --importer "$<TARGET_FILE:atlantis_gltf_importer>"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine live-anim-sm-async-assets" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0344 R4/R5: Jolt 3D physics C# layout, T3 scheduling, T4 zero-GPU & Live Vulkan parity, and T5 1,000-box stress.
    add_test(NAME "csharp: engine physics3d-layout-and-scheduling"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-layout-and-scheduling)
    set_tests_properties("csharp: engine physics3d-layout-and-scheduling" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 180)

    add_test(NAME "csharp: engine physics3d-playground-headless"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-playground-headless
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsPlayground")
    set_tests_properties("csharp: engine physics3d-playground-headless" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 180)

    add_test(NAME "csharp: engine physics3d-stress-1000"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-stress-1000)
    set_tests_properties("csharp: engine physics3d-stress-1000" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 300)

    add_test(NAME "csharp: engine physics3d-playground-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-playground-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsPlayground"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-playground-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0348 R6: P1 T6d managed layout/queries, zero-GPU determinism + 0 B/tick alloc, and Live Vulkan Fatal-VVL parity.
    add_test(NAME "csharp: engine physics3d-p1-layout-and-queries"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p1-layout-and-queries)
    set_tests_properties("csharp: engine physics3d-p1-layout-and-queries" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 180)

    add_test(NAME "csharp: engine physics3d-p1-gameplay-headless"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p1-gameplay-headless)
    set_tests_properties("csharp: engine physics3d-p1-gameplay-headless" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 180)

    add_test(NAME "csharp: engine physics3d-p1-gameplay-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p1-gameplay-live
              --catalog "${ATLANTIS_ASSET_CATALOG_PATH}"
              --scene-guid "${ATLANTIS_integrated_showcase_demo_scene_GUID}"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-p1-gameplay-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0350 R6-R7: P2 T7c built-in scene sync, offline cook-physics caching/invalidation, PHYS201-PHYS206, rollback,
    # explicit legacy migration, RenderGraph debug lines (Fatal VVL), and Live vs zero-GPU parity.
    add_test(NAME "csharp: engine physics3d-p2-scene-and-cooking"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p2-scene-and-cooking
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}")
    set_tests_properties("csharp: engine physics3d-p2-scene-and-cooking" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 240)

    add_test(NAME "csharp: engine physics3d-p2-level-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p2-level-live
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-p2-level-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0354 R1-R4: P3 T8c CharacterController3D scene sync, PHYS301-PHYS302, CharacterAnimationBridge wall-stop,
    # 0 B/tick steady-state alloc, and standalone RuinsAdventurePhysics3D Live Vulkan (Fatal VVL) vs zero-GPU parity.
    add_test(NAME "csharp: engine physics3d-p3-character-and-sync"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p3-character-and-sync
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventurePhysics3D"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}")
    set_tests_properties("csharp: engine physics3d-p3-character-and-sync" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 240)

    add_test(NAME "csharp: engine physics3d-p3-ruins-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p3-ruins-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/RuinsAdventurePhysics3D"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-p3-ruins-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0356 R1-R4: P4-A T10c Fixed/Hinge/DistanceJoint3D scene sync, PHYS401-PHYS402, PhysicsJointBrokenEvent,
    # 0 B/tick steady-state alloc, and standalone PhysicsJointsPlayground Live Vulkan (Fatal VVL, DebugDrawFlags.Joints) vs zero-GPU parity.
    add_test(NAME "csharp: engine physics3d-p4a-joints-and-sync"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p4a-joints-and-sync
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsJointsPlayground"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}")
    set_tests_properties("csharp: engine physics3d-p4a-joints-and-sync" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 240)

    add_test(NAME "csharp: engine physics3d-p4a-playground-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p4a-playground-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/PhysicsJointsPlayground"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-p4a-playground-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0359 R1-R4: P4-B T11c Ragdoll & Wheeled Vehicle scene sync, PHYS501-PHYS502, 0 B/tick steady-state alloc,
    # and standalone TimedRacingPhysics3D Live Vulkan (Fatal VVL, DebugDrawFlags.Vehicles) vs zero-GPU parity.
    add_test(NAME "csharp: engine physics3d-p4b-ragdoll-vehicle-and-sync"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p4b-ragdoll-vehicle-and-sync
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacingPhysics3D"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}")
    set_tests_properties("csharp: engine physics3d-p4b-ragdoll-vehicle-and-sync" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 240)

    add_test(NAME "csharp: engine physics3d-p4b-timed-racing-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p4b-timed-racing-live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/TimedRacingPhysics3D"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --components-cli "${ATLANTIS_CSHARP_COMPONENTS_CLI_DLL}"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: engine physics3d-p4b-timed-racing-live" PROPERTIES LABELS "csharp;physics3d;gpu" RUN_SERIAL TRUE TIMEOUT 300)

    # Spec 0361 R1-R5: P5 T12d WorkerThreadCount 0T/4T parity, APSN v1 snapshot rewind/branching,
    # 1,000-box ST/MT benchmark, and 32-world Physics3DBatchRunner 0 B/tick steady-state rollout.
    add_test(NAME "csharp: engine physics3d-p5-threading-snapshots-and-batch"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_engine_tests_DLL}" physics3d-p5-threading-snapshots-and-batch)
    set_tests_properties("csharp: engine physics3d-p5-threading-snapshots-and-batch" PROPERTIES LABELS "csharp;physics3d" TIMEOUT 240)
  endif()

  # Spec 0328 (P0-A): Tidefront vertical slice verification oracle (Static, Tier A, FI-01..FI-10, Tier B1/B2).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_tidefront_oracle
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/TidefrontOracle/TidefrontOracle.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/TidefrontOracle"
                "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Ui.Core"
    DEPENDS atlantis_csharp_engine atlantis_csharp_engine_generators)
  set(ATLANTIS_CSHARP_TIDEFRONT_ORACLE_DLL "${atlantis_csharp_tidefront_oracle_DLL}" CACHE INTERNAL "TidefrontOracle built dll")

  add_test(NAME "csharp: tidefront-oracle-headless"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_tidefront_oracle_DLL}" headless
            --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront")
  set_tests_properties("csharp: tidefront-oracle-headless" PROPERTIES LABELS csharp TIMEOUT 180)

  if(WIN32 AND TARGET atlantis_runtime_capi)
    add_custom_target(atlantis_csharp_tidefront_oracle_native ALL
      COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:atlantis_runtime_capi>"
        "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/TidefrontOracle/atlantis_runtime_capi.dll"
      DEPENDS atlantis_runtime_capi atlantis_csharp_tidefront_oracle atlantis_asset_cooker atlantis_runtime_shaders
              ${ATLANTIS_ibl_studio_TARGET}
      COMMENT "Staging atlantis_runtime_capi.dll for TidefrontOracle")

    add_test(NAME "csharp: tidefront-oracle-live"
      COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_tidefront_oracle_DLL}" live
              --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront"
              --cooker "$<TARGET_FILE:atlantis_asset_cooker>"
              --shader-manifest "${ATLANTIS_SHADER_MANIFEST_PATH}"
              --env "${ATLANTIS_ibl_studio_ARTIFACT_PATH}"
              --env-meta "${ATLANTIS_ibl_studio_METADATA_PATH}")
    set_tests_properties("csharp: tidefront-oracle-live" PROPERTIES LABELS "csharp;gpu" RUN_SERIAL TRUE TIMEOUT 300)
  endif()

  # Spec 0331 (P0-B): offline immutable snapshot workspace resilience & CLI parity test suite (EX-01..EX-06).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_experiment_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Tests/Atlantis.Experiment.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Experiment.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_experiment_authoring atlantis_csharp_experiment_cli atlantis_csharp_tidefront_oracle)

  add_test(NAME "csharp: experiment-workspace"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_experiment_tests_DLL}"
            --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront"
            --cli-dll "${ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL}"
            --oracle-dll "${atlantis_csharp_tidefront_oracle_DLL}")
  set_tests_properties("csharp: experiment-workspace" PROPERTIES LABELS csharp TIMEOUT 180)

  # Spec 0347 (P1-A) + Spec 0355 (P2-B): GPU-free, Node-free deterministic WebExporter PBR/skinned/animation & intent test suite (WE-01..WE-14).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_webexport_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Tests/Atlantis.WebExport.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.WebExport.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Experiment.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_webexport_authoring atlantis_csharp_experiment_cli atlantis_csharp_tidefront_oracle)

  add_test(NAME "csharp: webexport"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_webexport_tests_DLL}"
            --sample-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront"
            --cli-dll "${ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL}"
            --oracle-dll "${atlantis_csharp_tidefront_oracle_DLL}"
            --repo-root "${CMAKE_SOURCE_DIR}")
  set_tests_properties("csharp: webexport" PROPERTIES LABELS csharp TIMEOUT 180)

  # Spec 0351 (P1-C): GPU-free, Node-free multi-game Atlantis.Rules.Core, SignalOutpost & diagnostics suite (RC-01..RC-07).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_rules_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Tests/Atlantis.Rules.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Experiment.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.WebExport.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
                "${CMAKE_SOURCE_DIR}/examples/csharp/SignalOutpost/src/GameLogic"
    DEPENDS atlantis_csharp_rules_core atlantis_csharp_experiment_authoring atlantis_csharp_webexport_authoring atlantis_csharp_experiment_cli atlantis_csharp_engine)

  add_test(NAME "csharp: rules-core"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_rules_tests_DLL}"
            --tidefront-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront"
            --outpost-dir "${CMAKE_SOURCE_DIR}/examples/csharp/SignalOutpost"
            --cli-dll "${ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL}")
  set_tests_properties("csharp: rules-core" PROPERTIES LABELS csharp TIMEOUT 180)

  # Spec 0353 (P2-A): GPU-free, Node-free automated playtest critique, anomaly localization & bounded auto-repair suite (PT-01..PT-07).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_playtest_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Playtest.Tests/Atlantis.Playtest.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Playtest.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Experiment.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.WebExport.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_rules_core atlantis_csharp_experiment_authoring atlantis_csharp_webexport_authoring atlantis_csharp_experiment_cli atlantis_csharp_tidefront_oracle)

  add_test(NAME "csharp: playtest-triage"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_playtest_tests_DLL}"
            --tidefront-dir "${CMAKE_SOURCE_DIR}/examples/csharp/Tidefront"
            --outpost-dir "${CMAKE_SOURCE_DIR}/examples/csharp/SignalOutpost"
            --cli-dll "${ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL}"
            --oracle-dll "${atlantis_csharp_tidefront_oracle_DLL}")
  set_tests_properties("csharp: playtest-triage" PROPERTIES LABELS csharp TIMEOUT 180)

  # Spec 0367..0388 / ADR 0399..0414 (Path A + B + IR v2 + HarborRush + O1-O5 + P3 + Audit Hardening + Android A1 Closure): GPU-free, Node-free suite (PB-01..PB-68).
  atlantis_add_dotnet_project(
    NAME atlantis_csharp_beacon_relay_launcher
    PROJECT "${CMAKE_SOURCE_DIR}/examples/csharp/BeaconRelay/src/Launcher/BeaconRelay.Launcher.csproj"
    SOURCE_DIRS "${CMAKE_SOURCE_DIR}/examples/csharp/BeaconRelay/src/Launcher"
                "${CMAKE_SOURCE_DIR}/examples/csharp/BeaconRelay/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_rules_core atlantis_csharp_engine)

  atlantis_add_dotnet_project(
    NAME atlantis_csharp_pulse_corridor_launcher
    PROJECT "${CMAKE_SOURCE_DIR}/examples/csharp/PulseCorridor/src/Launcher/PulseCorridor.Launcher.csproj"
    SOURCE_DIRS "${CMAKE_SOURCE_DIR}/examples/csharp/PulseCorridor/src/Launcher"
                "${CMAKE_SOURCE_DIR}/examples/csharp/PulseCorridor/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_rules_core atlantis_csharp_engine)

  atlantis_add_dotnet_project(
    NAME atlantis_csharp_harbor_rush_launcher
    PROJECT "${CMAKE_SOURCE_DIR}/examples/csharp/HarborRush/src/Launcher/HarborRush.Launcher.csproj"
    SOURCE_DIRS "${CMAKE_SOURCE_DIR}/examples/csharp/HarborRush/src/Launcher"
                "${CMAKE_SOURCE_DIR}/examples/csharp/HarborRush/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Engine"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
    DEPENDS atlantis_csharp_rules_core atlantis_csharp_engine)

  atlantis_add_dotnet_project(
    NAME atlantis_csharp_prototype_bridge_tests
    PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.PrototypeBridge.Tests/Atlantis.PrototypeBridge.Tests.csproj"
    SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.PrototypeBridge.Tests"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.PrototypeBridge"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.WebExport.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Experiment.Authoring"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Rules.Core"
                "${CMAKE_SOURCE_DIR}/src/csharp/Atlantis.Gameplay"
                "${CMAKE_SOURCE_DIR}/examples/csharp/BeaconRelay/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/PulseCorridor/src/GameLogic"
                "${CMAKE_SOURCE_DIR}/examples/csharp/HarborRush/src/GameLogic"
    DEPENDS atlantis_csharp_prototype_bridge atlantis_csharp_experiment_cli atlantis_csharp_engine
            atlantis_csharp_beacon_relay_launcher atlantis_csharp_pulse_corridor_launcher atlantis_csharp_harbor_rush_launcher)

  add_test(NAME "csharp: prototype-bridge"
    COMMAND "${ATLANTIS_DOTNET}" "${atlantis_csharp_prototype_bridge_tests_DLL}"
            --repo-root "${CMAKE_SOURCE_DIR}"
            --prototype-dir "${CMAKE_SOURCE_DIR}/examples/threejs_prototypes/BeaconRelay"
            --native-dir "${CMAKE_SOURCE_DIR}/examples/csharp/BeaconRelay"
            --pulse-prototype-dir "${CMAKE_SOURCE_DIR}/examples/threejs_prototypes/PulseCorridor"
            --pulse-native-dir "${CMAKE_SOURCE_DIR}/examples/csharp/PulseCorridor"
            --harbor-prototype-dir "${CMAKE_SOURCE_DIR}/examples/threejs_prototypes/HarborRush"
            --harbor-native-dir "${CMAKE_SOURCE_DIR}/examples/csharp/HarborRush"
            --beacon-launcher-dll "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/BeaconRelay.Launcher/BeaconRelay.dll"
            --pulse-launcher-dll "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/PulseCorridor.Launcher/PulseCorridor.dll"
            --harbor-launcher-dll "${CMAKE_BINARY_DIR}/csharp/$<CONFIG>/HarborRush.Launcher/HarborRush.dll"
            --cli-dll "${ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL}")
  set_tests_properties("csharp: prototype-bridge" PROPERTIES LABELS csharp TIMEOUT 300)
endif()
