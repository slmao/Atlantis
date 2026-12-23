using System;
using System.Collections.Generic;
using Atlantis.Animation.Authoring;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.Animation.Cli;

// Standalone runtime package replayer using Atlantis.Engine without making Engine depend on Authoring (B01).
internal sealed class EnginePackageReplayRunner : IAnimPackageReplayRunner
{
    private static readonly AssetGuid ReplayScene = AssetGuid.Parse("28500000-0000-4000-8000-000000000099");
    private static readonly EntityGuid FallbackEntity = EntityGuid.Parse("28500000-0000-4000-8000-000000000001");

    public AnimPackageReplayResult Replay(
        string packageDirectory,
        string characterId,
        string entityGuid,
        string controllerId,
        string? overrideMapId,
        bool hasBinding,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries)
    {
        try
        {
            LoadedAnimationPackageBinding? loadedBinding = null;
            AnimationGraph graph;
            EntityGuid targetEntity;
            string skeletonSig = string.Empty;

            if (hasBinding)
            {
                string lookup = !string.IsNullOrWhiteSpace(characterId) ? characterId : entityGuid;
                loadedBinding = AnimationGraphLoader.LoadPackageBinding(packageDirectory, lookup);
                graph = loadedBinding.Graph;
                targetEntity = loadedBinding.EntityGuid;
                skeletonSig = loadedBinding.SkeletonSignature;
            }
            else
            {
                graph = AnimationGraphLoader.LoadPackageController(packageDirectory, controllerId, overrideMapId);
                targetEntity = !string.IsNullOrWhiteSpace(entityGuid) && EntityGuid.TryParse(entityGuid, out EntityGuid parsed)
                    ? parsed : FallbackEntity;
            }

            var world = new HeadlessWorldView();
            world.SeedEntity(targetEntity, TransformData.Identity, active: true);
            var anims = new HeadlessAnimationView();
            SeedClipsAndSkeleton(anims, targetEntity, graph, script, libraries, skeletonSig);

            var host = new AnimatorHost();
            var tickEndedReasons = new List<string>();
            host.OnOverlayEnded += e =>
            {
                if (e.Entity == targetEntity) tickEndedReasons.Add(e.Reason.ToString());
            };

            var ticks = new List<AnimPackageReplayTick>((int)Math.Min(script.TickCount, 100_000UL));
            int evIdx = 0;

            var mod = new ReplayModule(
                onStart: _ =>
                {
                    if (loadedBinding is not null)
                        loadedBinding.AttachAndApplyDefaults(host, targetEntity);
                    else
                        host.Attach(targetEntity, graph);

                    foreach ((string k, bool v) in script.InitialBools)
                        if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Bool)
                            host.SetBool(targetEntity, pid, v);
                    foreach ((string k, int v) in script.InitialInts)
                        if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Int)
                            host.SetInt(targetEntity, pid, v);
                    foreach ((string k, float v) in script.InitialFloats)
                        if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Float)
                            host.SetFloat(targetEntity, pid, v);
                },
                onFixed: (ctx, dt) =>
                {
                    ulong tick = ctx.TickCount;
                    tickEndedReasons.Clear();

                    while (evIdx < script.Events.Count && script.Events[evIdx].Tick == tick)
                    {
                        AnimInputEvent ev = script.Events[evIdx++];
                        ApplyInputEvent(host, graph, targetEntity, ev);
                    }

                    host.Step(ctx, dt);

                    var firedIds = new List<int>();
                    foreach (AnimationEvent ae in ctx.Events.Read<AnimationEvent>())
                        if (ae.Entity == targetEntity) firedIds.Add(ae.EventId);

                    string stateName = string.Empty;
                    float normTime = 0.0f;
                    if (host.TryGetState(targetEntity, out AnimatorSnapshot snap) &&
                        snap.StateIndex >= 0 && snap.StateIndex < graph.States.Count)
                    {
                        stateName = graph.States[snap.StateIndex].Name;
                        normTime = snap.NormalizedTime;
                    }

                    host.TryGetOverlayStatus(targetEntity, out AnimationOverlayStatus ov);
                    ticks.Add(new AnimPackageReplayTick(
                        tick,
                        stateName,
                        normTime,
                        firedIds,
                        ov.Active,
                        ov.Weight,
                        ov.LastCompletionReason.ToString(),
                        tickEndedReasons.Count > 0 ? tickEndedReasons.ToArray() : null));
                });

            ReplayRunner.RunHeadless(
                mod,
                world,
                new InputReplay(ReplayScene, script.FixedDeltaSeconds, script.TickCount, Array.Empty<InputReplayEvent>()),
                animations: anims);

            return new AnimPackageReplayResult { Ticks = ticks };
        }
        catch (Exception ex)
        {
            return new AnimPackageReplayResult { ErrorMessage = ex.Message };
        }
    }

    private static void SeedClipsAndSkeleton(
        HeadlessAnimationView anims,
        EntityGuid entity,
        AnimationGraph graph,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        string skeletonSig)
    {
        SkeletonDescriptorDoc? skeleton = null;
        if (!string.IsNullOrEmpty(skeletonSig))
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                if (lib.Skeleton.Bones.Count > 0 && string.Equals(lib.Skeleton.Signature, skeletonSig, StringComparison.Ordinal))
                {
                    skeleton = lib.Skeleton;
                    break;
                }
            }
        }
        if (skeleton is null)
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                if (lib.Skeleton.Bones.Count > 0)
                {
                    skeleton = lib.Skeleton;
                    break;
                }
            }
        }

        uint jointCount = 0u;
        if (skeleton is { Bones.Count: > 0 })
        {
            jointCount = (uint)skeleton.Bones.Count;
            var joints = new AnimationJointInfo[skeleton.Bones.Count];
            for (int i = 0; i < skeleton.Bones.Count; ++i)
                joints[i] = new AnimationJointInfo(skeleton.Bones[i].Name, skeleton.Bones[i].ParentIndex);
            anims.RegisterJoints(entity, joints);
        }

        var registered = new HashSet<string>(StringComparer.Ordinal);
        void RegisterLibClips(AnimationLibraryDocument lib)
        {
            foreach (AnimationLibraryClipDoc c in lib.Clips)
            {
                if (!string.IsNullOrEmpty(c.Name) && registered.Add(c.Name))
                    anims.RegisterClip(entity, new AnimationClipInfo(c.Name, c.DurationSeconds > 0f ? c.DurationSeconds : 1.0f, true, jointCount));
            }
        }
        if (!string.IsNullOrEmpty(skeletonSig))
        {
            foreach (AnimationLibraryDocument lib in libraries)
                if (string.Equals(lib.Skeleton.Signature, skeletonSig, StringComparison.Ordinal))
                    RegisterLibClips(lib);
        }
        foreach (AnimationLibraryDocument lib in libraries) RegisterLibClips(lib);

        // Ensure every clip referenced by the graph or script PlaySlot resolves with matching fallback 1.0s duration.
        foreach (AnimationStateDef st in graph.States)
        {
            if (st.MotionKind == AnimationMotionKind.Blend1D && st.Blend1D is not null)
            {
                foreach (AnimationBlend1DChild ch in st.Blend1D.Children)
                    if (!string.IsNullOrEmpty(ch.ClipName) && registered.Add(ch.ClipName))
                        anims.RegisterClip(entity, new AnimationClipInfo(ch.ClipName, 1.0f, true, jointCount));
            }
            else if (!string.IsNullOrEmpty(st.ClipName) && registered.Add(st.ClipName))
            {
                anims.RegisterClip(entity, new AnimationClipInfo(st.ClipName, 1.0f, true, jointCount));
            }
        }
        foreach (AnimInputEvent ev in script.Events)
        {
            if (ev.Action == AnimInputActionKind.PlaySlot && !string.IsNullOrEmpty(ev.TargetName) && registered.Add(ev.TargetName))
                anims.RegisterClip(entity, new AnimationClipInfo(ev.TargetName, 1.0f, true, jointCount));
        }
    }

    private static void ApplyInputEvent(AnimatorHost host, AnimationGraph graph, EntityGuid entity, AnimInputEvent ev)
    {
        switch (ev.Action)
        {
            case AnimInputActionKind.SetBool:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pb) && pb.Kind == AnimationParamKind.Bool)
                    host.SetBool(entity, pb, ev.BoolValue);
                break;
            case AnimInputActionKind.SetInt:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pi) && pi.Kind == AnimationParamKind.Int)
                    host.SetInt(entity, pi, ev.IntValue);
                break;
            case AnimInputActionKind.SetFloat:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pf) && pf.Kind == AnimationParamKind.Float)
                    host.SetFloat(entity, pf, ev.FloatValue);
                break;
            case AnimInputActionKind.SetTrigger:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pt) && pt.Kind == AnimationParamKind.Trigger)
                    host.SetTrigger(entity, pt);
                break;
            case AnimInputActionKind.ResetTrigger:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pr) && pr.Kind == AnimationParamKind.Trigger)
                    host.ResetTrigger(entity, pr);
                break;
            case AnimInputActionKind.ForceState:
                if (graph.TryGetState(ev.TargetName, out AnimationStateId sid))
                    host.ForceState(entity, sid);
                break;
            case AnimInputActionKind.PlaySlot:
                host.TryPlayOverlaySlot(entity, new AnimationOverlayPlayRequest(
                    ev.TargetName, ev.BlendInSeconds, ev.BlendOutSeconds, ev.Priority, MaskName: ev.MaskName), out _, out _);
                break;
            case AnimInputActionKind.CancelSlot:
                host.CancelOverlaySlot(entity, ev.BlendOutSeconds >= 0.0f ? ev.BlendOutSeconds : 0.0f);
                break;
        }
    }

    private sealed class ReplayModule : IGameModule
    {
        private readonly Action<IGameContext> _onStart;
        private readonly Action<IGameContext, float> _onFixed;

        public ReplayModule(Action<IGameContext> onStart, Action<IGameContext, float> onFixed)
        {
            _onStart = onStart;
            _onFixed = onFixed;
        }

        public void OnStart(IGameContext context) => _onStart(context);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => _onFixed(context, fixedDeltaTime);
        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }
}
