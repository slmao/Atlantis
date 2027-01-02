// Spec 0391 B2/B3: Test-only GPU harness invoking production roma_trace.slang and surfelStableKey directly.
#include "../../shaders/diffuse_gi/surfel_common.slang"
#include "../../shaders/diffuse_gi/roma_trace.slang"

struct RomaTraceTestPush {
    uint rayCount;
    uint n;
    uint wpc;
    uint pad;
};

struct RomaTraceTestRay {
    float4 originAndTMax;       // xyz = origin (or pos for mode 2), w = tMaxLimit
    float4 dirAndVoxelH;        // xyz = dir (or targetPt for mode 1), w = voxelH
    float4 centerAndMode;       // xyz = center, w = asfloat(mode: 0=DDA, 1=areaShadow, 2=surfelStableKey)
    float4 halfExtentsAndMeta;  // xyz = halfExtents, w = asfloat(maxSteps, or packedNormal for mode 2)
};

struct RomaTraceTestOut {
    uint status;          // RomaTraceHit.status, or surfelStableKey result in mode 2
    float tWorld;
    uint originOccupied;  // 0 or 1
    float shadowVis;      // traceAreaLightBomShadow output in mode 1
    int3 cell;
    uint pad;
};

[[vk::push_constant]] ConstantBuffer<RomaTraceTestPush> push;
[[vk::binding(0, 0)]] StructuredBuffer<uint> bomWords;
[[vk::binding(1, 0)]] StructuredBuffer<RomaTraceTestRay> rays;
[[vk::binding(2, 0)]] RWStructuredBuffer<RomaTraceTestOut> results;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    uint i = tid.x;
    if (i >= push.rayCount) return;
    RomaTraceTestRay r = rays[i];
    uint mode = asuint(r.centerAndMode.w);
    RomaTraceTestOut o;
    o.status = 0u;
    o.tWorld = 0.0;
    o.originOccupied = 0u;
    o.shadowVis = 0.0;
    o.cell = int3(0, 0, 0);
    o.pad = 0u;
    if (mode == 0u) {
        RomaTraceHit h = traceBomDdaBounded(
            bomWords, r.centerAndMode.xyz, r.halfExtentsAndMeta.xyz,
            push.n, push.wpc, r.originAndTMax.xyz, r.dirAndVoxelH.xyz,
            asuint(r.halfExtentsAndMeta.w), r.originAndTMax.w);
        o.status = h.status;
        o.tWorld = h.tWorld;
        o.originOccupied = h.originOccupied ? 1u : 0u;
        o.cell = h.cell;
    } else if (mode == 1u) {
        o.shadowVis = traceAreaLightBomShadow(
            bomWords, r.centerAndMode.xyz, r.halfExtentsAndMeta.xyz,
            push.n, push.wpc, r.originAndTMax.xyz, r.dirAndVoxelH.xyz,
            r.dirAndVoxelH.w, asuint(r.halfExtentsAndMeta.w));
    } else if (mode == 2u) {
        o.status = surfelStableKey(r.originAndTMax.xyz, asuint(r.halfExtentsAndMeta.w));
    }
    results[i] = o;
}
