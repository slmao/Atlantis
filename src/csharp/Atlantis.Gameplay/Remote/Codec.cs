// Spec 0058 R1/R6, ADR-0112 D2, Plan 0058 P6: the wire encoding of
// atlantis.remote/1's values (docs/architecture/remote_protocol.md section 6),
// mirroring the C++ codec (src/remote/src/codec.cpp) -- the reference:
// encoders build the same JSON, member for member, and decoders accept what
// it accepts and return null for anything malformed (the caller turns that
// into a protocol error). Pure functions.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;
using A = Atlantis.Gameplay.Authoring;

namespace Atlantis.Gameplay.Remote;

public static partial class Codec
{
    private const string NilGuid = "00000000-0000-0000-0000-000000000000";

    private static readonly (EventKind Kind, string Name)[] EventKinds =
    {
        (EventKind.EntityCreated, "EntityCreated"),
        (EventKind.EntityDestroyed, "EntityDestroyed"),
        (EventKind.ComponentAdded, "ComponentAdded"),
        (EventKind.ComponentRemoved, "ComponentRemoved"),
        (EventKind.PropertyChanged, "PropertyChanged"),
    };

    // --- Scalars and identifiers.

    public static JsonValue EncodeFloat(float value)
    {
        if (float.IsNaN(value)) return JsonValue.String("nan");
        if (float.IsInfinity(value)) return JsonValue.String(value > 0 ? "inf" : "-inf");
        return JsonValue.Number(value);
    }

    public static float? DecodeFloat(JsonValue value)
    {
        if (value.IsString)
        {
            return value.AsString switch
            {
                "nan" => float.NaN,
                "inf" => float.PositiveInfinity,
                "-inf" => float.NegativeInfinity,
                _ => null,
            };
        }
        return value.TryGetFloat(out float f) ? f : null;
    }

    public static JsonValue EncodeId(ulong id) =>
        JsonValue.String("0x" + id.ToString("x16", System.Globalization.CultureInfo.InvariantCulture));

    public static ulong? DecodeId(JsonValue value)
    {
        if (!value.IsString) return null;
        string text = value.AsString;
        if (text.Length != 18 || text[0] != '0' || text[1] != 'x') return null;
        ulong output = 0;
        for (int i = 2; i < text.Length; ++i)
        {
            char c = text[i];
            output <<= 4;
            if (c >= '0' && c <= '9') output |= (uint)(c - '0');
            else if (c >= 'a' && c <= 'f') output |= (uint)(c - 'a' + 10);
            else return null;
        }
        return output;
    }

    public static JsonValue Encode(TypeId id) => EncodeId(id.Value);
    public static TypeId? DecodeTypeId(JsonValue value) => DecodeId(value) is ulong id ? new TypeId(id) : null;
    public static JsonValue Encode(FieldId id) => EncodeId(id.Value);
    public static FieldId? DecodeFieldId(JsonValue value) => DecodeId(value) is ulong id ? new FieldId(id) : null;

    public static JsonValue Encode(EntityGuid entity) => JsonValue.String(entity.IsNil ? NilGuid : entity.ToString());

    public static EntityGuid? DecodeEntity(JsonValue value)
    {
        if (!value.IsString) return null;
        if (value.AsString == NilGuid) return default(EntityGuid);
        if (!EntityGuid.TryParse(value.AsString, out EntityGuid guid) || guid.IsNil) return null;
        return guid;
    }

    public static JsonValue Encode(AssetGuid asset) => JsonValue.String(asset.IsNil ? NilGuid : asset.ToString());

    public static AssetGuid? DecodeAsset(JsonValue value)
    {
        if (!value.IsString) return null;
        if (value.AsString == NilGuid) return default(AssetGuid);
        if (!AssetGuid.TryParse(value.AsString, out AssetGuid guid) || guid.IsNil) return null;
        return guid;
    }

    /// <summary>A JSON integer (tickets, ids, counts, frames).</summary>
    public static ulong? DecodeUInt64(JsonValue value) => value.TryGetUInt64(out ulong v) ? v : null;

    public static JsonValue Encode(AccessError error) => JsonValue.String(error.ToString());
    public static AccessError? DecodeAccessError(JsonValue value) => DecodeName<AccessError>(value);
    public static JsonValue Encode(ConnectionError error) => JsonValue.String(error.ToString());
    public static ConnectionError? DecodeConnectionError(JsonValue value) => DecodeName<ConnectionError>(value);
    public static JsonValue Encode(ControlError error) => JsonValue.String(error.ToString());
    public static ControlError? DecodeControlError(JsonValue value) => DecodeName<ControlError>(value);

    private static T? DecodeName<T>(JsonValue value) where T : struct, Enum
    {
        if (!value.IsString) return null;
        foreach (T candidate in Enum.GetValues<T>())
        {
            if (candidate.ToString() == value.AsString) return candidate;
        }
        return null;
    }

    // --- PropertyValue.

    public static JsonValue Encode(PropertyValue value)
    {
        JsonValue output = JsonValue.NewObject();
        switch (value.Kind)
        {
            case PropertyKind.UInt64:
                output.Set("u64", JsonValue.String(value.AsUInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)));
                break;
            case PropertyKind.Float32: output.Set("f32", EncodeFloat(value.AsFloat32())); break;
            case PropertyKind.Vec3: output.Set("vec3", EncodeFloats(value.AsVec3())); break;
            case PropertyKind.Vec4: output.Set("vec4", EncodeFloats(value.AsVec4())); break;
            case PropertyKind.AssetGuid: output.Set("assetGuid", Encode(value.AsAsset())); break;
            case PropertyKind.EntityGuid: output.Set("entityGuid", Encode(value.AsEntity())); break;
            case PropertyKind.Enum: output.Set("enum", JsonValue.Number(value.AsEnum())); break;
            default: output.Set("absent", JsonValue.Bool(true)); break;
        }
        return output;
    }

    public static PropertyValue? DecodePropertyValue(JsonValue value)
    {
        if (!value.IsObject || value.Members.Count != 1) return null;
        (string tag, JsonValue payload) = (value.Members[0].Key, value.Members[0].Value);
        switch (tag)
        {
            case "u64":
                return payload.IsString && DecimalUInt64(payload.AsString) is ulong number ? PropertyValue.FromUInt64(number) : null;
            case "f32":
                return DecodeFloat(payload) is float f ? PropertyValue.FromFloat32(f) : null;
            case "vec3":
            {
                float[]? v = DecodeFloats(payload, 3);
                return v is null ? null : PropertyValue.FromVec3(new Vector3(v[0], v[1], v[2]));
            }
            case "vec4":
            {
                float[]? v = DecodeFloats(payload, 4);
                return v is null ? null : PropertyValue.FromVec4(new Vector4(v[0], v[1], v[2], v[3]));
            }
            case "assetGuid": return DecodeAsset(payload) is AssetGuid a ? PropertyValue.FromAsset(a) : null;
            case "entityGuid": return DecodeEntity(payload) is EntityGuid e ? PropertyValue.FromEntity(e) : null;
            case "enum": return payload.TryGetInt64(out long n) ? PropertyValue.FromEnum(n) : null;
            case "absent": return payload.IsBool && payload.AsBool ? PropertyValue.Absent : null;
            default: return null;
        }
    }

    // Decimal digits only (no sign, no space), in range.
    private static ulong? DecimalUInt64(string text)
    {
        if (text.Length == 0 || text.Length > 20) return null;
        ulong output = 0;
        foreach (char c in text)
        {
            if (c < '0' || c > '9') return null;
            ulong digit = (ulong)(c - '0');
            if (output > (ulong.MaxValue - digit) / 10) return null;
            output = output * 10 + digit;
        }
        return output;
    }

    private static JsonValue EncodeFloats(Vector3 v) =>
        JsonValue.NewArray().Push(EncodeFloat(v.X)).Push(EncodeFloat(v.Y)).Push(EncodeFloat(v.Z));

    private static JsonValue EncodeFloats(Vector4 v) =>
        JsonValue.NewArray().Push(EncodeFloat(v.X)).Push(EncodeFloat(v.Y)).Push(EncodeFloat(v.Z)).Push(EncodeFloat(v.W));

    private static JsonValue EncodeFloats(IReadOnlyList<float> values)
    {
        JsonValue output = JsonValue.NewArray();
        foreach (float x in values) output.Push(EncodeFloat(x));
        return output;
    }

    private static float[]? DecodeFloats(JsonValue value, int count)
    {
        if (!value.IsArray || value.Items.Count != count) return null;
        var output = new float[count];
        for (int i = 0; i < count; ++i)
        {
            if (DecodeFloat(value.Items[i]) is not float x) return null;
            output[i] = x;
        }
        return output;
    }

    private static Vector3? DecodeVector3(JsonValue? value) =>
        value is not null && DecodeFloats(value, 3) is float[] v ? new Vector3(v[0], v[1], v[2]) : null;

    // --- Address, commands, events.

    public static JsonValue Encode(PropertyAddress address) =>
        JsonValue.NewObject().Set("entity", Encode(address.Entity)).Set("component", Encode(address.Component))
            .Set("field", Encode(address.Field));

    public static PropertyAddress? DecodeAddress(JsonValue value)
    {
        JsonValue? entity = value.Find("entity");
        JsonValue? component = value.Find("component");
        JsonValue? field = value.Find("field");
        if (entity is null || component is null || field is null) return null;
        if (DecodeEntity(entity) is not EntityGuid e || DecodeTypeId(component) is not TypeId c ||
            DecodeFieldId(field) is not FieldId f)
        {
            return null;
        }
        return new PropertyAddress(e, c, f);
    }

    public static JsonValue Encode(Command command)
    {
        JsonValue output = JsonValue.NewObject();
        switch (command)
        {
            case CreateEntity c:
                output.Set("kind", JsonValue.String("CreateEntity")).Set("entity", Encode(c.Entity));
                break;
            case DestroyEntity c:
                output.Set("kind", JsonValue.String("DestroyEntity")).Set("entity", Encode(c.Entity));
                break;
            case AddComponent c:
                output.Set("kind", JsonValue.String("AddComponent")).Set("entity", Encode(c.Entity))
                    .Set("component", Encode(c.Component));
                break;
            case RemoveComponent c:
                output.Set("kind", JsonValue.String("RemoveComponent")).Set("entity", Encode(c.Entity))
                    .Set("component", Encode(c.Component));
                break;
            case SetProperty c:
                output.Set("kind", JsonValue.String("SetProperty")).Set("address", Encode(c.Address))
                    .Set("value", Encode(c.Value));
                break;
            default: throw new ArgumentException("an unrecognized command", nameof(command));
        }
        return output;
    }

    public static Command? DecodeCommand(JsonValue value)
    {
        switch (KindOf(value))
        {
            case "CreateEntity": return EntityOf(value) is EntityGuid e ? new CreateEntity(e) : null;
            case "DestroyEntity": return EntityOf(value) is EntityGuid e2 ? new DestroyEntity(e2) : null;
            case "AddComponent":
                return EntityComponentOf(value) is var (ae, ac) ? new AddComponent(ae, ac) : null;
            case "RemoveComponent":
                return EntityComponentOf(value) is var (re, rc) ? new RemoveComponent(re, rc) : null;
            case "SetProperty":
                return AddressValueOf(value) is var (address, v) ? new SetProperty(address, v) : null;
            default: return null;
        }
    }

    public static JsonValue Encode(Event evt)
    {
        JsonValue output = JsonValue.NewObject();
        switch (evt)
        {
            case EntityCreated e:
                output.Set("kind", JsonValue.String("EntityCreated")).Set("entity", Encode(e.Entity));
                break;
            case EntityDestroyed e:
                output.Set("kind", JsonValue.String("EntityDestroyed")).Set("entity", Encode(e.Entity));
                break;
            case ComponentAdded e:
                output.Set("kind", JsonValue.String("ComponentAdded")).Set("entity", Encode(e.Entity))
                    .Set("component", Encode(e.Component));
                break;
            case ComponentRemoved e:
                output.Set("kind", JsonValue.String("ComponentRemoved")).Set("entity", Encode(e.Entity))
                    .Set("component", Encode(e.Component));
                break;
            case PropertyChanged e:
                output.Set("kind", JsonValue.String("PropertyChanged")).Set("address", Encode(e.Address))
                    .Set("value", Encode(e.Value));
                break;
            default: throw new ArgumentException("an unrecognized event", nameof(evt));
        }
        return output;
    }

    public static Event? DecodeEvent(JsonValue value)
    {
        switch (KindOf(value))
        {
            case "EntityCreated": return EntityOf(value) is EntityGuid e ? new EntityCreated(e) : null;
            case "EntityDestroyed": return EntityOf(value) is EntityGuid e2 ? new EntityDestroyed(e2) : null;
            case "ComponentAdded":
                return EntityComponentOf(value) is var (ae, ac) ? new ComponentAdded(ae, ac) : null;
            case "ComponentRemoved":
                return EntityComponentOf(value) is var (re, rc) ? new ComponentRemoved(re, rc) : null;
            case "PropertyChanged":
                return AddressValueOf(value) is var (address, v) ? new PropertyChanged(address, v) : null;
            default: return null;
        }
    }

    private static string? KindOf(JsonValue value) => value.Find("kind") is { IsString: true } kind ? kind.AsString : null;

    private static EntityGuid? EntityOf(JsonValue value) => value.Find("entity") is JsonValue entity ? DecodeEntity(entity) : null;

    private static (EntityGuid, TypeId)? EntityComponentOf(JsonValue value)
    {
        if (EntityOf(value) is not EntityGuid entity) return null;
        if (value.Find("component") is not JsonValue component || DecodeTypeId(component) is not TypeId type) return null;
        return (entity, type);
    }

    private static (PropertyAddress, PropertyValue)? AddressValueOf(JsonValue value)
    {
        JsonValue? address = value.Find("address");
        JsonValue? v = value.Find("value");
        if (address is null || v is null) return null;
        if (DecodeAddress(address) is not PropertyAddress a || DecodePropertyValue(v) is not PropertyValue pv) return null;
        return (a, pv);
    }

    // --- Failures, tickets, filters.

    public static JsonValue Encode(CommandFailure failure) =>
        JsonValue.NewObject().Set("ticket", JsonValue.Number(failure.Ticket.Value)).Set("error", Encode(failure.Error));

    public static CommandFailure? DecodeFailure(JsonValue value)
    {
        JsonValue? ticket = value.Find("ticket");
        JsonValue? error = value.Find("error");
        if (ticket is null || error is null) return null;
        if (DecodeUInt64(ticket) is not ulong t || DecodeAccessError(error) is not AccessError e) return null;
        return new CommandFailure(new CommandTicket(t), e);
    }

    public static JsonValue Encode(TransactionTicket ticket) =>
        JsonValue.NewObject().Set("first", JsonValue.Number(ticket.First.Value)).Set("count", JsonValue.Number(ticket.Count));

    public static TransactionTicket? DecodeTransactionTicket(JsonValue value)
    {
        JsonValue? first = value.Find("first");
        JsonValue? count = value.Find("count");
        if (first is null || count is null) return null;
        if (DecodeUInt64(first) is not ulong f || DecodeUInt64(count) is not ulong c) return null;
        return new TransactionTicket(new CommandTicket(f), c);
    }

    public static JsonValue Encode(EventFilter filter)
    {
        JsonValue kinds = JsonValue.NewArray();
        foreach ((EventKind kind, string name) in EventKinds)
        {
            if ((filter.Kinds & kind) != 0) kinds.Push(JsonValue.String(name));
        }
        return JsonValue.NewObject().Set("kinds", kinds)
            .Set("entity", filter.Entity is EntityGuid e ? Encode(e) : JsonValue.Null())
            .Set("component", filter.Component is TypeId c ? Encode(c) : JsonValue.Null());
    }

    public static EventFilter? DecodeFilter(JsonValue value)
    {
        JsonValue? kinds = value.Find("kinds");
        JsonValue? entity = value.Find("entity");
        JsonValue? component = value.Find("component");
        if (kinds is null || !kinds.IsArray || entity is null || component is null) return null;
        EventKind set = EventKind.None;
        foreach (JsonValue name in kinds.Items)
        {
            if (!name.IsString) return null;
            bool known = false;
            foreach ((EventKind kind, string kindName) in EventKinds)
            {
                if (name.AsString == kindName)
                {
                    set |= kind;
                    known = true;
                }
            }
            if (!known) return null;
        }
        EntityGuid? e = null;
        if (!entity.IsNull)
        {
            if (DecodeEntity(entity) is not EntityGuid decoded) return null;
            e = decoded;
        }
        TypeId? c = null;
        if (!component.IsNull)
        {
            if (DecodeTypeId(component) is not TypeId decoded) return null;
            c = decoded;
        }
        return new EventFilter(set, e, c);
    }

    // --- The schema (section 6.7).

    public static JsonValue EncodeSchema(IReadOnlyList<SchemaType> types)
    {
        JsonValue output = JsonValue.NewArray();
        foreach (SchemaType type in types)
        {
            JsonValue fields = JsonValue.NewArray();
            foreach (SchemaField field in type.Fields)
            {
                JsonValue encoded = JsonValue.NewObject()
                    .Set("id", Encode(field.Id))
                    .Set("name", JsonValue.String(field.Name))
                    .Set("kind", JsonValue.String(field.Kind.ToString()))
                    .Set("primitive", JsonValue.String(field.Primitive.ToString()))
                    .Set("type", Encode(field.Type))
                    .Set("flags", JsonValue.Number((ulong)field.Flags))
                    .Set("offset", JsonValue.Number(field.WireOffset));
                if (field.TargetAssetType is Assets.AssetType target)
                    encoded.Set("targetAssetType", JsonValue.String(AssetTypeText(target)));
                fields.Push(encoded);
            }
            JsonValue constants = JsonValue.NewArray();
            foreach (SchemaConstant constant in type.Constants)
            {
                constants.Push(JsonValue.NewObject().Set("name", JsonValue.String(constant.Name))
                    .Set("value", JsonValue.Number(constant.Value)));
            }
            output.Push(JsonValue.NewObject()
                .Set("id", Encode(type.Id))
                .Set("name", JsonValue.String(type.Name))
                .Set("kind", JsonValue.String(type.Kind.ToString()))
                .Set("version", JsonValue.Number((ulong)type.Version))
                .Set("fields", fields)
                .Set("constants", constants));
        }
        return output;
    }

    public static List<SchemaType>? DecodeSchema(JsonValue value)
    {
        if (!value.IsArray) return null;
        var types = new List<SchemaType>();
        foreach (JsonValue t in value.Items)
        {
            JsonValue? id = t.Find("id");
            JsonValue? name = t.Find("name");
            JsonValue? kind = t.Find("kind");
            JsonValue? version = t.Find("version");
            JsonValue? fields = t.Find("fields");
            JsonValue? constants = t.Find("constants");
            if (id is null || name is null || !name.IsString || kind is null || version is null || fields is null ||
                !fields.IsArray || constants is null || !constants.IsArray)
            {
                return null;
            }
            if (DecodeTypeId(id) is not TypeId typeId || DecodeName<TypeKind>(kind) is not TypeKind typeKind ||
                DecodeUInt64(version) is not ulong typeVersion)
            {
                return null;
            }
            var fieldTable = new List<SchemaField>();
            foreach (JsonValue f in fields.Items)
            {
                JsonValue? fid = f.Find("id");
                JsonValue? fname = f.Find("name");
                JsonValue? fkind = f.Find("kind");
                JsonValue? fprimitive = f.Find("primitive");
                JsonValue? ftype = f.Find("type");
                JsonValue? fflags = f.Find("flags");
                JsonValue? foffset = f.Find("offset");
                if (fid is null || fname is null || !fname.IsString || fkind is null || fprimitive is null || ftype is null ||
                    fflags is null || foffset is null)
                {
                    return null;
                }
                if (DecodeFieldId(fid) is not FieldId fieldId || DecodeName<TypeKind>(fkind) is not TypeKind fieldKind ||
                    DecodeName<PrimitiveKind>(fprimitive) is not PrimitiveKind primitive ||
                    DecodeTypeId(ftype) is not TypeId fieldType || DecodeUInt64(fflags) is not ulong flags ||
                    DecodeUInt64(foffset) is not ulong offset)
                {
                    return null;
                }
                var fieldFlags = (FieldFlags)flags;
                Assets.AssetType? targetAssetType = null;
                if (f.Find("targetAssetType") is JsonValue target)
                {
                    targetAssetType = DecodeAssetType(target);
                    if (targetAssetType is null || fieldKind != TypeKind.Primitive || primitive != PrimitiveKind.AssetGuid ||
                        (fieldFlags & (FieldFlags.AssetReference | FieldFlags.EntityReference)) != FieldFlags.AssetReference)
                        return null;
                }
                fieldTable.Add(new SchemaField(fieldId, fname.AsString, fieldKind, primitive, fieldType, fieldFlags)
                {
                    WireOffset = offset,
                    TargetAssetType = targetAssetType,
                });
            }
            var constantTable = new List<SchemaConstant>();
            foreach (JsonValue c in constants.Items)
            {
                JsonValue? cname = c.Find("name");
                JsonValue? cvalue = c.Find("value");
                if (cname is null || !cname.IsString || cvalue is null || !cvalue.TryGetInt64(out long number)) return null;
                constantTable.Add(new SchemaConstant(cname.AsString, number));
            }
            types.Add(new SchemaType(typeId, name.AsString, typeKind, (uint)typeVersion, fieldTable, constantTable));
        }
        return types;
    }

    // --- Control values (section 6.6).

    public static JsonValue Encode(RuntimeStatus status)
    {
        var value = JsonValue.NewObject().Set("paused", JsonValue.Bool(status.Paused)).Set("frame", JsonValue.Number(status.Frame))
            .Set("scene", Encode(status.Scene)).Set("sceneGeneration", JsonValue.Number(status.SceneGeneration));
        if (status.SupportsRenderLookCapture) value.Set("supportsRenderLookCapture", JsonValue.Bool(true));
        if (status.SupportsRenderLookCaptureExtent) value.Set("supportsRenderLookCaptureExtent", JsonValue.Bool(true));
        if (status.SupportsDirectionalShadowDiagnosticCapture)
            value.Set("supportsDirectionalShadowDiagnosticCapture", JsonValue.Bool(true));
        if (status.SupportsMaterialDiagnosticCapture) value.Set("supportsMaterialDiagnosticCapture", JsonValue.Bool(true));
        if (status.SceneBlackSkyBackground is bool black)
            value.Set("sceneSkyBackground", JsonValue.String(black ? "black" : "default"));
        if (status.SceneEnvironment is { } environment)
            value.Set("sceneEnvironment", JsonValue.NewObject().Set("enabled", JsonValue.Bool(environment.Enabled))
                .Set("asset", EncodeEnvironmentChoice(new A.SceneEnvironmentChoice(environment.Asset))));
        if (status.SupportsNormalRoughnessDiagnosticCapture) value.Set("supportsNormalRoughnessDiagnosticCapture", JsonValue.Bool(true));
        if (status.SupportsGlassDiagnosticCapture) value.Set("supportsGlassDiagnosticCapture", JsonValue.Bool(true));
        if (status.SupportsViewportRectanglePick) value.Set("supportsViewportRectanglePick", JsonValue.Bool(true));
        if (status.SupportsMetallicEnvironmentDiagnosticCapture) value.Set("supportsMetallicEnvironmentDiagnosticCapture", JsonValue.Bool(true));
        if (status.RenderDocAttached) value.Set("renderDocAttached", JsonValue.Bool(true));
        if (status.SupportsGiDebugView) value.Set("supportsGiDebugView", JsonValue.Bool(true));
        return value;
    }

    public static RuntimeStatus? DecodeStatus(JsonValue value)
    {
        JsonValue? paused = value.Find("paused");
        JsonValue? frame = value.Find("frame");
        JsonValue? scene = value.Find("scene");
        if (paused is null || !paused.IsBool || frame is null || scene is null) return null;
        if (DecodeUInt64(frame) is not ulong f || DecodeAsset(scene) is not AssetGuid s) return null;
        // Plan 0065 P4: absent from a Runtime older than the reload.
        ulong generation = 0;
        if (value.Find("sceneGeneration") is JsonValue g)
        {
            if (DecodeUInt64(g) is not ulong decoded) return null;
            generation = decoded;
        }
        var sky = value.Find("sceneSkyBackground");
        bool? black = DecodeSky(sky);
        if (sky is not null && black is null) return null;
        EffectiveSceneEnvironment? environment = null;
        if (value.Find("sceneEnvironment") is { } field)
        {
            if (!Exact(field, 2) || field.Find("enabled") is not { IsBool: true } enabled ||
                field.Find("asset") is not { } asset || DecodeEnvironmentChoice(asset) is not { } choice ||
                (!enabled.AsBool && choice.Asset.HasValue)) return null;
            environment = new EffectiveSceneEnvironment(enabled.AsBool, choice.Asset);
        }
        return new RuntimeStatus(paused.AsBool, f, s, generation)
        {
            SupportsRenderLookCapture = value.Find("supportsRenderLookCapture") is { IsBool: true, AsBool: true },
            SupportsRenderLookCaptureExtent = value.Find("supportsRenderLookCaptureExtent") is { IsBool: true, AsBool: true },
            SupportsDirectionalShadowDiagnosticCapture = value.Find("supportsDirectionalShadowDiagnosticCapture") is { IsBool: true, AsBool: true },
            SupportsMaterialDiagnosticCapture = value.Find("supportsMaterialDiagnosticCapture") is { IsBool: true, AsBool: true },
            SupportsNormalRoughnessDiagnosticCapture = value.Find("supportsNormalRoughnessDiagnosticCapture") is { IsBool: true, AsBool: true },
            SupportsGlassDiagnosticCapture = value.Find("supportsGlassDiagnosticCapture") is { IsBool: true, AsBool: true },
            SupportsViewportRectanglePick = value.Find("supportsViewportRectanglePick") is { IsBool: true, AsBool: true },
            SupportsMetallicEnvironmentDiagnosticCapture = value.Find("supportsMetallicEnvironmentDiagnosticCapture") is { IsBool: true, AsBool: true },
            RenderDocAttached = value.Find("renderDocAttached") is { IsBool: true, AsBool: true },
            SupportsGiDebugView = value.Find("supportsGiDebugView") is { IsBool: true, AsBool: true },
            SceneBlackSkyBackground = black,
            SceneEnvironment = environment
        };
    }

    private static JsonValue Encode(MaterialDiagnosticTarget target) => JsonValue.NewObject()
        .Set("entity", Encode(target.Entity)).Set("mesh", Encode(target.Mesh)).Set("material", Encode(target.Material));

    private static MaterialDiagnosticTarget? DecodeMaterialDiagnosticTarget(JsonValue value) =>
        Exact(value, 3) && value.Find("entity") is { } e && DecodeEntity(e) is EntityGuid { IsNil: false } entity &&
        value.Find("mesh") is { } m && DecodeAsset(m) is AssetGuid { IsNil: false } mesh &&
        value.Find("material") is { } a && DecodeAsset(a) is AssetGuid { IsNil: false } material
            ? new MaterialDiagnosticTarget(entity, mesh, material) : null;

    public static JsonValue Encode(MaterialDiagnosticRequest request) =>
        EncodeMaterialDiagnostic(request.Document, request.Apply, request.Generation, request.Camera, request.Extent,
            request.Target, request.Viewport, [request.NormalPath, request.BaseColorPath]);

    public static JsonValue Encode(GlassObservation observation)
    {
        var value = JsonValue.NewObject().Set("document", Encode(observation.Document))
            .Set("applyId", JsonValue.String(observation.Apply.ToString())).Set("generation", JsonValue.Number(observation.Generation))
            .Set("camera", Encode(observation.Camera))
            .Set("extent", JsonValue.NewObject().Set("width", JsonValue.Number((ulong)observation.Extent.Width))
                .Set("height", JsonValue.Number((ulong)observation.Extent.Height)))
            .Set("pixel", JsonValue.NewArray().Push(JsonValue.Number((ulong)observation.X)).Push(JsonValue.Number((ulong)observation.Y)));
        if (observation.Viewport is { } stamp) value.Set("viewport", Encode(stamp));
        return value;
    }

    public static GlassObservation? DecodeGlassObservation(JsonValue value)
    {
        var viewport = value.Find("viewport");
        if (!Exact(value, viewport is null ? 6 : 7) ||
            value.Find("document") is not { } d || !Exact(d, 2) || DecodeDocumentToken(d) is not A.DocumentToken document ||
            value.Find("applyId") is not { IsString: true } a || !A.ApplyId.TryParse(a.AsString, out var apply) ||
            value.Find("generation") is not { } g || DecodeUInt64(g) is not ulong generation ||
            value.Find("camera") is not { } c || !Exact(c, 4) || DecodeViewportCamera(c) is not { } camera ||
            value.Find("extent") is not { } extent || !Exact(extent, 2) ||
            extent.Find("width") is not { } w || DecodeUInt64(w) is not ulong width || width > 1920 ||
            extent.Find("height") is not { } h || DecodeUInt64(h) is not ulong height || height > 1920 ||
            value.Find("pixel") is not { IsArray: true } p || p.Items.Count != 2 ||
            DecodeUInt64(p.Items[0]) is not ulong x || DecodeUInt64(p.Items[1]) is not ulong y || x >= width || y >= height)
            return null;
        var stamp = viewport is null ? null : DecodeViewportStamp(viewport);
        var observation = new GlassObservation(document, apply, generation, camera,
            new((uint)width, (uint)height), (uint)x, (uint)y, stamp);
        return (viewport is null || stamp is not null) && observation.IsValid ? observation : null;
    }

    private const string GlassSlot = "Renderable.materialAsset";

    private static MaterialDiagnosticTarget? DecodeGlassTarget(JsonValue value) =>
        Exact(value, 4) && value.Find("slot") is { IsString: true, AsString: GlassSlot } &&
        value.Find("entity") is { } e && DecodeEntity(e) is EntityGuid { IsNil: false } entity &&
        value.Find("mesh") is { } m && DecodeAsset(m) is AssetGuid { IsNil: false } mesh &&
        value.Find("material") is { } t && DecodeAsset(t) is AssetGuid { IsNil: false } material
            ? new MaterialDiagnosticTarget(entity, mesh, material) : null;

    public static GlassBindingPick? DecodeGlassBindingPick(JsonValue value, GlassObservation observation) =>
        Exact(value, 3) && value.Find("observation") is { } basis &&
        DecodeGlassObservation(basis) is { } echoed && echoed.Matches(observation) &&
        value.Find("target") is { } binding && DecodeGlassTarget(binding) is { } target &&
        value.Find("distance") is { } distance && DecodeFloat(distance) is float hit &&
        float.IsFinite(hit) && hit >= observation.Camera.NearZ ? new(observation, target, hit) : null;

    public static JsonValue Encode(GlassDiagnosticRequest request) => JsonValue.NewObject()
        .Set("observation", Encode(request.Observation))
        .Set("target", Encode(request.Target).Set("slot", JsonValue.String(GlassSlot)))
        .Set("outputs", JsonValue.NewArray().Push(JsonValue.String(request.NormalPath)).Push(JsonValue.String(request.BlendAlphaPath)));

    public static GlassDiagnosticRequest? DecodeGlassDiagnosticRequest(JsonValue value) =>
        Exact(value, 3) && value.Find("observation") is { } basis && DecodeGlassObservation(basis) is { } observation &&
        value.Find("target") is { } binding && DecodeGlassTarget(binding) is { } target &&
        value.Find("outputs") is { IsArray: true } outputs && outputs.Items.Count == 2 &&
        outputs.Items[0].IsString && outputs.Items[1].IsString
            ? new(observation, target, outputs.Items[0].AsString, outputs.Items[1].AsString) : null;

    public static GlassDiagnosticPair? DecodeGlassDiagnosticPair(JsonValue value, GlassDiagnosticRequest request)
    {
        if (!Exact(value, 6) || value.Find("alphaMode") is not { IsString: true, AsString: "Blend" } ||
            value.Find("observation") is not { } basis || DecodeGlassObservation(basis) is not { } observation ||
            !observation.Matches(request.Observation) ||
            value.Find("target") is not { } binding || DecodeGlassTarget(binding) != request.Target ||
            value.Find("baseColorTexture") is not { } t || DecodeAsset(t) is not AssetGuid { IsNil: false } texture ||
            value.Find("factorAlpha") is not { } f || DecodeFloat(f) is not float factor ||
            !float.IsFinite(factor) || factor is < 0 or > 1 ||
            value.Find("captures") is not { IsArray: true } captures || captures.Items.Count != 2) return null;
        var normal = ReadMaterialDiagnosticFrame(captures.Items[0], "normal", request.NormalPath, observation.Extent);
        var alpha = ReadMaterialDiagnosticFrame(captures.Items[1], "blendAlpha", request.BlendAlphaPath, observation.Extent);
        if (normal is null || alpha is null || !normal.Data.View.SequenceEqual(alpha.Data.View) ||
            !normal.Data.Projection.SequenceEqual(alpha.Data.Projection)) return null;
        return new(request.Observation, request.Target, texture, factor, normal, alpha);
    }

    public static JsonValue Encode(NormalRoughnessDiagnosticRequest request) =>
        EncodeMaterialDiagnostic(request.Document, request.Apply, request.Generation, request.Camera, request.Extent,
            request.Target, request.Viewport, [request.ShadedPath, request.ShadingNormalPath, request.RoughnessPath]);

    public static JsonValue Encode(MetallicEnvironmentDiagnosticRequest request) =>
        EncodeMaterialDiagnostic(request.Document, request.Apply, request.Generation, request.Camera, request.Extent,
            request.Target, request.Viewport, [request.NormalPath, request.WithoutTargetEnvironmentSpecularPath, request.MetallicPath]);

    private static JsonValue EncodeMaterialDiagnostic(A.DocumentToken document, A.ApplyId apply, ulong generation,
        ViewportCamera camera, RenderLookExtent extent, MaterialDiagnosticTarget target, ViewportStamp? viewport, string[] paths)
    {
        var outputs = JsonValue.NewArray();
        foreach (string path in paths) outputs.Push(JsonValue.String(path));
        var value = JsonValue.NewObject().Set("document", Encode(document))
            .Set("applyId", JsonValue.String(apply.ToString())).Set("generation", JsonValue.Number(generation))
            .Set("camera", Encode(camera));
        // Keep the established pair encoder's member order. The new triplet
        // uses the canonical order emitted by the C++ codec.
        if (paths.Length == 2) value.Set("target", Encode(target));
        value.Set("extent", JsonValue.NewObject().Set("width", JsonValue.Number((ulong)extent.Width))
            .Set("height", JsonValue.Number((ulong)extent.Height)));
        if (paths.Length == 3) value.Set("target", Encode(target));
        value.Set("outputs", outputs);
        if (viewport is { } stamp) value.Set("viewport", Encode(stamp));
        return value;
    }

    public static MaterialDiagnosticRequest? DecodeMaterialDiagnosticRequest(JsonValue value) =>
        DecodeMaterialDiagnostic(value, 2) is { } parsed
            ? new(parsed.Document, parsed.Apply, parsed.Generation, parsed.Camera, parsed.Size, parsed.Target,
                parsed.Paths[0], parsed.Paths[1], parsed.Stamp) : null;

    public static NormalRoughnessDiagnosticRequest? DecodeNormalRoughnessDiagnosticRequest(JsonValue value) =>
        DecodeMaterialDiagnostic(value, 3) is { } parsed
            ? new(parsed.Document, parsed.Apply, parsed.Generation, parsed.Camera, parsed.Size, parsed.Target,
                parsed.Paths[0], parsed.Paths[1], parsed.Paths[2], parsed.Stamp) : null;

    public static MetallicEnvironmentDiagnosticRequest? DecodeMetallicEnvironmentDiagnosticRequest(JsonValue value) =>
        DecodeMaterialDiagnostic(value, 3) is { } parsed
            ? new(parsed.Document, parsed.Apply, parsed.Generation, parsed.Camera, parsed.Size, parsed.Target,
                parsed.Paths[0], parsed.Paths[1], parsed.Paths[2], parsed.Stamp) : null;

    private static (A.DocumentToken Document, A.ApplyId Apply, ulong Generation, ViewportCamera Camera,
        RenderLookExtent Size, MaterialDiagnosticTarget Target, string[] Paths, ViewportStamp? Stamp)?
        DecodeMaterialDiagnostic(JsonValue value, int pathCount)
    {
        var viewport = value.Find("viewport");
        if (!Exact(value, viewport is null ? 7 : 8) ||
            value.Find("document") is not { } d || DecodeDocumentToken(d) is not A.DocumentToken document ||
            value.Find("applyId") is not { IsString: true } a || !A.ApplyId.TryParse(a.AsString, out var apply) ||
            value.Find("generation") is not { } g || DecodeUInt64(g) is not ulong generation ||
            value.Find("camera") is not { } c || DecodeViewportCamera(c) is not { } camera ||
            value.Find("target") is not { } t || DecodeMaterialDiagnosticTarget(t) is not { } target ||
            value.Find("extent") is not { } extent || !Exact(extent, 2) ||
            extent.Find("width") is not { } w || DecodeUInt64(w) is not ulong width || width > 1920 ||
            extent.Find("height") is not { } h || DecodeUInt64(h) is not ulong height || height > 1920 ||
            value.Find("outputs") is not { IsArray: true } outputs || outputs.Items.Count != pathCount ||
            outputs.Items.Any(path => !path.IsString)) return null;
        var size = new RenderLookExtent((uint)width, (uint)height);
        var stamp = viewport is null ? null : DecodeViewportStamp(viewport);
        if (!size.IsValid || (viewport is not null && stamp?.SceneGeneration != generation)) return null;
        return (document, apply, generation, camera, size, target, outputs.Items.Select(path => path.AsString).ToArray(), stamp);
    }

    public static MaterialDiagnosticPair? DecodeMaterialDiagnosticPair(JsonValue value, MaterialDiagnosticRequest request)
    {
        if (!Exact(value, 7) || value.Find("document") is not { } doc || DecodeDocumentToken(doc) != request.Document ||
            value.Find("applyId") is not { IsString: true } a || a.AsString != request.Apply.ToString() ||
            value.Find("generation") is not { } g || DecodeUInt64(g) != request.Generation ||
            value.Find("target") is not { } t || DecodeMaterialDiagnosticTarget(t) != request.Target ||
            value.Find("texture") is not { } tex || DecodeAsset(tex) is not AssetGuid { IsNil: false } texture ||
            DecodeVector3(value.Find("factor")) is not Vector3 factor ||
            factor.X is < 0 or > 1 || factor.Y is < 0 or > 1 || factor.Z is < 0 or > 1 ||
            value.Find("captures") is not { IsArray: true } captures || captures.Items.Count != 2)
            return null;
        var normal = ReadMaterialDiagnosticFrame(captures.Items[0], "normal", request.NormalPath, request.Extent);
        var color = ReadMaterialDiagnosticFrame(captures.Items[1], "baseColor", request.BaseColorPath, request.Extent);
        if (normal is null || color is null || !normal.Data.View.SequenceEqual(color.Data.View) ||
            !normal.Data.Projection.SequenceEqual(color.Data.Projection)) return null;
        return new(request.Document, request.Apply, request.Generation, request.Target, texture, factor, normal, color);

    }

    private static FrameReport? ReadMaterialDiagnosticFrame(JsonValue entry, string role, string path, RenderLookExtent extent) =>
        Exact(entry, 2) && entry.Find("role") is { IsString: true } r && r.AsString == role &&
        entry.Find("capture") is { } c && DecodeFrameReport(c) is { Frame: 0, Applied: false, Image: { } image } frame &&
        image.Path == path && image.Width == extent.Width && image.Height == extent.Height ? frame : null;

    public static NormalRoughnessDiagnosticTriplet? DecodeNormalRoughnessDiagnosticTriplet(
        JsonValue value, NormalRoughnessDiagnosticRequest request)
    {
        if (!Exact(value, 8) || value.Find("document") is not { } doc || DecodeDocumentToken(doc) != request.Document ||
            value.Find("applyId") is not { IsString: true } a || a.AsString != request.Apply.ToString() ||
            value.Find("generation") is not { } g || DecodeUInt64(g) != request.Generation ||
            value.Find("target") is not { } t || DecodeMaterialDiagnosticTarget(t) != request.Target ||
            value.Find("normalMap") is not { } n || value.Find("packedMap") is not { } p ||
            value.Find("roughnessFactor") is not { } scalar || DecodeFloat(scalar) is not float factor ||
            !float.IsFinite(factor) || factor is < 0 or > 1 ||
            value.Find("captures") is not { IsArray: true } captures || captures.Items.Count != 3)
            return null;
        var normalMap = n.IsNull ? null : DecodeAsset(n);
        var packedMap = p.IsNull ? null : DecodeAsset(p);
        if ((!n.IsNull && normalMap is not { IsNil: false }) || (!p.IsNull && packedMap is not { IsNil: false }))
            return null;
        var shaded = ReadMaterialDiagnosticFrame(captures.Items[0], "shaded", request.ShadedPath, request.Extent);
        var normal = ReadMaterialDiagnosticFrame(captures.Items[1], "shadingNormal", request.ShadingNormalPath, request.Extent);
        var roughness = ReadMaterialDiagnosticFrame(captures.Items[2], "roughness", request.RoughnessPath, request.Extent);
        if (shaded is null || normal is null || roughness is null ||
            !shaded.Data.View.SequenceEqual(normal.Data.View) || !shaded.Data.View.SequenceEqual(roughness.Data.View) ||
            !shaded.Data.Projection.SequenceEqual(normal.Data.Projection) ||
            !shaded.Data.Projection.SequenceEqual(roughness.Data.Projection))
            return null;
        return new(request.Document, request.Apply, request.Generation, request.Target, normalMap, packedMap, factor,
            shaded, normal, roughness);
    }

    public static MetallicEnvironmentDiagnosticTriplet? DecodeMetallicEnvironmentDiagnosticTriplet(
        JsonValue value, MetallicEnvironmentDiagnosticRequest request)
    {
        if (!Exact(value, 8) || value.Find("document") is not { } doc || DecodeDocumentToken(doc) != request.Document ||
            value.Find("applyId") is not { IsString: true } a || a.AsString != request.Apply.ToString() ||
            value.Find("generation") is not { } g || DecodeUInt64(g) != request.Generation ||
            value.Find("target") is not { } t || DecodeMaterialDiagnosticTarget(t) != request.Target ||
            value.Find("environment") is not { } environment || !Exact(environment, 2) ||
            environment.Find("state") is not { IsString: true, AsString: "Ibl" or "NoEnvironment" } state ||
            environment.Find("asset") is not { } asset || value.Find("packedMap") is not { } p ||
            value.Find("metallicFactor") is not { } scalar || DecodeFloat(scalar) is not float factor ||
            !float.IsFinite(factor) || factor is < 0 or > 1 ||
            value.Find("captures") is not { IsArray: true } captures || captures.Items.Count != 3)
            return null;
        var environmentAsset = asset.IsNull ? null : DecodeAsset(asset);
        var packedMap = p.IsNull ? null : DecodeAsset(p);
        if ((!asset.IsNull && environmentAsset is not { IsNil: false }) || (!p.IsNull && packedMap is not { IsNil: false }))
            return null;
        var normal = ReadMaterialDiagnosticFrame(captures.Items[0], "normal", request.NormalPath, request.Extent);
        var control = ReadMaterialDiagnosticFrame(captures.Items[1], "withoutTargetEnvironmentSpecular",
            request.WithoutTargetEnvironmentSpecularPath, request.Extent);
        var metallic = ReadMaterialDiagnosticFrame(captures.Items[2], "metallic", request.MetallicPath, request.Extent);
        if (normal is null || control is null || metallic is null ||
            !normal.Data.View.SequenceEqual(control.Data.View) || !normal.Data.View.SequenceEqual(metallic.Data.View) ||
            !normal.Data.Projection.SequenceEqual(control.Data.Projection) || !normal.Data.Projection.SequenceEqual(metallic.Data.Projection))
            return null;
        return new(request.Document, request.Apply, request.Generation, request.Target, packedMap, factor,
            state.AsString == "Ibl", environmentAsset, normal, control, metallic);
    }

    public static JsonValue Encode(DirectionalShadowDiagnosticRequest request)
    {
        var value = JsonValue.NewObject().Set("document", Encode(request.Document))
            .Set("applyId", JsonValue.String(request.Apply.ToString())).Set("generation", JsonValue.Number(request.Generation))
            .Set("camera", Encode(request.Camera))
            .Set("extent", JsonValue.NewObject().Set("width", JsonValue.Number((ulong)request.Extent.Width))
                .Set("height", JsonValue.Number((ulong)request.Extent.Height)))
            .Set("outputs", JsonValue.NewArray().Push(JsonValue.String(request.NormalPath)).Push(JsonValue.String(request.WithoutDirectionalShadowsPath)));
        if (request.Viewport is { } viewport) value.Set("viewport", Encode(viewport));
        return value;
    }

    public static DirectionalShadowDiagnosticRequest? DecodeDirectionalShadowDiagnosticRequest(JsonValue value)
    {
        var viewport = value.Find("viewport");
        if (!Exact(value, viewport is null ? 6 : 7) ||
            value.Find("document") is not { } d || DecodeDocumentToken(d) is not A.DocumentToken document ||
            value.Find("applyId") is not { IsString: true } a || !A.ApplyId.TryParse(a.AsString, out var apply) ||
            value.Find("generation") is not { } g || DecodeUInt64(g) is not ulong generation ||
            value.Find("camera") is not { } c || DecodeViewportCamera(c) is not { } camera ||
            value.Find("extent") is not { } extent || !Exact(extent, 2) ||
            extent.Find("width") is not { } w || DecodeUInt64(w) is not ulong width || width > 1920 ||
            extent.Find("height") is not { } h || DecodeUInt64(h) is not ulong height || height > 1920 ||
            value.Find("outputs") is not { IsArray: true } outputs || outputs.Items.Count != 2 ||
            outputs.Items.Any(path => !path.IsString)) return null;
        var size = new RenderLookExtent((uint)width, (uint)height);
        var stamp = viewport is null ? null : DecodeViewportStamp(viewport);
        if (!size.IsValid || (viewport is not null && stamp?.SceneGeneration != generation)) return null;
        return new(document, apply, generation, camera, size, outputs.Items[0].AsString, outputs.Items[1].AsString, stamp);
    }

    public static DirectionalShadowDiagnosticPair? DecodeDirectionalShadowDiagnosticPair(
        JsonValue value, DirectionalShadowDiagnosticRequest request)
    {
        if (!Exact(value, 5) || value.Find("document") is not { } doc || DecodeDocumentToken(doc) != request.Document ||
            value.Find("applyId") is not { IsString: true } a || a.AsString != request.Apply.ToString() ||
            value.Find("generation") is not { } g || DecodeUInt64(g) != request.Generation ||
            value.Find("activeCamera") is not { } active || DecodeEntity(active) is not EntityGuid { IsNil: false } activeCamera ||
            value.Find("captures") is not { IsArray: true } captures || captures.Items.Count != 2)
            return null;
        var normal = Read(captures.Items[0], "normal", request.NormalPath);
        var unshadowed = Read(captures.Items[1], "withoutDirectionalShadows", request.WithoutDirectionalShadowsPath);
        if (normal is null || unshadowed is null || Json.Write(Encode(normal.Data)) != Json.Write(Encode(unshadowed.Data)) ||
            normal.Data.DirectionalLights is not [var sun] || sun.Intensity <= 0 ||
            (sun.Color.X <= 0 && sun.Color.Y <= 0 && sun.Color.Z <= 0)) return null;
        return new(request.Document, request.Apply, request.Generation, activeCamera, normal, unshadowed);

        FrameReport? Read(JsonValue entry, string role, string path) =>
            Exact(entry, 2) && entry.Find("role") is { IsString: true } r && r.AsString == role &&
            entry.Find("capture") is { } c && DecodeFrameReport(c) is { Frame: 0, Applied: false, Image: { } image } frame &&
            image.Path == path && image.Width == request.Extent.Width && image.Height == request.Extent.Height ? frame : null;
    }

    public static JsonValue Encode(RenderLookCaptureRequest request)
    {
        var looks = JsonValue.NewArray();
        foreach (var variant in new[] { request.A, request.B })
        {
            var values = JsonValue.NewArray();
            foreach (var property in variant) values.Push(Encode(property));
            looks.Push(values);
        }
        var encoded = JsonValue.NewObject().Set("guard", Encode(request.Guard))
            .Set("applyId", JsonValue.String(request.Apply.ToString())).Set("generation", JsonValue.Number(request.Generation))
            .Set("camera", Encode(request.Camera)).Set("looks", looks)
            .Set("outputs", JsonValue.NewArray().Push(JsonValue.String(request.OutputA)).Push(JsonValue.String(request.OutputB)));
        if (request.Extent != RenderLookExtent.Default)
            encoded.Set("extent", JsonValue.NewObject().Set("width", JsonValue.Number((ulong)request.Extent.Width))
                .Set("height", JsonValue.Number((ulong)request.Extent.Height)));
        return encoded;
    }

    public static RenderLookCaptureRequest? DecodeRenderLookCaptureRequest(JsonValue request)
    {
        var extent = request.Find("extent");
        var size = RenderLookExtent.Default;
        if (extent is not null)
        {
            if (!Exact(extent, 2) || extent.Find("width") is not { } w || extent.Find("height") is not { } h ||
                DecodeUInt64(w) is not ulong width || DecodeUInt64(h) is not ulong height || width > 1920 || height > 1920)
                return null;
            size = new((uint)width, (uint)height);
            if (!size.IsValid) return null;
        }
        if (!Exact(request, extent is null ? 6 : 7) || request.Find("guard") is not { } guardValue ||
            DecodeAuthoringCommand(guardValue) is not A.RequireRenderLookDocument guard ||
            request.Find("applyId") is not { IsString: true } applyValue ||
            !A.ApplyId.TryParse(applyValue.AsString, out var apply) ||
            request.Find("generation") is not { } generationValue || DecodeUInt64(generationValue) is not ulong generation ||
            request.Find("camera") is not { } cameraValue || DecodeViewportCamera(cameraValue) is not { } camera ||
            request.Find("looks") is not { IsArray: true } looks || looks.Items.Count != 2 ||
            request.Find("outputs") is not { IsArray: true } outputs || outputs.Items.Count != 2 ||
            !outputs.Items.All(path => path.IsString && path.AsString.Length is > 0 and <= 2048)) return null;
        var variants = new List<A.SetProperty>[2];
        for (int i = 0; i < 2; i++)
        {
            var list = looks.Items[i];
            if (!list.IsArray || list.Items.Count != 8 + 3 * guard.Basis.LightRoster.Count) return null;
            variants[i] = new List<A.SetProperty>(list.Items.Count);
            foreach (var entry in list.Items)
            {
                if (DecodeAuthoringCommand(entry) is not A.SetProperty write) return null;
                variants[i].Add(write);
            }
        }
        return new RenderLookCaptureRequest(guard, apply, generation, camera, variants[0], variants[1],
            outputs.Items[0].AsString, outputs.Items[1].AsString) { Extent = size };
    }

    public static RenderLookCapturedPair? DecodeRenderLookCapturedPair(JsonValue result, RenderLookCaptureRequest request)
    {
        if (!Exact(result, 5) || result.Find("document") is not { } doc ||
            DecodeDocumentToken(doc) != request.Guard.ExpectedDocument ||
            result.Find("activeCamera") is not { } camera || DecodeEntity(camera) != request.Guard.Basis.ActiveCamera ||
            result.Find("applyId") is not { IsString: true } apply || apply.AsString != request.Apply.ToString() ||
            result.Find("generation") is not { } generation || DecodeUInt64(generation) != request.Generation ||
            result.Find("variants") is not { IsArray: true } variants || variants.Items.Count != 2) return null;
        var a = Variant(variants.Items[0], "A", request.OutputA, request.A);
        var b = Variant(variants.Items[1], "B", request.OutputB, request.B);
        return a is not null && b is not null ? new RenderLookCapturedPair(a, b,
            request.Guard.ExpectedDocument, request.Apply, request.Generation, request.Guard.Basis.ActiveCamera) : null;

        FrameReport? Variant(JsonValue row, string role, string path, IReadOnlyList<A.SetProperty> expected)
        {
            if (!Exact(row, 3) || row.Find("role") is not { IsString: true } side || side.AsString != role ||
                row.Find("capture") is not { } capture ||
                DecodeFrameReport(capture) is not { Frame: 0, Applied: false, Image: { } image } report ||
                image.Path != path || image.Width != request.Extent.Width || image.Height != request.Extent.Height ||
                row.Find("values") is not { IsArray: true } values || values.Items.Count != expected.Count) return null;
            return values.Items.Select(DecodeAuthoringCommand).SequenceEqual(expected) ? report : null;
        }
    }

    public static MaterialBindingPickError? DecodeGlassBindingError(JsonValue value) =>
        DecodeName<MaterialBindingPickError>(value) is { } error &&
        error != MaterialBindingPickError.RpcFailure
            ? error : null;

    public static RenderLookCaptureError? DecodeRenderLookCaptureError(JsonValue value) =>
        DecodeName<RenderLookCaptureError>(value) is { } error && error != RenderLookCaptureError.OutcomeUnknown ? error : null;

    public static JsonValue Encode(StepRequest request) =>
        JsonValue.NewObject().Set("frames", JsonValue.Number((ulong)request.Frames))
            .Set("image", request.ImagePath is string path ? JsonValue.String(path) : JsonValue.Null())
            .Set("withOverlay", JsonValue.Bool(request.WithOverlay));

    public static StepRequest? DecodeStepRequest(JsonValue value)
    {
        JsonValue? frames = value.Find("frames");
        JsonValue? image = value.Find("image");
        if (frames is null || image is null || !(image.IsNull || image.IsString)) return null;
        if (DecodeUInt64(frames) is not ulong n || n > uint.MaxValue) return null;
        // Plan 0066 P2: absent from a client older than the overlay.
        JsonValue? withOverlay = value.Find("withOverlay");
        if (withOverlay is not null && !withOverlay.IsBool) return null;
        return new StepRequest((uint)n, image.IsString ? image.AsString : null, withOverlay?.AsBool ?? false);
    }

    public static JsonValue EncodeRenderDocCaptureError(RenderDocCaptureError error) =>
        JsonValue.String(error.ToString());

    public static RenderDocCaptureError? DecodeRenderDocCaptureError(JsonValue value) =>
        DecodeName<RenderDocCaptureError>(value);

    public static JsonValue Encode(RenderDocCaptureRequest request) =>
        JsonValue.NewObject()
            .Set("outputPathPrefix", request.OutputPathPrefix is string prefix ? JsonValue.String(prefix) : JsonValue.Null())
            .Set("title", request.Title is string title ? JsonValue.String(title) : JsonValue.Null())
            .Set("withOverlay", JsonValue.Bool(request.WithOverlay));

    public static RenderDocCaptureRequest? DecodeRenderDocCaptureRequest(JsonValue value)
    {
        if (!value.IsObject) return null;
        string? prefix = null;
        if (value.Find("outputPathPrefix") is JsonValue p)
        {
            if (p.IsString) prefix = p.AsString;
            else if (!p.IsNull) return null;
        }
        string? title = null;
        if (value.Find("title") is JsonValue t)
        {
            if (t.IsString) title = t.AsString;
            else if (!t.IsNull) return null;
        }
        bool withOverlay = false;
        if (value.Find("withOverlay") is JsonValue o)
        {
            if (!o.IsBool) return null;
            withOverlay = o.AsBool;
        }
        return new RenderDocCaptureRequest(prefix, title, withOverlay);
    }

    public static JsonValue Encode(RenderDocCaptureReport report) =>
        JsonValue.NewObject()
            .Set("path", JsonValue.String(report.Path))
            .Set("frame", JsonValue.Number(report.Frame))
            .Set("sceneGeneration", JsonValue.Number(report.SceneGeneration));

    public static RenderDocCaptureReport? DecodeRenderDocCaptureReport(JsonValue value)
    {
        if (value.Find("path") is not { IsString: true } path || string.IsNullOrEmpty(path.AsString) ||
            value.Find("frame") is not JsonValue f || DecodeUInt64(f) is not ulong frame ||
            value.Find("sceneGeneration") is not JsonValue g || DecodeUInt64(g) is not ulong generation)
            return null;
        return new RenderDocCaptureReport(path.AsString, frame, generation);
    }

    public static JsonValue Encode(FrameData data)
    {
        JsonValue directional = JsonValue.NewArray();
        foreach (FrameDirectionalLight light in data.DirectionalLights)
        {
            directional.Push(JsonValue.NewObject().Set("direction", EncodeFloats(light.Direction))
                .Set("color", EncodeFloats(light.Color)).Set("intensity", EncodeFloat(light.Intensity)));
        }
        JsonValue points = JsonValue.NewArray();
        foreach (FramePointLight light in data.PointLights)
        {
            points.Push(JsonValue.NewObject().Set("position", EncodeFloats(light.Position))
                .Set("color", EncodeFloats(light.Color)).Set("intensity", EncodeFloat(light.Intensity))
                .Set("range", EncodeFloat(light.Range)));
        }
        JsonValue output = JsonValue.NewObject().Set("directionalLights", directional).Set("pointLights", points)
            .Set("view", EncodeFloats(data.View)).Set("projection", EncodeFloats(data.Projection))
            .Set("drawItemCount", JsonValue.Number(data.DrawItemCount));
        if (data.ExposureCompensationEv is float exposure && float.IsFinite(exposure))
            output.Set("exposureCompensationEv", EncodeFloat(exposure));
        return output;
    }

    public static FrameData? DecodeFrameData(JsonValue value)
    {
        JsonValue? directional = value.Find("directionalLights");
        JsonValue? points = value.Find("pointLights");
        JsonValue? drawItems = value.Find("drawItemCount");
        if (directional is null || !directional.IsArray || points is null || !points.IsArray || drawItems is null) return null;
        var directionalLights = new List<FrameDirectionalLight>();
        foreach (JsonValue l in directional.Items)
        {
            if (DecodeVector3(l.Find("direction")) is not Vector3 direction || DecodeVector3(l.Find("color")) is not Vector3 color ||
                l.Find("intensity") is not JsonValue i || DecodeFloat(i) is not float intensity)
            {
                return null;
            }
            directionalLights.Add(new FrameDirectionalLight(direction, color, intensity));
        }
        var pointLights = new List<FramePointLight>();
        foreach (JsonValue l in points.Items)
        {
            if (DecodeVector3(l.Find("position")) is not Vector3 position || DecodeVector3(l.Find("color")) is not Vector3 color ||
                l.Find("intensity") is not JsonValue i || DecodeFloat(i) is not float intensity ||
                l.Find("range") is not JsonValue r || DecodeFloat(r) is not float range)
            {
                return null;
            }
            pointLights.Add(new FramePointLight(position, color, intensity, range));
        }
        if (value.Find("view") is not JsonValue viewValue || DecodeFloats(viewValue, 16) is not float[] view ||
            value.Find("projection") is not JsonValue projectionValue ||
            DecodeFloats(projectionValue, 16) is not float[] projection || DecodeUInt64(drawItems) is not ulong count)
        {
            return null;
        }
        float? exposure = null;
        if (value.Find("exposureCompensationEv") is JsonValue rawExposure)
        {
            exposure = DecodeFloat(rawExposure);
            if (exposure is not float finite || !float.IsFinite(finite)) return null;
        }
        return new FrameData(directionalLights, pointLights, view, projection, count) { ExposureCompensationEv = exposure };
    }

    public static JsonValue Encode(FrameReport report)
    {
        JsonValue output = JsonValue.NewObject().Set("frame", JsonValue.Number(report.Frame))
            .Set("applied", JsonValue.Bool(report.Applied)).Set("data", Encode(report.Data));
        if (report.Image is CapturedImage image)
        {
            output.Set("image", JsonValue.NewObject().Set("path", JsonValue.String(image.Path))
                .Set("width", JsonValue.Number((ulong)image.Width)).Set("height", JsonValue.Number((ulong)image.Height)));
        }
        else
        {
            output.Set("image", JsonValue.Null());
        }
        return output;
    }

    public static FrameReport? DecodeFrameReport(JsonValue value)
    {
        JsonValue? frame = value.Find("frame");
        JsonValue? applied = value.Find("applied");
        JsonValue? data = value.Find("data");
        JsonValue? image = value.Find("image");
        if (frame is null || applied is null || !applied.IsBool || data is null || image is null) return null;
        if (DecodeUInt64(frame) is not ulong f || DecodeFrameData(data) is not FrameData d) return null;
        CapturedImage? captured = null;
        if (!image.IsNull)
        {
            JsonValue? path = image.Find("path");
            JsonValue? width = image.Find("width");
            JsonValue? height = image.Find("height");
            if (path is null || !path.IsString || width is null || height is null) return null;
            if (DecodeUInt64(width) is not ulong w || DecodeUInt64(height) is not ulong h || w > uint.MaxValue ||
                h > uint.MaxValue)
            {
                return null;
            }
            captured = new CapturedImage(path.AsString, (uint)w, (uint)h);
        }
        return new FrameReport(f, applied.AsBool, d, captured);
    }

    private static string SeverityName(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Warning => "warning",
        DiagnosticSeverity.Error => "error",
        _ => "fatal",
    };

    public static JsonValue Encode(DiagnosticBatch batch)
    {
        JsonValue entries = JsonValue.NewArray();
        foreach (Diagnostic record in batch.Entries)
        {
            entries.Push(JsonValue.NewObject().Set("sequence", JsonValue.Number(record.Sequence))
                .Set("severity", JsonValue.String(SeverityName(record.Severity))).Set("message", JsonValue.String(record.Message)));
        }
        return JsonValue.NewObject().Set("entries", entries).Set("latest", JsonValue.Number(batch.Latest))
            .Set("dropped", JsonValue.Number(batch.Dropped));
    }

    public static DiagnosticBatch? DecodeDiagnosticBatch(JsonValue value)
    {
        JsonValue? entries = value.Find("entries");
        JsonValue? latest = value.Find("latest");
        JsonValue? dropped = value.Find("dropped");
        if (entries is null || !entries.IsArray || latest is null || dropped is null) return null;
        var records = new List<Diagnostic>();
        foreach (JsonValue r in entries.Items)
        {
            JsonValue? sequence = r.Find("sequence");
            JsonValue? severity = r.Find("severity");
            JsonValue? message = r.Find("message");
            if (sequence is null || severity is null || !severity.IsString || message is null || !message.IsString) return null;
            DiagnosticSeverity? level = null;
            foreach (DiagnosticSeverity candidate in Enum.GetValues<DiagnosticSeverity>())
            {
                if (severity.AsString == SeverityName(candidate)) level = candidate;
            }
            if (DecodeUInt64(sequence) is not ulong s || level is not DiagnosticSeverity l) return null;
            records.Add(new Diagnostic(s, l, message.AsString));
        }
        if (DecodeUInt64(latest) is not ulong lt || DecodeUInt64(dropped) is not ulong d) return null;
        return new DiagnosticBatch(records, lt, d);
    }

    // --- The Viewport camera and the ray-cast (Spec 0064 / ADR-0128).

    public static JsonValue Encode(ViewportCamera camera) =>
        JsonValue.NewObject().Set("worldMatrix", EncodeFloats(camera.WorldMatrix))
            .Set("fovYRadians", EncodeFloat(camera.FovYRadians)).Set("nearZ", EncodeFloat(camera.NearZ))
            .Set("farZ", EncodeFloat(camera.FarZ));

    public static ViewportCamera? DecodeViewportCamera(JsonValue value)
    {
        if (!value.IsObject || value.Find("worldMatrix") is not JsonValue matrixValue ||
            DecodeFloats(matrixValue, 16) is not float[] matrix || value.Find("fovYRadians") is not JsonValue fov ||
            value.Find("nearZ") is not JsonValue nearZ || value.Find("farZ") is not JsonValue farZ ||
            DecodeFloat(fov) is not float f || DecodeFloat(nearZ) is not float n || DecodeFloat(farZ) is not float r)
        {
            return null;
        }
        return new ViewportCamera(matrix, f, n, r);
    }

    public static JsonValue Encode(ViewportNavigation value)
    {
        JsonValue bounds = JsonValue.NewArray();
        foreach (ViewportBounds bound in value.Bounds)
        {
            bounds.Push(JsonValue.NewObject().Set("entity", Encode(bound.Entity))
                .Set("kind", JsonValue.String(bound.Kind == ViewportBoundsKind.Mesh ? "mesh" : "origin"))
                .Set("min", EncodeFloats(bound.Min)).Set("max", EncodeFloats(bound.Max)));
        }
        return JsonValue.NewObject().Set("sceneGeneration", JsonValue.Number(value.SceneGeneration))
            .Set("sceneCamera", Encode(value.SceneCamera)).Set("bounds", bounds);
    }

    public static JsonValue Encode(ViewportNavigationFailure failure)
    {
        JsonValue error = JsonValue.NewObject().Set("code", JsonValue.String(failure.Code.ToString()));
        return failure.Target is EntityGuid target ? error.Set("target", Encode(target)) : error;
    }

    public static ViewportNavigation? DecodeViewportNavigation(JsonValue value)
    {
        if (!value.IsObject || value.Members.Count != 3 ||
            value.Find("sceneGeneration") is not JsonValue generationValue || DecodeUInt64(generationValue) is not ulong generation ||
            value.Find("sceneCamera") is not JsonValue cameraValue || DecodeViewportCamera(cameraValue) is not ViewportCamera camera ||
            !(camera.NearZ > 0 && camera.FarZ > camera.NearZ && camera.FovYRadians > 0 && camera.FovYRadians < 3.1415926f) ||
            !float.IsFinite(camera.FarZ) ||
            value.Find("bounds") is not { IsArray: true } items || items.Items.Count > ViewportNavigation.MaxTargets) return null;
        foreach (float element in camera.WorldMatrix) if (!float.IsFinite(element)) return null;
        static bool Finite(Vector3 point) => float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
        var bounds = new List<ViewportBounds>(items.Items.Count);
        foreach (JsonValue item in items.Items)
        {
            if (!item.IsObject || item.Members.Count != 4 ||
                item.Find("entity") is not JsonValue entityValue || DecodeEntity(entityValue) is not EntityGuid entity ||
                item.Find("kind") is not { IsString: true } kind || kind.AsString is not ("mesh" or "origin") ||
                DecodeVector3(item.Find("min")) is not Vector3 min || DecodeVector3(item.Find("max")) is not Vector3 max ||
                !Finite(min) || !Finite(max) || min.X > max.X || min.Y > max.Y || min.Z > max.Z || (kind.AsString == "origin" && min != max))
                return null;
            bounds.Add(new ViewportBounds(entity, kind.AsString == "mesh" ? ViewportBoundsKind.Mesh : ViewportBoundsKind.Origin, min, max));
        }
        return new ViewportNavigation(generation, camera, bounds);
    }

    public static ViewportNavigationResult? DecodeViewportNavigationResponse(JsonValue response, IReadOnlyList<EntityGuid> targets)
    {
        JsonValue? result = response.Find("result"), error = response.Find("error");
        if (result is null && error is not null)
        {
            if (error.Find("code") is not { IsString: true } code || error.Find("message") is not { IsString: true } message)
                return null;
            return new(null, code.AsString == "BadRequest" && message.AsString == "unknown method control.viewportNavigation"
                ? new(ViewportNavigationError.Unsupported) : new(ViewportNavigationError.RpcFailure, Detail: code.AsString + ": " + message.AsString));
        }
        if (error is not null || result is not { IsObject: true } || result.Members.Count != 1) return null;
        if (result.Find("ok") is JsonValue ok)
        {
            if (DecodeViewportNavigation(ok) is not ViewportNavigation value || value.Bounds.Count != targets.Count) return null;
            for (int i = 0; i < targets.Count; ++i)
                if (targets[i] != value.Bounds[i].Entity) return null;
            return new(value, null);
        }
        if (result.Find("err") is not { IsObject: true } failure ||
            failure.Find("code") is not { IsString: true } name ||
            !Enum.TryParse(name.AsString, out ViewportNavigationError refusal) ||
            refusal == ViewportNavigationError.RpcFailure || name.AsString != refusal.ToString() || !Enum.IsDefined(refusal))
            return null;
        bool needsTarget = refusal is ViewportNavigationError.TargetUnavailable or ViewportNavigationError.GeometryUnavailable or ViewportNavigationError.InvalidBounds;
        if (failure.Members.Count != (needsTarget ? 2 : 1)) return null;
        if (!needsTarget) return new(null, new(refusal));
        if (failure.Find("target") is not JsonValue id || DecodeEntity(id) is not EntityGuid target) return null;
        foreach (EntityGuid requested in targets)
            if (requested == target) return new(null, new(refusal, target));
        return null;
    }

    public static JsonValue Encode(Ray ray) =>
        JsonValue.NewObject().Set("origin", EncodeFloats(ray.Origin)).Set("direction", EncodeFloats(ray.Direction));

    public static Ray? DecodeRay(JsonValue value)
    {
        if (!value.IsObject || DecodeVector3(value.Find("origin")) is not Vector3 origin ||
            DecodeVector3(value.Find("direction")) is not Vector3 direction)
        {
            return null;
        }
        return new Ray(origin, direction);
    }

    public static JsonValue Encode(RayHit hit) =>
        JsonValue.NewObject().Set("entity", Encode(hit.Entity)).Set("distance", EncodeFloat(hit.Distance));

    public static RayHit? DecodeRayHit(JsonValue value)
    {
        if (!value.IsObject || value.Find("entity") is not JsonValue entity || DecodeEntity(entity) is not EntityGuid e ||
            value.Find("distance") is not JsonValue distance || DecodeFloat(distance) is not float d)
        {
            return null;
        }
        return new RayHit(e, d);
    }

    // --- In-band results: {"ok":<value>} / {"err":"<name>"}.

    public static JsonValue EncodeGiControlError(GiControlError error) => JsonValue.String(error.ToString());

    public static GiControlError? DecodeGiControlError(JsonValue value) =>
        value.IsString && Enum.TryParse(value.AsString, out GiControlError parsed) &&
        parsed.ToString() == value.AsString && Enum.IsDefined(parsed)
            ? parsed : null;

    public static JsonValue Encode(GiState state) => JsonValue.NewObject()
        .Set("deferredActive", JsonValue.Bool(state.DeferredActive))
        .Set("qualityTier", JsonValue.Number(state.QualityTier))
        .Set("diffuseMode", JsonValue.Number(state.DiffuseMode))
        .Set("specularMode", JsonValue.Number(state.SpecularMode))
        .Set("debugView", JsonValue.Number(state.DebugView))
        .Set("activeFlags", JsonValue.Number(state.ActiveFlags))
        .Set("diffuseGiVramBytes", JsonValue.Number(state.DiffuseGiVramBytes))
        .Set("specularGiVramBytes", JsonValue.Number(state.SpecularGiVramBytes))
        .Set("nearRomaResolution", JsonValue.Number(state.NearRomaResolution))
        .Set("nearSurfaceRecords", JsonValue.Number(state.NearSurfaceRecords))
        .Set("farSurfaceRecords", JsonValue.Number(state.FarSurfaceRecords))
        .Set("farFieldDimX", JsonValue.Number(state.FarFieldDimX))
        .Set("farFieldDimZ", JsonValue.Number(state.FarFieldDimZ))
        .Set("farFieldSlots", JsonValue.Number(state.FarFieldSlots))
        .Set("surfelCapacity", JsonValue.Number(state.SurfelCapacity))
        .Set("areaLightCount", JsonValue.Number(state.AreaLightCount));

    public static GiState? DecodeGiState(JsonValue value)
    {
        if (!Exact(value, 16)) return null;
        if (value.Find("deferredActive") is not { IsBool: true } def) return null;
        static bool ReadU32(JsonValue obj, string key, out uint val)
        {
            val = 0;
            if (obj.Find(key) is not JsonValue v || DecodeUInt64(v) is not ulong n || n > uint.MaxValue) return false;
            val = (uint)n;
            return true;
        }
        static bool ReadU64(JsonValue obj, string key, out ulong val)
        {
            val = 0;
            if (obj.Find(key) is not JsonValue v || DecodeUInt64(v) is not ulong n) return false;
            val = n;
            return true;
        }
        if (!ReadU32(value, "qualityTier", out uint qt) || !ReadU32(value, "diffuseMode", out uint dm) ||
            !ReadU32(value, "specularMode", out uint sm) || !ReadU32(value, "debugView", out uint dv) ||
            !ReadU32(value, "activeFlags", out uint af) || !ReadU64(value, "diffuseGiVramBytes", out ulong dVram) ||
            !ReadU64(value, "specularGiVramBytes", out ulong sVram) || !ReadU32(value, "nearRomaResolution", out uint roma) ||
            !ReadU32(value, "nearSurfaceRecords", out uint nearRec) || !ReadU32(value, "farSurfaceRecords", out uint farRec) ||
            !ReadU32(value, "farFieldDimX", out uint ffX) || !ReadU32(value, "farFieldDimZ", out uint ffZ) ||
            !ReadU32(value, "farFieldSlots", out uint ffSlots) || !ReadU32(value, "surfelCapacity", out uint surfelCap) ||
            !ReadU32(value, "areaLightCount", out uint areaCount))
        {
            return null;
        }
        return new GiState(def.AsBool, qt, dm, sm, dv, af, dVram, sVram, roma, nearRec, farRec, ffX, ffZ, ffSlots,
            surfelCap, areaCount);
    }

    public static JsonValue Encode(SetGiViewRequest request)
    {
        var obj = JsonValue.NewObject();
        if (request.DebugView is uint dv) obj.Set("debugView", JsonValue.Number(dv));
        if (request.QualityTier is uint qt) obj.Set("qualityTier", JsonValue.Number(qt));
        return obj;
    }

    public static SetGiViewRequest? DecodeSetGiViewRequest(JsonValue value)
    {
        if (!value.IsObject) return null;
        uint? dv = null, qt = null;
        int count = 0;
        if (value.Find("debugView") is JsonValue dvVal)
        {
            if (DecodeUInt64(dvVal) is not ulong n || n > uint.MaxValue) return null;
            dv = (uint)n;
            ++count;
        }
        if (value.Find("qualityTier") is JsonValue qtVal)
        {
            if (DecodeUInt64(qtVal) is not ulong n || n > uint.MaxValue) return null;
            qt = (uint)n;
            ++count;
        }
        return value.Members.Count == count ? new SetGiViewRequest(dv, qt) : null;
    }

    public static JsonValue Ok(JsonValue value) => JsonValue.NewObject().Set("ok", value);
    public static JsonValue Err(JsonValue name) => JsonValue.NewObject().Set("err", name);
}
