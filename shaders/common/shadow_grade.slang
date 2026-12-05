// ADR 0209: a camera's display-linear shadow band, after Reinhard.
float3 applyShadowGrade(float3 rgb, float strength, float lower, float upper) {
    const float3 yWeights = float3(0.2126, 0.7152, 0.0722);
    float y = dot(rgb, yWeights);
    if (y <= lower || y >= upper)
        return rgb;
    float t = (y - lower) / (upper - lower);
    float weight = smoothstep(0.0, 0.25, t) * (1.0 - smoothstep(0.5, 1.0, t)) * strength;
    float3 cool = rgb * float3(0.38, 1.15, 1.75);
    return lerp(rgb, cool * (y / dot(cool, yWeights)), weight);
}
