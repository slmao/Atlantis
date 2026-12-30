using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public enum GameplayFieldKind : byte
{
    Int8 = 0,
    UInt8,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    Vector2,
    Vector3,
    Vector4,
    Quaternion,
    EntityGuid,
    AssetGuid,
    Struct,
}

public sealed record GameplayComponentValidationDiagnostic(
    string Code,
    string? Entity,
    string? Component,
    string? Field,
    string Pointer,
    string Message);

// Pure-value field representation matching Atlantis.Engine.SceneComponents v1 (Spec 0218, Spec 0222 R2).
public readonly record struct GameplayFieldValue(
    GameplayFieldKind Kind,
    long IntValue,
    ulong UIntValue,
    double FloatValue,
    Vector4 VectorValue,
    EntityGuid EntityGuidValue,
    AssetGuid AssetGuidValue)
{
    public static GameplayFieldValue FromInt(GameplayFieldKind kind, long value) =>
        new(kind, value, 0, 0, default, default, default);

    public static GameplayFieldValue FromUInt(GameplayFieldKind kind, ulong value) =>
        new(kind, 0, value, 0, default, default, default);

    public static GameplayFieldValue FromFloat(GameplayFieldKind kind, double value) =>
        new(kind, 0, 0, value == 0.0 ? 0.0 : value, default, default, default);

    public static GameplayFieldValue FromVector(GameplayFieldKind kind, Vector4 value) =>
        new(kind, 0, 0, 0, new Vector4(Norm(value.X), Norm(value.Y), Norm(value.Z), Norm(value.W)), default, default);

    public static GameplayFieldValue FromEntityGuid(EntityGuid value) =>
        new(GameplayFieldKind.EntityGuid, 0, 0, 0, default, value, default);

    public static GameplayFieldValue FromAssetGuid(AssetGuid value) =>
        new(GameplayFieldKind.AssetGuid, 0, 0, 0, default, default, value);

    private static float Norm(float f) => f == 0.0f ? 0.0f : f;
}

public sealed class GameplayComponentData
{
    public GameplayComponentData(string typeName, IReadOnlyDictionary<string, GameplayFieldValue> fields)
    {
        TypeName = typeName;
        Fields = new Dictionary<string, GameplayFieldValue>(fields, StringComparer.Ordinal);
    }

    public string TypeName { get; }
    public IReadOnlyDictionary<string, GameplayFieldValue> Fields { get; }

    public GameplayComponentData WithField(string fieldName, GameplayFieldValue value)
    {
        var copy = new Dictionary<string, GameplayFieldValue>(Fields, StringComparer.Ordinal) { [fieldName] = value };
        return new GameplayComponentData(TypeName, copy);
    }

    public bool ValueEquals(GameplayComponentData other)
    {
        if (!string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) || Fields.Count != other.Fields.Count)
            return false;
        foreach (var kv in Fields)
        {
            if (!other.Fields.TryGetValue(kv.Key, out GameplayFieldValue ov) || !kv.Value.Equals(ov))
                return false;
        }
        return true;
    }
}

public sealed class GameplayComponentsDocument
{
    public GameplayComponentsDocument(
        AssetGuid sceneGuid,
        IReadOnlyDictionary<EntityGuid, IReadOnlyList<GameplayComponentData>> entities)
    {
        SceneGuid = sceneGuid;
        var map = new Dictionary<EntityGuid, IReadOnlyList<GameplayComponentData>>();
        foreach (var kv in entities)
        {
            if (kv.Value.Count == 0) continue;
            var sorted = kv.Value.OrderBy(c => c.TypeName, StringComparer.Ordinal).ToArray();
            map[kv.Key] = sorted;
        }
        Entities = map;
    }

    public AssetGuid SceneGuid { get; }
    public IReadOnlyDictionary<EntityGuid, IReadOnlyList<GameplayComponentData>> Entities { get; }

    public static GameplayComponentsDocument Empty(AssetGuid sceneGuid) =>
        new(sceneGuid, new Dictionary<EntityGuid, IReadOnlyList<GameplayComponentData>>());

    public IReadOnlyList<GameplayComponentData> GetComponents(EntityGuid entity) =>
        Entities.TryGetValue(entity, out IReadOnlyList<GameplayComponentData>? list) ? list : Array.Empty<GameplayComponentData>();

    public bool HasComponent(EntityGuid entity, string typeName) =>
        GetComponents(entity).Any(c => string.Equals(c.TypeName, typeName, StringComparison.Ordinal));
}

public sealed record GameplayComponentsLoadResult(
    GameplayComponentsDocument? Document,
    bool FileExisted,
    bool ReadOnlyError,
    string? ErrorSummary,
    IReadOnlyList<GameplayComponentValidationDiagnostic> Diagnostics);

// Contract-only pure-BCL parser, validator, canonical writer, and atomic saver for atlantis.scene_components/1 (Spec 0222 R2).
public static class GameplayComponentsCodec
{
    public const string SchemaId = "atlantis.scene_components/1";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool TryParseKind(string? text, out GameplayFieldKind kind)
    {
        kind = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        switch (text)
        {
            case "Int8": case "I8": kind = GameplayFieldKind.Int8; return true;
            case "UInt8": case "U8": kind = GameplayFieldKind.UInt8; return true;
            case "Int16": case "I16": kind = GameplayFieldKind.Int16; return true;
            case "UInt16": case "U16": kind = GameplayFieldKind.UInt16; return true;
            case "Int32": case "I32": kind = GameplayFieldKind.Int32; return true;
            case "UInt32": case "U32": kind = GameplayFieldKind.UInt32; return true;
            case "Int64": case "I64": kind = GameplayFieldKind.Int64; return true;
            case "UInt64": case "U64": kind = GameplayFieldKind.UInt64; return true;
            case "Float32": case "F32": kind = GameplayFieldKind.Float32; return true;
            case "Float64": case "F64": kind = GameplayFieldKind.Float64; return true;
            case "Vector2": case "Vec2": kind = GameplayFieldKind.Vector2; return true;
            case "Vector3": case "Vec3": kind = GameplayFieldKind.Vector3; return true;
            case "Vector4": case "Vec4": kind = GameplayFieldKind.Vector4; return true;
            case "Quaternion": case "Quat": kind = GameplayFieldKind.Quaternion; return true;
            case "EntityGuid": kind = GameplayFieldKind.EntityGuid; return true;
            case "AssetGuid": kind = GameplayFieldKind.AssetGuid; return true;
            case "Struct": kind = GameplayFieldKind.Struct; return true;
            default: return false;
        }
    }

    public static bool IsBuiltInPhysicsFlag(string componentTypeName, string fieldName) =>
        (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, StringComparison.Ordinal) ||
         string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName, StringComparison.Ordinal)) &&
        fieldName is "Enabled" or "InheritScale" or "InheritRotation";

    public static bool IsBuiltInVfxFlag(string componentTypeName, string fieldName) =>
        string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, StringComparison.Ordinal) &&
        fieldName is "AutoPlay" or "Loop" or "FollowRotation" or "Enabled";

    public static bool IsBuiltInPhysics3DFlag(string componentTypeName, string fieldName) =>
        (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal) &&
         fieldName is "AllowSleep" or "SyncTransformToWorld") ||
        ((string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, StringComparison.Ordinal) ||
          string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, StringComparison.Ordinal) ||
          string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, StringComparison.Ordinal) ||
          string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, StringComparison.Ordinal)) &&
         fieldName is "IsTrigger" or "Enabled") ||
        (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, StringComparison.Ordinal) &&
         fieldName == "Enabled");

    public static bool TryGetBuiltInPhysics3DEnumChoices(
        string componentTypeName, string fieldName, out (byte Value, string Label)[] choices)
    {
        if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal))
        {
            if (fieldName == "MotionType")
            {
                choices = [(0, "Static"), (1, "Dynamic"), (2, "Kinematic")];
                return true;
            }
            if (fieldName == "MotionQuality")
            {
                choices = [(0, "Discrete"), (1, "LinearCast (CCD)")];
                return true;
            }
        }
        else if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, StringComparison.Ordinal) &&
                 fieldName == "ShapeMode")
        {
            choices = [(0, "StaticTriangleMesh"), (1, "ConvexHull")];
            return true;
        }
        else if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, StringComparison.Ordinal) &&
                 fieldName == "MotorMode")
        {
            choices = [(0, "Off"), (1, "Velocity"), (2, "Position"), (3, "PositionAndVelocity")];
            return true;
        }
        else if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, StringComparison.Ordinal) &&
                 fieldName == "SpringMode")
        {
            choices = [(0, "FrequencyAndDamping"), (1, "StiffnessAndDamping"), (2, "MassNormalizedStiffnessAndDamping")];
            return true;
        }
        else if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, StringComparison.Ordinal))
        {
            if (fieldName == "DriveMode")
            {
                choices = [(0, "FrontWheelDrive"), (1, "RearWheelDrive"), (2, "AllWheelDrive")];
                return true;
            }
            if (fieldName == "CollisionTesterKind")
            {
                choices = [(0, "Ray"), (1, "CastSphere"), (2, "CastCylinder")];
                return true;
            }
            if (fieldName == "TransmissionMode")
            {
                choices = [(0, "Auto"), (1, "Manual")];
                return true;
            }
        }
        else if (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, StringComparison.Ordinal) &&
                 fieldName == "WheelSide")
        {
            choices = [(0, "Left"), (1, "Right")];
            return true;
        }
        choices = Array.Empty<(byte, string)>();
        return false;
    }

    public static bool IsOptionalWorldJointEntityField(string componentTypeName, string fieldName) =>
        fieldName == "ConnectedEntity" &&
        (string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, StringComparison.Ordinal) ||
         string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, StringComparison.Ordinal) ||
         string.Equals(componentTypeName, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, StringComparison.Ordinal));

    public static GameplayComponentData CreateDefaultComponent(GameplayComponentSchema schema, EntityGuid ownerEntity)
    {
        var fields = new Dictionary<string, GameplayFieldValue>(schema.Fields.Count, StringComparer.Ordinal);
        bool isBox = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, StringComparison.Ordinal);
        bool isTrig = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName, StringComparison.Ordinal);
        bool isVfx = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, StringComparison.Ordinal);
        bool isPhysMat3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInPhysicsMaterial3DTypeName, StringComparison.Ordinal);
        bool isRb3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal);
        bool isBox3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, StringComparison.Ordinal);
        bool isSphere3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, StringComparison.Ordinal);
        bool isCapsule3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, StringComparison.Ordinal);
        bool isMesh3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, StringComparison.Ordinal);
        bool isHf3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, StringComparison.Ordinal);
        bool isChar3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, StringComparison.Ordinal);
        bool isFixedJoint3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, StringComparison.Ordinal);
        bool isHingeJoint3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, StringComparison.Ordinal);
        bool isDistanceJoint3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, StringComparison.Ordinal);
        bool isVehicleChassis3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, StringComparison.Ordinal);
        bool isVehicleWheel3D = string.Equals(schema.Name, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, StringComparison.Ordinal);

        foreach (GameplayFieldSchema f in schema.Fields)
        {
            if (!TryParseKind(f.Kind, out GameplayFieldKind kind))
                throw new InvalidOperationException($"Unsupported field kind '{f.Kind}' on '{schema.Name}.{f.Name}'.");

            if (isBox || isTrig)
            {
                if (f.Name == "LocalHalfExtents") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.5f, 0.5f, 0.5f, 0)); continue; }
                if (f.Name == "LayerMask") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, isBox ? 1UL : 2UL); continue; }
                if (f.Name == "Enabled") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL); continue; }
                if (f.Name == "InheritScale") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, isBox ? 1UL : 0UL); continue; }
                if (f.Name == "InheritRotation") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, isBox ? 1UL : 0UL); continue; }
            }
            else if (isVfx)
            {
                if (f.Name == "Scale") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.0); continue; }
                if (f.Name is "AutoPlay" or "Loop" or "Enabled") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL); continue; }
                if (f.Name == "FollowRotation") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0UL); continue; }
            }
            else if (isPhysMat3D || isRb3D)
            {
                if (f.Name == "Mass") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.0); continue; }
                if (f.Name == "MotionType") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL); continue; }
                if (f.Name is "AllowSleep" or "SyncTransformToWorld") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL); continue; }
                if (f.Name == "Friction") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.5); continue; }
                if (f.Name is "LinearDamping" or "AngularDamping") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.05); continue; }
                if (f.Name == "GravityFactor") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.0); continue; }
            }
            else if (isBox3D || isSphere3D || isCapsule3D || isMesh3D || isHf3D)
            {
                if (f.Name == "HalfExtents") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.5f, 0.5f, 0.5f, 0)); continue; }
                if (f.Name == "Radius") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.5); continue; }
                if (f.Name == "HalfHeight") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.5); continue; }
                if (f.Name == "ConvexHullMaxError") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.05); continue; }
                if (f.Name == "SimplifyTargetRatio") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.0); continue; }
                if (f.Name == "Scale" && isHf3D) { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(10.0f, 5.0f, 10.0f, 0)); continue; }
                if (f.Name == "SampleCount" && isHf3D) { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 16UL); continue; }
                if (f.Name == "BlockSize" && isHf3D) { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 2UL); continue; }
                if (f.Name == "LayerBits") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 1UL); continue; }
                if (f.Name == "CollisionMask") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 0xFFFFFFFFUL); continue; }
                if (f.Name == "Enabled") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 1UL); continue; }
            }
            else if (isChar3D)
            {
                if (f.Name == "Radius") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.35); continue; }
                if (f.Name == "Height") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.80); continue; }
                if (f.Name == "Mass") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 70.0); continue; }
                if (f.Name == "MaxStrength") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 150.0); continue; }
                if (f.Name == "MaxSlopeDegrees") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 45.0); continue; }
                if (f.Name == "MaxStepHeight") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.40); continue; }
                if (f.Name == "StickToFloorStepDown") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.50); continue; }
                if (f.Name == "MoveSpeed") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 5.5); continue; }
                if (f.Name == "JumpSpeed") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 8.0); continue; }
                if (f.Name == "AirControl") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.35); continue; }
                if (f.Name is "CoyoteTime" or "JumpBufferTime") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.12); continue; }
                if (f.Name == "GravityFactor") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.0); continue; }
                if (f.Name == "LayerBits") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 2UL); continue; }
                if (f.Name == "CollisionMask") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 0xFFFFFFFFUL); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 0x3DUL); continue; }
            }
            else if (isFixedJoint3D)
            {
                if (f.Name == "ConnectedEntity") { fields[f.Name] = GameplayFieldValue.FromEntityGuid(default); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 0x07UL); continue; }
            }
            else if (isHingeJoint3D)
            {
                if (f.Name == "ConnectedEntity") { fields[f.Name] = GameplayFieldValue.FromEntityGuid(default); continue; }
                if (f.Name is "LocalAxis" or "ConnectedLocalAxis") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 1.0f, 0.0f, 0.0f)); continue; }
                if (f.Name == "LimitsMinDegrees") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -180.0); continue; }
                if (f.Name == "LimitsMaxDegrees") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 180.0); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0x03UL); continue; }
            }
            else if (isDistanceJoint3D)
            {
                if (f.Name == "ConnectedEntity") { fields[f.Name] = GameplayFieldValue.FromEntityGuid(default); continue; }
                if (f.Name is "MinDistance" or "MaxDistance") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -1.0); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0x07UL); continue; }
            }
            else if (isVehicleChassis3D)
            {
                if (f.Name == "EngineMaxTorque") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 550.0); continue; }
                if (f.Name == "EngineMinRpm") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1000.0); continue; }
                if (f.Name == "EngineMaxRpm") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 6500.0); continue; }
                if (f.Name == "EngineInertia") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.5); continue; }
                if (f.Name == "ShiftUpRpm") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 4500.0); continue; }
                if (f.Name == "ShiftDownRpm") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 2000.0); continue; }
                if (f.Name == "ClutchStrength") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 10.0); continue; }
                if (f.Name == "DifferentialLimitedSlipRatio") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.4); continue; }
                if (f.Name is "AntiRollStiffnessFront" or "AntiRollStiffnessRear") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1400.0); continue; }
                if (f.Name == "MaxPitchRollDegrees") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 60.0); continue; }
                if (f.Name == "LocalUp") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 1.0f, 0.0f, 0.0f)); continue; }
                if (f.Name == "LocalForward") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, 0.0f, 1.0f, 0.0f)); continue; }
                if (f.Name == "WheelCollisionMask") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 1UL); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt32, 1UL); continue; }
                if (f.Name == "DriveMode") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 2UL); continue; }
                if (f.Name == "CollisionTesterKind") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 2UL); continue; }
            }
            else if (isVehicleWheel3D)
            {
                if (f.Name == "SuspensionDirection") { fields[f.Name] = GameplayFieldValue.FromVector(GameplayFieldKind.Vector3, new Vector4(0.0f, -1.0f, 0.0f, 0.0f)); continue; }
                if (f.Name == "SuspensionMinLength") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.15); continue; }
                if (f.Name == "SuspensionMaxLength") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.55); continue; }
                if (f.Name == "SuspensionFrequency") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.8); continue; }
                if (f.Name == "SuspensionDamping") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.65); continue; }
                if (f.Name == "Radius") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.36); continue; }
                if (f.Name == "Width") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.24); continue; }
                if (f.Name == "MaxSteerDegrees") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 30.0); continue; }
                if (f.Name == "MaxBrakeTorque") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1800.0); continue; }
                if (f.Name == "MaxHandBrakeTorque") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 0.0); continue; }
                if (f.Name == "LongitudinalFriction") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.25); continue; }
                if (f.Name == "LateralFriction") { fields[f.Name] = GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, 1.35); continue; }
                if (f.Name == "Flags") { fields[f.Name] = GameplayFieldValue.FromUInt(GameplayFieldKind.UInt8, 0x17UL); continue; }
            }

            fields[f.Name] = kind switch
            {
                GameplayFieldKind.Int8 or GameplayFieldKind.Int16 or GameplayFieldKind.Int32 or GameplayFieldKind.Int64 =>
                    GameplayFieldValue.FromInt(kind, 0),
                GameplayFieldKind.UInt8 or GameplayFieldKind.UInt16 or GameplayFieldKind.UInt32 or GameplayFieldKind.UInt64 =>
                    GameplayFieldValue.FromUInt(kind, 0),
                GameplayFieldKind.Float32 or GameplayFieldKind.Float64 =>
                    GameplayFieldValue.FromFloat(kind, 0.0),
                GameplayFieldKind.Vector2 or GameplayFieldKind.Vector3 or GameplayFieldKind.Vector4 =>
                    GameplayFieldValue.FromVector(kind, Vector4.Zero),
                GameplayFieldKind.Quaternion =>
                    GameplayFieldValue.FromVector(GameplayFieldKind.Quaternion, new Vector4(0, 0, 0, 1)),
                GameplayFieldKind.EntityGuid =>
                    GameplayFieldValue.FromEntityGuid(ownerEntity),
                GameplayFieldKind.AssetGuid =>
                    GameplayFieldValue.FromAssetGuid(default),
                _ => throw new InvalidOperationException($"Field '{schema.Name}.{f.Name}' kind '{f.Kind}' is not persistable in v1."),
            };
        }
        return new GameplayComponentData(schema.Name, fields);
    }

    public static bool TryParseScalarInput(GameplayFieldKind kind, string text, out GameplayFieldValue value, out string? error) =>
        TryParseScalarInput(kind, text, allowNilEntityGuid: false, out value, out error);

    public static bool TryParseScalarInput(GameplayFieldKind kind, string text, bool allowNilEntityGuid, out GameplayFieldValue value, out string? error)
    {
        value = default;
        error = null;
        string s = (text ?? "").Trim();
        switch (kind)
        {
            case GameplayFieldKind.Int8:
                if (sbyte.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte i8)) { value = GameplayFieldValue.FromInt(kind, i8); return true; }
                error = "Expected signed 8-bit integer (-128..127)."; return false;
            case GameplayFieldKind.Int16:
                if (short.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i16)) { value = GameplayFieldValue.FromInt(kind, i16); return true; }
                error = "Expected signed 16-bit integer."; return false;
            case GameplayFieldKind.Int32:
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32)) { value = GameplayFieldValue.FromInt(kind, i32); return true; }
                error = "Expected signed 32-bit integer."; return false;
            case GameplayFieldKind.Int64:
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64)) { value = GameplayFieldValue.FromInt(kind, i64); return true; }
                error = "Expected signed 64-bit integer."; return false;
            case GameplayFieldKind.UInt8:
                if (byte.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out byte u8)) { value = GameplayFieldValue.FromUInt(kind, u8); return true; }
                error = "Expected unsigned 8-bit integer (0..255)."; return false;
            case GameplayFieldKind.UInt16:
                if (ushort.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ushort u16)) { value = GameplayFieldValue.FromUInt(kind, u16); return true; }
                error = "Expected unsigned 16-bit integer."; return false;
            case GameplayFieldKind.UInt32:
                if (uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out uint u32)) { value = GameplayFieldValue.FromUInt(kind, u32); return true; }
                error = "Expected unsigned 32-bit integer."; return false;
            case GameplayFieldKind.UInt64:
                if (ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong u64)) { value = GameplayFieldValue.FromUInt(kind, u64); return true; }
                error = "Expected unsigned 64-bit integer."; return false;
            case GameplayFieldKind.Float32:
                if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f32) && float.IsFinite(f32))
                { value = GameplayFieldValue.FromFloat(kind, f32 == 0.0f ? 0.0f : f32); return true; }
                error = "Expected finite Float32 number."; return false;
            case GameplayFieldKind.Float64:
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double f64) && double.IsFinite(f64))
                { value = GameplayFieldValue.FromFloat(kind, f64 == 0.0 ? 0.0 : f64); return true; }
                error = "Expected finite Float64 number."; return false;
            case GameplayFieldKind.EntityGuid:
                if (allowNilEntityGuid && string.IsNullOrEmpty(s))
                { value = GameplayFieldValue.FromEntityGuid(default); return true; }
                if (TryParseStrictGuid(s, out Guid eg) && (allowNilEntityGuid || eg != Guid.Empty))
                { value = GameplayFieldValue.FromEntityGuid(eg == Guid.Empty ? default : EntityGuid.Parse(eg.ToString("D"))); return true; }
                error = allowNilEntityGuid
                    ? "Expected canonical EntityGuid or empty/nil (00000000-0000-0000-0000-000000000000) for world anchor."
                    : "Expected non-nil canonical EntityGuid."; return false;
            case GameplayFieldKind.AssetGuid:
                if (TryParseStrictGuid(s, out Guid ag) && ag != Guid.Empty)
                { value = GameplayFieldValue.FromAssetGuid(AssetGuid.Parse(ag.ToString("D"))); return true; }
                error = "Expected non-nil canonical AssetGuid."; return false;
            default:
                error = $"Unsupported scalar kind '{kind}'."; return false;
        }
    }

    public static string FormatScalarText(GameplayFieldValue v) => v.Kind switch
    {
        GameplayFieldKind.Int8 or GameplayFieldKind.Int16 or GameplayFieldKind.Int32 or GameplayFieldKind.Int64 =>
            v.IntValue.ToString(CultureInfo.InvariantCulture),
        GameplayFieldKind.UInt8 or GameplayFieldKind.UInt16 or GameplayFieldKind.UInt32 or GameplayFieldKind.UInt64 =>
            v.UIntValue.ToString(CultureInfo.InvariantCulture),
        GameplayFieldKind.Float32 => FormatFloat32((float)v.FloatValue),
        GameplayFieldKind.Float64 => FormatFloat64(v.FloatValue),
        GameplayFieldKind.EntityGuid => v.EntityGuidValue.IsNil ? "" : v.EntityGuidValue.ToString().ToLowerInvariant(),
        GameplayFieldKind.AssetGuid => v.AssetGuidValue.IsNil ? "" : v.AssetGuidValue.ToString().ToLowerInvariant(),
        _ => "",
    };

    public static GameplayComponentsLoadResult LoadFromFile(
        string filePath,
        AssetGuid expectedSceneGuid,
        IReadOnlyDictionary<string, GameplayComponentSchema> schemaByName)
    {
        if (!File.Exists(filePath))
        {
            return new GameplayComponentsLoadResult(
                GameplayComponentsDocument.Empty(expectedSceneGuid),
                FileExisted: false,
                ReadOnlyError: false,
                ErrorSummary: null,
                Array.Empty<GameplayComponentValidationDiagnostic>());
        }

        string text;
        try { text = File.ReadAllText(filePath, Encoding.UTF8); }
        catch (Exception ex)
        {
            var diag = new GameplayComponentValidationDiagnostic("GSC001", null, null, null, "", $"Could not read sidecar file: {ex.Message}");
            return new GameplayComponentsLoadResult(null, FileExisted: true, ReadOnlyError: true, diag.Message, new[] { diag });
        }

        return ParseJson(text, expectedSceneGuid, schemaByName);
    }

    public static GameplayComponentsLoadResult ParseJson(
        string jsonText,
        AssetGuid expectedSceneGuid,
        IReadOnlyDictionary<string, GameplayComponentSchema> schemaByName)
    {
        var diags = new List<GameplayComponentValidationDiagnostic>();
        byte[] utf8 = Encoding.UTF8.GetBytes(jsonText ?? "");
        if (!TryParseStrictJson(utf8, diags, out StrictNode? root) || root is null)
        {
            return new GameplayComponentsLoadResult(null, FileExisted: true, ReadOnlyError: true,
                diags.FirstOrDefault()?.Message ?? "Invalid JSON in component sidecar.", diags);
        }

        if (root.Kind != StrictKind.Object)
        {
            var d = new GameplayComponentValidationDiagnostic("GSC001", null, null, null, "", "Root JSON value must be an object.");
            return new GameplayComponentsLoadResult(null, true, true, d.Message, new[] { d });
        }

        foreach (string k in root.Props!.Keys)
        {
            if (k is not ("schema" or "scene" or "entities"))
                diags.Add(new("GSC001", null, null, null, "/" + EscapePointer(k), $"Unknown top-level property '{k}'."));
        }

        if (!root.Props.TryGetValue("schema", out StrictNode? schemaVal) || schemaVal.Kind != StrictKind.String ||
            !string.Equals(schemaVal.Str, SchemaId, StringComparison.Ordinal))
        {
            string got = schemaVal?.Kind == StrictKind.String ? schemaVal.Str ?? "" : "<missing>";
            var d = new GameplayComponentValidationDiagnostic("GSC001", null, null, null, "/schema",
                $"Unsupported or missing schema '{got}' (expected '{SchemaId}'). File opened read-only.");
            diags.Add(d);
            return new GameplayComponentsLoadResult(null, true, true, d.Message, diags);
        }

        AssetGuid parsedScene = expectedSceneGuid;
        if (!root.Props.TryGetValue("scene", out StrictNode? sceneVal) || sceneVal.Kind != StrictKind.String ||
            !TryParseStrictGuid(sceneVal.Str!, out Guid rawScene) || rawScene == Guid.Empty)
        {
            diags.Add(new("GSC002", null, null, null, "/scene", "Field 'scene' must be a non-nil canonical GUID."));
        }
        else
        {
            parsedScene = AssetGuid.Parse(rawScene.ToString("D"));
            if (!expectedSceneGuid.IsNil && parsedScene != expectedSceneGuid)
            {
                diags.Add(new("GSC002", null, null, null, "/scene",
                    $"Scene GUID '{parsedScene}' does not match active scene '{expectedSceneGuid}'."));
            }
        }

        if (!root.Props.TryGetValue("entities", out StrictNode? entitiesVal) || entitiesVal.Kind != StrictKind.Array)
        {
            diags.Add(new("GSC001", null, null, null, "/entities", "Missing required array 'entities'."));
            return new GameplayComponentsLoadResult(null, true, true, diags[0].Message, diags);
        }

        if (diags.Any(d => d.Code == "GSC001" || (d.Code == "GSC002" && d.Pointer == "/scene")))
        {
            return new GameplayComponentsLoadResult(null, true, true, diags[0].Message, diags);
        }

        var entityMap = new Dictionary<EntityGuid, IReadOnlyList<GameplayComponentData>>();
        var seenEntities = new HashSet<EntityGuid>();
        bool structuralFatal = false;

        for (int ei = 0; ei < entitiesVal.Items!.Count; ++ei)
        {
            string ePtr = $"/entities/{ei}";
            StrictNode eObj = entitiesVal.Items[ei];
            if (eObj.Kind != StrictKind.Object)
            {
                diags.Add(new("GSC001", null, null, null, ePtr, "Entity entry must be a JSON object."));
                structuralFatal = true;
                continue;
            }
            foreach (string k in eObj.Props!.Keys)
            {
                if (k is not ("entity" or "components"))
                {
                    diags.Add(new("GSC001", null, null, null, $"{ePtr}/{EscapePointer(k)}", $"Unknown entity property '{k}'."));
                    structuralFatal = true;
                }
            }
            if (!eObj.Props.TryGetValue("entity", out StrictNode? egNode) || egNode.Kind != StrictKind.String ||
                !TryParseStrictGuid(egNode.Str!, out Guid rawEnt) || rawEnt == Guid.Empty)
            {
                diags.Add(new("GSC002", null, null, null, $"{ePtr}/entity", "Entity GUID must be a non-nil canonical GUID."));
                structuralFatal = true;
                continue;
            }
            EntityGuid entGuid = EntityGuid.Parse(rawEnt.ToString("D"));
            string entStr = entGuid.ToString();
            if (!seenEntities.Add(entGuid))
            {
                diags.Add(new("GSC003", entStr, null, null, $"{ePtr}/entity", $"Duplicate entity entry '{entStr}'."));
                structuralFatal = true;
                continue;
            }
            if (!eObj.Props.TryGetValue("components", out StrictNode? compsNode) || compsNode.Kind != StrictKind.Array)
            {
                diags.Add(new("GSC001", entStr, null, null, $"{ePtr}/components", "Missing required array 'components'."));
                structuralFatal = true;
                continue;
            }

            var compList = new List<GameplayComponentData>();
            var seenComps = new HashSet<string>(StringComparer.Ordinal);
            for (int ci = 0; ci < compsNode.Items!.Count; ++ci)
            {
                string cPtr = $"{ePtr}/components/{ci}";
                StrictNode cObj = compsNode.Items[ci];
                if (cObj.Kind != StrictKind.Object)
                {
                    diags.Add(new("GSC001", entStr, null, null, cPtr, "Component entry must be a JSON object."));
                    structuralFatal = true;
                    continue;
                }
                foreach (string k in cObj.Props!.Keys)
                {
                    if (k is not ("type" or "fields"))
                    {
                        diags.Add(new("GSC001", entStr, null, null, $"{cPtr}/{EscapePointer(k)}", $"Unknown component property '{k}'."));
                        structuralFatal = true;
                    }
                }
                if (!cObj.Props.TryGetValue("type", out StrictNode? tNode) || tNode.Kind != StrictKind.String || string.IsNullOrWhiteSpace(tNode.Str))
                {
                    diags.Add(new("GSC004", entStr, null, null, $"{cPtr}/type", "Component missing required string 'type'."));
                    structuralFatal = true;
                    continue;
                }
                string typeName = tNode.Str!;
                if (!seenComps.Add(typeName))
                {
                    diags.Add(new("GSC003", entStr, typeName, null, $"{cPtr}/type", $"Duplicate component '{typeName}' on entity '{entStr}'."));
                    structuralFatal = true;
                    continue;
                }
                if (!schemaByName.TryGetValue(typeName, out GameplayComponentSchema? schema))
                {
                    diags.Add(new("GSC004", entStr, typeName, null, $"{cPtr}/type", $"Unknown component type '{typeName}' not in gameplay schema."));
                    structuralFatal = true;
                    continue;
                }
                if (!cObj.Props.TryGetValue("fields", out StrictNode? fieldsNode) || fieldsNode.Kind != StrictKind.Object)
                {
                    diags.Add(new("GSC005", entStr, typeName, null, $"{cPtr}/fields", "Component missing required object 'fields'."));
                    structuralFatal = true;
                    continue;
                }

                var fieldSchemaMap = schema.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
                foreach (string fk in fieldsNode.Props!.Keys)
                {
                    if (!fieldSchemaMap.ContainsKey(fk))
                    {
                        diags.Add(new("GSC005", entStr, typeName, fk, $"{cPtr}/fields/{EscapePointer(fk)}", $"Unknown field '{fk}' on '{typeName}'."));
                        structuralFatal = true;
                    }
                }

                var parsedFields = new Dictionary<string, GameplayFieldValue>(schema.Fields.Count, StringComparer.Ordinal);
                foreach (GameplayFieldSchema fs in schema.Fields)
                {
                    string fPtr = $"{cPtr}/fields/{EscapePointer(fs.Name)}";
                    if (!TryParseKind(fs.Kind, out GameplayFieldKind fKind) || fKind == GameplayFieldKind.Struct)
                    {
                        diags.Add(new("GSC004", entStr, typeName, fs.Name, fPtr, $"Field kind '{fs.Kind}' is not persistable in v1."));
                        structuralFatal = true;
                        continue;
                    }
                    if (!fieldsNode.Props.TryGetValue(fs.Name, out StrictNode? rawVal))
                    {
                        diags.Add(new("GSC005", entStr, typeName, fs.Name, fPtr, $"Missing required field '{fs.Name}' ({fs.Kind})."));
                        structuralFatal = true;
                        continue;
                    }
                    if (TryParseJsonField(rawVal, fKind, entStr, typeName, fs.Name, fPtr, diags, out GameplayFieldValue fv))
                        parsedFields[fs.Name] = fv;
                    else
                        structuralFatal = true;
                }
                if (parsedFields.Count == schema.Fields.Count)
                    compList.Add(new GameplayComponentData(typeName, parsedFields));
            }
            if (compList.Count > 0) entityMap[entGuid] = compList;
        }

        if (structuralFatal)
        {
            return new GameplayComponentsLoadResult(null, FileExisted: true, ReadOnlyError: true,
                diags.FirstOrDefault()?.Message ?? "Component sidecar failed validation and was opened read-only.", diags);
        }

        var doc = new GameplayComponentsDocument(parsedScene, entityMap);
        return new GameplayComponentsLoadResult(doc, FileExisted: true, ReadOnlyError: false, null, diags);
    }

    public static IReadOnlyList<GameplayComponentValidationDiagnostic> Validate(
        GameplayComponentsDocument doc,
        IReadOnlyDictionary<string, GameplayComponentSchema> schemaByName,
        IReadOnlySet<EntityGuid>? liveSceneEntities)
    {
        var diags = new List<GameplayComponentValidationDiagnostic>();
        var orderedEntities = doc.Entities.Keys.OrderBy(g => g.ToString(), StringComparer.Ordinal).ToList();

        for (int ei = 0; ei < orderedEntities.Count; ++ei)
        {
            EntityGuid entGuid = orderedEntities[ei];
            string entStr = entGuid.ToString();
            string ePtr = $"/entities/{ei}";
            if (liveSceneEntities is not null && !liveSceneEntities.Contains(entGuid))
            {
                diags.Add(new("GSC002", entStr, null, null, $"{ePtr}/entity",
                    $"Entity '{entStr}' no longer exists in the open scene (orphan component entry)."));
            }

            IReadOnlyList<GameplayComponentData> comps = doc.Entities[entGuid];
            for (int ci = 0; ci < comps.Count; ++ci)
            {
                GameplayComponentData comp = comps[ci];
                string cPtr = $"{ePtr}/components/{ci}";
                if (!schemaByName.TryGetValue(comp.TypeName, out GameplayComponentSchema? schema))
                {
                    diags.Add(new("GSC004", entStr, comp.TypeName, null, $"{cPtr}/type",
                        $"Unknown component type '{comp.TypeName}' not present in current gameplay schema."));
                    continue;
                }

                var expectedNames = new HashSet<string>(schema.Fields.Select(f => f.Name), StringComparer.Ordinal);
                foreach (string fk in comp.Fields.Keys)
                {
                    if (!expectedNames.Contains(fk))
                        diags.Add(new("GSC005", entStr, comp.TypeName, fk, $"{cPtr}/fields/{EscapePointer(fk)}", $"Unknown field '{fk}'."));
                }

                foreach (GameplayFieldSchema fs in schema.Fields)
                {
                    string fPtr = $"{cPtr}/fields/{EscapePointer(fs.Name)}";
                    if (!TryParseKind(fs.Kind, out GameplayFieldKind expectedKind) || expectedKind == GameplayFieldKind.Struct)
                    {
                        diags.Add(new("GSC004", entStr, comp.TypeName, fs.Name, fPtr, $"Field kind '{fs.Kind}' is not persistable in v1."));
                        continue;
                    }
                    if (!comp.Fields.TryGetValue(fs.Name, out GameplayFieldValue val))
                    {
                        diags.Add(new("GSC005", entStr, comp.TypeName, fs.Name, fPtr, $"Missing required field '{fs.Name}'."));
                        continue;
                    }
                    if (val.Kind != expectedKind)
                    {
                        diags.Add(new("GSC005", entStr, comp.TypeName, fs.Name, fPtr, $"Field '{fs.Name}' kind mismatch (expected {expectedKind})."));
                        continue;
                    }

                    ValidateFieldValue(val, entStr, comp.TypeName, fs.Name, fPtr, liveSceneEntities, diags);
                }

                // Built-in BoxCollider/TriggerBox semantic validation (Spec 0221 R2, Spec 0222 R2).
                if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInBoxColliderTypeName, StringComparison.Ordinal) ||
                    string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInTriggerBoxTypeName, StringComparison.Ordinal))
                {
                    if (comp.Fields.TryGetValue("LocalHalfExtents", out GameplayFieldValue he) &&
                        (he.VectorValue.X < 0.0f || he.VectorValue.Y < 0.0f || he.VectorValue.Z < 0.0f))
                    {
                        diags.Add(new("GSC005", entStr, comp.TypeName, "LocalHalfExtents", $"{cPtr}/fields/LocalHalfExtents",
                            "LocalHalfExtents must have non-negative components."));
                    }
                    foreach (string flag in new[] { "Enabled", "InheritScale", "InheritRotation" })
                    {
                        if (comp.Fields.TryGetValue(flag, out GameplayFieldValue fv) && fv.UIntValue > 1UL)
                            diags.Add(new("GSC005", entStr, comp.TypeName, flag, $"{cPtr}/fields/{flag}", $"Field '{flag}' must be 0 or 1."));
                    }
                }
                else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, StringComparison.Ordinal))
                {
                    if (comp.Fields.TryGetValue("Scale", out GameplayFieldValue sc) &&
                        (!double.IsFinite(sc.FloatValue) || sc.FloatValue <= 0.0))
                    {
                        diags.Add(new("GSC005", entStr, comp.TypeName, "Scale", $"{cPtr}/fields/Scale",
                            "Field 'Scale' must be a finite positive number."));
                    }
                    foreach (string flag in new[] { "AutoPlay", "Loop", "FollowRotation", "Enabled" })
                    {
                        if (comp.Fields.TryGetValue(flag, out GameplayFieldValue fv) && fv.UIntValue > 1UL)
                            diags.Add(new("GSC005", entStr, comp.TypeName, flag, $"{cPtr}/fields/{flag}", $"Field '{flag}' must be 0 or 1."));
                    }
                }
                else
                {
                    ValidateBuiltInPhysics3DComponent(comp, entStr, cPtr, diags);
                }
            }
        }

        return diags;
    }

    private static void ValidateBuiltInPhysics3DComponent(
        GameplayComponentData comp, string entStr, string cPtr, List<GameplayComponentValidationDiagnostic> diags)
    {
        void CheckFlag(string name)
        {
            if (comp.Fields.TryGetValue(name, out GameplayFieldValue v) && v.UIntValue > 1UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, name, $"{cPtr}/fields/{name}", $"Field '{name}' must be 0 or 1."));
        }
        void CheckNonNeg(string name)
        {
            if (comp.Fields.TryGetValue(name, out GameplayFieldValue v) && (!double.IsFinite(v.FloatValue) || v.FloatValue < 0.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, name, $"{cPtr}/fields/{name}", $"Field '{name}' must be a finite non-negative number."));
        }
        void CheckPos(string name)
        {
            if (comp.Fields.TryGetValue(name, out GameplayFieldValue v) && (!double.IsFinite(v.FloatValue) || v.FloatValue <= 0.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, name, $"{cPtr}/fields/{name}", $"Field '{name}' must be a finite positive number."));
        }
        void CheckPosVec3(string name)
        {
            if (comp.Fields.TryGetValue(name, out GameplayFieldValue v) &&
                (!float.IsFinite(v.VectorValue.X) || !float.IsFinite(v.VectorValue.Y) || !float.IsFinite(v.VectorValue.Z) ||
                 v.VectorValue.X <= 0.0f || v.VectorValue.Y <= 0.0f || v.VectorValue.Z <= 0.0f))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, name, $"{cPtr}/fields/{name}", $"Field '{name}' must have strictly positive finite components."));
            }
        }

        if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInPhysicsMaterial3DTypeName, StringComparison.Ordinal))
        {
            CheckNonNeg("Friction");
            CheckNonNeg("Restitution");
            CheckNonNeg("LinearDamping");
            CheckNonNeg("AngularDamping");
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal))
        {
            ulong mt = comp.Fields.TryGetValue("MotionType", out GameplayFieldValue mtv) ? mtv.UIntValue : 0UL;
            if (mt > 2UL) diags.Add(new("GSC005", entStr, comp.TypeName, "MotionType", $"{cPtr}/fields/MotionType", "MotionType must be 0, 1, or 2."));
            if (comp.Fields.TryGetValue("MotionQuality", out GameplayFieldValue mqv) && mqv.UIntValue > 1UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "MotionQuality", $"{cPtr}/fields/MotionQuality", "MotionQuality must be 0 or 1."));
            CheckFlag("AllowSleep");
            CheckFlag("SyncTransformToWorld");
            if (mt == 1UL) CheckPos("Mass"); else CheckNonNeg("Mass");
            CheckNonNeg("Friction");
            CheckNonNeg("Restitution");
            CheckNonNeg("LinearDamping");
            CheckNonNeg("AngularDamping");
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInBoxCollider3DTypeName, StringComparison.Ordinal))
        {
            CheckPosVec3("HalfExtents");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInSphereCollider3DTypeName, StringComparison.Ordinal))
        {
            CheckPos("Radius");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInCapsuleCollider3DTypeName, StringComparison.Ordinal))
        {
            CheckPos("Radius");
            CheckPos("HalfHeight");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInMeshCollider3DTypeName, StringComparison.Ordinal))
        {
            if (comp.Fields.TryGetValue("ShapeMode", out GameplayFieldValue smv) && smv.UIntValue > 1UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "ShapeMode", $"{cPtr}/fields/ShapeMode", "ShapeMode must be 0 (StaticTriangleMesh) or 1 (ConvexHull)."));
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
            CheckNonNeg("ConvexHullMaxError");
            if (comp.Fields.TryGetValue("SimplifyTargetRatio", out GameplayFieldValue srv) &&
                (!double.IsFinite(srv.FloatValue) || srv.FloatValue <= 0.0 || srv.FloatValue > 1.0))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "SimplifyTargetRatio", $"{cPtr}/fields/SimplifyTargetRatio", "SimplifyTargetRatio must be in (0, 1]."));
            }
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInHeightFieldCollider3DTypeName, StringComparison.Ordinal))
        {
            CheckPosVec3("Scale");
            CheckFlag("Enabled");
            ulong blockSize = comp.Fields.TryGetValue("BlockSize", out GameplayFieldValue bsv) ? bsv.UIntValue : 2UL;
            if (blockSize < 2UL || blockSize > 8UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "BlockSize", $"{cPtr}/fields/BlockSize", "BlockSize must be in [2, 8]."));
            if (comp.Fields.TryGetValue("SampleCount", out GameplayFieldValue scv) && scv.UIntValue > 0UL &&
                blockSize >= 2UL && blockSize <= 8UL &&
                (scv.UIntValue < blockSize * 2UL || (scv.UIntValue % blockSize) != 0UL))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "SampleCount", $"{cPtr}/fields/SampleCount", "SampleCount must be 0 (auto) or a multiple of BlockSize >= 2 * BlockSize."));
            }
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInCharacterController3DTypeName, StringComparison.Ordinal))
        {
            CheckPos("Radius");
            CheckPos("Height");
            CheckPos("Mass");
            CheckNonNeg("MaxStrength");
            CheckNonNeg("MaxStepHeight");
            CheckNonNeg("StickToFloorStepDown");
            CheckNonNeg("MoveSpeed");
            CheckNonNeg("JumpSpeed");
            CheckNonNeg("CoyoteTime");
            CheckNonNeg("JumpBufferTime");
            if (comp.Fields.TryGetValue("Radius", out GameplayFieldValue rv) && comp.Fields.TryGetValue("Height", out GameplayFieldValue hv) &&
                double.IsFinite(rv.FloatValue) && double.IsFinite(hv.FloatValue) && rv.FloatValue > 0.0 &&
                hv.FloatValue < 2.0 * (rv.FloatValue + 0.01) - 1e-5)
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "Height", $"{cPtr}/fields/Height", "Height must be >= 2 * (Radius + 0.01)."));
            }
            if (comp.Fields.TryGetValue("MaxSlopeDegrees", out GameplayFieldValue sv) &&
                (!double.IsFinite(sv.FloatValue) || sv.FloatValue <= 0.0 || sv.FloatValue > 89.0))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "MaxSlopeDegrees", $"{cPtr}/fields/MaxSlopeDegrees", "MaxSlopeDegrees must be in (0, 89]."));
            }
            if (comp.Fields.TryGetValue("AirControl", out GameplayFieldValue av) &&
                (!double.IsFinite(av.FloatValue) || av.FloatValue < 0.0 || av.FloatValue > 1.0))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "AirControl", $"{cPtr}/fields/AirControl", "AirControl must be in [0, 1]."));
            }
            if (comp.Fields.TryGetValue("GravityFactor", out GameplayFieldValue gv) && !double.IsFinite(gv.FloatValue))
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "GravityFactor", $"{cPtr}/fields/GravityFactor", "GravityFactor must be finite."));
            }
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x3FUL) != 0UL)
            {
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x3F)."));
            }
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInFixedJoint3DTypeName, StringComparison.Ordinal))
        {
            CheckNonNeg("BreakForce");
            CheckNonNeg("BreakTorque");
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x0FUL) != 0UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x0F)."));
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInHingeJoint3DTypeName, StringComparison.Ordinal))
        {
            CheckNonNeg("LimitSpringFrequency");
            CheckNonNeg("LimitSpringDamping");
            CheckNonNeg("MaxFrictionTorque");
            CheckNonNeg("MotorMaxTorque");
            CheckNonNeg("BreakForce");
            CheckNonNeg("BreakTorque");
            if (comp.Fields.TryGetValue("LocalAxis", out GameplayFieldValue la) &&
                new Vector3(la.VectorValue.X, la.VectorValue.Y, la.VectorValue.Z).LengthSquared() <= 1e-10f)
                diags.Add(new("GSC005", entStr, comp.TypeName, "LocalAxis", $"{cPtr}/fields/LocalAxis", "Field 'LocalAxis' must be non-zero."));
            if (comp.Fields.TryGetValue("ConnectedLocalAxis", out GameplayFieldValue cla) &&
                new Vector3(cla.VectorValue.X, cla.VectorValue.Y, cla.VectorValue.Z).LengthSquared() <= 1e-10f)
                diags.Add(new("GSC005", entStr, comp.TypeName, "ConnectedLocalAxis", $"{cPtr}/fields/ConnectedLocalAxis", "Field 'ConnectedLocalAxis' must be non-zero."));
            if (comp.Fields.TryGetValue("LimitsMinDegrees", out GameplayFieldValue lmin) &&
                (!double.IsFinite(lmin.FloatValue) || lmin.FloatValue < -180.001 || lmin.FloatValue > 0.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, "LimitsMinDegrees", $"{cPtr}/fields/LimitsMinDegrees", "LimitsMinDegrees must be in [-180, 0]."));
            if (comp.Fields.TryGetValue("LimitsMaxDegrees", out GameplayFieldValue lmax) &&
                (!double.IsFinite(lmax.FloatValue) || lmax.FloatValue < 0.0 || lmax.FloatValue > 180.001))
                diags.Add(new("GSC005", entStr, comp.TypeName, "LimitsMaxDegrees", $"{cPtr}/fields/LimitsMaxDegrees", "LimitsMaxDegrees must be in [0, 180]."));
            if (comp.Fields.TryGetValue("MotorMode", out GameplayFieldValue mm) && mm.UIntValue > 3UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "MotorMode", $"{cPtr}/fields/MotorMode", "MotorMode must be 0, 1, 2, or 3."));
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x0FUL) != 0UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x0F)."));
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInDistanceJoint3DTypeName, StringComparison.Ordinal))
        {
            CheckNonNeg("SpringFrequency");
            CheckNonNeg("SpringDamping");
            CheckNonNeg("BreakForce");
            if (comp.Fields.TryGetValue("MinDistance", out GameplayFieldValue dmin) &&
                comp.Fields.TryGetValue("MaxDistance", out GameplayFieldValue dmax) &&
                (dmin.FloatValue >= 0.0 || dmax.FloatValue >= 0.0) &&
                (dmin.FloatValue < 0.0 || dmax.FloatValue < 0.0 || dmin.FloatValue > dmax.FloatValue))
                diags.Add(new("GSC005", entStr, comp.TypeName, "MaxDistance", $"{cPtr}/fields/MaxDistance", "MinDistance/MaxDistance must both be < 0 (auto) or satisfy 0 <= MinDistance <= MaxDistance."));
            if (comp.Fields.TryGetValue("SpringMode", out GameplayFieldValue sm) && sm.UIntValue > 2UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "SpringMode", $"{cPtr}/fields/SpringMode", "SpringMode must be 0, 1, or 2."));
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x0FUL) != 0UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x0F)."));
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVehicleChassis3DTypeName, StringComparison.Ordinal))
        {
            CheckPos("EngineMaxTorque");
            CheckPos("EngineMinRpm");
            CheckPos("EngineMaxRpm");
            CheckPos("EngineInertia");
            CheckPos("ClutchStrength");
            CheckNonNeg("AntiRollStiffnessFront");
            CheckNonNeg("AntiRollStiffnessRear");
            if (comp.Fields.TryGetValue("EngineMinRpm", out GameplayFieldValue emin) &&
                comp.Fields.TryGetValue("EngineMaxRpm", out GameplayFieldValue emax) &&
                emax.FloatValue <= emin.FloatValue)
                diags.Add(new("GSC005", entStr, comp.TypeName, "EngineMaxRpm", $"{cPtr}/fields/EngineMaxRpm", "EngineMaxRpm must be strictly greater than EngineMinRpm."));
            if (comp.Fields.TryGetValue("ShiftDownRpm", out GameplayFieldValue sd) &&
                comp.Fields.TryGetValue("ShiftUpRpm", out GameplayFieldValue su) &&
                su.FloatValue <= sd.FloatValue)
                diags.Add(new("GSC005", entStr, comp.TypeName, "ShiftUpRpm", $"{cPtr}/fields/ShiftUpRpm", "ShiftUpRpm must be strictly greater than ShiftDownRpm."));
            if (comp.Fields.TryGetValue("DifferentialLimitedSlipRatio", out GameplayFieldValue lsd) &&
                (!double.IsFinite(lsd.FloatValue) || lsd.FloatValue <= 1.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, "DifferentialLimitedSlipRatio", $"{cPtr}/fields/DifferentialLimitedSlipRatio", "DifferentialLimitedSlipRatio must be > 1.0."));
            if (comp.Fields.TryGetValue("MaxPitchRollDegrees", out GameplayFieldValue mpr) &&
                (!double.IsFinite(mpr.FloatValue) || mpr.FloatValue <= 0.0 || mpr.FloatValue > 180.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, "MaxPitchRollDegrees", $"{cPtr}/fields/MaxPitchRollDegrees", "MaxPitchRollDegrees must be in (0, 180]."));
            if (comp.Fields.TryGetValue("LocalUp", out GameplayFieldValue lu) &&
                comp.Fields.TryGetValue("LocalForward", out GameplayFieldValue lf))
            {
                var upV = new Vector3(lu.VectorValue.X, lu.VectorValue.Y, lu.VectorValue.Z);
                var fwdV = new Vector3(lf.VectorValue.X, lf.VectorValue.Y, lf.VectorValue.Z);
                if (upV.LengthSquared() <= 1e-10f || fwdV.LengthSquared() <= 1e-10f ||
                    Vector3.Cross(Vector3.Normalize(upV), Vector3.Normalize(fwdV)).LengthSquared() <= 1e-6f)
                    diags.Add(new("GSC005", entStr, comp.TypeName, "LocalForward", $"{cPtr}/fields/LocalForward", "LocalUp and LocalForward must be non-zero and non-collinear."));
            }
            if (comp.Fields.TryGetValue("DriveMode", out GameplayFieldValue dm) && dm.UIntValue > 2UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "DriveMode", $"{cPtr}/fields/DriveMode", "DriveMode must be 0, 1, or 2."));
            if (comp.Fields.TryGetValue("CollisionTesterKind", out GameplayFieldValue ct) && ct.UIntValue > 2UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "CollisionTesterKind", $"{cPtr}/fields/CollisionTesterKind", "CollisionTesterKind must be 0, 1, or 2."));
            if (comp.Fields.TryGetValue("TransmissionMode", out GameplayFieldValue tm) && tm.UIntValue > 1UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "TransmissionMode", $"{cPtr}/fields/TransmissionMode", "TransmissionMode must be 0 or 1."));
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x03UL) != 0UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x03)."));
        }
        else if (string.Equals(comp.TypeName, GameplaySchemaInspectorModel.BuiltInVehicleWheel3DTypeName, StringComparison.Ordinal))
        {
            CheckNonNeg("SuspensionMinLength");
            CheckPos("SuspensionFrequency");
            CheckNonNeg("SuspensionDamping");
            CheckPos("Radius");
            CheckPos("Width");
            CheckNonNeg("MaxBrakeTorque");
            CheckNonNeg("MaxHandBrakeTorque");
            CheckPos("LongitudinalFriction");
            CheckPos("LateralFriction");
            if (comp.Fields.TryGetValue("SuspensionDirection", out GameplayFieldValue sdir) &&
                new Vector3(sdir.VectorValue.X, sdir.VectorValue.Y, sdir.VectorValue.Z).LengthSquared() <= 1e-10f)
                diags.Add(new("GSC005", entStr, comp.TypeName, "SuspensionDirection", $"{cPtr}/fields/SuspensionDirection", "SuspensionDirection must be non-zero."));
            if (comp.Fields.TryGetValue("SuspensionMinLength", out GameplayFieldValue smin) &&
                comp.Fields.TryGetValue("SuspensionMaxLength", out GameplayFieldValue smax) &&
                smax.FloatValue < smin.FloatValue)
                diags.Add(new("GSC005", entStr, comp.TypeName, "SuspensionMaxLength", $"{cPtr}/fields/SuspensionMaxLength", "SuspensionMaxLength must be >= SuspensionMinLength."));
            if (comp.Fields.TryGetValue("MaxSteerDegrees", out GameplayFieldValue ms) &&
                (!double.IsFinite(ms.FloatValue) || ms.FloatValue < 0.0 || ms.FloatValue > 85.0))
                diags.Add(new("GSC005", entStr, comp.TypeName, "MaxSteerDegrees", $"{cPtr}/fields/MaxSteerDegrees", "MaxSteerDegrees must be in [0, 85]."));
            if (comp.Fields.TryGetValue("WheelSide", out GameplayFieldValue ws) && ws.UIntValue > 1UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "WheelSide", $"{cPtr}/fields/WheelSide", "WheelSide must be 0 (Left) or 1 (Right)."));
            if (comp.Fields.TryGetValue("Flags", out GameplayFieldValue fv) && (fv.UIntValue & ~0x1FUL) != 0UL)
                diags.Add(new("GSC005", entStr, comp.TypeName, "Flags", $"{cPtr}/fields/Flags", "Flags contains unsupported bitflags (valid mask 0x1F)."));
        }
    }

    // Deterministic canonical UTF-8 JSON matching Atlantis.Engine.SceneComponents.WriteCanonicalJson byte-for-byte.
    public static string WriteCanonicalJson(GameplayComponentsDocument doc)
    {
        var entities = doc.Entities
            .Where(kv => kv.Value.Count > 0)
            .OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"schema\": \"").Append(SchemaId).Append("\",\n");
        sb.Append("  \"scene\": \"").Append(doc.SceneGuid.ToString().ToLowerInvariant()).Append("\",\n");
        sb.Append("  \"entities\": [");
        if (entities.Count > 0) sb.Append('\n');
        for (int ei = 0; ei < entities.Count; ++ei)
        {
            EntityGuid entGuid = entities[ei].Key;
            var comps = entities[ei].Value.OrderBy(c => c.TypeName, StringComparer.Ordinal).ToList();
            sb.Append("    {\n");
            sb.Append("      \"entity\": \"").Append(entGuid.ToString().ToLowerInvariant()).Append("\",\n");
            sb.Append("      \"components\": [");
            if (comps.Count > 0) sb.Append('\n');
            for (int ci = 0; ci < comps.Count; ++ci)
            {
                GameplayComponentData comp = comps[ci];
                var fieldNames = comp.Fields.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                sb.Append("        {\n");
                sb.Append("          \"type\": \"").Append(EscapeJsonString(comp.TypeName)).Append("\",\n");
                sb.Append("          \"fields\": {");
                if (fieldNames.Count > 0) sb.Append('\n');
                for (int fi = 0; fi < fieldNames.Count; ++fi)
                {
                    string fname = fieldNames[fi];
                    sb.Append("            \"").Append(EscapeJsonString(fname)).Append("\": ");
                    AppendFieldValueJson(sb, comp.Fields[fname]);
                    if (fi + 1 < fieldNames.Count) sb.Append(',');
                    sb.Append('\n');
                }
                sb.Append(fieldNames.Count > 0 ? "          }\n" : "}\n");
                sb.Append(ci + 1 < comps.Count ? "        },\n" : "        }\n");
            }
            sb.Append(comps.Count > 0 ? "      ]\n" : "]\n");
            sb.Append(ei + 1 < entities.Count ? "    },\n" : "    }\n");
        }
        sb.Append(entities.Count > 0 ? "  ]\n" : "]\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    public static bool SaveAtomically(
        string filePath,
        GameplayComponentsDocument doc,
        IReadOnlyDictionary<string, GameplayComponentSchema> schemaByName,
        IReadOnlySet<EntityGuid>? liveSceneEntities,
        out IReadOnlyList<GameplayComponentValidationDiagnostic> diagnostics,
        out string? ioError)
    {
        ioError = null;
        diagnostics = Validate(doc, schemaByName, liveSceneEntities);
        if (diagnostics.Count > 0) return false;

        string json = WriteCanonicalJson(doc);
        byte[] bytes = Utf8NoBom.GetBytes(json);
        string fullPath = Path.GetFullPath(filePath);
        string dir = Path.GetDirectoryName(fullPath)!;
        string tmpPath = fullPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, fullPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            ioError = $"Failed to save gameplay components: {ex.Message}";
            return false;
        }
    }

    public static bool TryParseStrictGuid(string text, out Guid guid)
    {
        guid = Guid.Empty;
        if (text is null || text.Length != 36) return false;
        if (text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-') return false;
        return Guid.TryParseExact(text, "D", out guid);
    }

    private static void ValidateFieldValue(
        GameplayFieldValue val, string entStr, string typeName, string fieldName, string ptr,
        IReadOnlySet<EntityGuid>? liveSceneEntities, List<GameplayComponentValidationDiagnostic> diags)
    {
        switch (val.Kind)
        {
            case GameplayFieldKind.Float32:
                if (!float.IsFinite((float)val.FloatValue))
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Field '{fieldName}' must be finite."));
                break;
            case GameplayFieldKind.Float64:
                if (!double.IsFinite(val.FloatValue))
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Field '{fieldName}' must be finite."));
                break;
            case GameplayFieldKind.Vector2:
                if (!float.IsFinite(val.VectorValue.X) || !float.IsFinite(val.VectorValue.Y))
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Field '{fieldName}' must have finite components."));
                break;
            case GameplayFieldKind.Vector3:
                if (!float.IsFinite(val.VectorValue.X) || !float.IsFinite(val.VectorValue.Y) || !float.IsFinite(val.VectorValue.Z))
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Field '{fieldName}' must have finite components."));
                break;
            case GameplayFieldKind.Vector4:
            case GameplayFieldKind.Quaternion:
                if (!float.IsFinite(val.VectorValue.X) || !float.IsFinite(val.VectorValue.Y) ||
                    !float.IsFinite(val.VectorValue.Z) || !float.IsFinite(val.VectorValue.W))
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Field '{fieldName}' must have finite components."));
                break;
            case GameplayFieldKind.EntityGuid:
                if (val.EntityGuidValue.IsNil)
                {
                    if (!IsOptionalWorldJointEntityField(typeName, fieldName))
                        diags.Add(new("GSC002", entStr, typeName, fieldName, ptr, $"EntityGuid field '{fieldName}' must not be nil."));
                }
                else if (liveSceneEntities is not null && !liveSceneEntities.Contains(val.EntityGuidValue))
                {
                    diags.Add(new("GSC002", entStr, typeName, fieldName, ptr, $"EntityGuid '{val.EntityGuidValue}' does not exist in this scene."));
                }
                break;
            case GameplayFieldKind.AssetGuid:
                if (val.AssetGuidValue.IsNil)
                    diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"AssetGuid field '{fieldName}' must not be nil."));
                break;
        }
    }

    private static bool TryParseJsonField(
        StrictNode val, GameplayFieldKind kind, string entStr, string typeName, string fieldName, string ptr,
        List<GameplayComponentValidationDiagnostic> diags, out GameplayFieldValue result)
    {
        result = default;
        switch (kind)
        {
            case GameplayFieldKind.Int8:
                if (TryReadSigned(val, sbyte.MinValue, sbyte.MaxValue, out long i8)) { result = GameplayFieldValue.FromInt(kind, i8); return true; }
                break;
            case GameplayFieldKind.Int16:
                if (TryReadSigned(val, short.MinValue, short.MaxValue, out long i16)) { result = GameplayFieldValue.FromInt(kind, i16); return true; }
                break;
            case GameplayFieldKind.Int32:
                if (TryReadSigned(val, int.MinValue, int.MaxValue, out long i32)) { result = GameplayFieldValue.FromInt(kind, i32); return true; }
                break;
            case GameplayFieldKind.Int64:
                if (TryReadSigned(val, long.MinValue, long.MaxValue, out long i64)) { result = GameplayFieldValue.FromInt(kind, i64); return true; }
                break;
            case GameplayFieldKind.UInt8:
                if (TryReadUnsigned(val, byte.MaxValue, out ulong u8)) { result = GameplayFieldValue.FromUInt(kind, u8); return true; }
                break;
            case GameplayFieldKind.UInt16:
                if (TryReadUnsigned(val, ushort.MaxValue, out ulong u16)) { result = GameplayFieldValue.FromUInt(kind, u16); return true; }
                break;
            case GameplayFieldKind.UInt32:
                if (TryReadUnsigned(val, uint.MaxValue, out ulong u32)) { result = GameplayFieldValue.FromUInt(kind, u32); return true; }
                break;
            case GameplayFieldKind.UInt64:
                if (TryReadUnsigned(val, ulong.MaxValue, out ulong u64)) { result = GameplayFieldValue.FromUInt(kind, u64); return true; }
                break;
            case GameplayFieldKind.Float32:
                if (TryReadF32(val, out float f32)) { result = GameplayFieldValue.FromFloat(kind, f32); return true; }
                break;
            case GameplayFieldKind.Float64:
                if (TryReadF64(val, out double f64)) { result = GameplayFieldValue.FromFloat(kind, f64); return true; }
                break;
            case GameplayFieldKind.Vector2:
                if (TryReadVec(val, 2, out Vector4 v2)) { result = GameplayFieldValue.FromVector(kind, v2); return true; }
                break;
            case GameplayFieldKind.Vector3:
                if (TryReadVec(val, 3, out Vector4 v3)) { result = GameplayFieldValue.FromVector(kind, v3); return true; }
                break;
            case GameplayFieldKind.Vector4:
            case GameplayFieldKind.Quaternion:
                if (TryReadVec(val, 4, out Vector4 v4)) { result = GameplayFieldValue.FromVector(kind, v4); return true; }
                break;
            case GameplayFieldKind.EntityGuid:
            {
                bool allowNil = IsOptionalWorldJointEntityField(typeName, fieldName);
                if (val.Kind == StrictKind.String && TryParseStrictGuid(val.Str!, out Guid eg) && (allowNil || eg != Guid.Empty))
                { result = GameplayFieldValue.FromEntityGuid(eg == Guid.Empty ? default : EntityGuid.Parse(eg.ToString("D"))); return true; }
                break;
            }
            case GameplayFieldKind.AssetGuid:
                if (val.Kind == StrictKind.String && TryParseStrictGuid(val.Str!, out Guid ag) && ag != Guid.Empty)
                { result = GameplayFieldValue.FromAssetGuid(AssetGuid.Parse(ag.ToString("D"))); return true; }
                break;
        }
        diags.Add(new("GSC005", entStr, typeName, fieldName, ptr, $"Invalid value for field '{fieldName}' ({kind})."));
        return false;
    }

    private static bool TryReadSigned(StrictNode n, long min, long max, out long value)
    {
        value = 0;
        if (n.Kind != StrictKind.Number || !IsStrictInteger(n.RawNumber!)) return false;
        return long.TryParse(n.RawNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static bool TryReadUnsigned(StrictNode n, ulong max, out ulong value)
    {
        value = 0;
        if (n.Kind != StrictKind.Number || !IsStrictInteger(n.RawNumber!) || n.RawNumber!.StartsWith('-')) return false;
        return ulong.TryParse(n.RawNumber, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= max;
    }

    private static bool IsStrictInteger(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        int i = raw[0] == '-' ? 1 : 0;
        if (i >= raw.Length) return false;
        for (; i < raw.Length; ++i)
            if (raw[i] < '0' || raw[i] > '9') return false;
        return true;
    }

    private static bool TryReadF32(StrictNode n, out float value)
    {
        value = 0;
        if (n.Kind != StrictKind.Number || !float.TryParse(n.RawNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !float.IsFinite(value))
            return false;
        if (value == 0.0f) value = 0.0f;
        return true;
    }

    private static bool TryReadF64(StrictNode n, out double value)
    {
        value = 0;
        if (n.Kind != StrictKind.Number || !double.TryParse(n.RawNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
            return false;
        if (value == 0.0) value = 0.0;
        return true;
    }

    private static bool TryReadVec(StrictNode n, int count, out Vector4 vec)
    {
        vec = default;
        if (n.Kind != StrictKind.Array || n.Items!.Count != count) return false;
        float[] a = new float[4];
        for (int i = 0; i < count; ++i)
        {
            if (!TryReadF32(n.Items[i], out a[i])) return false;
        }
        vec = new Vector4(a[0], a[1], a[2], a[3]);
        return true;
    }

    private static void AppendFieldValueJson(StringBuilder sb, GameplayFieldValue val)
    {
        switch (val.Kind)
        {
            case GameplayFieldKind.Int8:
            case GameplayFieldKind.Int16:
            case GameplayFieldKind.Int32:
            case GameplayFieldKind.Int64:
                sb.Append(val.IntValue.ToString(CultureInfo.InvariantCulture));
                break;
            case GameplayFieldKind.UInt8:
            case GameplayFieldKind.UInt16:
            case GameplayFieldKind.UInt32:
            case GameplayFieldKind.UInt64:
                sb.Append(val.UIntValue.ToString(CultureInfo.InvariantCulture));
                break;
            case GameplayFieldKind.Float32:
                sb.Append(FormatFloat32((float)val.FloatValue));
                break;
            case GameplayFieldKind.Float64:
                sb.Append(FormatFloat64(val.FloatValue));
                break;
            case GameplayFieldKind.Vector2:
                sb.Append('[').Append(FormatFloat32(val.VectorValue.X)).Append(", ").Append(FormatFloat32(val.VectorValue.Y)).Append(']');
                break;
            case GameplayFieldKind.Vector3:
                sb.Append('[').Append(FormatFloat32(val.VectorValue.X)).Append(", ").Append(FormatFloat32(val.VectorValue.Y))
                  .Append(", ").Append(FormatFloat32(val.VectorValue.Z)).Append(']');
                break;
            case GameplayFieldKind.Vector4:
            case GameplayFieldKind.Quaternion:
                sb.Append('[').Append(FormatFloat32(val.VectorValue.X)).Append(", ").Append(FormatFloat32(val.VectorValue.Y))
                  .Append(", ").Append(FormatFloat32(val.VectorValue.Z)).Append(", ").Append(FormatFloat32(val.VectorValue.W)).Append(']');
                break;
            case GameplayFieldKind.EntityGuid:
                sb.Append('"').Append(val.EntityGuidValue.ToString().ToLowerInvariant()).Append('"');
                break;
            case GameplayFieldKind.AssetGuid:
                sb.Append('"').Append(val.AssetGuidValue.ToString().ToLowerInvariant()).Append('"');
                break;
        }
    }

    private static string FormatFloat32(float v) => (v == 0.0f ? 0.0f : v).ToString("G", CultureInfo.InvariantCulture);
    private static string FormatFloat64(double v) => (v == 0.0 ? 0.0 : v).ToString("G", CultureInfo.InvariantCulture);
    private static string EscapeJsonString(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string EscapePointer(string token) => token.Replace("~", "~0").Replace("/", "~1");

    private enum StrictKind : byte { Object, Array, String, Number, Bool, Null }

    private sealed class StrictNode
    {
        public StrictKind Kind;
        public Dictionary<string, StrictNode>? Props;
        public List<StrictNode>? Items;
        public string? Str;
        public string? RawNumber;
    }

    private static bool TryParseStrictJson(byte[] utf8, List<GameplayComponentValidationDiagnostic> diags, out StrictNode? root)
    {
        root = null;
        try
        {
            var opts = new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };
            var reader = new Utf8JsonReader(utf8, opts);
            if (!reader.Read())
            {
                diags.Add(new("GSC001", null, null, null, "", "Empty JSON document."));
                return false;
            }
            root = ReadNode(ref reader, "", diags);
            if (root is null) return false;
            if (reader.Read())
            {
                diags.Add(new("GSC001", null, null, null, "", "Unexpected trailing tokens after root JSON value."));
                return false;
            }
            return diags.Count == 0;
        }
        catch (JsonException ex)
        {
            diags.Add(new("GSC001", null, null, null, "", $"JSON syntax error: {ex.Message}"));
            return false;
        }
    }

    private static StrictNode? ReadNode(ref Utf8JsonReader reader, string ptr, List<GameplayComponentValidationDiagnostic> diags)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var props = new Dictionary<string, StrictNode>(StringComparer.Ordinal);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                        return new StrictNode { Kind = StrictKind.Object, Props = props };
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        diags.Add(new("GSC001", null, null, null, ptr, "Expected JSON property name."));
                        return null;
                    }
                    string name = reader.GetString() ?? "";
                    string childPtr = $"{ptr}/{EscapePointer(name)}";
                    if (!reader.Read())
                    {
                        diags.Add(new("GSC001", null, null, null, childPtr, "Unexpected end of JSON inside object."));
                        return null;
                    }
                    StrictNode? val = ReadNode(ref reader, childPtr, diags);
                    if (val is null) return null;
                    if (!props.TryAdd(name, val))
                        diags.Add(new("GSC001", null, null, null, childPtr, $"Duplicate JSON object key '{name}'."));
                }
                diags.Add(new("GSC001", null, null, null, ptr, "Unterminated JSON object."));
                return null;
            }
            case JsonTokenType.StartArray:
            {
                var items = new List<StrictNode>();
                int idx = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                        return new StrictNode { Kind = StrictKind.Array, Items = items };
                    StrictNode? item = ReadNode(ref reader, $"{ptr}/{idx++}", diags);
                    if (item is null) return null;
                    items.Add(item);
                }
                diags.Add(new("GSC001", null, null, null, ptr, "Unterminated JSON array."));
                return null;
            }
            case JsonTokenType.String:
                return new StrictNode { Kind = StrictKind.String, Str = reader.GetString() };
            case JsonTokenType.Number:
                return new StrictNode { Kind = StrictKind.Number, RawNumber = Encoding.UTF8.GetString(reader.ValueSpan) };
            case JsonTokenType.True:
            case JsonTokenType.False:
                return new StrictNode { Kind = StrictKind.Bool };
            case JsonTokenType.Null:
                return new StrictNode { Kind = StrictKind.Null };
            default:
                diags.Add(new("GSC001", null, null, null, ptr, $"Unexpected JSON token {reader.TokenType}."));
                return null;
        }
    }
}
