#define ATLANTIS_SSGI 1
#include "../../shaders/minimal_renderer/minimal_mesh.slang"

[shader("fragment")]
DiffuseGiOutput writeThreeColors(Varying input) {
    return { float4(input.color.r, 0.0, 0.0, 1.0),
             float4(0.0, input.color.g, 0.0, 1.0),
             float4(0.0, 0.0, input.color.b, 1.0) };
}
