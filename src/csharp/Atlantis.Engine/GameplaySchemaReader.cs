using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Atlantis.Engine;

public sealed record GameplaySchemaDocument(string Schema, IReadOnlyList<ComponentLayoutDescriptor> Components);

// Pure-BCL PE metadata reader extracting static atlantis.gameplay_schema/1 without loading user assemblies (Spec 0209 R3, ADR 0250).
public static class GameplaySchemaReader
{
    public const string MetadataKey = "Atlantis.GameplaySchema";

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

    public static GameplaySchemaDocument ReadFromAssemblyPe(string assemblyPath)
    {
        if (!TryReadRawSchemaFromAssemblyPe(assemblyPath, out string? raw) || string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidDataException(
                $"Assembly '{assemblyPath}' does not contain [assembly: AssemblyMetadata(\"{MetadataKey}\", ...)].");
        }
        return Parse(raw!);
    }

    public static GameplaySchemaDocument Parse(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
            throw new FormatException("Empty gameplay schema JSON.");

        using JsonDocument doc = JsonDocument.Parse(schemaJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("Gameplay schema root must be a JSON object.");

        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != ComponentLayout.SchemaId)
            throw new FormatException($"Expected gameplay schema '{ComponentLayout.SchemaId}'.");

        if (!root.TryGetProperty("components", out JsonElement compsEl) || compsEl.ValueKind != JsonValueKind.Array)
            throw new FormatException("Gameplay schema missing 'components' array.");

        var components = new List<ComponentLayoutDescriptor>();
        foreach (JsonElement compEl in compsEl.EnumerateArray())
        {
            string name = compEl.GetProperty("name").GetString()
                ?? throw new FormatException("Component missing 'name'.");
            string typeIdHex = compEl.GetProperty("typeId").GetString()
                ?? throw new FormatException($"Component '{name}' missing 'typeId'.");
            if (!typeIdHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(typeIdHex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong typeId))
            {
                throw new FormatException($"Component '{name}' has invalid typeId '{typeIdHex}'.");
            }
            int sizeBytes = compEl.GetProperty("sizeBytes").GetInt32();
            int alignmentBytes = compEl.GetProperty("alignmentBytes").GetInt32();

            var fields = new List<ComponentFieldDescriptor>();
            foreach (JsonElement fieldEl in compEl.GetProperty("fields").EnumerateArray())
            {
                string fname = fieldEl.GetProperty("name").GetString()
                    ?? throw new FormatException($"Field in '{name}' missing 'name'.");
                string kindText = fieldEl.GetProperty("kind").GetString()
                    ?? throw new FormatException($"Field '{name}.{fname}' missing 'kind'.");
                if (!Enum.TryParse(kindText, ignoreCase: false, out ComponentFieldKind kind))
                    throw new FormatException($"Unknown ComponentFieldKind '{kindText}' in '{name}.{fname}'.");

                fields.Add(new ComponentFieldDescriptor(
                    fname,
                    kind,
                    fieldEl.GetProperty("offsetBytes").GetInt32(),
                    fieldEl.GetProperty("sizeBytes").GetInt32(),
                    fieldEl.GetProperty("alignmentBytes").GetInt32()));
            }
            components.Add(new ComponentLayoutDescriptor(name, typeId, sizeBytes, alignmentBytes, fields));
        }
        return new GameplaySchemaDocument(ComponentLayout.SchemaId, components);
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
