using System;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

public sealed partial class EditorWorker
{
    private volatile bool _supportsGiDebugView;

    public bool SupportsGiDebugView => _supportsGiDebugView;

    internal void QueryGiState(Action<GiStateResult?, string?> completed) => Enqueue(session =>
    {
        GiStateResult? outcome = null;
        string? transportError = null;
        try
        {
            outcome = session.Control.GiState();
        }
        catch (Exception ex)
        {
            transportError = ex.Message;
        }
        _post(() => completed(outcome, transportError));
    });

    internal void SetGiView(SetGiViewRequest request, Action<GiStateResult?, string?> completed) => Enqueue(session =>
    {
        GiStateResult? outcome = null;
        string? transportError = null;
        try
        {
            outcome = session.Control.SetGiView(request);
        }
        catch (Exception ex)
        {
            transportError = ex.Message;
        }
        _post(() => completed(outcome, transportError));
    });
}
