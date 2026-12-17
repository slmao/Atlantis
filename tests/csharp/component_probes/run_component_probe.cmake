# Spec 0208 R2: compile probe runner verifying ATL001-ATL004 diagnostics from prebuilt Atlantis.Engine.Generators.dll.
foreach(_var DOTNET PROBE EXPECT DIAG GAMEPLAY_DLL ENGINE_DLL GENERATORS_DLL OUT)
  if(NOT DEFINED ${_var})
    message(FATAL_ERROR "run_component_probe.cmake: ${_var} is required")
  endif()
endforeach()

set(_dir "${CMAKE_CURRENT_LIST_DIR}")
file(STRINGS "${_dir}/Probe.cs" _lines)
set(_line 0)
set(_marked 0)
foreach(_text IN LISTS _lines)
  math(EXPR _line "${_line} + 1")
  if(_text MATCHES "// probe: ${PROBE}$")
    set(_marked ${_line})
  endif()
endforeach()
if(_marked EQUAL 0)
  message(FATAL_ERROR "Probe.cs has no line marked '// probe: ${PROBE}'")
endif()

execute_process(
  COMMAND ${CMAKE_COMMAND} -E env --unset=LIB DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
          "${DOTNET}" build "${_dir}/Probe.csproj" -c Debug --nologo -nodeReuse:false -v:quiet
          "-p:DefineConstants=${PROBE}" "-p:AtlantisCSharpBuildRoot=${OUT}/${PROBE}"
          "-p:AtlantisGameplayDll=${GAMEPLAY_DLL}"
          "-p:AtlantisEngineDll=${ENGINE_DLL}"
          "-p:AtlantisGeneratorsDll=${GENERATORS_DLL}"
  WORKING_DIRECTORY "${_dir}"
  RESULT_VARIABLE _result
  OUTPUT_VARIABLE _output
  ERROR_VARIABLE _output)

if(EXPECT STREQUAL "compile")
  if(NOT _result EQUAL 0)
    message(FATAL_ERROR "${PROBE} should compile cleanly but failed:\n${_output}")
  endif()
  message(STATUS "${PROBE}: compiled cleanly with Atlantis.Engine.Generators")
else()
  if(_result EQUAL 0)
    message(FATAL_ERROR "${PROBE} compiled, but Atlantis.Engine.Generators must refuse it with ${DIAG}")
  endif()
  if(NOT _output MATCHES "Probe\\.cs\\(${_marked},[0-9]+\\): error ${DIAG}")
    message(FATAL_ERROR "${PROBE} failed, but not with ${DIAG} on Probe.cs line ${_marked}:\n${_output}")
  endif()
  string(REGEX MATCH "Probe\\.cs\\(${_marked},[0-9]+\\): error ${DIAG}" _error "${_output}")
  message(STATUS "${PROBE}: refused -- ${_error}")
endif()
