# Plan 0058 P7 (Spec 0058 R1, R7; ADR-0112 D4, ADR-0113 D2): the Atlantis C#
# SDK's library, built by `dotnet build` (cmake/AtlantisDotnet.cmake). Its
# generated bindings (Atlantis.Gameplay/Generated/World.g.cs) are committed,
# never generated at build time.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_gameplay
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay/Atlantis.Gameplay.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay")
set(ATLANTIS_CSHARP_GAMEPLAY_DLL "${atlantis_csharp_gameplay_DLL}" PARENT_SCOPE)

# Spec 0237 / ADR 0278: pure-managed zero-NuGet UI Core and Authoring split.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_ui_core
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core/Atlantis.Ui.Core.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core")
set(ATLANTIS_CSHARP_UI_CORE_DLL "${atlantis_csharp_ui_core_DLL}" PARENT_SCOPE)

atlantis_add_dotnet_project(
  NAME atlantis_csharp_ui_authoring
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Authoring/Atlantis.Ui.Authoring.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core"
  DEPENDS atlantis_csharp_ui_core)
set(ATLANTIS_CSHARP_UI_AUTHORING_DLL "${atlantis_csharp_ui_authoring_DLL}" PARENT_SCOPE)

atlantis_add_dotnet_project(
  NAME atlantis_csharp_ui_cli
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Cli/Atlantis.Ui.Cli.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Cli"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core"
  DEPENDS atlantis_csharp_ui_authoring)
set(ATLANTIS_CSHARP_UI_CLI_DLL "${atlantis_csharp_ui_cli_DLL}" PARENT_SCOPE)

# Spec 0271 / ADR 0308: pure-managed zero-NuGet animation co-authoring library (never referenced by runtime/game projects).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_animation_authoring
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Authoring/Atlantis.Animation.Authoring.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Authoring")
set(ATLANTIS_CSHARP_ANIMATION_AUTHORING_DLL "${atlantis_csharp_animation_authoring_DLL}" PARENT_SCOPE)

# Spec 0291 / ADR 0327: pure-managed zero-NuGet VFX co-authoring library & CLI (never referenced by runtime/game projects).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_vfx_authoring
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Authoring/Atlantis.Vfx.Authoring.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Authoring")
set(ATLANTIS_CSHARP_VFX_AUTHORING_DLL "${atlantis_csharp_vfx_authoring_DLL}" PARENT_SCOPE)

atlantis_add_dotnet_project(
  NAME atlantis_csharp_vfx_cli
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Cli/Atlantis.Vfx.Cli.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Cli"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Vfx.Authoring"
  DEPENDS atlantis_csharp_vfx_authoring)
set(ATLANTIS_CSHARP_VFX_CLI_DLL "${atlantis_csharp_vfx_cli_DLL}" PARENT_SCOPE)
# Spec 0205 / ADR 0246: AOT/trim-safe local managed host assembly (sole assembly allowed native interop under Native/).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_engine
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine/Atlantis.Engine.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core"
  DEPENDS atlantis_csharp_gameplay atlantis_csharp_ui_core)
set(ATLANTIS_CSHARP_ENGINE_DLL "${atlantis_csharp_engine_DLL}" PARENT_SCOPE)

# Spec 0277 / ADR 0314: zero-NuGet headless CLI for animation controller validation, compilation, packaging, simulation, and Engine package replay.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_animation_cli
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Cli/Atlantis.Animation.Cli.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Cli"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Animation.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Engine"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Ui.Core"
  DEPENDS atlantis_csharp_animation_authoring atlantis_csharp_engine)
set(ATLANTIS_CSHARP_ANIMATION_CLI_DLL "${atlantis_csharp_animation_cli_DLL}" PARENT_SCOPE)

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

# Spec 0351 / ADR 0385 (P1-C): runtime-safe pure-managed rules core shared by GameLogic and authoring tools.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_rules_core
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core/Atlantis.Rules.Core.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_gameplay)
set(ATLANTIS_CSHARP_RULES_CORE_DLL "${atlantis_csharp_rules_core_DLL}" PARENT_SCOPE)

# Spec 0331 / ADR 0365 (P0-B): isolated offline snapshot workspace authoring library & CLI (zero Atlantis.Engine dependency).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_experiment_authoring
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Authoring/Atlantis.Experiment.Authoring.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_gameplay atlantis_csharp_rules_core)
set(ATLANTIS_CSHARP_EXPERIMENT_AUTHORING_DLL "${atlantis_csharp_experiment_authoring_DLL}" PARENT_SCOPE)

# Spec 0347 / ADR 0381 (P1-A): pure-managed zero-NuGet Three.js WebExporter & intent importer (never referenced by runtime/game projects).
atlantis_add_dotnet_project(
  NAME atlantis_csharp_webexport_authoring
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Authoring/Atlantis.WebExport.Authoring.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_experiment_authoring atlantis_csharp_rules_core)
set(ATLANTIS_CSHARP_WEBEXPORT_AUTHORING_DLL "${atlantis_csharp_webexport_authoring_DLL}" PARENT_SCOPE)

# Spec 0367 / ADR 0399 (Path A): pure-managed zero-NuGet Three.js prototype bridge & multi-policy parity gate.
atlantis_add_dotnet_project(
  NAME atlantis_csharp_prototype_bridge
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.PrototypeBridge/Atlantis.PrototypeBridge.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.PrototypeBridge"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_webexport_authoring atlantis_csharp_experiment_authoring atlantis_csharp_rules_core)
set(ATLANTIS_CSHARP_PROTOTYPE_BRIDGE_DLL "${atlantis_csharp_prototype_bridge_DLL}" PARENT_SCOPE)

atlantis_add_dotnet_project(
  NAME atlantis_csharp_experiment_cli
  PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Cli/Atlantis.Experiment.Cli.csproj"
  SOURCE_DIRS "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Cli"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.PrototypeBridge"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.WebExport.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Experiment.Authoring"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Rules.Core"
              "${CMAKE_CURRENT_SOURCE_DIR}/Atlantis.Gameplay"
  DEPENDS atlantis_csharp_prototype_bridge atlantis_csharp_experiment_authoring atlantis_csharp_webexport_authoring atlantis_csharp_rules_core)
set(ATLANTIS_CSHARP_EXPERIMENT_CLI_DLL "${atlantis_csharp_experiment_cli_DLL}" PARENT_SCOPE)
