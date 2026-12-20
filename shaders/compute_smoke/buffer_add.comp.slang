struct SmokePush {
    uint count;
    uint addend;
};

[[vk::push_constant]]
ConstantBuffer<SmokePush> push;

[[vk::binding(0, 0)]]
StructuredBuffer<uint> inputData;

[[vk::binding(1, 0)]]
RWStructuredBuffer<uint> outputData;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    if (tid.x >= push.count) return;
    outputData[tid.x] = inputData[tid.x] + push.addend;
}
