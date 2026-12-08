#include "../../shaders/screen_space_diffuse_gi/ssgi_common.slang"

[[vk::binding(0, 0)]] Sampler2D<float4> firstColor;
[[vk::binding(1, 0)]] Sampler2D<float4> secondColor;
[[vk::binding(2, 0)]] Sampler2D<float4> thirdColor;
[[vk::binding(3, 0)]] Sampler2D<float> depth;

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    const int2 pixel = int2(position.xy);
    const bool written = pixel.x < int(settings.extent.x) / 2;
    const float4 first = written ? float4(0.25, 0.0, 0.0, 1.0) : float4(0.125, 0.25, 0.375, 0.5);
    const float4 second = written ? float4(0.0, 0.5, 0.0, 1.0) : float4(0.0);
    const float4 third = written ? float4(0.0, 0.0, 0.75, 1.0) : float4(0.0);
    const int3 address = int3(pixel, 0);
    return float4(all(firstColor.Load(address) == first), all(secondColor.Load(address) == second),
                  all(thirdColor.Load(address) == third), depth.Load(address) == (written ? 0.25 : 0.75));
}
