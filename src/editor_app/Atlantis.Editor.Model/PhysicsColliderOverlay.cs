using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public sealed record PhysicsColliderOverlayEntity(
    EntityGuid Entity,
    IReadOnlyList<GameplayComponentData> Components,
    bool Selected,
    byte? AncestorMotionType = null);

public sealed record PhysicsColliderOverlayBuildResult(
    OverlayGroup? Group,
    int ColliderCount,
    int SegmentCount,
    int InvalidTransformCount);

// Pure-managed, zero-Jolt edit-time collider wireframe builder projecting built-in 3D & legacy colliders
// into the existing ViewportOverlay surface (Spec 0350 R5 / ADR 0384 D5).
public static class PhysicsColliderOverlay
{
    public const int MaxTotalSegments = 8192;
    public const int MaxSegmentsPerMesh = 512;
    private const int CircleSteps = 24;
    private const float MinScale = 1e-4f;
    private const float ShearTolerance = 1e-3f;
    private const float UniformScaleTolerance = 1e-4f;

    public static readonly OverlayColor StaticColor = new(0.22f, 0.90f, 0.42f, 0.92f);
    public static readonly OverlayColor DynamicColor = new(0.24f, 0.72f, 1.00f, 0.95f);
    public static readonly OverlayColor KinematicColor = new(1.00f, 0.74f, 0.22f, 0.95f);
    public static readonly OverlayColor TriggerColor = new(0.96f, 0.36f, 0.92f, 0.94f);
    public static readonly OverlayColor CharacterColor = new(0.18f, 0.96f, 0.88f, 0.96f);
    public static readonly OverlayColor JointColor = new(1.00f, 0.78f, 0.16f, 0.96f);
    public static readonly OverlayColor JointAxisColor = new(0.22f, 0.92f, 1.00f, 0.96f);
    public static readonly OverlayColor VehicleColor = new(0.28f, 0.94f, 0.56f, 0.96f);
    public static readonly OverlayColor VehicleStrutColor = new(1.00f, 0.86f, 0.20f, 0.96f);
    public static readonly OverlayColor InvalidColor = new(0.98f, 0.22f, 0.22f, 0.98f);

    public static PhysicsColliderOverlayBuildResult Build(
        IReadOnlyList<(PhysicsColliderOverlayEntity Entry, float[] WorldMatrix)> entities,
        Func<AssetGuid, string?>? resolveMeshArtifactPath = null)
    {
        if (entities is null || entities.Count == 0)
            return new PhysicsColliderOverlayBuildResult(null, 0, 0, 0);

        var entityPoses = new Dictionary<EntityGuid, (Vector3 Pos, Quaternion Rot, Vector3 Scale, bool Valid)>(entities.Count);
        foreach (var (entry, world) in entities)
        {
            if (world is not { Length: >= 16 }) continue;
            bool ok = TryDecomposeColumnMajor(world, out Vector3 p, out Quaternion r, out Vector3 s);
            entityPoses[entry.Entity] = (ok ? p : new Vector3(world[12], world[13], world[14]), r, s, ok);
        }

        var segments = new List<OverlaySegment>(Math.Min(MaxTotalSegments, entities.Count * 24));
        int colliderCount = 0;
        int invalidCount = 0;

        foreach (var (entry, world) in entities)
        {
            if (world is not { Length: >= 16 } || entry.Components.Count == 0) continue;

            byte? ownMotionType = TryReadMotionType(entry.Components);
            byte effectiveMotion = ownMotionType ?? entry.AncestorMotionType ?? 0; // 0 = Static, 1 = Dynamic, 2 = Kinematic
            bool worldValid = TryDecomposeColumnMajor(world, out Vector3 worldPos, out Quaternion worldRot, out Vector3 worldScale);
            float lineWidth = entry.Selected ? 2.2f : 1.4f;
            var fallbackOrigin = new Vector3(world[12], world[13], world[14]);

            foreach (GameplayComponentData comp in entry.Components)
            {
                if (segments.Count >= MaxTotalSegments) break;

                if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    bool isTrigger = ReadBool(comp, "IsTrigger", false);
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    Vector3 half = ReadVec3(comp, "HalfExtents", new Vector3(0.5f));
                    bool valid = worldValid && half.X > 0.0f && half.Y > 0.0f && half.Z > 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = ChooseColor(valid, isTrigger, effectiveMotion);
                    if (worldValid)
                        EmitOrientedBox(segments, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot, half * worldScale, color, lineWidth);
                    else
                        EmitAxisAlignedFallback(segments, fallbackOrigin + center, Vector3.Max(Vector3.Abs(half), new Vector3(0.25f)), InvalidColor, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    bool isTrigger = ReadBool(comp, "IsTrigger", false);
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    float radius = ReadFloat(comp, "Radius", 0.5f);
                    bool uniform = worldValid && IsUniformScale(worldScale);
                    bool valid = uniform && radius > 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = ChooseColor(valid, isTrigger, effectiveMotion);
                    if (worldValid)
                    {
                        float maxS = MathF.Max(worldScale.X, MathF.Max(worldScale.Y, worldScale.Z));
                        EmitSphere(segments, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot, MathF.Max(1e-3f, radius * maxS), color, lineWidth);
                    }
                    else
                    {
                        EmitAxisAlignedFallback(segments, fallbackOrigin + center, new Vector3(MathF.Max(0.25f, MathF.Abs(radius))), InvalidColor, lineWidth);
                    }
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    bool isTrigger = ReadBool(comp, "IsTrigger", false);
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    float radius = ReadFloat(comp, "Radius", 0.5f);
                    float halfHeight = ReadFloat(comp, "HalfHeight", 0.5f);
                    bool uniform = worldValid && IsUniformScale(worldScale);
                    bool valid = uniform && radius > 0.0f && halfHeight > 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = ChooseColor(valid, isTrigger, effectiveMotion);
                    if (worldValid)
                    {
                        float maxS = MathF.Max(worldScale.X, MathF.Max(worldScale.Y, worldScale.Z));
                        EmitCapsule(segments, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot,
                            MathF.Max(1e-3f, radius * maxS), MathF.Max(1e-3f, halfHeight * maxS), color, lineWidth);
                    }
                    else
                    {
                        EmitAxisAlignedFallback(segments, fallbackOrigin + center, new Vector3(MathF.Max(0.25f, radius), MathF.Max(0.25f, halfHeight + radius), MathF.Max(0.25f, radius)), InvalidColor, lineWidth);
                    }
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    bool isTrigger = ReadBool(comp, "IsTrigger", false);
                    byte shapeMode = ReadByte(comp, "ShapeMode", 0);
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    AssetGuid meshGuid = ReadAssetGuid(comp, "SourceMeshAsset");
                    bool concaveNonStatic = shapeMode == 0 && effectiveMotion != 0;
                    bool valid = worldValid && !concaveNonStatic && !meshGuid.IsNil;
                    if (!valid) invalidCount++;
                    OverlayColor color = ChooseColor(valid, isTrigger, effectiveMotion);

                    string? ameshPath = !meshGuid.IsNil ? resolveMeshArtifactPath?.Invoke(meshGuid) : null;
                    if (worldValid && !string.IsNullOrWhiteSpace(ameshPath) &&
                        TryEmitAmeshWireframe(segments, ameshPath!, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot, worldScale, color, lineWidth))
                    {
                        continue;
                    }

                    // Fallback preview AABB when mesh artifact is uncooked or world transform is invalid.
                    if (worldValid)
                        EmitOrientedBox(segments, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot, new Vector3(0.5f) * worldScale, color, lineWidth);
                    else
                        EmitAxisAlignedFallback(segments, fallbackOrigin + center, new Vector3(0.5f), InvalidColor, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    Vector3 hfScale = ReadVec3(comp, "Scale", new Vector3(10.0f, 5.0f, 10.0f));
                    uint sampleCount = ReadUInt(comp, "SampleCount", 16u);
                    bool valid = worldValid && effectiveMotion == 0 && hfScale.X > 0.0f && hfScale.Y > 0.0f && hfScale.Z > 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = ChooseColor(valid, false, effectiveMotion);
                    if (worldValid)
                        EmitHeightFieldGrid(segments, worldPos + Vector3.Transform(center * worldScale, worldRot), worldRot, hfScale * worldScale, sampleCount, color, lineWidth);
                    else
                        EmitAxisAlignedFallback(segments, fallbackOrigin + center, Vector3.Max(Vector3.Abs(hfScale) * 0.5f, new Vector3(0.5f)), InvalidColor, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, StringComparison.Ordinal))
                {
                    uint charFlags = ReadUInt(comp, "Flags", 0x3Du);
                    if ((charFlags & (1u << 5)) == 0u) continue; // Enabled flag clear
                    colliderCount++;
                    float radius = ReadFloat(comp, "Radius", 0.35f);
                    float height = ReadFloat(comp, "Height", 1.80f);
                    bool unitScale = worldValid &&
                                     MathF.Abs(worldScale.X - 1.0f) <= 1e-3f &&
                                     MathF.Abs(worldScale.Y - 1.0f) <= 1e-3f &&
                                     MathF.Abs(worldScale.Z - 1.0f) <= 1e-3f;
                    bool dimsValid = radius > 0.0f && height >= 2.0f * (radius + 0.01f) - 1e-5f;
                    bool valid = unitScale && dimsValid && ownMotionType is null; // PHYS301/PHYS302 parity
                    if (!valid) invalidCount++;
                    OverlayColor color = valid ? CharacterColor : InvalidColor;
                    if (worldValid && dimsValid)
                    {
                        float halfCyl = MathF.Max(0.01f, (height - 2.0f * radius) * 0.5f);
                        // Feet-origin capsule: bottom pole sits at local y=0, center at local y = halfCyl + radius.
                        Vector3 center = worldPos + Vector3.Transform(new Vector3(0.0f, halfCyl + radius, 0.0f), worldRot);
                        EmitCapsule(segments, center, worldRot, radius, halfCyl, color, lineWidth);
                        // Small feet-anchor crosshair at local y=0.
                        float cross = MathF.Min(0.20f, radius * 0.5f);
                        Vector3 rx = Vector3.Transform(Vector3.UnitX * cross, worldRot);
                        Vector3 rz = Vector3.Transform(Vector3.UnitZ * cross, worldRot);
                        AddSeg(segments, worldPos - rx, worldPos + rx, color, lineWidth);
                        AddSeg(segments, worldPos - rz, worldPos + rz, color, lineWidth);
                    }
                    else
                    {
                        float r = MathF.Max(0.25f, MathF.Abs(radius));
                        float h = MathF.Max(r * 2.0f, MathF.Abs(height));
                        EmitAxisAlignedFallback(segments, fallbackOrigin + new Vector3(0.0f, h * 0.5f, 0.0f), new Vector3(r, h * 0.5f, r), InvalidColor, lineWidth);
                    }
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, StringComparison.Ordinal))
                {
                    uint jFlags = ReadUInt(comp, "Flags", 0x07u);
                    if ((jFlags & 1u) == 0u) continue;
                    colliderCount++;
                    EntityGuid conn = ReadEntityGuid(comp, "ConnectedEntity");
                    bool autoDetect = (jFlags & (1u << 2)) != 0u;
                    bool worldSpace = (jFlags & (1u << 3)) != 0u;
                    Vector3 localAnchor = ReadVec3(comp, "LocalAnchor", Vector3.Zero);
                    Vector3 connLocalAnchor = ReadVec3(comp, "ConnectedLocalAnchor", Vector3.Zero);
                    float breakForce = ReadFloat(comp, "BreakForce", 0.0f);
                    float breakTorque = ReadFloat(comp, "BreakTorque", 0.0f);

                    Vector3 anchorB = worldSpace
                        ? localAnchor
                        : (worldValid ? worldPos + Vector3.Transform(localAnchor * worldScale, worldRot) : fallbackOrigin + localAnchor);
                    ResolveJointAnchor(conn, connLocalAnchor, worldSpace, anchorB, autoDetect, entityPoses, out Vector3 anchorA, out bool connValid);
                    bool selfLink = !conn.IsNil && conn == entry.Entity;
                    bool valid = worldValid && connValid && !selfLink && breakForce >= 0.0f && breakTorque >= 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = valid ? JointColor : InvalidColor;
                    EmitCrosshair(segments, anchorB, 0.16f, color, lineWidth);
                    if (Vector3.DistanceSquared(anchorA, anchorB) > 1e-6f)
                    {
                        EmitCrosshair(segments, anchorA, 0.12f, color, lineWidth);
                        AddSeg(segments, anchorA, anchorB, color, lineWidth);
                    }
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, StringComparison.Ordinal))
                {
                    byte jFlags = ReadByte(comp, "Flags", 0x03);
                    if ((jFlags & 1) == 0) continue;
                    colliderCount++;
                    EntityGuid conn = ReadEntityGuid(comp, "ConnectedEntity");
                    bool useLimits = (jFlags & (1 << 2)) != 0;
                    bool worldSpace = (jFlags & (1 << 3)) != 0;
                    Vector3 localAnchor = ReadVec3(comp, "LocalAnchor", Vector3.Zero);
                    Vector3 localAxis = ReadVec3(comp, "LocalAxis", Vector3.UnitY);
                    Vector3 connLocalAnchor = ReadVec3(comp, "ConnectedLocalAnchor", Vector3.Zero);
                    Vector3 connLocalAxis = ReadVec3(comp, "ConnectedLocalAxis", Vector3.UnitY);
                    float minDeg = ReadFloat(comp, "LimitsMinDegrees", -180.0f);
                    float maxDeg = ReadFloat(comp, "LimitsMaxDegrees", 180.0f);
                    float springFreq = ReadFloat(comp, "LimitSpringFrequency", 0.0f);
                    float breakForce = ReadFloat(comp, "BreakForce", 0.0f);
                    float breakTorque = ReadFloat(comp, "BreakTorque", 0.0f);

                    Vector3 anchorB = worldSpace
                        ? localAnchor
                        : (worldValid ? worldPos + Vector3.Transform(localAnchor * worldScale, worldRot) : fallbackOrigin + localAnchor);
                    ResolveJointAnchor(conn, connLocalAnchor, worldSpace, anchorB, autoDetect: false, entityPoses, out Vector3 anchorA, out bool connValid);
                    bool selfLink = !conn.IsNil && conn == entry.Entity;
                    bool axesOk = localAxis.LengthSquared() > 1e-10f && connLocalAxis.LengthSquared() > 1e-10f;
                    bool limitsOk = !useLimits || (minDeg >= -180.001f && minDeg <= 0.0f && maxDeg >= 0.0f && maxDeg <= 180.001f && (minDeg != maxDeg || springFreq > 0.0f));
                    bool valid = worldValid && connValid && !selfLink && axesOk && limitsOk && breakForce >= 0.0f && breakTorque >= 0.0f;
                    if (!valid) invalidCount++;

                    OverlayColor jointColor = valid ? JointColor : InvalidColor;
                    OverlayColor axisColor = valid ? JointAxisColor : InvalidColor;
                    EmitCrosshair(segments, anchorB, 0.14f, jointColor, lineWidth);
                    if (Vector3.DistanceSquared(anchorA, anchorB) > 1e-6f)
                    {
                        AddSeg(segments, anchorA, anchorB, jointColor, lineWidth);
                    }
                    Vector3 axisW = axesOk
                        ? Vector3.Normalize(worldSpace ? localAxis : (worldValid ? Vector3.Transform(localAxis, worldRot) : localAxis))
                        : Vector3.UnitY;
                    EmitHingeAxisAndLimits(segments, anchorB, axisW, useLimits && limitsOk, minDeg, maxDeg, axisColor, jointColor, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, StringComparison.Ordinal))
                {
                    byte jFlags = ReadByte(comp, "Flags", 0x07);
                    if ((jFlags & 1) == 0) continue;
                    colliderCount++;
                    EntityGuid conn = ReadEntityGuid(comp, "ConnectedEntity");
                    bool autoDist = (jFlags & (1 << 2)) != 0;
                    bool worldSpace = (jFlags & (1 << 3)) != 0;
                    Vector3 localAnchor = ReadVec3(comp, "LocalAnchor", Vector3.Zero);
                    Vector3 connLocalAnchor = ReadVec3(comp, "ConnectedLocalAnchor", Vector3.Zero);
                    float minD = ReadFloat(comp, "MinDistance", -1.0f);
                    float maxD = ReadFloat(comp, "MaxDistance", -1.0f);
                    float springFreq = ReadFloat(comp, "SpringFrequency", 0.0f);
                    float breakForce = ReadFloat(comp, "BreakForce", 0.0f);

                    Vector3 anchorB = worldSpace
                        ? localAnchor
                        : (worldValid ? worldPos + Vector3.Transform(localAnchor * worldScale, worldRot) : fallbackOrigin + localAnchor);
                    ResolveJointAnchor(conn, connLocalAnchor, worldSpace, anchorB, autoDetect: false, entityPoses, out Vector3 anchorA, out bool connValid);
                    bool selfLink = !conn.IsNil && conn == entry.Entity;
                    bool distOk = autoDist || (minD < 0.0f && maxD < 0.0f) || (minD >= 0.0f && maxD >= minD);
                    bool valid = worldValid && connValid && !selfLink && distOk && springFreq >= 0.0f && breakForce >= 0.0f;
                    if (!valid) invalidCount++;
                    OverlayColor color = valid ? JointColor : InvalidColor;
                    EmitCrosshair(segments, anchorB, 0.12f, color, lineWidth);
                    EmitCrosshair(segments, anchorA, 0.12f, color, lineWidth);
                    EmitDistanceCoil(segments, anchorA, anchorB, springFreq > 0.0f, color, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, StringComparison.Ordinal))
                {
                    uint vFlags = ReadUInt(comp, "Flags", 1u);
                    if ((vFlags & 1u) == 0u) continue;
                    colliderCount++;
                    Vector3 up = ReadVec3(comp, "LocalUp", Vector3.UnitY);
                    Vector3 fwd = ReadVec3(comp, "LocalForward", Vector3.UnitZ);
                    float minRpm = ReadFloat(comp, "EngineMinRpm", 1000.0f);
                    float maxRpm = ReadFloat(comp, "EngineMaxRpm", 6500.0f);
                    bool axesOk = up.LengthSquared() > 1e-10f && fwd.LengthSquared() > 1e-10f &&
                                  Vector3.Cross(Vector3.Normalize(up), Vector3.Normalize(fwd)).LengthSquared() > 1e-6f;
                    bool valid = worldValid && axesOk && maxRpm > minRpm && minRpm > 0.0f && effectiveMotion == 1;
                    if (!valid) invalidCount++;
                    OverlayColor color = valid ? VehicleColor : InvalidColor;
                    Vector3 origin = worldValid ? worldPos : fallbackOrigin;
                    Vector3 fwdW = axesOk ? Vector3.Normalize(worldValid ? Vector3.Transform(fwd, worldRot) : fwd) : Vector3.UnitZ;
                    Vector3 upW = axesOk ? Vector3.Normalize(worldValid ? Vector3.Transform(up, worldRot) : up) : Vector3.UnitY;
                    Vector3 rightW = Vector3.Normalize(Vector3.Cross(upW, fwdW));
                    Vector3 tip = origin + fwdW * 1.4f;
                    AddSeg(segments, origin, tip, color, lineWidth);
                    AddSeg(segments, tip, tip - fwdW * 0.28f + rightW * 0.18f, color, lineWidth);
                    AddSeg(segments, tip, tip - fwdW * 0.28f - rightW * 0.18f, color, lineWidth);
                    AddSeg(segments, origin, origin + upW * 0.55f, valid ? VehicleStrutColor : InvalidColor, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, StringComparison.Ordinal))
                {
                    byte wFlags = ReadByte(comp, "Flags", 0x17);
                    if ((wFlags & 1) == 0) continue;
                    colliderCount++;
                    Vector3 localPos = ReadVec3(comp, "LocalPosition", Vector3.Zero);
                    Vector3 suspDir = ReadVec3(comp, "SuspensionDirection", -Vector3.UnitY);
                    float suspMin = ReadFloat(comp, "SuspensionMinLength", 0.15f);
                    float suspMax = ReadFloat(comp, "SuspensionMaxLength", 0.55f);
                    float radius = ReadFloat(comp, "Radius", 0.36f);
                    float width = ReadFloat(comp, "Width", 0.24f);
                    float maxSteer = ReadFloat(comp, "MaxSteerDegrees", 0.0f);
                    bool valid = worldValid && suspDir.LengthSquared() > 1e-10f &&
                                 suspMin >= 0.0f && suspMax >= suspMin &&
                                 radius > 0.0f && width > 0.0f && maxSteer >= 0.0f && maxSteer <= 85.0f;
                    if (!valid) invalidCount++;

                    OverlayColor wheelCol = valid ? VehicleColor : InvalidColor;
                    OverlayColor strutCol = valid ? VehicleStrutColor : InvalidColor;
                    bool sameEntityAsChassis = false;
                    for (int ci = 0; ci < entry.Components.Count; ++ci)
                    {
                        if (string.Equals(entry.Components[ci].TypeName, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, StringComparison.Ordinal))
                        {
                            sameEntityAsChassis = true;
                            break;
                        }
                    }
                    Vector3 hardPoint = worldValid
                        ? (sameEntityAsChassis ? worldPos + Vector3.Transform(localPos * worldScale, worldRot) : worldPos)
                        : fallbackOrigin + localPos;
                    Vector3 dirW = suspDir.LengthSquared() > 1e-10f
                        ? Vector3.Normalize(worldValid ? Vector3.Transform(suspDir, worldRot) : suspDir)
                        : -Vector3.UnitY;
                    Vector3 fwdW = worldValid ? Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, worldRot)) : Vector3.UnitZ;
                    Vector3 rightW = Vector3.Cross(fwdW, -dirW);
                    if (rightW.LengthSquared() <= 1e-8f) rightW = Vector3.UnitX;
                    rightW = Vector3.Normalize(rightW);
                    Vector3 upW = Vector3.Normalize(Vector3.Cross(rightW, fwdW));

                    float minL = MathF.Max(0.0f, suspMin);
                    float maxL = MathF.Max(minL, suspMax);
                    float midL = 0.5f * (minL + maxL);
                    Vector3 pMin = hardPoint + dirW * minL;
                    Vector3 pMax = hardPoint + dirW * maxL;
                    Vector3 wheelCenter = hardPoint + dirW * midL;
                    AddSeg(segments, hardPoint, pMax, strutCol, lineWidth);
                    AddSeg(segments, pMin - rightW * 0.08f, pMin + rightW * 0.08f, strutCol, lineWidth);
                    AddSeg(segments, pMax - rightW * 0.08f, pMax + rightW * 0.08f, strutCol, lineWidth);

                    float r = MathF.Max(0.05f, MathF.Abs(radius));
                    float halfW = MathF.Max(0.02f, MathF.Abs(width) * 0.5f);
                    EmitCircle(segments, wheelCenter - rightW * halfW, fwdW, upW, r, CircleSteps, wheelCol, lineWidth);
                    EmitCircle(segments, wheelCenter + rightW * halfW, fwdW, upW, r, CircleSteps, wheelCol, lineWidth);
                    AddSeg(segments, wheelCenter - rightW * halfW, wheelCenter + rightW * halfW, wheelCol, lineWidth);
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, StringComparison.Ordinal) ||
                         string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName, StringComparison.Ordinal))
                {
                    if (!ReadBool(comp, "Enabled", true)) continue;
                    colliderCount++;
                    bool isTrig = string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName, StringComparison.Ordinal);
                    Vector3 center = ReadVec3(comp, "LocalCenter", Vector3.Zero);
                    Vector3 half = ReadVec3(comp, "LocalHalfExtents", new Vector3(0.5f));
                    bool inheritScale = ReadBool(comp, "InheritScale", !isTrig);
                    bool inheritRot = ReadBool(comp, "InheritRotation", !isTrig);
                    Vector3 effScale = (worldValid && inheritScale) ? worldScale : Vector3.One;
                    Quaternion effRot = (worldValid && inheritRot) ? worldRot : Quaternion.Identity;
                    Vector3 effPos = (worldValid ? worldPos : fallbackOrigin) + Vector3.Transform(center * effScale, effRot);
                    EmitOrientedBox(segments, effPos, effRot, Vector3.Abs(half) * effScale, isTrig ? TriggerColor : StaticColor, lineWidth);
                }
            }
        }

        if (segments.Count == 0)
            return new PhysicsColliderOverlayBuildResult(null, colliderCount, 0, invalidCount);

        return new PhysicsColliderOverlayBuildResult(
            OverlayGroup.World(segments: segments),
            colliderCount,
            segments.Count,
            invalidCount);
    }

    // Pure-managed zero-Jolt reader for cooked .amesh v4 (u16) and v5 (u32) artifacts (Spec 0350 R5 / ADR 0384 D5).
    public static bool TryReadAmeshGeometry(
        string filePath,
        out Vector3[] positions,
        out uint[] indices)
    {
        positions = Array.Empty<Vector3>();
        indices = Array.Empty<uint>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        try
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            if (bytes.Length < 40) return false;
            if (bytes[0] != (byte)'A' || bytes[1] != (byte)'T' || bytes[2] != (byte)'L' || bytes[3] != (byte)'M' ||
                bytes[4] != (byte)'E' || bytes[5] != (byte)'S' || bytes[6] != (byte)'H' || bytes[7] != 0)
                return false;

            ReadOnlySpan<byte> span = bytes;
            uint schemaVersion = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(8, 4));
            if (schemaVersion is not (4u or 5u)) return false;
            uint stride = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(12, 4));
            if (stride < 12u) return false;
            uint vertexCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(24, 4));
            uint indexCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(28, 4));
            uint vertexOffset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(32, 4));
            uint indexOffset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(36, 4));
            if (vertexCount == 0u || indexCount < 3u) return false;

            long vertexEnd = (long)vertexOffset + (long)vertexCount * stride;
            int idxElemBytes = schemaVersion == 5u ? 4 : 2;
            long indexEnd = (long)indexOffset + (long)indexCount * idxElemBytes;
            if (vertexEnd > bytes.Length || indexEnd > bytes.Length) return false;

            positions = new Vector3[vertexCount];
            for (uint i = 0; i < vertexCount; ++i)
            {
                int off = (int)(vertexOffset + i * stride);
                float x = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4));
                float y = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 4, 4));
                float z = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 8, 4));
                positions[i] = new Vector3(x, y, z);
            }

            indices = new uint[indexCount];
            if (schemaVersion == 5u)
            {
                for (uint i = 0; i < indexCount; ++i)
                    indices[i] = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice((int)(indexOffset + i * 4u), 4));
            }
            else
            {
                for (uint i = 0; i < indexCount; ++i)
                    indices[i] = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice((int)(indexOffset + i * 2u), 2));
            }
            return true;
        }
        catch
        {
            positions = Array.Empty<Vector3>();
            indices = Array.Empty<uint>();
            return false;
        }
    }

    // Resolves cooked .amesh file path for an AssetGuid from asset_catalog.txt (zero native dependency).
    public static Dictionary<AssetGuid, string> LoadCatalogArtifactMap(string? catalogPath)
    {
        var map = new Dictionary<AssetGuid, string>();
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath)) return map;
        try
        {
            string baseDir = Path.GetDirectoryName(Path.GetFullPath(catalogPath)) ?? ".";
            string? currentGuid = null;
            foreach (string rawLine in File.ReadLines(catalogPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string key = line[..colon].Trim();
                string val = line[(colon + 1)..].Trim();
                if (key == "guid")
                {
                    currentGuid = val;
                }
                else if (key == "artifact" && currentGuid is not null &&
                         GameplayComponentsCodec.TryParseStrictGuid(currentGuid, out Guid g) && g != Guid.Empty)
                {
                    string resolved = Path.IsPathRooted(val) ? val : Path.GetFullPath(Path.Combine(baseDir, val));
                    map[AssetGuid.Parse(g.ToString("D"))] = resolved;
                    currentGuid = null;
                }
            }
        }
        catch { }
        return map;
    }

    private static bool TryEmitAmeshWireframe(
        List<OverlaySegment> segments,
        string ameshPath,
        Vector3 origin,
        Quaternion rot,
        Vector3 scale,
        OverlayColor color,
        float width)
    {
        if (!TryReadAmeshGeometry(ameshPath, out Vector3[] verts, out uint[] indices)) return false;
        int triCount = indices.Length / 3;
        if (triCount == 0) return false;

        int maxTris = Math.Max(1, MaxSegmentsPerMesh / 3);
        int triStride = Math.Max(1, (triCount + maxTris - 1) / maxTris);
        int emitted = 0;
        for (int t = 0; t < triCount && emitted + 3 <= MaxSegmentsPerMesh && segments.Count + 3 <= MaxTotalSegments; t += triStride)
        {
            uint i0 = indices[t * 3];
            uint i1 = indices[t * 3 + 1];
            uint i2 = indices[t * 3 + 2];
            if (i0 >= (uint)verts.Length || i1 >= (uint)verts.Length || i2 >= (uint)verts.Length) continue;
            Vector3 p0 = origin + Vector3.Transform(verts[i0] * scale, rot);
            Vector3 p1 = origin + Vector3.Transform(verts[i1] * scale, rot);
            Vector3 p2 = origin + Vector3.Transform(verts[i2] * scale, rot);
            AddSeg(segments, p0, p1, color, width);
            AddSeg(segments, p1, p2, color, width);
            AddSeg(segments, p2, p0, color, width);
            emitted += 3;
        }
        return emitted > 0;
    }

    private static void EmitOrientedBox(
        List<OverlaySegment> segments, Vector3 center, Quaternion rot, Vector3 half, OverlayColor color, float width)
    {
        Vector3[] c =
        [
            center + Vector3.Transform(new Vector3(-half.X, -half.Y, -half.Z), rot),
            center + Vector3.Transform(new Vector3(+half.X, -half.Y, -half.Z), rot),
            center + Vector3.Transform(new Vector3(+half.X, +half.Y, -half.Z), rot),
            center + Vector3.Transform(new Vector3(-half.X, +half.Y, -half.Z), rot),
            center + Vector3.Transform(new Vector3(-half.X, -half.Y, +half.Z), rot),
            center + Vector3.Transform(new Vector3(+half.X, -half.Y, +half.Z), rot),
            center + Vector3.Transform(new Vector3(+half.X, +half.Y, +half.Z), rot),
            center + Vector3.Transform(new Vector3(-half.X, +half.Y, +half.Z), rot),
        ];
        (int A, int B)[] edges =
        [
            (0, 1), (1, 2), (2, 3), (3, 0),
            (4, 5), (5, 6), (6, 7), (7, 4),
            (0, 4), (1, 5), (2, 6), (3, 7),
        ];
        for (int i = 0; i < edges.Length; ++i) AddSeg(segments, c[edges[i].A], c[edges[i].B], color, width);
    }

    private static void EmitAxisAlignedFallback(
        List<OverlaySegment> segments, Vector3 center, Vector3 half, OverlayColor color, float width) =>
        EmitOrientedBox(segments, center, Quaternion.Identity, half, color, width);

    private static void EmitSphere(
        List<OverlaySegment> segments, Vector3 center, Quaternion rot, float radius, OverlayColor color, float width)
    {
        Vector3 x = Vector3.Transform(Vector3.UnitX, rot);
        Vector3 y = Vector3.Transform(Vector3.UnitY, rot);
        Vector3 z = Vector3.Transform(Vector3.UnitZ, rot);
        EmitCircle(segments, center, x, y, radius, CircleSteps, color, width);
        EmitCircle(segments, center, x, z, radius, CircleSteps, color, width);
        EmitCircle(segments, center, y, z, radius, CircleSteps, color, width);
    }

    private static void EmitCapsule(
        List<OverlaySegment> segments, Vector3 center, Quaternion rot, float radius, float halfHeight, OverlayColor color, float width)
    {
        Vector3 x = Vector3.Transform(Vector3.UnitX, rot);
        Vector3 y = Vector3.Transform(Vector3.UnitY, rot);
        Vector3 z = Vector3.Transform(Vector3.UnitZ, rot);
        Vector3 top = center + y * halfHeight;
        Vector3 bot = center - y * halfHeight;

        EmitCircle(segments, top, x, z, radius, CircleSteps, color, width);
        EmitCircle(segments, bot, x, z, radius, CircleSteps, color, width);
        EmitArc(segments, top, x, y, radius, 0.0f, MathF.PI, CircleSteps / 2, color, width);
        EmitArc(segments, top, z, y, radius, 0.0f, MathF.PI, CircleSteps / 2, color, width);
        EmitArc(segments, bot, x, y, radius, MathF.PI, MathF.PI * 2.0f, CircleSteps / 2, color, width);
        EmitArc(segments, bot, z, y, radius, MathF.PI, MathF.PI * 2.0f, CircleSteps / 2, color, width);
        AddSeg(segments, bot + x * radius, top + x * radius, color, width);
        AddSeg(segments, bot - x * radius, top - x * radius, color, width);
        AddSeg(segments, bot + z * radius, top + z * radius, color, width);
        AddSeg(segments, bot - z * radius, top - z * radius, color, width);
    }

    private static void EmitHeightFieldGrid(
        List<OverlaySegment> segments, Vector3 origin, Quaternion rot, Vector3 scale, uint sampleCount, OverlayColor color, float width)
    {
        int cells = (int)Math.Clamp(sampleCount == 0u ? 8u : Math.Min(sampleCount - 1u, 12u), 2u, 12u);
        float halfX = scale.X * 0.5f;
        float halfZ = scale.Z * 0.5f;
        for (int i = 0; i <= cells; ++i)
        {
            float t = (float)i / cells;
            float x = -halfX + t * scale.X;
            float z = -halfZ + t * scale.Z;
            AddSeg(segments,
                origin + Vector3.Transform(new Vector3(x, 0.0f, -halfZ), rot),
                origin + Vector3.Transform(new Vector3(x, 0.0f, +halfZ), rot), color, width);
            AddSeg(segments,
                origin + Vector3.Transform(new Vector3(-halfX, 0.0f, z), rot),
                origin + Vector3.Transform(new Vector3(+halfX, 0.0f, z), rot), color, width);
        }
        // Vertical corner height posts showing Scale.Y envelope.
        Vector3[] corners =
        [
            new(-halfX, 0.0f, -halfZ), new(+halfX, 0.0f, -halfZ),
            new(+halfX, 0.0f, +halfZ), new(-halfX, 0.0f, +halfZ),
        ];
        for (int i = 0; i < 4; ++i)
        {
            Vector3 lo = origin + Vector3.Transform(corners[i], rot);
            Vector3 hi = origin + Vector3.Transform(corners[i] + new Vector3(0.0f, scale.Y, 0.0f), rot);
            AddSeg(segments, lo, hi, color, width);
        }
    }

    private static void EmitCircle(
        List<OverlaySegment> segments, Vector3 center, Vector3 u, Vector3 v, float radius, int steps, OverlayColor color, float width)
    {
        float twoPi = MathF.PI * 2.0f;
        Vector3 prev = center + u * radius;
        for (int i = 1; i <= steps; ++i)
        {
            float a = twoPi * i / steps;
            Vector3 cur = center + u * (MathF.Cos(a) * radius) + v * (MathF.Sin(a) * radius);
            AddSeg(segments, prev, cur, color, width);
            prev = cur;
        }
    }

    private static void EmitArc(
        List<OverlaySegment> segments, Vector3 center, Vector3 u, Vector3 v, float radius,
        float startAngle, float endAngle, int steps, OverlayColor color, float width)
    {
        Vector3 prev = center + u * (MathF.Cos(startAngle) * radius) + v * (MathF.Sin(startAngle) * radius);
        for (int i = 1; i <= steps; ++i)
        {
            float a = startAngle + (endAngle - startAngle) * ((float)i / steps);
            Vector3 cur = center + u * (MathF.Cos(a) * radius) + v * (MathF.Sin(a) * radius);
            AddSeg(segments, prev, cur, color, width);
            prev = cur;
        }
    }

    private static void AddSeg(List<OverlaySegment> segments, Vector3 a, Vector3 b, OverlayColor color, float width)
    {
        if (segments.Count >= MaxTotalSegments) return;
        if (!IsFinite(a) || !IsFinite(b)) return;
        segments.Add(new OverlaySegment(a, b, color, OverlayDepth.Tested, width));
    }

    private static OverlayColor ChooseColor(bool valid, bool isTrigger, byte motionType)
    {
        if (!valid) return InvalidColor;
        if (isTrigger) return TriggerColor;
        return motionType switch
        {
            1 => DynamicColor,
            2 => KinematicColor,
            _ => StaticColor,
        };
    }

    private static bool TryDecomposeColumnMajor(float[] m, out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        position = default;
        rotation = Quaternion.Identity;
        scale = Vector3.One;
        for (int i = 0; i < 16; ++i)
            if (!float.IsFinite(m[i])) return false;

        var c0 = new Vector3(m[0], m[1], m[2]);
        var c1 = new Vector3(m[4], m[5], m[6]);
        var c2 = new Vector3(m[8], m[9], m[10]);
        position = new Vector3(m[12], m[13], m[14]);

        float sx = c0.Length();
        float sy = c1.Length();
        float sz = c2.Length();
        if (sx < MinScale || sy < MinScale || sz < MinScale) return false;

        float det = Vector3.Dot(Vector3.Cross(c0, c1), c2);
        if (!float.IsFinite(det) || det <= 0.0f) return false;

        Vector3 u0 = c0 / sx;
        Vector3 u1 = c1 / sy;
        Vector3 u2 = c2 / sz;
        if (MathF.Abs(Vector3.Dot(u0, u1)) > ShearTolerance ||
            MathF.Abs(Vector3.Dot(u0, u2)) > ShearTolerance ||
            MathF.Abs(Vector3.Dot(u1, u2)) > ShearTolerance)
            return false;

        var rotMat = new Matrix4x4(
            u0.X, u0.Y, u0.Z, 0.0f,
            u1.X, u1.Y, u1.Z, 0.0f,
            u2.X, u2.Y, u2.Z, 0.0f,
            0.0f, 0.0f, 0.0f, 1.0f);
        rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));
        scale = new Vector3(sx, sy, sz);
        return true;
    }

    private static bool IsUniformScale(Vector3 s)
    {
        float maxS = MathF.Max(s.X, MathF.Max(s.Y, s.Z));
        float tol = UniformScaleTolerance * MathF.Max(1.0f, maxS);
        return MathF.Abs(s.X - s.Y) <= tol && MathF.Abs(s.X - s.Z) <= tol;
    }

    private static byte? TryReadMotionType(IReadOnlyList<GameplayComponentData> comps)
    {
        for (int i = 0; i < comps.Count; ++i)
        {
            if (string.Equals(comps[i].TypeName, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal))
                return ReadByte(comps[i], "MotionType", 1);
        }
        return null;
    }

    private static bool ReadBool(GameplayComponentData comp, string name, bool fallback) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? v.UIntValue != 0UL : fallback;

    private static byte ReadByte(GameplayComponentData comp, string name, byte fallback) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? (byte)Math.Min(v.UIntValue, 255UL) : fallback;

    private static uint ReadUInt(GameplayComponentData comp, string name, uint fallback) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? (uint)Math.Min(v.UIntValue, uint.MaxValue) : fallback;

    private static float ReadFloat(GameplayComponentData comp, string name, float fallback) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) && double.IsFinite(v.FloatValue) ? (float)v.FloatValue : fallback;

    private static Vector3 ReadVec3(GameplayComponentData comp, string name, Vector3 fallback) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? new Vector3(v.VectorValue.X, v.VectorValue.Y, v.VectorValue.Z) : fallback;

    private static void ResolveJointAnchor(
        EntityGuid connected,
        Vector3 connectedLocalAnchor,
        bool worldSpace,
        Vector3 ownerAnchorWorld,
        bool autoDetect,
        Dictionary<EntityGuid, (Vector3 Pos, Quaternion Rot, Vector3 Scale, bool Valid)> poses,
        out Vector3 anchorA,
        out bool connectedValid)
    {
        if (worldSpace)
        {
            anchorA = connectedLocalAnchor;
            connectedValid = connected.IsNil || poses.ContainsKey(connected);
            return;
        }
        if (connected.IsNil)
        {
            anchorA = autoDetect ? ownerAnchorWorld : connectedLocalAnchor;
            connectedValid = true;
            return;
        }
        if (poses.TryGetValue(connected, out var cp))
        {
            connectedValid = cp.Valid;
            anchorA = autoDetect
                ? ownerAnchorWorld
                : (cp.Valid ? cp.Pos + Vector3.Transform(connectedLocalAnchor * cp.Scale, cp.Rot) : cp.Pos + connectedLocalAnchor);
            return;
        }
        anchorA = ownerAnchorWorld;
        connectedValid = false;
    }

    private static void EmitCrosshair(List<OverlaySegment> segments, Vector3 center, float halfLen, OverlayColor color, float width)
    {
        AddSeg(segments, center - Vector3.UnitX * halfLen, center + Vector3.UnitX * halfLen, color, width);
        AddSeg(segments, center - Vector3.UnitY * halfLen, center + Vector3.UnitY * halfLen, color, width);
        AddSeg(segments, center - Vector3.UnitZ * halfLen, center + Vector3.UnitZ * halfLen, color, width);
    }

    private static void EmitHingeAxisAndLimits(
        List<OverlaySegment> segments, Vector3 pivot, Vector3 axis, bool useLimits,
        float minDeg, float maxDeg, OverlayColor axisColor, OverlayColor limitColor, float width)
    {
        Vector3 u = axis.LengthSquared() > 1e-10f ? Vector3.Normalize(axis) : Vector3.UnitY;
        Vector3 refUp = MathF.Abs(u.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        Vector3 tangent = Vector3.Normalize(Vector3.Cross(refUp, u));
        Vector3 bitangent = Vector3.Normalize(Vector3.Cross(u, tangent));

        Vector3 tail = pivot - u * 0.35f;
        Vector3 tip = pivot + u * 0.45f;
        AddSeg(segments, tail, tip, axisColor, width);
        AddSeg(segments, tip, tip - u * 0.12f + tangent * 0.08f, axisColor, width);
        AddSeg(segments, tip, tip - u * 0.12f - tangent * 0.08f, axisColor, width);

        if (useLimits)
        {
            const float radius = 0.42f;
            float minRad = minDeg * (MathF.PI / 180.0f);
            float maxRad = maxDeg * (MathF.PI / 180.0f);
            Vector3 pMin = pivot + (tangent * MathF.Cos(minRad) + bitangent * MathF.Sin(minRad)) * radius;
            Vector3 pMax = pivot + (tangent * MathF.Cos(maxRad) + bitangent * MathF.Sin(maxRad)) * radius;
            AddSeg(segments, pivot, pMin, limitColor, width);
            AddSeg(segments, pivot, pMax, limitColor, width);
            EmitArc(segments, pivot, tangent, bitangent, radius, minRad, maxRad, 16, limitColor, width);
        }
    }

    private static void EmitDistanceCoil(
        List<OverlaySegment> segments, Vector3 a, Vector3 b, bool isSpring, OverlayColor color, float width)
    {
        Vector3 delta = b - a;
        float dist = delta.Length();
        if (!isSpring || dist < 0.05f)
        {
            AddSeg(segments, a, b, color, width);
            return;
        }
        Vector3 dir = delta / dist;
        Vector3 side = Vector3.Cross(dir, MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
        side = Vector3.Normalize(side) * MathF.Min(0.10f, dist * 0.12f);
        const int coils = 8;
        Vector3 prev = a;
        for (int i = 1; i <= coils; ++i)
        {
            float t = (float)i / coils;
            Vector3 p = Vector3.Lerp(a, b, t);
            if (i < coils) p += ((i & 1) == 0 ? side : -side);
            AddSeg(segments, prev, p, color, width);
            prev = p;
        }
    }

    private static AssetGuid ReadAssetGuid(GameplayComponentData comp, string name) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? v.AssetGuidValue : default;

    private static EntityGuid ReadEntityGuid(GameplayComponentData comp, string name) =>
        comp.Fields.TryGetValue(name, out GameplayFieldValue v) ? v.EntityGuidValue : default;

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
