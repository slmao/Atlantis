# Plan 0058 P7 (Spec 0058 R1, R7; ADR-0112 D4, ADR-0113 D2): the Atlantis C#
# SDK's library, built by `dotnet build` (cmake/AtlantisDotnet.cmake). Its
# generated bindings (Atlantis.Gameplay/Generated/World.g.cs) are committed,
# never generated at build time.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_gameplay
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay/Atlantis.Gameplay.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay")
set(ATLANTIS_CSHARP_GAMEPLAY_DLL "${atlantis_csharp_gameplay_DLL}" PARENT_SCOPE)

# Spec 0205 / ADR 0246: AOT/trim-safe local managed host assembly (sole assembly allowed native interop under Native/).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_engine
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine/Atlantis.Engine.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_gameplay)
set(ATLANTIS_CSHARP_ENGINE_DLL "${atlantis_csharp_engine_DLL}" PARENT_SCOPE)

# Spec 0208 / ADR 0249: zero-NuGet Roslyn IIncrementalGenerator for [AtlantisComponent] layout & schema.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_engine_generators
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Generators/Atlantis.Engine.Generators.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine.Generators"
  DEPENDS atlantis_csharp_engine)
set(ATLANTIS_CSHARP_ENGINE_GENERATORS_DLL "${atlantis_csharp_engine_generators_DLL}" PARENT_SCOPE)

# Spec 0218 / ADR 0259: zero-NuGet managed validator/canonicalizer for atlantis.scene_components/1.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_components_cli
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.ComponentsCli/Atlantis.ComponentsCli.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.ComponentsCli"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_engine)
set(ATLANTIS_CSHARP_COMPONENTS_CLI_DLL "${atlantis_csharp_components_cli_DLL}" PARENT_SCOPE)
