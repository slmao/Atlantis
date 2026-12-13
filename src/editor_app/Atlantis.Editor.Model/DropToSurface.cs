using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;

namespace Atlantis.Editor.Model;

public readonly record struct DropSurfaceHit(EntityGuid Entity, float Distance);

public sealed record DropRootTarget(
    EntityGuid Root,
    IReadOnlySet<EntityGuid> Subtree,
    float SupportY,
    Vector2 ProbeXZ,
    bool HasMeshBounds);

public sealed record DropRootOutcome(
    EntityGuid Root,
    bool Dropped,
    float DeltaY,
    string? SkipReason);

public sealed record DropPlanResult(
    EditPlan Plan,
    int DroppedCount,
    int SkippedCount,
    string Summary,
    IReadOnlyList<DropRootOutcome> Outcomes);

/// <summary>
/// UI-free Drop-to-Surface planner (Spec 0189 R3): reduces selection to topmost roots, aggregates each root subtree's
/// world mesh AABB bottom (or world origin for non-renderable nodes), probes downward along -Y skipping self-subtree
/// hits, solves local position through parent inverse without shearing rotation/scale, and emits ONE atomic EditPlan.
/// </summary>
public static class DropToSurface
{
    public const float ProbeEpsilon = 1e-4f;
    public const float FlushTolerance = 1e-4f;
    public const int MaxSelfHitSteps = 4;
    public const string Label = "drop to surface";

    /// <summary>Reduces <paramref name="selection"/> to topmost selected roots in document tree order.</summary>
    public static IReadOnlyList<EntityGuid> TopmostRoots(DocumentTree tree, IReadOnlyList<EntityGuid> selection)
    {
        if (selection.Count == 0 || selection.Count > RequireTransformBatchRevision.MaxNodes)
            return Array.Empty<EntityGuid>();
        var selected = selection.ToHashSet();
        var roots = new List<EntityGuid>();
        foreach (EntityGuid node in tree.Order)
        {
            if (!selected.Contains(node)) continue;
            bool inherited = false;
            for (EntityGuid? parent = tree.ParentOf(node); parent is EntityGuid ancestor; parent = tree.ParentOf(ancestor))
            {
                if (selected.Contains(ancestor))
                {
                    inherited = true;
                    break;
                }
            }
            if (!inherited) roots.Add(node);
        }
        return roots;
    }

    public static HashSet<EntityGuid> SubtreeMembers(DocumentTree tree, EntityGuid root)
    {
        var members = new HashSet<EntityGuid> { root };
        foreach (EntityGuid descendant in tree.DescendantsOf(root))
            members.Add(descendant);
        return members;
    }

    /// <summary>
    /// Computes the vertical support bottom and horizontal ray probe point for <paramref name="root"/> by unioning all
    /// <see cref="ViewportBoundsKind.Mesh"/> bounds in <paramref name="subtree"/>, falling back to the root's world origin
    /// when the subtree has no renderable mesh bounds.
    /// </summary>
    public static DropRootTarget BuildRootTarget(
        EntityGuid root,
        IReadOnlySet<EntityGuid> subtree,
        IReadOnlyDictionary<EntityGuid, ViewportBounds> boundsByEntity,
        Vector3 fallbackOrigin)
    {
        bool hasMesh = false;
        Vector3 min = default, max = default;
        foreach (EntityGuid member in subtree)
        {
            if (!boundsByEntity.TryGetValue(member, out ViewportBounds? bound) ||
                bound.Kind != ViewportBoundsKind.Mesh ||
                !IsFinite(bound.Min) || !IsFinite(bound.Max))
                continue;
            if (!hasMesh)
            {
                min = bound.Min;
                max = bound.Max;
                hasMesh = true;
            }
            else
            {
                min = Vector3.Min(min, bound.Min);
                max = Vector3.Max(max, bound.Max);
            }
        }
        if (hasMesh)
        {
            return new DropRootTarget(
                root,
                subtree,
                min.Y,
                new Vector2((min.X + max.X) * 0.5f, (min.Z + max.Z) * 0.5f),
                HasMeshBounds: true);
        }
        Vector3 origin = boundsByEntity.TryGetValue(root, out ViewportBounds? rootBound) && IsFinite(rootBound.Min)
            ? rootBound.Min
            : fallbackOrigin;
        return new DropRootTarget(root, subtree, origin.Y, new Vector2(origin.X, origin.Z), HasMeshBounds: false);
    }

    /// <summary>
    /// Casts downward along <c>-Y</c> starting below <see cref="DropRootTarget.SupportY"/>, stepping past any hits
    /// belonging to <see cref="DropRootTarget.Subtree"/> up to <see cref="MaxSelfHitSteps"/> retries.
    /// </summary>
    public static float? ProbeSurfaceY(DropRootTarget target, Func<Vector3, Vector3, DropSurfaceHit?> raycast)
    {
        if (!float.IsFinite(target.SupportY) || !float.IsFinite(target.ProbeXZ.X) || !float.IsFinite(target.ProbeXZ.Y))
            return null;
        float rayY = target.HasMeshBounds ? target.SupportY - ProbeEpsilon : target.SupportY;
        for (int attempt = 0; attempt <= MaxSelfHitSteps; ++attempt)
        {
            if (!float.IsFinite(rayY)) return null;
            var origin = new Vector3(target.ProbeXZ.X, rayY, target.ProbeXZ.Y);
            DropSurfaceHit? hit = raycast(origin, -Vector3.UnitY);
            if (hit is not DropSurfaceHit value || !float.IsFinite(value.Distance) || !(value.Distance > 0.0f))
                return null;
            float surfaceY = rayY - value.Distance;
            if (!float.IsFinite(surfaceY)) return null;
            if (!target.Subtree.Contains(value.Entity))
                return surfaceY;
            rayY = surfaceY - ProbeEpsilon;
        }
        return null;
    }

    /// <summary>
    /// Plans a single atomic <see cref="EditPlan"/> dropping all topmost selected roots onto surfaces below them.
    /// </summary>
    public static DropPlanResult Plan(
        IAuthoringDocument document,
        DocumentTree tree,
        LocalTransforms transforms,
        IReadOnlyList<EntityGuid> selection,
        IReadOnlyDictionary<EntityGuid, ViewportBounds> boundsByEntity,
        Func<Vector3, Vector3, DropSurfaceHit?> raycast)
    {
        IReadOnlyList<EntityGuid> roots = TopmostRoots(tree, selection);
        if (roots.Count == 0)
        {
            const string empty = "Drop to Surface: select 1–64 nodes first.";
            return new DropPlanResult(EditPlan.Refused(Label, empty), 0, 0, empty, Array.Empty<DropRootOutcome>());
        }

        var commands = new List<Command>();
        var outcomes = new List<DropRootOutcome>(roots.Count);
        int dropped = 0;
        int skipped = 0;

        foreach (EntityGuid root in roots)
        {
            float[] world = transforms.WorldOf(document, tree, root);
            if (!world.All(float.IsFinite))
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "world transform is not finite"));
                continue;
            }
            float[] parentWorld = tree.ParentOf(root) is EntityGuid parent
                ? transforms.WorldOf(document, tree, parent)
                : WorldMatrices.Identity();
            float[]? parentInverse = TransformMath.InverseAffine(parentWorld);
            if (parentInverse is null || !parentInverse.All(float.IsFinite))
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "parent transform is not invertible"));
                continue;
            }

            var fallbackOrigin = new Vector3(world[12], world[13], world[14]);
            DropRootTarget target = BuildRootTarget(root, SubtreeMembers(tree, root), boundsByEntity, fallbackOrigin);
            float? surfaceY = ProbeSurfaceY(target, raycast);
            if (surfaceY is not float hitY)
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "no pickable surface below"));
                continue;
            }

            float deltaY = hitY - target.SupportY;
            if (!float.IsFinite(deltaY) || MathF.Abs(deltaY) <= FlushTolerance)
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "already resting on surface"));
                continue;
            }

            var movedWorld = (float[])world.Clone();
            movedWorld[13] = world[13] + deltaY;
            float[] localMatrix = WorldMatrices.Multiply(parentInverse, movedWorld);
            var newLocalPos = new Vector3(localMatrix[12], localMatrix[13], localMatrix[14]);
            if (!IsFinite(newLocalPos))
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "resulting local position is not finite"));
                continue;
            }

            LocalTransform current = transforms.Get(document, root);
            PropertyValue beforeValue = PropertyValue.FromVec3(current.Position);
            PropertyValue afterValue = PropertyValue.FromVec3(newLocalPos);
            if (beforeValue == afterValue)
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "already resting on surface"));
                continue;
            }

            if (SceneSchema.AddressOf(document.Schema, root, "Transform", "localPosition") is not SceneAddress address)
            {
                ++skipped;
                outcomes.Add(new(root, false, 0.0f, "Transform.localPosition is unavailable"));
                continue;
            }

            commands.Add(new SetProperty(address, afterValue));
            ++dropped;
            outcomes.Add(new(root, true, deltaY, null));
        }

        if (commands.Count == 0)
        {
            string reason = SummarizeAllSkipped(outcomes);
            return new DropPlanResult(EditPlan.Refused(Label, reason), 0, skipped, reason, outcomes);
        }

        string summary = FormatSuccessSummary(dropped, skipped, outcomes);
        return new DropPlanResult(new EditPlan(Label, commands), dropped, skipped, summary, outcomes);
    }

    private static string SummarizeAllSkipped(IReadOnlyList<DropRootOutcome> outcomes)
    {
        if (outcomes.Count == 0) return "Drop to Surface: no nodes selected.";
        string? distinct = outcomes.Select(o => o.SkipReason).Distinct().Count() == 1 ? outcomes[0].SkipReason : null;
        return distinct switch
        {
            "no pickable surface below" => "Drop to Surface: no pickable surface found below selection.",
            "already resting on surface" => "Drop to Surface: selection is already resting on a surface.",
            "parent transform is not invertible" => "Drop to Surface: parent transform is not invertible.",
            string single => "Drop to Surface refused: " + single + ".",
            _ => "Drop to Surface: no selected node had a valid surface below.",
        };
    }

    private static string FormatSuccessSummary(int dropped, int skipped, IReadOnlyList<DropRootOutcome> outcomes)
    {
        string noun = dropped == 1 ? "node" : "nodes";
        if (skipped == 0) return $"Dropped {dropped} {noun} to surface.";
        string? reason = outcomes.Where(o => !o.Dropped).Select(o => o.SkipReason).Distinct().Count() == 1
            ? outcomes.First(o => !o.Dropped).SkipReason
            : null;
        return reason is not null
            ? $"Dropped {dropped} {noun} to surface ({skipped} skipped: {reason})."
            : $"Dropped {dropped} {noun} to surface ({skipped} skipped).";
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
