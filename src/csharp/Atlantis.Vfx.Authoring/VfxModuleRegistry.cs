using System;
using System.Collections.Generic;

namespace Atlantis.Vfx.Authoring;

public enum VfxStage
{
    Spawn = 0,
    Initialize = 1,
    Update = 2,
    Output = 3,
}

public sealed record VfxFieldDescriptor(
    string Id,
    string ValueType,
    string Unit,
    double DefaultValue,
    double MinValue,
    double MaxValue,
    string Description);

public sealed record VfxModuleDescriptor(
    string TypeId,
    string DisplayName,
    VfxStage Stage,
    string[] Reads,
    string[] Writes,
    VfxFieldDescriptor[] Fields);

// Single declarative source of truth for VFX stages, modules, fields, units, and bounds (Spec 0278 R5).
public static class VfxModuleRegistry
{
    public static readonly IReadOnlyList<VfxModuleDescriptor> Modules =
    [
        new(
            "spawn.burst",
            "Burst Spawn",
            VfxStage.Spawn,
            Reads: ["clock.tick"],
            Writes: ["spawn.count"],
            Fields:
            [
                new("startTick", "int", "ticks", 0, 0, 3600, "First active tick at 60 Hz."),
                new("count", "int", "particles", 24, 0, 65536, "Burst particle count per cycle (alias: burstCount)."),
                new("capacity", "int", "particles", 64, 1, 65536, "Maximum concurrent live particles for this emitter."),
                new("triggeredOnly", "int", "0|1", 0, 0, 1, "When 1, spawns only via parent sub-emitter events."),
            ]),
        new(
            "spawn.rate",
            "Rate Spawn",
            VfxStage.Spawn,
            Reads: ["clock.tick"],
            Writes: ["spawn.count"],
            Fields:
            [
                new("ratePerSecond", "float", "particles/s", 0, 0, 10000, "Continuous emission rate."),
                new("emitDurationTicks", "int", "ticks", 0, 0, 36000, "Active rate window per loop (0 = burst only)."),
                new("loopCount", "int", "loops", 1, 0, 10000, "0 = infinite, 1 = one-shot, >1 = N loops."),
                new("loopPeriodTicks", "int", "ticks", 60, 1, 36000, "Loop period in ticks."),
            ]),
        new(
            "init.shape_velocity",
            "Shape & Velocity",
            VfxStage.Initialize,
            Reads: ["rng.stream"],
            Writes: ["particle.position", "particle.velocity"],
            Fields:
            [
                new("shapeRadius", "float", "meters", 0.0, 0.0, 100.0, "Sphere or cone base radius."),
                new("speedMin", "float", "m/s", 0.0, 0.0, 500.0, "Minimum initial speed."),
                new("speedMax", "float", "m/s", 0.0, 0.0, 500.0, "Maximum initial speed."),
                new("tiltMinRadians", "float", "radians", 0.0, -1.5708, 1.5708, "Minimum elevation tilt."),
                new("tiltMaxRadians", "float", "radians", 0.0, -1.5708, 1.5708, "Maximum elevation tilt."),
            ]),
        new(
            "init.lifetime_size",
            "Lifetime & Size",
            VfxStage.Initialize,
            Reads: ["rng.stream"],
            Writes: ["particle.lifeTicks", "particle.size", "particle.rotation"],
            Fields:
            [
                new("lifeTicks", "int", "ticks", 36, 1, 3600, "Particle lifetime in 60 Hz ticks (sets min/max)."),
                new("lifeTicksMin", "int", "ticks", 36, 1, 3600, "Minimum particle lifetime in ticks."),
                new("lifeTicksMax", "int", "ticks", 36, 1, 3600, "Maximum particle lifetime in ticks."),
                new("sizeMin", "float", "meters", 0.25, 0.001, 50.0, "Minimum particle size."),
                new("sizeMax", "float", "meters", 0.25, 0.001, 50.0, "Maximum particle size."),
            ]),
        new(
            "update.forces",
            "Forces, Turbulence, Vortex & Collision",
            VfxStage.Update,
            Reads: ["particle.position", "particle.velocity"],
            Writes: ["particle.velocity", "particle.position"],
            Fields:
            [
                new("gravityY", "float", "m/s^2", 0.0, -200.0, 200.0, "Vertical acceleration."),
                new("buoyancy", "float", "m/s^2", 0.0, -50.0, 50.0, "Upward thermal buoyancy."),
                new("drag", "float", "1/s", 0.0, 0.0, 50.0, "Exponential velocity damping coefficient."),
                new("turbulenceStrength", "float", "m/s^2", 0.0, 0.0, 100.0, "Divergence-free 3D curl-noise acceleration amplitude."),
                new("turbulenceFrequency", "float", "1/m", 1.0, 0.05, 20.0, "Spatial frequency of curl-noise turbulence."),
                new("turbulenceScrollSpeed", "float", "1/s", 0.5, 0.0, 20.0, "Temporal scroll speed of curl-noise turbulence."),
                new("vortexStrength", "float", "m/s^2", 0.0, -100.0, 100.0, "Tangential vortex swirl acceleration around emitter +Y axis."),
                new("vortexPull", "float", "m/s^2", 0.0, -100.0, 100.0, "Radial vortex pull toward emitter +Y axis."),
                new("collisionPlaneY", "float", "meters", 0.0, -500.0, 500.0, "Analytic horizontal collision plane height."),
                new("collisionBounce", "float", "0..1", 0.45, 0.0, 1.0, "Restitution coefficient on plane bounce."),
                new("collisionFriction", "float", "0..1", 0.25, 0.0, 1.0, "Tangential velocity damping on plane bounce."),
                new("collisionRadius", "float", "meters", 0.05, 0.0, 10.0, "Particle collision offset radius above plane."),
                new("depthCollisionMode", "int", "0|1|2", 0, 0, 2, "Screen-space depth buffer collision mode for GPU Compute emitters (0=Off, 1=Bounce, 2=Kill)."),
                new("depthCollisionThickness", "float", "meters", 0.35, 0.01, 10.0, "Depth surface slab thickness for screen-space depth collision."),
            ]),
        new(
            "output.sprite",
            "Sprite Renderer",
            VfxStage.Output,
            Reads: ["particle.position", "particle.velocity", "particle.size", "particle.color"],
            Writes: ["render.instance64B"],
            Fields:
            [
                new("hdrIntensity", "float", "linear", 1.0, 0.0, 64.0, "HDR linear radiance multiplier."),
                new("alpha", "float", "0..1", 1.0, 0.0, 1.0, "Base straight opacity."),
                new("stretchFactor", "float", "seconds", 0.055, 0.0, 2.0, "Velocity stretch length factor."),
                new("flipbookCols", "int", "tiles", 1, 1, 32, "Atlas columns."),
                new("flipbookRows", "int", "tiles", 1, 1, 32, "Atlas rows."),
                new("flipbookFps", "float", "fps", 0.0, 0.0, 120.0, "Flipbook playback frame rate (0 = spread frames evenly over particle lifetime)."),
                new("flipbookBlend", "int", "0|1", 0, 0, 1, "Smooth temporal cross-fade between adjacent flipbook cells."),
                new("proceduralShape", "int", "0..3", 1, 0, 3, "Sprite shape mode (0 = Texture, 1 = SoftRadialGlow, 2 = SparkStreak, 3 = SoftSmokePuff)."),
                new("textureAssetPath", "string", "relpath", 0, 0, 0, "Safe project-relative .png or .atex texture path (mutually exclusive with textureAssetGuid; null/empty clears)."),
                new("textureAssetGuid", "string", "uuid", 0, 0, 0, "Canonical catalog type=texture GUID (mutually exclusive with textureAssetPath; null/empty clears)."),
                new("textureNearestFilter", "int", "0|1", 0, 0, 1, "When 1, sample bound texture using nearest-neighbor filtering."),
                new("softFadeMeters", "float", "meters", 0.0, 0.0, 20.0, "Linear depth soft-particle intersection fade distance (0 = hard)."),
                new("lightingInfluence", "float", "0..1", 0.0, 0.0, 1.0, "Scene directional + SH sky irradiance influence (0 = unlit, 1 = full)."),
                new("fogInfluence", "float", "0..1", 0.0, 0.0, 1.0, "Scene exponential height fog influence (0 = fog-exempt, 1 = full)."),
                new("simulationTier", "int", "0|1", 0, 0, 1, "Particle simulation tier (0 = CpuDeterministic, 1 = GpuCompute)."),
                new("renderMode", "int", "0..3", 0, 0, 3, "Particle render geometry mode (0 = Billboard, 1 = StretchedBillboard, 2 = Ribbon, 3 = Mesh)."),
                new("customMeshAssetGuid", "string", "uuid", 0, 0, 0, "Canonical catalog type=mesh GUID when renderMode == Mesh (null/empty clears to procedural meshShape)."),
                new("blendMode", "int", "0|1", 0, 0, 1, "Particle blend mode (0 = PremultipliedAlpha, 1 = Additive)."),
            ]),
        new(
            "output.ribbon",
            "Ribbon / Trail Renderer",
            VfxStage.Output,
            Reads: ["emitter.transform", "clock.tick"],
            Writes: ["render.ribbonStrip48B"],
            Fields:
            [
                new("ribbonMaxPoints", "int", "points", 32, 2, 256, "Ring-buffer trail history capacity."),
                new("ribbonMinSegmentDist", "float", "meters", 0.08, 0.0, 10.0, "Minimum segment length between sampled trail points."),
                new("ribbonTeleportDist", "float", "meters", 4.0, 0.0, 1000.0, "Distance threshold breaking strip cleanly on teleport."),
                new("ribbonUvTileLength", "float", "meters", 1.0, 0.01, 100.0, "Arc length per 1.0 U tile."),
                new("ribbonWidth", "float", "meters", 0.25, 0.005, 50.0, "Base ribbon width modulated by sizeOverLifeLut."),
            ]),
    ];

    private static readonly Dictionary<string, VfxFieldDescriptor> FieldById = BuildFieldMap();

    private static Dictionary<string, VfxFieldDescriptor> BuildFieldMap()
    {
        var map = new Dictionary<string, VfxFieldDescriptor>(StringComparer.Ordinal);
        foreach (VfxModuleDescriptor mod in Modules)
        {
            foreach (VfxFieldDescriptor field in mod.Fields)
            {
                map[field.Id] = field;
            }
        }
        map["burstCount"] = map["count"];
        return map;
    }

    public static bool TryGetField(string fieldId, out VfxFieldDescriptor descriptor) =>
        FieldById.TryGetValue(fieldId, out descriptor!);

    public static string CanonicalizeField(string fieldId) => fieldId switch
    {
        "burstCount" => "count",
        _ => fieldId,
    };
}
