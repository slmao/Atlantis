struct OpaqueRecords {
    float4 surface : SV_Target0;
    float4 shading : SV_Target1;
    float4 payload : SV_Target2;
};

float2 nonZeroSign(float2 x) {
    return float2(x.x < 0.0 ? -1.0 : 1.0, x.y < 0.0 ? -1.0 : 1.0);
}

float2 encodeOctahedralNormal(float3 normal) {
    normal /= abs(normal.x) + abs(normal.y) + abs(normal.z);
    float2 oct = normal.z < 0.0 ? (1.0 - abs(normal.yx)) * nonZeroSign(normal.xy) : normal.xy;
    return oct * 0.5 + 0.5;
}

float3 decodeOctahedralNormal(float2 encoded) {
    float2 oct = encoded * 2.0 - 1.0;
    float3 normal = float3(oct, 1.0 - abs(oct.x) - abs(oct.y));
    if (normal.z < 0.0) normal.xy = (1.0 - abs(normal.yx)) * nonZeroSign(normal.xy);
    return normalize(normal);
}
