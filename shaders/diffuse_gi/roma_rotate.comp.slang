#include "roma_common.slang"

[[vk::push_constant]]
ConstantBuffer<RomaRotatePush> push;

[[vk::binding(0, 0)]]
StructuredBuffer<uint> bomWords;

[[vk::binding(1, 0)]]
StructuredBuffer<RomaAxisGpu> axes;

[[vk::binding(2, 0)]]
RWStructuredBuffer<uint> romaWords;

bool sampleBom(float3 p, float3 center, float halfExtent, uint n, uint wpc) {
    float3 q = p - center;
    if (abs(q.x) >= halfExtent || abs(q.y) >= halfExtent || abs(q.z) >= halfExtent) return false;
    float invH = float(n) / (2.0 * halfExtent);
    int x = clamp(int((q.x + halfExtent) * invH), 0, int(n) - 1);
    int y = clamp(int((q.y + halfExtent) * invH), 0, int(n) - 1);
    int z = clamp(int((q.z + halfExtent) * invH), 0, int(n) - 1);
    uint base = (uint(x) + n * uint(y)) * wpc;
    return ((bomWords[base + (uint(z) >> 5u)] >> (uint(z) & 31u)) & 1u) != 0u;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    uint n = push.resolution;
    uint wpc = push.wordsPerColumn;
    if (tid.x >= n || tid.y >= n || wpc == 0u) return;

    uint axisIndex = tid.z / wpc;
    uint wordIdx = tid.z % wpc;
    if (axisIndex >= 16u || ((push.axisMask >> axisIndex) & 1u) == 0u) return;

    RomaAxisGpu axis = axes[axisIndex];
    float3 u = axis.uAndDu.xyz;
    float3 v = axis.vAndDv.xyz;
    float3 w = axis.wAndDw.xyz;
    float du = axis.uAndDu.w;
    float dv = axis.vAndDv.w;
    float dw = axis.wAndDw.w;
    float3 center = axis.centerAndHalf.xyz;
    float halfExtent = axis.centerAndHalf.w;

    float halfN = 0.5 * float(n);
    float3 xy = center + u * ((float(tid.x) + 0.5 - halfN) * du) + v * ((float(tid.y) + 0.5 - halfN) * dv);
    bool dualZ = (push.flags & 1u) != 0u;
    float3 dzOff = w * (0.25 * dw);

    uint outWord = 0u;
    uint zBase = wordIdx * 32u;
    for (uint bit = 0u; bit < 32u; ++bit) {
        uint z = zBase + bit;
        if (z >= n) break;
        float3 a = xy + w * ((float(z) + 0.5 - halfN) * dw);
        bool occ = dualZ ? (sampleBom(a - dzOff, center, halfExtent, n, wpc) ||
                            sampleBom(a + dzOff, center, halfExtent, n, wpc))
                         : sampleBom(a, center, halfExtent, n, wpc);
        if (occ) outWord |= (1u << bit);
    }

    uint axisStride = n * n * wpc;
    uint outIdx = axisIndex * axisStride + (tid.x + n * tid.y) * wpc + wordIdx;
    romaWords[outIdx] = outWord;
}
