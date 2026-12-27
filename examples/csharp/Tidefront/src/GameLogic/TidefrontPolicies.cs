namespace Tidefront.GameLogic;

public enum TidefrontPolicyKind : byte
{
    OpenLoopReplay = 0,
    NoOp = 1,
    Weak = 2,
    Standard = 3,
}

// Deterministic in-tick closed-loop player policies with fixed reaction delay and observation bounds.
public sealed class TidefrontPolicyController
{
    private readonly TidefrontPolicyKind _kind;
    private readonly int _triggerThreshold;
    private readonly int _reactionDelayTicks;
    private int _pendingDelay;

    public TidefrontPolicyController(TidefrontPolicyKind kind)
    {
        _kind = kind;
        (_triggerThreshold, _reactionDelayTicks) = kind switch
        {
            TidefrontPolicyKind.Weak => (4, 30),
            TidefrontPolicyKind.Standard => (2, 10),
            _ => (int.MaxValue, 0),
        };
    }

    public TidefrontPolicyKind Kind => _kind;

    public void Reset() => _pendingDelay = 0;

    // Evaluates whether the closed-loop policy triggers FocusBarrage on this fixed tick.
    public bool ShouldTriggerBarrage(int activeThreatCount, bool barrageReady, ulong tick, ulong rngSeed)
    {
        if (_kind is TidefrontPolicyKind.OpenLoopReplay or TidefrontPolicyKind.NoOp) return false;
        if (!barrageReady || activeThreatCount < _triggerThreshold)
        {
            _pendingDelay = 0;
            return false;
        }
        _pendingDelay++;
        if (_pendingDelay < _reactionDelayTicks) return false;
        _pendingDelay = 0;
        // Deterministic tie-breaker kept isolated from combat and wave RNG streams.
        ulong roll = TidefrontLevel.NextIsolatedRoll(rngSeed, "policy_decision", _kind.ToString(), (uint)tick);
        return (roll & 3UL) != 3UL || activeThreatCount >= _triggerThreshold + 1;
    }
}
