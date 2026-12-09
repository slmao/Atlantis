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
#if defined(ATLANTIS_DEFERRED_COPY)
    return resolvedColor.Load(int3(int2(input.position.xy), 0));
#else
    return float4(resolvedColor.SampleLevel(input.uv, 0).rgb, 1.0);
#endif
}
