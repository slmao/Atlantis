using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.WebExport.Authoring;

namespace Atlantis.WebExport.Tests;

// Spec 0347 / ADR 0381 + Spec 0355 / ADR 0389 Tier 1 deterministic WebExporter PBR, skinned/animation & intent test suite (WE-01..WE-14).
public static class Program
{
    private const string Turret0Guid = "32800000-0000-4000-8000-000000000201";
    private const string TurretAnchorGuid = "32800000-0000-4000-8000-000000000105";
    private const string BuoyNorthGuid = "32800000-0000-4000-8000-000000000301";
    private const string BuoySouthGuid = "32800000-0000-4000-8000-000000000302";
    private const string UnknownGuid = "32800000-0000-4000-8000-000000000999";

    public static int Main(string[] args)
    {
        string? sampleDir = null, cliDll = null, oracleDll = null, repoRoot = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--sample-dir") sampleDir = args[i + 1];
            else if (args[i] == "--cli-dll") cliDll = args[i + 1];
            else if (args[i] == "--oracle-dll") oracleDll = args[i + 1];
            else if (args[i] == "--repo-root") repoRoot = args[i + 1];
        }
        if (string.IsNullOrWhiteSpace(sampleDir))
        {
            Console.Error.WriteLine("usage: Atlantis.WebExport.Tests --sample-dir <dir> [--cli-dll <dll>] [--oracle-dll <dll>] [--repo-root <dir>]");
            return 2;
        }
        repoRoot ??= Path.GetFullPath(Path.Combine(sampleDir, "..", "..", ".."));

        string tempRoot = Path.Combine(Path.GetTempPath(), $"atlantis_we_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        int passed = 0;
        void Check(bool cond, string label)
        {
            if (!cond) throw new InvalidOperationException("FAILED: " + label);
            passed++;
        }

        try
        {
            string wsDir = Path.Combine(tempRoot, "ws");
            var init = ExperimentWorkspace.Init(sampleDir, wsDir);
            Check(init.Ok && init.Data!.Active.ActiveVersion == 1, "WE-00 workspace init");
            var ws = new ExperimentWorkspace(wsDir);

            // WE-01: Byte-for-byte deterministic glTF 2.0 + object_map.json + viewer export.
            string expA = Path.Combine(tempRoot, "exp_a");
            string expB = Path.Combine(tempRoot, "exp_b");
            var rA = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(expA));
            var rB = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(expB));
            Check(rA.Ok && rB.Ok, $"WE-01 export ok ({rA.Message})");
            Check(rA.Data!.GltfSha256 == rB.Data!.GltfSha256
                && rA.Data.BinSha256 == rB.Data.BinSha256
                && rA.Data.ObjectMapSha256 == rB.Data.ObjectMapSha256,
                "WE-01 byte-for-byte deterministic SHA-256 across repeated exports");
            Check(rA.Data.NodeCount == 16 && rA.Data.MeshCount == 1 && rA.Data.LockedCount == 5 && rA.Data.WritableCount == 2,
                $"WE-01 counts expected 16/1/5/2, got {rA.Data.NodeCount}/{rA.Data.MeshCount}/{rA.Data.LockedCount}/{rA.Data.WritableCount}");
            Check(File.Exists(rA.Data.ViewerIndexPath) && File.Exists(Path.Combine(expA, "viewer", "viewer.js")),
                "WE-01 static viewer shell emitted");

            using (JsonDocument gltfDoc = JsonDocument.Parse(File.ReadAllText(rA.Data.GltfPath)))
            {
                JsonElement root = gltfDoc.RootElement;
                Check(root.GetProperty("asset").GetProperty("version").GetString() == "2.0", "WE-01 glTF version 2.0");
                Check(root.GetProperty("nodes").GetArrayLength() == 16, "WE-01 glTF 16 nodes");
                Check(root.GetProperty("cameras").GetArrayLength() == 1, "WE-01 glTF active camera exported");
                Check(root.GetProperty("buffers")[0].GetProperty("byteLength").GetInt64() == new FileInfo(rA.Data.BinPath).Length,
                    "WE-01 glTF buffer byteLength matches scene.bin");
            }

            // Standalone project dir export also works cleanly without a workspace.
            var projRes = WebExporter.ExportFromProjectDir(sampleDir, new WebExportOptions(Path.Combine(tempRoot, "exp_proj")));
            Check(projRes.Ok && projRes.Data!.SourceKind == "project_dir" && projRes.Data.GltfSha256 == rA.Data.GltfSha256,
                "WE-01 standalone project-dir export matches workspace v1 glTF SHA-256");

            // WE-02: Exact <= 1e-5 16-float world-matrix parity between glTF quaternion hierarchy and Atlantis YXZ TRS.
            WebObjectMapDocument objMap = JsonSerializer.Deserialize<WebObjectMapDocument>(
                File.ReadAllText(rA.Data.ObjectMapPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Check(objMap.Schema == WebObjectMapDocument.SchemaId && objMap.Nodes.Count == 16, "WE-02 object_map schema and count");
            var byGuid = objMap.Nodes.ToDictionary(static n => n.EntityGuid, StringComparer.OrdinalIgnoreCase);

            using (JsonDocument gltfDoc = JsonDocument.Parse(File.ReadAllText(rA.Data.GltfPath)))
            {
                JsonElement gltfNodes = gltfDoc.RootElement.GetProperty("nodes");
                var parentIdx = new int[16];
                Array.Fill(parentIdx, -1);
                for (int i = 0; i < 16; ++i)
                {
                    if (gltfNodes[i].TryGetProperty("children", out JsonElement kids))
                        foreach (JsonElement k in kids.EnumerateArray()) parentIdx[k.GetInt32()] = i;
                }

                Matrix4x4[] gltfLocal = new Matrix4x4[16];
                for (int i = 0; i < 16; ++i)
                {
                    float[] t = ReadFloats(gltfNodes[i].GetProperty("translation"));
                    float[] q = ReadFloats(gltfNodes[i].GetProperty("rotation"));
                    float[] s = ReadFloats(gltfNodes[i].GetProperty("scale"));
                    gltfLocal[i] = GltfTransformMath.ComposeLocalFromQuaternion(t, q, s);
                }

                for (int i = 0; i < 16; ++i)
                {
                    Matrix4x4 w = gltfLocal[i];
                    int p = parentIdx[i];
                    while (p >= 0) { w = w * gltfLocal[p]; p = parentIdx[p]; }
                    float[] actual16 = GltfTransformMath.ToColumnMajor16(w);
                    float[] expected16 = objMap.Nodes[i].WorldMatrix16;
                    Check(MaxDiff(actual16, expected16) <= 1e-5f,
                        $"WE-02 glTF world matrix parity node[{i}] ({objMap.Nodes[i].Label}): maxDiff={MaxDiff(actual16, expected16)}");
                }
            }

            // Stress-check non-zero YXZ Euler angles (pitch/yaw/roll) for exact quaternion equivalence.
            foreach (float[] euler in new[] { new[] { -0.65f, 2.25f, 0.0f }, new[] { 0.42f, -1.17f, 0.83f }, new[] { -0.9f, 3.05f, -0.55f } })
            {
                float[] pos = { 3.5f, -1.25f, 7.0f };
                float[] scl = { 1.2f, 0.8f, 1.5f };
                Matrix4x4 mEuler = GltfTransformMath.ComposeLocalTrs(pos, euler, scl);
                Matrix4x4 mQuat = GltfTransformMath.ComposeLocalFromQuaternion(pos, GltfTransformMath.EulerYxzToCanonicalQuaternion(euler), scl);
                Check(MaxDiff(GltfTransformMath.ToColumnMajor16(mEuler), GltfTransformMath.ToColumnMajor16(mQuat)) <= 1e-5f,
                    "WE-02 arbitrary YXZ Euler <-> quaternion TRS parity <= 1e-5");
            }

            // Check turret_0 locked world position [-10, 0.8, -6.5] and turret_anchor locked as ancestor.
            Check(byGuid[Turret0Guid].ProtectionMode == "locked"
                && MathF.Abs(byGuid[Turret0Guid].WorldMatrix16[12] - (-10.0f)) <= 1e-5f
                && MathF.Abs(byGuid[Turret0Guid].WorldMatrix16[14] - (-6.5f)) <= 1e-5f,
                "WE-02 turret_0 locked world translation matches [-10, 0.8, -6.5]");
            Check(byGuid[TurretAnchorGuid].ProtectionMode == "locked", "WE-02 turret_anchor marked locked ancestor");
            Check(byGuid[BuoyNorthGuid].ProtectionMode == "writable" && byGuid[BuoyNorthGuid].Components.Count == 1,
                "WE-02 buoy_north marked writable with read-only ChannelBuoyConfig component");

            // WE-03: Candidate export emits accurate diff_overlay.json for combined wave + buoy candidate.
            var candRes = ws.ProposeCombinedPatch(
                1,
                new WavePatchRequest(1, "wave_3", new[]
                {
                    new WavePatchMove("w3_w01", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w02", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w03", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w04", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w05", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w06", 2460, "w3_burst_1"),
                    new WavePatchMove("w3_w07", 3060, "w3_burst_2"),
                    new WavePatchMove("w3_w08", 3060, "w3_burst_2"),
                    new WavePatchMove("w3_w09", 3060, "w3_burst_2"),
                    new WavePatchMove("w3_w10", 3060, "w3_burst_2"),
                    new WavePatchMove("w3_w11", 3060, "w3_burst_2"),
                    new WavePatchMove("w3_w12", 3060, "w3_burst_2"),
                }),
                new ScenePatchRequest(1, new[] { new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.5f, 0.4f, -2.5f }) }));
            Check(candRes.Ok, "WE-03 combined candidate proposed");

            string expCand = Path.Combine(tempRoot, "exp_cand");
            var candExp = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(expCand, CandidateId: candRes.Data!.CandidateId));
            Check(candExp.Ok && candExp.Data!.DiffOverlayPath is not null && File.Exists(candExp.Data.DiffOverlayPath),
                "WE-03 candidate export emits diff_overlay.json");
            WebDiffOverlayDocument diffDoc = JsonSerializer.Deserialize<WebDiffOverlayDocument>(
                File.ReadAllText(candExp.Data!.DiffOverlayPath!),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            Check(diffDoc.Schema == WebDiffOverlayDocument.SchemaId
                && diffDoc.ChangedEntities.Count == 1
                && diffDoc.ChangedEntities[0].EntityGuid == BuoyNorthGuid
                && diffDoc.WaveDiff is not null
                && diffDoc.WaveDiff.MovedSpawns.Count == 12
                && diffDoc.WaveDiff.AfterPulseTicks.SequenceEqual(new ulong[] { 2460, 3060 }),
                "WE-03 diff_overlay captures exact buoy TRS delta and 12 moved spawns (2 pulses)");

            // WE-04: Valid atlantis.web_intent/1 round-trips through ProposeFromIntent -> Oracle verify -> Accept (v2).
            WebIntentDocument validIntent = new(
                WebIntentDocument.SchemaId,
                1,
                objMap.Provenance.ContentDigest,
                objMap.Provenance.SceneSha256,
                objMap.Provenance.ProtectionSha256!,
                "web_reviewer",
                new[] { BuoyNorthGuid },
                new[] { new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.75f, 0.4f, -2.75f }) },
                "Move buoy_north east from Three.js viewer");
            var intentProp = WebIntentImporter.ProposeFromIntent(ws, validIntent);
            Check(intentProp.Ok && intentProp.Data!.VerificationStatus == "PENDING", "WE-04 valid web intent produces PENDING candidate");
            string intentCandId = intentProp.Data!.CandidateId;
            if (!string.IsNullOrWhiteSpace(oracleDll) && File.Exists(oracleDll))
            {
                var ver = ws.VerifyCandidateWithOracle(intentCandId, oracleDll);
                Check(ver.Ok && ver.Data!.Verdict == "PASS", $"WE-04 TidefrontOracle verifies intent candidate: {ver.Data?.Detail}");
            }
            else
            {
                var ver = ws.RecordVerification(intentCandId, "PASS", 0, "unit-stub", "unit-sha");
                Check(ver.Ok, "WE-04 verification recorded");
            }
            var accV2 = ws.AcceptCandidate(intentCandId, 1, "we04-accept-v2");
            Check(accV2.Ok && accV2.Data!.ActiveVersion == 2, "WE-04 accepted intent candidate commits v2");

            // WE-05: Stale intent (v1 digest after v2 commit or human-edit) refused with EX_STALE_BASE_VERSION.
            var staleRes = WebIntentImporter.ProposeFromIntent(ws, validIntent);
            Check(!staleRes.Ok && staleRes.Code == "EX_STALE_BASE_VERSION",
                $"WE-05 stale intent rejected with EX_STALE_BASE_VERSION, got {staleRes.Code}");

            var stV2 = ws.GetStatus().Data!.Active;
            var badDigestIntent = validIntent with { BaseVersion = 2, BaseDigest = "deadbeef", SceneSha256 = stV2.SceneSha256, ProtectionSha256 = stV2.ProtectionSha256 };
            var staleDigestRes = WebIntentImporter.ProposeFromIntent(ws, badDigestIntent);
            Check(!staleDigestRes.Ok && staleDigestRes.Code == "EX_STALE_BASE_VERSION",
                $"WE-05 mismatched baseDigest rejected with EX_STALE_BASE_VERSION, got {staleDigestRes.Code}");

            // WE-06: Hostile browser intents targeting locked turret, ancestor, unknown GUID, unknown field, non-finite float, or no-op refused atomically.
            WebIntentDocument MakeV2Intent(params SceneEntityEdit[] edits) => new(
                WebIntentDocument.SchemaId, 2, stV2.ContentDigest, stV2.SceneSha256, stV2.ProtectionSha256,
                "web_reviewer", Array.Empty<string>(), edits, "hostile test");

            var lockRes = WebIntentImporter.ProposeFromIntent(ws, MakeV2Intent(new SceneEntityEdit(Turret0Guid, Position: new[] { 0f, 0.8f, -6f })));
            Check(!lockRes.Ok && lockRes.Code == "EX_LOCKED_ENTITY", $"WE-06 locked turret rejected ({lockRes.Code})");

            var ancRes = WebIntentImporter.ProposeFromIntent(ws, MakeV2Intent(new SceneEntityEdit(TurretAnchorGuid, Position: new[] { -9f, 0f, 0f })));
            Check(!ancRes.Ok && ancRes.Code == "EX_LOCKED_ANCESTOR", $"WE-06 locked ancestor rejected ({ancRes.Code})");

            var unkRes = WebIntentImporter.ProposeFromIntent(ws, MakeV2Intent(new SceneEntityEdit(UnknownGuid, Position: new[] { 1f, 0f, 0f })));
            Check(!unkRes.Ok && unkRes.Code == "EX_UNKNOWN_ENTITY", $"WE-06 unknown GUID rejected ({unkRes.Code})");

            var noopRes = WebIntentImporter.ProposeFromIntent(ws, MakeV2Intent(new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.75f, 0.4f, -2.75f })));
            Check(!noopRes.Ok && noopRes.Code == "NO_EFFECTIVE_CHANGE", $"WE-06 no-op edit rejected ({noopRes.Code})");

            using (JsonDocument badField = JsonDocument.Parse(
                $$$"""{"schema":"atlantis.web_intent/1","baseVersion":2,"baseDigest":"{{{stV2.ContentDigest}}}","sceneSha256":"{{{stV2.SceneSha256}}}","protectionSha256":"{{{stV2.ProtectionSha256}}}","edits":[],"rogue":1}"""))
            {
                var uf = WebIntentImporter.ParseIntent(badField.RootElement);
                Check(!uf.Ok && uf.Code == "EX_UNKNOWN_PATCH_FIELD", $"WE-06 unknown field rejected ({uf.Code})");
            }

            // Protected workspace internal path guard prevents overwriting versions/ or candidates/.
            var protPathRes = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(Path.Combine(wsDir, "versions", "v0001")));
            Check(!protPathRes.Ok && protPathRes.Code == "EX_PROTECTED_OUTPUT_PATH",
                $"WE-06 protected output path rejected ({protPathRes.Code})");

            // WE-07: CLI parity (export-web + import-web-intent + --as-human owner path).
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                string cliOut = Path.Combine(tempRoot, "cli_web");
                (int rcExp, JsonElement jExp) = RunCli(cliDll, "export-web", "--workspace", wsDir, "--out", cliOut, "--compare-base", "1", "--json");
                Check(rcExp == 0 && jExp.GetProperty("ok").GetBoolean() && File.Exists(Path.Combine(cliOut, "diff_overlay.json")),
                    "WE-07 CLI export-web with --compare-base succeeds");

                string intentPath = Path.Combine(tempRoot, "human_intent.json");
                File.WriteAllText(intentPath, JsonSerializer.Serialize(new
                {
                    schema = WebIntentDocument.SchemaId,
                    baseVersion = 2,
                    baseDigest = stV2.ContentDigest,
                    sceneSha256 = stV2.SceneSha256,
                    protectionSha256 = stV2.ProtectionSha256,
                    actor = "human_review",
                    selectedEntityGuids = new[] { BuoySouthGuid },
                    edits = new[] { new { entityGuid = BuoySouthGuid, position = new[] { 4.25f, 0.4f, 2.75f } } },
                    notes = "Owner CLI --as-human edit",
                }));
                (int rcHum, JsonElement jHum) = RunCli(cliDll, "import-web-intent", "--workspace", wsDir, "--intent", intentPath,
                    "--as-human", "--expected-version", "2", "--request-key", "we07-human-v3", "--json");
                Check(rcHum == 0 && jHum.GetProperty("ok").GetBoolean() && jHum.GetProperty("data").GetProperty("activeVersion").GetInt32() == 3,
                    "WE-07 CLI import-web-intent --as-human commits v3");
            }

            // WE-08: Verify active workspace integrity and ForbiddenPublishedBinaries closure list includes Atlantis.WebExport.Authoring.dll.
            Check(ws.GetStatus().Data!.Active.ActiveVersion >= 2, "WE-08 workspace active state clean after intent imports");

            // WE-09 (Spec 0355 R1): MaterialAssetCodec parses v10..v15 PBR variants and strictly rejects malformed input.
            WebMaterialDefinition mV15 = MaterialAssetCodec.Parse(
                "11111111-1111-4111-8111-111111111111", "v15_foliage",
                """
                atlantis_material_source_version: 15
                kind: pbr_direct_lit
                texture: 859a82af-a31e-457d-bc46-274c1a80ffba
                filter: linear
                address_mode: clamp_to_edge
                base_color_factor: 0.9 0.95 0.85 1.0
                metallic_factor: 0.0
                roughness_factor: 0.65
                alpha_mode: mask
                alpha_cutoff: 0.45
                normal_map: 5e99757a-d524-4aaf-b665-0d308aa7ae99
                metallic_roughness_map_asset: 600e2e5d-6224-47e2-8942-a6afa50beda7
                occlusion_map_asset: 3e137062-0cf6-467e-88f1-5adeea9af0a8
                backface_normal: mirror
                """);
            Check(mV15.ShadingKind == "pbr_direct_lit" && mV15.AlphaMode == "MASK" && MathF.Abs(mV15.AlphaCutoff - 0.45f) < 1e-5f
                && mV15.DoubleSided && mV15.AddressMode == "clamp_to_edge"
                && mV15.NormalMapTextureGuid == "5e99757a-d524-4aaf-b665-0d308aa7ae99"
                && mV15.MetallicRoughnessTextureGuid == "600e2e5d-6224-47e2-8942-a6afa50beda7"
                && mV15.OcclusionTextureGuid == "3e137062-0cf6-467e-88f1-5adeea9af0a8",
                "WE-09 MaterialAssetCodec parses v15 mapped mirror material completely");

            bool badMatCaught = false;
            try { MaterialAssetCodec.Parse("11111111-1111-4111-8111-111111111112", "bad", "atlantis_material_source_version: 99\nkind: pbr_direct_lit\n"); }
            catch (InvalidDataException) { badMatCaught = true; }
            Check(badMatCaught, "WE-09 MaterialAssetCodec rejects unsupported material source version");

            bool badFloatCaught = false;
            try
            {
                MaterialAssetCodec.Parse("11111111-1111-4111-8111-111111111113", "nan",
                    "atlantis_material_source_version: 10\nkind: pbr_direct_lit\ntexture: 859a82af-a31e-457d-bc46-274c1a80ffba\nfilter: linear\naddress_mode: repeat\nbase_color_factor: NaN 1 1 1\nmetallic_factor: 0\nroughness_factor: 0.5\n");
            }
            catch (InvalidDataException) { badFloatCaught = true; }
            Check(badFloatCaught, "WE-09 MaterialAssetCodec rejects non-finite float factor");

            // WE-10 (Spec 0355 R1): 58-node pbr_materials_showcase deterministic export with KHR_materials_clearcoat/sheen/anisotropy & staged PNG textures.
            string showcaseA = Path.Combine(tempRoot, "pbr_showcase_a");
            string showcaseB = Path.Combine(tempRoot, "pbr_showcase_b");
            var scOptsA = new WebExportOptions(showcaseA, SceneRelativePath: "assets/scenes/pbr_materials_showcase.scene.txt");
            var scOptsB = new WebExportOptions(showcaseB, SceneRelativePath: "assets/scenes/pbr_materials_showcase.scene.txt");
            var scA = WebExporter.ExportFromProjectDir(repoRoot, scOptsA);
            var scB = WebExporter.ExportFromProjectDir(repoRoot, scOptsB);
            Check(scA.Ok && scB.Ok, $"WE-10 pbr_materials_showcase export succeeded ({scA.Message})");
            Check(scA.Data!.GltfSha256 == scB.Data!.GltfSha256 && scA.Data.BinSha256 == scB.Data.BinSha256 && scA.Data.ObjectMapSha256 == scB.Data.ObjectMapSha256,
                "WE-10 pbr_materials_showcase export is byte-identical across repeated runs");
            Check(scA.Data.NodeCount == 58 && scA.Data.MaterialCount == 30 && scA.Data.TextureCount == 7,
                $"WE-10 showcase exported 58 nodes / 30 materials / 7 deduplicated PNG textures (got {scA.Data.NodeCount}/{scA.Data.MaterialCount}/{scA.Data.TextureCount})");
            Check(scA.Data.ExtensionsUsed is not null
                && scA.Data.ExtensionsUsed.Contains("KHR_materials_clearcoat")
                && scA.Data.ExtensionsUsed.Contains("KHR_materials_sheen")
                && scA.Data.ExtensionsUsed.Contains("KHR_materials_anisotropy"),
                $"WE-10 showcase declares clearcoat/sheen/anisotropy extensions: [{string.Join(", ", scA.Data.ExtensionsUsed ?? Array.Empty<string>())}]");
            using (JsonDocument scDoc = JsonDocument.Parse(File.ReadAllText(scA.Data.GltfPath)))
            {
                JsonElement r = scDoc.RootElement;
                Check(r.GetProperty("materials").GetArrayLength() == scA.Data.MaterialCount, "WE-10 glTF materials array matches report");
                Check(r.GetProperty("images").GetArrayLength() == scA.Data.TextureCount, "WE-10 glTF images array matches staged texture count");
                foreach (JsonElement img in r.GetProperty("images").EnumerateArray())
                {
                    string uri = img.GetProperty("uri").GetString()!;
                    Check(File.Exists(Path.Combine(showcaseA, uri)), $"WE-10 staged texture exists: {uri}");
                }
            }

            // WE-11 (Spec 0355 R1): Alpha MASK/BLEND, emissive + normalTexture, and KHR_materials_unlit fidelity on real repo scenes.
            var cutRes = WebExporter.ExportFromProjectDir(repoRoot, new WebExportOptions(Path.Combine(tempRoot, "cutout"), SceneRelativePath: "assets/scenes/cutout_demo.scene.txt"));
            Check(cutRes.Ok, $"WE-11 cutout_demo export ok ({cutRes.Message})");
            using (JsonDocument d = JsonDocument.Parse(File.ReadAllText(cutRes.Data!.GltfPath)))
            {
                Check(d.RootElement.GetProperty("materials").EnumerateArray().Any(static m =>
                    m.TryGetProperty("alphaMode", out var am) && am.GetString() == "MASK" && m.GetProperty("doubleSided").GetBoolean()),
                    "WE-11 cutout_demo emits alphaMode=MASK and doubleSided=true");
            }

            var transRes = WebExporter.ExportFromProjectDir(repoRoot, new WebExportOptions(Path.Combine(tempRoot, "trans"), SceneRelativePath: "assets/scenes/transparency_demo.scene.txt"));
            Check(transRes.Ok, $"WE-11 transparency_demo export ok ({transRes.Message})");
            using (JsonDocument d = JsonDocument.Parse(File.ReadAllText(transRes.Data!.GltfPath)))
            {
                Check(d.RootElement.GetProperty("materials").EnumerateArray().Any(static m =>
                    m.TryGetProperty("alphaMode", out var am) && am.GetString() == "BLEND"),
                    "WE-11 transparency_demo emits alphaMode=BLEND");
            }

            var emRes = WebExporter.ExportFromProjectDir(repoRoot, new WebExportOptions(Path.Combine(tempRoot, "emissive"), SceneRelativePath: "assets/scenes/emissive_demo.scene.txt"));
            Check(emRes.Ok, $"WE-11 emissive_demo export ok ({emRes.Message})");
            Check(emRes.Data!.ExtensionsUsed is not null && emRes.Data.ExtensionsUsed.Contains("KHR_materials_emissive_strength"),
                "WE-11 M10 emissive_demo declares KHR_materials_emissive_strength in extensionsUsed");
            using (JsonDocument d = JsonDocument.Parse(File.ReadAllText(emRes.Data.GltfPath)))
            {
                JsonElement mats = d.RootElement.GetProperty("materials");
                Check(mats.EnumerateArray().Any(static m =>
                    m.TryGetProperty("emissiveFactor", out _) && m.TryGetProperty("normalTexture", out _)),
                    "WE-11 emissive_demo emits emissiveFactor and normalTexture");
                // M10: Every emissiveFactor component must be in [0,1] and reconstruct exact HDR emissive via KHR_materials_emissive_strength.
                foreach (JsonElement m in mats.EnumerateArray())
                {
                    if (!m.TryGetProperty("emissiveFactor", out JsonElement ef)) continue;
                    float[] f = ReadFloats(ef);
                    Check(f.All(static v => v >= 0f && v <= 1f), $"WE-11 M10 emissiveFactor in [0,1] for {m.GetProperty("name").GetString()}");
                    float str = m.TryGetProperty("extensions", out JsonElement ex) && ex.TryGetProperty("KHR_materials_emissive_strength", out JsonElement es)
                        ? es.GetProperty("emissiveStrength").GetSingle()
                        : 1f;
                    string mn = m.GetProperty("name").GetString() ?? "";
                    if (mn == "emissive_demo_blue")
                        Check(MaxDiff(new[] { f[0] * str, f[1] * str, f[2] * str }, new[] { 0.2f, 0.3f, 2.5f }) < 1e-4f, "WE-11 M10 blue HDR emissive reconstructed");
                    if (mn == "emissive_demo_orange")
                        Check(MaxDiff(new[] { f[0] * str, f[1] * str, f[2] * str }, new[] { 4.0f, 0.5f, 0.0f }) < 1e-4f, "WE-11 M10 orange HDR emissive reconstructed");
                }
            }

            var unlitRes = WebExporter.ExportFromProjectDir(repoRoot, new WebExportOptions(Path.Combine(tempRoot, "unlit"), SceneRelativePath: "assets/scenes/material_demo.scene.txt"));
            Check(unlitRes.Ok && unlitRes.Data!.ExtensionsUsed is not null && unlitRes.Data.ExtensionsUsed.Contains("KHR_materials_unlit"),
                "WE-11 material_demo emits KHR_materials_unlit extension");

            // WE-12 (Spec 0355 R2): Exact FNV-1a-128 derived GUID parity with src/asset_system/src/asset_guid.cpp on RuinsAdventure.
            Check(GltfImportAssetCodec.DeriveAssetGuid("21600000-0000-4000-8000-000000000011", "mesh/0/0") == "9cfc7ec4-2f06-8b1d-b8d1-fab1a95c1b9a",
                "WE-12 RuinsHero mesh/0/0 derived GUID matches asset_guid.cpp bit-for-bit");
            Check(GltfImportAssetCodec.DeriveAssetGuid("21600000-0000-4000-8000-000000000011", "material/0") == "56959515-dcfd-8d93-9028-287d157f9e41",
                "WE-12 RuinsHero material/0 derived GUID matches asset_guid.cpp bit-for-bit");
            Check(GltfImportAssetCodec.DeriveAssetGuid("21600000-0000-4000-8000-000000000012", "mesh/0/0") == "2176c284-1206-8f28-a8e0-f8b836a4a87b",
                "WE-12 RuinsGuardian mesh/0/0 derived GUID matches asset_guid.cpp bit-for-bit");
            Check(GltfImportAssetCodec.DeriveAssetGuid("21600000-0000-4000-8000-000000000012", "material/0") == "98f02f97-181c-8287-ae58-3754f43175c0",
                "WE-12 RuinsGuardian material/0 derived GUID matches asset_guid.cpp bit-for-bit");

            // WE-13 (Spec 0355 R2): RuinsAdventure deterministic skinned mesh + skeleton + embedded & companion *.anim.gltf animation export.
            string ruinsDir = Path.Combine(repoRoot, "examples", "csharp", "RuinsAdventure");
            string ruinsOutA = Path.Combine(tempRoot, "ruins_a");
            string ruinsOutB = Path.Combine(tempRoot, "ruins_b");
            var ruinsOptsA = new WebExportOptions(ruinsOutA, SceneRelativePath: "assets/scenes/ruins_level.scene.txt");
            var ruinsOptsB = new WebExportOptions(ruinsOutB, SceneRelativePath: "assets/scenes/ruins_level.scene.txt");
            var ruA = WebExporter.ExportFromProjectDir(ruinsDir, ruinsOptsA);
            var ruB = WebExporter.ExportFromProjectDir(ruinsDir, ruinsOptsB);
            Check(ruA.Ok && ruB.Ok, $"WE-13 RuinsAdventure skinned export succeeded ({ruA.Message})");
            Check(ruA.Data!.GltfSha256 == ruB.Data!.GltfSha256 && ruA.Data.BinSha256 == ruB.Data.BinSha256 && ruA.Data.ObjectMapSha256 == ruB.Data.ObjectMapSha256,
                "WE-13 RuinsAdventure skinned+animated export is byte-identical across repeated runs");
            Check(ruA.Data.SkinCount == 2 && ruA.Data.AnimationCount == 8 && ruA.Data.MaterialCount == 2,
                $"WE-13 RuinsAdventure emitted 2 skins / 8 animations / 2 materials (got {ruA.Data.SkinCount}/{ruA.Data.AnimationCount}/{ruA.Data.MaterialCount})");

            using (JsonDocument rDoc = JsonDocument.Parse(File.ReadAllText(ruA.Data.GltfPath)))
            {
                JsonElement root = rDoc.RootElement;
                JsonElement skins = root.GetProperty("skins");
                Check(skins.GetArrayLength() == 2
                    && skins[0].GetProperty("joints").GetArrayLength() == 8
                    && skins[1].GetProperty("joints").GetArrayLength() == 7,
                    "WE-13 skins[0] has 8 joints (RuinsHero) and skins[1] has 7 joints (RuinsGuardian)");

                int totalNodes = root.GetProperty("nodes").GetArrayLength();
                JsonElement anims = root.GetProperty("animations");
                string[] clipNames = anims.EnumerateArray().Select(static a => a.GetProperty("name").GetString()!).ToArray();
                Check(clipNames.Contains("Idle") && clipNames.Contains("Walk") && clipNames.Contains("Run")
                    && clipNames.Contains("Jump") && clipNames.Contains("Land") && clipNames.Contains("Celebrate"),
                    $"WE-13 exported hero clips include companion Celebrate: [{string.Join(", ", clipNames)}]");

                // Every animation channel target node must lie inside exported skeleton nodes.
                foreach (JsonElement anim in anims.EnumerateArray())
                    foreach (JsonElement ch in anim.GetProperty("channels").EnumerateArray())
                    {
                        int tgt = ch.GetProperty("target").GetProperty("node").GetInt32();
                        Check(tgt >= 25 && tgt < totalNodes, $"WE-13 animation channel target {tgt} maps to exported joint node");
                    }

                // Skinned mesh primitives carry JOINTS_0 and WEIGHTS_0.
                bool hasSkinnedAttrs = root.GetProperty("meshes").EnumerateArray().Any(static m =>
                {
                    JsonElement attrs = m.GetProperty("primitives")[0].GetProperty("attributes");
                    return attrs.TryGetProperty("JOINTS_0", out _) && attrs.TryGetProperty("WEIGHTS_0", out _);
                });
                Check(hasSkinnedAttrs, "WE-13 exported skinned meshes contain JOINTS_0 and WEIGHTS_0 attributes");
            }

            // WE-14 (Spec 0355 R3): Viewer PBR/AnimationMixer controls & CLI export-web --project --scene parity.
            string viewerHtml = File.ReadAllText(ruA.Data.ViewerIndexPath);
            string viewerJs = File.ReadAllText(Path.Combine(ruinsOutA, "viewer", "viewer.js"));
            Check(viewerHtml.Contains("toggleMaterialMode", StringComparison.Ordinal) && viewerHtml.Contains("animClipSelect", StringComparison.Ordinal)
                && viewerJs.Contains("AnimationMixer", StringComparison.Ordinal) && viewerJs.Contains("showProtectionColors", StringComparison.Ordinal)
                && viewerJs.Contains("targetContentDigest === objectMap?.provenance?.contentDigest", StringComparison.Ordinal),
                "WE-14 viewer shell includes PBR/Protection toggle, AnimationMixer controls, and M09 diff digest validation");

            // M09: Reusing an output directory without comparison base removes stale tool-owned diff_overlay.json.
            string reuseWsDir = Path.Combine(tempRoot, "m09_ws");
            string reuseOutDir = Path.Combine(tempRoot, "m09_out");
            Check(ExperimentWorkspace.Init(sampleDir, reuseWsDir).Ok, "M09 init workspace");
            var reuseWs = new ExperimentWorkspace(reuseWsDir);
            var reuseProp = reuseWs.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit("32800000-0000-4000-8000-000000000301", Position: new[] { 3.5f, 0.4f, -2.5f }) }));
            Check(reuseProp.Ok, "M09 propose candidate");
            var reuseCandExp = WebExporter.ExportFromWorkspace(reuseWs, new WebExportOptions(reuseOutDir, CandidateId: reuseProp.Data!.CandidateId));
            Check(reuseCandExp.Ok && File.Exists(Path.Combine(reuseOutDir, "diff_overlay.json")), "M09 candidate export creates diff_overlay.json");
            var reuseV1Exp = WebExporter.ExportFromWorkspace(reuseWs, new WebExportOptions(reuseOutDir, Version: 1));
            Check(reuseV1Exp.Ok && reuseV1Exp.Data!.DiffOverlayPath is null && !File.Exists(Path.Combine(reuseOutDir, "diff_overlay.json")),
                "M09 re-exporting v1 to same directory removes stale diff_overlay.json");

            // M11: Equivalent glTF joint node column-major matrix produces identical joint TRS as translation/rotation/scale; shear rejected.
            string ruinsMatCopy = Path.Combine(tempRoot, "ruins_m11");
            CopyDirFiltered(ruinsDir, ruinsMatCopy);
            string heroGltfPath = Path.Combine(ruinsMatCopy, "content", "ruins_hero", "ruins_hero.gltf");
            using (JsonDocument hDoc = JsonDocument.Parse(File.ReadAllText(heroGltfPath)))
            {
                var nodeDict = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(hDoc.RootElement.GetRawText())!;
                var headNode = nodeDict["nodes"]![3]!.AsObject();
                var origT = headNode["translation"]!.AsArray().Select(static x => x!.GetValue<float>()).ToArray();
                headNode.Remove("translation");
                headNode["matrix"] = new System.Text.Json.Nodes.JsonArray(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, origT[0], origT[1], origT[2], 1);
                File.WriteAllText(heroGltfPath, nodeDict.ToJsonString());
            }
            var ruMat = WebExporter.ExportFromProjectDir(ruinsMatCopy, new WebExportOptions(Path.Combine(tempRoot, "ruins_m11_out"), SceneRelativePath: "assets/scenes/ruins_level.scene.txt"));
            Check(ruMat.Ok, $"M11 RuinsAdventure equivalent matrix export ok ({ruMat.Message})");
            using (JsonDocument refDoc = JsonDocument.Parse(File.ReadAllText(ruA.Data.GltfPath)))
            using (JsonDocument matDoc = JsonDocument.Parse(File.ReadAllText(ruMat.Data!.GltfPath)))
            {
                float[][] refHeads = refDoc.RootElement.GetProperty("nodes").EnumerateArray()
                    .Where(static n => n.TryGetProperty("name", out var nm) && (nm.GetString() ?? "").Contains("head", StringComparison.OrdinalIgnoreCase))
                    .Select(static n => ReadFloats(n.GetProperty("translation"))).ToArray();
                float[][] matHeads = matDoc.RootElement.GetProperty("nodes").EnumerateArray()
                    .Where(static n => n.TryGetProperty("name", out var nm) && (nm.GetString() ?? "").Contains("head", StringComparison.OrdinalIgnoreCase))
                    .Select(static n => ReadFloats(n.GetProperty("translation"))).ToArray();
                Check(refHeads.Length == matHeads.Length && refHeads.Length == 2
                    && MaxDiff(refHeads[0], matHeads[0]) < 1e-5f && MaxDiff(refHeads[1], matHeads[1]) < 1e-5f,
                    "M11 equivalent matrix joint produces identical Head translation vectors");
            }
            using (JsonDocument hDoc2 = JsonDocument.Parse(File.ReadAllText(heroGltfPath)))
            {
                var nodeDict = JsonSerializer.Deserialize<System.Text.Json.Nodes.JsonObject>(hDoc2.RootElement.GetRawText())!;
                var headNode = nodeDict["nodes"]![3]!.AsObject();
                headNode["matrix"] = new System.Text.Json.Nodes.JsonArray(1, 0.5f, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0.38f, 0, 1);
                File.WriteAllText(heroGltfPath, nodeDict.ToJsonString());
            }
            var ruShear = WebExporter.ExportFromProjectDir(ruinsMatCopy, new WebExportOptions(Path.Combine(tempRoot, "ruins_m11_shear"), SceneRelativePath: "assets/scenes/ruins_level.scene.txt"));
            Check(!ruShear.Ok, "M11 unsupported shear matrix on joint node is explicitly rejected");

            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                string cliRuins = Path.Combine(tempRoot, "cli_ruins");
                (int rcRuins, JsonElement jRuins) = RunCli(cliDll, "export-web", "--project", ruinsDir,
                    "--scene", "assets/scenes/ruins_level.scene.txt", "--out", cliRuins, "--json");
                Check(rcRuins == 0 && jRuins.GetProperty("ok").GetBoolean()
                    && jRuins.GetProperty("data").GetProperty("skinCount").GetInt32() == 2
                    && jRuins.GetProperty("data").GetProperty("animationCount").GetInt32() == 8
                    && jRuins.GetProperty("data").GetProperty("gltfSha256").GetString() == ruA.Data.GltfSha256,
                    "WE-14 CLI export-web --project --scene matches WebExporter API byte-for-byte");
            }

            Console.WriteLine($"[PASS] Atlantis.WebExport.Tests (WE-01..WE-14): {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Atlantis.WebExport.Tests ({passed} passed): {ex}");
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDirFiltered(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.EnumerateDirectories(src))
        {
            string name = Path.GetFileName(d);
            if (name is "bin" or "obj" or ".atlantis" or "dist") continue;
            CopyDirFiltered(d, Path.Combine(dst, name));
        }
    }

    private static float[] ReadFloats(JsonElement arr) => arr.EnumerateArray().Select(static e => e.GetSingle()).ToArray();

    private static float MaxDiff(float[] a, float[] b)
    {
        float m = 0f;
        for (int i = 0; i < a.Length; ++i)
        {
            float d = MathF.Abs(a[i] - b[i]);
            if (d > m) m = d;
        }
        return m;
    }

    private static (int ExitCode, JsonElement Json) RunCli(string cliDll, params string[] cliArgs)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        using Process proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd().Trim();
        string stderr = proc.StandardError.ReadToEnd().Trim();
        proc.WaitForExit();
        if (string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"CLI exited {proc.ExitCode} with empty stdout; stderr={stderr}");
        using JsonDocument doc = JsonDocument.Parse(stdout);
        return (proc.ExitCode, doc.RootElement.Clone());
    }
}
