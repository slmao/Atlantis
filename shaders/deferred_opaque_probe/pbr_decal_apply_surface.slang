// Spec 0352 / ADR 0386: In-place composite of premultiplied DBuffer albedo onto G-Buffer records[0].
// Paired with ColorBlendMode::PremultipliedAlphaRgbOnly to preserve baked geometry AO in records[0].a.

[[vk::binding(0, 0)]] Sampler2D<float4> dbufAlbedo;

[shader("fragment")]
float4 fragmentMain(float4 position : SV_Position) : SV_Target {
    float4 d = dbufAlbedo.Load(int3(int2(position.xy), 0));
    if (d.a <= 1e-4) {
        discard;
    }
    return d;
}
