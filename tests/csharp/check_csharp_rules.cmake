# Plan 0058 P9 / Spec 0205 R5 / ADR 0246 D3: C# governance checks (run with or without .NET):
# - zero NuGet PackageReference in any repo or template .csproj/.props;
# - NuGet.config clears its package sources and adds none;
# - native interop (DllImport, LibraryImport, NativeLibrary, extern, unsafe, fixed) is
#   forbidden everywhere except the quarantined src/csharp/Atlantis.Engine/Native/ folder;
# - generated bindings and conformance vectors are eol=lf.
if(NOT ATLANTIS_SOURCE_DIR)
  message(FATAL_ERROR "pass -DATLANTIS_SOURCE_DIR=<repository root>")
endif()

set(_failures "")

file(GLOB_RECURSE _projects
  "${ATLANTIS_SOURCE_DIR}/src/csharp/*.csproj" "${ATLANTIS_SOURCE_DIR}/src/csharp/*.props"
  "${ATLANTIS_SOURCE_DIR}/examples/csharp/*.csproj" "${ATLANTIS_SOURCE_DIR}/examples/csharp/*.props"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/*.csproj" "${ATLANTIS_SOURCE_DIR}/tests/csharp/*.props"
  "${ATLANTIS_SOURCE_DIR}/templates/blank_csharp/*.csproj" "${ATLANTIS_SOURCE_DIR}/templates/blank_csharp/*.props")
list(APPEND _projects "${ATLANTIS_SOURCE_DIR}/Directory.Build.props")
list(LENGTH _projects _project_count)
if(_project_count LESS 3)
  string(APPEND _failures "  expected the C# projects and Directory.Build.props, found ${_project_count} file(s)\n")
endif()
foreach(_file IN LISTS _projects)
  file(READ "${_file}" _text)
  if(_text MATCHES "<(PackageReference|PackageVersion|PackageDownload)[ \t\r\n/>]")
    string(APPEND _failures "  ${_file}: a NuGet package reference\n")
  endif()
endforeach()

file(READ "${ATLANTIS_SOURCE_DIR}/NuGet.config" _nuget)
if(NOT _nuget MATCHES "<packageSources>[ \t\r\n]*<clear[ \t]*/>[ \t\r\n]*</packageSources>")
  string(APPEND _failures "  NuGet.config: packageSources must hold <clear /> and nothing else\n")
endif()
if(_nuget MATCHES "<add ")
  string(APPEND _failures "  NuGet.config: adds a source or setting\n")
endif()

file(GLOB_RECURSE _sources
  "${ATLANTIS_SOURCE_DIR}/src/csharp/*.cs"
  "${ATLANTIS_SOURCE_DIR}/examples/csharp/*.cs"
  "${ATLANTIS_SOURCE_DIR}/templates/blank_csharp/src/*.cs"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/TidefrontOracle/*.cs"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/Atlantis.Experiment.Tests/*.cs"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/Atlantis.WebExport.Tests/*.cs"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/Atlantis.Rules.Tests/*.cs"
  "${ATLANTIS_SOURCE_DIR}/tests/csharp/Atlantis.Playtest.Tests/*.cs")
list(FILTER _sources EXCLUDE REGEX "/(bin|obj)/")
list(FILTER _sources EXCLUDE REGEX "/src/csharp/Atlantis\\.Engine/Native/[^/]+\\.cs$")
list(LENGTH _sources _source_count)
if(_source_count LESS 5)
  string(APPEND _failures "  expected the pure-managed C# sources, found ${_source_count} file(s)\n")
endif()
foreach(_file IN LISTS _sources)
  file(READ "${_file}" _text)
  if(_text MATCHES "DllImport|LibraryImport|NativeLibrary|[ \t]extern[ \t]|unsafe[ \t\r\n{]|fixed[ \t]*\\(")
    string(APPEND _failures "  ${_file}: native interop or unsafe code outside Atlantis.Engine/Native/\n")
  endif()
endforeach()

file(READ "${ATLANTIS_SOURCE_DIR}/.gitattributes" _attributes)
foreach(_rule IN ITEMS "*.g.cs text eol=lf" "tests/csharp/conformance/*.jsonl text eol=lf")
  string(FIND "${_attributes}" "${_rule}" _at)
  if(_at EQUAL -1)
    string(APPEND _failures "  .gitattributes: missing \"${_rule}\"\n")
  endif()
endforeach()

# Spec 0237 / ADR 0278 D1, Spec 0271 / ADR 0308 D1 & Spec 0278 / ADR 0315 D5: runtime/game projects must never reference Authoring/Cli assemblies.
file(GLOB_RECURSE _runtime_projects
  "${ATLANTIS_SOURCE_DIR}/src/csharp/Atlantis.Engine/*.csproj"
  "${ATLANTIS_SOURCE_DIR}/src/csharp/Atlantis.Android/*.csproj"
  "${ATLANTIS_SOURCE_DIR}/examples/csharp/*.csproj"
  "${ATLANTIS_SOURCE_DIR}/templates/blank_csharp/*.csproj")
foreach(_file IN LISTS _runtime_projects)
  file(READ "${_file}" _text)
  if(_text MATCHES "Atlantis\\.(Ui|Animation|Vfx|Experiment|WebExport)\\.(Authoring|Cli)")
    string(APPEND _failures "  ${_file}: forbidden authoring reference in runtime/game project (ADR 0278 / ADR 0308 / ADR 0315 / ADR 0365 / ADR 0381)\n")
  endif()
endforeach()

if(_failures)
  message(FATAL_ERROR "C# rules (Plan 0058 J9 / ADR 0246 D3) violated:\n${_failures}")
endif()
message(STATUS "C# rules (ADR 0246 D3): ${_project_count} project file(s), ${_source_count} pure-managed source file(s) -- no NuGet, interop quarantined, eol=lf")
