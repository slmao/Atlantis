using System;
using Atlantis.Gameplay.Authoring;

namespace Atlantis.Gameplay.Remote;

public static partial class Codec
{
    public static JsonValue Encode(PlaytestBegin request) =>
        PlaytestParameters("begin", request.Intent)
            .Set("document", Encode(request.Document))
            .Set("apply", JsonValue.String(request.Apply.ToString()))
            .Set("generation", JsonValue.Number(request.Generation))
            .Set("start", request.Start is EntityGuid start ? JsonValue.String(start.ToString()) : JsonValue.Null());

    public static JsonValue Encode(PlaytestPose request) =>
        PlaytestParameters("pose", request.Intent)
            .Set("generation", JsonValue.Number(request.Generation))
            .Set("sequence", JsonValue.Number(request.Sequence))
            .Set("camera", Encode(request.Camera));

    internal static JsonValue PlaytestParameters(string operation, ulong? intent) =>
        JsonValue.NewObject().Set("op", JsonValue.String(operation))
            .Set("intent", intent is ulong number ? JsonValue.Number(number) : JsonValue.Null());

    public static PlaytestReply? DecodePlaytestReply(JsonValue envelope)
    {
        if (envelope.Find("error") is { } error && envelope.Find("result") is null &&
            error.Find("code") is { IsString: true } code && error.Find("message") is { IsString: true } message)
            return new(null, code.AsString == "BadRequest" && message.AsString == "unknown method control.playtestView"
                ? PlaytestError.Unsupported : PlaytestError.RpcFailure);
        if (envelope.Find("result") is not { } result || !Exact(result, 1)) return null;
        if (result.Find("err") is { IsString: true } refused &&
            Enum.TryParse(refused.AsString, out PlaytestError refusal) && refused.AsString == refusal.ToString())
            return new(null, refusal);
        if (result.Find("ok") is not { } read || !Exact(read, 6) ||
            read.Find("phase") is not { IsString: true } phase ||
            !Enum.TryParse(phase.AsString, out PlaytestPhase state) || phase.AsString != state.ToString() ||
            read.Find("intent")?.TryGetUInt64(out ulong intent) != true ||
            read.Find("generation")?.TryGetUInt64(out ulong generation) != true ||
            read.Find("sequence")?.TryGetUInt64(out ulong sequence) != true ||
            read.Find("marker") is not { } marker || read.Find("start") is not { } start)
            return null;
        ulong? presented = null;
        if (!marker.IsNull)
        {
            if (!marker.TryGetUInt64(out ulong positive) || positive == 0) return null;
            presented = positive;
        }
        ViewportCamera? seed = start.IsNull ? null : DecodeViewportCamera(start);
        if (!start.IsNull && seed is null) return null;
        if (state is PlaytestPhase.Idle or PlaytestPhase.Busy)
        {
            if (intent != 0 || generation != 0 || sequence != 0 || presented is not null || seed is not null) return null;
        }
        else if (intent == 0 || seed is null ||
                 (state is PlaytestPhase.Playing or PlaytestPhase.Stopped) != (presented is not null))
            return null;
        return new(new(state, intent, generation, sequence, presented, seed), null);
    }
}
