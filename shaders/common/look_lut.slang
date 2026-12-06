// ADR-0215: sample inside two adjacent blue slices of the linear RGB atlas.
[[vk::binding(1, 0)]]
Sampler2D lookLut;

float3 applyLookLut(float3 color, float strength) {
    float3 grid = saturate(color) * 32.0;
    float lo = floor(grid.b);
    float hi = min(lo + 1.0, 32.0);
    float2 scale = float2(1089.0, 33.0);
    float2 center = grid.rg + 0.5;
    float3 a = lookLut.SampleLevel((center + float2(lo * 33.0, 0.0)) / scale, 0.0).rgb;
    float3 b = lookLut.SampleLevel((center + float2(hi * 33.0, 0.0)) / scale, 0.0).rgb;
    return lerp(color, lerp(a, b, grid.b - lo), strength);
}
