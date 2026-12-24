float3 cofactorNormal(float4x4 objectToWorld, float3 n) {
    float3x3 columns = transpose((float3x3)objectToWorld);
    float3 c0 = columns[0];
    float3 c1 = columns[1];
    float3 c2 = columns[2];
    float3 c1xc2 = cross(c1, c2);
    float3 normal = c1xc2 * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return dot(c0, c1xc2) < 0.0 ? -normal : normal;
}

[shader("vertex")]
Varying vertexMain(VertexInput input) {
    Varying output;
    float4 worldPos4 = mul(material.objectToWorld, float4(input.position, 1.0));
    float3 rootWorld = mul(material.objectToWorld, float4(0.0, 0.0, 0.0, 1.0)).xyz;
    worldPos4.xyz = applyVegetationWind(worldPos4.xyz, input.position, rootWorld, camera.vegetationWind,
                                        material.windAmplitude, material.windHeightAnchor, material.windFrequency);
    output.position = mul(camera.projection, mul(camera.view, worldPos4));
    output.worldPosition = worldPos4.xyz;
    output.worldNormal = cofactorNormal(material.objectToWorld, input.normal);
    output.uv = input.uv;
#if PROBE_NORMAL
    output.worldTangent = mul((float3x3)material.objectToWorld, input.tangent.xyz);
    output.tangentHandedness = input.tangent.w;
#endif
    return output;
}
