using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using A = Atlantis.Gameplay.Authoring;
using Assets = Atlantis.Gameplay.Assets;

namespace Atlantis.Mcp.Tests;

internal static partial class Program
{
    internal const string Entity = "11111111-2222-4333-8444-555555555555";
    internal const string Material = "66666666-7777-4888-8999-aaaaaaaaaaaa";
    internal static readonly byte[] PreviewPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAQAAAAEAAQAAAAB0CZXLAAAAH0lEQVR4nO3BAQ0AAADCoPdPbQ43oAAAAAAAAAAAvg0hAAAB8Wch7gAAAABJRU5ErkJggg==");
    internal static readonly string PreviewMetadata = $$$"""{"ok":{"guid":"{{{Entity}}}","width":256,"height":256,"mimeType":"image/png"}}""";
    internal static readonly string PairPreviewArgs = $$$"""{"meshGuid":"{{{Entity}}}","materialGuid":"{{{Material}}}"}""";
    internal static readonly string PairPreviewMetadata = $$$"""{"ok":{"meshGuid":"{{{Entity}}}","materialGuid":"{{{Material}}}","width":256,"height":256,"mimeType":"image/png"}}""";
    private const string PrefabRevision = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly string DraftValues = $$$"""{"texture":"{{{Material}}}","color":[1,0.5,1],"metallic":0,"roughness":0.5}""";
    private static readonly string DraftRecipe = $$$"""{"values":{{{DraftValues}}},"filter":"Linear","address":"Repeat"}""";
    private static readonly string DraftArgs = $$$"""{"mesh":"{{{Entity}}}","recipe":{{{DraftRecipe}}}}""";
    private static readonly string DraftMetadata = $$$"""{"ok":{"mesh":"{{{Entity}}}","recipe":{{{DraftRecipe}}},"width":256,"height":256,"mimeType":"image/png"}}""";
    private static readonly string MapValues = $$$"""{"texture":"{{{Material}}}","color":[1,0.5,1],"metallic":0,"roughness":0.5,"normalMap":null,"emissiveTexture":"{{{Material}}}","emissiveFactor":[2,0,1]}""";
    private static readonly string MapRecipe = $$$"""{"values":{{{MapValues}}},"filter":"Linear","address":"Repeat"}""";
    private static readonly string MapArgs = $$$"""{"mesh":"{{{Entity}}}","recipe":{{{MapRecipe}}}}""";
    private static readonly string MapMetadata = $$$"""{"ok":{"mesh":"{{{Entity}}}","recipe":{{{MapRecipe}}},"width":256,"height":256,"mimeType":"image/png"}}""";
    private static readonly string PackedValues = $$$"""{"texture":"{{{Material}}}","color":[1,0.5,1],"metallic":0,"roughness":0.5,"normalMap":null,"emissiveTexture":"{{{Material}}}","emissiveFactor":[2,0,1],"metallicRoughnessMap":"{{{Entity}}}"}""";
    private static readonly string PackedRecipe = $$$"""{"values":{{{PackedValues}}},"filter":"Linear","address":"Repeat"}""";
    private static readonly string PackedArgs = $$$"""{"mesh":"{{{Entity}}}","recipe":{{{PackedRecipe}}}}""";
    private static readonly string PackedMetadata = $$$"""{"ok":{"mesh":"{{{Entity}}}","recipe":{{{PackedRecipe}}},"width":256,"height":256,"mimeType":"image/png"}}""";
    private static readonly string OcclusionValues = $$$"""{"texture":"{{{Material}}}","color":[1,0.5,1],"metallic":0,"roughness":0.5,"normalMap":null,"emissiveTexture":"{{{Material}}}","emissiveFactor":[2,0,1],"metallicRoughnessMap":null,"occlusionMap":"{{{Entity}}}"}""";
    private static readonly string OcclusionRecipe = $$$"""{"values":{{{OcclusionValues}}},"filter":"Linear","address":"Repeat"}""";
    private static readonly string OcclusionArgs = $$$"""{"mesh":"{{{Entity}}}","recipe":{{{OcclusionRecipe}}}}""";
    private static readonly string OcclusionMetadata = $$$"""{"ok":{"mesh":"{{{Entity}}}","recipe":{{{OcclusionRecipe}}},"width":256,"height":256,"mimeType":"image/png"}}""";
    private static readonly string CombinedValues = $$$"""{"texture":"{{{Material}}}","color":[1,0.5,1],"metallic":0,"roughness":0.5,"normalMap":"{{{Entity}}}","emissiveTexture":"{{{Material}}}","emissiveFactor":[2,0,1],"metallicRoughnessMap":"24681357-2222-4333-8444-555555555555","occlusionMap":"13572468-2222-4333-8444-555555555555"}""";
    private static readonly string CombinedRecipe = $$$"""{"values":{{{CombinedValues}}},"filter":"Linear","address":"Repeat"}""";
    private static readonly string CombinedArgs = $$$"""{"mesh":"{{{Entity}}}","recipe":{{{CombinedRecipe}}}}""";
    private static readonly string CombinedMetadata = $$$"""{"ok":{"mesh":"{{{Entity}}}","recipe":{{{CombinedRecipe}}},"width":256,"height":256,"mimeType":"image/png"}}""";
    private const string TypeId = "0x123456789abcdef0";
    private const string FieldId = "0xfedcba9876543210";
    private static readonly string WorldAddress = $$$"""{"entity":"{{{Entity}}}","component":"{{{TypeId}}}","field":"{{{FieldId}}}"}""";
    private static readonly string SceneAddress = $$$"""{"node":"{{{Entity}}}","component":"{{{TypeId}}}","field":"{{{FieldId}}}"}""";
    private static readonly string Camera = """{"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"fovYRadians":1,"nearZ":0.1,"farZ":100}""";
    private static int _passed;

    // Independent protocol examples, not derived from the implementation table. Each case tests
    // the name, method, exact parameters, one round trip and both forms of MCP result content.
    private static readonly (string Tool, string Method, string Args, string Result)[] Cases =
    [
        ("assets.list", "assets.list", "{}", """{"ok":[]}"""),
        ("assets.rename_texture", "assets.renameTexture",
            $$$"""{"asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}","displayName":"blue_probe"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.move_texture", "assets.moveTexture",
            $$$"""{"asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}","expectedLogicalPath":"textures/probe.png","destinationLogicalPath":"textures/outside/probe.png"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.check_texture_removal", "assets.checkTextureRemoval",
            $$$"""{"asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}","state":"Checking","blockers":[],"truncated":false,"incomplete":false,"diagnostic":""}}"""),
        ("assets.texture_removal_check_status", "assets.textureRemovalCheckStatus",
            $$$"""{"checkId":"{{{Material}}}"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}","state":"Ready","blockers":[],"truncated":false,"incomplete":false,"diagnostic":""}}"""),
        ("assets.remove_texture", "assets.removeTexture",
            $$$"""{"asset":"{{{Entity}}}","expectedGeneration":"{{{Material}}}","checkId":"{{{Material}}}"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.get", "assets.get", $$$"""{"guid":"{{{Entity}}}"}""", $$$"""{"ok":{"guid":"{{{Entity}}}","type":"mesh","source":"assets:mesh.txt","artifactSchema":7,"sourceSchema":null,"tool":"test/1","dependencies":[]}}"""),
        ("assets.content_metrics", "assets.contentMetrics", $$$"""{"guids":["{{{Entity}}}"]}""",
            $$$"""{"ok":{"rows":[{"guid":"{{{Entity}}}","mesh":{"artifactSchema":5,"indexedTriangles":42}}]}}"""),
        ("assets.static_group", "assets.staticGroup", $$$"""{"guid":"{{{Entity}}}"}""",
            $$$"""{"ok":{"scene":"{{{Entity}}}","name":"storefront","nodes":[{"parent":null,"position":[1,0,0],"eulerRadians":[0,0,0],"scale":[1,1,1],"renderable":{"mesh":"{{{Material}}}","material":null}},{"parent":0,"position":[0,1,0],"eulerRadians":[0,0,0],"scale":[1,1,1],"renderable":{"mesh":"{{{Material}}}","material":"{{{Entity}}}"}}]}}"""),
        ("assets.preview_mesh", "assets.previewMesh", $$$"""{"guid":"{{{Entity}}}"}""", PreviewMetadata),
        ("assets.preview_mesh_material", "assets.previewMeshMaterial", PairPreviewArgs, PairPreviewMetadata),
        ("assets.material_read", "assets.materialRead", $$$"""{"material":"{{{Material}}}"}""",
            $$$"""{"ok":{"material":"{{{Material}}}","recipe":{{{DraftRecipe}}},"editable":false,"activeGeneration":null}}"""),
        ("assets.material_save", "assets.materialSave", $$$"""{"mode":"Create","name":"sample","values":{{{DraftValues}}}}""",
            $$$"""{"ok":{"mode":"Create","name":"sample","jobId":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.material_status", "assets.materialStatus", "{}", """{"ok":{"activeGeneration":null,"workspaceNeedsRepair":false}}"""),
        ("assets.preview_material_draft", "assets.previewMaterialDraft", DraftArgs, DraftMetadata),
        ("assets.material_read_with_maps", "assets.materialReadWithMaps", $$$"""{"material":"{{{Material}}}"}""",
            $$$"""{"ok":{"material":"{{{Material}}}","recipe":{{{MapRecipe}}},"editable":false,"activeGeneration":null}}"""),
        ("assets.material_save_with_maps", "assets.materialSaveWithMaps", $$$"""{"mode":"Create","name":"sample","values":{{{MapValues}}}}""",
            $$$"""{"ok":{"mode":"Create","name":"sample","jobId":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.preview_material_draft_with_maps", "assets.previewMaterialDraftWithMaps", MapArgs, MapMetadata),
        ("assets.material_read_with_metallic_roughness", "assets.materialReadWithMetallicRoughness", $$$"""{"material":"{{{Material}}}"}""",
            $$$"""{"ok":{"material":"{{{Material}}}","recipe":{{{PackedRecipe}}},"editable":false,"activeGeneration":null}}"""),
        ("assets.material_save_with_metallic_roughness", "assets.materialSaveWithMetallicRoughness", $$$"""{"mode":"Create","name":"sample","values":{{{PackedValues}}}}""",
            $$$"""{"ok":{"mode":"Create","name":"sample","jobId":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.preview_material_draft_with_metallic_roughness", "assets.previewMaterialDraftWithMetallicRoughness", PackedArgs, PackedMetadata),
        ("assets.material_read_with_occlusion", "assets.materialReadWithOcclusion", $$$"""{"material":"{{{Material}}}"}""",
            $$$"""{"ok":{"material":"{{{Material}}}","recipe":{{{OcclusionRecipe}}},"editable":false,"activeGeneration":null}}"""),
        ("assets.material_save_with_occlusion", "assets.materialSaveWithOcclusion", $$$"""{"mode":"Create","name":"sample","values":{{{OcclusionValues}}}}""",
            $$$"""{"ok":{"mode":"Create","name":"sample","jobId":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.preview_material_draft_with_occlusion", "assets.previewMaterialDraftWithOcclusion", OcclusionArgs, OcclusionMetadata),
        ("assets.material_read_with_combined_maps", "assets.materialReadWithCombinedMaps", $$$"""{"material":"{{{Material}}}"}""",
            $$$"""{"ok":{"material":"{{{Material}}}","recipe":{{{CombinedRecipe}}},"editable":false,"activeGeneration":null}}"""),
        ("assets.material_save_with_combined_maps", "assets.materialSaveWithCombinedMaps", $$$"""{"mode":"Create","name":"sample","values":{{{CombinedValues}}}}""",
            $$$"""{"ok":{"mode":"Create","name":"sample","jobId":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.preview_material_draft_with_combined_maps", "assets.previewMaterialDraftWithCombinedMaps", CombinedArgs, CombinedMetadata),
        ("assets.import", "assets.import", """{"name":"sample","mode":"Register"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","name":"sample","mode":"Register","state":"Running"}}"""),
        ("assets.import_status", "assets.importStatus", "{}", """{"ok":{"activeGeneration":null,"job":null}}"""),
        ("assets.texture_import", "assets.textureImport", """{"name":"sample","mode":"Register"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","name":"sample","mode":"Register","state":"Running"}}"""),
        ("assets.texture_import_status", "assets.textureImportStatus", "{}",
            """{"ok":{"activeGeneration":null,"job":null,"workspaceNeedsRepair":true}}"""),
        ("assets.normal_map_import", "assets.normalMapImport", """{"name":"sample","mode":"Register"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","name":"sample","mode":"Register","state":"Running"}}"""),
        ("assets.normal_map_import_status", "assets.normalMapImportStatus", "{}",
            """{"ok":{"activeGeneration":null,"job":null,"workspaceNeedsRepair":true}}"""),
        ("assets.metallic_roughness_import", "assets.metallicRoughnessImport", """{"name":"sample","mode":"Register"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","name":"sample","mode":"Register","state":"Running"}}"""),
        ("assets.metallic_roughness_import_status", "assets.metallicRoughnessImportStatus", "{}",
            """{"ok":{"activeGeneration":null,"job":null,"workspaceNeedsRepair":true}}"""),
        ("assets.occlusion_import", "assets.occlusionImport", """{"name":"sample","mode":"Register"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","name":"sample","mode":"Register","state":"Running"}}"""),
        ("assets.occlusion_import_status", "assets.occlusionImportStatus", "{}",
            """{"ok":{"activeGeneration":null,"job":null,"workspaceNeedsRepair":true}}"""),
        ("assets.rebuild", "assets.rebuild", $$$"""{"asset":"{{{Entity}}}"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","asset":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.static_group_reimport_review", "assets.staticGroupReimportReview", $$$"""{"mode":"begin","scene":"{{{Entity}}}"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","scene":"{{{Entity}}}","generation":"{{{Material}}}","name":"storefront","state":"Pending","diagnostic":"","rows":[]}}"""),
        ("assets.commit_static_group_reimport", "assets.commitStaticGroupReimport", $$$"""{"id":"{{{Material}}}"}""",
            $$$"""{"ok":{"id":"{{{Material}}}","asset":"{{{Entity}}}","state":"Running"}}"""),
        ("assets.rebuild_status", "assets.rebuildStatus", "{}", """{"ok":{"activeGeneration":null,"job":null}}"""),
        ("world.list_entities", "connection.listEntities", "{}", $$$"""["{{{Entity}}}"]"""),
        ("world.get_property", "connection.getProperty", "{\"address\":" + WorldAddress + "}", """{"ok":{"u64":"18446744073709551615"}}"""),
        ("world.submit_transaction", "connection.submitTransaction", """{"commands":[]}""", """{"first":18446744073709551615,"count":0}"""),
        ("world.drain_failures", "connection.drainFailures", "{}", "[]"),
        ("world.schema", "connection.schema", "{}", """[{"id":"0x123456789abcdef0","name":"world::Light","kind":"Struct","version":1,"fields":[{"id":"0xfedcba9876543210","name":"intensity","kind":"Primitive","primitive":"Float32","type":"0x0000000000000000","flags":3,"offset":8}],"constants":[]}]"""),
        ("authoring.list_nodes", "authoring.listNodes", "{}", $$$"""{"ok":[{"node":"{{{Entity}}}","parent":null,"name":"名 quoted"}]}"""),
        ("authoring.get_property", "authoring.getProperty", "{\"address\":" + SceneAddress + "}", """{"ok":{"f32":-0}}"""),
        ("authoring.submit_transaction", "authoring.submitTransaction", """{"commands":[]}""", """{"first":1,"count":0}"""),
        ("authoring.drain_failures", "authoring.drainFailures", "{}", "[]"),
        ("authoring.open", "authoring.open", "{}", """{"ok":null}"""),
        ("authoring.document", "authoring.document", "{}", $$$"""{"scene":"{{{Entity}}}","provenance":"Imported","source":"C:\\源\\scene.txt","nodeCount":3}"""),
        ("authoring.apply", "authoring.apply", "{}", """{"ok":null}"""),
        ("authoring.apply_tracked", "authoring.applyTracked", "{}", $$$"""{"ok":{"id":"{{{Entity}}}","documentRevision":3}}"""),
        ("authoring.apply_status", "authoring.applyStatus", "{}", $$$"""{"ok":{"currentDocumentRevision":3,"request":{"receipt":{"id":"{{{Entity}}}","documentRevision":3},"state":"Failed","error":"ScenePreparationFailed"},"projection":null}}"""),
        ("authoring.save", "authoring.save", "{}", """{"ok":null}"""),
        ("authoring.document_state", "authoring.documentState", "{}", """{"ok":null}"""),
        ("authoring.save_if_current", "authoring.saveIfCurrent", $$$"""{"expected":{"documentId":"{{{Entity}}}","documentRevision":3}}""",
            $$$"""{"ok":{"documentId":"{{{Entity}}}","documentRevision":3,"lastPersistedRevision":3,"dirty":false,"source":"scene.txt","scene":"{{{Entity}}}","provenance":"HandAuthored"}}"""),
        ("authoring.reopen_if_current", "authoring.reopenIfCurrent", """{"expected":null}""",
            $$$"""{"ok":{"documentId":"{{{Entity}}}","documentRevision":1,"lastPersistedRevision":1,"dirty":false,"source":"scene.txt","scene":"{{{Entity}}}","provenance":"HandAuthored"}}"""),
        ("authoring.create_scene", "authoring.createScene", """{"name":"sample"}""", $$$"""{"ok":{"scene":"{{{Entity}}}","source":"scenes/saved/save_sample/scene.scene.txt"}}"""),
        ("assets.scan_project", "assets.scanProject", "{}",
            $$$"""{"ok":{"id":"{{{Entity}}}","pending":true,"catalogReady":false,"roots":[]}}"""),
        ("assets.project_scan_status", "assets.projectScanStatus", $$$"""{"id":"{{{Entity}}}"}""",
            $$$"""{"ok":{"id":"{{{Entity}}}","pending":false,"catalogReady":true,"roots":[{"kind":"Inbox","coverage":"Complete","diagnostic":"","sources":[]},{"kind":"Prefabs","coverage":"Unavailable","diagnostic":"unavailable","sources":[]}]}}"""),
        ("assets.prefab_revision", "assets.prefabRevision", $$$"""{"guid":"{{{Entity}}}"}""",
            $$$"""{"ok":{"prefab":"{{{Entity}}}","revision":"{{{PrefabRevision}}}"}}"""),
        ("authoring.update_prefab", "authoring.updatePrefab",
            $$$"""{"node":"{{{Entity}}}","prefab":"{{{Material}}}","revision":"{{{PrefabRevision}}}","expected":{"documentId":"{{{Entity}}}","documentRevision":3}}""",
            $$$"""{"ok":{"registration":{"prefab":"{{{Material}}}","source":"prefabs/prefab_sample/source.scene.txt","documentRevision":3},"previousRevision":"{{{PrefabRevision}}}","revision":"{{{PrefabRevision}}}","changed":false}}"""),
        ("authoring.sync_prefab", "authoring.syncPrefab",
            $$$"""{"node":"{{{Entity}}}","revision":"{{{PrefabRevision}}}","expected":{"documentId":"{{{Entity}}}","documentRevision":3}}""",
            $$$"""{"ok":{"document":{"documentId":"{{{Entity}}}","documentRevision":3},"before":{"source":"scene","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"},"after":{"source":"scene","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"},"changed":false,"affectsProjection":false}}"""),
        ("authoring.replay_prefab", "authoring.replayPrefab",
            $$$"""{"node":"{{{Entity}}}","expected":{"documentId":"{{{Entity}}}","documentRevision":3},"before":{"source":"scene","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"},"after":{"source":"scene too","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"}}""",
            $$$"""{"ok":{"document":{"documentId":"{{{Entity}}}","documentRevision":4},"before":{"source":"scene","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"},"after":{"source":"scene too","parent":null,"slots":[1],"order":"{{{PrefabRevision}}}"},"changed":true,"affectsProjection":true}}"""),
        ("authoring.create_prefab", "authoring.createPrefab",
            $$$"""{"name":"sample","node":"{{{Entity}}}","expected":{"documentId":"{{{Entity}}}","documentRevision":3}}""",
            $$$"""{"ok":{"prefab":"{{{Material}}}","source":"prefabs/prefab_sample/source.scene.txt","documentRevision":3}}"""),
        ("assets.prefab", "assets.prefab", $$$"""{"guid":"{{{Entity}}}"}""",
            $$$"""{"ok":{"scene":"{{{Entity}}}","name":"sample","nodes":[{"parent":null,"position":[0,0,0],"eulerRadians":[0,0,0],"scale":[1,1,1],"renderable":{"mesh":"{{{Material}}}","material":null},"name":"Chair"}]}}"""),
        ("authoring.recovery_status", "authoring.recoveryStatus", "{}",
            """{"ok":{"capture":"Idle","protectedRevision":null,"copy":null,"preview":null}}"""),
        ("authoring.restore_recovery", "authoring.restoreRecovery",
            $$$$"""{"copyId":"{{{{Entity}}}}","expected":{"documentId":"{{{{Entity}}}}","documentRevision":3}}""",
            $$$$"""{"ok":{"copyId":"{{{{Entity}}}}","document":{"documentId":"52052052-0002-4052-8052-000000000002","documentRevision":4,"lastPersistedRevision":3,"scene":"{{{{Material}}}}","source":"recovery.scene.txt","provenance":"HandAuthored","dirty":true}}}"""),
        ("authoring.discard_recovery", "authoring.discardRecovery",
            $$$$"""{"copyId":"{{{{Entity}}}}","expected":{"documentId":"{{{{Entity}}}}","documentRevision":3}}""",
            $$$$"""{"ok":{"copyId":"{{{{Entity}}}}","document":{"documentId":"{{{{Entity}}}}","documentRevision":3,"lastPersistedRevision":3,"scene":"{{{{Material}}}}","source":"recovery.scene.txt","provenance":"HandAuthored","dirty":false}}}"""),
        ("authoring.save_as", "authoring.saveAs", """{"name":"sample"}""", $$$"""{"ok":{"scene":"{{{Entity}}}","source":"scenes/saved/save_sample/scene.scene.txt","documentRevision":3}}"""),
        ("authoring.active_camera", "authoring.activeCamera", "{}", """{"ok":null}"""),
        ("authoring.schema", "authoring.schema", "{}", """[{"id":"0x123456789abcdef0","name":"scene::Light","kind":"Enum","version":2,"fields":[],"constants":[{"name":"Point","value":-1}]}]"""),
        ("control.status", "control.status", "{}", $$$"""{"paused":false,"frame":18446744073709551615,"scene":"{{{Entity}}}","sceneGeneration":2}"""),
        ("control.pause", "control.pause", "{}", "null"),
        ("control.resume", "control.resume", "{}", "null"),
        ("control.step", "control.step", """{"request":{"frames":2,"image":null,"withOverlay":true}}""", """{"ok":{"frame":2,"applied":true,"data":{"directionalLights":[],"pointLights":[],"view":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"projection":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"drawItemCount":3},"image":null}}"""),
        ("control.raycast", "control.raycast", """{"ray":{"origin":[0,1,2],"direction":[0,0,-1]}}""", $$$"""{"ok":{"entity":"{{{Entity}}}","distance":1e-05}}"""),
        ("control.viewport_visibility", "control.viewportVisibility", "{}",
            """{"ok":{"sceneGeneration":4,"revision":7,"presented":true,"owner":"None","policy":null}}"""),
        ("control.set_viewport_visibility", "control.setViewportVisibility",
            """{"sceneGeneration":4,"revision":7,"policy":null}""",
            """{"ok":{"sceneGeneration":4,"revision":8,"presented":false,"owner":"None","policy":null}}"""),
        ("control.pick_viewport", "control.pickViewport",
            """{"sceneGeneration":4,"revision":8,"kind":"Selection","rays":[{"origin":[0,0,2],"direction":[0,0,-1]}]}""",
            """{"ok":{"sceneGeneration":4,"revision":8,"hit":null}}"""),
        ("control.playtest_view", "control.playtestView", """{"op":"status","intent":null}""",
            """{"ok":{"phase":"Idle","intent":0,"generation":0,"sequence":0,"marker":null,"start":null}}"""),
        ("control.pick_viewport_rectangle", "control.pickViewportRectangle",
            """{"viewport":{"sceneGeneration":4,"revision":8},"camera":{"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"fovYRadians":1,"nearZ":0.125,"farZ":16},"extent":{"width":160,"height":90},"rectangle":{"left":10,"top":12,"right":50,"bottom":40}}""",
            """{"ok":{"viewport":{"sceneGeneration":4,"revision":8},"camera":{"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],"fovYRadians":1,"nearZ":0.125,"farZ":16},"extent":{"width":160,"height":90},"rectangle":{"left":10,"top":12,"right":50,"bottom":40},"nodes":[]}}"""),
        ("control.pick_material_binding", "control.pickMaterialBinding",
            """{"ray":{"origin":[0,0,2],"direction":[0,0,-1]},"minDistance":0,"maxDistance":4,"sceneGeneration":7}""",
            $$$"""{"ok":{"sceneGeneration":7,"entity":"{{{Entity}}}","mesh":"{{{Material}}}","material":"{{{Material}}}","distance":2,"slot":"Renderable.materialAsset"}}"""),
        ("control.pick_alignment_faces", "control.pickAlignmentFaces",
            """{"rays":[{"origin":[0,0,2],"direction":[0,0,-1]}]}""",
            $$$"""{"ok":{"sceneGeneration":7,"faces":[{"entity":"{{{Entity}}}","mesh":"{{{Material}}}","triangles":[2,3],"distance":2,"corners":[[-1,-1,0],[1,-1,0],[1,1,0],[-1,1,0]],"normal":[0,0,1],"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]}]}}"""),
        ("control.viewport_navigation", "control.viewportNavigation", $$$"""{"targets":["{{{Entity}}}"]}""",
            $$$"""{"ok":{"sceneGeneration":2,"sceneCamera":{"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,10,1],"fovYRadians":1,"nearZ":0.25,"farZ":100},"bounds":[{"entity":"{{{Entity}}}","kind":"origin","min":[1,2,3],"max":[1,2,3]}]}}"""),
        ("control.set_viewport_camera", "control.setViewportCamera", "{\"camera\":" + Camera + "}", "null"),
        ("control.set_viewport_overlay", "control.setViewportOverlay", """{"overlay":{"selection":[],"groups":[]}}""", """{"ok":null}"""),
        ("control.diagnostics", "control.diagnostics", """{"after":18446744073709551615,"max":20}""", """{"entries":[{"sequence":2,"severity":"warning","message":"原样\n<&>"}],"latest":2,"dropped":0}"""),
    ];

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--ui-mcp"))
        {
            string? Arg(string name)
            {
                int idx = Array.IndexOf(args, name);
                return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
            }
            return await UiMcpTests.Run(
                Arg("--host") ?? typeof(ToolRegistry).Assembly.Location,
                Arg("--repo") ?? Directory.GetCurrentDirectory());
        }
        if (args.Contains("--anim-mcp"))
        {
            int idx = Array.IndexOf(args, "--host");
            string host = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : typeof(ToolRegistry).Assembly.Location;
            return await AnimMcpTests.Run(host);
        }
        if (args.Contains("--vfx-mcp"))
        {
            int idx = Array.IndexOf(args, "--host");
            string host = idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : typeof(ToolRegistry).Assembly.Location;
            return await VfxMcpTests.Run(host);
        }
        if (args.Contains("--experiment-mcp"))
        {
            string? Arg(string name)
            {
                int idx = Array.IndexOf(args, name);
                return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
            }
            return await ExperimentMcpTests.Run(
                Arg("--host") ?? typeof(ToolRegistry).Assembly.Location,
                Arg("--sample-dir") ?? Path.Combine(Directory.GetCurrentDirectory(), "examples", "csharp", "Tidefront"),
                Arg("--cli-dll") ?? throw new ArgumentException("--experiment-mcp requires --cli-dll"),
                Arg("--oracle-dll") ?? throw new ArgumentException("--experiment-mcp requires --oracle-dll"));
        }
        if (args.Contains("--integration"))
        {
            string? Argument(string name)
            {
                int index = Array.IndexOf(args, name);
                return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
            }
            string? runtime = Argument("--runtime");
            if (runtime is null) { Console.Error.WriteLine("--integration requires --runtime <path>"); return 2; }
            return await IntegrationTest.Run(runtime, Argument("--host") ?? typeof(ToolRegistry).Assembly.Location,
                Argument("--scene") ?? "integrated_showcase_demo", Argument("--output-dir") ?? Path.Combine("build", "mcp-integration"));
        }
        if (args.Contains("--fake-host")) return await FakeHost(false);
        if (args.Contains("--result-host")) return await FakeHost(true);
        if (args.Contains("--m3-host")) return await FakeHost(false, new QueueSession { RejectCommands = true });
        try
        {
            MappingChecks();
            ArgumentChecks();
            RefusalChecks();
            await McpChecks();
            await VersionChecks();
            int at = Array.IndexOf(args, "--repo");
            string repo = at >= 0 ? args[at + 1] : Directory.GetCurrentDirectory();
            CompositionChecks(repo);
            EventAndFailureChecks();
            CaptureChecks();
            await M3McpChecks();
            await SessionChecks.Run(Check);
            await SessionChecks.DocumentHandoff(Check);
            await SessionChecks.RunHost(Check);
            Console.WriteLine($"MCP M3: {_passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"MCP M3: {_passed} checks passed, FAILED: {e}");
            return 1;
        }
    }

    private static void Check(bool passed, string context)
    {
        if (!passed) throw new InvalidOperationException(context);
        ++_passed;
    }

    private static CallToolRequestParams Request(string name, string arguments) => new()
    {
        Name = name,
        Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments),
    };

    private static void MappingChecks()
    {
        Check(ToolRegistry.Mappings.Select(m => m.Tool.Name).Order()
            .SequenceEqual(Cases.Select(c => c.Tool).Append("control.capture_render_look").Append("control.capture_material_diagnostic")
                .Append("control.capture_directional_shadow_diagnostic").Append("control.capture_normal_roughness_diagnostic")
                .Append("control.pick_glass_material_binding").Append("control.capture_glass_diagnostic")
                .Append("control.capture_metallic_environment_diagnostic").Order()),
            "exactly the approved exact-tier names, without subscription management");
        Check(ToolRegistry.Mappings.Select(m => m.Method).Distinct().Count() == Cases.Length + 7, "one distinct wire method per tool");
        foreach (var c in Cases)
        {
            FakeSession session = new() { Response = FixtureEnvelope(c.Method, c.Result) };
            CallToolResult result = new ToolRegistry(session).Invoke(Request(c.Tool, c.Args));
            Check(result.IsError != true, c.Tool + " succeeds");
            Check(session.Calls.Count == 1 && session.Calls[0].Method == c.Method, c.Tool + " exact method and one round trip");
            Check(Json.Write(session.Calls[0].Parameters) == Json.Write(Json.Parse(c.Args)), c.Tool + " arguments unchanged");
            CheckAssetResult(result, c.Method, c.Result, c.Tool);
            string description = ToolRegistry.Mappings.Single(m => m.Tool.Name == c.Tool).Tool.Description ?? "";
            Check(c.Tool == "assets.content_metrics" ? description.Contains("Read-only metadata") :
                c.Tool is "assets.static_group_reimport_review" or "assets.commit_static_group_reimport" ? description.Contains("Runtime restart") :
                c.Tool == "assets.rebuild" ? description.Contains("Admit a rebuild") && description.Contains("Runtime restart") :
                c.Tool == "assets.rename_texture" ? description.Contains("display rename") && description.Contains("Runtime restart") :
                c.Tool == "assets.move_texture" ? description.Contains("logical Assets move") && description.Contains("Runtime restart") :
                c.Tool == "assets.check_texture_removal" ? description.Contains("reference check") && description.Contains("Runtime restart") :
                c.Tool == "assets.remove_texture" ? description.Contains("Ready receipt") && description.Contains("Runtime restart") :
                c.Tool == "assets.import" ? description.Contains("Register a project") && description.Contains("Runtime restart") :
                (c.Tool is "assets.texture_import" or "assets.normal_map_import" or "assets.metallic_roughness_import" or "assets.occlusion_import") ? description.Contains("Register one managed") && description.Contains("Runtime restart") :
                (c.Tool is "assets.material_save" or "assets.material_save_with_maps" or "assets.material_save_with_metallic_roughness" or "assets.material_save_with_occlusion" or "assets.material_save_with_combined_maps") ? description.Contains("before retrying") && description.Contains("Runtime restart") :
                c.Tool == "assets.material_status" ? description.Contains("not a receipt") && description.Contains("Runtime restart") :
                c.Tool.StartsWith("assets.") ? description.Contains("Read-only") && description.Contains("Runtime restart") :
                description.Contains("authoring.apply") && (c.Tool.StartsWith("authoring.")
                ? description.Contains("document") : description.Contains("disposable")), c.Tool + " editing model stated");
        }
        CheckCall("authoring.document", "{}", "null");
        const string fingerprintOption = """{"withSourceFingerprint":true}""";
        CheckCall("authoring.document_state", fingerprintOption, """{"ok":null}""");
        const string witness = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        CheckCall("authoring.document_state", fingerprintOption,
            $$$"""{"ok":{"documentId":"{{{Entity}}}","documentRevision":3,"lastPersistedRevision":3,"dirty":false,"source":"scene.txt","scene":"{{{Entity}}}","provenance":"HandAuthored","sourceFingerprint":"{{{witness}}}"}}""");
        var legacyFingerprint = new FakeSession
        {
            Response = """{"error":{"code":"BadRequest","message":"malformed or missing expected empty parameters or withEnvironment"}}""",
        };
        var unsupportedFingerprint = new ToolRegistry(legacyFingerprint).Invoke(Request("authoring.document_state", fingerprintOption));
        Check(unsupportedFingerprint.IsError == true && unsupportedFingerprint.Content.OfType<TextContentBlock>().Any(text => text.Text.Contains("Unsupported", StringComparison.Ordinal)),
            "legacy fingerprint read is refused");
        var invalidFingerprint = new ToolRegistry(new FakeSession()).Invoke(
            Request("authoring.document_state", """{"withEnvironment":true,"withSourceFingerprint":true}"""));
        Check(invalidFingerprint.IsError == true, "document state refuses mixed opt-ins");
        var invalidSky = new ToolRegistry(new FakeSession()).Invoke(
            Request("authoring.document_state", """{"withSkyBackground":true,"withEnvironment":true}"""));
        Check(invalidSky.IsError == true, "scene environment and sky require separate reads");
        CheckCall("control.raycast", Cases.Single(c => c.Tool == "control.raycast").Args, """{"ok":null}""");
        CheckCall("control.set_viewport_camera", """{"camera":null}""", "null");
        CheckCall("control.set_viewport_overlay", """{"overlay":null}""", """{"ok":null}""");
        CheckCall("control.step", """{"request":{"frames":0,"image":null}}""", """{"ok":null}""");
        var step = Cases.Single(c => c.Tool == "control.step");
        string exposure = step.Result.Replace("\"drawItemCount\":3", "\"drawItemCount\":3,\"exposureCompensationEv\":0",
            StringComparison.Ordinal);
        CheckCall("control.step", step.Args, exposure);
        string failedJob = """{"ok":{"activeGeneration":null,"job":{"id":"GUID","asset":"GUID","state":"Failed","failure":{"stage":"Pipeline","code":"BuildFailed","diagnostic":"test","exitCode":4}}}}"""
            .Replace("GUID", Entity, StringComparison.Ordinal);
        FakeSession failed = new() { Response = "{\"result\":" + failedJob + "}" };
        CallToolResult failedResult = new ToolRegistry(failed).Invoke(Request("assets.rebuild_status", "{}"));
        Check(failedResult.IsError == true && failed.Calls.Count == 1, "failed rebuild status is a single tool error");
        CheckForward(failedResult, failedJob, "failed rebuild preserves job payload");
    }

    private static string FixtureEnvelope(string method, string result)
    {
        if (method is "assets.previewMaterialDraft" or "assets.previewMaterialDraftWithMaps" or "assets.previewMaterialDraftWithMetallicRoughness" or "assets.previewMaterialDraftWithOcclusion" or "assets.previewMaterialDraftWithCombinedMaps")
            result = result.Insert(result.Length - 2, ",\"pngBase64\":\"" + Convert.ToBase64String(PreviewPng) + "\"");
        return "{\"id\":7,\"result\":" + result + "}";
    }

    private static void CheckForward(CallToolResult result, string expected, string context)
    {
        Check(result.Content.Count == 1 && result.Content[0] is TextContentBlock text && text.Text == expected,
            context + " verbatim JSON text");
        // The MCP SDK deserializes JSON null to nullable JsonElement's null; arrays and objects
        // must retain their exact wire value, with no result wrapper or SDK object model.
        Check(result.StructuredContent is JsonElement structured
            ? Json.Write(Json.Parse(structured.GetRawText())) == expected : expected == "null",
            context + " verbatim structured JSON (no SDK type serialization or wrapper)");
    }

    private static void CheckAssetResult(CallToolResult result, string method, string expected, string context)
    {
        if (method is not ("assets.previewMesh" or "assets.previewMeshMaterial" or "assets.previewMaterialDraft" or "assets.previewMaterialDraftWithMaps" or "assets.previewMaterialDraftWithMetallicRoughness" or "assets.previewMaterialDraftWithOcclusion" or "assets.previewMaterialDraftWithCombinedMaps")) { CheckForward(result, expected, context); return; }
        CheckPreviewImage(result, context);
        CheckForward(new CallToolResult { Content = [result.Content[0]], StructuredContent = result.StructuredContent },
            expected, context + " metadata without duplicated PNG");
    }

    private static void CheckPreviewImage(CallToolResult result, string context) =>
        Check(result.Content.Count == 2 && result.Content[1] is ImageContentBlock image && image.MimeType == "image/png"
            && image.DecodedData.Span.SequenceEqual(PreviewPng), context + " exactly one PNG image block with the original bytes");

    private static void CheckCall(string name, string arguments, string response)
    {
        FakeSession session = new() { Response = "{\"result\":" + response + "}" };
        CallToolResult result = new ToolRegistry(session).Invoke(Request(name, arguments));
        Check(result.IsError != true && session.Calls.Count == 1, name + " valid shape reaches wire");
        Check(Json.Write(session.Calls[0].Parameters) == Json.Write(Json.Parse(arguments)), name + " preserves every supplied argument");
        CheckForward(result, response, name);
    }

    private static void ArgumentChecks()
    {
        string[] values = ["""{"u64":"18446744073709551615"}""", """{"f32":"nan"}""", """{"f32":"inf"}""",
            """{"f32":"-inf"}""", """{"vec3":[-0,1e-05,3.4028235e+38]}""", """{"vec4":[1,2,3,4]}""",
            $$$"""{"assetGuid":"{{{Entity}}}"}""", $$$"""{"entityGuid":"{{{Entity}}}"}""", """{"enum":-1}""", """{"absent":true}"""];
        foreach (string value in values)
        {
            CheckCall("world.submit_transaction", "{\"commands\":[{\"kind\":\"SetProperty\",\"address\":"
                + WorldAddress + ",\"value\":" + value + "}]}", """{"first":1,"count":1}""");
            CheckCall("authoring.submit_transaction", "{\"commands\":[{\"kind\":\"SetProperty\",\"address\":"
                + SceneAddress + ",\"value\":" + value + "}]}", """{"first":1,"count":1}""");
        }
        string worldCommands = $$$"""{"commands":[{"kind":"CreateEntity","entity":"{{{Entity}}}"},{"kind":"DestroyEntity","entity":"{{{Entity}}}"},{"kind":"AddComponent","entity":"{{{Entity}}}","component":"{{{TypeId}}}"},{"kind":"RemoveComponent","entity":"{{{Entity}}}","component":"{{{TypeId}}}"}]}""";
        CheckCall("world.submit_transaction", worldCommands, """{"first":1,"count":4}""");
        string authoringCommands = $$$"""{"commands":[{"kind":"CreateNode","node":null,"position":0,"components":["{{{TypeId}}}"]},{"kind":"CreateNode","node":"{{{Entity}}}","position":1,"components":[]},{"kind":"DestroyNode","node":"{{{Entity}}}"},{"kind":"AddComponent","node":"{{{Entity}}}","component":"{{{TypeId}}}"},{"kind":"RemoveComponent","node":"{{{Entity}}}","component":"{{{TypeId}}}"},{"kind":"SetParent","node":"{{{Entity}}}","parent":null},{"kind":"SetParent","node":"{{{Entity}}}","parent":"{{{Entity}}}"},{"kind":"SetActiveCamera","camera":null},{"kind":"SetActiveCamera","camera":"{{{Entity}}}"}]}""";
        CheckCall("authoring.submit_transaction", authoringCommands, """{"first":1,"count":9}""");
        string overlay = $$$"""{"overlay":{"selection":["{{{Entity}}}"],"groups":[{"anchor":null,"segments":[{"a":[0,0,0],"b":[1,1,1],"color":[1,0,0,1],"depth":"Tested","width":1}],"triangles":[{"a":[0,0,0],"b":[1,0,0],"c":[0,1,0],"color":[0,1,0,1],"depth":"OnTop"}],"points":[{"p":[0,0,0],"color":[0,0,1,1],"depth":"OnTop","size":2}]},{"anchor":{"position":[0,1,2],"pixelsPerUnit":0},"segments":[],"triangles":[],"points":[]}]}}""";
        // pixelsPerUnit=0 is a Runtime refusal, not a host-side policy check.
        CheckCall("control.set_viewport_overlay", overlay, """{"ok":null}""");
        CheckCall("control.set_viewport_camera", "{\"camera\":" + Camera.Replace("0.1", "0") + "}", "null");
        CheckCall("control.raycast", """{"ray":{"origin":["nan",0,0],"direction":[0,0,0]}}""", """{"ok":null}""");
        CheckCall("world.get_property", """{"address":{"entity":"not-a-guid","component":"unknown","field":"unknown"}}""", """{"ok":null}""");
        CheckCall("assets.get", """{"guid":"not-a-guid"}""", """{"ok":{"future":"raw DTO, intentionally not typed here"}}""");

        (string Tool, string Args)[] invalid =
        [
            ("assets.list", """{"extra":1}"""), ("assets.get", "{}"), ("assets.get", """{"guid":1}"""),
            ("assets.preview_mesh", "{}"), ("assets.preview_mesh", """{"guid":1}"""),
            ("assets.preview_mesh", """{"guid":"00000000-0000-0000-0000-000000000000"}"""),
            ("assets.preview_mesh", """{"guid":"11111111-2222-4333-8444-55555555555A"}"""),
            ("assets.preview_mesh", $$$"""{"guid":"{{{Entity}}}","width":256}"""),
            ("assets.preview_mesh_material", $$$"""{"meshGuid":"{{{Entity}}}"}"""),
            ("assets.preview_mesh_material", $$$"""{"meshGuid":1,"materialGuid":"{{{Material}}}"}"""),
            ("assets.preview_mesh_material", $$$"""{"meshGuid":"{{{Entity}}}","materialGuid":"00000000-0000-0000-0000-000000000000"}"""),
            ("assets.preview_mesh_material", $$$"""{"meshGuid":"{{{Entity}}}","materialGuid":"{{{Material.ToUpperInvariant()}}}"}"""),
            ("assets.preview_mesh_material", $$$"""{"meshGuid":"{{{Entity}}}","materialGuid":"{{{Material}}}","width":256}"""),
            ("assets.metallic_roughness_import", """{"name":"sample","mode":"Unknown"}"""),
            ("assets.metallic_roughness_import_status", """{"jobId":null}"""),
            ("assets.preview_material_draft_with_metallic_roughness", MapArgs),
            ("assets.preview_material_draft_with_occlusion", PackedArgs),
            ("assets.preview_material_draft_with_occlusion", CombinedArgs),
            ("assets.rebuild", "{}"), ("assets.rebuild_status", """{"jobId":null}"""),
            ("world.list_entities", """{"extra":1}"""), ("world.get_property", "{}"),
            ("world.get_property", """{"address":null}"""), ("world.get_property", "{\"address\":" + SceneAddress + "}"),
            ("authoring.get_property", "{\"address\":" + WorldAddress + "}"),
            ("world.submit_transaction", """{"commands":null}"""),
            ("world.submit_transaction", """{"commands":[{"kind":"SetParent","node":"x","parent":null}]}"""),
            ("authoring.submit_transaction", """{"commands":[{"kind":"CreateEntity","entity":"x"}]}"""),
            ("authoring.submit_transaction", """{"commands":[{"kind":"CreateNode","position":0,"components":[]}]}"""),
            ("world.submit_transaction", "{\"commands\":[{\"kind\":\"SetProperty\",\"address\":" + WorldAddress + ",\"value\":{\"f32\":1,\"enum\":1}}]}"),
            ("world.submit_transaction", "{\"commands\":[{\"kind\":\"SetProperty\",\"address\":" + WorldAddress + ",\"value\":{\"absent\":false}}]}"),
            ("control.step", """{"request":{"frames":1.5,"image":null}}"""),
            ("control.step", """{"request":{"frames":1}}"""),
            ("control.step", """{"request":{"frames":1,"image":null,"withOverlay":"yes"}}"""),
            ("control.raycast", """{"ray":{"origin":[0,0],"direction":[0,0,1]}}"""),
            ("control.set_viewport_camera", """{"camera":{"worldMatrix":[],"fovYRadians":1,"nearZ":0,"farZ":1}}"""),
            ("control.set_viewport_overlay", """{"overlay":{"selection":[],"groups":[{"anchor":null,"segments":[],"triangles":[]}]}}"""),
            ("control.diagnostics", """{"after":"1","max":1}"""), ("control.pause", """{"apply":true}"""),
        ];
        foreach (var c in invalid)
        {
            FakeSession session = new();
            CallToolResult result = new ToolRegistry(session).Invoke(Request(c.Tool, c.Args));
            Check(result.IsError == true && session.Calls.Count == 0, c.Tool + " rejects malformed argument shape before wire: " + c.Args);
        }
        FakeSession untouched = new();
        var registry = new ToolRegistry(untouched);
        Check(registry.Invoke(Request("authoring.subscribe", "{}")).IsError == true && untouched.Calls.Count == 0, "unknown tool never forwards");
        Check(registry.Invoke(null).IsError == true && untouched.Calls.Count == 0, "absent request never forwards");
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        try { registry.Invoke(Request("control.status", "{}"), cancelled.Token); throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { Check(untouched.Calls.Count == 0, "cancelled request never forwards"); }
    }

    private static void RefusalChecks()
    {
        Refusals<Atlantis.Gameplay.Assets.AssetError>("assets.list");
        Refusals<Atlantis.Gameplay.Assets.AssetError>("assets.get");
        var rename = Cases.Single(c => c.Tool == "assets.rename_texture");
        var lostRename = new FakeSession { Failure = new RemoteException(RemoteError.Disconnected, "lost rename") };
        var renameResult = new ToolRegistry(lostRename).Invoke(Request(rename.Tool, rename.Args));
        Check(renameResult.IsError == true && renameResult.Content[0] is TextContentBlock renameDiagnostic &&
              renameDiagnostic.Text.Contains(lostRename.Failure.Message) &&
              renameDiagnostic.Text.Contains("outcome unknown") && renameDiagnostic.Text.Contains(Entity) &&
              renameDiagnostic.Text.Contains("blue_probe") && lostRename.Calls.Count == 1,
              "rename loss preserves category, GUID and proposed label without a resend");
        var preview = Request("assets.preview_mesh", Cases.Single(c => c.Method == "assets.previewMesh").Args);
        foreach (Assets.PreviewError reason in Enum.GetValues<Assets.PreviewError>())
        {
            FakeSession previewSession = new() { PreviewRefusal = reason };
            CallToolResult result = new ToolRegistry(previewSession).Invoke(preview);
            Check(result.IsError == true && previewSession.Calls.Count == 1, "preview " + reason + " is one refusal without retry");
            CheckForward(result, $$$"""{"err":"{{{reason}}}"}""", "preview " + reason + " contains no image");
        }
        FakeSession previewDisconnect = new() { Failure = new RemoteException(RemoteError.Disconnected, "lost preview reply") };
        CallToolResult disconnected = new ToolRegistry(previewDisconnect).Invoke(preview);
        Check(disconnected.IsError == true && disconnected.Content.Count == 1
            && disconnected.Content[0] is TextContentBlock disconnectedText && disconnectedText.Text == previewDisconnect.Failure.Message
            && previewDisconnect.Calls.Count == 1, "preview disconnect stays a transport error without image or retry");
        var pair = Request("assets.preview_mesh_material", PairPreviewArgs);
        foreach (Assets.MeshMaterialPreviewError reason in Enum.GetValues<Assets.MeshMaterialPreviewError>())
        {
            FakeSession session = new() { PairPreviewRefusal = reason };
            CallToolResult result = new ToolRegistry(session).Invoke(pair);
            Check(result.IsError == true && session.Calls.Count == 1, "pair preview " + reason + " is one refusal without retry");
            CheckForward(result, $$$"""{"err":"{{{reason}}}"}""", "pair preview " + reason + " contains no image");
        }
        FakeSession malformedPair = new() { Failure = new RemoteException(RemoteError.ProtocolError, "malformed pair reply") };
        CallToolResult pairError = new ToolRegistry(malformedPair).Invoke(pair);
        Check(pairError.IsError == true && pairError.Content.Count == 1 &&
            pairError.Content[0] is TextContentBlock pairErrorText && pairErrorText.Text == malformedPair.Failure.Message &&
            malformedPair.Calls.Count == 1, "malformed pair preview stays an SDK error without image or retry");
        var maps = Request("assets.preview_material_draft_with_maps", MapArgs);
        FakeSession lookalike = new() { Response = """{"result":{"err":"Unsupported"}}""" };
        CallToolResult malformedMaps = new ToolRegistry(lookalike).Invoke(maps);
        Check(malformedMaps.IsError == true &&
            malformedMaps.Content[0] is TextContentBlock mapsText && mapsText.Text.Contains("ProtocolError") &&
            lookalike.Calls.Count == 1, "in-band Unsupported does not trigger extended material downgrade");
        string combinedMethod = "assets.previewMaterialDraftWithCombinedMaps";
        FakeSession wrongCombinedEcho = new() { Response = FixtureEnvelope(combinedMethod, OcclusionMetadata) };
        CallToolResult combinedError = new ToolRegistry(wrongCombinedEcho).Invoke(
            Request("assets.preview_material_draft_with_combined_maps", CombinedArgs));
        Check(combinedError.IsError == true && combinedError.Content.Count == 1 && wrongCombinedEcho.Calls.Count == 1,
            "wrong combined preview echo supplies no image and makes no fallback request");
        Refusals<AccessError>("world.get_property");
        Refusals<A.AuthoringError>("authoring.get_property");
        foreach (string reason in Enum.GetNames<A.AuthoringError>())
        {
            string failuresJson = "[{\"ticket\":18446744073709551615,\"error\":\"" + reason
                + "\"},{\"ticket\":2,\"error\":\"UnknownNode\"}]";
            FakeSession session = new() { Response = "{\"result\":" + failuresJson + "}" };
            CallToolResult result = new ToolRegistry(session).Invoke(Request("authoring.drain_failures", "{}"));
            Check(result.IsError == true && session.Calls.Count == 1
                && session.Calls[0].Method == "authoring.drainFailures"
                && Json.Write(session.Calls[0].Parameters) == "{}", "authoring drain " + reason + " is one exact request");
            CheckForward(result, failuresJson, "authoring drain preserves all tickets, order and " + reason);
        }
        Refusals<A.OpenError>("authoring.open");
        Refusals<A.ApplyError>("authoring.apply");
        Refusals<A.ApplyError>("authoring.apply_tracked");
        Refusals<A.ApplyLookupError>("authoring.apply_status");
        Refusals<A.SaveError>("authoring.save");
        var create = Request("authoring.create_scene", """{"name":"sample"}""");
        FakeSession oldCreate = new() { Response = """{"error":{"code":"BadRequest","message":"unknown method authoring.createScene"}}""" };
        var unsupportedCreate = new ToolRegistry(oldCreate).Invoke(create);
        Check(unsupportedCreate.IsError == true && oldCreate.Calls.Count == 1, "legacy Create Scene is one refusal");
        CheckForward(unsupportedCreate, """{"err":"Unsupported"}""", "legacy Create Scene refusal");
        FakeSession wrongScenePath = new() { Response = "{\"result\":" + Cases.Single(c => c.Method == "authoring.createScene").Result.Replace("save_sample", "save_other") + "}" };
        Check(new ToolRegistry(wrongScenePath).Invoke(create).IsError == true && wrongScenePath.Calls.Count == 1,
              "Create Scene rejects a mismatched receipt without replay");
        var saveAs = Request("authoring.save_as", """{"name":"sample"}""");
        FakeSession oldAuthoring = new() { Response = """{"error":{"code":"BadRequest","message":"unknown method authoring.saveAs"}}""" };
        var unsupportedSaveAs = new ToolRegistry(oldAuthoring).Invoke(saveAs);
        Check(unsupportedSaveAs.IsError == true && oldAuthoring.Calls.Count == 1, "legacy Save As is one refusal");
        CheckForward(unsupportedSaveAs, """{"err":"Unsupported"}""", "legacy Save As refusal");
        FakeSession mismatchedCopy = new() { Response = "{\"result\":" + Cases.Single(c => c.Method == "authoring.saveAs").Result.Replace("save_sample", "save_other") + "}" };
        Check(new ToolRegistry(mismatchedCopy).Invoke(saveAs).IsError == true, "Save As rejects a different receipt path");
        Refusals<ControlError>("control.step");
        Refusals<ControlError>("control.raycast");
        FakeSession overlayRefusal = new() { Response = "{\"result\":{\"err\":\"InvalidRequest\"}}" };
        CallToolResult overlay = new ToolRegistry(overlayRefusal).Invoke(Request("control.set_viewport_overlay", "{\"overlay\":null}"));
        Check(overlay.IsError == true && overlayRefusal.Calls.Count == 1, "overlay refusal is a tool error without retry");
        CheckForward(overlay, "{\"err\":\"InvalidRequest\"}", "overlay refusal");
        foreach (string reason in new[] { "BadRequest", "NoControl", "NoAuthoring", "NoAssets", "HelloRequired", "WrongProtocol", "BadToken" })
        {
            string error = "{\"code\":\"" + reason + "\",\"message\":\"原样 reason: <&>\"}";
            FakeSession session = new() { Response = "{\"id\":1,\"error\":" + error + "}" };
            CallToolResult result = new ToolRegistry(session).Invoke(Request("control.status", "{}"));
            Check(result.IsError == true && session.Calls.Count == 1, reason + " is a tool error without retry");
            CheckForward(result, error, reason);
        }
        string failures = """[{"ticket":18446744073709551615,"error":"UnknownEntity"},{"ticket":2,"error":"NonFiniteValue"}]""";
        FakeSession deferred = new() { Response = "{\"result\":" + failures + "}" };
        CallToolResult drained = new ToolRegistry(deferred).Invoke(Request("world.drain_failures", "{}"));
        Check(drained.IsError == true && deferred.Calls.Count == 1, "deferred command refusals are tool errors");
        CheckForward(drained, failures, "deferred failures retain tickets and reasons");
        foreach (RemoteError error in Enum.GetValues<RemoteError>())
        {
            RemoteException failure = new(error, "原样 transport detail");
            FakeSession session = new() { Failure = failure };
            CallToolResult result = new ToolRegistry(session).Invoke(Request("control.status", "{}"));
            Check(result.IsError == true && result.Content[0] is TextContentBlock text && text.Text == failure.Message
                && session.Calls.Count == 1, error + " transport failure is not hidden or retried");
        }
        FakeSession malformed = new() { Response = "{\"id\":1}" };
        Check(new ToolRegistry(malformed).Invoke(Request("control.status", "{}")).IsError == true, "missing response payload is an error");
    }

    private static void Refusals<T>(string tool) where T : struct, Enum
    {
        foreach (string reason in Enum.GetNames<T>())
        {
            string resultJson = "{\"err\":\"" + reason + "\"}";
            FakeSession session = new() { Response = "{\"result\":" + resultJson + "}" };
            CallToolResult result = new ToolRegistry(session).Invoke(Request(tool, Cases.Single(c => c.Tool == tool).Args));
            Check(result.IsError == true && session.Calls.Count == 1, tool + " " + reason + " no retry");
            CheckForward(result, resultJson, tool + " " + reason);
        }
    }

    private static async Task<int> FakeHost(bool results, IAtlantisSession? seam = null)
    {
        var registry = new ToolRegistry(seam ?? new FakeSession { Echo = !results, FixtureResults = results });
        registry.InitializeSubscriptions();
        McpServerOptions options = new()
        {
            ServerInfo = new Implementation { Name = "M2-fake-session", Version = "1" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
        };
        registry.Wire(options);
        using StderrLoggerFactory logs = new();
        await using McpServer server = McpServer.Create(new StdioServerTransport("M2-fake-session", logs), options, logs);
        await server.RunAsync();
        return 0;
    }

    private static async Task McpChecks()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "M2 fake session", Command = "dotnet",
            Arguments = [typeof(Program).Assembly.Location, "--fake-host"],
        }), cancellationToken: deadline.Token);
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        Check(tools.Select(t => t.Name).Order().SequenceEqual(ExpectedNames.Order()), "MCP tools/list exposes exactly the approved tools");
        foreach (var c in Cases)
        {
            var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(c.Args)!;
            CallToolResult result = await client.CallToolAsync(c.Tool, arguments, cancellationToken: deadline.Token);
            string expected = "{\"method\":\"" + c.Method + "\",\"params\":" + Json.Write(Json.Parse(c.Args)) + "}";
            if (c.Method is "assets.contentMetrics" or "assets.scanProject" or "assets.projectScanStatus" or "assets.staticGroup" or "assets.prefab" or "assets.prefabRevision" or "assets.previewMesh" or "assets.previewMeshMaterial" or "assets.materialRead" or "assets.materialSave" or "assets.materialStatus" or "assets.previewMaterialDraft" or "assets.materialReadWithMaps" or "assets.materialSaveWithMaps" or "assets.previewMaterialDraftWithMaps" or
                "assets.materialReadWithMetallicRoughness" or "assets.materialSaveWithMetallicRoughness" or
                "assets.previewMaterialDraftWithMetallicRoughness" or "assets.rebuild" or "assets.renameTexture" or "assets.moveTexture" or "assets.rebuildStatus" or "assets.import" or "assets.importStatus" or "assets.textureImport" or "assets.textureImportStatus" or "assets.normalMapImport" or "assets.normalMapImportStatus" or
                "assets.metallicRoughnessImport" or "assets.metallicRoughnessImportStatus" or "assets.occlusionImport" or "assets.occlusionImportStatus" or
                "assets.materialReadWithOcclusion" or "assets.materialSaveWithOcclusion" or "assets.previewMaterialDraftWithOcclusion" or
                "assets.materialReadWithCombinedMaps" or "assets.materialSaveWithCombinedMaps" or "assets.previewMaterialDraftWithCombinedMaps" or
                "authoring.saveAs" or "authoring.createScene" or "authoring.createPrefab" or "authoring.updatePrefab" or
                "authoring.syncPrefab" or "authoring.replayPrefab" or "authoring.documentState" or "authoring.saveIfCurrent" or
                "authoring.reopenIfCurrent" or "authoring.recoveryStatus" or "authoring.restoreRecovery" or
                "authoring.discardRecovery" or "control.viewportNavigation" or "control.pickAlignmentFaces" or "control.pickMaterialBinding" or
                "control.viewportVisibility" or "control.setViewportVisibility" or "control.pickViewport" or "control.pickViewportRectangle" or "control.playtestView" or
                "assets.checkTextureRemoval" or "assets.textureRemovalCheckStatus" or "assets.removeTexture" or
                "assets.staticGroupReimportReview" or "assets.commitStaticGroupReimport")
            {
                Check(result.IsError == true, "typed tool rejects the non-DTO echo response");
                continue;
            }
            Check(result.IsError != true, "MCP tools/call " + c.Tool + " succeeds");
            CheckForward(result, expected, "MCP dispatch " + c.Tool);
        }
        CallToolResult bad = await client.CallToolAsync("control.step", new Dictionary<string, object?>(), cancellationToken: deadline.Token);
        Check(bad.IsError == true, "MCP dispatch returns argument errors as tool errors");

        await using McpClient resultClient = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "M2 wire results", Command = "dotnet",
            Arguments = [typeof(Program).Assembly.Location, "--result-host"],
        }), cancellationToken: deadline.Token);
        foreach (var c in Cases)
        {
            CallToolResult result = await resultClient.CallToolAsync(c.Tool,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(c.Args)!, cancellationToken: deadline.Token);
            Check(result.IsError != true, "MCP result " + c.Tool + " succeeds");
            CheckAssetResult(result, c.Method, c.Result, "MCP result " + c.Tool);
        }
    }

    private sealed class FakeSession : IAtlantisSession
    {
        public string Response { get; init; } = "{\"result\":null}";
        public RemoteException? Failure { get; init; }
        public Assets.PreviewError? PreviewRefusal { get; init; }
        public Assets.MeshMaterialPreviewError? PairPreviewRefusal { get; init; }
        public bool Echo { get; init; }
        public bool FixtureResults { get; init; }
        public List<(string Method, JsonValue Parameters)> Calls { get; } = new();

        public Outcome<Assets.MeshPreview, Assets.PreviewError> PreviewMesh(AssetGuid guid)
        {
            Calls.Add(("assets.previewMesh", JsonValue.NewObject().Set("guid", JsonValue.String(guid.ToString()))));
            if (Failure is not null) throw Failure;
            if (Echo) throw new RemoteException(RemoteError.ProtocolError, "not a typed preview");
            return PreviewRefusal is { } refusal ? Outcome<Assets.MeshPreview, Assets.PreviewError>.Err(refusal)
                : Outcome<Assets.MeshPreview, Assets.PreviewError>.Ok(new(guid, 256, 256, PreviewPng));
        }

        public Outcome<Assets.MeshMaterialPreview, Assets.MeshMaterialPreviewError> PreviewMeshMaterial(AssetGuid meshGuid, AssetGuid materialGuid)
        {
            Calls.Add(("assets.previewMeshMaterial", JsonValue.NewObject().Set("meshGuid", Codec.Encode(meshGuid))
                .Set("materialGuid", Codec.Encode(materialGuid))));
            if (Failure is not null) throw Failure;
            if (Echo) throw new RemoteException(RemoteError.ProtocolError, "not a typed pair preview");
            return PairPreviewRefusal is { } refusal
                ? Outcome<Assets.MeshMaterialPreview, Assets.MeshMaterialPreviewError>.Err(refusal)
                : Outcome<Assets.MeshMaterialPreview, Assets.MeshMaterialPreviewError>.Ok(new(meshGuid, materialGuid, 256, 256, PreviewPng));
        }

        public JsonValue Request(string method, JsonValue parameters)
        {
            Calls.Add((method, parameters));
            if (Failure is not null) throw Failure;
            if (method == "connection.subscribe") return Json.Parse("{\"result\":41}");
            if (method == "authoring.subscribe") return Json.Parse("{\"result\":73}");
            if (FixtureResults) return Json.Parse(FixtureEnvelope(method, Cases.Single(c => c.Method == method).Result));
            return Echo ? JsonValue.NewObject().Set("result", JsonValue.NewObject()
                .Set("method", JsonValue.String(method)).Set("params", parameters)) : Json.Parse(Response);
        }
    }
}
