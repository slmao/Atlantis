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
