using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.ComponentsCli;

// Shared zero-load offline validator and manifest stager for atlantis.scene_components/1 (Spec 0218 R2/R5).
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] != "validate")
        {
            Console.Error.WriteLine("usage: Atlantis.ComponentsCli validate --project-root <dir> --scene-index <file> [--schema-assembly <dll>] [--stage-root <dir>] [--manifest-out <file>] [--impact <entity-guid>] [--json]");
            return 2;
        }

        string? projectRoot = null;
        string? sceneIndexPath = null;
        string? schemaAssembly = null;
        string? stageRoot = null;
        string? manifestOut = null;
        string? impactQuery = null;
        bool jsonOut = false;

        for (int i = 1; i < args.Length; ++i)
        {
            string a = args[i];
            if (a == "--project-root" && i + 1 < args.Length) projectRoot = args[++i];
            else if (a == "--scene-index" && i + 1 < args.Length) sceneIndexPath = args[++i];
            else if (a == "--schema-assembly" && i + 1 < args.Length) schemaAssembly = args[++i];
            else if (a == "--stage-root" && i + 1 < args.Length) stageRoot = args[++i];
            else if (a == "--manifest-out" && i + 1 < args.Length) manifestOut = args[++i];
            else if (a == "--impact" && i + 1 < args.Length) impactQuery = args[++i];
            else if (a == "--json") jsonOut = true;
            else
            {
                Console.Error.WriteLine($"Atlantis.ComponentsCli: unknown or incomplete option '{a}'");
                return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(sceneIndexPath))
        {
            Console.Error.WriteLine("Atlantis.ComponentsCli: --project-root and --scene-index are required.");
            return 2;
        }

        var diags = new List<SceneComponentDiagnostic>();
        var impacts = new List<ImpactEntry>();
        Dictionary<AssetGuid, List<SceneManifestEntityEntry>> sceneIndex;
        try
        {
            sceneIndex = LoadSceneIndex(sceneIndexPath);
        }
        catch (Exception ex)
        {
            diags.Add(new SceneComponentDiagnostic("GSC001", "error", sceneIndexPath, null, null, null, "", $"Failed to load scene index: {ex.Message}"));
            EmitOutput(jsonOut, false, diags, impacts, 0, null);
            return 1;
        }

        // Discover source sidecars under <project-root>/gameplay/scenes/.
        string sourceScenesDir = Path.Combine(projectRoot, "gameplay", "scenes");
        var sidecarFiles = new Dictionary<AssetGuid, (string DiskPath, string LogicalPath)>();
        bool hasAnySidecars = false;
        if (Directory.Exists(sourceScenesDir))
        {
            string[] allFiles = Directory.GetFiles(sourceScenesDir, "*", SearchOption.TopDirectoryOnly);
            Array.Sort(allFiles, StringComparer.OrdinalIgnoreCase);
            foreach (string file in allFiles)
            {
                string fileName = Path.GetFileName(file);
                string logical = "gameplay/scenes/" + fileName;
                if (!fileName.EndsWith(".components.json", StringComparison.Ordinal))
                {
                    hasAnySidecars = true;
                    diags.Add(new SceneComponentDiagnostic("GSC002", "error", logical, null, null, null, "",
                        $"Unexpected file '{fileName}' in gameplay/scenes/ (expected '<scene-guid>.components.json')."));
                    continue;
                }
                hasAnySidecars = true;
                string stem = fileName.Substring(0, fileName.Length - ".components.json".Length);
                if (!SceneComponents.TryParseStrictGuid(stem, out Guid rawGuid) || rawGuid == Guid.Empty)
                {
                    diags.Add(new SceneComponentDiagnostic("GSC002", "error", logical, null, null, null, "",
                        $"Component sidecar filename '{fileName}' does not start with a valid non-nil canonical GUID."));
                    continue;
                }
                AssetGuid sceneGuid = AssetGuid.Parse(rawGuid.ToString("D"));
                string canonicalFileName = sceneGuid.ToString().ToLowerInvariant() + ".components.json";
                if (!string.Equals(fileName, canonicalFileName, StringComparison.Ordinal))
                {
                    diags.Add(new SceneComponentDiagnostic("GSC002", "error", logical, sceneGuid.ToString(), null, null, "",
                        $"Sidecar filename '{fileName}' must use lowercase canonical GUID '{canonicalFileName}'."));
                    continue;
                }
                if (!sceneIndex.ContainsKey(sceneGuid))
                {
                    diags.Add(new SceneComponentDiagnostic("GSC002", "error", logical, sceneGuid.ToString(), null, null, "",
                        $"Orphan component sidecar '{logical}': scene '{sceneGuid}' is not declared in asset_catalog.txt."));
                    continue;
                }
                if (!sidecarFiles.TryAdd(sceneGuid, (file, logical)))
                {
                    diags.Add(new SceneComponentDiagnostic("GSC002", "error", logical, sceneGuid.ToString(), null, null, "",
                        $"Duplicate component sidecar mapping for scene '{sceneGuid}'."));
                }
            }
        }

        // Load zero-load PE GameplaySchema if sidecars exist (or assembly provided).
        GameplaySchemaDocument? schemaDoc = null;
        if (hasAnySidecars)
        {
            if (string.IsNullOrWhiteSpace(schemaAssembly) || !File.Exists(schemaAssembly))
            {
                diags.Add(new SceneComponentDiagnostic("GSC006", "error", schemaAssembly ?? "", null, null, null, "",
                    "Gameplay assembly with PE Atlantis.GameplaySchema metadata not found; run 'atlantis_project build' first."));
            }
            else if (!GameplaySchemaReader.TryReadRawSchemaFromAssemblyPe(schemaAssembly, out string? rawSchema) || string.IsNullOrWhiteSpace(rawSchema))
            {
                // Built assembly without user [AtlantisComponent] types still supports built-in engine components (Spec 0221 R2).
                schemaDoc = BuiltInComponents.SchemaDocument;
            }
            else
            {
                try
                {
                    schemaDoc = BuiltInComponents.MergeIntoSchema(GameplaySchemaReader.Parse(rawSchema!));
                }
                catch (InvalidOperationException ex)
                {
                    diags.Add(new SceneComponentDiagnostic("GSC004", "error", schemaAssembly, null, null, null, "",
                        $"Schema collision with built-in engine components in '{schemaAssembly}': {ex.Message}"));
                }
                catch (Exception ex)
                {
                    diags.Add(new SceneComponentDiagnostic("GSC006", "error", schemaAssembly, null, null, null, "",
                        $"Malformed PE GameplaySchema in '{schemaAssembly}': {ex.Message}"));
                }
            }
        }

        EntityGuid? impactTarget = null;
        if (!string.IsNullOrWhiteSpace(impactQuery) && SceneComponents.TryParseStrictGuid(impactQuery.Trim(), out Guid rawImpact) && rawImpact != Guid.Empty)
            impactTarget = EntityGuid.Parse(rawImpact.ToString("D"));

        var validatedDocs = new Dictionary<AssetGuid, (SceneComponentsDocument Doc, string CanonicalJson, string LogicalPath)>();
        var usedTypes = new HashSet<string>(StringComparer.Ordinal);

        if (schemaDoc is not null)
        {
            var orderedSidecars = new List<AssetGuid>(sidecarFiles.Keys);
            orderedSidecars.Sort(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));

            foreach (AssetGuid sg in orderedSidecars)
            {
                (string diskPath, string logicalPath) = sidecarFiles[sg];
                List<SceneManifestEntityEntry> entEntries = sceneIndex[sg];
                var entitySet = new HashSet<EntityGuid>(entEntries.Count);
                foreach (SceneManifestEntityEntry e in entEntries) entitySet.Add(e.Guid);

                string rawText = File.ReadAllText(diskPath, Encoding.UTF8);
                SceneComponentParseResult parsed = SceneComponents.ParseAndValidate(rawText, logicalPath, schemaDoc, entitySet, sg);
                if (!parsed.IsOk)
                {
                    diags.AddRange(parsed.Diagnostics);
                    continue;
                }

                SceneComponentsDocument doc = parsed.Document!;
                string canonical = SceneComponents.WriteCanonicalJson(doc);
                validatedDocs[sg] = (doc, canonical, logicalPath);

                foreach (SceneEntityComponents ent in doc.Entities)
                {
                    foreach (SceneComponentInstance comp in ent.Components)
                    {
                        usedTypes.Add(comp.TypeName);
                        if (impactTarget.HasValue && ent.EntityGuid == impactTarget.Value)
                        {
                            impacts.Add(new ImpactEntry(logicalPath, sg.ToString(), ent.EntityGuid.ToString(), comp.TypeName, "(owner)", impactTarget.Value.ToString()));
                        }
                    }
                }
                if (impactTarget.HasValue)
                {
                    foreach (SceneComponentEntityReference r in SceneComponents.CollectEntityReferences(doc, logicalPath))
                    {
                        if (r.TargetEntity == impactTarget.Value)
                        {
                            impacts.Add(new ImpactEntry(r.Path, r.SceneGuid.ToString(), r.OwnerEntity.ToString(), r.ComponentType, r.FieldName, r.TargetEntity.ToString()));
                        }
                    }
                }
            }
        }

        SceneComponents.SortDiagnostics(diags);
        if (diags.Count > 0)
        {
            EmitOutput(jsonOut, false, diags, impacts, 0, null);
            return 1;
        }

        // Stage normalized sidecars and manifest when requested.
        string? writtenManifest = null;
        int stagedCount = 0;
        if (!string.IsNullOrWhiteSpace(stageRoot) || !string.IsNullOrWhiteSpace(manifestOut))
        {
            string effectiveStageRoot = !string.IsNullOrWhiteSpace(stageRoot)
                ? stageRoot!
                : Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(manifestOut!))!)!;
            string effectiveManifest = !string.IsNullOrWhiteSpace(manifestOut)
                ? manifestOut!
                : Path.Combine(effectiveStageRoot, "cooked", "scene_components_manifest.json");

            try
            {
                string stagedScenesDir = Path.Combine(effectiveStageRoot, "gameplay", "scenes");
                var keepNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var manifestScenes = new List<SceneComponentsManifestScene>(sceneIndex.Count);

                var orderedScenes = new List<AssetGuid>(sceneIndex.Keys);
                orderedScenes.Sort(static (a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));

                foreach (AssetGuid sg in orderedScenes)
                {
                    if (validatedDocs.TryGetValue(sg, out var entry))
                    {
                        Directory.CreateDirectory(stagedScenesDir);
                        string fileName = sg.ToString().ToLowerInvariant() + ".components.json";
                        keepNames.Add(fileName);
                        string dstFile = Path.Combine(stagedScenesDir, fileName);
                        byte[] canonicalBytes = Encoding.UTF8.GetBytes(entry.CanonicalJson);
                        WriteAtomic(dstFile, canonicalBytes);
                        string sha = SceneComponents.ComputeSha256Hex(canonicalBytes);
                        manifestScenes.Add(new SceneComponentsManifestScene(sg, entry.LogicalPath, sha, sceneIndex[sg]));
                        stagedCount++;
                    }
                    else
                    {
                        manifestScenes.Add(new SceneComponentsManifestScene(sg, null, null, sceneIndex[sg]));
                    }
                }

                // Remove stale staged sidecar files when source sidecars were deleted (Spec 0218 R5 / T15).
                if (Directory.Exists(stagedScenesDir))
                {
                    foreach (string existing in Directory.GetFiles(stagedScenesDir, "*.components.json", SearchOption.TopDirectoryOnly))
                    {
                        if (!keepNames.Contains(Path.GetFileName(existing))) File.Delete(existing);
                    }
                }

                var sortedUsed = new List<string>(usedTypes);
                sortedUsed.Sort(StringComparer.Ordinal);
                string schemaSig = schemaDoc is not null
                    ? SceneComponents.ComputeSchemaSignature(schemaDoc.Components, sortedUsed)
                    : SceneComponents.ComputeSchemaSignature(Array.Empty<ComponentLayoutDescriptor>(), sortedUsed);

                var manifest = new SceneComponentsManifest(SceneComponentsManifest.SchemaId, schemaSig, sortedUsed, manifestScenes);
                string manifestJson = SceneComponents.WriteManifestJson(manifest);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(effectiveManifest))!);
                WriteAtomic(effectiveManifest, Encoding.UTF8.GetBytes(manifestJson));
                writtenManifest = effectiveManifest.Replace('\\', '/');
            }
            catch (Exception ex)
            {
                diags.Add(new SceneComponentDiagnostic("GSC006", "error", effectiveManifest, null, null, null, "", $"Failed to stage component manifest: {ex.Message}"));
                EmitOutput(jsonOut, false, diags, impacts, 0, null);
                return 1;
            }
        }

        EmitOutput(jsonOut, true, diags, impacts, stagedCount, writtenManifest);
        return 0;
    }

    private static Dictionary<AssetGuid, List<SceneManifestEntityEntry>> LoadSceneIndex(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var map = new Dictionary<AssetGuid, List<SceneManifestEntityEntry>>();
        foreach (JsonElement sEl in doc.RootElement.GetProperty("scenes").EnumerateArray())
        {
            AssetGuid sg = AssetGuid.Parse(sEl.GetProperty("scene").GetString()!);
            var list = new List<SceneManifestEntityEntry>();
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
                list.Add(new SceneManifestEntityEntry(eg, new TransformData(pos, rot, scl), parentGuid));
            }
            map[sg] = list;
        }
        return map;
    }

    private static Vector3 ReadVec3(JsonElement el) => new(el[0].GetSingle(), el[1].GetSingle(), el[2].GetSingle());

    private static void WriteAtomic(string destinationPath, byte[] bytes)
    {
        string tmp = destinationPath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, destinationPath, overwrite: true);
    }

    private static void EmitOutput(
        bool jsonOut,
        bool ok,
        List<SceneComponentDiagnostic> diags,
        List<ImpactEntry> impacts,
        int stagedCount,
        string? manifestPath)
    {
        if (!jsonOut)
        {
            foreach (SceneComponentDiagnostic d in diags)
            {
                Console.Error.WriteLine($"[{d.Code}] {d.Path}{d.Pointer}: {d.Message}");
            }
            if (ok) Console.Out.WriteLine($"[OK] validated {stagedCount} component sidecar(s)");
            return;
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", ok);
            w.WriteNumber("stagedSidecars", stagedCount);
            if (manifestPath is not null) w.WriteString("manifestPath", manifestPath);
            else w.WriteNull("manifestPath");

            w.WriteStartArray("diagnostics");
            foreach (SceneComponentDiagnostic d in diags)
            {
                w.WriteStartObject();
                w.WriteString("code", d.Code);
                w.WriteString("severity", d.Severity);
                w.WriteString("path", d.Path);
                if (d.Scene is not null) w.WriteString("scene", d.Scene); else w.WriteNull("scene");
                if (d.Entity is not null) w.WriteString("entity", d.Entity); else w.WriteNull("entity");
                if (d.Component is not null) w.WriteString("component", d.Component); else w.WriteNull("component");
                if (d.Pointer is not null) w.WriteString("pointer", d.Pointer); else w.WriteNull("pointer");
                w.WriteString("message", d.Message);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("impacts");
            foreach (ImpactEntry imp in impacts)
            {
                w.WriteStartObject();
                w.WriteString("path", imp.Path);
                w.WriteString("scene", imp.Scene);
                w.WriteString("entity", imp.Entity);
                w.WriteString("component", imp.Component);
                w.WriteString("field", imp.Field);
                w.WriteString("targetEntity", imp.TargetEntity);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        Console.Out.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private sealed record ImpactEntry(string Path, string Scene, string Entity, string Component, string Field, string TargetEntity);
}
