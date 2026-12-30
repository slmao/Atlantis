using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-managed hierarchy transform composition, shear/scale validation & parent-local conversion (Spec 0350 R2 / ADR 0384 D3).
public static class Physics3DTransformMath
{
    public const string CodeDynamicUnderDynamic = "PHYS201";
    public const string CodeConcaveNonStatic = "PHYS202";
    public const string CodeShearedTransform = "PHYS203";
    public const string CodeInvalidScale = "PHYS204";
    public const string CodeNonUniformScale = "PHYS205";
    public const string CodeCookedShapeError = "PHYS206";
    public const string CodeCharacterWithRigidbody = "PHYS301";
    public const string CodeInvalidCharacterController = "PHYS302";
    public const string CodeInvalidJointBodyPairing = "PHYS401";
    public const string CodeInvalidJointParameters = "PHYS402";
    public const string CodeInvalidVehicleChassis = "PHYS501";
    public const string CodeInvalidVehicleWheel = "PHYS502";

    private const float MinScale = 1e-4f;
    private const float ShearTolerance = 1e-3f;
    private const float UniformScaleTolerance = 1e-4f;

    public static Matrix4x4 BuildLocalMatrix(in TransformData transform)
    {
        Quaternion q = Physics3DMath.Adr0050EulerToQuaternion(transform.EulerAnglesRadians);
        return Matrix4x4.CreateScale(transform.Scale)
               * Matrix4x4.CreateFromQuaternion(q)
               * Matrix4x4.CreateTranslation(transform.Position);
    }

    public static bool TryDecomposeWorldMatrix(
        in Matrix4x4 world,
        out Vector3 position,
        out Quaternion rotation,
        out Vector3 scale,
        out string? errorCode,
        out string? errorMessage)
    {
        position = default;
        rotation = Quaternion.Identity;
        scale = Vector3.One;
        errorCode = null;
        errorMessage = null;

        if (!IsFiniteMatrix(in world))
        {
            errorCode = CodeInvalidScale;
            errorMessage = "World transform contains non-finite values.";
            return false;
        }

        // Row-vector basis rows (M11..M13, M21..M23, M31..M33) match C++ column-major columns 0..2.
        var c0 = new Vector3(world.M11, world.M12, world.M13);
        var c1 = new Vector3(world.M21, world.M22, world.M23);
        var c2 = new Vector3(world.M31, world.M32, world.M33);
        position = new Vector3(world.M41, world.M42, world.M43);

        float sx = c0.Length();
        float sy = c1.Length();
        float sz = c2.Length();
        if (!float.IsFinite(sx) || !float.IsFinite(sy) || !float.IsFinite(sz) ||
            sx < MinScale || sy < MinScale || sz < MinScale)
        {
            errorCode = CodeInvalidScale;
            errorMessage = $"World transform has zero or degenerate scale ({sx:G4}, {sy:G4}, {sz:G4}).";
            return false;
        }

        float det = Vector3.Dot(Vector3.Cross(c0, c1), c2);
        if (!float.IsFinite(det) || det <= 0.0f)
        {
            errorCode = CodeInvalidScale;
            errorMessage = "World transform has negative or reflected scale (determinant <= 0).";
            return false;
        }

        Vector3 u0 = c0 / sx;
        Vector3 u1 = c1 / sy;
        Vector3 u2 = c2 / sz;
        float d01 = MathF.Abs(Vector3.Dot(u0, u1));
        float d02 = MathF.Abs(Vector3.Dot(u0, u2));
        float d12 = MathF.Abs(Vector3.Dot(u1, u2));
        if (d01 > ShearTolerance || d02 > ShearTolerance || d12 > ShearTolerance)
        {
            errorCode = CodeShearedTransform;
            errorMessage = $"World transform is sheared (max axis dot={MathF.Max(d01, MathF.Max(d02, d12)):F4}); remove non-uniform parent scale under rotation.";
            return false;
        }

        var rotMat = new Matrix4x4(
            u0.X, u0.Y, u0.Z, 0.0f,
            u1.X, u1.Y, u1.Z, 0.0f,
            u2.X, u2.Y, u2.Z, 0.0f,
            0.0f, 0.0f, 0.0f, 1.0f);
        rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(rotMat));
        scale = new Vector3(sx, sy, sz);
        return true;
    }

    public static bool IsUniformScale(Vector3 scale)
    {
        float maxS = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z));
        float tol = UniformScaleTolerance * MathF.Max(1.0f, maxS);
        return MathF.Abs(scale.X - scale.Y) <= tol && MathF.Abs(scale.X - scale.Z) <= tol;
    }

    public static bool TryWorldPoseToParentLocal(
        Vector3 worldPos,
        Quaternion worldRot,
        in Matrix4x4 parentWorld,
        Vector3 authoredLocalScale,
        out TransformData localTransform)
    {
        if (!Matrix4x4.Invert(parentWorld, out Matrix4x4 invParent) ||
            !TryDecomposeWorldMatrix(in parentWorld, out _, out Quaternion parentRot, out _, out _, out _))
        {
            localTransform = new TransformData(worldPos, Physics3DMath.QuaternionToAdr0050Euler(worldRot), authoredLocalScale);
            return false;
        }

        Vector3 localPos = Vector3.Transform(worldPos, invParent);
        Quaternion localRot = Quaternion.Normalize(Quaternion.Inverse(parentRot) * worldRot);
        localTransform = new TransformData(localPos, Physics3DMath.QuaternionToAdr0050Euler(localRot), authoredLocalScale);
        return true;
    }

    private static bool IsFiniteMatrix(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}

public sealed record Physics3DShapeManifestEntry(
    string Key,
    AssetGuid SourceAsset,
    string ShapeKind,
    string BlobPath,
    string SourceSha256,
    string ConfigSha256,
    bool IsDynamicCompatible);

// Loader for cooked/physics_shapes_manifest.json (atlantis.physics_shapes_manifest/1, Spec 0350 R3).
public sealed class Physics3DShapeManifest
{
    public const string SchemaId = "atlantis.physics_shapes_manifest/1";

    private readonly Dictionary<string, Physics3DShapeManifestEntry> _byKey;

    private Physics3DShapeManifest(
        string joltFingerprint,
        string baseDirectory,
        Dictionary<string, Physics3DShapeManifestEntry> byKey)
    {
        JoltFingerprint = joltFingerprint;
        BaseDirectory = baseDirectory;
        _byKey = byKey;
    }

    public string JoltFingerprint { get; }
    public string BaseDirectory { get; }
    public int EntryCount => _byKey.Count;

    public bool TryGetEntry(string lookupKey, out Physics3DShapeManifestEntry entry) =>
        _byKey.TryGetValue(lookupKey, out entry!);

    public bool TryResolveBlobFullPath(Physics3DShapeManifestEntry entry, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(entry.BlobPath) || Path.IsPathRooted(entry.BlobPath)) return false;
        string normalized = entry.BlobPath.Replace('\\', '/');
        if (normalized.Contains("..", StringComparison.Ordinal)) return false;
        fullPath = Path.GetFullPath(Path.Combine(BaseDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));
        string fullBase = Path.GetFullPath(BaseDirectory);
        if (!fullBase.EndsWith(Path.DirectorySeparatorChar)) fullBase += Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullBase, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // Matches C++ physics_cook_command.cpp buildMeshLookupKey byte-for-byte.
    public static string BuildMeshLookupKey(in MeshCollider3D collider) =>
        $"mesh:{collider.SourceMeshAsset.ToString().ToLowerInvariant()}:mode={collider.ShapeMode}:err={FmtF4(collider.ConvexHullMaxError)}:simp={FmtF4(collider.SimplifyTargetRatio)}";

    // Matches C++ physics_cook_command.cpp buildHeightFieldLookupKey byte-for-byte.
    public static string BuildHeightFieldLookupKey(in HeightFieldCollider3D collider) =>
        $"hf:{collider.HeightMapAsset.ToString().ToLowerInvariant()}:sx={FmtF4(collider.Scale.X)}:sy={FmtF4(collider.Scale.Y)}:sz={FmtF4(collider.Scale.Z)}:n={collider.SampleCount.ToString(CultureInfo.InvariantCulture)}:b={collider.BlockSize.ToString(CultureInfo.InvariantCulture)}";

    public static Physics3DShapeManifest Load(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
            throw new FileNotFoundException($"Physics shapes manifest not found: '{manifestPath}'.");
        string fullPath = Path.GetFullPath(manifestPath);
        string baseDir = Path.GetDirectoryName(fullPath) ?? ".";
        return Parse(File.ReadAllText(fullPath, Encoding.UTF8), baseDir);
    }

    public static Physics3DShapeManifest Parse(string jsonText, string baseDirectory)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false,
        });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Physics shapes manifest root must be an object.");
        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != SchemaId)
            throw new FormatException($"Expected physics shapes manifest schema '{SchemaId}'.");
        string fp = root.GetProperty("joltFingerprint").GetString() ?? throw new FormatException("Missing joltFingerprint.");
        var byKey = new Dictionary<string, Physics3DShapeManifestEntry>(StringComparer.Ordinal);
        foreach (JsonElement item in root.GetProperty("entries").EnumerateArray())
        {
            string key = item.GetProperty("key").GetString() ?? throw new FormatException("Missing shape entry key.");
            AssetGuid src = AssetGuid.Parse(item.GetProperty("sourceAsset").GetString()!);
            string kind = item.GetProperty("shapeKind").GetString() ?? string.Empty;
            string blobPath = item.GetProperty("blobPath").GetString() ?? string.Empty;
            string srcSha = item.GetProperty("sourceSha256").GetString() ?? string.Empty;
            string cfgSha = item.GetProperty("configSha256").GetString() ?? string.Empty;
            bool dynCompat = item.TryGetProperty("isDynamicCompatible", out JsonElement dc) && dc.GetBoolean();
            byKey[key] = new Physics3DShapeManifestEntry(key, src, kind, blobPath, srcSha, cfgSha, dynCompat);
        }
        return new Physics3DShapeManifest(fp, baseDirectory, byKey);
    }

    private static string FmtF4(float v)
    {
        if (MathF.Abs(v) < 0.00005f) v = 0.0f;
        return v.ToString("F4", CultureInfo.InvariantCulture);
    }
}

// Transactional scene-component synchronization, compound folding & validation (Spec 0350 R2 / ADR 0384 D1-D3).
internal static class Physics3DSceneSync
{
    private readonly record struct ColliderRecord(
        EntityGuid Entity,
        string ComponentName,
        Physics3DShapeKind Kind,
        Vector3 LocalCenter,
        Vector3 ShapeParams,
        uint LayerBits,
        uint CollisionMask,
        uint TagId,
        uint ColliderId,
        bool IsTrigger,
        bool Enabled,
        string? LookupKey,
        bool IsConcave);

    internal readonly record struct PreparedBodyPlan(
        EntityGuid Entity,
        Body3DCreateDesc Desc,
        Vector3 AuthoredLocalScale);

    internal readonly record struct PreparedCharacterPlan(
        EntityGuid Entity,
        Character3DCreateDesc Desc,
        Vector3 AuthoredLocalScale);

    internal readonly record struct PreparedJointPlan(
        EntityGuid OwnerEntity,
        EntityGuid ConnectedEntity,
        Joint3DCreateDesc Desc,
        Joint3DControl? InitialControl);

    internal readonly record struct PreparedVehiclePlan(
        EntityGuid ChassisEntity,
        Vehicle3DCreateDesc Desc);

    internal static bool HasAnyPhysics3DComponents(ComponentStore components) =>
        components.Count<Rigidbody3D>() > 0 ||
        components.Count<BoxCollider3D>() > 0 ||
        components.Count<SphereCollider3D>() > 0 ||
        components.Count<CapsuleCollider3D>() > 0 ||
        components.Count<MeshCollider3D>() > 0 ||
        components.Count<HeightFieldCollider3D>() > 0 ||
        components.Count<CharacterController3D>() > 0 ||
        components.Count<FixedJoint3D>() > 0 ||
        components.Count<HingeJoint3D>() > 0 ||
        components.Count<DistanceJoint3D>() > 0 ||
        components.Count<VehicleChassis3D>() > 0 ||
        components.Count<VehicleWheel3D>() > 0;

    internal static Physics3DSceneSyncResult SyncIntoHost(
        Physics3DHost host,
        IWorldView world,
        ComponentStore components,
        string? shapesManifestPath)
    {
        var diagnostics = new List<Physics3DSceneDiagnostic>();
        var createdShapes = new List<Physics3DShapeHandle>();
        var plans = new List<PreparedBodyPlan>();
        var characterPlans = new List<PreparedCharacterPlan>();
        var jointPlans = new List<PreparedJointPlan>();
        var vehiclePlans = new List<PreparedVehiclePlan>();

        bool ok = PrepareSceneBodies(
            world,
            components,
            shapesManifestPath,
            tryLoadShape: (ReadOnlySpan<byte> blob, out Physics3DShapeHandle h, out string? err) =>
            {
                if (host.TryCreateShapeFromBlob(blob, out h, out err))
                {
                    createdShapes.Add(h);
                    return true;
                }
                return false;
            },
            tryCookCompound: host.TryCookCompoundShape,
            plans,
            characterPlans,
            jointPlans,
            vehiclePlans,
            diagnostics);

        if (!ok || diagnostics.Count > 0)
        {
            // Rollback any shapes loaded during the failed prepare; keep prior synced bodies intact.
            for (int i = 0; i < createdShapes.Count; ++i)
            {
                try { host.DestroyShape(createdShapes[i]); } catch { }
            }
            return new Physics3DSceneSyncResult(false, diagnostics, 0, 0);
        }

        return host.CommitSyncedScene(plans, createdShapes, characterPlans, jointPlans, vehiclePlans);
    }

    // Validates a target transition scene BEFORE committing native LoadScene / swapping worlds (Spec 0350 R2 / Spec 0354 R3 / Spec 0356 R3 / Spec 0359 R3).
    internal static IReadOnlyList<Physics3DSceneDiagnostic> ValidateTransitionScene(
        Native.NativePhysicsBridge preparedBridge,
        SceneComponentsManifestScene manifestScene,
        ComponentStore preparedStore,
        string? shapesManifestPath)
    {
        var diagnostics = new List<Physics3DSceneDiagnostic>();
        if (!HasAnyPhysics3DComponents(preparedStore)) return diagnostics;

        var previewWorld = new ManifestPreviewWorldView(manifestScene);
        var tempNativeShapes = new List<Native.NativePhysicsShapeHandle>();
        var plans = new List<PreparedBodyPlan>();
        var characterPlans = new List<PreparedCharacterPlan>();
        var jointPlans = new List<PreparedJointPlan>();
        var vehiclePlans = new List<PreparedVehiclePlan>();
        try
        {
            _ = PrepareSceneBodies(
                previewWorld,
                preparedStore,
                shapesManifestPath,
                tryLoadShape: (ReadOnlySpan<byte> blob, out Physics3DShapeHandle h, out string? err) =>
                {
                    if (preparedBridge.TryCreateShapeFromBlob(blob, out Native.NativePhysicsShapeHandle nh, out err))
                    {
                        tempNativeShapes.Add(nh);
                        h = new Physics3DShapeHandle(nh.WorldId, nh.Slot, nh.Generation);
                        return true;
                    }
                    h = default;
                    return false;
                },
                tryCookCompound: Native.NativePhysicsBridge.TryCookCompoundShape,
                plans,
                characterPlans,
                jointPlans,
                vehiclePlans,
                diagnostics);
        }
        finally
        {
            for (int i = 0; i < tempNativeShapes.Count; ++i)
            {
                try { preparedBridge.DestroyShape(tempNativeShapes[i]); } catch { }
            }
        }
        return diagnostics;
    }

    private delegate bool LoadShapeFn(ReadOnlySpan<byte> blob, out Physics3DShapeHandle handle, out string? error);
    private delegate bool CookCompoundFn(ReadOnlySpan<Physics3DSubShapeDesc> children, out byte[] blob, out string? error);

    private static bool PrepareSceneBodies(
        IWorldView world,
        ComponentStore components,
        string? shapesManifestPath,
        LoadShapeFn tryLoadShape,
        CookCompoundFn tryCookCompound,
        List<PreparedBodyPlan> outPlans,
        List<PreparedCharacterPlan> outCharacterPlans,
        List<PreparedJointPlan> outJointPlans,
        List<PreparedVehiclePlan> outVehiclePlans,
        List<Physics3DSceneDiagnostic> diagnostics)
    {
        var rigidbodies = new Dictionary<EntityGuid, Rigidbody3D>();
        var materials = new Dictionary<EntityGuid, PhysicsMaterial3D>();
        var characters = new Dictionary<EntityGuid, CharacterController3D>();
        var fixedJoints = new Dictionary<EntityGuid, FixedJoint3D>();
        var hingeJoints = new Dictionary<EntityGuid, HingeJoint3D>();
        var distanceJoints = new Dictionary<EntityGuid, DistanceJoint3D>();
        var vehicleChassis = new Dictionary<EntityGuid, VehicleChassis3D>();
        var vehicleWheels = new Dictionary<EntityGuid, VehicleWheel3D>();
        var collidersByEntity = new Dictionary<EntityGuid, List<ColliderRecord>>();
        var allEntities = new HashSet<EntityGuid>();

        components.ForEach((EntityGuid e, ref PhysicsMaterial3D m) => materials[e] = m);
        components.ForEach((EntityGuid e, ref Rigidbody3D rb) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            rigidbodies[e] = rb;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref CharacterController3D cc) =>
        {
            if ((cc.Flags & (uint)CharacterController3DFlags.Enabled) == 0u || !world.Exists(e) || !world.IsActive(e)) return;
            characters[e] = cc;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref FixedJoint3D fj) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            fixedJoints[e] = fj;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref HingeJoint3D hj) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            hingeJoints[e] = hj;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref DistanceJoint3D dj) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            distanceJoints[e] = dj;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref VehicleChassis3D vc) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            vehicleChassis[e] = vc;
            allEntities.Add(e);
        });
        components.ForEach((EntityGuid e, ref VehicleWheel3D vw) =>
        {
            if (!world.Exists(e) || !world.IsActive(e)) return;
            if ((vw.Flags & (byte)VehicleWheel3DFlags.Enabled) == 0) return;
            vehicleWheels[e] = vw;
            allEntities.Add(e);
        });

        void AddCollider(ColliderRecord rec)
        {
            if (!rec.Enabled || !world.Exists(rec.Entity) || !world.IsActive(rec.Entity)) return;
            allEntities.Add(rec.Entity);
            if (!collidersByEntity.TryGetValue(rec.Entity, out List<ColliderRecord>? list))
            {
                list = new List<ColliderRecord>(2);
                collidersByEntity[rec.Entity] = list;
            }
            list.Add(rec);
        }

        components.ForEach((EntityGuid e, ref BoxCollider3D c) => AddCollider(new ColliderRecord(
            e, BuiltInComponents.BoxCollider3DTypeName, Physics3DShapeKind.Box, c.LocalCenter, c.HalfExtents,
            c.LayerBits, c.CollisionMask, c.TagId, c.ColliderId, c.IsTrigger != 0, c.Enabled != 0, null, false)));
        components.ForEach((EntityGuid e, ref SphereCollider3D c) => AddCollider(new ColliderRecord(
            e, BuiltInComponents.SphereCollider3DTypeName, Physics3DShapeKind.Sphere, c.LocalCenter, new Vector3(c.Radius, 0.0f, 0.0f),
            c.LayerBits, c.CollisionMask, c.TagId, c.ColliderId, c.IsTrigger != 0, c.Enabled != 0, null, false)));
        components.ForEach((EntityGuid e, ref CapsuleCollider3D c) => AddCollider(new ColliderRecord(
            e, BuiltInComponents.CapsuleCollider3DTypeName, Physics3DShapeKind.Capsule, c.LocalCenter, new Vector3(c.Radius, c.HalfHeight, 0.0f),
            c.LayerBits, c.CollisionMask, c.TagId, c.ColliderId, c.IsTrigger != 0, c.Enabled != 0, null, false)));
        components.ForEach((EntityGuid e, ref MeshCollider3D c) =>
        {
            bool isConvex = c.ShapeMode == (byte)MeshColliderShapeMode.ConvexHull;
            AddCollider(new ColliderRecord(
                e, BuiltInComponents.MeshCollider3DTypeName,
                isConvex ? Physics3DShapeKind.ConvexHull : Physics3DShapeKind.TriangleMesh,
                c.LocalCenter, Vector3.Zero, c.LayerBits, c.CollisionMask, c.TagId, c.ColliderId,
                c.IsTrigger != 0, c.Enabled != 0, Physics3DShapeManifest.BuildMeshLookupKey(in c), !isConvex));
        });
        components.ForEach((EntityGuid e, ref HeightFieldCollider3D c) => AddCollider(new ColliderRecord(
            e, BuiltInComponents.HeightFieldCollider3DTypeName, Physics3DShapeKind.HeightField,
            c.LocalCenter, c.Scale, c.LayerBits, c.CollisionMask, c.TagId, c.ColliderId,
            false, c.Enabled != 0, Physics3DShapeManifest.BuildHeightFieldLookupKey(in c), true)));

        if (allEntities.Count == 0) return true;

        var sortedEntities = new List<EntityGuid>(allEntities);
        sortedEntities.Sort(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));

        // 1. Validate Dynamic-under-Dynamic hierarchy rule (PHYS201).
        for (int i = 0; i < sortedEntities.Count; ++i)
        {
            EntityGuid e = sortedEntities[i];
            if (!rigidbodies.TryGetValue(e, out Rigidbody3D rb) || (Physics3DMotionType)rb.MotionType != Physics3DMotionType.Dynamic)
                continue;

            EntityGuid cursor = e;
            for (int depth = 0; depth < 64 && world.TryGetParent(cursor, out EntityGuid parent) && !parent.IsNil; ++depth)
            {
                if (rigidbodies.TryGetValue(parent, out Rigidbody3D parentRb) &&
                    (Physics3DMotionType)parentRb.MotionType == Physics3DMotionType.Dynamic)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeDynamicUnderDynamic, e, BuiltInComponents.Rigidbody3DTypeName,
                        $"Dynamic Rigidbody3D entity '{e}' cannot be nested under Dynamic ancestor '{parent}'."));
                    break;
                }
                cursor = parent;
            }
        }

        // 2. Group colliders under their owning body entity (own Rigidbody3D, nearest ancestor Rigidbody3D, or self Static).
        var bodyGroups = new Dictionary<EntityGuid, List<ColliderRecord>>();
        for (int i = 0; i < sortedEntities.Count; ++i)
        {
            EntityGuid e = sortedEntities[i];
            if (!collidersByEntity.TryGetValue(e, out List<ColliderRecord>? cols)) continue;

            EntityGuid owner = e;
            if (!rigidbodies.ContainsKey(e))
            {
                EntityGuid cursor = e;
                for (int depth = 0; depth < 64 && world.TryGetParent(cursor, out EntityGuid parent) && !parent.IsNil; ++depth)
                {
                    if (rigidbodies.ContainsKey(parent))
                    {
                        owner = parent;
                        break;
                    }
                    cursor = parent;
                }
            }
            if (!bodyGroups.TryGetValue(owner, out List<ColliderRecord>? group))
            {
                group = new List<ColliderRecord>(cols.Count);
                bodyGroups[owner] = group;
            }
            group.AddRange(cols);
        }

        // 3. Load physics_shapes_manifest.json lazily only if any MeshCollider3D or HeightFieldCollider3D exists.
        bool needsShapeManifest = false;
        foreach (List<ColliderRecord> g in bodyGroups.Values)
        {
            for (int i = 0; i < g.Count; ++i)
            {
                if (g[i].LookupKey is not null) { needsShapeManifest = true; break; }
            }
            if (needsShapeManifest) break;
        }

        Physics3DShapeManifest? shapeManifest = null;
        string? manifestLoadError = null;
        if (needsShapeManifest)
        {
            if (string.IsNullOrWhiteSpace(shapesManifestPath) || !File.Exists(shapesManifestPath))
            {
                manifestLoadError = $"Missing cooked physics shapes manifest '{shapesManifestPath ?? "(unspecified)"}'; run 'atlantis_project build' or 'atlantis_asset_cooker --kind=cook-physics'.";
            }
            else
            {
                try { shapeManifest = Physics3DShapeManifest.Load(shapesManifestPath); }
                catch (Exception ex) { manifestLoadError = $"Failed to parse physics shapes manifest '{shapesManifestPath}': {ex.Message}"; }
            }
        }

        var blobBytesCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var loadedShapeCache = new Dictionary<string, Physics3DShapeHandle>(StringComparer.Ordinal);

        bool TryResolveBlobBytes(in ColliderRecord rec, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            string key = rec.LookupKey!;
            if (blobBytesCache.TryGetValue(key, out byte[]? cached))
            {
                bytes = cached;
                return true;
            }
            if (shapeManifest is null)
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCookedShapeError, rec.Entity, rec.ComponentName,
                    manifestLoadError ?? "Physics shapes manifest unavailable."));
                return false;
            }
            if (!shapeManifest.TryGetEntry(key, out Physics3DShapeManifestEntry entry))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCookedShapeError, rec.Entity, rec.ComponentName,
                    $"Cooked physics shape entry '{key}' is missing from physics_shapes_manifest.json; re-cook shapes."));
                return false;
            }
            if (!shapeManifest.TryResolveBlobFullPath(entry, out string fullBlobPath) || !File.Exists(fullBlobPath))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCookedShapeError, rec.Entity, rec.ComponentName,
                    $"Cooked .aphysshape file '{entry.BlobPath}' not found on disk; re-cook shapes."));
                return false;
            }
            byte[] raw = File.ReadAllBytes(fullBlobPath);
            blobBytesCache[key] = raw;
            bytes = raw;
            return true;
        }

        var sortedOwners = new List<EntityGuid>(bodyGroups.Keys);
        sortedOwners.Sort(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));

        // 4. Validate transforms, scale, concavity, and construct body plans deterministically.
        for (int oi = 0; oi < sortedOwners.Count; ++oi)
        {
            EntityGuid owner = sortedOwners[oi];
            List<ColliderRecord> cols = bodyGroups[owner];
            if (cols.Count == 0) continue;

            bool hasRb = rigidbodies.TryGetValue(owner, out Rigidbody3D rb);
            Physics3DMotionType motionType = hasRb ? (Physics3DMotionType)rb.MotionType : Physics3DMotionType.Static;
            PhysicsMaterial3D? staticMat = materials.TryGetValue(owner, out PhysicsMaterial3D matOverride) ? matOverride : null;

            string? ownerErrCode = null;
            string? ownerErrMsg = null;
            if (!world.TryGetWorldMatrix(owner, out Matrix4x4 ownerWorld) ||
                !Physics3DTransformMath.TryDecomposeWorldMatrix(
                    in ownerWorld, out Vector3 ownerPos, out Quaternion ownerRot, out Vector3 ownerScale,
                    out ownerErrCode, out ownerErrMsg))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    ownerErrCode ?? Physics3DTransformMath.CodeInvalidScale, owner, cols[0].ComponentName,
                    ownerErrMsg ?? $"Failed to evaluate world transform for entity '{owner}'."));
                continue;
            }

            Vector3 ownerLocalScale = world.GetTransform(owner).Scale;
            EntityRef ownerRef = world.GetRef(owner);

            // Validate every collider's world transform, uniform-scale constraint, and concavity rule.
            var decomposedColliders = new (ColliderRecord Rec, Vector3 Pos, Quaternion Rot, Vector3 Scale)[cols.Count];
            bool groupValid = true;
            for (int ci = 0; ci < cols.Count; ++ci)
            {
                ColliderRecord rec = cols[ci];
                Vector3 cPos = ownerPos;
                Quaternion cRot = ownerRot;
                Vector3 cScale = ownerScale;
                if (rec.Entity != owner)
                {
                    string? childErrCode = null;
                    string? childErrMsg = null;
                    if (!world.TryGetWorldMatrix(rec.Entity, out Matrix4x4 childWorld) ||
                        !Physics3DTransformMath.TryDecomposeWorldMatrix(
                            in childWorld, out cPos, out cRot, out cScale,
                            out childErrCode, out childErrMsg))
                    {
                        diagnostics.Add(new Physics3DSceneDiagnostic(
                            childErrCode ?? Physics3DTransformMath.CodeInvalidScale, rec.Entity, rec.ComponentName,
                            childErrMsg ?? $"Failed to evaluate world transform for child collider '{rec.Entity}'."));
                        groupValid = false;
                        continue;
                    }
                }

                if ((rec.Kind == Physics3DShapeKind.Sphere || rec.Kind == Physics3DShapeKind.Capsule) &&
                    !Physics3DTransformMath.IsUniformScale(cScale))
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeNonUniformScale, rec.Entity, rec.ComponentName,
                        $"{rec.Kind} collider requires positive uniform world scale (got {cScale.X:F4}, {cScale.Y:F4}, {cScale.Z:F4})."));
                    groupValid = false;
                    continue;
                }

                if (rec.IsConcave && motionType != Physics3DMotionType.Static)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeConcaveNonStatic, rec.Entity, rec.ComponentName,
                        $"{rec.ComponentName} ({rec.Kind}) is concave and requires a Static body (got MotionType={motionType})."));
                    groupValid = false;
                    continue;
                }

                decomposedColliders[ci] = (rec, cPos, cRot, cScale);
            }

            if (!groupValid) continue;

            // Single collider directly on owner entity -> instantiate single-shape body with LocalCenter + Scale.
            if (cols.Count == 1 && decomposedColliders[0].Rec.Entity == owner)
            {
                var (rec, _, _, _) = decomposedColliders[0];
                Physics3DShapeHandle shapeHandle = default;
                if (rec.LookupKey is not null)
                {
                    if (!loadedShapeCache.TryGetValue(rec.LookupKey, out shapeHandle))
                    {
                        if (!TryResolveBlobBytes(in rec, out byte[] blobBytes)) continue;
                        if (!tryLoadShape(blobBytes, out shapeHandle, out string? loadErr))
                        {
                            diagnostics.Add(new Physics3DSceneDiagnostic(
                                Physics3DTransformMath.CodeCookedShapeError, rec.Entity, rec.ComponentName,
                                $"Cooked shape '{rec.LookupKey}' failed validation/load: {loadErr}"));
                            continue;
                        }
                        loadedShapeCache[rec.LookupKey] = shapeHandle;
                    }
                }

                var desc = new Body3DCreateDesc
                {
                    Entity = ownerRef,
                    MotionType = motionType,
                    ShapeKind = rec.Kind,
                    MotionQuality = hasRb ? (Physics3DMotionQuality)rb.MotionQuality : Physics3DMotionQuality.Discrete,
                    Position = ownerPos,
                    Rotation = ownerRot,
                    LocalCenter = rec.LocalCenter,
                    ShapeParams = rec.ShapeParams,
                    ShapeHandle = shapeHandle,
                    Scale = ownerScale,
                    Mass = hasRb ? rb.Mass : 0.0f,
                    Material = hasRb ? rb.Material : (staticMat ?? PhysicsMaterial3D.Default),
                    LayerBits = rec.LayerBits == 0u ? PhysicsLayers.World : rec.LayerBits,
                    CollisionMask = rec.CollisionMask,
                    TagId = rec.TagId,
                    ColliderId = rec.ColliderId,
                    IsTrigger = rec.IsTrigger,
                    AllowSleep = !hasRb || rb.AllowSleep != 0,
                    Enabled = true,
                    SyncTransformToWorld = hasRb && rb.SyncTransformToWorld != 0,
                };
                outPlans.Add(new PreparedBodyPlan(owner, desc, ownerLocalScale));
                continue;
            }

            // Multi-collider or child-collider hierarchy -> fold into a single StaticCompound shape.
            var subShapes = new Physics3DSubShapeDesc[cols.Count];
            Quaternion invOwnerRot = Quaternion.Inverse(ownerRot);
            uint combinedLayers = 0u;
            uint combinedMask = 0u;
            bool allTriggers = true;
            uint firstTagId = cols[0].TagId;
            uint firstColliderId = cols[0].ColliderId;
            bool subOk = true;

            for (int ci = 0; ci < cols.Count; ++ci)
            {
                var (rec, cPos, cRot, cScale) = decomposedColliders[ci];
                byte[]? subBlob = null;
                if (rec.LookupKey is not null)
                {
                    if (!TryResolveBlobBytes(in rec, out subBlob))
                    {
                        subOk = false;
                        continue;
                    }
                }

                // Author LocalCenter in the child entity's local space (scaled by child world scale).
                Vector3 childWorldCenter = cPos + Vector3.Transform(rec.LocalCenter * cScale, cRot);
                Vector3 relPos = Vector3.Transform(childWorldCenter - ownerPos, invOwnerRot);
                Quaternion relRot = Quaternion.Normalize(invOwnerRot * cRot);

                subShapes[ci] = new Physics3DSubShapeDesc
                {
                    ShapeKind = rec.Kind,
                    SubColliderId = rec.ColliderId != 0u ? rec.ColliderId : (uint)(ci + 1),
                    LocalPosition = relPos,
                    LocalRotation = relRot,
                    LocalScale = cScale,
                    ShapeParams = rec.ShapeParams,
                    CookedBlob = subBlob,
                };
                combinedLayers |= (rec.LayerBits == 0u ? PhysicsLayers.World : rec.LayerBits);
                combinedMask |= rec.CollisionMask;
                if (!rec.IsTrigger) allTriggers = false;
            }

            if (!subOk) continue;

            if (!tryCookCompound(subShapes, out byte[] compoundBlob, out string? cookErr))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCookedShapeError, owner, cols[0].ComponentName,
                    $"Failed to build StaticCompound shape for entity '{owner}': {cookErr}"));
                continue;
            }
            if (!tryLoadShape(compoundBlob, out Physics3DShapeHandle compoundHandle, out string? compLoadErr))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCookedShapeError, owner, cols[0].ComponentName,
                    $"Failed to instantiate StaticCompound shape for entity '{owner}': {compLoadErr}"));
                continue;
            }

            var compDesc = new Body3DCreateDesc
            {
                Entity = ownerRef,
                MotionType = motionType,
                ShapeKind = Physics3DShapeKind.Compound,
                MotionQuality = hasRb ? (Physics3DMotionQuality)rb.MotionQuality : Physics3DMotionQuality.Discrete,
                Position = ownerPos,
                Rotation = ownerRot,
                LocalCenter = Vector3.Zero,
                ShapeParams = Vector3.Zero,
                ShapeHandle = compoundHandle,
                Scale = Vector3.One,
                Mass = hasRb ? rb.Mass : 0.0f,
                Material = hasRb ? rb.Material : (staticMat ?? PhysicsMaterial3D.Default),
                LayerBits = combinedLayers == 0u ? PhysicsLayers.World : combinedLayers,
                CollisionMask = combinedMask,
                TagId = firstTagId,
                ColliderId = firstColliderId,
                IsTrigger = allTriggers,
                AllowSleep = !hasRb || rb.AllowSleep != 0,
                Enabled = true,
                SyncTransformToWorld = hasRb && rb.SyncTransformToWorld != 0,
            };
            outPlans.Add(new PreparedBodyPlan(owner, compDesc, ownerLocalScale));
        }

        // 5. Validate and prepare CharacterController3D entities (Spec 0354 R3 / PHYS301 / PHYS302).
        for (int i = 0; i < sortedEntities.Count; ++i)
        {
            EntityGuid e = sortedEntities[i];
            if (!characters.TryGetValue(e, out CharacterController3D cc)) continue;

            if (rigidbodies.ContainsKey(e))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeCharacterWithRigidbody, e, BuiltInComponents.CharacterController3DTypeName,
                    $"Entity '{e}' cannot combine CharacterController3D with Rigidbody3D."));
                continue;
            }

            if (!float.IsFinite(cc.Radius) || cc.Radius <= 0.0f ||
                !float.IsFinite(cc.Height) || cc.Height < 2.0f * (cc.Radius + 0.01f) - 1e-5f ||
                !float.IsFinite(cc.Mass) || cc.Mass <= 0.0f ||
                !float.IsFinite(cc.MaxStrength) || cc.MaxStrength < 0.0f ||
                !float.IsFinite(cc.MaxSlopeDegrees) || cc.MaxSlopeDegrees <= 0.0f || cc.MaxSlopeDegrees > 89.0f ||
                !float.IsFinite(cc.MaxStepHeight) || cc.MaxStepHeight < 0.0f ||
                !float.IsFinite(cc.StickToFloorStepDown) || cc.StickToFloorStepDown < 0.0f ||
                !float.IsFinite(cc.AirControl) || cc.AirControl < 0.0f || cc.AirControl > 1.0f ||
                !float.IsFinite(cc.GravityFactor))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeInvalidCharacterController, e, BuiltInComponents.CharacterController3DTypeName,
                    $"CharacterController3D on entity '{e}' has invalid dimensions or limits (Radius={cc.Radius:G4}, Height={cc.Height:G4}, Mass={cc.Mass:G4}, MaxSlopeDegrees={cc.MaxSlopeDegrees:G4})."));
                continue;
            }

            string? xformErr = null;
            if (!world.TryGetWorldMatrix(e, out Matrix4x4 charWorld) ||
                !Physics3DTransformMath.TryDecomposeWorldMatrix(
                    in charWorld, out Vector3 charPos, out Quaternion charRot, out Vector3 charScale,
                    out _, out xformErr))
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeInvalidCharacterController, e, BuiltInComponents.CharacterController3DTypeName,
                    xformErr ?? $"CharacterController3D entity '{e}' has invalid or sheared world transform."));
                continue;
            }

            if (MathF.Abs(charScale.X - 1.0f) > 1e-3f || MathF.Abs(charScale.Y - 1.0f) > 1e-3f || MathF.Abs(charScale.Z - 1.0f) > 1e-3f)
            {
                diagnostics.Add(new Physics3DSceneDiagnostic(
                    Physics3DTransformMath.CodeInvalidCharacterController, e, BuiltInComponents.CharacterController3DTypeName,
                    $"CharacterController3D entity '{e}' requires unit world scale (1,1,1); got ({charScale.X:F4}, {charScale.Y:F4}, {charScale.Z:F4})."));
                continue;
            }

            Character3DCreateDesc charDesc = Character3DCreateDesc.FromComponent(in cc, charPos, charRot, world.GetRef(e));
            outCharacterPlans.Add(new PreparedCharacterPlan(e, charDesc, world.GetTransform(e).Scale));
        }

        // 6. Pass 2: Validate and prepare FixedJoint3D, HingeJoint3D, DistanceJoint3D after all Pass-1 bodies are resolved (Spec 0356 R3 / PHYS401 / PHYS402).
        if (fixedJoints.Count > 0 || hingeJoints.Count > 0 || distanceJoints.Count > 0)
        {
            var bodyPlanByEntity = new Dictionary<EntityGuid, PreparedBodyPlan>(outPlans.Count);
            for (int i = 0; i < outPlans.Count; ++i) bodyPlanByEntity[outPlans[i].Entity] = outPlans[i];

            bool ValidateJointPairing(EntityGuid owner, EntityGuid connected, string compName)
            {
                if (!bodyPlanByEntity.TryGetValue(owner, out PreparedBodyPlan ownerBody))
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidJointBodyPairing, owner, compName,
                        $"{compName} on entity '{owner}' requires a collider/rigidbody on the owner entity."));
                    return false;
                }
                if (!connected.IsNil && connected == owner)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidJointBodyPairing, owner, compName,
                        $"{compName} on entity '{owner}' cannot connect an entity to itself."));
                    return false;
                }
                bool ownerDyn = ownerBody.Desc.MotionType == Physics3DMotionType.Dynamic;
                bool connDyn = false;
                if (!connected.IsNil)
                {
                    if (!bodyPlanByEntity.TryGetValue(connected, out PreparedBodyPlan connBody))
                    {
                        diagnostics.Add(new Physics3DSceneDiagnostic(
                            Physics3DTransformMath.CodeInvalidJointBodyPairing, owner, compName,
                            $"{compName} on entity '{owner}' references ConnectedEntity '{connected}' which has no physics body."));
                        return false;
                    }
                    connDyn = connBody.Desc.MotionType == Physics3DMotionType.Dynamic;
                }
                if (!ownerDyn && !connDyn)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidJointBodyPairing, owner, compName,
                        $"{compName} on entity '{owner}' requires at least one Dynamic rigid body."));
                    return false;
                }
                return true;
            }

            static bool IsFiniteV3(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

            for (int i = 0; i < sortedEntities.Count; ++i)
            {
                EntityGuid e = sortedEntities[i];

                if (fixedJoints.TryGetValue(e, out FixedJoint3D fj))
                {
                    if (ValidateJointPairing(e, fj.ConnectedEntity, BuiltInComponents.FixedJoint3DTypeName))
                    {
                        if (!IsFiniteV3(fj.LocalAnchor) || !IsFiniteV3(fj.ConnectedLocalAnchor) ||
                            !float.IsFinite(fj.BreakForce) || fj.BreakForce < 0.0f ||
                            !float.IsFinite(fj.BreakTorque) || fj.BreakTorque < 0.0f)
                        {
                            diagnostics.Add(new Physics3DSceneDiagnostic(
                                Physics3DTransformMath.CodeInvalidJointParameters, e, BuiltInComponents.FixedJoint3DTypeName,
                                $"FixedJoint3D on entity '{e}' has invalid anchor or negative break threshold."));
                        }
                        else
                        {
                            bool enabled = (fj.Flags & (uint)FixedJoint3DFlags.Enabled) != 0u;
                            bool disableCol = (fj.Flags & (uint)FixedJoint3DFlags.DisableConnectedCollision) != 0u;
                            bool autoDetect = (fj.Flags & (uint)FixedJoint3DFlags.AutoDetectAnchor) != 0u;
                            var space = (fj.Flags & (uint)FixedJoint3DFlags.WorldSpaceAnchors) != 0u
                                ? Physics3DJointSpace.WorldSpace
                                : Physics3DJointSpace.LocalToEntity;
                            var desc = Joint3DCreateDesc.CreateFixed(
                                default, default,
                                anchorA: fj.ConnectedLocalAnchor,
                                anchorB: fj.LocalAnchor,
                                space: space,
                                autoDetectAnchor: autoDetect,
                                breakForce: fj.BreakForce,
                                breakTorque: fj.BreakTorque,
                                tagId: fj.TagId,
                                disableConnectedCollision: disableCol,
                                enabled: enabled);
                            outJointPlans.Add(new PreparedJointPlan(e, fj.ConnectedEntity, desc, null));
                        }
                    }
                }

                if (hingeJoints.TryGetValue(e, out HingeJoint3D hj))
                {
                    if (ValidateJointPairing(e, hj.ConnectedEntity, BuiltInComponents.HingeJoint3DTypeName))
                    {
                        bool useLimits = (hj.Flags & (byte)HingeJoint3DFlags.UseLimits) != 0;
                        float limMinDeg = useLimits ? hj.LimitsMinDegrees : -180.0f;
                        float limMaxDeg = useLimits ? hj.LimitsMaxDegrees : 180.0f;
                        bool paramsValid =
                            IsFiniteV3(hj.LocalAnchor) && IsFiniteV3(hj.LocalAxis) &&
                            IsFiniteV3(hj.ConnectedLocalAnchor) && IsFiniteV3(hj.ConnectedLocalAxis) &&
                            hj.LocalAxis.LengthSquared() > 1e-10f && hj.ConnectedLocalAxis.LengthSquared() > 1e-10f &&
                            float.IsFinite(limMinDeg) && float.IsFinite(limMaxDeg) &&
                            limMinDeg >= -180.001f && limMinDeg <= 0.0f &&
                            limMaxDeg >= 0.0f && limMaxDeg <= 180.001f &&
                            (limMinDeg != limMaxDeg || hj.LimitSpringFrequency > 0.0f) &&
                            float.IsFinite(hj.LimitSpringFrequency) && hj.LimitSpringFrequency >= 0.0f &&
                            float.IsFinite(hj.LimitSpringDamping) && hj.LimitSpringDamping >= 0.0f &&
                            float.IsFinite(hj.MaxFrictionTorque) && hj.MaxFrictionTorque >= 0.0f &&
                            float.IsFinite(hj.MotorTargetVelocity) && float.IsFinite(hj.MotorTargetAngleDegrees) &&
                            float.IsFinite(hj.MotorMaxTorque) && hj.MotorMaxTorque >= 0.0f &&
                            float.IsFinite(hj.BreakForce) && hj.BreakForce >= 0.0f &&
                            float.IsFinite(hj.BreakTorque) && hj.BreakTorque >= 0.0f &&
                            hj.MotorMode <= 3;

                        if (!paramsValid)
                        {
                            diagnostics.Add(new Physics3DSceneDiagnostic(
                                Physics3DTransformMath.CodeInvalidJointParameters, e, BuiltInComponents.HingeJoint3DTypeName,
                                $"HingeJoint3D on entity '{e}' has invalid axis, limits [{limMinDeg:G4}, {limMaxDeg:G4}], motor, or break parameters."));
                        }
                        else
                        {
                            const float degToRad = MathF.PI / 180.0f;
                            bool enabled = (hj.Flags & (byte)HingeJoint3DFlags.Enabled) != 0;
                            bool disableCol = (hj.Flags & (byte)HingeJoint3DFlags.DisableConnectedCollision) != 0;
                            var space = (hj.Flags & (byte)HingeJoint3DFlags.WorldSpaceAnchors) != 0
                                ? Physics3DJointSpace.WorldSpace
                                : Physics3DJointSpace.LocalToEntity;
                            var desc = Joint3DCreateDesc.CreateHinge(
                                default, default,
                                anchorA: hj.ConnectedLocalAnchor,
                                anchorB: hj.LocalAnchor,
                                axisA: hj.ConnectedLocalAxis,
                                axisB: hj.LocalAxis,
                                space: space,
                                limitsMinRadians: limMinDeg * degToRad,
                                limitsMaxRadians: limMaxDeg * degToRad,
                                limitSpringFrequency: hj.LimitSpringFrequency,
                                limitSpringDamping: hj.LimitSpringDamping,
                                maxFrictionTorque: hj.MaxFrictionTorque,
                                motorFrequency: 6.0f,
                                motorDamping: 1.0f,
                                motorMaxTorque: hj.MotorMaxTorque,
                                breakForce: hj.BreakForce,
                                breakTorque: hj.BreakTorque,
                                tagId: hj.TagId,
                                disableConnectedCollision: disableCol,
                                enabled: enabled);
                            Joint3DControl? initCtrl = null;
                            var mode = (Physics3DMotorMode)hj.MotorMode;
                            if (mode == Physics3DMotorMode.Velocity)
                            {
                                initCtrl = Joint3DControl.SetHingeVelocityMotor(hj.MotorTargetVelocity, hj.MotorMaxTorque);
                            }
                            else if (mode == Physics3DMotorMode.Position)
                            {
                                initCtrl = Joint3DControl.SetHingePositionMotor(hj.MotorTargetAngleDegrees * degToRad, hj.MotorMaxTorque);
                            }
                            else if (mode == Physics3DMotorMode.PositionAndVelocity)
                            {
                                initCtrl = new Joint3DControl
                                {
                                    Flags = Physics3DJointControlFlags.SetMotor | Physics3DJointControlFlags.WakeBodies,
                                    MotorTX = Physics3DMotorMode.PositionAndVelocity,
                                    TargetAngularScalar = hj.MotorTargetAngleDegrees * degToRad,
                                    TargetAngularVelocity = new Vector3(hj.MotorTargetVelocity, 0.0f, 0.0f),
                                    MotorMaxTorqueOrForce = hj.MotorMaxTorque,
                                    TargetOrientation = Quaternion.Identity,
                                };
                            }
                            outJointPlans.Add(new PreparedJointPlan(e, hj.ConnectedEntity, desc, initCtrl));
                        }
                    }
                }

                if (distanceJoints.TryGetValue(e, out DistanceJoint3D dj))
                {
                    if (ValidateJointPairing(e, dj.ConnectedEntity, BuiltInComponents.DistanceJoint3DTypeName))
                    {
                        bool autoDist = (dj.Flags & (byte)DistanceJoint3DFlags.AutoDetectDistance) != 0;
                        float minD = autoDist ? -1.0f : dj.MinDistance;
                        float maxD = autoDist ? -1.0f : dj.MaxDistance;
                        bool distRangeOk = (minD < 0.0f && maxD < 0.0f) || (minD >= 0.0f && maxD >= minD);
                        bool paramsValid =
                            IsFiniteV3(dj.LocalAnchor) && IsFiniteV3(dj.ConnectedLocalAnchor) &&
                            float.IsFinite(minD) && float.IsFinite(maxD) && distRangeOk &&
                            float.IsFinite(dj.SpringFrequency) && dj.SpringFrequency >= 0.0f &&
                            float.IsFinite(dj.SpringDamping) && dj.SpringDamping >= 0.0f &&
                            float.IsFinite(dj.BreakForce) && dj.BreakForce >= 0.0f &&
                            dj.SpringMode <= 2;

                        if (!paramsValid)
                        {
                            diagnostics.Add(new Physics3DSceneDiagnostic(
                                Physics3DTransformMath.CodeInvalidJointParameters, e, BuiltInComponents.DistanceJoint3DTypeName,
                                $"DistanceJoint3D on entity '{e}' has invalid range [{minD:G4}, {maxD:G4}], spring, or break parameters."));
                        }
                        else
                        {
                            bool enabled = (dj.Flags & (byte)DistanceJoint3DFlags.Enabled) != 0;
                            bool disableCol = (dj.Flags & (byte)DistanceJoint3DFlags.DisableConnectedCollision) != 0;
                            var space = (dj.Flags & (byte)DistanceJoint3DFlags.WorldSpaceAnchors) != 0
                                ? Physics3DJointSpace.WorldSpace
                                : Physics3DJointSpace.LocalToEntity;
                            var desc = Joint3DCreateDesc.CreateDistance(
                                default, default,
                                anchorA: dj.ConnectedLocalAnchor,
                                anchorB: dj.LocalAnchor,
                                space: space,
                                minDistance: minD,
                                maxDistance: maxD,
                                springMode: (Physics3DSpringMode)dj.SpringMode,
                                springFrequency: dj.SpringFrequency,
                                springDamping: dj.SpringDamping,
                                breakForce: dj.BreakForce,
                                tagId: dj.TagId,
                                disableConnectedCollision: disableCol,
                                enabled: enabled);
                            outJointPlans.Add(new PreparedJointPlan(e, dj.ConnectedEntity, desc, null));
                        }
                    }
                }
            }
        }

        // 7. Pass 2b: Validate and prepare VehicleChassis3D + child VehicleWheel3D hierarchies (Spec 0359 R3 / PHYS501 / PHYS502).
        if (vehicleChassis.Count > 0 || vehicleWheels.Count > 0)
        {
            var bodyPlanByEntity = new Dictionary<EntityGuid, PreparedBodyPlan>(outPlans.Count);
            for (int i = 0; i < outPlans.Count; ++i) bodyPlanByEntity[outPlans[i].Entity] = outPlans[i];

            var wheelsByChassis = new Dictionary<EntityGuid, List<(EntityGuid Entity, VehicleWheel3D Wheel)>>();
            for (int i = 0; i < sortedEntities.Count; ++i)
            {
                EntityGuid we = sortedEntities[i];
                if (!vehicleWheels.TryGetValue(we, out VehicleWheel3D vw)) continue;
                if (!world.TryGetParent(we, out EntityGuid parentGuid) || parentGuid.IsNil || !vehicleChassis.ContainsKey(parentGuid))
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidVehicleWheel, we, BuiltInComponents.VehicleWheel3DTypeName,
                        $"VehicleWheel3D on entity '{we}' must be a direct child of an entity with VehicleChassis3D."));
                    continue;
                }
                if (!wheelsByChassis.TryGetValue(parentGuid, out var list))
                {
                    list = new List<(EntityGuid, VehicleWheel3D)>(4);
                    wheelsByChassis[parentGuid] = list;
                }
                list.Add((we, vw));
            }

            static bool IsFiniteV3(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

            for (int i = 0; i < sortedEntities.Count; ++i)
            {
                EntityGuid ce = sortedEntities[i];
                if (!vehicleChassis.TryGetValue(ce, out VehicleChassis3D vc)) continue;

                if (!bodyPlanByEntity.TryGetValue(ce, out PreparedBodyPlan chassisBody) ||
                    chassisBody.Desc.MotionType != Physics3DMotionType.Dynamic ||
                    chassisBody.Desc.IsTrigger)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidVehicleChassis, ce, BuiltInComponents.VehicleChassis3DTypeName,
                        $"VehicleChassis3D on entity '{ce}' requires a non-trigger Dynamic Rigidbody3D + collider."));
                    continue;
                }

                if (!IsFiniteV3(vc.LocalUp) || !IsFiniteV3(vc.LocalForward) ||
                    vc.LocalUp.LengthSquared() <= 1e-10f || vc.LocalForward.LengthSquared() <= 1e-10f ||
                    Vector3.Cross(Vector3.Normalize(vc.LocalUp), Vector3.Normalize(vc.LocalForward)).LengthSquared() <= 1e-6f ||
                    !float.IsFinite(vc.EngineMaxTorque) || vc.EngineMaxTorque <= 0.0f ||
                    !float.IsFinite(vc.EngineMinRpm) || vc.EngineMinRpm <= 0.0f ||
                    !float.IsFinite(vc.EngineMaxRpm) || vc.EngineMaxRpm <= vc.EngineMinRpm ||
                    !float.IsFinite(vc.EngineInertia) || vc.EngineInertia <= 0.0f ||
                    !float.IsFinite(vc.ShiftDownRpm) || !float.IsFinite(vc.ShiftUpRpm) ||
                    vc.ShiftDownRpm < vc.EngineMinRpm || vc.ShiftUpRpm <= vc.ShiftDownRpm || vc.ShiftUpRpm > vc.EngineMaxRpm ||
                    !float.IsFinite(vc.ClutchStrength) || vc.ClutchStrength <= 0.0f ||
                    !float.IsFinite(vc.DifferentialLimitedSlipRatio) || vc.DifferentialLimitedSlipRatio <= 1.0f ||
                    !float.IsFinite(vc.MaxPitchRollDegrees) || vc.MaxPitchRollDegrees <= 0.0f || vc.MaxPitchRollDegrees > 180.0f ||
                    vc.DriveMode > 2 || vc.CollisionTesterKind > 2 || vc.TransmissionMode > 1)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidVehicleChassis, ce, BuiltInComponents.VehicleChassis3DTypeName,
                        $"VehicleChassis3D on entity '{ce}' has invalid drivetrain, RPM, or basis axis parameters."));
                    continue;
                }

                if (!wheelsByChassis.TryGetValue(ce, out var childWheels) || childWheels.Count == 0 || childWheels.Count > 16)
                {
                    diagnostics.Add(new Physics3DSceneDiagnostic(
                        Physics3DTransformMath.CodeInvalidVehicleChassis, ce, BuiltInComponents.VehicleChassis3DTypeName,
                        $"VehicleChassis3D on entity '{ce}' requires between 1 and 16 enabled child VehicleWheel3D entities."));
                    continue;
                }

                // Deterministic canonical wheel ordering: (AxleIndex, WheelSide, EntityGuid).
                childWheels.Sort(static (a, b) =>
                {
                    int c = a.Wheel.AxleIndex.CompareTo(b.Wheel.AxleIndex);
                    if (c != 0) return c;
                    c = a.Wheel.WheelSide.CompareTo(b.Wheel.WheelSide);
                    return c != 0 ? c : a.Entity.Value.CompareTo(b.Entity.Value);
                });

                bool wheelsValid = true;
                var wheelDescs = new Vehicle3DWheelDesc[childWheels.Count];
                const float degToRad = MathF.PI / 180.0f;
                Vector3 chassisUp = Vector3.Normalize(vc.LocalUp);
                Vector3 chassisFwd = Vector3.Normalize(vc.LocalForward);
                float minWheelRadius = float.MaxValue;

                for (int wi = 0; wi < childWheels.Count; ++wi)
                {
                    (EntityGuid we, VehicleWheel3D w) = childWheels[wi];
                    if (!IsFiniteV3(w.LocalPosition) || !IsFiniteV3(w.SuspensionDirection) ||
                        w.SuspensionDirection.LengthSquared() <= 1e-10f ||
                        !float.IsFinite(w.SuspensionMinLength) || w.SuspensionMinLength < 0.0f ||
                        !float.IsFinite(w.SuspensionMaxLength) || w.SuspensionMaxLength < w.SuspensionMinLength ||
                        !float.IsFinite(w.SuspensionFrequency) || w.SuspensionFrequency <= 0.0f ||
                        !float.IsFinite(w.SuspensionDamping) || w.SuspensionDamping < 0.0f ||
                        !float.IsFinite(w.Radius) || w.Radius <= 0.0f ||
                        !float.IsFinite(w.Width) || w.Width <= 0.0f ||
                        !float.IsFinite(w.MaxSteerDegrees) || w.MaxSteerDegrees < 0.0f || w.MaxSteerDegrees > 85.0f ||
                        !float.IsFinite(w.MaxBrakeTorque) || w.MaxBrakeTorque < 0.0f ||
                        !float.IsFinite(w.MaxHandBrakeTorque) || w.MaxHandBrakeTorque < 0.0f ||
                        !float.IsFinite(w.LongitudinalFriction) || w.LongitudinalFriction <= 0.0f ||
                        !float.IsFinite(w.LateralFriction) || w.LateralFriction <= 0.0f ||
                        w.WheelSide > 1)
                    {
                        diagnostics.Add(new Physics3DSceneDiagnostic(
                            Physics3DTransformMath.CodeInvalidVehicleWheel, we, BuiltInComponents.VehicleWheel3DTypeName,
                            $"VehicleWheel3D on entity '{we}' has invalid suspension, tire, or steering parameters."));
                        wheelsValid = false;
                        continue;
                    }

                    bool steerable = (w.Flags & (byte)VehicleWheel3DFlags.Steerable) != 0;
                    bool handBrake = (w.Flags & (byte)VehicleWheel3DFlags.HandBrake) != 0;
                    bool syncVis = (w.Flags & (byte)VehicleWheel3DFlags.SyncVisualEntity) != 0;
                    minWheelRadius = MathF.Min(minWheelRadius, w.Radius);

                    wheelDescs[wi] = new Vehicle3DWheelDesc
                    {
                        VisualEntity = world.GetRef(we),
                        Position = w.LocalPosition,
                        SuspensionForcePoint = w.LocalPosition,
                        SuspensionDirection = Vector3.Normalize(w.SuspensionDirection),
                        SteeringAxis = chassisUp,
                        WheelUp = chassisUp,
                        WheelForward = chassisFwd,
                        SuspensionMinLength = w.SuspensionMinLength,
                        SuspensionMaxLength = w.SuspensionMaxLength,
                        SuspensionPreloadLength = 0.05f,
                        SuspensionFrequency = w.SuspensionFrequency,
                        SuspensionDamping = w.SuspensionDamping,
                        Radius = w.Radius,
                        Width = w.Width,
                        Inertia = 0.9f,
                        AngularDamping = 0.2f,
                        MaxSteerAngleRadians = steerable ? w.MaxSteerDegrees * degToRad : 0.0f,
                        MaxBrakeTorque = w.MaxBrakeTorque,
                        MaxHandBrakeTorque = handBrake ? w.MaxHandBrakeTorque : 0.0f,
                        LongitudinalFrictionScale = w.LongitudinalFriction,
                        LateralFrictionScale = w.LateralFriction,
                        SyncVisualEntity = syncVis,
                        VisualLocalScale = world.GetTransform(we).Scale,
                    };
                }
                if (!wheelsValid) continue;

                // Auto-wire differentials and anti-roll bars per AxleIndex according to DriveMode and WheelSide.
                var axles = new SortedDictionary<byte, (int Left, int Right, bool LeftDriven, bool RightDriven)>();
                for (int wi = 0; wi < childWheels.Count; ++wi)
                {
                    VehicleWheel3D w = childWheels[wi].Wheel;
                    axles.TryGetValue(w.AxleIndex, out var entry);
                    if (entry.Left == 0 && entry.Right == 0 && !axles.ContainsKey(w.AxleIndex))
                        entry = (-1, -1, false, false);
                    bool flagDriven = (w.Flags & (byte)VehicleWheel3DFlags.Driven) != 0;
                    if (w.WheelSide == 0 && entry.Left < 0) { entry.Left = wi; entry.LeftDriven = flagDriven; }
                    else if (w.WheelSide == 1 && entry.Right < 0) { entry.Right = wi; entry.RightDriven = flagDriven; }
                    axles[w.AxleIndex] = entry;
                }

                var diffs = new List<Vehicle3DDifferentialDesc>(4);
                var arbs = new List<Vehicle3DAntiRollBarDesc>(4);
                var driveMode = (VehicleDriveMode)vc.DriveMode;
                byte minAxle = 255, maxAxle = 0;
                foreach (byte ax in axles.Keys)
                {
                    if (ax < minAxle) minAxle = ax;
                    if (ax > maxAxle) maxAxle = ax;
                }

                foreach (var kv in axles)
                {
                    byte ax = kv.Key;
                    (int left, int right, bool ld, bool rd) = kv.Value;
                    if (left >= 0 && right >= 0 && arbs.Count < 4)
                    {
                        float stiffness = (ax == minAxle) ? vc.AntiRollStiffnessFront : vc.AntiRollStiffnessRear;
                        if (stiffness > 0.0f) arbs.Add(new Vehicle3DAntiRollBarDesc(left, right, stiffness));
                    }
                    bool driveAxle = driveMode switch
                    {
                        VehicleDriveMode.FrontWheelDrive => ax == minAxle,
                        VehicleDriveMode.RearWheelDrive => ax == maxAxle,
                        _ => ld || rd,
                    };
                    if (driveAxle && (left >= 0 || right >= 0) && diffs.Count < 4)
                    {
                        diffs.Add(new Vehicle3DDifferentialDesc(left, right, 3.42f, 0.5f, vc.DifferentialLimitedSlipRatio, 1.0f));
                    }
                }
                if (diffs.Count > 1)
                {
                    float share = 1.0f / diffs.Count;
                    for (int di = 0; di < diffs.Count; ++di)
                        diffs[di] = diffs[di] with { EngineTorqueRatio = share };
                }

                var vDesc = new Vehicle3DCreateDesc
                {
                    ChassisBody = default,
                    Flags = (Physics3DVehicleCreateFlags)(vc.Flags & 0x03u),
                    TagId = vc.TagId,
                    Up = chassisUp,
                    Forward = chassisFwd,
                    MaxPitchRollAngleRadians = vc.MaxPitchRollDegrees * degToRad,
                    CollisionTesterKind = (VehicleCollisionTesterKind)vc.CollisionTesterKind,
                    CollisionTesterRadius = minWheelRadius < float.MaxValue ? minWheelRadius * 0.8f : 0.25f,
                    WheelCollisionMask = vc.WheelCollisionMask == 0u ? PhysicsLayers.World : vc.WheelCollisionMask,
                    EngineMaxTorque = vc.EngineMaxTorque,
                    EngineMinRpm = vc.EngineMinRpm,
                    EngineMaxRpm = vc.EngineMaxRpm,
                    EngineInertia = vc.EngineInertia,
                    EngineAngularDamping = 0.2f,
                    TransmissionMode = (VehicleTransmissionMode)vc.TransmissionMode,
                    ShiftUpRpm = vc.ShiftUpRpm,
                    ShiftDownRpm = vc.ShiftDownRpm,
                    ClutchStrength = vc.ClutchStrength,
                    SwitchTime = 0.2f,
                    DifferentialLimitedSlipRatio = vc.DifferentialLimitedSlipRatio,
                    Differentials = diffs.ToArray(),
                    AntiRollBars = arbs.ToArray(),
                    Wheels = wheelDescs,
                };
                outVehiclePlans.Add(new PreparedVehiclePlan(ce, vDesc));
            }
        }

        return diagnostics.Count == 0;
    }

    private sealed class ManifestPreviewWorldView : IWorldView
    {
        private readonly Dictionary<EntityGuid, (TransformData Transform, EntityGuid? Parent)> _entities;

        public ManifestPreviewWorldView(SceneComponentsManifestScene scene)
        {
            _entities = new Dictionary<EntityGuid, (TransformData, EntityGuid?)>(scene.Entities.Count);
            for (int i = 0; i < scene.Entities.Count; ++i)
            {
                SceneManifestEntityEntry e = scene.Entities[i];
                _entities[e.Guid] = (e.InitialTransform, e.Parent);
            }
        }

        public bool Exists(EntityGuid entity) => _entities.ContainsKey(entity);

        public TransformData GetTransform(EntityGuid entity) =>
            _entities.TryGetValue(entity, out var st) ? st.Transform : TransformData.Identity;

        public void SetTransform(EntityGuid entity, TransformData transform) { }

        public bool TryGetParent(EntityGuid entity, out EntityGuid parent)
        {
            if (_entities.TryGetValue(entity, out var st) && st.Parent is { IsNil: false } p && _entities.ContainsKey(p))
            {
                parent = p;
                return true;
            }
            parent = default;
            return false;
        }
    }
}

// Explicit opt-in legacy migration utility converting BoxCollider / TriggerBox -> BoxCollider3D (Spec 0350 R2 / ADR 0384 D1).
// Never invoked automatically; legacy PhysicsWorld apps remain 100% untouched.
public static class Physics3DMigration
{
    public static int ConvertLegacyColliders(
        ComponentStore components,
        IWorldView world,
        bool removeLegacy = false,
        bool overwriteExisting = false,
        IList<EntityGuid>? convertedEntities = null)
    {
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(world);

        var boxes = new List<(EntityGuid Entity, BoxCollider Collider)>();
        var triggers = new List<(EntityGuid Entity, TriggerBox Trigger)>();
        components.ForEach((EntityGuid e, ref BoxCollider c) => boxes.Add((e, c)));
        components.ForEach((EntityGuid e, ref TriggerBox t) => triggers.Add((e, t)));

        int converted = 0;
        for (int i = 0; i < boxes.Count; ++i)
        {
            (EntityGuid entity, BoxCollider legacy) = boxes[i];
            if (!overwriteExisting && components.Has<BoxCollider3D>(entity)) continue;

            (Vector3 center, Vector3 half) = ResolveLegacyBoxExtents(world, entity, legacy.LocalCenter, legacy.LocalHalfExtents, legacy.InheritScale != 0);
            var migrated = BoxCollider3D.Create(
                halfExtents: half,
                layerBits: legacy.LayerMask == 0u ? PhysicsLayers.World : legacy.LayerMask,
                collisionMask: PhysicsLayers.All,
                isTrigger: false,
                tagId: 0u,
                colliderId: 0u,
                enabled: legacy.Enabled != 0,
                localCenter: center);
            components.Set(entity, in migrated);
            if (removeLegacy) components.Remove<BoxCollider>(entity);
            convertedEntities?.Add(entity);
            converted++;
        }

        for (int i = 0; i < triggers.Count; ++i)
        {
            (EntityGuid entity, TriggerBox legacy) = triggers[i];
            if (!overwriteExisting && components.Has<BoxCollider3D>(entity)) continue;

            (Vector3 center, Vector3 half) = ResolveLegacyBoxExtents(world, entity, legacy.LocalCenter, legacy.LocalHalfExtents, legacy.InheritScale != 0);
            var migrated = BoxCollider3D.Create(
                halfExtents: half,
                layerBits: PhysicsLayers.Trigger,
                collisionMask: legacy.LayerMask == 0u ? PhysicsLayers.All : legacy.LayerMask,
                isTrigger: true,
                tagId: legacy.TagId,
                colliderId: 0u,
                enabled: legacy.Enabled != 0,
                localCenter: center);
            components.Set(entity, in migrated);
            if (removeLegacy) components.Remove<TriggerBox>(entity);
            convertedEntities?.Add(entity);
            converted++;
        }

        return converted;
    }

    private static (Vector3 LocalCenter, Vector3 HalfExtents) ResolveLegacyBoxExtents(
        IWorldView world,
        EntityGuid entity,
        Vector3 localCenter,
        Vector3 localHalfExtents,
        bool inheritScale)
    {
        Vector3 half = Vector3.Max(Vector3.Abs(localHalfExtents), new Vector3(1e-3f));
        Vector3 center = localCenter;
        if (!inheritScale && world.Exists(entity) &&
            world.TryGetWorldMatrix(entity, out Matrix4x4 worldMat) &&
            Physics3DTransformMath.TryDecomposeWorldMatrix(in worldMat, out _, out _, out Vector3 worldScale, out _, out _))
        {
            // Counter-scale local dimensions so the resulting Jolt scaled shape matches unscaled legacy bounds.
            center = new Vector3(center.X / worldScale.X, center.Y / worldScale.Y, center.Z / worldScale.Z);
            half = new Vector3(half.X / worldScale.X, half.Y / worldScale.Y, half.Z / worldScale.Z);
        }
        return (center, half);
    }
}
