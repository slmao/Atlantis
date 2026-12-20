struct ReadbackPush {
    uint width;
    uint height;
};

[[vk::push_constant]]
ConstantBuffer<ReadbackPush> push;

[[vk::binding(0, 0)]]
Sampler2D<float4> hdrImage;

[[vk::binding(1, 0)]]
RWStructuredBuffer<float4> outPixels;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= push.width || tid.y >= push.height) return;
    outPixels[tid.y * push.width + tid.x] = hdrImage.Load(int3(int2(tid.xy), 0));
}
