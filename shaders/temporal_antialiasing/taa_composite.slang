// Spec 0197 / ADR 0238 D1: kExactTexelLoad specialization constant folds
// Deferred blend copy into taa_composite without a separate shader pair.
[[vk::constant_id(0)]] const bool kExactTexelLoad = false;

struct VertexInput { [[vk::location(0)]] float2 position; };
struct Varying { float4 position : SV_Position; float2 uv : TEXCOORD0; };

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    output.position = float4(input.position, 0.0, 1.0);
    output.uv = input.position * 0.5 + 0.5;
    return output;
}

[[vk::binding(0, 0)]] Sampler2D<float4> resolvedColor;

[shader("fragment")]
float4 fragmentMain(Varying input) : SV_Target {
    if (kExactTexelLoad) {
        return resolvedColor.Load(int3(int2(input.position.xy), 0));
    }
    return float4(resolvedColor.SampleLevel(input.uv, 0).rgb, 1.0);
}
