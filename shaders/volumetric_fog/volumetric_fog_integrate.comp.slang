// Spec 0349 / ADR 0383: Front-to-back analytical Beer-Lambert slice integration across 64 Froxel depth slices.
#include "volumetric_fog_common.slang"

[[vk::binding(0, 0)]] StructuredBuffer<VolumetricFogParams> fogParamsBuf;
[[vk::binding(1, 0)]] StructuredBuffer<uint2> currScatteringGrid;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint2> integratedFroxelGrid;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 tid : SV_DispatchThreadID) {
    VolumetricFogParams fp = fogParamsBuf[0];
    uint3 dims = fp.gridAndFrame.xyz;
    if (tid.x >= dims.x || tid.y >= dims.y) return;

    float zNear = fp.projParams.z;
    float zFar = fp.camPosAndMaxDist.w;

    float3 accumScatter = float3(0.0);
    float accumTransmittance = 1.0;
    float zStart = zNear;

    for (uint z = 0u; z < dims.z; ++z) {
        float zEnd = volFogSliceToDepth(float(z + 1u), dims.z, zNear, zFar);
        float dz = max(zEnd - zStart, 1e-4);
        zStart = zEnd;

        uint idx = volFogIndex(tid.x, tid.y, z, dims);
        float4 cell = max(unpackHalf4(currScatteringGrid[idx]), float4(0.0));
        float3 S = cell.rgb;
        float sigmaT = cell.a;

        float sliceT = exp(-sigmaT * dz);
        // Energy-conserving analytical Frostbite integral with smooth small-extinction limit.
        float3 sliceS = (sigmaT > 1e-4) ? (S - S * sliceT) / sigmaT : (S * dz);

        accumScatter += accumTransmittance * sliceS;
        accumTransmittance = clamp(accumTransmittance * sliceT, 0.0, 1.0);

        float4 packedOut = float4(max(accumScatter, float3(0.0)), accumTransmittance);
        if (!all(isfinite(packedOut))) packedOut = float4(0.0, 0.0, 0.0, 1.0);
        integratedFroxelGrid[idx] = packHalf4(packedOut);
    }
}
