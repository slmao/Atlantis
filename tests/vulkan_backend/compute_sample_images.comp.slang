[[vk::binding(0, 0)]]
Sampler2D hdrTex;

[[vk::binding(1, 0)]]
Sampler2D depthTex;

[[vk::binding(2, 0)]]
RWStructuredBuffer<float4> outSamples;

[shader("compute")]
[numthreads(1, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    if (tid.x != 0u) return;
    float3 hdr = hdrTex.SampleLevel(float2(0.5, 0.5), 0.0).rgb;
    float depth = depthTex.SampleLevel(float2(0.5, 0.5), 0.0).r;
    outSamples[0] = float4(hdr, depth);
}
