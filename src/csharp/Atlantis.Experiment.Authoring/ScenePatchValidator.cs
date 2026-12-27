using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Gameplay;

namespace Atlantis.Experiment.Authoring;

// Restricted cross-domain scene patch validator protecting locked entities, ancestor chains, and unlisted nodes.
public static class ScenePatchValidator
{
    public static WorkspaceResult<(string SceneText, List<string> TouchedTargets, string Summary)> ApplyScenePatch(
        SceneSourceDocument current,
        ProtectionDocument prot,
        ScenePatchRequest request,
        bool allowProtectedForHuman = false)
    {
        if (request.Edits is null || request.Edits.Count == 0)
            return WorkspaceResult<(string, List<string>, string)>.Fail("NO_EFFECTIVE_CHANGE", "Scene patch contains zero edits.", "edits");

        var protectedSet = prot.ProtectedEntities.Select(static p => p.EntityGuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ancestorSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
        {
            foreach (SceneNodeView anc in current.GetAncestorChain(EntityGuid.Parse(p.EntityGuid)))
                ancestorSet.Add(anc.Guid.ToString().ToLowerInvariant());
        }
        var writableMap = prot.WritableEntities.ToDictionary(static w => w.EntityGuid, StringComparer.OrdinalIgnoreCase);

        SceneSourceDocument working = current;
        var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var touched = new List<string>();
        bool anyChange = false;

        for (int i = 0; i < request.Edits.Count; ++i)
        {
            SceneEntityEdit edit = request.Edits[i];
            string path = $"edits[{i}]";
            if (!EntityGuid.TryParse(edit.EntityGuid, out EntityGuid guid))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_INVALID_GUID",
                    $"Invalid entityGuid '{edit.EntityGuid}'.", $"{path}.entityGuid");
            string normGuid = guid.ToString().ToLowerInvariant();
            if (!seenGuids.Add(normGuid))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_DUPLICATE_ENTITY_EDIT",
                    $"Duplicate edit for entity {normGuid}.", $"{path}.entityGuid", null, normGuid);

            if (!working.TryGetByGuid(guid, out SceneNodeView? node))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_UNKNOWN_ENTITY",
                    $"Entity {normGuid} does not exist in scene (adding unlisted nodes is forbidden).", $"{path}.entityGuid", null, normGuid);

            if (!allowProtectedForHuman)
            {
                if (protectedSet.Contains(normGuid))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_LOCKED_ENTITY",
                        $"Entity {normGuid} is locked by protection policy.", $"{path}.entityGuid", null, normGuid);
                if (ancestorSet.Contains(normGuid))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_LOCKED_ANCESTOR",
                        $"Entity {normGuid} is an ancestor of a locked entity.", $"{path}.entityGuid", null, normGuid);
                if (!writableMap.TryGetValue(normGuid, out WritableEntityPolicy? wRule))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_ENTITY_NOT_WRITABLE",
                        $"Entity {normGuid} is not in writableEntities.", $"{path}.entityGuid", null, normGuid);

                if (edit.Position is not null && !wRule.AllowedFields.Contains("position"))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_FIELD_DENIED", "position not allowed.", $"{path}.position", null, normGuid);
                if (edit.Rotation is not null && !wRule.AllowedFields.Contains("rotation"))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_FIELD_DENIED", "rotation not allowed.", $"{path}.rotation", null, normGuid);
                if (edit.Scale is not null && !wRule.AllowedFields.Contains("scale"))
                    return WorkspaceResult<(string, List<string>, string)>.Fail("EX_FIELD_DENIED", "scale not allowed.", $"{path}.scale", null, normGuid);
            }

            if ((edit.Position is not null && !SceneSourceDocument.VecFinite(edit.Position)) ||
                (edit.Rotation is not null && !SceneSourceDocument.VecFinite(edit.Rotation)) ||
                (edit.Scale is not null && !SceneSourceDocument.VecFinite(edit.Scale)))
            {
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_INVALID_VECTOR",
                    $"Entity {normGuid} transform fields must be finite 3-element arrays.", path, null, normGuid);
            }

            float[] nextPos = edit.Position ?? node!.Position;
            float[] nextRot = edit.Rotation ?? node!.Rotation;
            float[] nextScl = edit.Scale ?? node!.Scale;
            if (!SceneSourceDocument.VecEqual(nextPos, node!.Position) ||
                !SceneSourceDocument.VecEqual(nextRot, node.Rotation) ||
                !SceneSourceDocument.VecEqual(nextScl, node.Scale))
            {
                anyChange = true;
                touched.Add($"entity:{normGuid}");
                working = working.WithNodeTransform(guid, nextPos, nextRot, nextScl);
            }
        }

        if (!anyChange)
            return WorkspaceResult<(string, List<string>, string)>.Fail("NO_EFFECTIVE_CHANGE",
                "Scene patch produces zero effective changes.", "edits");

        return WorkspaceResult<(string, List<string>, string)>.Success((working.Serialize(), touched, $"scene({touched.Count} entity edits)"));
    }
}
