#include "roma_common.slang"

[[vk::push_constant]]
ConstantBuffer<RomaRotatePush> push;

[[vk::binding(0, 0)]]
StructuredBuffer<uint> bomWords;

[[vk::binding(1, 0)]]
StructuredBuffer<RomaAxisGpu> axes;

[[vk::binding(2, 0)]]
RWStructuredBuffer<uint> romaWords;

bool sampleBom(float3 p, float3 center, float3 halfExtents, uint n, uint wpc) {
    float3 q = p - center;
    if (any(abs(q) >= halfExtents)) return false;
    float3 uvw = (q + halfExtents) / (2.0 * halfExtents) * float(n);
    int3 v = clamp(int3(uvw), int3(0), int3(int(n) - 1));
    uint base = (uint(v.x) + n * uint(v.y)) * wpc;
    return ((bomWords[base + (uint(v.z) >> 5u)] >> (uint(v.z) & 31u)) & 1u) != 0u;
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
    float3 halfExtents = push.halfExtentsAndPad.x > 0.0 ? push.halfExtentsAndPad.xyz : float3(axis.centerAndHalf.w);

    float halfN = 0.5 * float(n);
    float3 xy = center + u * ((float(tid.x) + 0.5 - halfN) * du) + v * ((float(tid.y) + 0.5 - halfN) * dv);
    bool dualZ = (push.flags & 1u) != 0u;
    float3 dzOff = w * (0.25 * dw);

    uint zBase = wordIdx * 32u;
    if ((push.flags & 2u) != 0u) {
        uint zLast = min(zBase + 31u, n - 1u);
        float3 p0 = xy + w * ((float(zBase) + 0.5 - halfN) * dw);
        float3 p1 = xy + w * ((float(zLast) + 0.5 - halfN) * dw);
        float3 segPad = dualZ ? abs(dzOff) : float3(0.0);
        float3 segMin = min(p0, p1) - segPad;
        float3 segMax = max(p0, p1) + segPad;
        if (any(segMax < push.dirtyMinAndPad.xyz) || any(segMin > push.dirtyMaxAndPad.xyz)) {
            return;
        }
    }

    uint outWord = 0u;
    for (uint bit = 0u; bit < 32u; ++bit) {
        uint z = zBase + bit;
        if (z >= n) break;
        float3 a = xy + w * ((float(z) + 0.5 - halfN) * dw);
        bool occ = dualZ ? (sampleBom(a - dzOff, center, halfExtents, n, wpc) ||
                            sampleBom(a + dzOff, center, halfExtents, n, wpc))
                         : sampleBom(a, center, halfExtents, n, wpc);
        if (occ) outWord |= (1u << bit);
    }

    uint axisStride = n * n * wpc;
    uint outIdx = axisIndex * axisStride + (tid.x + n * tid.y) * wpc + wordIdx;
    romaWords[outIdx] = outWord;
}
