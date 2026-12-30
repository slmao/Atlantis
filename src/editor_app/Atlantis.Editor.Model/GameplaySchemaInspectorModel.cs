using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace Atlantis.Editor.Model;

public enum GameplaySchemaStatus { NotAProject, AssemblyNotBuilt, NoSchemaMetadata, Loaded, Error }

public sealed record GameplayFieldSchema(
    string Name,
    string Kind,
    int OffsetBytes,
    int SizeBytes,
    int AlignmentBytes);

public sealed record GameplayComponentSchema(
    string Name,
    string TypeIdHex,
    ulong TypeId,
    int SizeBytes,
    int AlignmentBytes,
    IReadOnlyList<GameplayFieldSchema> Fields);

public sealed record GameplaySchemaSnapshot(
    GameplaySchemaStatus Status,
    string? AssemblyPath,
    DateTime? AssemblyTimestampUtc,
    string? SchemaId,
    IReadOnlyList<GameplayComponentSchema> Components,
    string? Diagnostic)
{
    public IReadOnlyList<GameplayComponentSchema> Filter(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Components;
        string needle = query.Trim();
        return Components.Where(c =>
            c.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            c.TypeIdHex.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            c.Fields.Any(f =>
                f.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                f.Kind.Contains(needle, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    public string FormatSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Status: {Status}");
        if (!string.IsNullOrEmpty(AssemblyPath)) sb.AppendLine($"Assembly: {AssemblyPath}");
        if (AssemblyTimestampUtc is DateTime ts)
            sb.AppendLine($"Built (UTC): {ts.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrEmpty(SchemaId)) sb.AppendLine($"Schema: {SchemaId}");
        if (!string.IsNullOrEmpty(Diagnostic)) sb.AppendLine($"Diagnostic: {Diagnostic}");
        foreach (GameplayComponentSchema comp in Components)
        {
            sb.AppendLine(FormattableString.Invariant(
                $"- {comp.Name} ({comp.TypeIdHex}, size={comp.SizeBytes}B, align={comp.AlignmentBytes}B)"));
            foreach (GameplayFieldSchema field in comp.Fields)
            {
                sb.AppendLine(FormattableString.Invariant(
                    $"    +{field.OffsetBytes}: {field.Name} : {field.Kind} ({field.SizeBytes}B, align {field.AlignmentBytes}B)"));
            }
        }
        return sb.ToString().TrimEnd();
    }
}

// Contract-only pure-BCL PE reader for [assembly: AssemblyMetadata("Atlantis.GameplaySchema", ...)] (Spec 0210 R2, ADR 0251 D2).
public static class GameplaySchemaInspectorModel
{
    public const string MetadataKey = "Atlantis.GameplaySchema";
    public const string ExpectedSchemaId = "atlantis.gameplay_schema/1";
    public const string BuiltInBoxColliderTypeName = "Atlantis.Engine.BoxCollider";
    public const string BuiltInTriggerBoxTypeName = "Atlantis.Engine.TriggerBox";
    public const string BuiltInVfxEmitterTypeName = "Atlantis.Engine.VfxEmitter";
    public const string BuiltInPhysicsMaterial3DTypeName = "Atlantis.Engine.PhysicsMaterial3D";
    public const string BuiltInRigidbody3DTypeName = "Atlantis.Engine.Rigidbody3D";
    public const string BuiltInBoxCollider3DTypeName = "Atlantis.Engine.BoxCollider3D";
    public const string BuiltInSphereCollider3DTypeName = "Atlantis.Engine.SphereCollider3D";
    public const string BuiltInCapsuleCollider3DTypeName = "Atlantis.Engine.CapsuleCollider3D";
    public const string BuiltInCharacterController3DTypeName = "Atlantis.Engine.CharacterController3D";
    public const string BuiltInFixedJoint3DTypeName = "Atlantis.Engine.FixedJoint3D";
    public const string BuiltInHingeJoint3DTypeName = "Atlantis.Engine.HingeJoint3D";
    public const string BuiltInDistanceJoint3DTypeName = "Atlantis.Engine.DistanceJoint3D";
    public const string BuiltInVehicleChassis3DTypeName = "Atlantis.Engine.VehicleChassis3D";
    public const string BuiltInVehicleWheel3DTypeName = "Atlantis.Engine.VehicleWheel3D";
    public const string BuiltInMeshCollider3DTypeName = "Atlantis.Engine.MeshCollider3D";
    public const string BuiltInHeightFieldCollider3DTypeName = "Atlantis.Engine.HeightFieldCollider3D";

    public static ulong ComputeTypeId(string fullTypeName)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        for (int i = 0; i < fullTypeName.Length; ++i)
        {
            hash ^= (byte)fullTypeName[i];
            hash *= prime;
        }
        return hash;
    }

    // Contract-matched built-in physics component layouts (Spec 0221 R1, Spec 0222 R1, ADR 0262).
    public static GameplayComponentSchema BuiltInBoxColliderSchema { get; } = CreateBuiltInSchema(
        BuiltInBoxColliderTypeName,
        sizeBytes: 32,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalCenter", "Vector3", 0, 12, 4),
            new("LocalHalfExtents", "Vector3", 12, 12, 4),
            new("LayerMask", "UInt32", 24, 4, 4),
            new("InheritScale", "UInt8", 28, 1, 1),
            new("InheritRotation", "UInt8", 29, 1, 1),
            new("Enabled", "UInt8", 30, 1, 1),
        });

    public static GameplayComponentSchema BuiltInTriggerBoxSchema { get; } = CreateBuiltInSchema(
        BuiltInTriggerBoxTypeName,
        sizeBytes: 36,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalCenter", "Vector3", 0, 12, 4),
            new("LocalHalfExtents", "Vector3", 12, 12, 4),
            new("LayerMask", "UInt32", 24, 4, 4),
            new("TagId", "UInt32", 28, 4, 4),
            new("InheritScale", "UInt8", 32, 1, 1),
            new("InheritRotation", "UInt8", 33, 1, 1),
            new("Enabled", "UInt8", 34, 1, 1),
        });

    // Contract-matched built-in VFX emitter component layout (40 B, align 4, Spec 0314 R1-R2 / ADR 0348 D1).
    public static GameplayComponentSchema BuiltInVfxEmitterSchema { get; } = CreateBuiltInSchema(
        BuiltInVfxEmitterTypeName,
        sizeBytes: 40,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("EffectAsset", "AssetGuid", 0, 16, 4),
            new("LocalOffset", "Vector3", 16, 12, 4),
            new("Scale", "Float32", 28, 4, 4),
            new("Seed", "UInt32", 32, 4, 4),
            new("AutoPlay", "UInt8", 36, 1, 1),
            new("Loop", "UInt8", 37, 1, 1),
            new("FollowRotation", "UInt8", 38, 1, 1),
            new("Enabled", "UInt8", 39, 1, 1),
        });

    // Contract-matched built-in 3D physics component layouts (Spec 0350 R2 / ADR 0384 D1).
    public static GameplayComponentSchema BuiltInPhysicsMaterial3DSchema { get; } = CreateBuiltInSchema(
        BuiltInPhysicsMaterial3DTypeName,
        sizeBytes: 20,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("Friction", "Float32", 0, 4, 4),
            new("Restitution", "Float32", 4, 4, 4),
            new("LinearDamping", "Float32", 8, 4, 4),
            new("AngularDamping", "Float32", 12, 4, 4),
            new("GravityFactor", "Float32", 16, 4, 4),
        });

    public static GameplayComponentSchema BuiltInRigidbody3DSchema { get; } = CreateBuiltInSchema(
        BuiltInRigidbody3DTypeName,
        sizeBytes: 28,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("Mass", "Float32", 0, 4, 4),
            new("MotionType", "UInt8", 4, 1, 1),
            new("MotionQuality", "UInt8", 5, 1, 1),
            new("AllowSleep", "UInt8", 6, 1, 1),
            new("SyncTransformToWorld", "UInt8", 7, 1, 1),
            new("Friction", "Float32", 8, 4, 4),
            new("Restitution", "Float32", 12, 4, 4),
            new("LinearDamping", "Float32", 16, 4, 4),
            new("AngularDamping", "Float32", 20, 4, 4),
            new("GravityFactor", "Float32", 24, 4, 4),
        });

    public static GameplayComponentSchema BuiltInBoxCollider3DSchema { get; } = CreateBuiltInSchema(
        BuiltInBoxCollider3DTypeName,
        sizeBytes: 44,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalCenter", "Vector3", 0, 12, 4),
            new("HalfExtents", "Vector3", 12, 12, 4),
            new("LayerBits", "UInt32", 24, 4, 4),
            new("CollisionMask", "UInt32", 28, 4, 4),
            new("TagId", "UInt32", 32, 4, 4),
            new("ColliderId", "UInt32", 36, 4, 4),
            new("IsTrigger", "UInt8", 40, 1, 1),
            new("Enabled", "UInt8", 41, 1, 1),
        });

    public static GameplayComponentSchema BuiltInSphereCollider3DSchema { get; } = CreateBuiltInSchema(
        BuiltInSphereCollider3DTypeName,
        sizeBytes: 36,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalCenter", "Vector3", 0, 12, 4),
            new("Radius", "Float32", 12, 4, 4),
            new("LayerBits", "UInt32", 16, 4, 4),
            new("CollisionMask", "UInt32", 20, 4, 4),
            new("TagId", "UInt32", 24, 4, 4),
            new("ColliderId", "UInt32", 28, 4, 4),
            new("IsTrigger", "UInt8", 32, 1, 1),
            new("Enabled", "UInt8", 33, 1, 1),
        });

    public static GameplayComponentSchema BuiltInCapsuleCollider3DSchema { get; } = CreateBuiltInSchema(
        BuiltInCapsuleCollider3DTypeName,
        sizeBytes: 40,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalCenter", "Vector3", 0, 12, 4),
            new("Radius", "Float32", 12, 4, 4),
            new("HalfHeight", "Float32", 16, 4, 4),
            new("LayerBits", "UInt32", 20, 4, 4),
            new("CollisionMask", "UInt32", 24, 4, 4),
            new("TagId", "UInt32", 28, 4, 4),
            new("ColliderId", "UInt32", 32, 4, 4),
            new("IsTrigger", "UInt8", 36, 1, 1),
            new("Enabled", "UInt8", 37, 1, 1),
        });

    public static GameplayComponentSchema BuiltInMeshCollider3DSchema { get; } = CreateBuiltInSchema(
        BuiltInMeshCollider3DTypeName,
        sizeBytes: 56,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("SourceMeshAsset", "AssetGuid", 0, 16, 4),
            new("LocalCenter", "Vector3", 16, 12, 4),
            new("ShapeMode", "UInt8", 28, 1, 1),
            new("IsTrigger", "UInt8", 29, 1, 1),
            new("Enabled", "UInt8", 30, 1, 1),
            new("ConvexHullMaxError", "Float32", 32, 4, 4),
            new("SimplifyTargetRatio", "Float32", 36, 4, 4),
            new("LayerBits", "UInt32", 40, 4, 4),
            new("CollisionMask", "UInt32", 44, 4, 4),
            new("TagId", "UInt32", 48, 4, 4),
            new("ColliderId", "UInt32", 52, 4, 4),
        });

    public static GameplayComponentSchema BuiltInHeightFieldCollider3DSchema { get; } = CreateBuiltInSchema(
        BuiltInHeightFieldCollider3DTypeName,
        sizeBytes: 68,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("HeightMapAsset", "AssetGuid", 0, 16, 4),
            new("LocalCenter", "Vector3", 16, 12, 4),
            new("Scale", "Vector3", 28, 12, 4),
            new("SampleCount", "UInt32", 40, 4, 4),
            new("BlockSize", "UInt32", 44, 4, 4),
            new("LayerBits", "UInt32", 48, 4, 4),
            new("CollisionMask", "UInt32", 52, 4, 4),
            new("TagId", "UInt32", 56, 4, 4),
            new("ColliderId", "UInt32", 60, 4, 4),
            new("Enabled", "UInt8", 64, 1, 1),
        });

    // Contract-matched built-in P3 3D character controller layout (72 B, align 4, Spec 0354 R3 / ADR 0388 D4).
    public static GameplayComponentSchema BuiltInCharacterController3DSchema { get; } = CreateBuiltInSchema(
        BuiltInCharacterController3DTypeName,
        sizeBytes: 72,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("Radius", "Float32", 0, 4, 4),
            new("Height", "Float32", 4, 4, 4),
            new("Mass", "Float32", 8, 4, 4),
            new("MaxStrength", "Float32", 12, 4, 4),
            new("MaxSlopeDegrees", "Float32", 16, 4, 4),
            new("MaxStepHeight", "Float32", 20, 4, 4),
            new("StickToFloorStepDown", "Float32", 24, 4, 4),
            new("MoveSpeed", "Float32", 28, 4, 4),
            new("JumpSpeed", "Float32", 32, 4, 4),
            new("AirControl", "Float32", 36, 4, 4),
            new("CoyoteTime", "Float32", 40, 4, 4),
            new("JumpBufferTime", "Float32", 44, 4, 4),
            new("GravityFactor", "Float32", 48, 4, 4),
            new("LayerBits", "UInt32", 52, 4, 4),
            new("CollisionMask", "UInt32", 56, 4, 4),
            new("TagId", "UInt32", 60, 4, 4),
            new("ColliderId", "UInt32", 64, 4, 4),
            new("Flags", "UInt32", 68, 4, 4),
        });

    // Contract-matched built-in P4-A 3D joint component layouts (Spec 0356 R3 / ADR 0390 D4).
    public static GameplayComponentSchema BuiltInFixedJoint3DSchema { get; } = CreateBuiltInSchema(
        BuiltInFixedJoint3DTypeName,
        sizeBytes: 56,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("ConnectedEntity", "EntityGuid", 0, 16, 4),
            new("LocalAnchor", "Vector3", 16, 12, 4),
            new("ConnectedLocalAnchor", "Vector3", 28, 12, 4),
            new("BreakForce", "Float32", 40, 4, 4),
            new("BreakTorque", "Float32", 44, 4, 4),
            new("TagId", "UInt32", 48, 4, 4),
            new("Flags", "UInt32", 52, 4, 4),
        });

    public static GameplayComponentSchema BuiltInHingeJoint3DSchema { get; } = CreateBuiltInSchema(
        BuiltInHingeJoint3DTypeName,
        sizeBytes: 112,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("ConnectedEntity", "EntityGuid", 0, 16, 4),
            new("LocalAnchor", "Vector3", 16, 12, 4),
            new("LocalAxis", "Vector3", 28, 12, 4),
            new("ConnectedLocalAnchor", "Vector3", 40, 12, 4),
            new("ConnectedLocalAxis", "Vector3", 52, 12, 4),
            new("LimitsMinDegrees", "Float32", 64, 4, 4),
            new("LimitsMaxDegrees", "Float32", 68, 4, 4),
            new("LimitSpringFrequency", "Float32", 72, 4, 4),
            new("LimitSpringDamping", "Float32", 76, 4, 4),
            new("MaxFrictionTorque", "Float32", 80, 4, 4),
            new("MotorTargetVelocity", "Float32", 84, 4, 4),
            new("MotorTargetAngleDegrees", "Float32", 88, 4, 4),
            new("MotorMaxTorque", "Float32", 92, 4, 4),
            new("BreakForce", "Float32", 96, 4, 4),
            new("BreakTorque", "Float32", 100, 4, 4),
            new("TagId", "UInt32", 104, 4, 4),
            new("MotorMode", "UInt8", 108, 1, 1),
            new("Flags", "UInt8", 109, 1, 1),
        });

    public static GameplayComponentSchema BuiltInDistanceJoint3DSchema { get; } = CreateBuiltInSchema(
        BuiltInDistanceJoint3DTypeName,
        sizeBytes: 68,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("ConnectedEntity", "EntityGuid", 0, 16, 4),
            new("LocalAnchor", "Vector3", 16, 12, 4),
            new("ConnectedLocalAnchor", "Vector3", 28, 12, 4),
            new("MinDistance", "Float32", 40, 4, 4),
            new("MaxDistance", "Float32", 44, 4, 4),
            new("SpringFrequency", "Float32", 48, 4, 4),
            new("SpringDamping", "Float32", 52, 4, 4),
            new("BreakForce", "Float32", 56, 4, 4),
            new("TagId", "UInt32", 60, 4, 4),
            new("SpringMode", "UInt8", 64, 1, 1),
            new("Flags", "UInt8", 65, 1, 1),
        });

    // Contract-matched built-in P4-B wheeled vehicle component layouts (Spec 0359 R3 / ADR 0393 D3).
    public static GameplayComponentSchema BuiltInVehicleChassis3DSchema { get; } = CreateBuiltInSchema(
        BuiltInVehicleChassis3DTypeName,
        sizeBytes: 84,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("EngineMaxTorque", "Float32", 0, 4, 4),
            new("EngineMinRpm", "Float32", 4, 4, 4),
            new("EngineMaxRpm", "Float32", 8, 4, 4),
            new("EngineInertia", "Float32", 12, 4, 4),
            new("ShiftUpRpm", "Float32", 16, 4, 4),
            new("ShiftDownRpm", "Float32", 20, 4, 4),
            new("ClutchStrength", "Float32", 24, 4, 4),
            new("DifferentialLimitedSlipRatio", "Float32", 28, 4, 4),
            new("AntiRollStiffnessFront", "Float32", 32, 4, 4),
            new("AntiRollStiffnessRear", "Float32", 36, 4, 4),
            new("MaxPitchRollDegrees", "Float32", 40, 4, 4),
            new("LocalUp", "Vector3", 44, 12, 4),
            new("LocalForward", "Vector3", 56, 12, 4),
            new("WheelCollisionMask", "UInt32", 68, 4, 4),
            new("TagId", "UInt32", 72, 4, 4),
            new("Flags", "UInt32", 76, 4, 4),
            new("DriveMode", "UInt8", 80, 1, 1),
            new("CollisionTesterKind", "UInt8", 81, 1, 1),
            new("TransmissionMode", "UInt8", 82, 1, 1),
        });

    public static GameplayComponentSchema BuiltInVehicleWheel3DSchema { get; } = CreateBuiltInSchema(
        BuiltInVehicleWheel3DTypeName,
        sizeBytes: 72,
        alignmentBytes: 4,
        new GameplayFieldSchema[]
        {
            new("LocalPosition", "Vector3", 0, 12, 4),
            new("SuspensionDirection", "Vector3", 12, 12, 4),
            new("SuspensionMinLength", "Float32", 24, 4, 4),
            new("SuspensionMaxLength", "Float32", 28, 4, 4),
            new("SuspensionFrequency", "Float32", 32, 4, 4),
            new("SuspensionDamping", "Float32", 36, 4, 4),
            new("Radius", "Float32", 40, 4, 4),
            new("Width", "Float32", 44, 4, 4),
            new("MaxSteerDegrees", "Float32", 48, 4, 4),
            new("MaxBrakeTorque", "Float32", 52, 4, 4),
            new("MaxHandBrakeTorque", "Float32", 56, 4, 4),
            new("LongitudinalFriction", "Float32", 60, 4, 4),
            new("LateralFriction", "Float32", 64, 4, 4),
            new("AxleIndex", "UInt8", 68, 1, 1),
            new("WheelSide", "UInt8", 69, 1, 1),
            new("Flags", "UInt8", 70, 1, 1),
        });

    public static IReadOnlyList<GameplayComponentSchema> BuiltInComponents { get; } =
        new[]
        {
            BuiltInBoxColliderSchema,
            BuiltInBoxCollider3DSchema,
            BuiltInCapsuleCollider3DSchema,
            BuiltInCharacterController3DSchema,
            BuiltInDistanceJoint3DSchema,
            BuiltInFixedJoint3DSchema,
            BuiltInHeightFieldCollider3DSchema,
            BuiltInHingeJoint3DSchema,
            BuiltInMeshCollider3DSchema,
            BuiltInPhysicsMaterial3DSchema,
            BuiltInRigidbody3DSchema,
            BuiltInSphereCollider3DSchema,
            BuiltInTriggerBoxSchema,
            BuiltInVehicleChassis3DSchema,
            BuiltInVehicleWheel3DSchema,
            BuiltInVfxEmitterSchema,
        };

    public static bool IsFieldKindPersistable(string kind) =>
        GameplayComponentsCodec.TryParseKind(kind, out GameplayFieldKind parsed) && parsed != GameplayFieldKind.Struct;

    public static bool IsComponentPersistable(GameplayComponentSchema component) =>
        component.Fields.Count > 0 && component.Fields.All(f => IsFieldKindPersistable(f.Kind));

    // Merges built-in BoxCollider/TriggerBox layouts with zero-load PE schema so physics components stay authorable (Spec 0222 R1).
    public static GameplaySchemaSnapshot MergeWithBuiltIns(GameplaySchemaSnapshot snapshot)
    {
        if (snapshot.Status is GameplaySchemaStatus.NotAProject or GameplaySchemaStatus.Error) return snapshot;

        var merged = new List<GameplayComponentSchema>();
        var byName = new Dictionary<string, GameplayComponentSchema>(StringComparer.Ordinal);
        var byTypeId = new Dictionary<ulong, string>();

        bool TryAdd(GameplayComponentSchema comp, bool allowIdenticalBuiltIn, out string? error)
        {
            error = null;
            if (byName.TryGetValue(comp.Name, out GameplayComponentSchema? existing))
            {
                if (allowIdenticalBuiltIn && SchemasMatch(existing, comp)) return true;
                error = $"Component schema collision on '{comp.Name}'.";
                return false;
            }
            if (byTypeId.TryGetValue(comp.TypeId, out string? prevName))
            {
                error = $"Component TypeId collision ({comp.TypeIdHex}) between '{prevName}' and '{comp.Name}'.";
                return false;
            }
            byName[comp.Name] = comp;
            byTypeId[comp.TypeId] = comp.Name;
            merged.Add(comp);
            return true;
        }

        foreach (GameplayComponentSchema comp in snapshot.Components)
        {
            if (!TryAdd(comp, allowIdenticalBuiltIn: false, out string? err))
                return snapshot with { Status = GameplaySchemaStatus.Error, Components = Array.Empty<GameplayComponentSchema>(), Diagnostic = err };
        }
        foreach (GameplayComponentSchema builtIn in BuiltInComponents)
        {
            if (!TryAdd(builtIn, allowIdenticalBuiltIn: true, out string? err))
                return snapshot with { Status = GameplaySchemaStatus.Error, Components = Array.Empty<GameplayComponentSchema>(), Diagnostic = err };
        }

        merged.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        GameplaySchemaStatus effectiveStatus = snapshot.Status == GameplaySchemaStatus.NoSchemaMetadata
            ? GameplaySchemaStatus.Loaded
            : snapshot.Status;
        string? note = snapshot.Status == GameplaySchemaStatus.AssemblyNotBuilt
            ? "Built-in physics components available. Build project to author custom [AtlantisComponent] types."
            : snapshot.Diagnostic;
        return new GameplaySchemaSnapshot(
            effectiveStatus,
            snapshot.AssemblyPath,
            snapshot.AssemblyTimestampUtc,
            ExpectedSchemaId,
            merged,
            note);
    }

    private static GameplayComponentSchema CreateBuiltInSchema(
        string name, int sizeBytes, int alignmentBytes, IReadOnlyList<GameplayFieldSchema> fields)
    {
        ulong id = ComputeTypeId(name);
        return new GameplayComponentSchema(name, $"0x{id:x16}", id, sizeBytes, alignmentBytes, fields);
    }

    private static bool SchemasMatch(GameplayComponentSchema a, GameplayComponentSchema b)
    {
        if (a.TypeId != b.TypeId || a.SizeBytes != b.SizeBytes || a.AlignmentBytes != b.AlignmentBytes ||
            a.Fields.Count != b.Fields.Count)
            return false;
        for (int i = 0; i < a.Fields.Count; ++i)
        {
            GameplayFieldSchema fa = a.Fields[i];
            GameplayFieldSchema fb = b.Fields[i];
            if (fa.Name != fb.Name || fa.Kind != fb.Kind || fa.OffsetBytes != fb.OffsetBytes ||
                fa.SizeBytes != fb.SizeBytes || fa.AlignmentBytes != fb.AlignmentBytes)
                return false;
        }
        return true;
    }

    public static bool TryReadRawSchemaFromAssemblyPe(string assemblyPath, out string? schemaJson)
    {
        schemaJson = null;
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath)) return false;

        using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) return false;

        MetadataReader reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) return false;

        foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attr = reader.GetCustomAttribute(handle);
            if (!IsAssemblyMetadataAttribute(reader, attr.Constructor)) continue;
            BlobReader blob = reader.GetBlobReader(attr.Value);
            if (blob.Length < 4 || blob.ReadUInt16() != 0x0001) continue;
            string? key = blob.ReadSerializedString();
            string? value = blob.ReadSerializedString();
            if (string.Equals(key, MetadataKey, StringComparison.Ordinal))
            {
                schemaJson = value;
                return !string.IsNullOrWhiteSpace(value);
            }
        }
        return false;
    }

    public static GameplaySchemaSnapshot InspectAssembly(string? assemblyPath)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath))
        {
            return new GameplaySchemaSnapshot(
                GameplaySchemaStatus.NotAProject, null, null, null, Array.Empty<GameplayComponentSchema>(),
                "Open a standalone project (--project) to inspect Gameplay Schema.");
        }
        if (!File.Exists(assemblyPath))
        {
            return new GameplaySchemaSnapshot(
                GameplaySchemaStatus.AssemblyNotBuilt, assemblyPath, null, null, Array.Empty<GameplayComponentSchema>(),
                "Build the project to inspect compiled [AtlantisComponent] layouts.");
        }
        try
        {
            DateTime ts = File.GetLastWriteTimeUtc(assemblyPath);
            if (!TryReadRawSchemaFromAssemblyPe(assemblyPath, out string? raw) || string.IsNullOrWhiteSpace(raw))
            {
                return new GameplaySchemaSnapshot(
                    GameplaySchemaStatus.NoSchemaMetadata, assemblyPath, ts, null, Array.Empty<GameplayComponentSchema>(),
                    $"No [AtlantisComponent] metadata ({MetadataKey}) found in assembly.");
            }
            IReadOnlyList<GameplayComponentSchema> components = ParseJson(raw!);
            return new GameplaySchemaSnapshot(
                GameplaySchemaStatus.Loaded, assemblyPath, ts, ExpectedSchemaId, components, null);
        }
        catch (Exception e)
        {
            return new GameplaySchemaSnapshot(
                GameplaySchemaStatus.Error, assemblyPath, null, null, Array.Empty<GameplayComponentSchema>(),
                e.Message);
        }
    }

    public static IReadOnlyList<GameplayComponentSchema> ParseJson(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
            throw new FormatException("Empty gameplay schema JSON.");

        using JsonDocument doc = JsonDocument.Parse(schemaJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Gameplay schema root must be a JSON object.");
        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != ExpectedSchemaId)
            throw new FormatException($"Expected gameplay schema '{ExpectedSchemaId}'.");
        if (!root.TryGetProperty("components", out JsonElement compsEl) || compsEl.ValueKind != JsonValueKind.Array)
            throw new FormatException("Gameplay schema missing 'components' array.");

        var list = new List<GameplayComponentSchema>();
        foreach (JsonElement compEl in compsEl.EnumerateArray())
        {
            string name = compEl.GetProperty("name").GetString() ?? throw new FormatException("Component missing 'name'.");
            string typeIdHex = compEl.GetProperty("typeId").GetString() ?? throw new FormatException($"Component '{name}' missing 'typeId'.");
            if (!typeIdHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(typeIdHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong typeId))
            {
                throw new FormatException($"Component '{name}' has invalid typeId '{typeIdHex}'.");
            }
            int sizeBytes = compEl.GetProperty("sizeBytes").GetInt32();
            int alignmentBytes = compEl.GetProperty("alignmentBytes").GetInt32();

            var fields = new List<GameplayFieldSchema>();
            foreach (JsonElement fieldEl in compEl.GetProperty("fields").EnumerateArray())
            {
                string fname = fieldEl.GetProperty("name").GetString() ?? throw new FormatException($"Field in '{name}' missing 'name'.");
                string kind = fieldEl.GetProperty("kind").GetString() ?? throw new FormatException($"Field '{name}.{fname}' missing 'kind'.");
                fields.Add(new GameplayFieldSchema(
                    fname,
                    kind,
                    fieldEl.GetProperty("offsetBytes").GetInt32(),
                    fieldEl.GetProperty("sizeBytes").GetInt32(),
                    fieldEl.GetProperty("alignmentBytes").GetInt32()));
            }
            list.Add(new GameplayComponentSchema(name, typeIdHex, typeId, sizeBytes, alignmentBytes, fields));
        }
        return list;
    }

    private static bool IsAssemblyMetadataAttribute(MetadataReader reader, EntityHandle ctor)
    {
        if (ctor.Kind == HandleKind.MemberReference)
        {
            MemberReference mr = reader.GetMemberReference((MemberReferenceHandle)ctor);
            if (mr.Parent.Kind == HandleKind.TypeReference)
            {
                TypeReference tr = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
                return reader.StringComparer.Equals(tr.Name, "AssemblyMetadataAttribute") &&
                       reader.StringComparer.Equals(tr.Namespace, "System.Reflection");
            }
        }
        else if (ctor.Kind == HandleKind.MethodDefinition)
        {
            MethodDefinition md = reader.GetMethodDefinition((MethodDefinitionHandle)ctor);
            TypeDefinition td = reader.GetTypeDefinition(md.GetDeclaringType());
            return reader.StringComparer.Equals(td.Name, "AssemblyMetadataAttribute") &&
                   reader.StringComparer.Equals(td.Namespace, "System.Reflection");
        }
        return false;
    }
}
