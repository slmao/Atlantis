using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using ModelContextProtocol.Protocol;

namespace Atlantis.Mcp;

internal sealed partial class ToolRegistry
{
    private CallToolResult PlaytestView(JsonValue parameters)
    {
        const string method = "control.playtestView";
        var response = session.Request(method, parameters);
        if (Codec.DecodePlaytestReply(response) is not { } reply)
            return Error("ProtocolError: malformed playtest reply");
        if (response.Find("result") is { } result)
            return Forward(result, reply.Error is not null);
        if (reply.Error == PlaytestError.Unsupported)
            return Forward(Codec.Err(JsonValue.String(PlaytestError.Unsupported.ToString())), true);
        return Error(response.Find("error")?.Find("message")?.AsString ?? "Playtest RPC refused.");
    }
}
