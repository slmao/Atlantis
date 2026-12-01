using Atlantis.Gameplay.Authoring;

namespace Atlantis.Gameplay;

public enum PlaytestPhase { Idle, Busy, Starting, Playing, Stopping, Stopped, Invalidated }

public enum PlaytestError
{
    Unsupported, Unavailable, InvalidRequest, StaleProjection, Busy, NotOwner,
    InvalidStart, InvalidPose, StaleIntent, StalePose, TransportFailure, ProtocolFailure, RpcFailure
}

public sealed record PlaytestBegin(ulong Intent, DocumentToken Document, ApplyId Apply, ulong Generation,
    EntityGuid? Start = null);
public sealed record PlaytestPose(ulong Intent, ulong Generation, ulong Sequence, ViewportCamera Camera);
public sealed record PlaytestStatus(PlaytestPhase Phase, ulong Intent, ulong Generation, ulong Sequence,
    ulong? Marker, ViewportCamera? Start);
public sealed record PlaytestReply(PlaytestStatus? Value, PlaytestError? Error);
