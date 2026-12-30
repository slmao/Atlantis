using System;
using System.Buffers.Text;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public sealed record SceneComponentDiagnostic(
    string Code,
    string Severity,
    string Path,
    string? Scene,
    string? Entity,
    string? Component,
    string? Pointer,
    string Message);

public readonly struct SceneComponentFieldValue
{
    private readonly ulong _scalar;
    private readonly Vector4 _vector;
    private readonly Guid _guid;

    private SceneComponentFieldValue(ComponentFieldKind kind, ulong scalar, Vector4 v, Guid g)
    {
        Kind = kind;
        _scalar = scalar;
        _vector = v;
        _guid = g;
    }

    public ComponentFieldKind Kind { get; }
    public long IntValue => Kind is ComponentFieldKind.Int8 or ComponentFieldKind.Int16 or ComponentFieldKind.Int32 or ComponentFieldKind.Int64 ? unchecked((long)_scalar) : 0L;
    public ulong UIntValue => Kind is ComponentFieldKind.UInt8 or ComponentFieldKind.UInt16 or ComponentFieldKind.UInt32 or ComponentFieldKind.UInt64 ? _scalar : 0UL;
    public double FloatValue => Kind is ComponentFieldKind.Float32 or ComponentFieldKind.Float64 ? BitConverter.UInt64BitsToDouble(_scalar) : 0.0;
    public Vector4 VectorValue => _vector;
    public EntityGuid EntityGuidValue => Kind == ComponentFieldKind.EntityGuid ? new EntityGuid(_guid) : default;
    public AssetGuid AssetGuidValue => Kind == ComponentFieldKind.AssetGuid ? new AssetGuid(_guid) : default;

    public static SceneComponentFieldValue FromInt(ComponentFieldKind kind, long value) => new(kind, unchecked((ulong)value), default, default);
    public static SceneComponentFieldValue FromUInt(ComponentFieldKind kind, ulong value) => new(kind, value, default, default);
    public static SceneComponentFieldValue FromFloat(ComponentFieldKind kind, double value) => new(kind, BitConverter.DoubleToUInt64Bits(value == 0.0 ? 0.0 : value), default, default);
    public static SceneComponentFieldValue FromVector(ComponentFieldKind kind, Vector4 value) => new(kind, 0, new Vector4(Norm(value.X), Norm(value.Y), Norm(value.Z), Norm(value.W)), default);
    public static SceneComponentFieldValue FromEntityGuid(EntityGuid value) => new(ComponentFieldKind.EntityGuid, 0, default, value.Value);
    public static SceneComponentFieldValue FromAssetGuid(AssetGuid value) => new(ComponentFieldKind.AssetGuid, 0, default, value.Value);

    private static float Norm(float f) => f == 0.0f ? 0.0f : f;
}

public readonly struct ValidatedComponentFields
{
    private readonly IReadOnlyDictionary<string, SceneComponentFieldValue>? _values;
    private readonly SceneComponents.SchemaTypePlan? _plan;
    private readonly SceneComponentFieldValue[]? _indexed;

    internal ValidatedComponentFields(IReadOnlyDictionary<string, SceneComponentFieldValue> values)
    {
        if (values is SceneComponents.IndexedComponentFields indexed)
        {
            _plan = indexed.Plan;
            _indexed = indexed.ValuesArray;
            _values = null;
        }
        else
        {
            _values = values;
            _plan = null;
            _indexed = null;
        }
    }

    internal ValidatedComponentFields(SceneComponents.SchemaTypePlan plan, SceneComponentFieldValue[] indexed)
    {
        _plan = plan;
        _indexed = indexed;
        _values = null;
    }

    public sbyte ReadInt8(string name) => checked((sbyte)Require(name, ComponentFieldKind.Int8).IntValue);
    public byte ReadUInt8(string name) => checked((byte)Require(name, ComponentFieldKind.UInt8).UIntValue);
    public short ReadInt16(string name) => checked((short)Require(name, ComponentFieldKind.Int16).IntValue);
    public ushort ReadUInt16(string name) => checked((ushort)Require(name, ComponentFieldKind.UInt16).UIntValue);
    public int ReadInt32(string name) => checked((int)Require(name, ComponentFieldKind.Int32).IntValue);
    public uint ReadUInt32(string name) => checked((uint)Require(name, ComponentFieldKind.UInt32).UIntValue);
    public long ReadInt64(string name) => Require(name, ComponentFieldKind.Int64).IntValue;
    public ulong ReadUInt64(string name) => Require(name, ComponentFieldKind.UInt64).UIntValue;
    public float ReadFloat32(string name) => (float)Require(name, ComponentFieldKind.Float32).FloatValue;
    public double ReadFloat64(string name) => Require(name, ComponentFieldKind.Float64).FloatValue;
    public Vector2 ReadVector2(string name) { Vector4 v = Require(name, ComponentFieldKind.Vector2).VectorValue; return new Vector2(v.X, v.Y); }
    public Vector3 ReadVector3(string name) { Vector4 v = Require(name, ComponentFieldKind.Vector3).VectorValue; return new Vector3(v.X, v.Y, v.Z); }
    public Vector4 ReadVector4(string name) => Require(name, ComponentFieldKind.Vector4).VectorValue;
    public Quaternion ReadQuaternion(string name) { Vector4 v = Require(name, ComponentFieldKind.Quaternion).VectorValue; return new Quaternion(v.X, v.Y, v.Z, v.W); }
    public EntityGuid ReadEntityGuid(string name) => Require(name, ComponentFieldKind.EntityGuid).EntityGuidValue;
    public AssetGuid ReadAssetGuid(string name) => Require(name, ComponentFieldKind.AssetGuid).AssetGuidValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SceneComponentFieldValue Require(string name, ComponentFieldKind expected)
    {
        if (_plan is not null && _indexed is not null)
        {
            if (_plan.TryGetFieldIndex(name, out int idx))
            {
                SceneComponentFieldValue val = _indexed[idx];
                if (val.Kind == expected) return val;
            }
            throw new InvalidOperationException($"Missing or mismatched validated field '{name}' ({expected}).");
        }
        if (_values is null || !_values.TryGetValue(name, out SceneComponentFieldValue dval) || dval.Kind != expected)
            throw new InvalidOperationException($"Missing or mismatched validated field '{name}' ({expected}).");
        return dval;
    }
}

public delegate void ComponentBinderAction(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields);

// Static, reflection-free registry populated by Atlantis.Engine.Generators for AOT-safe binding (Spec 0218 R3).
public sealed class SceneComponentBinderRegistry
{
    public static SceneComponentBinderRegistry Empty { get; } = new();

    private readonly Dictionary<string, (ComponentLayoutDescriptor Layout, ComponentBinderAction Bind)> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<ulong, string> _nameByTypeId = new();

    public int Count => _byName.Count;

    public void Register(ComponentLayoutDescriptor layout, ComponentBinderAction bind)
    {
        if (layout is null) throw new ArgumentNullException(nameof(layout));
        if (bind is null) throw new ArgumentNullException(nameof(bind));
        if (_byName.ContainsKey(layout.TypeName))
            throw new InvalidOperationException($"Duplicate component binder registration for '{layout.TypeName}'.");
        if (_nameByTypeId.TryGetValue(layout.TypeId, out string? existing))
            throw new InvalidOperationException($"Component TypeId collision between '{existing}' and '{layout.TypeName}'.");
        _byName[layout.TypeName] = (layout, bind);
        _nameByTypeId[layout.TypeId] = layout.TypeName;
    }

    public bool TryGet(string typeName, out ComponentLayoutDescriptor layout, out ComponentBinderAction bind)
    {
        if (_byName.TryGetValue(typeName, out var entry))
        {
            layout = entry.Layout;
            bind = entry.Bind;
            return true;
        }
        layout = null!;
        bind = null!;
        return false;
    }

    public GameplaySchemaDocument ToSchemaDocument()
    {
        var list = new List<ComponentLayoutDescriptor>(_byName.Count);
        foreach (var entry in _byName.Values) list.Add(entry.Layout);
        list.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));
        return new GameplaySchemaDocument(ComponentLayout.SchemaId, list);
    }

    public bool TryComputeSchemaSignature(IReadOnlyList<string> usedTypeNames, out string signature, out string? missingType)
    {
        var list = new List<ComponentLayoutDescriptor>(usedTypeNames.Count);
        for (int i = 0; i < usedTypeNames.Count; ++i)
        {
            string name = usedTypeNames[i];
            if (!_byName.TryGetValue(name, out var entry))
            {
                signature = string.Empty;
                missingType = name;
                return false;
            }
            list.Add(entry.Layout);
        }
        signature = SceneComponents.ComputeSchemaSignature(list, usedTypeNames);
        missingType = null;
        return true;
    }
}

// Built-in pure-value engine component layouts, schema merging, and reflection-free binders (Specs 0221, 0314 & 0350).
public static class BuiltInComponents
{
    public const string BoxColliderTypeName = "Atlantis.Engine.BoxCollider";
    public const string TriggerBoxTypeName = "Atlantis.Engine.TriggerBox";
    public const string VfxEmitterTypeName = "Atlantis.Engine.VfxEmitter";
    public const string PhysicsMaterial3DTypeName = "Atlantis.Engine.PhysicsMaterial3D";
    public const string Rigidbody3DTypeName = "Atlantis.Engine.Rigidbody3D";
    public const string BoxCollider3DTypeName = "Atlantis.Engine.BoxCollider3D";
    public const string SphereCollider3DTypeName = "Atlantis.Engine.SphereCollider3D";
    public const string CapsuleCollider3DTypeName = "Atlantis.Engine.CapsuleCollider3D";
    public const string CharacterController3DTypeName = "Atlantis.Engine.CharacterController3D";
    public const string MeshCollider3DTypeName = "Atlantis.Engine.MeshCollider3D";
    public const string HeightFieldCollider3DTypeName = "Atlantis.Engine.HeightFieldCollider3D";
    public const string FixedJoint3DTypeName = "Atlantis.Engine.FixedJoint3D";
    public const string HingeJoint3DTypeName = "Atlantis.Engine.HingeJoint3D";
    public const string DistanceJoint3DTypeName = "Atlantis.Engine.DistanceJoint3D";
    public const string VehicleChassis3DTypeName = "Atlantis.Engine.VehicleChassis3D";
    public const string VehicleWheel3DTypeName = "Atlantis.Engine.VehicleWheel3D";

    public static ComponentLayoutDescriptor BoxColliderLayout { get; } = ComponentLayout.ComputeC11Layout(
        BoxColliderTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("LocalHalfExtents", ComponentFieldKind.Vector3, 12, 4),
            new("LayerMask", ComponentFieldKind.UInt32, 4, 4),
            new("InheritScale", ComponentFieldKind.UInt8, 1, 1),
            new("InheritRotation", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor TriggerBoxLayout { get; } = ComponentLayout.ComputeC11Layout(
        TriggerBoxTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("LocalHalfExtents", ComponentFieldKind.Vector3, 12, 4),
            new("LayerMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("InheritScale", ComponentFieldKind.UInt8, 1, 1),
            new("InheritRotation", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor VfxEmitterLayout { get; } = ComponentLayout.ComputeC11Layout(
        VfxEmitterTypeName,
        new ComponentFieldSpec[]
        {
            new("EffectAsset", ComponentFieldKind.AssetGuid, 16, 4),
            new("LocalOffset", ComponentFieldKind.Vector3, 12, 4),
            new("Scale", ComponentFieldKind.Float32, 4, 4),
            new("Seed", ComponentFieldKind.UInt32, 4, 4),
            new("AutoPlay", ComponentFieldKind.UInt8, 1, 1),
            new("Loop", ComponentFieldKind.UInt8, 1, 1),
            new("FollowRotation", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor PhysicsMaterial3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        PhysicsMaterial3DTypeName,
        new ComponentFieldSpec[]
        {
            new("Friction", ComponentFieldKind.Float32, 4, 4),
            new("Restitution", ComponentFieldKind.Float32, 4, 4),
            new("LinearDamping", ComponentFieldKind.Float32, 4, 4),
            new("AngularDamping", ComponentFieldKind.Float32, 4, 4),
            new("GravityFactor", ComponentFieldKind.Float32, 4, 4),
        });

    public static ComponentLayoutDescriptor Rigidbody3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        Rigidbody3DTypeName,
        new ComponentFieldSpec[]
        {
            new("Mass", ComponentFieldKind.Float32, 4, 4),
            new("MotionType", ComponentFieldKind.UInt8, 1, 1),
            new("MotionQuality", ComponentFieldKind.UInt8, 1, 1),
            new("AllowSleep", ComponentFieldKind.UInt8, 1, 1),
            new("SyncTransformToWorld", ComponentFieldKind.UInt8, 1, 1),
            new("Friction", ComponentFieldKind.Float32, 4, 4),
            new("Restitution", ComponentFieldKind.Float32, 4, 4),
            new("LinearDamping", ComponentFieldKind.Float32, 4, 4),
            new("AngularDamping", ComponentFieldKind.Float32, 4, 4),
            new("GravityFactor", ComponentFieldKind.Float32, 4, 4),
        });

    public static ComponentLayoutDescriptor BoxCollider3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        BoxCollider3DTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("HalfExtents", ComponentFieldKind.Vector3, 12, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
            new("IsTrigger", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor SphereCollider3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        SphereCollider3DTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("Radius", ComponentFieldKind.Float32, 4, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
            new("IsTrigger", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor CapsuleCollider3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        CapsuleCollider3DTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("Radius", ComponentFieldKind.Float32, 4, 4),
            new("HalfHeight", ComponentFieldKind.Float32, 4, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
            new("IsTrigger", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor MeshCollider3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        MeshCollider3DTypeName,
        new ComponentFieldSpec[]
        {
            new("SourceMeshAsset", ComponentFieldKind.AssetGuid, 16, 4),
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("ShapeMode", ComponentFieldKind.UInt8, 1, 1),
            new("IsTrigger", ComponentFieldKind.UInt8, 1, 1),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
            new("ConvexHullMaxError", ComponentFieldKind.Float32, 4, 4),
            new("SimplifyTargetRatio", ComponentFieldKind.Float32, 4, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
        });

    public static ComponentLayoutDescriptor HeightFieldCollider3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        HeightFieldCollider3DTypeName,
        new ComponentFieldSpec[]
        {
            new("HeightMapAsset", ComponentFieldKind.AssetGuid, 16, 4),
            new("LocalCenter", ComponentFieldKind.Vector3, 12, 4),
            new("Scale", ComponentFieldKind.Vector3, 12, 4),
            new("SampleCount", ComponentFieldKind.UInt32, 4, 4),
            new("BlockSize", ComponentFieldKind.UInt32, 4, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
            new("Enabled", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor CharacterController3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        CharacterController3DTypeName,
        new ComponentFieldSpec[]
        {
            new("Radius", ComponentFieldKind.Float32, 4, 4),
            new("Height", ComponentFieldKind.Float32, 4, 4),
            new("Mass", ComponentFieldKind.Float32, 4, 4),
            new("MaxStrength", ComponentFieldKind.Float32, 4, 4),
            new("MaxSlopeDegrees", ComponentFieldKind.Float32, 4, 4),
            new("MaxStepHeight", ComponentFieldKind.Float32, 4, 4),
            new("StickToFloorStepDown", ComponentFieldKind.Float32, 4, 4),
            new("MoveSpeed", ComponentFieldKind.Float32, 4, 4),
            new("JumpSpeed", ComponentFieldKind.Float32, 4, 4),
            new("AirControl", ComponentFieldKind.Float32, 4, 4),
            new("CoyoteTime", ComponentFieldKind.Float32, 4, 4),
            new("JumpBufferTime", ComponentFieldKind.Float32, 4, 4),
            new("GravityFactor", ComponentFieldKind.Float32, 4, 4),
            new("LayerBits", ComponentFieldKind.UInt32, 4, 4),
            new("CollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("ColliderId", ComponentFieldKind.UInt32, 4, 4),
            new("Flags", ComponentFieldKind.UInt32, 4, 4),
        });

    public static ComponentLayoutDescriptor FixedJoint3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        FixedJoint3DTypeName,
        new ComponentFieldSpec[]
        {
            new("ConnectedEntity", ComponentFieldKind.EntityGuid, 16, 4),
            new("LocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("ConnectedLocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("BreakForce", ComponentFieldKind.Float32, 4, 4),
            new("BreakTorque", ComponentFieldKind.Float32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("Flags", ComponentFieldKind.UInt32, 4, 4),
        });

    public static ComponentLayoutDescriptor HingeJoint3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        HingeJoint3DTypeName,
        new ComponentFieldSpec[]
        {
            new("ConnectedEntity", ComponentFieldKind.EntityGuid, 16, 4),
            new("LocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("LocalAxis", ComponentFieldKind.Vector3, 12, 4),
            new("ConnectedLocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("ConnectedLocalAxis", ComponentFieldKind.Vector3, 12, 4),
            new("LimitsMinDegrees", ComponentFieldKind.Float32, 4, 4),
            new("LimitsMaxDegrees", ComponentFieldKind.Float32, 4, 4),
            new("LimitSpringFrequency", ComponentFieldKind.Float32, 4, 4),
            new("LimitSpringDamping", ComponentFieldKind.Float32, 4, 4),
            new("MaxFrictionTorque", ComponentFieldKind.Float32, 4, 4),
            new("MotorTargetVelocity", ComponentFieldKind.Float32, 4, 4),
            new("MotorTargetAngleDegrees", ComponentFieldKind.Float32, 4, 4),
            new("MotorMaxTorque", ComponentFieldKind.Float32, 4, 4),
            new("BreakForce", ComponentFieldKind.Float32, 4, 4),
            new("BreakTorque", ComponentFieldKind.Float32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("MotorMode", ComponentFieldKind.UInt8, 1, 1),
            new("Flags", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor DistanceJoint3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        DistanceJoint3DTypeName,
        new ComponentFieldSpec[]
        {
            new("ConnectedEntity", ComponentFieldKind.EntityGuid, 16, 4),
            new("LocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("ConnectedLocalAnchor", ComponentFieldKind.Vector3, 12, 4),
            new("MinDistance", ComponentFieldKind.Float32, 4, 4),
            new("MaxDistance", ComponentFieldKind.Float32, 4, 4),
            new("SpringFrequency", ComponentFieldKind.Float32, 4, 4),
            new("SpringDamping", ComponentFieldKind.Float32, 4, 4),
            new("BreakForce", ComponentFieldKind.Float32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("SpringMode", ComponentFieldKind.UInt8, 1, 1),
            new("Flags", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor VehicleChassis3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        VehicleChassis3DTypeName,
        new ComponentFieldSpec[]
        {
            new("EngineMaxTorque", ComponentFieldKind.Float32, 4, 4),
            new("EngineMinRpm", ComponentFieldKind.Float32, 4, 4),
            new("EngineMaxRpm", ComponentFieldKind.Float32, 4, 4),
            new("EngineInertia", ComponentFieldKind.Float32, 4, 4),
            new("ShiftUpRpm", ComponentFieldKind.Float32, 4, 4),
            new("ShiftDownRpm", ComponentFieldKind.Float32, 4, 4),
            new("ClutchStrength", ComponentFieldKind.Float32, 4, 4),
            new("DifferentialLimitedSlipRatio", ComponentFieldKind.Float32, 4, 4),
            new("AntiRollStiffnessFront", ComponentFieldKind.Float32, 4, 4),
            new("AntiRollStiffnessRear", ComponentFieldKind.Float32, 4, 4),
            new("MaxPitchRollDegrees", ComponentFieldKind.Float32, 4, 4),
            new("LocalUp", ComponentFieldKind.Vector3, 12, 4),
            new("LocalForward", ComponentFieldKind.Vector3, 12, 4),
            new("WheelCollisionMask", ComponentFieldKind.UInt32, 4, 4),
            new("TagId", ComponentFieldKind.UInt32, 4, 4),
            new("Flags", ComponentFieldKind.UInt32, 4, 4),
            new("DriveMode", ComponentFieldKind.UInt8, 1, 1),
            new("CollisionTesterKind", ComponentFieldKind.UInt8, 1, 1),
            new("TransmissionMode", ComponentFieldKind.UInt8, 1, 1),
        });

    public static ComponentLayoutDescriptor VehicleWheel3DLayout { get; } = ComponentLayout.ComputeC11Layout(
        VehicleWheel3DTypeName,
        new ComponentFieldSpec[]
        {
            new("LocalPosition", ComponentFieldKind.Vector3, 12, 4),
            new("SuspensionDirection", ComponentFieldKind.Vector3, 12, 4),
            new("SuspensionMinLength", ComponentFieldKind.Float32, 4, 4),
            new("SuspensionMaxLength", ComponentFieldKind.Float32, 4, 4),
            new("SuspensionFrequency", ComponentFieldKind.Float32, 4, 4),
            new("SuspensionDamping", ComponentFieldKind.Float32, 4, 4),
            new("Radius", ComponentFieldKind.Float32, 4, 4),
            new("Width", ComponentFieldKind.Float32, 4, 4),
            new("MaxSteerDegrees", ComponentFieldKind.Float32, 4, 4),
            new("MaxBrakeTorque", ComponentFieldKind.Float32, 4, 4),
            new("MaxHandBrakeTorque", ComponentFieldKind.Float32, 4, 4),
            new("LongitudinalFriction", ComponentFieldKind.Float32, 4, 4),
            new("LateralFriction", ComponentFieldKind.Float32, 4, 4),
            new("AxleIndex", ComponentFieldKind.UInt8, 1, 1),
            new("WheelSide", ComponentFieldKind.UInt8, 1, 1),
            new("Flags", ComponentFieldKind.UInt8, 1, 1),
        });

    public static IReadOnlyList<ComponentLayoutDescriptor> Layouts { get; } =
        new[]
        {
            BoxColliderLayout,
            BoxCollider3DLayout,
            CapsuleCollider3DLayout,
            CharacterController3DLayout,
            DistanceJoint3DLayout,
            FixedJoint3DLayout,
            HeightFieldCollider3DLayout,
            HingeJoint3DLayout,
            MeshCollider3DLayout,
            PhysicsMaterial3DLayout,
            Rigidbody3DLayout,
            SphereCollider3DLayout,
            TriggerBoxLayout,
            VehicleChassis3DLayout,
            VehicleWheel3DLayout,
            VfxEmitterLayout,
        };

    public static GameplaySchemaDocument SchemaDocument { get; } =
        new(ComponentLayout.SchemaId, Layouts);

    public static void VerifyAllLayouts()
    {
        ComponentLayout.VerifyLayout<BoxCollider>(BoxColliderLayout);
        ComponentLayout.VerifyLayout<TriggerBox>(TriggerBoxLayout);
        ComponentLayout.VerifyLayout<VfxEmitter>(VfxEmitterLayout);
        ComponentLayout.VerifyLayout<PhysicsMaterial3D>(PhysicsMaterial3DLayout);
        ComponentLayout.VerifyLayout<Rigidbody3D>(Rigidbody3DLayout);
        ComponentLayout.VerifyLayout<BoxCollider3D>(BoxCollider3DLayout);
        ComponentLayout.VerifyLayout<SphereCollider3D>(SphereCollider3DLayout);
        ComponentLayout.VerifyLayout<CapsuleCollider3D>(CapsuleCollider3DLayout);
        ComponentLayout.VerifyLayout<MeshCollider3D>(MeshCollider3DLayout);
        ComponentLayout.VerifyLayout<HeightFieldCollider3D>(HeightFieldCollider3DLayout);
        ComponentLayout.VerifyLayout<CharacterController3D>(CharacterController3DLayout);
        ComponentLayout.VerifyLayout<FixedJoint3D>(FixedJoint3DLayout);
        ComponentLayout.VerifyLayout<HingeJoint3D>(HingeJoint3DLayout);
        ComponentLayout.VerifyLayout<DistanceJoint3D>(DistanceJoint3DLayout);
        ComponentLayout.VerifyLayout<VehicleChassis3D>(VehicleChassis3DLayout);
        ComponentLayout.VerifyLayout<VehicleWheel3D>(VehicleWheel3DLayout);
    }

    public static void RegisterAll(SceneComponentBinderRegistry registry)
    {
        if (registry is null) throw new ArgumentNullException(nameof(registry));
        if (!registry.TryGet(BoxColliderTypeName, out _, out _))
            registry.Register(BoxColliderLayout, BindBoxCollider);
        if (!registry.TryGet(TriggerBoxTypeName, out _, out _))
            registry.Register(TriggerBoxLayout, BindTriggerBox);
        if (!registry.TryGet(VfxEmitterTypeName, out _, out _))
            registry.Register(VfxEmitterLayout, BindVfxEmitter);
        if (!registry.TryGet(PhysicsMaterial3DTypeName, out _, out _))
            registry.Register(PhysicsMaterial3DLayout, BindPhysicsMaterial3D);
        if (!registry.TryGet(Rigidbody3DTypeName, out _, out _))
            registry.Register(Rigidbody3DLayout, BindRigidbody3D);
        if (!registry.TryGet(BoxCollider3DTypeName, out _, out _))
            registry.Register(BoxCollider3DLayout, BindBoxCollider3D);
        if (!registry.TryGet(SphereCollider3DTypeName, out _, out _))
            registry.Register(SphereCollider3DLayout, BindSphereCollider3D);
        if (!registry.TryGet(CapsuleCollider3DTypeName, out _, out _))
            registry.Register(CapsuleCollider3DLayout, BindCapsuleCollider3D);
        if (!registry.TryGet(MeshCollider3DTypeName, out _, out _))
            registry.Register(MeshCollider3DLayout, BindMeshCollider3D);
        if (!registry.TryGet(HeightFieldCollider3DTypeName, out _, out _))
            registry.Register(HeightFieldCollider3DLayout, BindHeightFieldCollider3D);
        if (!registry.TryGet(CharacterController3DTypeName, out _, out _))
            registry.Register(CharacterController3DLayout, BindCharacterController3D);
        if (!registry.TryGet(FixedJoint3DTypeName, out _, out _))
            registry.Register(FixedJoint3DLayout, BindFixedJoint3D);
        if (!registry.TryGet(HingeJoint3DTypeName, out _, out _))
            registry.Register(HingeJoint3DLayout, BindHingeJoint3D);
        if (!registry.TryGet(DistanceJoint3DTypeName, out _, out _))
            registry.Register(DistanceJoint3DLayout, BindDistanceJoint3D);
        if (!registry.TryGet(VehicleChassis3DTypeName, out _, out _))
            registry.Register(VehicleChassis3DLayout, BindVehicleChassis3D);
        if (!registry.TryGet(VehicleWheel3DTypeName, out _, out _))
            registry.Register(VehicleWheel3DLayout, BindVehicleWheel3D);
    }

    public static SceneComponentBinderRegistry CreateDefaultRegistry()
    {
        var registry = new SceneComponentBinderRegistry();
        RegisterAll(registry);
        return registry;
    }

    public static GameplaySchemaDocument MergeIntoSchema(GameplaySchemaDocument? userSchema)
    {
        var merged = new List<ComponentLayoutDescriptor>();
        var seenByName = new Dictionary<string, ComponentLayoutDescriptor>(StringComparer.Ordinal);
        var seenIds = new Dictionary<ulong, string>();

        void AddUnique(ComponentLayoutDescriptor layout, bool ignoreIdenticalBuiltIn)
        {
            if (seenByName.TryGetValue(layout.TypeName, out ComponentLayoutDescriptor? prev))
            {
                if (ignoreIdenticalBuiltIn && LayoutsMatch(prev, layout)) return;
                throw new InvalidOperationException($"Duplicate component schema entry '{layout.TypeName}'.");
            }
            if (seenIds.TryGetValue(layout.TypeId, out string? existing))
                throw new InvalidOperationException($"Component TypeId collision between '{existing}' and '{layout.TypeName}'.");
            seenByName[layout.TypeName] = layout;
            seenIds[layout.TypeId] = layout.TypeName;
            merged.Add(layout);
        }

        if (userSchema is not null)
        {
            for (int i = 0; i < userSchema.Components.Count; ++i) AddUnique(userSchema.Components[i], false);
        }
        for (int i = 0; i < Layouts.Count; ++i) AddUnique(Layouts[i], true);

        merged.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));
        return new GameplaySchemaDocument(ComponentLayout.SchemaId, merged);
    }

    private static bool LayoutsMatch(ComponentLayoutDescriptor a, ComponentLayoutDescriptor b)
    {
        if (a.TypeId != b.TypeId || a.SizeBytes != b.SizeBytes || a.AlignmentBytes != b.AlignmentBytes ||
            a.Fields.Count != b.Fields.Count)
            return false;
        for (int i = 0; i < a.Fields.Count; ++i)
        {
            ComponentFieldDescriptor fa = a.Fields[i];
            ComponentFieldDescriptor fb = b.Fields[i];
            if (fa.Name != fb.Name || fa.Kind != fb.Kind || fa.OffsetBytes != fb.OffsetBytes ||
                fa.SizeBytes != fb.SizeBytes || fa.AlignmentBytes != fb.AlignmentBytes)
                return false;
        }
        return true;
    }

    private static void BindBoxCollider(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new BoxCollider
        {
            LocalCenter = fields.ReadVector3("LocalCenter"),
            LocalHalfExtents = fields.ReadVector3("LocalHalfExtents"),
            LayerMask = fields.ReadUInt32("LayerMask"),
            InheritScale = fields.ReadUInt8("InheritScale"),
            InheritRotation = fields.ReadUInt8("InheritRotation"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindTriggerBox(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new TriggerBox
        {
            LocalCenter = fields.ReadVector3("LocalCenter"),
            LocalHalfExtents = fields.ReadVector3("LocalHalfExtents"),
            LayerMask = fields.ReadUInt32("LayerMask"),
            TagId = fields.ReadUInt32("TagId"),
            InheritScale = fields.ReadUInt8("InheritScale"),
            InheritRotation = fields.ReadUInt8("InheritRotation"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindVfxEmitter(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new VfxEmitter
        {
            EffectAsset = fields.ReadAssetGuid("EffectAsset"),
            LocalOffset = fields.ReadVector3("LocalOffset"),
            Scale = fields.ReadFloat32("Scale"),
            Seed = fields.ReadUInt32("Seed"),
            AutoPlay = fields.ReadUInt8("AutoPlay"),
            Loop = fields.ReadUInt8("Loop"),
            FollowRotation = fields.ReadUInt8("FollowRotation"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindPhysicsMaterial3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new PhysicsMaterial3D
        {
            Friction = fields.ReadFloat32("Friction"),
            Restitution = fields.ReadFloat32("Restitution"),
            LinearDamping = fields.ReadFloat32("LinearDamping"),
            AngularDamping = fields.ReadFloat32("AngularDamping"),
            GravityFactor = fields.ReadFloat32("GravityFactor"),
        };
        target.Set(entity, in value);
    }

    private static void BindRigidbody3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new Rigidbody3D
        {
            Mass = fields.ReadFloat32("Mass"),
            MotionType = fields.ReadUInt8("MotionType"),
            MotionQuality = fields.ReadUInt8("MotionQuality"),
            AllowSleep = fields.ReadUInt8("AllowSleep"),
            SyncTransformToWorld = fields.ReadUInt8("SyncTransformToWorld"),
            Friction = fields.ReadFloat32("Friction"),
            Restitution = fields.ReadFloat32("Restitution"),
            LinearDamping = fields.ReadFloat32("LinearDamping"),
            AngularDamping = fields.ReadFloat32("AngularDamping"),
            GravityFactor = fields.ReadFloat32("GravityFactor"),
        };
        target.Set(entity, in value);
    }

    private static void BindBoxCollider3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new BoxCollider3D
        {
            LocalCenter = fields.ReadVector3("LocalCenter"),
            HalfExtents = fields.ReadVector3("HalfExtents"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
            IsTrigger = fields.ReadUInt8("IsTrigger"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindSphereCollider3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new SphereCollider3D
        {
            LocalCenter = fields.ReadVector3("LocalCenter"),
            Radius = fields.ReadFloat32("Radius"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
            IsTrigger = fields.ReadUInt8("IsTrigger"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindCapsuleCollider3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new CapsuleCollider3D
        {
            LocalCenter = fields.ReadVector3("LocalCenter"),
            Radius = fields.ReadFloat32("Radius"),
            HalfHeight = fields.ReadFloat32("HalfHeight"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
            IsTrigger = fields.ReadUInt8("IsTrigger"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindMeshCollider3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new MeshCollider3D
        {
            SourceMeshAsset = fields.ReadAssetGuid("SourceMeshAsset"),
            LocalCenter = fields.ReadVector3("LocalCenter"),
            ShapeMode = fields.ReadUInt8("ShapeMode"),
            IsTrigger = fields.ReadUInt8("IsTrigger"),
            Enabled = fields.ReadUInt8("Enabled"),
            ConvexHullMaxError = fields.ReadFloat32("ConvexHullMaxError"),
            SimplifyTargetRatio = fields.ReadFloat32("SimplifyTargetRatio"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
        };
        target.Set(entity, in value);
    }

    private static void BindHeightFieldCollider3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new HeightFieldCollider3D
        {
            HeightMapAsset = fields.ReadAssetGuid("HeightMapAsset"),
            LocalCenter = fields.ReadVector3("LocalCenter"),
            Scale = fields.ReadVector3("Scale"),
            SampleCount = fields.ReadUInt32("SampleCount"),
            BlockSize = fields.ReadUInt32("BlockSize"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
            Enabled = fields.ReadUInt8("Enabled"),
        };
        target.Set(entity, in value);
    }

    private static void BindCharacterController3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new CharacterController3D
        {
            Radius = fields.ReadFloat32("Radius"),
            Height = fields.ReadFloat32("Height"),
            Mass = fields.ReadFloat32("Mass"),
            MaxStrength = fields.ReadFloat32("MaxStrength"),
            MaxSlopeDegrees = fields.ReadFloat32("MaxSlopeDegrees"),
            MaxStepHeight = fields.ReadFloat32("MaxStepHeight"),
            StickToFloorStepDown = fields.ReadFloat32("StickToFloorStepDown"),
            MoveSpeed = fields.ReadFloat32("MoveSpeed"),
            JumpSpeed = fields.ReadFloat32("JumpSpeed"),
            AirControl = fields.ReadFloat32("AirControl"),
            CoyoteTime = fields.ReadFloat32("CoyoteTime"),
            JumpBufferTime = fields.ReadFloat32("JumpBufferTime"),
            GravityFactor = fields.ReadFloat32("GravityFactor"),
            LayerBits = fields.ReadUInt32("LayerBits"),
            CollisionMask = fields.ReadUInt32("CollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            ColliderId = fields.ReadUInt32("ColliderId"),
            Flags = fields.ReadUInt32("Flags"),
        };
        target.Set(entity, in value);
    }

    private static void BindFixedJoint3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new FixedJoint3D
        {
            ConnectedEntity = fields.ReadEntityGuid("ConnectedEntity"),
            LocalAnchor = fields.ReadVector3("LocalAnchor"),
            ConnectedLocalAnchor = fields.ReadVector3("ConnectedLocalAnchor"),
            BreakForce = fields.ReadFloat32("BreakForce"),
            BreakTorque = fields.ReadFloat32("BreakTorque"),
            TagId = fields.ReadUInt32("TagId"),
            Flags = fields.ReadUInt32("Flags"),
        };
        target.Set(entity, in value);
    }

    private static void BindHingeJoint3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new HingeJoint3D
        {
            ConnectedEntity = fields.ReadEntityGuid("ConnectedEntity"),
            LocalAnchor = fields.ReadVector3("LocalAnchor"),
            LocalAxis = fields.ReadVector3("LocalAxis"),
            ConnectedLocalAnchor = fields.ReadVector3("ConnectedLocalAnchor"),
            ConnectedLocalAxis = fields.ReadVector3("ConnectedLocalAxis"),
            LimitsMinDegrees = fields.ReadFloat32("LimitsMinDegrees"),
            LimitsMaxDegrees = fields.ReadFloat32("LimitsMaxDegrees"),
            LimitSpringFrequency = fields.ReadFloat32("LimitSpringFrequency"),
            LimitSpringDamping = fields.ReadFloat32("LimitSpringDamping"),
            MaxFrictionTorque = fields.ReadFloat32("MaxFrictionTorque"),
            MotorTargetVelocity = fields.ReadFloat32("MotorTargetVelocity"),
            MotorTargetAngleDegrees = fields.ReadFloat32("MotorTargetAngleDegrees"),
            MotorMaxTorque = fields.ReadFloat32("MotorMaxTorque"),
            BreakForce = fields.ReadFloat32("BreakForce"),
            BreakTorque = fields.ReadFloat32("BreakTorque"),
            TagId = fields.ReadUInt32("TagId"),
            MotorMode = fields.ReadUInt8("MotorMode"),
            Flags = fields.ReadUInt8("Flags"),
        };
        target.Set(entity, in value);
    }

    private static void BindDistanceJoint3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new DistanceJoint3D
        {
            ConnectedEntity = fields.ReadEntityGuid("ConnectedEntity"),
            LocalAnchor = fields.ReadVector3("LocalAnchor"),
            ConnectedLocalAnchor = fields.ReadVector3("ConnectedLocalAnchor"),
            MinDistance = fields.ReadFloat32("MinDistance"),
            MaxDistance = fields.ReadFloat32("MaxDistance"),
            SpringFrequency = fields.ReadFloat32("SpringFrequency"),
            SpringDamping = fields.ReadFloat32("SpringDamping"),
            BreakForce = fields.ReadFloat32("BreakForce"),
            TagId = fields.ReadUInt32("TagId"),
            SpringMode = fields.ReadUInt8("SpringMode"),
            Flags = fields.ReadUInt8("Flags"),
        };
        target.Set(entity, in value);
    }

    private static void BindVehicleChassis3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new VehicleChassis3D
        {
            EngineMaxTorque = fields.ReadFloat32("EngineMaxTorque"),
            EngineMinRpm = fields.ReadFloat32("EngineMinRpm"),
            EngineMaxRpm = fields.ReadFloat32("EngineMaxRpm"),
            EngineInertia = fields.ReadFloat32("EngineInertia"),
            ShiftUpRpm = fields.ReadFloat32("ShiftUpRpm"),
            ShiftDownRpm = fields.ReadFloat32("ShiftDownRpm"),
            ClutchStrength = fields.ReadFloat32("ClutchStrength"),
            DifferentialLimitedSlipRatio = fields.ReadFloat32("DifferentialLimitedSlipRatio"),
            AntiRollStiffnessFront = fields.ReadFloat32("AntiRollStiffnessFront"),
            AntiRollStiffnessRear = fields.ReadFloat32("AntiRollStiffnessRear"),
            MaxPitchRollDegrees = fields.ReadFloat32("MaxPitchRollDegrees"),
            LocalUp = fields.ReadVector3("LocalUp"),
            LocalForward = fields.ReadVector3("LocalForward"),
            WheelCollisionMask = fields.ReadUInt32("WheelCollisionMask"),
            TagId = fields.ReadUInt32("TagId"),
            Flags = fields.ReadUInt32("Flags"),
            DriveMode = fields.ReadUInt8("DriveMode"),
            CollisionTesterKind = fields.ReadUInt8("CollisionTesterKind"),
            TransmissionMode = fields.ReadUInt8("TransmissionMode"),
        };
        target.Set(entity, in value);
    }

    private static void BindVehicleWheel3D(ComponentStore target, EntityGuid entity, in ValidatedComponentFields fields)
    {
        var value = new VehicleWheel3D
        {
            LocalPosition = fields.ReadVector3("LocalPosition"),
            SuspensionDirection = fields.ReadVector3("SuspensionDirection"),
            SuspensionMinLength = fields.ReadFloat32("SuspensionMinLength"),
            SuspensionMaxLength = fields.ReadFloat32("SuspensionMaxLength"),
            SuspensionFrequency = fields.ReadFloat32("SuspensionFrequency"),
            SuspensionDamping = fields.ReadFloat32("SuspensionDamping"),
            Radius = fields.ReadFloat32("Radius"),
            Width = fields.ReadFloat32("Width"),
            MaxSteerDegrees = fields.ReadFloat32("MaxSteerDegrees"),
            MaxBrakeTorque = fields.ReadFloat32("MaxBrakeTorque"),
            MaxHandBrakeTorque = fields.ReadFloat32("MaxHandBrakeTorque"),
            LongitudinalFriction = fields.ReadFloat32("LongitudinalFriction"),
            LateralFriction = fields.ReadFloat32("LateralFriction"),
            AxleIndex = fields.ReadUInt8("AxleIndex"),
            WheelSide = fields.ReadUInt8("WheelSide"),
            Flags = fields.ReadUInt8("Flags"),
        };
        target.Set(entity, in value);
    }
}

public sealed record SceneComponentInstance(string TypeName, IReadOnlyDictionary<string, SceneComponentFieldValue> Fields);
public sealed record SceneEntityComponents(EntityGuid EntityGuid, IReadOnlyList<SceneComponentInstance> Components);
public sealed record SceneComponentsDocument(AssetGuid SceneGuid, IReadOnlyList<SceneEntityComponents> Entities);

public sealed record SceneManifestEntityEntry(EntityGuid Guid, TransformData InitialTransform, EntityGuid? Parent = null);

public sealed record SceneComponentsManifestScene(
    AssetGuid SceneGuid,
    string? ComponentsPath,
    string? ComponentsSha256,
    IReadOnlyList<SceneManifestEntityEntry> Entities);

public sealed record SceneComponentsManifest(
    string Schema,
    string SchemaSignature,
    IReadOnlyList<string> UsedTypes,
    IReadOnlyList<SceneComponentsManifestScene> Scenes)
{
    public const string SchemaId = "atlantis.scene_components_manifest/1";

    public bool TryGetScene(AssetGuid sceneGuid, out SceneComponentsManifestScene scene)
    {
        for (int i = 0; i < Scenes.Count; ++i)
        {
            if (Scenes[i].SceneGuid == sceneGuid)
            {
                scene = Scenes[i];
                return true;
            }
        }
        scene = null!;
        return false;
    }
}

public sealed class SceneComponentParseResult
{
    internal SceneComponentParseResult(SceneComponentsDocument? document, IReadOnlyList<SceneComponentDiagnostic> diagnostics)
    {
        Document = document;
        Diagnostics = diagnostics;
    }

    public SceneComponentsDocument? Document { get; }
    public IReadOnlyList<SceneComponentDiagnostic> Diagnostics { get; }
    public bool IsOk => Document is not null && Diagnostics.Count == 0;
}

public sealed class PreparedSceneComponents
{
    internal PreparedSceneComponents(
        ComponentStore? store,
        IReadOnlyList<SceneComponentDiagnostic> diagnostics,
        int entityCount,
        int componentCount,
        double prepareMs)
    {
        Store = store;
        Diagnostics = diagnostics;
        EntityCount = entityCount;
        ComponentCount = componentCount;
        PrepareMs = prepareMs;
    }

    internal ComponentStore? Store { get; }
    public IReadOnlyList<SceneComponentDiagnostic> Diagnostics { get; }
    public int EntityCount { get; }
    public int ComponentCount { get; }
    public double PrepareMs { get; }
    public bool IsOk => Store is not null && Diagnostics.Count == 0;

    public void CommitTo(ComponentStore target)
    {
        if (!IsOk) throw new InvalidOperationException("Cannot commit failed PreparedSceneComponents.");
        target.SwapFrom(Store!);
    }
}

public sealed record SceneComponentEntityReference(string Path, AssetGuid SceneGuid, EntityGuid OwnerEntity, string ComponentType, string FieldName, EntityGuid TargetEntity);

// Shared pure-managed parser, validator, canonicalizer, manifest codec, and prepare-then-commit binder (Spec 0218 R1-R5).
public static class SceneComponents
{
    public const string SchemaId = "atlantis.scene_components/1";

    public static bool IsPersistedFieldKindSupported(ComponentFieldKind kind) => kind != ComponentFieldKind.Struct;

    public static string ComputeSha256Hex(ReadOnlySpan<byte> utf8Bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8Bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeSchemaSignature(IReadOnlyList<ComponentLayoutDescriptor> components, IReadOnlyList<string>? filterTypeNames = null)
    {
        HashSet<string>? filter = filterTypeNames is null ? null : new HashSet<string>(filterTypeNames, StringComparer.Ordinal);
        var selected = new List<ComponentLayoutDescriptor>();
        for (int i = 0; i < components.Count; ++i)
        {
            if (filter is null || filter.Contains(components[i].TypeName)) selected.Add(components[i]);
        }
        selected.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));

        var sb = new StringBuilder();
        sb.Append(ComponentLayout.SchemaId).Append('\n');
        foreach (ComponentLayoutDescriptor c in selected)
        {
            sb.Append(c.TypeName).Append('\n');
            var fields = new List<ComponentFieldDescriptor>(c.Fields);
            fields.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (ComponentFieldDescriptor f in fields)
            {
                sb.Append("  ").Append(f.Name).Append(':').Append(f.Kind.ToString()).Append('\n');
            }
        }
        return ComputeSha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static SceneComponentParseResult ParseAndValidate(
        string jsonText,
        string logicalPath,
        GameplaySchemaDocument schema,
        IReadOnlySet<EntityGuid> sceneEntities,
        AssetGuid? expectedSceneGuid = null)
    {
        if (jsonText is null)
        {
            var diags = new List<SceneComponentDiagnostic> { Diag("GSC001", logicalPath, null, null, null, "", "Component JSON input is null.") };
            return new SceneComponentParseResult(null, diags);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(jsonText);
        return ParseAndValidateUtf8(utf8, logicalPath, schema, sceneEntities, expectedSceneGuid);
    }

    // Single-pass streaming UTF-8 validator and document builder (Spec 0227 R4).
    public static SceneComponentParseResult ParseAndValidateUtf8(
        ReadOnlySpan<byte> utf8Json,
        string logicalPath,
        GameplaySchemaDocument schema,
        IReadOnlySet<EntityGuid> sceneEntities,
        AssetGuid? expectedSceneGuid = null)
    {
        var diags = new List<SceneComponentDiagnostic>();
        ParseStreamingCore(
            utf8Json, logicalPath, schema, sceneEntities, expectedSceneGuid,
            buildDocument: true, directTarget: null, directBinders: null, diags,
            out AssetGuid parsedScene, out List<SceneEntityComponents>? entityEntries, out bool entitiesSorted, out _, out _);

        SortDiagnostics(diags);
        if (diags.Count > 0 || entityEntries is null) return new SceneComponentParseResult(null, diags);

        if (!entitiesSorted)
            entityEntries.Sort(static (a, b) => CompareGuidOrdinal(a.EntityGuid.Value, b.EntityGuid.Value));
        return new SceneComponentParseResult(new SceneComponentsDocument(parsedScene, entityEntries), diags);
    }

    // Single-pass streaming UTF-8 validator that binds directly into a ComponentStore without DOM or document trees (Spec 0227 R4).
    public static PreparedSceneComponents PrepareFromUtf8(
        ReadOnlySpan<byte> utf8Json,
        string logicalPath,
        IReadOnlySet<EntityGuid> sceneEntities,
        SceneComponentBinderRegistry binders,
        AssetGuid? expectedSceneGuid = null)
    {
        var sw = Stopwatch.StartNew();
        var diags = new List<SceneComponentDiagnostic>();
        var temp = new ComponentStore();

        ParseStreamingCore(
            utf8Json, logicalPath, binders.ToSchemaDocument(), sceneEntities, expectedSceneGuid,
            buildDocument: false, directTarget: temp, directBinders: binders, diags,
            out _, out _, out _, out int entityCount, out int componentCount);

        SortDiagnostics(diags);
        sw.Stop();
        if (diags.Count > 0) return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        return new PreparedSceneComponents(temp, diags, entityCount, componentCount, sw.Elapsed.TotalMilliseconds);
    }

    public static string WriteCanonicalJson(SceneComponentsDocument doc)
    {
        var entities = new List<SceneEntityComponents>(doc.Entities);
        entities.Sort(static (a, b) => CompareGuidOrdinal(a.EntityGuid.Value, b.EntityGuid.Value));

        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"schema\": \"").Append(SchemaId).Append("\",\n");
        sb.Append("  \"scene\": \"").Append(doc.SceneGuid.ToString().ToLowerInvariant()).Append("\",\n");
        sb.Append("  \"entities\": [");
        if (entities.Count > 0) sb.Append('\n');
        for (int ei = 0; ei < entities.Count; ++ei)
        {
            SceneEntityComponents ent = entities[ei];
            var comps = new List<SceneComponentInstance>(ent.Components);
            comps.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));

            sb.Append("    {\n");
            sb.Append("      \"entity\": \"").Append(ent.EntityGuid.ToString().ToLowerInvariant()).Append("\",\n");
            sb.Append("      \"components\": [");
            if (comps.Count > 0) sb.Append('\n');
            for (int ci = 0; ci < comps.Count; ++ci)
            {
                SceneComponentInstance comp = comps[ci];
                var fieldNames = new List<string>(comp.Fields.Keys);
                fieldNames.Sort(StringComparer.Ordinal);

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

    public static IReadOnlyList<SceneComponentEntityReference> CollectEntityReferences(SceneComponentsDocument doc, string logicalPath)
    {
        var refs = new List<SceneComponentEntityReference>();
        foreach (SceneEntityComponents ent in doc.Entities)
        {
            foreach (SceneComponentInstance comp in ent.Components)
            {
                foreach (var kv in comp.Fields)
                {
                    if (kv.Value.Kind == ComponentFieldKind.EntityGuid && !kv.Value.EntityGuidValue.IsNil)
                    {
                        refs.Add(new SceneComponentEntityReference(
                            logicalPath, doc.SceneGuid, ent.EntityGuid, comp.TypeName, kv.Key, kv.Value.EntityGuidValue));
                    }
                }
            }
        }
        return refs;
    }

    public static string WriteManifestJson(SceneComponentsManifest manifest)
    {
        var usedTypes = new List<string>(manifest.UsedTypes);
        usedTypes.Sort(StringComparer.Ordinal);
        var scenes = new List<SceneComponentsManifestScene>(manifest.Scenes);
        scenes.Sort(static (a, b) => string.CompareOrdinal(a.SceneGuid.ToString(), b.SceneGuid.ToString()));

        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append("  \"schema\": \"").Append(SceneComponentsManifest.SchemaId).Append("\",\n");
        sb.Append("  \"schemaSignature\": \"").Append(EscapeJsonString(manifest.SchemaSignature)).Append("\",\n");
        sb.Append("  \"usedTypes\": [");
        for (int i = 0; i < usedTypes.Count; ++i)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('"').Append(EscapeJsonString(usedTypes[i])).Append('"');
        }
        sb.Append("],\n");
        sb.Append("  \"scenes\": [");
        if (scenes.Count > 0) sb.Append('\n');
        for (int si = 0; si < scenes.Count; ++si)
        {
            SceneComponentsManifestScene s = scenes[si];
            var ents = new List<SceneManifestEntityEntry>(s.Entities);
            ents.Sort(static (a, b) => string.CompareOrdinal(a.Guid.ToString(), b.Guid.ToString()));

            sb.Append("    {\n");
            sb.Append("      \"scene\": \"").Append(s.SceneGuid.ToString().ToLowerInvariant()).Append("\",\n");
            sb.Append("      \"componentsPath\": ").Append(s.ComponentsPath is null ? "null" : $"\"{EscapeJsonString(s.ComponentsPath)}\"").Append(",\n");
            sb.Append("      \"componentsSha256\": ").Append(s.ComponentsSha256 is null ? "null" : $"\"{EscapeJsonString(s.ComponentsSha256)}\"").Append(",\n");
            sb.Append("      \"entities\": [");
            if (ents.Count > 0) sb.Append('\n');
            for (int ei = 0; ei < ents.Count; ++ei)
            {
                SceneManifestEntityEntry e = ents[ei];
                sb.Append("        {\"guid\": \"").Append(e.Guid.ToString().ToLowerInvariant()).Append("\", ");
                if (e.Parent is { IsNil: false } parentGuid)
                {
                    sb.Append("\"parent\": \"").Append(parentGuid.ToString().ToLowerInvariant()).Append("\", ");
                }
                sb.Append("\"position\": [");
                AppendFloat3(sb, e.InitialTransform.Position);
                sb.Append("], \"rotation\": [");
                AppendFloat3(sb, e.InitialTransform.EulerAnglesRadians);
                sb.Append("], \"scale\": [");
                AppendFloat3(sb, e.InitialTransform.Scale);
                sb.Append(ei + 1 < ents.Count ? "]},\n" : "]}\n");
            }
            sb.Append(ents.Count > 0 ? "      ]\n" : "]\n");
            sb.Append(si + 1 < scenes.Count ? "    },\n" : "    }\n");
        }
        sb.Append(scenes.Count > 0 ? "  ]\n" : "]\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    public static SceneComponentsManifest LoadManifest(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            throw new FileNotFoundException($"Scene components manifest not found: '{manifestPath}'.");
        return ParseManifest(File.ReadAllText(manifestPath, Encoding.UTF8));
    }

    public static SceneComponentsManifest ParseManifest(string jsonText)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Scene components manifest root must be an object.");
        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != SceneComponentsManifest.SchemaId)
            throw new FormatException($"Expected manifest schema '{SceneComponentsManifest.SchemaId}'.");
        string sig = root.GetProperty("schemaSignature").GetString() ?? throw new FormatException("Missing schemaSignature.");
        var usedTypes = new List<string>();
        foreach (JsonElement t in root.GetProperty("usedTypes").EnumerateArray())
            usedTypes.Add(t.GetString() ?? throw new FormatException("Invalid usedTypes entry."));

        var scenes = new List<SceneComponentsManifestScene>();
        foreach (JsonElement sEl in root.GetProperty("scenes").EnumerateArray())
        {
            AssetGuid sceneGuid = AssetGuid.Parse(sEl.GetProperty("scene").GetString()!);
            string? cPath = sEl.TryGetProperty("componentsPath", out JsonElement cpEl) && cpEl.ValueKind != JsonValueKind.Null ? cpEl.GetString() : null;
            string? cHash = sEl.TryGetProperty("componentsSha256", out JsonElement chEl) && chEl.ValueKind != JsonValueKind.Null ? chEl.GetString() : null;
            if ((cPath is null) != (cHash is null))
                throw new FormatException($"Scene '{sceneGuid}' componentsPath and componentsSha256 must both be null or both set.");
            if (cPath is not null && !IsSafeRelativePath(cPath))
                throw new FormatException($"Unsafe componentsPath '{cPath}' for scene '{sceneGuid}'.");

            var ents = new List<SceneManifestEntityEntry>();
            foreach (JsonElement eEl in sEl.GetProperty("entities").EnumerateArray())
            {
                EntityGuid eg = EntityGuid.Parse(eEl.GetProperty("guid").GetString()!);
                EntityGuid? parentGuid = null;
                if (eEl.TryGetProperty("parent", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String)
                {
                    string? pStr = pEl.GetString();
                    if (!string.IsNullOrWhiteSpace(pStr)) parentGuid = EntityGuid.Parse(pStr);
                }
                Vector3 pos = ReadVec3(eEl.GetProperty("position"));
                Vector3 rot = ReadVec3(eEl.GetProperty("rotation"));
                Vector3 scl = ReadVec3(eEl.GetProperty("scale"));
                ents.Add(new SceneManifestEntityEntry(eg, new TransformData(pos, rot, scl), parentGuid));
            }
            scenes.Add(new SceneComponentsManifestScene(sceneGuid, cPath, cHash, ents));
        }
        return new SceneComponentsManifest(SceneComponentsManifest.SchemaId, sig, usedTypes, scenes);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static PreparedSceneComponents PrepareFromDocument(SceneComponentsDocument doc, SceneComponentBinderRegistry binders)
    {
        var sw = Stopwatch.StartNew();
        var diags = new List<SceneComponentDiagnostic>();
        var temp = new ComponentStore();
        int compCount = 0;
        string? cachedType = null;
        ComponentBinderAction? cachedBind = null;

        IReadOnlyList<SceneEntityComponents> entities = doc.Entities;
        for (int ei = 0; ei < entities.Count; ++ei)
        {
            SceneEntityComponents ent = entities[ei];
            IReadOnlyList<SceneComponentInstance> comps = ent.Components;
            for (int ci = 0; ci < comps.Count; ++ci)
            {
                SceneComponentInstance comp = comps[ci];
                ComponentBinderAction? bind;
                if (ReferenceEquals(comp.TypeName, cachedType))
                {
                    bind = cachedBind;
                }
                else if (binders.TryGet(comp.TypeName, out _, out ComponentBinderAction found))
                {
                    cachedType = comp.TypeName;
                    cachedBind = found;
                    bind = found;
                }
                else
                {
                    diags.Add(Diag("GSC006", "", doc.SceneGuid.ToString(), ent.EntityGuid.ToString(), comp.TypeName, null,
                        $"No registered component binder for '{comp.TypeName}'."));
                    continue;
                }
                var validated = new ValidatedComponentFields(comp.Fields);
                bind!(temp, ent.EntityGuid, in validated);
                compCount++;
            }
        }
        sw.Stop();
        if (diags.Count > 0) return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        return new PreparedSceneComponents(temp, diags, doc.Entities.Count, compCount, sw.Elapsed.TotalMilliseconds);
    }

    public static PreparedSceneComponents PrepareFromManifest(
        SceneComponentsManifest manifest,
        string rootDirectory,
        AssetGuid sceneGuid,
        SceneComponentBinderRegistry? binders)
    {
        var sw = Stopwatch.StartNew();
        var diags = new List<SceneComponentDiagnostic>();
        string sceneStr = sceneGuid.ToString();

        if (!manifest.TryGetScene(sceneGuid, out SceneComponentsManifestScene sceneEntry))
        {
            diags.Add(Diag("GSC006", "scene_components_manifest.json", sceneStr, null, null, null,
                $"Scene '{sceneStr}' is missing from scene_components_manifest.json."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        if (sceneEntry.ComponentsPath is null)
        {
            sw.Stop();
            return new PreparedSceneComponents(new ComponentStore(), diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        if (binders is null || binders.Count == 0)
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, null, null,
                $"Scene '{sceneStr}' declares persisted components, but GameHostOptions.ComponentBinders was not supplied."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        if (!binders.TryComputeSchemaSignature(manifest.UsedTypes, out string actualSig, out string? missingType))
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, missingType, null,
                $"Binder registry is missing required component type '{missingType}' declared by manifest."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        if (!string.Equals(actualSig, manifest.SchemaSignature, StringComparison.OrdinalIgnoreCase))
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, null, null,
                $"Gameplay schema signature mismatch (manifest={manifest.SchemaSignature}, runtime={actualSig}); rebuild or republish project."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        if (!IsSafeRelativePath(sceneEntry.ComponentsPath))
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, null, null,
                $"Unsafe component sidecar path '{sceneEntry.ComponentsPath}'."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        string fullPath = Path.Combine(rootDirectory, sceneEntry.ComponentsPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, null, null,
                $"Missing staged component file '{sceneEntry.ComponentsPath}' under '{rootDirectory}'."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        byte[] rawBytes = File.ReadAllBytes(fullPath);
        string actualHash = ComputeSha256Hex(rawBytes);
        if (!string.Equals(actualHash, sceneEntry.ComponentsSha256, StringComparison.OrdinalIgnoreCase))
        {
            diags.Add(Diag("GSC006", sceneEntry.ComponentsPath, sceneStr, null, null, null,
                $"Component file digest mismatch for '{sceneEntry.ComponentsPath}' (expected={sceneEntry.ComponentsSha256}, actual={actualHash})."));
            return new PreparedSceneComponents(null, diags, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        var entitySet = new HashSet<EntityGuid>(sceneEntry.Entities.Count);
        for (int i = 0; i < sceneEntry.Entities.Count; ++i) entitySet.Add(sceneEntry.Entities[i].Guid);

        PreparedSceneComponents bound = PrepareFromUtf8(rawBytes, sceneEntry.ComponentsPath, entitySet, binders, sceneGuid);
        sw.Stop();
        return new PreparedSceneComponents(bound.Store, bound.Diagnostics, bound.EntityCount, bound.ComponentCount, sw.Elapsed.TotalMilliseconds);
    }

    public static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('/') || path.Contains('\\') || path.Contains(':')) return false;
        string[] segs = path.Split('/');
        foreach (string s in segs)
        {
            if (s.Length == 0 || s == "." || s == "..") return false;
        }
        return true;
    }

    public static bool TryParseStrictGuid(string text, out Guid guid)
    {
        guid = Guid.Empty;
        if (text is null || text.Length != 36) return false;
        if (text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-') return false;
        return Guid.TryParseExact(text, "D", out guid);
    }

    private static readonly JsonReaderOptions StrictReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 32,
    };

    private static ReadOnlySpan<byte> SchemaIdUtf8 => "atlantis.scene_components/1"u8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareGuidOrdinal(Guid a, Guid b)
    {
        Span<byte> ba = stackalloc byte[16];
        Span<byte> bb = stackalloc byte[16];
        a.TryWriteBytes(ba, bigEndian: true, out _);
        b.TryWriteBytes(bb, bigEndian: true, out _);
        return ba.SequenceCompareTo(bb);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashUtf8(ReadOnlySpan<byte> bytes)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < bytes.Length; ++i)
            h = (h ^ bytes[i]) * 1099511628211UL;
        return h;
    }

    internal sealed class SchemaTypePlan
    {
        public readonly string TypeName;
        public readonly byte[] TypeNameUtf8;
        public readonly ComponentFieldDescriptor[] Fields;
        public readonly string[] FieldNames;
        public readonly byte[][] FieldNamesUtf8;
        public readonly ComponentBinderAction? Binder;
        public readonly bool HasUnsupportedFields;
        public readonly bool IsBuiltInPhysics;
        public readonly bool IsBuiltInVfx;
        public readonly bool IsBuiltInPhysics3D;
        public readonly int LocalHalfExtentsIndex = -1;
        public readonly int InheritScaleIndex = -1;
        public readonly int InheritRotationIndex = -1;
        public readonly int ScaleIndex = -1;
        public readonly int AutoPlayIndex = -1;
        public readonly int LoopIndex = -1;
        public readonly int FollowRotationIndex = -1;
        public readonly int EnabledIndex = -1;
        private readonly int[] _utf8Slots;
        private readonly int[] _nameSlots;
        private readonly int _mask;

        public SchemaTypePlan(ComponentLayoutDescriptor layout, ComponentBinderAction? binder)
        {
            TypeName = layout.TypeName;
            TypeNameUtf8 = Encoding.UTF8.GetBytes(layout.TypeName);
            Binder = binder;
            IsBuiltInPhysics = TypeName == BuiltInComponents.BoxColliderTypeName || TypeName == BuiltInComponents.TriggerBoxTypeName;
            IsBuiltInVfx = TypeName == BuiltInComponents.VfxEmitterTypeName;
            IsBuiltInPhysics3D = TypeName == BuiltInComponents.PhysicsMaterial3DTypeName ||
                                 TypeName == BuiltInComponents.Rigidbody3DTypeName ||
                                 TypeName == BuiltInComponents.BoxCollider3DTypeName ||
                                 TypeName == BuiltInComponents.SphereCollider3DTypeName ||
                                 TypeName == BuiltInComponents.CapsuleCollider3DTypeName ||
                                 TypeName == BuiltInComponents.MeshCollider3DTypeName ||
                                 TypeName == BuiltInComponents.HeightFieldCollider3DTypeName ||
                                 TypeName == BuiltInComponents.CharacterController3DTypeName ||
                                 TypeName == BuiltInComponents.FixedJoint3DTypeName ||
                                 TypeName == BuiltInComponents.HingeJoint3DTypeName ||
                                 TypeName == BuiltInComponents.DistanceJoint3DTypeName;
            int n = layout.Fields.Count;
            Fields = new ComponentFieldDescriptor[n];
            FieldNames = new string[n];
            FieldNamesUtf8 = new byte[n][];

            int cap = 4;
            while (cap < n * 2) cap <<= 1;
            _mask = cap - 1;
            _utf8Slots = new int[cap];
            _nameSlots = new int[cap];
            Array.Fill(_utf8Slots, -1);
            Array.Fill(_nameSlots, -1);

            for (int i = 0; i < n; ++i)
            {
                ComponentFieldDescriptor fd = layout.Fields[i];
                Fields[i] = fd;
                FieldNames[i] = fd.Name;
                byte[] utf8 = Encoding.UTF8.GetBytes(fd.Name);
                FieldNamesUtf8[i] = utf8;
                if (!IsPersistedFieldKindSupported(fd.Kind)) HasUnsupportedFields = true;
                if (IsBuiltInPhysics)
                {
                    if (fd.Name == "LocalHalfExtents") LocalHalfExtentsIndex = i;
                    else if (fd.Name == "InheritScale") InheritScaleIndex = i;
                    else if (fd.Name == "InheritRotation") InheritRotationIndex = i;
                    else if (fd.Name == "Enabled") EnabledIndex = i;
                }
                else if (IsBuiltInVfx)
                {
                    if (fd.Name == "Scale") ScaleIndex = i;
                    else if (fd.Name == "AutoPlay") AutoPlayIndex = i;
                    else if (fd.Name == "Loop") LoopIndex = i;
                    else if (fd.Name == "FollowRotation") FollowRotationIndex = i;
                    else if (fd.Name == "Enabled") EnabledIndex = i;
                }

                int us = (int)(HashUtf8(utf8) & (ulong)_mask);
                while (_utf8Slots[us] != -1) us = (us + 1) & _mask;
                _utf8Slots[us] = i;

                int ns = fd.Name.GetHashCode() & _mask;
                while (_nameSlots[ns] != -1) ns = (ns + 1) & _mask;
                _nameSlots[ns] = i;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetFieldIndexUtf8(ReadOnlySpan<byte> utf8, out int index)
        {
            int slot = (int)(HashUtf8(utf8) & (ulong)_mask);
            while (_utf8Slots[slot] != -1)
            {
                int idx = _utf8Slots[slot];
                if (utf8.SequenceEqual(FieldNamesUtf8[idx])) { index = idx; return true; }
                slot = (slot + 1) & _mask;
            }
            index = -1;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetFieldIndex(string name, out int index)
        {
            int slot = name.GetHashCode() & _mask;
            while (_nameSlots[slot] != -1)
            {
                int idx = _nameSlots[slot];
                string candidate = FieldNames[idx];
                if (ReferenceEquals(candidate, name) || string.Equals(candidate, name, StringComparison.Ordinal)) { index = idx; return true; }
                slot = (slot + 1) & _mask;
            }
            index = -1;
            return false;
        }
    }

    private sealed class SchemaIndex
    {
        private readonly SchemaTypePlan[] _plans;
        private readonly int[] _utf8Slots;
        private readonly int[] _nameSlots;
        private readonly int _mask;
        public readonly int MaxFieldCount;

        public SchemaIndex(
            GameplaySchemaDocument schema,
            SceneComponentBinderRegistry? binders,
            string logicalPath,
            string? sceneStr,
            List<SceneComponentDiagnostic> diags)
        {
            int n = schema.Components.Count;
            var plans = new List<SchemaTypePlan>(n);
            var indexByName = new Dictionary<string, int>(n, StringComparer.Ordinal);
            var typeIdOwner = new Dictionary<ulong, string>(n);
            int maxFields = 0;

            for (int i = 0; i < n; ++i)
            {
                ComponentLayoutDescriptor c = schema.Components[i];
                if (typeIdOwner.TryGetValue(c.TypeId, out string? prev) && !string.Equals(prev, c.TypeName, StringComparison.Ordinal))
                {
                    diags.Add(Diag("GSC004", logicalPath, sceneStr, null, c.TypeName, "",
                        $"Component TypeId collision (0x{c.TypeId:x16}) between '{prev}' and '{c.TypeName}'."));
                }
                else
                {
                    typeIdOwner[c.TypeId] = c.TypeName;
                }

                ComponentBinderAction? bind = null;
                if (binders is not null && binders.TryGet(c.TypeName, out _, out ComponentBinderAction b)) bind = b;
                var plan = new SchemaTypePlan(c, bind);
                if (c.Fields.Count > maxFields) maxFields = c.Fields.Count;
                if (indexByName.TryGetValue(c.TypeName, out int existingIdx))
                {
                    plans[existingIdx] = plan;
                }
                else
                {
                    indexByName[c.TypeName] = plans.Count;
                    plans.Add(plan);
                }
            }

            MaxFieldCount = maxFields;
            _plans = plans.ToArray();
            int cap = 4;
            while (cap < _plans.Length * 2) cap <<= 1;
            _mask = cap - 1;
            _utf8Slots = new int[cap];
            _nameSlots = new int[cap];
            Array.Fill(_utf8Slots, -1);
            Array.Fill(_nameSlots, -1);

            for (int i = 0; i < _plans.Length; ++i)
            {
                int us = (int)(HashUtf8(_plans[i].TypeNameUtf8) & (ulong)_mask);
                while (_utf8Slots[us] != -1) us = (us + 1) & _mask;
                _utf8Slots[us] = i;

                int ns = StringComparer.Ordinal.GetHashCode(_plans[i].TypeName) & _mask;
                while (_nameSlots[ns] != -1) ns = (ns + 1) & _mask;
                _nameSlots[ns] = i;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetTypeUtf8(ReadOnlySpan<byte> utf8, out SchemaTypePlan? plan)
        {
            int slot = (int)(HashUtf8(utf8) & (ulong)_mask);
            while (_utf8Slots[slot] != -1)
            {
                SchemaTypePlan p = _plans[_utf8Slots[slot]];
                if (utf8.SequenceEqual(p.TypeNameUtf8)) { plan = p; return true; }
                slot = (slot + 1) & _mask;
            }
            plan = null;
            return false;
        }

        public bool TryGetTypeName(string name, out SchemaTypePlan? plan)
        {
            int slot = StringComparer.Ordinal.GetHashCode(name) & _mask;
            while (_nameSlots[slot] != -1)
            {
                SchemaTypePlan p = _plans[_nameSlots[slot]];
                if (string.Equals(p.TypeName, name, StringComparison.Ordinal)) { plan = p; return true; }
                slot = (slot + 1) & _mask;
            }
            plan = null;
            return false;
        }
    }

    // Compact read-only field map backed by a shared SchemaTypePlan and dense value array (zero Dictionary buckets per component).
    internal sealed class IndexedComponentFields : IReadOnlyDictionary<string, SceneComponentFieldValue>
    {
        internal readonly SchemaTypePlan Plan;
        internal readonly SceneComponentFieldValue[] ValuesArray;

        public IndexedComponentFields(SchemaTypePlan plan, SceneComponentFieldValue[] values)
        {
            Plan = plan;
            ValuesArray = values;
        }

        public int Count => ValuesArray.Length;
        public IEnumerable<string> Keys => Plan.FieldNames;
        public IEnumerable<SceneComponentFieldValue> Values => ValuesArray;

        public SceneComponentFieldValue this[string key] =>
            Plan.TryGetFieldIndex(key, out int idx) ? ValuesArray[idx] : throw new KeyNotFoundException(key);

        public bool ContainsKey(string key) => Plan.TryGetFieldIndex(key, out _);

        public bool TryGetValue(string key, out SceneComponentFieldValue value)
        {
            if (Plan.TryGetFieldIndex(key, out int idx))
            {
                value = ValuesArray[idx];
                return true;
            }
            value = default;
            return false;
        }

        public IEnumerator<KeyValuePair<string, SceneComponentFieldValue>> GetEnumerator()
        {
            for (int i = 0; i < ValuesArray.Length; ++i)
                yield return new KeyValuePair<string, SceneComponentFieldValue>(Plan.FieldNames[i], ValuesArray[i]);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void ParseStreamingCore(
        ReadOnlySpan<byte> utf8,
        string logicalPath,
        GameplaySchemaDocument schema,
        IReadOnlySet<EntityGuid> sceneEntities,
        AssetGuid? expectedSceneGuid,
        bool buildDocument,
        ComponentStore? directTarget,
        SceneComponentBinderRegistry? directBinders,
        List<SceneComponentDiagnostic> diags,
        out AssetGuid parsedSceneOut,
        out List<SceneEntityComponents>? entityEntriesOut,
        out bool entitiesSortedOut,
        out int boundEntityCount,
        out int boundComponentCount)
    {
        parsedSceneOut = default;
        entityEntriesOut = null;
        entitiesSortedOut = true;
        boundEntityCount = 0;
        boundComponentCount = 0;

        try
        {
            var reader = new Utf8JsonReader(utf8, StrictReaderOptions);
            if (!reader.Read())
            {
                diags.Add(Diag("GSC001", logicalPath, null, null, null, "", "Empty JSON document."));
                return;
            }
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                diags.Add(Diag("GSC001", logicalPath, null, null, null, "", "Root JSON value must be an object."));
                return;
            }

            const byte SeenSchema = 1;
            const byte SeenScene = 2;
            const byte SeenEntities = 4;

            byte seenRoot = 0;
            HashSet<string>? unknownRootKeys = null;
            bool schemaUnsupported = false;
            AssetGuid parsedScene = default;
            string? sceneStr = null;
            bool entitiesDeferred = false;
            bool entitiesNotArray = false;
            int deferredEntitiesStart = 0;
            int deferredEntitiesLen = 0;
            SchemaIndex? schemaIndex = null;
            HashSet<EntityGuid>? seenEntities = null;
            HashSet<string>? seenCompsScratch = null;
            SceneComponentFieldValue[]? fieldScratch = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name.");

                if (reader.ValueTextEquals("schema"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenRoot & SeenSchema) != 0)
                    {
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", "Duplicate JSON key 'schema'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/schema", diags);
                        continue;
                    }
                    seenRoot |= SeenSchema;
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", $"Missing or invalid required string 'schema' (expected '{SchemaId}')."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/schema", diags);
                    }
                    else if (!reader.ValueTextEquals(SchemaIdUtf8))
                    {
                        schemaUnsupported = true;
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", $"Unsupported schema '{reader.GetString()}'; expected '{SchemaId}'."));
                    }
                }
                else if (reader.ValueTextEquals("scene"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenRoot & SeenScene) != 0)
                    {
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, "/scene", "Duplicate JSON key 'scene'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/scene", diags);
                        continue;
                    }
                    seenRoot |= SeenScene;
                    if (reader.TokenType != JsonTokenType.String || !TryReadStrictGuid(ref reader, out Guid rawScene) || rawScene == Guid.Empty)
                    {
                        diags.Add(Diag("GSC002", logicalPath, null, null, null, "/scene", "Field 'scene' must be a non-nil canonical D-format GUID."));
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/scene", diags);
                    }
                    else
                    {
                        parsedScene = new AssetGuid(rawScene);
                        sceneStr = parsedScene.ToString();
                        if (expectedSceneGuid.HasValue && parsedScene != expectedSceneGuid.Value)
                        {
                            diags.Add(Diag("GSC002", logicalPath, sceneStr, null, null, "/scene",
                                $"Scene GUID '{sceneStr}' does not match expected scene '{expectedSceneGuid.Value}'."));
                        }
                    }
                }
                else if (reader.ValueTextEquals("entities"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenRoot & SeenEntities) != 0)
                    {
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, "/entities", "Duplicate JSON key 'entities'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/entities", diags);
                        continue;
                    }
                    seenRoot |= SeenEntities;
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        entitiesNotArray = true;
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/entities", diags);
                    }
                    else if (schemaUnsupported)
                    {
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, "/entities", diags);
                    }
                    else if ((seenRoot & (SeenSchema | SeenScene)) == (SeenSchema | SeenScene))
                    {
                        schemaIndex ??= new SchemaIndex(schema, directBinders, logicalPath, sceneStr, diags);
                        seenEntities ??= new HashSet<EntityGuid>(sceneEntities.Count);
                        fieldScratch ??= new SceneComponentFieldValue[Math.Max(1, schemaIndex.MaxFieldCount)];
                        if (buildDocument) entityEntriesOut ??= new List<SceneEntityComponents>(sceneEntities.Count);
                        ParseEntitiesArray(
                            ref reader, utf8, logicalPath, sceneStr, schemaIndex, sceneEntities, seenEntities,
                            ref seenCompsScratch, fieldScratch, buildDocument, entityEntriesOut, directTarget, diags,
                            ref entitiesSortedOut, ref boundEntityCount, ref boundComponentCount);
                    }
                    else
                    {
                        CaptureSlice(ref reader, out deferredEntitiesStart, out deferredEntitiesLen);
                        entitiesDeferred = true;
                    }
                }
                else
                {
                    string k = reader.GetString()!;
                    string ptr = "/" + EscapePointer(k);
                    unknownRootKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!unknownRootKeys.Add(k))
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, $"Duplicate JSON key '{k}'."));
                    diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, $"Unknown top-level property '{k}'."));
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                }
            }

            if (reader.Read())
            {
                diags.Add(Diag("GSC001", logicalPath, null, null, null, "", "Unexpected trailing tokens after root JSON value."));
                return;
            }

            if (schemaUnsupported) return;

            if ((seenRoot & SeenSchema) == 0)
                diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", $"Missing or invalid required string 'schema' (expected '{SchemaId}')."));
            if ((seenRoot & SeenScene) == 0)
                diags.Add(Diag("GSC002", logicalPath, null, null, null, "/scene", "Field 'scene' must be a non-nil canonical D-format GUID."));

            schemaIndex ??= new SchemaIndex(schema, directBinders, logicalPath, sceneStr, diags);

            if ((seenRoot & SeenEntities) == 0 || entitiesNotArray)
            {
                diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, "/entities", "Missing or invalid required array 'entities'."));
                return;
            }

            if (entitiesDeferred)
            {
                ReadOnlySpan<byte> entSlice = utf8.Slice(deferredEntitiesStart, deferredEntitiesLen);
                var entReader = new Utf8JsonReader(entSlice, StrictReaderOptions);
                if (!entReader.Read() || entReader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("Expected deferred entities array.");
                seenEntities ??= new HashSet<EntityGuid>(sceneEntities.Count);
                fieldScratch ??= new SceneComponentFieldValue[Math.Max(1, schemaIndex.MaxFieldCount)];
                if (buildDocument) entityEntriesOut ??= new List<SceneEntityComponents>(sceneEntities.Count);
                ParseEntitiesArray(
                    ref entReader, entSlice, logicalPath, sceneStr, schemaIndex, sceneEntities, seenEntities,
                    ref seenCompsScratch, fieldScratch, buildDocument, entityEntriesOut, directTarget, diags,
                    ref entitiesSortedOut, ref boundEntityCount, ref boundComponentCount);
            }

            parsedSceneOut = parsedScene;
        }
        catch (JsonException ex)
        {
            diags.Add(Diag("GSC001", logicalPath, null, null, null, "", $"JSON syntax error at byte {ex.BytePositionInLine} line {ex.LineNumber}: {ex.Message}"));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ParseEntitiesArray(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> readerBuffer,
        string logicalPath,
        string? sceneStr,
        SchemaIndex schemaIndex,
        IReadOnlySet<EntityGuid> sceneEntities,
        HashSet<EntityGuid> seenEntities,
        ref HashSet<string>? seenCompsScratch,
        SceneComponentFieldValue[] fieldScratch,
        bool buildDocument,
        List<SceneEntityComponents>? entityEntries,
        ComponentStore? directTarget,
        List<SceneComponentDiagnostic> diags,
        ref bool entitiesSorted,
        ref int boundEntityCount,
        ref int boundComponentCount)
    {
        const byte SeenEntity = 1;
        const byte SeenComponents = 2;

        int ei = 0;
        bool hasPrevEntity = false;
        Guid prevEntityGuid = default;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                string ePtr = $"/entities/{ei}";
                diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, ePtr, "Entity entry must be a JSON object."));
                SkipAndCheckDuplicateKeys(ref reader, logicalPath, ePtr, diags);
                ei++;
                continue;
            }

            byte seenEnt = 0;
            HashSet<string>? unknownEntKeys = null;
            EntityGuid entityGuid = default;
            string? entityStr = null;
            bool validEntityGuid = false;
            bool compsDeferred = false;
            bool compsNotArray = false;
            int compsStart = 0;
            int compsLen = 0;
            SceneComponentInstance? singleComp = null;
            List<SceneComponentInstance>? multiComps = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name.");

                if (reader.ValueTextEquals("entity"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenEnt & SeenEntity) != 0)
                    {
                        string ptr = $"/entities/{ei}/entity";
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, "Duplicate JSON key 'entity'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                        continue;
                    }
                    seenEnt |= SeenEntity;
                    if (reader.TokenType != JsonTokenType.String || !TryReadStrictGuid(ref reader, out Guid rawEnt) || rawEnt == Guid.Empty)
                    {
                        string ptr = $"/entities/{ei}/entity";
                        diags.Add(Diag("GSC002", logicalPath, sceneStr, null, null, ptr, "Entity GUID must be a non-nil canonical D-format GUID."));
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                            SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                    }
                    else
                    {
                        entityGuid = new EntityGuid(rawEnt);
                        validEntityGuid = true;
                        if (!seenEntities.Add(entityGuid))
                        {
                            entityStr ??= entityGuid.ToString();
                            diags.Add(Diag("GSC003", logicalPath, sceneStr, entityStr, null, $"/entities/{ei}/entity", $"Duplicate entity entry '{entityStr}'."));
                        }
                        if (!sceneEntities.Contains(entityGuid))
                        {
                            entityStr ??= entityGuid.ToString();
                            diags.Add(Diag("GSC002", logicalPath, sceneStr, entityStr, null, $"/entities/{ei}/entity", $"Entity '{entityStr}' does not exist in target scene."));
                        }
                    }
                }
                else if (reader.ValueTextEquals("components"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenEnt & SeenComponents) != 0)
                    {
                        string ptr = $"/entities/{ei}/components";
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, "Duplicate JSON key 'components'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                        continue;
                    }
                    seenEnt |= SeenComponents;
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        compsNotArray = true;
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, $"/entities/{ei}/components", diags);
                    }
                    else if ((seenEnt & SeenEntity) != 0)
                    {
                        ParseComponentsArray(
                            ref reader, readerBuffer, logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr,
                            ei, schemaIndex, sceneEntities, ref seenCompsScratch, fieldScratch, buildDocument,
                            ref singleComp, ref multiComps, directTarget, diags, ref boundComponentCount);
                    }
                    else
                    {
                        CaptureSlice(ref reader, out compsStart, out compsLen);
                        compsDeferred = true;
                    }
                }
                else
                {
                    string k = reader.GetString()!;
                    string ptr = $"/entities/{ei}/{EscapePointer(k)}";
                    unknownEntKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!unknownEntKeys.Add(k))
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, $"Duplicate JSON key '{k}'."));
                    diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, ptr, $"Unknown entity property '{k}'."));
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                }
            }

            if ((seenEnt & SeenEntity) == 0)
                diags.Add(Diag("GSC002", logicalPath, sceneStr, null, null, $"/entities/{ei}/entity", "Entity GUID must be a non-nil canonical D-format GUID."));

            if ((seenEnt & SeenComponents) == 0 || compsNotArray)
            {
                diags.Add(Diag("GSC001", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null,
                    $"/entities/{ei}/components", "Missing or invalid required array 'components'."));
                ei++;
                continue;
            }

            if (compsDeferred)
            {
                ReadOnlySpan<byte> cSlice = readerBuffer.Slice(compsStart, compsLen);
                var cReader = new Utf8JsonReader(cSlice, StrictReaderOptions);
                if (!cReader.Read() || cReader.TokenType != JsonTokenType.StartArray)
                    throw new JsonException("Expected deferred components array.");
                ParseComponentsArray(
                    ref cReader, cSlice, logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr,
                    ei, schemaIndex, sceneEntities, ref seenCompsScratch, fieldScratch, buildDocument,
                    ref singleComp, ref multiComps, directTarget, diags, ref boundComponentCount);
            }

            if (validEntityGuid && diags.Count == 0)
            {
                if (buildDocument && entityEntries is not null)
                {
                    IReadOnlyList<SceneComponentInstance> compsList;
                    if (multiComps is not null)
                    {
                        multiComps.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));
                        compsList = multiComps;
                    }
                    else if (singleComp is not null)
                    {
                        compsList = new[] { singleComp };
                    }
                    else
                    {
                        compsList = Array.Empty<SceneComponentInstance>();
                    }
                    if (hasPrevEntity && entitiesSorted && CompareGuidOrdinal(prevEntityGuid, entityGuid.Value) > 0)
                        entitiesSorted = false;
                    prevEntityGuid = entityGuid.Value;
                    hasPrevEntity = true;
                    entityEntries.Add(new SceneEntityComponents(entityGuid, compsList));
                }
                if (directTarget is not null) boundEntityCount++;
            }
            ei++;
        }
        throw new JsonException("Unterminated JSON array.");
    }

    private static void ParseComponentsArray(
        ref Utf8JsonReader reader,
        ReadOnlySpan<byte> readerBuffer,
        string logicalPath,
        string? sceneStr,
        EntityGuid entityGuid,
        bool validEntityGuid,
        ref string? entityStr,
        int ei,
        SchemaIndex schemaIndex,
        IReadOnlySet<EntityGuid> sceneEntities,
        ref HashSet<string>? seenCompsScratch,
        SceneComponentFieldValue[] fieldScratch,
        bool buildDocument,
        ref SceneComponentInstance? singleComp,
        ref List<SceneComponentInstance>? multiComps,
        ComponentStore? directTarget,
        List<SceneComponentDiagnostic> diags,
        ref int boundComponentCount)
    {
        const byte SeenType = 1;
        const byte SeenFields = 2;

        string? firstCompType = null;
        bool usedSeenCompsSet = false;
        int ci = 0;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                string cPtr = $"/entities/{ei}/components/{ci}";
                diags.Add(Diag("GSC001", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null, cPtr,
                    "Component entry must be a JSON object."));
                SkipAndCheckDuplicateKeys(ref reader, logicalPath, cPtr, diags);
                ci++;
                continue;
            }

            byte seenComp = 0;
            HashSet<string>? unknownCompKeys = null;
            SchemaTypePlan? plan = null;
            bool fieldsDeferred = false;
            bool fieldsNotObject = false;
            int fieldsStart = 0;
            int fieldsLen = 0;
            bool fieldsParsed = false;
            SceneComponentFieldValue[]? parsedValues = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name.");

                if (reader.ValueTextEquals("type"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenComp & SeenType) != 0)
                    {
                        string ptr = $"/entities/{ei}/components/{ci}/type";
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, "Duplicate JSON key 'type'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                        continue;
                    }
                    seenComp |= SeenType;
                    if (reader.TokenType != JsonTokenType.String)
                    {
                        string ptr = $"/entities/{ei}/components/{ci}/type";
                        diags.Add(Diag("GSC004", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null, ptr,
                            "Component missing required string 'type'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                    }
                    else if (!reader.ValueIsEscaped && schemaIndex.TryGetTypeUtf8(reader.ValueSpan, out SchemaTypePlan? foundPlan) && foundPlan is not null)
                    {
                        plan = foundPlan;
                        CheckDuplicateComponent(plan.TypeName, ref firstCompType, ref usedSeenCompsSet, ref seenCompsScratch,
                            logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, ei, ci, diags);
                    }
                    else
                    {
                        string tName = reader.GetString()!;
                        if (string.IsNullOrWhiteSpace(tName))
                        {
                            diags.Add(Diag("GSC004", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null,
                                $"/entities/{ei}/components/{ci}/type", "Component missing required string 'type'."));
                        }
                        else
                        {
                            CheckDuplicateComponent(tName, ref firstCompType, ref usedSeenCompsSet, ref seenCompsScratch,
                                logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, ei, ci, diags);
                            if (schemaIndex.TryGetTypeName(tName, out SchemaTypePlan? byName) && byName is not null)
                            {
                                plan = byName;
                            }
                            else
                            {
                                diags.Add(Diag("GSC004", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, tName,
                                    $"/entities/{ei}/components/{ci}/type", $"Unknown component type '{tName}' not present in gameplay schema."));
                            }
                        }
                    }
                }
                else if (reader.ValueTextEquals("fields"u8))
                {
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    if ((seenComp & SeenFields) != 0)
                    {
                        string ptr = $"/entities/{ei}/components/{ci}/fields";
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, "Duplicate JSON key 'fields'."));
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                        continue;
                    }
                    seenComp |= SeenFields;
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        fieldsNotObject = true;
                        SkipAndCheckDuplicateKeys(ref reader, logicalPath, $"/entities/{ei}/components/{ci}/fields", diags);
                    }
                    else if ((seenComp & SeenType) != 0)
                    {
                        if (plan is not null)
                        {
                            parsedValues = ParseFieldsObject(
                                ref reader, plan, buildDocument, fieldScratch, logicalPath, sceneStr,
                                entityGuid, validEntityGuid, ref entityStr, ei, ci, sceneEntities, diags);
                            fieldsParsed = true;
                        }
                        else
                        {
                            SkipAndCheckDuplicateKeys(ref reader, logicalPath, $"/entities/{ei}/components/{ci}/fields", diags);
                        }
                    }
                    else
                    {
                        CaptureSlice(ref reader, out fieldsStart, out fieldsLen);
                        fieldsDeferred = true;
                    }
                }
                else
                {
                    string k = reader.GetString()!;
                    string ptr = $"/entities/{ei}/components/{ci}/{EscapePointer(k)}";
                    unknownCompKeys ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!unknownCompKeys.Add(k))
                        diags.Add(Diag("GSC001", logicalPath, null, null, null, ptr, $"Duplicate JSON key '{k}'."));
                    diags.Add(Diag("GSC001", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null, ptr,
                        $"Unknown component property '{k}'."));
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    SkipAndCheckDuplicateKeys(ref reader, logicalPath, ptr, diags);
                }
            }

            if ((seenComp & SeenType) == 0)
            {
                diags.Add(Diag("GSC004", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, null,
                    $"/entities/{ei}/components/{ci}/type", "Component missing required string 'type'."));
                if (fieldsDeferred) ValidateDeferredSliceForDuplicateKeys(readerBuffer.Slice(fieldsStart, fieldsLen), logicalPath, $"/entities/{ei}/components/{ci}/fields", diags);
                ci++;
                continue;
            }

            if (plan is null)
            {
                if (fieldsDeferred) ValidateDeferredSliceForDuplicateKeys(readerBuffer.Slice(fieldsStart, fieldsLen), logicalPath, $"/entities/{ei}/components/{ci}/fields", diags);
                ci++;
                continue;
            }

            if ((seenComp & SeenFields) == 0 || fieldsNotObject)
            {
                diags.Add(Diag("GSC005", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName,
                    $"/entities/{ei}/components/{ci}/fields", "Component missing required object 'fields'."));
                ci++;
                continue;
            }

            if (fieldsDeferred)
            {
                ReadOnlySpan<byte> fSlice = readerBuffer.Slice(fieldsStart, fieldsLen);
                var fReader = new Utf8JsonReader(fSlice, StrictReaderOptions);
                if (!fReader.Read() || fReader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException("Expected deferred fields object.");
                parsedValues = ParseFieldsObject(
                    ref fReader, plan, buildDocument, fieldScratch, logicalPath, sceneStr,
                    entityGuid, validEntityGuid, ref entityStr, ei, ci, sceneEntities, diags);
                fieldsParsed = true;
            }

            if (fieldsParsed && diags.Count == 0 && parsedValues is not null)
            {
                if (buildDocument)
                {
                    var inst = new SceneComponentInstance(plan.TypeName, new IndexedComponentFields(plan, parsedValues));
                    if (multiComps is not null)
                    {
                        multiComps.Add(inst);
                    }
                    else if (singleComp is null)
                    {
                        singleComp = inst;
                    }
                    else
                    {
                        multiComps = new List<SceneComponentInstance>(4) { singleComp, inst };
                        singleComp = null;
                    }
                }
                if (directTarget is not null && validEntityGuid)
                {
                    if (plan.Binder is null)
                    {
                        diags.Add(Diag("GSC006", logicalPath, sceneStr, entityStr ??= entityGuid.ToString(), plan.TypeName, null,
                            $"No registered component binder for '{plan.TypeName}'."));
                    }
                    else
                    {
                        var validated = new ValidatedComponentFields(plan, parsedValues);
                        plan.Binder(directTarget, entityGuid, in validated);
                        boundComponentCount++;
                    }
                }
            }
            ci++;
        }
        throw new JsonException("Unterminated JSON array.");
    }

    private static void CheckDuplicateComponent(
        string typeName,
        ref string? firstCompType,
        ref bool usedSeenCompsSet,
        ref HashSet<string>? seenCompsScratch,
        string logicalPath,
        string? sceneStr,
        EntityGuid entityGuid,
        bool validEntityGuid,
        ref string? entityStr,
        int ei,
        int ci,
        List<SceneComponentDiagnostic> diags)
    {
        if (firstCompType is null)
        {
            firstCompType = typeName;
            return;
        }
        if (!usedSeenCompsSet)
        {
            if (string.Equals(firstCompType, typeName, StringComparison.Ordinal))
            {
                string? eStr = validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null;
                diags.Add(Diag("GSC003", logicalPath, sceneStr, eStr, typeName, $"/entities/{ei}/components/{ci}/type",
                    $"Duplicate component '{typeName}' on entity '{eStr}'."));
                return;
            }
            seenCompsScratch ??= new HashSet<string>(StringComparer.Ordinal);
            seenCompsScratch.Clear();
            seenCompsScratch.Add(firstCompType);
            seenCompsScratch.Add(typeName);
            usedSeenCompsSet = true;
            return;
        }
        if (!seenCompsScratch!.Add(typeName))
        {
            string? eStr = validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null;
            diags.Add(Diag("GSC003", logicalPath, sceneStr, eStr, typeName, $"/entities/{ei}/components/{ci}/type",
                $"Duplicate component '{typeName}' on entity '{eStr}'."));
        }
    }

    private static SceneComponentFieldValue[] ParseFieldsObject(
        ref Utf8JsonReader reader,
        SchemaTypePlan plan,
        bool buildDocument,
        SceneComponentFieldValue[] scratchValues,
        string logicalPath,
        string? sceneStr,
        EntityGuid entityGuid,
        bool validEntityGuid,
        ref string? entityStr,
        int ei,
        int ci,
        IReadOnlySet<EntityGuid> sceneEntities,
        List<SceneComponentDiagnostic> diags)
    {
        int fieldCount = plan.Fields.Length;
        SceneComponentFieldValue[] targetValues = (buildDocument && diags.Count == 0)
            ? new SceneComponentFieldValue[fieldCount]
            : scratchValues;

        ulong seenLo = 0;
        bool[]? seenOverflow = fieldCount > 64 ? new bool[fieldCount] : null;
        int seenUniqueKnown = 0;
        HashSet<string>? unknownKeys = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name.");

            int fieldIdx = -1;
            bool found = !reader.ValueIsEscaped && plan.TryGetFieldIndexUtf8(reader.ValueSpan, out fieldIdx);
            string? unknownName = null;
            if (!found)
            {
                string keyStr = reader.GetString()!;
                if (plan.TryGetFieldIndex(keyStr, out fieldIdx)) found = true;
                else unknownName = keyStr;
            }

            if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");

            if (!found)
            {
                unknownKeys ??= new HashSet<string>(StringComparer.Ordinal);
                string fPtr = FieldPtr(ei, ci, unknownName!);
                if (!unknownKeys.Add(unknownName!))
                    diags.Add(Diag("GSC001", logicalPath, null, null, null, fPtr, $"Duplicate JSON key '{unknownName}'."));
                diags.Add(Diag("GSC005", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName, fPtr,
                    $"Unknown field '{unknownName}' on component '{plan.TypeName}'."));
                SkipAndCheckDuplicateKeys(ref reader, logicalPath, fPtr, diags);
                continue;
            }

            bool alreadySeen = fieldIdx < 64 ? ((seenLo & (1UL << fieldIdx)) != 0UL) : seenOverflow![fieldIdx];
            if (alreadySeen)
            {
                string fPtr = FieldPtr(ei, ci, plan.Fields[fieldIdx].Name);
                diags.Add(Diag("GSC001", logicalPath, null, null, null, fPtr, $"Duplicate JSON key '{plan.Fields[fieldIdx].Name}'."));
                SkipAndCheckDuplicateKeys(ref reader, logicalPath, fPtr, diags);
                continue;
            }
            if (fieldIdx < 64) seenLo |= 1UL << fieldIdx;
            else seenOverflow![fieldIdx] = true;
            seenUniqueKnown++;

            ComponentFieldDescriptor fd = plan.Fields[fieldIdx];
            if (!IsPersistedFieldKindSupported(fd.Kind))
            {
                SkipAndCheckDuplicateKeys(ref reader, logicalPath, FieldPtr(ei, ci, fd.Name), diags);
                continue;
            }

            if (TryReadFieldValueStreaming(
                    ref reader, fd, logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr,
                    plan.TypeName, ei, ci, sceneEntities, diags, out SceneComponentFieldValue typedVal))
            {
                targetValues[fieldIdx] = typedVal;
            }
        }

        if (seenUniqueKnown != fieldCount || plan.HasUnsupportedFields)
        {
            for (int i = 0; i < fieldCount; ++i)
            {
                ComponentFieldDescriptor fd = plan.Fields[i];
                if (!IsPersistedFieldKindSupported(fd.Kind))
                {
                    diags.Add(Diag("GSC004", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName,
                        FieldPtr(ei, ci, fd.Name), $"Field '{fd.Name}' kind '{fd.Kind}' is not supported for scene persistence in v1."));
                    continue;
                }
                bool wasSeen = i < 64 ? ((seenLo & (1UL << i)) != 0UL) : seenOverflow![i];
                if (!wasSeen)
                {
                    diags.Add(Diag("GSC005", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName,
                        FieldPtr(ei, ci, fd.Name), $"Missing required field '{fd.Name}' ({fd.Kind}) on component '{plan.TypeName}'."));
                }
            }
        }

        // Semantic domain validation for built-in physics components (Spec 0221 R2).
        if (plan.IsBuiltInPhysics)
        {
            if (plan.LocalHalfExtentsIndex >= 0 && IsSeen(plan.LocalHalfExtentsIndex, seenLo, seenOverflow))
            {
                SceneComponentFieldValue he = targetValues[plan.LocalHalfExtentsIndex];
                if (he.Kind == ComponentFieldKind.Vector3 &&
                    (he.VectorValue.X < 0.0f || he.VectorValue.Y < 0.0f || he.VectorValue.Z < 0.0f))
                {
                    diags.Add(Diag("GSC005", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName,
                        FieldPtr(ei, ci, "LocalHalfExtents"), "Field 'LocalHalfExtents' must have non-negative components."));
                }
            }
            ValidateBinaryFlagIndexed(targetValues, plan.InheritScaleIndex, seenLo, seenOverflow, "InheritScale", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
            ValidateBinaryFlagIndexed(targetValues, plan.InheritRotationIndex, seenLo, seenOverflow, "InheritRotation", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
            ValidateBinaryFlagIndexed(targetValues, plan.EnabledIndex, seenLo, seenOverflow, "Enabled", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
        }
        else if (plan.IsBuiltInVfx)
        {
            if (plan.ScaleIndex >= 0 && IsSeen(plan.ScaleIndex, seenLo, seenOverflow))
            {
                SceneComponentFieldValue sc = targetValues[plan.ScaleIndex];
                if (sc.Kind == ComponentFieldKind.Float32 && (!double.IsFinite(sc.FloatValue) || sc.FloatValue <= 0.0))
                {
                    diags.Add(Diag("GSC005", logicalPath, sceneStr, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, plan.TypeName,
                        FieldPtr(ei, ci, "Scale"), "Field 'Scale' must be a finite positive number."));
                }
            }
            ValidateBinaryFlagIndexed(targetValues, plan.AutoPlayIndex, seenLo, seenOverflow, "AutoPlay", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
            ValidateBinaryFlagIndexed(targetValues, plan.LoopIndex, seenLo, seenOverflow, "Loop", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
            ValidateBinaryFlagIndexed(targetValues, plan.FollowRotationIndex, seenLo, seenOverflow, "FollowRotation", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
            ValidateBinaryFlagIndexed(targetValues, plan.EnabledIndex, seenLo, seenOverflow, "Enabled", logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, plan.TypeName, ei, ci, diags);
        }
        else if (plan.IsBuiltInPhysics3D)
        {
            ValidateBuiltInPhysics3DFields(plan, targetValues, seenLo, seenOverflow, logicalPath, sceneStr, entityGuid, validEntityGuid, ref entityStr, ei, ci, diags);
        }

        return targetValues;
    }

    private static void ValidateBuiltInPhysics3DFields(
        SchemaTypePlan plan,
        SceneComponentFieldValue[] values,
        ulong seenLo,
        bool[]? seenOverflow,
        string path,
        string? scene,
        EntityGuid entityGuid,
        bool validEntityGuid,
        ref string? entityStr,
        int ei,
        int ci,
        List<SceneComponentDiagnostic> diags)
    {
        bool TryReadSeen(string name, out SceneComponentFieldValue val)
        {
            if (plan.TryGetFieldIndex(name, out int idx) && IsSeen(idx, seenLo, seenOverflow))
            {
                val = values[idx];
                return true;
            }
            val = default;
            return false;
        }

        string? localEntityStr = entityStr;
        void AddErr(string field, string msg)
        {
            diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (localEntityStr ??= entityGuid.ToString()) : null,
                plan.TypeName, FieldPtr(ei, ci, field), msg));
        }

        void CheckFlag(string field)
        {
            if (TryReadSeen(field, out var v) && v.Kind == ComponentFieldKind.UInt8 && v.UIntValue > 1UL)
                AddErr(field, $"Field '{field}' must be 0 or 1.");
        }

        void CheckNonNegativeFloat(string field)
        {
            if (TryReadSeen(field, out var v) && v.Kind == ComponentFieldKind.Float32 && (!double.IsFinite(v.FloatValue) || v.FloatValue < 0.0))
                AddErr(field, $"Field '{field}' must be a finite non-negative number.");
        }

        void CheckPositiveFloat(string field)
        {
            if (TryReadSeen(field, out var v) && v.Kind == ComponentFieldKind.Float32 && (!double.IsFinite(v.FloatValue) || v.FloatValue <= 0.0))
                AddErr(field, $"Field '{field}' must be a finite positive number.");
        }

        void CheckPositiveVec3(string field)
        {
            if (TryReadSeen(field, out var v) && v.Kind == ComponentFieldKind.Vector3 &&
                (!float.IsFinite(v.VectorValue.X) || !float.IsFinite(v.VectorValue.Y) || !float.IsFinite(v.VectorValue.Z) ||
                 v.VectorValue.X <= 0.0f || v.VectorValue.Y <= 0.0f || v.VectorValue.Z <= 0.0f))
            {
                AddErr(field, $"Field '{field}' must have strictly positive finite components.");
            }
        }

        if (plan.TypeName == BuiltInComponents.PhysicsMaterial3DTypeName)
        {
            CheckNonNegativeFloat("Friction");
            CheckNonNegativeFloat("Restitution");
            CheckNonNegativeFloat("LinearDamping");
            CheckNonNegativeFloat("AngularDamping");
        }
        else if (plan.TypeName == BuiltInComponents.Rigidbody3DTypeName)
        {
            ulong motionType = 0UL;
            if (TryReadSeen("MotionType", out var mt) && mt.Kind == ComponentFieldKind.UInt8)
            {
                motionType = mt.UIntValue;
                if (motionType > 2UL) AddErr("MotionType", "Field 'MotionType' must be 0 (Static), 1 (Dynamic), or 2 (Kinematic).");
            }
            if (TryReadSeen("MotionQuality", out var mq) && mq.Kind == ComponentFieldKind.UInt8 && mq.UIntValue > 1UL)
                AddErr("MotionQuality", "Field 'MotionQuality' must be 0 (Discrete) or 1 (LinearCast).");
            CheckFlag("AllowSleep");
            CheckFlag("SyncTransformToWorld");
            if (motionType == 1UL) CheckPositiveFloat("Mass"); else CheckNonNegativeFloat("Mass");
            CheckNonNegativeFloat("Friction");
            CheckNonNegativeFloat("Restitution");
            CheckNonNegativeFloat("LinearDamping");
            CheckNonNegativeFloat("AngularDamping");
        }
        else if (plan.TypeName == BuiltInComponents.BoxCollider3DTypeName)
        {
            CheckPositiveVec3("HalfExtents");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (plan.TypeName == BuiltInComponents.SphereCollider3DTypeName)
        {
            CheckPositiveFloat("Radius");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (plan.TypeName == BuiltInComponents.CapsuleCollider3DTypeName)
        {
            CheckPositiveFloat("Radius");
            CheckPositiveFloat("HalfHeight");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
        }
        else if (plan.TypeName == BuiltInComponents.MeshCollider3DTypeName)
        {
            if (TryReadSeen("ShapeMode", out var sm) && sm.Kind == ComponentFieldKind.UInt8 && sm.UIntValue > 1UL)
                AddErr("ShapeMode", "Field 'ShapeMode' must be 0 (StaticTriangleMesh) or 1 (ConvexHull).");
            CheckFlag("IsTrigger");
            CheckFlag("Enabled");
            CheckNonNegativeFloat("ConvexHullMaxError");
            if (TryReadSeen("SimplifyTargetRatio", out var sr) && sr.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(sr.FloatValue) || sr.FloatValue <= 0.0 || sr.FloatValue > 1.0))
            {
                AddErr("SimplifyTargetRatio", "Field 'SimplifyTargetRatio' must be in (0, 1].");
            }
        }
        else if (plan.TypeName == BuiltInComponents.HeightFieldCollider3DTypeName)
        {
            CheckPositiveVec3("Scale");
            CheckFlag("Enabled");
            ulong blockSize = 2UL;
            if (TryReadSeen("BlockSize", out var bs) && bs.Kind == ComponentFieldKind.UInt32)
            {
                blockSize = bs.UIntValue;
                if (blockSize < 2UL || blockSize > 8UL) AddErr("BlockSize", "Field 'BlockSize' must be in [2, 8].");
            }
            if (TryReadSeen("SampleCount", out var sc) && sc.Kind == ComponentFieldKind.UInt32 && sc.UIntValue > 0UL)
            {
                if (blockSize >= 2UL && blockSize <= 8UL && (sc.UIntValue < blockSize * 2UL || (sc.UIntValue % blockSize) != 0UL))
                    AddErr("SampleCount", "Field 'SampleCount' must be 0 (auto) or a multiple of BlockSize >= 2 * BlockSize.");
            }
        }
        else if (plan.TypeName == BuiltInComponents.CharacterController3DTypeName)
        {
            CheckPositiveFloat("Radius");
            CheckPositiveFloat("Height");
            CheckPositiveFloat("Mass");
            CheckNonNegativeFloat("MaxStrength");
            CheckNonNegativeFloat("MaxStepHeight");
            CheckNonNegativeFloat("StickToFloorStepDown");
            CheckNonNegativeFloat("MoveSpeed");
            CheckNonNegativeFloat("JumpSpeed");
            CheckNonNegativeFloat("CoyoteTime");
            CheckNonNegativeFloat("JumpBufferTime");
            if (TryReadSeen("Radius", out var rv) && TryReadSeen("Height", out var hv) &&
                rv.Kind == ComponentFieldKind.Float32 && hv.Kind == ComponentFieldKind.Float32 &&
                double.IsFinite(rv.FloatValue) && double.IsFinite(hv.FloatValue) && rv.FloatValue > 0.0 &&
                hv.FloatValue < 2.0 * (rv.FloatValue + 0.01) - 1e-5)
            {
                AddErr("Height", "Field 'Height' must be >= 2 * (Radius + 0.01).");
            }
            if (TryReadSeen("MaxSlopeDegrees", out var sv) && sv.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(sv.FloatValue) || sv.FloatValue <= 0.0 || sv.FloatValue > 89.0))
            {
                AddErr("MaxSlopeDegrees", "Field 'MaxSlopeDegrees' must be in (0, 89].");
            }
            if (TryReadSeen("AirControl", out var av) && av.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(av.FloatValue) || av.FloatValue < 0.0 || av.FloatValue > 1.0))
            {
                AddErr("AirControl", "Field 'AirControl' must be in [0, 1].");
            }
            if (TryReadSeen("GravityFactor", out var gv) && gv.Kind == ComponentFieldKind.Float32 && !double.IsFinite(gv.FloatValue))
            {
                AddErr("GravityFactor", "Field 'GravityFactor' must be finite.");
            }
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt32 && (fv.UIntValue & ~0x3FUL) != 0UL)
            {
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x3F).");
            }
        }
        else if (plan.TypeName == BuiltInComponents.FixedJoint3DTypeName)
        {
            CheckNonNegativeFloat("BreakForce");
            CheckNonNegativeFloat("BreakTorque");
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt32 && (fv.UIntValue & ~0x0FUL) != 0UL)
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x0F).");
        }
        else if (plan.TypeName == BuiltInComponents.HingeJoint3DTypeName)
        {
            CheckNonNegativeFloat("LimitSpringFrequency");
            CheckNonNegativeFloat("LimitSpringDamping");
            CheckNonNegativeFloat("MaxFrictionTorque");
            CheckNonNegativeFloat("MotorMaxTorque");
            CheckNonNegativeFloat("BreakForce");
            CheckNonNegativeFloat("BreakTorque");
            if (TryReadSeen("LocalAxis", out var la) && la.Kind == ComponentFieldKind.Vector3 &&
                new Vector3(la.VectorValue.X, la.VectorValue.Y, la.VectorValue.Z).LengthSquared() <= 1e-10f)
                AddErr("LocalAxis", "Field 'LocalAxis' must be non-zero.");
            if (TryReadSeen("ConnectedLocalAxis", out var cla) && cla.Kind == ComponentFieldKind.Vector3 &&
                new Vector3(cla.VectorValue.X, cla.VectorValue.Y, cla.VectorValue.Z).LengthSquared() <= 1e-10f)
                AddErr("ConnectedLocalAxis", "Field 'ConnectedLocalAxis' must be non-zero.");
            if (TryReadSeen("LimitsMinDegrees", out var lmin) && lmin.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(lmin.FloatValue) || lmin.FloatValue < -180.001 || lmin.FloatValue > 0.0))
                AddErr("LimitsMinDegrees", "Field 'LimitsMinDegrees' must be in [-180, 0].");
            if (TryReadSeen("LimitsMaxDegrees", out var lmax) && lmax.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(lmax.FloatValue) || lmax.FloatValue < 0.0 || lmax.FloatValue > 180.001))
                AddErr("LimitsMaxDegrees", "Field 'LimitsMaxDegrees' must be in [0, 180].");
            if (TryReadSeen("MotorMode", out var mm) && mm.Kind == ComponentFieldKind.UInt8 && mm.UIntValue > 3UL)
                AddErr("MotorMode", "Field 'MotorMode' must be 0 (Off), 1 (Velocity), 2 (Position), or 3 (PositionAndVelocity).");
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt8 && (fv.UIntValue & ~0x0FUL) != 0UL)
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x0F).");
        }
        else if (plan.TypeName == BuiltInComponents.DistanceJoint3DTypeName)
        {
            CheckNonNegativeFloat("SpringFrequency");
            CheckNonNegativeFloat("SpringDamping");
            CheckNonNegativeFloat("BreakForce");
            if (TryReadSeen("MinDistance", out var dmin) && TryReadSeen("MaxDistance", out var dmax) &&
                dmin.Kind == ComponentFieldKind.Float32 && dmax.Kind == ComponentFieldKind.Float32 &&
                (dmin.FloatValue >= 0.0 || dmax.FloatValue >= 0.0) &&
                (dmin.FloatValue < 0.0 || dmax.FloatValue < 0.0 || dmin.FloatValue > dmax.FloatValue))
                AddErr("MaxDistance", "MinDistance/MaxDistance must both be < 0 (auto) or satisfy 0 <= MinDistance <= MaxDistance.");
            if (TryReadSeen("SpringMode", out var sm) && sm.Kind == ComponentFieldKind.UInt8 && sm.UIntValue > 2UL)
                AddErr("SpringMode", "Field 'SpringMode' must be 0, 1, or 2.");
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt8 && (fv.UIntValue & ~0x0FUL) != 0UL)
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x0F).");
        }
        else if (plan.TypeName == BuiltInComponents.VehicleChassis3DTypeName)
        {
            CheckPositiveFloat("EngineMaxTorque");
            CheckPositiveFloat("EngineMinRpm");
            CheckPositiveFloat("EngineMaxRpm");
            CheckPositiveFloat("EngineInertia");
            CheckPositiveFloat("ClutchStrength");
            CheckNonNegativeFloat("AntiRollStiffnessFront");
            CheckNonNegativeFloat("AntiRollStiffnessRear");
            if (TryReadSeen("EngineMinRpm", out var emin) && TryReadSeen("EngineMaxRpm", out var emax) &&
                emin.Kind == ComponentFieldKind.Float32 && emax.Kind == ComponentFieldKind.Float32 &&
                emax.FloatValue <= emin.FloatValue)
                AddErr("EngineMaxRpm", "Field 'EngineMaxRpm' must be strictly greater than 'EngineMinRpm'.");
            if (TryReadSeen("ShiftDownRpm", out var sd) && TryReadSeen("ShiftUpRpm", out var su) &&
                sd.Kind == ComponentFieldKind.Float32 && su.Kind == ComponentFieldKind.Float32 &&
                su.FloatValue <= sd.FloatValue)
                AddErr("ShiftUpRpm", "Field 'ShiftUpRpm' must be strictly greater than 'ShiftDownRpm'.");
            if (TryReadSeen("DifferentialLimitedSlipRatio", out var lsd) && lsd.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(lsd.FloatValue) || lsd.FloatValue <= 1.0))
                AddErr("DifferentialLimitedSlipRatio", "Field 'DifferentialLimitedSlipRatio' must be > 1.0.");
            if (TryReadSeen("MaxPitchRollDegrees", out var mpr) && mpr.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(mpr.FloatValue) || mpr.FloatValue <= 0.0 || mpr.FloatValue > 180.0))
                AddErr("MaxPitchRollDegrees", "Field 'MaxPitchRollDegrees' must be in (0, 180].");
            if (TryReadSeen("LocalUp", out var lu) && TryReadSeen("LocalForward", out var lf) &&
                lu.Kind == ComponentFieldKind.Vector3 && lf.Kind == ComponentFieldKind.Vector3)
            {
                var upV = new Vector3(lu.VectorValue.X, lu.VectorValue.Y, lu.VectorValue.Z);
                var fwdV = new Vector3(lf.VectorValue.X, lf.VectorValue.Y, lf.VectorValue.Z);
                if (upV.LengthSquared() <= 1e-10f || fwdV.LengthSquared() <= 1e-10f ||
                    Vector3.Cross(Vector3.Normalize(upV), Vector3.Normalize(fwdV)).LengthSquared() <= 1e-6f)
                    AddErr("LocalForward", "Fields 'LocalUp' and 'LocalForward' must be non-zero and non-collinear.");
            }
            if (TryReadSeen("DriveMode", out var dm) && dm.Kind == ComponentFieldKind.UInt8 && dm.UIntValue > 2UL)
                AddErr("DriveMode", "Field 'DriveMode' must be 0 (FWD), 1 (RWD), or 2 (AWD).");
            if (TryReadSeen("CollisionTesterKind", out var ct) && ct.Kind == ComponentFieldKind.UInt8 && ct.UIntValue > 2UL)
                AddErr("CollisionTesterKind", "Field 'CollisionTesterKind' must be 0 (Ray), 1 (CastSphere), or 2 (CastCylinder).");
            if (TryReadSeen("TransmissionMode", out var tm) && tm.Kind == ComponentFieldKind.UInt8 && tm.UIntValue > 1UL)
                AddErr("TransmissionMode", "Field 'TransmissionMode' must be 0 (Auto) or 1 (Manual).");
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt32 && (fv.UIntValue & ~0x03UL) != 0UL)
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x03).");
        }
        else if (plan.TypeName == BuiltInComponents.VehicleWheel3DTypeName)
        {
            CheckNonNegativeFloat("SuspensionMinLength");
            CheckPositiveFloat("SuspensionFrequency");
            CheckNonNegativeFloat("SuspensionDamping");
            CheckPositiveFloat("Radius");
            CheckPositiveFloat("Width");
            CheckNonNegativeFloat("MaxBrakeTorque");
            CheckNonNegativeFloat("MaxHandBrakeTorque");
            CheckPositiveFloat("LongitudinalFriction");
            CheckPositiveFloat("LateralFriction");
            if (TryReadSeen("SuspensionDirection", out var sdir) && sdir.Kind == ComponentFieldKind.Vector3 &&
                new Vector3(sdir.VectorValue.X, sdir.VectorValue.Y, sdir.VectorValue.Z).LengthSquared() <= 1e-10f)
                AddErr("SuspensionDirection", "Field 'SuspensionDirection' must be non-zero.");
            if (TryReadSeen("SuspensionMinLength", out var smin) && TryReadSeen("SuspensionMaxLength", out var smax) &&
                smin.Kind == ComponentFieldKind.Float32 && smax.Kind == ComponentFieldKind.Float32 &&
                smax.FloatValue < smin.FloatValue)
                AddErr("SuspensionMaxLength", "Field 'SuspensionMaxLength' must be >= 'SuspensionMinLength'.");
            if (TryReadSeen("MaxSteerDegrees", out var ms) && ms.Kind == ComponentFieldKind.Float32 &&
                (!double.IsFinite(ms.FloatValue) || ms.FloatValue < 0.0 || ms.FloatValue > 85.0))
                AddErr("MaxSteerDegrees", "Field 'MaxSteerDegrees' must be in [0, 85].");
            if (TryReadSeen("WheelSide", out var ws) && ws.Kind == ComponentFieldKind.UInt8 && ws.UIntValue > 1UL)
                AddErr("WheelSide", "Field 'WheelSide' must be 0 (Left) or 1 (Right).");
            if (TryReadSeen("Flags", out var fv) && fv.Kind == ComponentFieldKind.UInt8 && (fv.UIntValue & ~0x1FUL) != 0UL)
                AddErr("Flags", "Field 'Flags' contains unsupported bitflags (valid mask 0x1F).");
        }
        entityStr = localEntityStr;
    }

    private static bool IsSeen(int idx, ulong seenLo, bool[]? seenOverflow) =>
        idx < 64 ? ((seenLo & (1UL << idx)) != 0UL) : seenOverflow![idx];

    private static void ValidateBinaryFlagIndexed(
        SceneComponentFieldValue[] values, int idx, ulong seenLo, bool[]? seenOverflow, string name,
        string path, string? scene, EntityGuid entityGuid, bool validEntityGuid, ref string? entityStr,
        string component, int ei, int ci, List<SceneComponentDiagnostic> diags)
    {
        if (idx >= 0 && IsSeen(idx, seenLo, seenOverflow) &&
            values[idx].Kind == ComponentFieldKind.UInt8 && values[idx].UIntValue > 1UL)
        {
            diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component,
                FieldPtr(ei, ci, name), $"Field '{name}' must be 0 or 1."));
        }
    }

    private static bool IsOptionalWorldJointEntityField(string componentType, string fieldName) =>
        fieldName == "ConnectedEntity" &&
        (componentType == BuiltInComponents.FixedJoint3DTypeName ||
         componentType == BuiltInComponents.HingeJoint3DTypeName ||
         componentType == BuiltInComponents.DistanceJoint3DTypeName);

    private static string FieldPtr(int ei, int ci, string fieldName) =>
        $"/entities/{ei}/components/{ci}/fields/{EscapePointer(fieldName)}";

    private static bool TryReadFieldValueStreaming(
        ref Utf8JsonReader reader,
        ComponentFieldDescriptor fd,
        string path,
        string? scene,
        EntityGuid entityGuid,
        bool validEntityGuid,
        ref string? entityStr,
        string component,
        int ei,
        int ci,
        IReadOnlySet<EntityGuid> sceneEntities,
        List<SceneComponentDiagnostic> diags,
        out SceneComponentFieldValue result)
    {
        result = default;
        switch (fd.Kind)
        {
            case ComponentFieldKind.Int8:
                if (TryReadSignedInt(ref reader, sbyte.MinValue, sbyte.MaxValue, out long i8)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i8); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects Int8 integer in [{sbyte.MinValue}, {sbyte.MaxValue}].", diags);
            case ComponentFieldKind.UInt8:
                if (TryReadUnsignedInt(ref reader, byte.MaxValue, out ulong u8)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u8); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects UInt8 integer in [0, {byte.MaxValue}].", diags);
            case ComponentFieldKind.Int16:
                if (TryReadSignedInt(ref reader, short.MinValue, short.MaxValue, out long i16)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i16); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects Int16 integer in [{short.MinValue}, {short.MaxValue}].", diags);
            case ComponentFieldKind.UInt16:
                if (TryReadUnsignedInt(ref reader, ushort.MaxValue, out ulong u16)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u16); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects UInt16 integer in [0, {ushort.MaxValue}].", diags);
            case ComponentFieldKind.Int32:
                if (TryReadSignedInt(ref reader, int.MinValue, int.MaxValue, out long i32)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i32); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects Int32 integer in [{int.MinValue}, {int.MaxValue}].", diags);
            case ComponentFieldKind.UInt32:
                if (TryReadUnsignedInt(ref reader, uint.MaxValue, out ulong u32)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u32); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects UInt32 integer in [0, {uint.MaxValue}].", diags);
            case ComponentFieldKind.Int64:
                if (TryReadSignedInt(ref reader, long.MinValue, long.MaxValue, out long i64)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i64); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects Int64 integer.", diags);
            case ComponentFieldKind.UInt64:
                if (TryReadUnsignedInt(ref reader, ulong.MaxValue, out ulong u64)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u64); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects UInt64 integer.", diags);
            case ComponentFieldKind.Float32:
                if (TryReadFiniteFloat32(ref reader, out float f32)) { result = SceneComponentFieldValue.FromFloat(fd.Kind, f32); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects a finite Float32 number.", diags);
            case ComponentFieldKind.Float64:
                if (TryReadFiniteFloat64(ref reader, out double f64)) { result = SceneComponentFieldValue.FromFloat(fd.Kind, f64); return true; }
                return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects a finite Float64 number.", diags);
            case ComponentFieldKind.Vector2:
                return TryReadVectorFieldStreaming(ref reader, fd, 2, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, diags, out result);
            case ComponentFieldKind.Vector3:
                return TryReadVectorFieldStreaming(ref reader, fd, 3, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, diags, out result);
            case ComponentFieldKind.Vector4:
            case ComponentFieldKind.Quaternion:
                return TryReadVectorFieldStreaming(ref reader, fd, 4, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, diags, out result);
            case ComponentFieldKind.EntityGuid:
            {
                bool allowNil = IsOptionalWorldJointEntityField(component, fd.Name);
                if (reader.TokenType != JsonTokenType.String || !TryReadStrictGuid(ref reader, out Guid egRaw) || (!allowNil && egRaw == Guid.Empty))
                    return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name,
                        allowNil
                            ? $"Field '{fd.Name}' expects a canonical EntityGuid string (or nil 00000000-0000-0000-0000-000000000000 for static world anchor)."
                            : $"Field '{fd.Name}' expects a non-nil canonical EntityGuid string.", diags);
                var eg = new EntityGuid(egRaw);
                if (!eg.IsNil && !sceneEntities.Contains(eg))
                {
                    diags.Add(Diag("GSC002", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, FieldPtr(ei, ci, fd.Name),
                        $"EntityGuid field '{fd.Name}' references '{eg}', which does not exist in scene '{scene}'."));
                    return false;
                }
                result = SceneComponentFieldValue.FromEntityGuid(eg);
                return true;
            }
            case ComponentFieldKind.AssetGuid:
                if (reader.TokenType != JsonTokenType.String || !TryReadStrictGuid(ref reader, out Guid agRaw) || agRaw == Guid.Empty)
                    return FailScalar(ref reader, path, scene, entityGuid, validEntityGuid, ref entityStr, component, ei, ci, fd.Name, $"Field '{fd.Name}' expects a non-nil canonical AssetGuid string.", diags);
                result = SceneComponentFieldValue.FromAssetGuid(new AssetGuid(agRaw));
                return true;
            default:
                string ptr = FieldPtr(ei, ci, fd.Name);
                diags.Add(Diag("GSC004", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, ptr, $"Unsupported field kind '{fd.Kind}'."));
                SkipAndCheckDuplicateKeys(ref reader, path, ptr, diags);
                return false;
        }
    }

    private static bool FailScalar(
        ref Utf8JsonReader reader, string path, string? scene, EntityGuid entityGuid, bool validEntityGuid,
        ref string? entityStr, string component, int ei, int ci, string fieldName, string message,
        List<SceneComponentDiagnostic> diags)
    {
        string ptr = FieldPtr(ei, ci, fieldName);
        diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, ptr, message));
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            SkipAndCheckDuplicateKeys(ref reader, path, ptr, diags);
        return false;
    }

    private static bool TryReadVectorFieldStreaming(
        ref Utf8JsonReader reader, ComponentFieldDescriptor fd, int arity, string path, string? scene,
        EntityGuid entityGuid, bool validEntityGuid, ref string? entityStr, string component, int ei, int ci,
        List<SceneComponentDiagnostic> diags, out SceneComponentFieldValue result)
    {
        result = default;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            string ptr = FieldPtr(ei, ci, fd.Name);
            diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, ptr,
                $"Field '{fd.Name}' ({fd.Kind}) expects an array of {arity} finite numbers (actual={reader.TokenType})."));
            if (reader.TokenType == JsonTokenType.StartObject)
                SkipAndCheckDuplicateKeys(ref reader, path, ptr, diags);
            return false;
        }

        Span<float> c = stackalloc float[4];
        int count = 0;
        int badIdx = -1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (count < arity && badIdx < 0)
            {
                if (TryReadFiniteFloat32(ref reader, out float val))
                {
                    c[count] = val;
                }
                else
                {
                    badIdx = count;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        SkipAndCheckDuplicateKeys(ref reader, path, $"{FieldPtr(ei, ci, fd.Name)}/{count}", diags);
                }
            }
            else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                SkipAndCheckDuplicateKeys(ref reader, path, $"{FieldPtr(ei, ci, fd.Name)}/{count}", diags);
            }
            count++;
        }

        if (count != arity)
        {
            diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, FieldPtr(ei, ci, fd.Name),
                $"Field '{fd.Name}' ({fd.Kind}) expects an array of {arity} finite numbers (actual={count})."));
            return false;
        }
        if (badIdx >= 0)
        {
            diags.Add(Diag("GSC005", path, scene, validEntityGuid ? (entityStr ??= entityGuid.ToString()) : null, component, $"{FieldPtr(ei, ci, fd.Name)}/{badIdx}",
                $"Component {badIdx} of '{fd.Name}' must be a finite Float32 number."));
            return false;
        }

        result = SceneComponentFieldValue.FromVector(fd.Kind, new Vector4(c[0], c[1], c[2], c[3]));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadStrictGuid(ref Utf8JsonReader reader, out Guid guid)
    {
        guid = Guid.Empty;
        if (reader.TokenType != JsonTokenType.String) return false;
        if (!reader.ValueIsEscaped)
        {
            ReadOnlySpan<byte> span = reader.ValueSpan;
            if (span.Length != 36 || span[8] != (byte)'-' || span[13] != (byte)'-' || span[18] != (byte)'-' || span[23] != (byte)'-')
                return false;
            return Utf8Parser.TryParse(span, out guid, out int consumed, 'D') && consumed == 36;
        }
        return TryParseStrictGuid(reader.GetString()!, out guid);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadSignedInt(ref Utf8JsonReader reader, long min, long max, out long value)
    {
        value = 0;
        if (reader.TokenType != JsonTokenType.Number) return false;
        ReadOnlySpan<byte> span = reader.ValueSpan;
        if (span.Length == 1)
        {
            uint d = (uint)(span[0] - (byte)'0');
            if (d <= 9u) { value = d; return value >= min && value <= max; }
            return false;
        }
        if (!IsStrictIntegerUtf8(span)) return false;
        return Utf8Parser.TryParse(span, out value, out int consumed) && consumed == span.Length && value >= min && value <= max;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadUnsignedInt(ref Utf8JsonReader reader, ulong max, out ulong value)
    {
        value = 0;
        if (reader.TokenType != JsonTokenType.Number) return false;
        ReadOnlySpan<byte> span = reader.ValueSpan;
        if (span.Length == 1)
        {
            uint d = (uint)(span[0] - (byte)'0');
            if (d <= 9u) { value = d; return value <= max; }
            return false;
        }
        if (!IsStrictIntegerUtf8(span) || span[0] == (byte)'-') return false;
        return Utf8Parser.TryParse(span, out value, out int consumed) && consumed == span.Length && value <= max;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStrictIntegerUtf8(ReadOnlySpan<byte> span)
    {
        if (span.IsEmpty) return false;
        int start = span[0] == (byte)'-' ? 1 : 0;
        if (start >= span.Length) return false;
        for (int i = start; i < span.Length; ++i)
        {
            if (span[i] < (byte)'0' || span[i] > (byte)'9') return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadFiniteFloat32(ref Utf8JsonReader reader, out float value)
    {
        value = 0;
        if (reader.TokenType != JsonTokenType.Number) return false;
        ReadOnlySpan<byte> span = reader.ValueSpan;
        if (span.Length == 1)
        {
            uint d = (uint)(span[0] - (byte)'0');
            if (d <= 9u) { value = d; return true; }
            return false;
        }
        if (!Utf8Parser.TryParse(span, out value, out int consumed) || consumed != span.Length || !float.IsFinite(value))
            return false;
        if (value == 0.0f) value = 0.0f;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadFiniteFloat64(ref Utf8JsonReader reader, out double value)
    {
        value = 0;
        if (reader.TokenType != JsonTokenType.Number) return false;
        ReadOnlySpan<byte> span = reader.ValueSpan;
        if (!Utf8Parser.TryParse(span, out value, out int consumed) || consumed != span.Length || !double.IsFinite(value))
            return false;
        if (value == 0.0) value = 0.0;
        return true;
    }

    private static void CaptureSlice(ref Utf8JsonReader reader, out int start, out int length)
    {
        start = checked((int)reader.TokenStartIndex);
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            reader.Skip();
        length = checked((int)reader.BytesConsumed) - start;
    }

    private static void ValidateDeferredSliceForDuplicateKeys(ReadOnlySpan<byte> slice, string path, string pointer, List<SceneComponentDiagnostic> diags)
    {
        var r = new Utf8JsonReader(slice, StrictReaderOptions);
        if (r.Read()) SkipAndCheckDuplicateKeys(ref r, path, pointer, diags);
    }

    private static void SkipAndCheckDuplicateKeys(ref Utf8JsonReader reader, string path, string pointer, List<SceneComponentDiagnostic> diags)
    {
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) return;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new JsonException("Expected property name.");
                string key = reader.GetString()!;
                string childPtr = $"{pointer}/{EscapePointer(key)}";
                if (!seen.Add(key))
                    diags.Add(Diag("GSC001", path, null, null, null, childPtr, $"Duplicate JSON key '{key}'."));
                if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                SkipAndCheckDuplicateKeys(ref reader, path, childPtr, diags);
            }
            throw new JsonException("Unterminated JSON object.");
        }
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            int idx = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray) return;
                SkipAndCheckDuplicateKeys(ref reader, path, $"{pointer}/{idx}", diags);
                idx++;
            }
            throw new JsonException("Unterminated JSON array.");
        }
    }

    private static void AppendFieldValueJson(StringBuilder sb, SceneComponentFieldValue val)
    {
        switch (val.Kind)
        {
            case ComponentFieldKind.Int8:
            case ComponentFieldKind.Int16:
            case ComponentFieldKind.Int32:
            case ComponentFieldKind.Int64:
                sb.Append(val.IntValue.ToString(CultureInfo.InvariantCulture));
                break;
            case ComponentFieldKind.UInt8:
            case ComponentFieldKind.UInt16:
            case ComponentFieldKind.UInt32:
            case ComponentFieldKind.UInt64:
                sb.Append(val.UIntValue.ToString(CultureInfo.InvariantCulture));
                break;
            case ComponentFieldKind.Float32:
                sb.Append(FormatFloat32((float)val.FloatValue));
                break;
            case ComponentFieldKind.Float64:
                sb.Append(FormatFloat64(val.FloatValue));
                break;
            case ComponentFieldKind.Vector2:
                sb.Append('[').Append(FormatFloat32(val.VectorValue.X)).Append(", ").Append(FormatFloat32(val.VectorValue.Y)).Append(']');
                break;
            case ComponentFieldKind.Vector3:
                sb.Append('[');
                AppendFloat3(sb, new Vector3(val.VectorValue.X, val.VectorValue.Y, val.VectorValue.Z));
                sb.Append(']');
                break;
            case ComponentFieldKind.Vector4:
            case ComponentFieldKind.Quaternion:
                sb.Append('[').Append(FormatFloat32(val.VectorValue.X)).Append(", ").Append(FormatFloat32(val.VectorValue.Y))
                  .Append(", ").Append(FormatFloat32(val.VectorValue.Z)).Append(", ").Append(FormatFloat32(val.VectorValue.W)).Append(']');
                break;
            case ComponentFieldKind.EntityGuid:
                sb.Append('"').Append(val.EntityGuidValue.ToString().ToLowerInvariant()).Append('"');
                break;
            case ComponentFieldKind.AssetGuid:
                sb.Append('"').Append(val.AssetGuidValue.ToString().ToLowerInvariant()).Append('"');
                break;
        }
    }

    private static void AppendFloat3(StringBuilder sb, Vector3 v)
    {
        sb.Append(FormatFloat32(v.X)).Append(", ").Append(FormatFloat32(v.Y)).Append(", ").Append(FormatFloat32(v.Z));
    }

    private static string FormatFloat32(float v) => (v == 0.0f ? 0.0f : v).ToString("G", CultureInfo.InvariantCulture);
    private static string FormatFloat64(double v) => (v == 0.0 ? 0.0 : v).ToString("G", CultureInfo.InvariantCulture);

    private static Vector3 ReadVec3(JsonElement el) => new(el[0].GetSingle(), el[1].GetSingle(), el[2].GetSingle());

    private static string EscapeJsonString(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string EscapePointer(string token) => token.Replace("~", "~0").Replace("/", "~1");

    private static SceneComponentDiagnostic Diag(string code, string path, string? scene, string? entity, string? component, string? pointer, string message) =>
        new(code, "error", path, scene, entity, component, pointer, message);

    public static void SortDiagnostics(List<SceneComponentDiagnostic> diags)
    {
        diags.Sort(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.Path, b.Path);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Pointer ?? "", b.Pointer ?? "");
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Code, b.Code);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Entity ?? "", b.Entity ?? "");
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Component ?? "", b.Component ?? "");
            return c != 0 ? c : string.CompareOrdinal(a.Message, b.Message);
        });
    }
}
