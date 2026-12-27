using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Atlantis.Engine;

// Deterministic execution phases for serial IGameSystem scheduling (Spec 0229 R2).
public enum SystemPhase : byte
{
    FixedPrePhysics = 0,
    FixedSimulation = 1,
    FixedPostPhysics = 2,
    RenderUpdate = 3,
}

// Reflection-free declarative data-access and same-phase ordering builder (Spec 0229 R2).
public sealed class SystemAccessBuilder
{
    private readonly HashSet<Type> _readComponents = new();
    private readonly HashSet<Type> _writeComponents = new();
    private readonly HashSet<Type> _publishedEvents = new();
    private readonly HashSet<Type> _consumedEvents = new();
    private readonly List<string> _runBefore = new();
    private readonly List<string> _runAfter = new();
    private readonly HashSet<string> _runBeforeSet = new(StringComparer.Ordinal);
    private readonly HashSet<string> _runAfterSet = new(StringComparer.Ordinal);

    internal bool ReadsWorldFlag { get; private set; }
    internal bool WritesWorldFlag { get; private set; }
    internal bool UsesCommandsFlag { get; private set; }

    public SystemAccessBuilder Read<T>() where T : unmanaged { _readComponents.Add(typeof(T)); return this; }
    public SystemAccessBuilder Write<T>() where T : unmanaged { _writeComponents.Add(typeof(T)); return this; }
    public SystemAccessBuilder ReadWorld() { ReadsWorldFlag = true; return this; }
    public SystemAccessBuilder WriteWorld() { WritesWorldFlag = true; return this; }
    public SystemAccessBuilder UseCommands() { UsesCommandsFlag = true; return this; }
    public SystemAccessBuilder PublishEvent<T>() where T : unmanaged { _publishedEvents.Add(typeof(T)); return this; }
    public SystemAccessBuilder ConsumeEvent<T>() where T : unmanaged { _consumedEvents.Add(typeof(T)); return this; }

    public SystemAccessBuilder RunBefore(string systemName)
    {
        if (string.IsNullOrWhiteSpace(systemName)) throw new ArgumentException("Target system name is required.", nameof(systemName));
        if (_runBeforeSet.Add(systemName)) _runBefore.Add(systemName);
        return this;
    }

    public SystemAccessBuilder RunAfter(string systemName)
    {
        if (string.IsNullOrWhiteSpace(systemName)) throw new ArgumentException("Target system name is required.", nameof(systemName));
        if (_runAfterSet.Add(systemName)) _runAfter.Add(systemName);
        return this;
    }

    internal Type[] SnapshotReadComponents() => SortedTypes(_readComponents);
    internal Type[] SnapshotWriteComponents() => SortedTypes(_writeComponents);
    internal Type[] SnapshotPublishedEvents() => SortedTypes(_publishedEvents);
    internal Type[] SnapshotConsumedEvents() => SortedTypes(_consumedEvents);
    internal string[] SnapshotRunBefore() => _runBefore.ToArray();
    internal string[] SnapshotRunAfter() => _runAfter.ToArray();

    private static Type[] SortedTypes(HashSet<Type> set)
    {
        if (set.Count == 0) return Array.Empty<Type>();
        var arr = new Type[set.Count];
        set.CopyTo(arr);
        Array.Sort(arr, static (a, b) => string.CompareOrdinal(a.FullName, b.FullName));
        return arr;
    }
}

// Reflection-free modular gameplay system scheduled serially by SystemScheduler (Spec 0229 R2).
public interface IGameSystem
{
    string Name { get; }
    SystemPhase Phase { get; }
    int Order => 0;
    void ConfigureAccess(SystemAccessBuilder access) { }
    void OnStart(IGameContext context) { }
    void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) { }
    void OnPause(IGameContext context) { }
    void OnResume(IGameContext context) { }
    void OnTick(IGameContext context, float deltaTime);
    void OnShutdown(IGameContext context) { }
}

public sealed record SystemScheduleEntry(
    string Name,
    SystemPhase Phase,
    int Order,
    int ExecutionIndex,
    bool ReadsWorld,
    bool WritesWorld,
    bool UsesCommands,
    IReadOnlyList<Type> ReadComponents,
    IReadOnlyList<Type> WriteComponents,
    IReadOnlyList<Type> PublishedEvents,
    IReadOnlyList<Type> ConsumedEvents,
    IReadOnlyList<string> RunBefore,
    IReadOnlyList<string> RunAfter);

public sealed class SystemExecutionPlan
{
    private readonly IReadOnlyList<SystemScheduleEntry>[] _byPhase;

    internal SystemExecutionPlan(IReadOnlyList<SystemScheduleEntry> all, IReadOnlyList<SystemScheduleEntry>[] byPhase)
    {
        Entries = all;
        _byPhase = byPhase;
    }

    public IReadOnlyList<SystemScheduleEntry> Entries { get; }
    public IReadOnlyList<SystemScheduleEntry> GetPhaseEntries(SystemPhase phase) => _byPhase[(int)phase];
}

// Fail-fast deterministic topological scheduler executing compiled phases with 0 B/tick steady-state allocations (Spec 0229 R2).
public sealed class SystemScheduler
{
    private const int PhaseCount = 4;

    private static readonly double s_ticksToMs = 1000.0 / Stopwatch.Frequency;

    private readonly List<IGameSystem> _registered = new();
    private readonly List<string> _animatorSystemNames = new();
    private readonly List<int> _animatorSystemOrders = new();
    private AnimationViewStepSystem? _animationStepSystem;
    private readonly IGameSystem[][] _phaseSystems = new IGameSystem[PhaseCount][];
    private readonly int[][] _phaseExecutionIndices = new int[PhaseCount][];
    private IGameSystem[] _allOrdered = Array.Empty<IGameSystem>();
    private SystemExecutionPlan? _plan;

    public bool IsBuilt => _plan is not null;
    public int DuplicateAutoStepRegistrations { get; private set; }
    public GameplayProfiler? Profiler { get; set; }

    public SystemExecutionPlan Plan =>
        _plan ?? throw new InvalidOperationException("SystemScheduler.Build() must be called before inspecting Plan.");

    public SystemScheduler Add(IGameSystem system)
    {
        if (system is null) throw new ArgumentNullException(nameof(system));
        if (_plan is not null)
            throw new InvalidOperationException("Cannot add systems after SystemScheduler.Build() has completed.");
        _registered.Add(system);
        return this;
    }

    // Registers BehaviourHost fixed and render-update adapters on this scheduler (Spec 0231 R1).
    public SystemScheduler AddBehaviours(BehaviourHost host, int fixedOrder = 0, int updateOrder = 0)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        Add(new BehaviourFixedSystem(host, fixedOrder));
        Add(new BehaviourUpdateSystem(host, updateOrder));
        return this;
    }

    public SystemScheduler AddAnimators(AnimatorHost host, int order = 0, bool stepAnimationView = true)
    {
        if (host is null) throw new ArgumentNullException(nameof(host));
        int index = _animatorSystemNames.Count + 1;
        string sysName = index == 1 ? "Atlantis.Animator" : $"Atlantis.Animator#{index}";
        Add(new AnimatorSystem(host, order, sysName));
        _animatorSystemNames.Add(sysName);
        _animatorSystemOrders.Add(order);

        if (_animationStepSystem is not null)
        {
            _animationStepSystem.DependOn(sysName, order);
            if (stepAnimationView) DuplicateAutoStepRegistrations++;
        }
        else if (stepAnimationView)
        {
            _animationStepSystem = new AnimationViewStepSystem();
            for (int i = 0; i < _animatorSystemNames.Count; ++i)
                _animationStepSystem.DependOn(_animatorSystemNames[i], _animatorSystemOrders[i]);
            Add(_animationStepSystem);
        }
        return this;
    }

    public SystemExecutionPlan Build()
    {
        if (_plan is not null) return _plan;

        int n = _registered.Count;
        var indexByName = new Dictionary<string, int>(n, StringComparer.Ordinal);
        var accesses = new SystemAccessBuilder[n];
        for (int i = 0; i < n; ++i)
        {
            IGameSystem sys = _registered[i];
            if (string.IsNullOrWhiteSpace(sys.Name))
                throw new InvalidOperationException($"System at index {i} has a null or whitespace Name.");
            if (!indexByName.TryAdd(sys.Name, i))
                throw new InvalidOperationException($"Duplicate system name '{sys.Name}'.");
            if ((uint)sys.Phase >= PhaseCount)
                throw new InvalidOperationException($"System '{sys.Name}' declared invalid SystemPhase '{sys.Phase}'.");
            var builder = new SystemAccessBuilder();
            sys.ConfigureAccess(builder);
            accesses[i] = builder;
        }

        // Validate ordering constraints and construct per-phase directed adjacency lists (u -> v means u runs before v).
        var outgoing = new List<int>[n];
        var indegree = new int[n];
        var seenEdges = new HashSet<long>();
        for (int i = 0; i < n; ++i) outgoing[i] = new List<int>();

        void AddEdge(int from, int to, string srcName, string dstName, string relation)
        {
            if (from == to)
                throw new InvalidOperationException($"System '{srcName}' cannot declare {relation} itself.");
            if (_registered[from].Phase != _registered[to].Phase)
                throw new InvalidOperationException(
                    $"Cross-phase ordering edge is not allowed: '{srcName}' ({_registered[from].Phase}) {relation} '{dstName}' ({_registered[to].Phase}).");
            long key = ((long)from << 32) | (uint)to;
            if (seenEdges.Add(key))
            {
                outgoing[from].Add(to);
                indegree[to]++;
            }
        }

        for (int i = 0; i < n; ++i)
        {
            IGameSystem sys = _registered[i];
            string[] before = accesses[i].SnapshotRunBefore();
            for (int b = 0; b < before.Length; ++b)
            {
                if (!indexByName.TryGetValue(before[b], out int targetIdx))
                    throw new InvalidOperationException($"System '{sys.Name}' RunBefore references unknown system '{before[b]}'.");
                AddEdge(i, targetIdx, sys.Name, before[b], "RunBefore");
            }
            string[] after = accesses[i].SnapshotRunAfter();
            for (int a = 0; a < after.Length; ++a)
            {
                if (!indexByName.TryGetValue(after[a], out int targetIdx))
                    throw new InvalidOperationException($"System '{sys.Name}' RunAfter references unknown system '{after[a]}'.");
                AddEdge(targetIdx, i, sys.Name, after[a], "RunAfter");
            }
        }

        var allEntries = new List<SystemScheduleEntry>(n);
        var allOrdered = new List<IGameSystem>(n);
        var entriesByPhase = new IReadOnlyList<SystemScheduleEntry>[PhaseCount];

        for (int p = 0; p < PhaseCount; ++p)
        {
            var phasePhase = (SystemPhase)p;
            var phaseMembers = new List<int>();
            for (int i = 0; i < n; ++i)
            {
                if (_registered[i].Phase == phasePhase) phaseMembers.Add(i);
            }

            var ready = new List<int>(phaseMembers.Count);
            for (int m = 0; m < phaseMembers.Count; ++m)
            {
                int idx = phaseMembers[m];
                if (indegree[idx] == 0) ready.Add(idx);
            }

            var sortedIndices = new List<int>(phaseMembers.Count);
            while (ready.Count > 0)
            {
                int bestPos = 0;
                for (int r = 1; r < ready.Count; ++r)
                {
                    if (ComparePriority(_registered[ready[r]], _registered[ready[bestPos]]) < 0)
                        bestPos = r;
                }
                int u = ready[bestPos];
                ready.RemoveAt(bestPos);
                sortedIndices.Add(u);

                List<int> nexts = outgoing[u];
                for (int k = 0; k < nexts.Count; ++k)
                {
                    int v = nexts[k];
                    if (--indegree[v] == 0) ready.Add(v);
                }
            }

            if (sortedIndices.Count != phaseMembers.Count)
            {
                var cycleNames = new List<string>();
                for (int m = 0; m < phaseMembers.Count; ++m)
                {
                    int idx = phaseMembers[m];
                    if (indegree[idx] > 0) cycleNames.Add(_registered[idx].Name);
                }
                cycleNames.Sort(StringComparer.Ordinal);
                var sb = new StringBuilder();
                sb.Append("Dependency cycle detected in SystemPhase.").Append(phasePhase).Append(" involving: ");
                for (int c = 0; c < cycleNames.Count; ++c)
                {
                    if (c > 0) sb.Append(", ");
                    sb.Append(cycleNames[c]);
                }
                sb.Append('.');
                throw new InvalidOperationException(sb.ToString());
            }

            var phaseArr = new IGameSystem[sortedIndices.Count];
            var phaseExecIdx = new int[sortedIndices.Count];
            var phaseEntryList = new SystemScheduleEntry[sortedIndices.Count];
            for (int j = 0; j < sortedIndices.Count; ++j)
            {
                int idx = sortedIndices[j];
                IGameSystem sys = _registered[idx];
                SystemAccessBuilder acc = accesses[idx];
                int execIdx = allEntries.Count;
                phaseArr[j] = sys;
                phaseExecIdx[j] = execIdx;
                var entry = new SystemScheduleEntry(
                    Name: sys.Name,
                    Phase: sys.Phase,
                    Order: sys.Order,
                    ExecutionIndex: execIdx,
                    ReadsWorld: acc.ReadsWorldFlag,
                    WritesWorld: acc.WritesWorldFlag,
                    UsesCommands: acc.UsesCommandsFlag,
                    ReadComponents: acc.SnapshotReadComponents(),
                    WriteComponents: acc.SnapshotWriteComponents(),
                    PublishedEvents: acc.SnapshotPublishedEvents(),
                    ConsumedEvents: acc.SnapshotConsumedEvents(),
                    RunBefore: acc.SnapshotRunBefore(),
                    RunAfter: acc.SnapshotRunAfter());
                phaseEntryList[j] = entry;
                allEntries.Add(entry);
                allOrdered.Add(sys);
            }

            _phaseSystems[p] = phaseArr;
            _phaseExecutionIndices[p] = phaseExecIdx;
            entriesByPhase[p] = phaseEntryList;
        }

        _allOrdered = allOrdered.ToArray();
        _plan = new SystemExecutionPlan(allEntries, entriesByPhase);
        return _plan;
    }

    public void RunStart(IGameContext context)
    {
        EnsureBuilt();
        IGameSystem[] all = _allOrdered;
        for (int i = 0; i < all.Length; ++i) all[i].OnStart(context);
    }

    public void RunSceneLoaded(IGameContext context, SceneTransitionInfo transition)
    {
        EnsureBuilt();
        IGameSystem[] all = _allOrdered;
        for (int i = 0; i < all.Length; ++i) all[i].OnSceneLoaded(context, transition);
    }

    public void RunPause(IGameContext context)
    {
        if (_plan is null) return;
        IGameSystem[] all = _allOrdered;
        for (int i = 0; i < all.Length; ++i) all[i].OnPause(context);
    }

    public void RunResume(IGameContext context)
    {
        if (_plan is null) return;
        IGameSystem[] all = _allOrdered;
        for (int i = 0; i < all.Length; ++i) all[i].OnResume(context);
    }

    public void RunFixedTick(IGameContext context, float fixedDeltaTime)
    {
        EnsureBuilt();
        var physicsHost = context as IPhysics3DTickHost;
        GameplayProfiler? profiler = Profiler;
        if (profiler is null)
        {
            RunPhase(_phaseSystems[(int)SystemPhase.FixedPrePhysics], context, fixedDeltaTime);
            RunPhase(_phaseSystems[(int)SystemPhase.FixedSimulation], context, fixedDeltaTime);
            if (!(physicsHost?.IsExitRequested ?? false) && !context.Scenes.HasPendingTransition)
                physicsHost?.ExecutePhysics3DStepIfPending();
            RunPhase(_phaseSystems[(int)SystemPhase.FixedPostPhysics], context, fixedDeltaTime);
            return;
        }
        profiler.EnsureBound(_plan!);
        profiler.BeginPass(context.TickCount, isFixed: true);
        try
        {
            RunPhaseProfiled(SystemPhase.FixedPrePhysics, context, fixedDeltaTime, profiler);
            RunPhaseProfiled(SystemPhase.FixedSimulation, context, fixedDeltaTime, profiler);
            if (!(physicsHost?.IsExitRequested ?? false) && !context.Scenes.HasPendingTransition)
                physicsHost?.ExecutePhysics3DStepIfPending();
            RunPhaseProfiled(SystemPhase.FixedPostPhysics, context, fixedDeltaTime, profiler);
        }
        finally
        {
            profiler.EndPass();
        }
    }

    public void RunUpdate(IGameContext context, float deltaTime)
    {
        EnsureBuilt();
        GameplayProfiler? profiler = Profiler;
        if (profiler is null)
        {
            RunPhase(_phaseSystems[(int)SystemPhase.RenderUpdate], context, deltaTime);
            return;
        }
        profiler.EnsureBound(_plan!);
        profiler.BeginPass(context.TickCount, isFixed: false);
        try
        {
            RunPhaseProfiled(SystemPhase.RenderUpdate, context, deltaTime, profiler);
        }
        finally
        {
            profiler.EndPass();
        }
    }

    public void RunShutdown(IGameContext context)
    {
        if (_plan is null) return;
        IGameSystem[] all = _allOrdered;
        for (int i = all.Length - 1; i >= 0; --i) all[i].OnShutdown(context);
    }

    private void EnsureBuilt()
    {
        if (_plan is null) Build();
    }

    private static void RunPhase(IGameSystem[] systems, IGameContext context, float deltaTime)
    {
        for (int i = 0; i < systems.Length; ++i) systems[i].OnTick(context, deltaTime);
    }

    private void RunPhaseProfiled(SystemPhase phase, IGameContext context, float deltaTime, GameplayProfiler profiler)
    {
        IGameSystem[] systems = _phaseSystems[(int)phase];
        int[] execIndices = _phaseExecutionIndices[(int)phase];
        for (int i = 0; i < systems.Length; ++i)
        {
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            long t0 = Stopwatch.GetTimestamp();
            systems[i].OnTick(context, deltaTime);
            double elapsedMs = (Stopwatch.GetTimestamp() - t0) * s_ticksToMs;
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            profiler.RecordSystem(
                execIndices[i],
                elapsedMs,
                allocDelta,
                GC.CollectionCount(0) - gc0,
                GC.CollectionCount(1) - gc1,
                GC.CollectionCount(2) - gc2);
        }
    }

    private static int ComparePriority(IGameSystem a, IGameSystem b)
    {
        int c = a.Order.CompareTo(b.Order);
        return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
    }
}

// Composable IGameModule backed by a compiled deterministic SystemScheduler (Spec 0229 R2).
public class SystemGameModule : IGameModule
{
    private readonly SystemScheduler _scheduler;
    private bool _configured;

    public SystemGameModule() => _scheduler = new SystemScheduler();

    public SystemGameModule(SystemScheduler scheduler)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _configured = true;
    }

    public SystemGameModule(params IGameSystem[] systems)
    {
        _scheduler = new SystemScheduler();
        if (systems is not null)
        {
            for (int i = 0; i < systems.Length; ++i) _scheduler.Add(systems[i]);
        }
        _configured = true;
    }

    public SystemScheduler Scheduler => _scheduler;
    public GameplayProfiler? Profiler { get => _scheduler.Profiler; set => _scheduler.Profiler = value; }

    public SystemExecutionPlan EnsureBuilt()
    {
        if (!_configured)
        {
            ConfigureSystems(_scheduler);
            _configured = true;
        }
        return _scheduler.Build();
    }

    protected virtual void ConfigureSystems(SystemScheduler scheduler) { }

    public virtual void OnStart(IGameContext context)
    {
        EnsureBuilt();
        _scheduler.RunStart(context);
    }

    public virtual void OnFixedTick(IGameContext context, float fixedDeltaTime) =>
        _scheduler.RunFixedTick(context, fixedDeltaTime);

    public virtual void OnUpdate(IGameContext context, float deltaTime) =>
        _scheduler.RunUpdate(context, deltaTime);

    public virtual void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) =>
        _scheduler.RunSceneLoaded(context, transition);

    public virtual void OnPause(IGameContext context) =>
        _scheduler.RunPause(context);

    public virtual void OnResume(IGameContext context) =>
        _scheduler.RunResume(context);

    public virtual void OnShutdown(IGameContext context) =>
        _scheduler.RunShutdown(context);
}
