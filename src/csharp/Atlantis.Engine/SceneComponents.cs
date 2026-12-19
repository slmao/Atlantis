using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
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
    private SceneComponentFieldValue(ComponentFieldKind kind, long i, ulong u, double d, Vector4 v, EntityGuid e, AssetGuid a)
    {
        Kind = kind;
        IntValue = i;
        UIntValue = u;
        FloatValue = d;
        VectorValue = v;
        EntityGuidValue = e;
        AssetGuidValue = a;
    }

    public ComponentFieldKind Kind { get; }
    public long IntValue { get; }
    public ulong UIntValue { get; }
    public double FloatValue { get; }
    public Vector4 VectorValue { get; }
    public EntityGuid EntityGuidValue { get; }
    public AssetGuid AssetGuidValue { get; }

    public static SceneComponentFieldValue FromInt(ComponentFieldKind kind, long value) => new(kind, value, 0, 0, default, default, default);
    public static SceneComponentFieldValue FromUInt(ComponentFieldKind kind, ulong value) => new(kind, 0, value, 0, default, default, default);
    public static SceneComponentFieldValue FromFloat(ComponentFieldKind kind, double value) => new(kind, 0, 0, value == 0.0 ? 0.0 : value, default, default, default);
    public static SceneComponentFieldValue FromVector(ComponentFieldKind kind, Vector4 value) => new(kind, 0, 0, 0, new Vector4(Norm(value.X), Norm(value.Y), Norm(value.Z), Norm(value.W)), default, default);
    public static SceneComponentFieldValue FromEntityGuid(EntityGuid value) => new(ComponentFieldKind.EntityGuid, 0, 0, 0, default, value, default);
    public static SceneComponentFieldValue FromAssetGuid(AssetGuid value) => new(ComponentFieldKind.AssetGuid, 0, 0, 0, default, default, value);

    private static float Norm(float f) => f == 0.0f ? 0.0f : f;
}

public readonly struct ValidatedComponentFields
{
    private readonly IReadOnlyDictionary<string, SceneComponentFieldValue> _values;

    internal ValidatedComponentFields(IReadOnlyDictionary<string, SceneComponentFieldValue> values) => _values = values;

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

    private SceneComponentFieldValue Require(string name, ComponentFieldKind expected)
    {
        if (_values is null || !_values.TryGetValue(name, out SceneComponentFieldValue val) || val.Kind != expected)
            throw new InvalidOperationException($"Missing or mismatched validated field '{name}' ({expected}).");
        return val;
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

// Built-in pure-value engine component layouts, schema merging, and reflection-free binders (Spec 0221 R1/R2).
public static class BuiltInComponents
{
    public const string BoxColliderTypeName = "Atlantis.Engine.BoxCollider";
    public const string TriggerBoxTypeName = "Atlantis.Engine.TriggerBox";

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

    public static IReadOnlyList<ComponentLayoutDescriptor> Layouts { get; } =
        new[] { BoxColliderLayout, TriggerBoxLayout };

    public static GameplaySchemaDocument SchemaDocument { get; } =
        new(ComponentLayout.SchemaId, Layouts);

    public static void VerifyAllLayouts()
    {
        ComponentLayout.VerifyLayout<BoxCollider>(BoxColliderLayout);
        ComponentLayout.VerifyLayout<TriggerBox>(TriggerBoxLayout);
    }

    public static void RegisterAll(SceneComponentBinderRegistry registry)
    {
        if (registry is null) throw new ArgumentNullException(nameof(registry));
        if (!registry.TryGet(BoxColliderTypeName, out _, out _))
            registry.Register(BoxColliderLayout, BindBoxCollider);
        if (!registry.TryGet(TriggerBoxTypeName, out _, out _))
            registry.Register(TriggerBoxLayout, BindTriggerBox);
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
}

public sealed record SceneComponentInstance(string TypeName, IReadOnlyDictionary<string, SceneComponentFieldValue> Fields);
public sealed record SceneEntityComponents(EntityGuid EntityGuid, IReadOnlyList<SceneComponentInstance> Components);
public sealed record SceneComponentsDocument(AssetGuid SceneGuid, IReadOnlyList<SceneEntityComponents> Entities);

public sealed record SceneManifestEntityEntry(EntityGuid Guid, TransformData InitialTransform);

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
        var diags = new List<SceneComponentDiagnostic>();
        if (jsonText is null)
        {
            diags.Add(Diag("GSC001", logicalPath, null, null, null, "", "Component JSON input is null."));
            return new SceneComponentParseResult(null, diags);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(jsonText);
        if (!TryParseStrictJson(utf8, logicalPath, diags, out StrictJsonValue? rootObj) || rootObj is null)
        {
            SortDiagnostics(diags);
            return new SceneComponentParseResult(null, diags);
        }

        if (rootObj.Kind != StrictJsonKind.Object)
        {
            diags.Add(Diag("GSC001", logicalPath, null, null, null, "", "Root JSON value must be an object."));
            return new SceneComponentParseResult(null, diags);
        }

        // Validate root keys strictly (reject unknown properties).
        foreach (string k in rootObj.Properties!.Keys)
        {
            if (k != "schema" && k != "scene" && k != "entities")
                diags.Add(Diag("GSC001", logicalPath, null, null, null, "/" + EscapePointer(k), $"Unknown top-level property '{k}'."));
        }

        // schema
        if (!rootObj.Properties.TryGetValue("schema", out StrictJsonValue? schemaVal) || schemaVal.Kind != StrictJsonKind.String)
        {
            diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", $"Missing or invalid required string 'schema' (expected '{SchemaId}')."));
        }
        else if (!string.Equals(schemaVal.StringValue, SchemaId, StringComparison.Ordinal))
        {
            diags.Add(Diag("GSC001", logicalPath, null, null, null, "/schema", $"Unsupported schema '{schemaVal.StringValue}'; expected '{SchemaId}'."));
            SortDiagnostics(diags);
            return new SceneComponentParseResult(null, diags);
        }

        // scene
        AssetGuid parsedScene = default;
        string? sceneStr = null;
        if (!rootObj.Properties.TryGetValue("scene", out StrictJsonValue? sceneVal) || sceneVal.Kind != StrictJsonKind.String ||
            !TryParseStrictGuid(sceneVal.StringValue!, out Guid rawScene) || rawScene == Guid.Empty)
        {
            diags.Add(Diag("GSC002", logicalPath, null, null, null, "/scene", "Field 'scene' must be a non-nil canonical D-format GUID."));
        }
        else
        {
            parsedScene = AssetGuid.Parse(rawScene.ToString("D"));
            sceneStr = parsedScene.ToString();
            if (expectedSceneGuid.HasValue && parsedScene != expectedSceneGuid.Value)
            {
                diags.Add(Diag("GSC002", logicalPath, sceneStr, null, null, "/scene",
                    $"Scene GUID '{sceneStr}' does not match expected scene '{expectedSceneGuid.Value}'."));
            }
        }

        // Index schema types and detect type ID collisions.
        var schemaByName = new Dictionary<string, ComponentLayoutDescriptor>(StringComparer.Ordinal);
        var typeIdOwner = new Dictionary<ulong, string>();
        for (int i = 0; i < schema.Components.Count; ++i)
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
            schemaByName[c.TypeName] = c;
        }

        // entities
        if (!rootObj.Properties.TryGetValue("entities", out StrictJsonValue? entitiesVal) || entitiesVal.Kind != StrictJsonKind.Array)
        {
            diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, "/entities", "Missing or invalid required array 'entities'."));
            SortDiagnostics(diags);
            return new SceneComponentParseResult(null, diags);
        }

        var seenEntities = new HashSet<EntityGuid>();
        var entityEntries = new List<SceneEntityComponents>(entitiesVal.Items!.Count);

        for (int ei = 0; ei < entitiesVal.Items.Count; ++ei)
        {
            string ePtr = $"/entities/{ei}";
            StrictJsonValue eObj = entitiesVal.Items[ei];
            if (eObj.Kind != StrictJsonKind.Object)
            {
                diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, ePtr, "Entity entry must be a JSON object."));
                continue;
            }

            foreach (string k in eObj.Properties!.Keys)
            {
                if (k != "entity" && k != "components")
                    diags.Add(Diag("GSC001", logicalPath, sceneStr, null, null, $"{ePtr}/{EscapePointer(k)}", $"Unknown entity property '{k}'."));
            }

            EntityGuid entityGuid = default;
            string? entityStr = null;
            bool validEntityGuid = false;
            if (!eObj.Properties.TryGetValue("entity", out StrictJsonValue? egVal) || egVal.Kind != StrictJsonKind.String ||
                !TryParseStrictGuid(egVal.StringValue!, out Guid rawEnt) || rawEnt == Guid.Empty)
            {
                diags.Add(Diag("GSC002", logicalPath, sceneStr, null, null, $"{ePtr}/entity", "Entity GUID must be a non-nil canonical D-format GUID."));
            }
            else
            {
                entityGuid = EntityGuid.Parse(rawEnt.ToString("D"));
                entityStr = entityGuid.ToString();
                validEntityGuid = true;
                if (!seenEntities.Add(entityGuid))
                    diags.Add(Diag("GSC003", logicalPath, sceneStr, entityStr, null, $"{ePtr}/entity", $"Duplicate entity entry '{entityStr}'."));
                if (!sceneEntities.Contains(entityGuid))
                    diags.Add(Diag("GSC002", logicalPath, sceneStr, entityStr, null, $"{ePtr}/entity", $"Entity '{entityStr}' does not exist in target scene."));
            }

            if (!eObj.Properties.TryGetValue("components", out StrictJsonValue? compsVal) || compsVal.Kind != StrictJsonKind.Array)
            {
                diags.Add(Diag("GSC001", logicalPath, sceneStr, entityStr, null, $"{ePtr}/components", "Missing or invalid required array 'components'."));
                continue;
            }

            var seenComps = new HashSet<string>(StringComparer.Ordinal);
            var compInstances = new List<SceneComponentInstance>(compsVal.Items!.Count);

            for (int ci = 0; ci < compsVal.Items.Count; ++ci)
            {
                string cPtr = $"{ePtr}/components/{ci}";
                StrictJsonValue cObj = compsVal.Items[ci];
                if (cObj.Kind != StrictJsonKind.Object)
                {
                    diags.Add(Diag("GSC001", logicalPath, sceneStr, entityStr, null, cPtr, "Component entry must be a JSON object."));
                    continue;
                }

                foreach (string k in cObj.Properties!.Keys)
                {
                    if (k != "type" && k != "fields")
                        diags.Add(Diag("GSC001", logicalPath, sceneStr, entityStr, null, $"{cPtr}/{EscapePointer(k)}", $"Unknown component property '{k}'."));
                }

                if (!cObj.Properties.TryGetValue("type", out StrictJsonValue? typeVal) || typeVal.Kind != StrictJsonKind.String || string.IsNullOrWhiteSpace(typeVal.StringValue))
                {
                    diags.Add(Diag("GSC004", logicalPath, sceneStr, entityStr, null, $"{cPtr}/type", "Component missing required string 'type'."));
                    continue;
                }
                string typeName = typeVal.StringValue!;
                if (!seenComps.Add(typeName))
                    diags.Add(Diag("GSC003", logicalPath, sceneStr, entityStr, typeName, $"{cPtr}/type", $"Duplicate component '{typeName}' on entity '{entityStr}'."));

                if (!schemaByName.TryGetValue(typeName, out ComponentLayoutDescriptor? layout))
                {
                    diags.Add(Diag("GSC004", logicalPath, sceneStr, entityStr, typeName, $"{cPtr}/type", $"Unknown component type '{typeName}' not present in gameplay schema."));
                    continue;
                }

                if (!cObj.Properties.TryGetValue("fields", out StrictJsonValue? fieldsVal) || fieldsVal.Kind != StrictJsonKind.Object)
                {
                    diags.Add(Diag("GSC005", logicalPath, sceneStr, entityStr, typeName, $"{cPtr}/fields", "Component missing required object 'fields'."));
                    continue;
                }

                var fieldMap = new Dictionary<string, ComponentFieldDescriptor>(StringComparer.Ordinal);
                foreach (ComponentFieldDescriptor fd in layout.Fields) fieldMap[fd.Name] = fd;

                // Reject unknown fields.
                foreach (string fk in fieldsVal.Properties!.Keys)
                {
                    if (!fieldMap.ContainsKey(fk))
                        diags.Add(Diag("GSC005", logicalPath, sceneStr, entityStr, typeName, $"{cPtr}/fields/{EscapePointer(fk)}", $"Unknown field '{fk}' on component '{typeName}'."));
                }

                var parsedFields = new Dictionary<string, SceneComponentFieldValue>(layout.Fields.Count, StringComparer.Ordinal);
                foreach (ComponentFieldDescriptor fd in layout.Fields)
                {
                    string fPtr = $"{cPtr}/fields/{EscapePointer(fd.Name)}";
                    if (!IsPersistedFieldKindSupported(fd.Kind))
                    {
                        diags.Add(Diag("GSC004", logicalPath, sceneStr, entityStr, typeName, fPtr,
                            $"Field '{fd.Name}' kind '{fd.Kind}' is not supported for scene persistence in v1."));
                        continue;
                    }
                    if (!fieldsVal.Properties.TryGetValue(fd.Name, out StrictJsonValue? rawFieldVal))
                    {
                        diags.Add(Diag("GSC005", logicalPath, sceneStr, entityStr, typeName, fPtr,
                            $"Missing required field '{fd.Name}' ({fd.Kind}) on component '{typeName}'."));
                        continue;
                    }
                    if (TryParseFieldValue(rawFieldVal, fd, logicalPath, sceneStr, entityStr, typeName, fPtr, sceneEntities, diags, out SceneComponentFieldValue typedVal))
                    {
                        parsedFields[fd.Name] = typedVal;
                    }
                }

                // Semantic domain validation for built-in physics components (Spec 0221 R2).
                if (typeName == BuiltInComponents.BoxColliderTypeName || typeName == BuiltInComponents.TriggerBoxTypeName)
                {
                    if (parsedFields.TryGetValue("LocalHalfExtents", out SceneComponentFieldValue he) &&
                        (he.VectorValue.X < 0.0f || he.VectorValue.Y < 0.0f || he.VectorValue.Z < 0.0f))
                    {
                        diags.Add(Diag("GSC005", logicalPath, sceneStr, entityStr, typeName, $"{cPtr}/fields/LocalHalfExtents",
                            "Field 'LocalHalfExtents' must have non-negative components."));
                    }
                    ValidateBinaryFlag(parsedFields, "InheritScale", logicalPath, sceneStr, entityStr, typeName, cPtr, diags);
                    ValidateBinaryFlag(parsedFields, "InheritRotation", logicalPath, sceneStr, entityStr, typeName, cPtr, diags);
                    ValidateBinaryFlag(parsedFields, "Enabled", logicalPath, sceneStr, entityStr, typeName, cPtr, diags);
                }

                compInstances.Add(new SceneComponentInstance(typeName, parsedFields));
            }

            if (validEntityGuid)
            {
                compInstances.Sort(static (a, b) => string.CompareOrdinal(a.TypeName, b.TypeName));
                entityEntries.Add(new SceneEntityComponents(entityGuid, compInstances));
            }
        }

        SortDiagnostics(diags);
        if (diags.Count > 0) return new SceneComponentParseResult(null, diags);

        entityEntries.Sort(static (a, b) => string.CompareOrdinal(a.EntityGuid.ToString(), b.EntityGuid.ToString()));
        return new SceneComponentParseResult(new SceneComponentsDocument(parsedScene, entityEntries), diags);
    }

    public static string WriteCanonicalJson(SceneComponentsDocument doc)
    {
        var entities = new List<SceneEntityComponents>(doc.Entities);
        entities.Sort(static (a, b) => string.CompareOrdinal(a.EntityGuid.ToString(), b.EntityGuid.ToString()));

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
                    if (kv.Value.Kind == ComponentFieldKind.EntityGuid)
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
                sb.Append("        {\"guid\": \"").Append(e.Guid.ToString().ToLowerInvariant()).Append("\", \"position\": [");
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
                Vector3 pos = ReadVec3(eEl.GetProperty("position"));
                Vector3 rot = ReadVec3(eEl.GetProperty("rotation"));
                Vector3 scl = ReadVec3(eEl.GetProperty("scale"));
                ents.Add(new SceneManifestEntityEntry(eg, new TransformData(pos, rot, scl)));
            }
            scenes.Add(new SceneComponentsManifestScene(sceneGuid, cPath, cHash, ents));
        }
        return new SceneComponentsManifest(SceneComponentsManifest.SchemaId, sig, usedTypes, scenes);
    }

    public static PreparedSceneComponents PrepareFromDocument(SceneComponentsDocument doc, SceneComponentBinderRegistry binders)
    {
        var sw = Stopwatch.StartNew();
        var diags = new List<SceneComponentDiagnostic>();
        var temp = new ComponentStore();
        int compCount = 0;

        foreach (SceneEntityComponents ent in doc.Entities)
        {
            foreach (SceneComponentInstance comp in ent.Components)
            {
                if (!binders.TryGet(comp.TypeName, out _, out ComponentBinderAction bind))
                {
                    diags.Add(Diag("GSC006", "", doc.SceneGuid.ToString(), ent.EntityGuid.ToString(), comp.TypeName, null,
                        $"No registered component binder for '{comp.TypeName}'."));
                    continue;
                }
                var validated = new ValidatedComponentFields(comp.Fields);
                bind(temp, ent.EntityGuid, in validated);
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

        string text = Encoding.UTF8.GetString(rawBytes);
        SceneComponentParseResult parsed = ParseAndValidate(text, sceneEntry.ComponentsPath, binders.ToSchemaDocument(), entitySet, sceneGuid);
        if (!parsed.IsOk)
        {
            sw.Stop();
            return new PreparedSceneComponents(null, parsed.Diagnostics, 0, 0, sw.Elapsed.TotalMilliseconds);
        }

        PreparedSceneComponents bound = PrepareFromDocument(parsed.Document!, binders);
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

    private static void ValidateBinaryFlag(
        Dictionary<string, SceneComponentFieldValue> fields, string name, string path, string? scene,
        string? entity, string component, string compPointer, List<SceneComponentDiagnostic> diags)
    {
        if (fields.TryGetValue(name, out SceneComponentFieldValue v) && v.UIntValue > 1UL)
        {
            diags.Add(Diag("GSC005", path, scene, entity, component, $"{compPointer}/fields/{name}",
                $"Field '{name}' must be 0 or 1."));
        }
    }

    private static bool TryParseFieldValue(
        StrictJsonValue val,
        ComponentFieldDescriptor fd,
        string path,
        string? scene,
        string? entity,
        string component,
        string pointer,
        IReadOnlySet<EntityGuid> sceneEntities,
        List<SceneComponentDiagnostic> diags,
        out SceneComponentFieldValue result)
    {
        result = default;
        switch (fd.Kind)
        {
            case ComponentFieldKind.Int8:
                if (TryReadSignedInt(val, sbyte.MinValue, sbyte.MaxValue, out long i8)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i8); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects Int8 integer in [{sbyte.MinValue}, {sbyte.MaxValue}]."));
                return false;
            case ComponentFieldKind.UInt8:
                if (TryReadUnsignedInt(val, byte.MaxValue, out ulong u8)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u8); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects UInt8 integer in [0, {byte.MaxValue}]."));
                return false;
            case ComponentFieldKind.Int16:
                if (TryReadSignedInt(val, short.MinValue, short.MaxValue, out long i16)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i16); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects Int16 integer in [{short.MinValue}, {short.MaxValue}]."));
                return false;
            case ComponentFieldKind.UInt16:
                if (TryReadUnsignedInt(val, ushort.MaxValue, out ulong u16)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u16); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects UInt16 integer in [0, {ushort.MaxValue}]."));
                return false;
            case ComponentFieldKind.Int32:
                if (TryReadSignedInt(val, int.MinValue, int.MaxValue, out long i32)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i32); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects Int32 integer in [{int.MinValue}, {int.MaxValue}]."));
                return false;
            case ComponentFieldKind.UInt32:
                if (TryReadUnsignedInt(val, uint.MaxValue, out ulong u32)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u32); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects UInt32 integer in [0, {uint.MaxValue}]."));
                return false;
            case ComponentFieldKind.Int64:
                if (TryReadSignedInt(val, long.MinValue, long.MaxValue, out long i64)) { result = SceneComponentFieldValue.FromInt(fd.Kind, i64); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects Int64 integer."));
                return false;
            case ComponentFieldKind.UInt64:
                if (TryReadUnsignedInt(val, ulong.MaxValue, out ulong u64)) { result = SceneComponentFieldValue.FromUInt(fd.Kind, u64); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects UInt64 integer."));
                return false;
            case ComponentFieldKind.Float32:
                if (TryReadFiniteFloat32(val, out float f32)) { result = SceneComponentFieldValue.FromFloat(fd.Kind, f32); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects a finite Float32 number."));
                return false;
            case ComponentFieldKind.Float64:
                if (TryReadFiniteFloat64(val, out double f64)) { result = SceneComponentFieldValue.FromFloat(fd.Kind, f64); return true; }
                diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects a finite Float64 number."));
                return false;
            case ComponentFieldKind.Vector2:
                return TryReadVectorField(val, fd, 2, path, scene, entity, component, pointer, diags, out result);
            case ComponentFieldKind.Vector3:
                return TryReadVectorField(val, fd, 3, path, scene, entity, component, pointer, diags, out result);
            case ComponentFieldKind.Vector4:
            case ComponentFieldKind.Quaternion:
                return TryReadVectorField(val, fd, 4, path, scene, entity, component, pointer, diags, out result);
            case ComponentFieldKind.EntityGuid:
                if (val.Kind != StrictJsonKind.String || !TryParseStrictGuid(val.StringValue!, out Guid egRaw) || egRaw == Guid.Empty)
                {
                    diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects a non-nil canonical EntityGuid string."));
                    return false;
                }
                EntityGuid eg = EntityGuid.Parse(egRaw.ToString("D"));
                if (!sceneEntities.Contains(eg))
                {
                    diags.Add(Diag("GSC002", path, scene, entity, component, pointer,
                        $"EntityGuid field '{fd.Name}' references '{eg}', which does not exist in scene '{scene}'."));
                    return false;
                }
                result = SceneComponentFieldValue.FromEntityGuid(eg);
                return true;
            case ComponentFieldKind.AssetGuid:
                if (val.Kind != StrictJsonKind.String || !TryParseStrictGuid(val.StringValue!, out Guid agRaw) || agRaw == Guid.Empty)
                {
                    diags.Add(Diag("GSC005", path, scene, entity, component, pointer, $"Field '{fd.Name}' expects a non-nil canonical AssetGuid string."));
                    return false;
                }
                result = SceneComponentFieldValue.FromAssetGuid(AssetGuid.Parse(agRaw.ToString("D")));
                return true;
            default:
                diags.Add(Diag("GSC004", path, scene, entity, component, pointer, $"Unsupported field kind '{fd.Kind}'."));
                return false;
        }
    }

    private static bool TryReadVectorField(
        StrictJsonValue val, ComponentFieldDescriptor fd, int arity, string path, string? scene, string? entity, string component, string pointer,
        List<SceneComponentDiagnostic> diags, out SceneComponentFieldValue result)
    {
        result = default;
        if (val.Kind != StrictJsonKind.Array || val.Items!.Count != arity)
        {
            diags.Add(Diag("GSC005", path, scene, entity, component, pointer,
                $"Field '{fd.Name}' ({fd.Kind}) expects an array of {arity} finite numbers (actual={(val.Kind == StrictJsonKind.Array ? val.Items!.Count.ToString(CultureInfo.InvariantCulture) : val.Kind.ToString())})."));
            return false;
        }
        Span<float> c = stackalloc float[4];
        for (int i = 0; i < arity; ++i)
        {
            if (!TryReadFiniteFloat32(val.Items[i], out c[i]))
            {
                diags.Add(Diag("GSC005", path, scene, entity, component, $"{pointer}/{i}",
                    $"Component {i} of '{fd.Name}' must be a finite Float32 number."));
                return false;
            }
        }
        result = SceneComponentFieldValue.FromVector(fd.Kind, new Vector4(c[0], c[1], c[2], c[3]));
        return true;
    }

    private static bool TryReadSignedInt(StrictJsonValue val, long min, long max, out long value)
    {
        value = 0;
        if (val.Kind != StrictJsonKind.Number || !IsStrictIntegerToken(val.RawNumber!)) return false;
        return long.TryParse(val.RawNumber, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }

    private static bool TryReadUnsignedInt(StrictJsonValue val, ulong max, out ulong value)
    {
        value = 0;
        if (val.Kind != StrictJsonKind.Number || !IsStrictIntegerToken(val.RawNumber!)) return false;
        if (val.RawNumber!.StartsWith('-')) return false;
        return ulong.TryParse(val.RawNumber, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= max;
    }

    private static bool IsStrictIntegerToken(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return false;
        int start = raw[0] == '-' ? 1 : 0;
        if (start >= raw.Length) return false;
        for (int i = start; i < raw.Length; ++i)
        {
            if (raw[i] < '0' || raw[i] > '9') return false;
        }
        return true;
    }

    private static bool TryReadFiniteFloat32(StrictJsonValue val, out float value)
    {
        value = 0;
        if (val.Kind != StrictJsonKind.Number) return false;
        if (!float.TryParse(val.RawNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        if (!float.IsFinite(value)) return false;
        if (value == 0.0f) value = 0.0f;
        return true;
    }

    private static bool TryReadFiniteFloat64(StrictJsonValue val, out double value)
    {
        value = 0;
        if (val.Kind != StrictJsonKind.Number) return false;
        if (!double.TryParse(val.RawNumber, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return false;
        if (!double.IsFinite(value)) return false;
        if (value == 0.0) value = 0.0;
        return true;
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

    private enum StrictJsonKind : byte { Object, Array, String, Number, Bool, Null }

    private sealed class StrictJsonValue
    {
        public StrictJsonKind Kind { get; init; }
        public Dictionary<string, StrictJsonValue>? Properties { get; init; }
        public List<StrictJsonValue>? Items { get; init; }
        public string? StringValue { get; init; }
        public string? RawNumber { get; init; }
    }

    // Recursive-descent strict UTF-8 JSON parser rejecting comments, trailing commas, and duplicate keys (Spec 0218 R1).
    private static bool TryParseStrictJson(ReadOnlySpan<byte> utf8, string path, List<SceneComponentDiagnostic> diags, out StrictJsonValue? root)
    {
        root = null;
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
                MaxDepth = 32,
            });
            if (!reader.Read())
            {
                diags.Add(Diag("GSC001", path, null, null, null, "", "Empty JSON document."));
                return false;
            }
            root = ReadStrictValue(ref reader, path, "", diags);
            if (reader.Read())
            {
                diags.Add(Diag("GSC001", path, null, null, null, "", "Unexpected trailing tokens after root JSON value."));
                return false;
            }
            return diags.Count == 0;
        }
        catch (JsonException ex)
        {
            diags.Add(Diag("GSC001", path, null, null, null, "", $"JSON syntax error at byte {ex.BytePositionInLine} line {ex.LineNumber}: {ex.Message}"));
            return false;
        }
    }

    private static StrictJsonValue ReadStrictValue(ref Utf8JsonReader reader, string path, string pointer, List<SceneComponentDiagnostic> diags)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var props = new Dictionary<string, StrictJsonValue>(StringComparer.Ordinal);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                        return new StrictJsonValue { Kind = StrictJsonKind.Object, Properties = props };
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new JsonException("Expected property name.");
                    string key = reader.GetString()!;
                    string childPtr = $"{pointer}/{EscapePointer(key)}";
                    if (!reader.Read()) throw new JsonException("Unexpected EOF after property name.");
                    StrictJsonValue val = ReadStrictValue(ref reader, path, childPtr, diags);
                    if (!props.TryAdd(key, val))
                        diags.Add(Diag("GSC001", path, null, null, null, childPtr, $"Duplicate JSON key '{key}'."));
                }
                throw new JsonException("Unterminated JSON object.");
            }
            case JsonTokenType.StartArray:
            {
                var items = new List<StrictJsonValue>();
                int idx = 0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                        return new StrictJsonValue { Kind = StrictJsonKind.Array, Items = items };
                    items.Add(ReadStrictValue(ref reader, path, $"{pointer}/{idx}", diags));
                    idx++;
                }
                throw new JsonException("Unterminated JSON array.");
            }
            case JsonTokenType.String:
                return new StrictJsonValue { Kind = StrictJsonKind.String, StringValue = reader.GetString()! };
            case JsonTokenType.Number:
                return new StrictJsonValue { Kind = StrictJsonKind.Number, RawNumber = Encoding.UTF8.GetString(reader.ValueSpan) };
            case JsonTokenType.True:
            case JsonTokenType.False:
                return new StrictJsonValue { Kind = StrictJsonKind.Bool };
            case JsonTokenType.Null:
                return new StrictJsonValue { Kind = StrictJsonKind.Null };
            default:
                throw new JsonException($"Unexpected JSON token '{reader.TokenType}'.");
        }
    }
}
