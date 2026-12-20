struct VsIn {
    float2 pos : POSITION;
};

struct VsOut {
    float4 pos : SV_Position;
};

[[vk::binding(10, 0)]]
StructuredBuffer<uint> values;

[shader("vertex")]
VsOut vertexMain(VsIn v) {
    VsOut o;
    o.pos = float4(v.pos, 0.0, 1.0);
    return o;
}

[shader("fragment")]
float4 fragmentMain(VsOut i) : SV_Target {
    return float4(float(values[0] & 0xFFu) / 255.0,
                  float(values[1] & 0xFFu) / 255.0,
                  float(values[2] & 0xFFu) / 255.0,
                  1.0);
}
