# Core-only native 3D physics module encapsulating Jolt Physics privately (Spec 0344 R2 / ADR 0378 D2; P5 Spec 0361).
find_package(Threads REQUIRED)

add_library(atlantis_physics STATIC
  src/character_controller.cpp
  src/joint_constraints.cpp
  src/jolt_runtime.cpp
  src/physics_batch.cpp
  src/physics_world.cpp
  src/ragdoll_and_vehicle.cpp
  src/shape_cooking.cpp
  src/snapshot_and_digest.cpp
)
add_library(Atlantis::Physics ALIAS atlantis_physics)

target_include_directories(atlantis_physics
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
)

target_link_libraries(atlantis_physics
  PUBLIC
    Atlantis::Core
  PRIVATE
    atlantis_compiler_warnings
    Threads::Threads
)

if(ATLANTIS_ENABLE_PHYSICS_JOLT)
  target_compile_definitions(atlantis_physics PRIVATE ATLANTIS_PHYSICS_HAS_JOLT=1)
  target_link_libraries(atlantis_physics PRIVATE Jolt::Jolt)
else()
  target_compile_definitions(atlantis_physics PRIVATE ATLANTIS_PHYSICS_HAS_JOLT=0)
endif()
