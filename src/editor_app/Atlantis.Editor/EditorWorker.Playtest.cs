using System;
using System.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor;

public sealed partial class EditorWorker
{
    private PlaytestBegin? _playtestRun;
    private PlaytestPhase _playtestPhase;
    private long _playtestInputEpoch;
    private long _playtestActiveInput;
    private long _playtestLoggedInput;

    internal event Action<ulong, PlaytestStatus?, string?>? PlaytestChanged;

    internal void BeginPlaytest(ulong intent) => Enqueue(session =>
    {
        void Refuse(string message) => PublishPlaytest(intent, null, message);
        if (_playtestRun is not null || _dragActive || _gizmoActive || _groupGrab is not null ||
            _batchSettling || _postProcessingWriting || _reparentQueued)
        {
            Refuse("Finish the current edit or gesture before Play.");
            return;
        }
        var document = session.Authoring.DocumentState();
        var apply = session.Authoring.ApplyStatus();
        if (!document.IsOk || document.Value is not { Provenance: Provenance.HandAuthored } state ||
            !apply.IsOk || apply.Value is not { Projection: { } projection } snapshot ||
            snapshot.CurrentDocumentRevision != state.Token.DocumentRevision ||
            projection.Receipt.DocumentRevision != state.Token.DocumentRevision ||
            snapshot.Request is { State: not ApplyState.Applied })
        {
            Refuse("Play needs the current hand-authored document. Apply the latest edits successfully, then try again.");
            return;
        }

        var request = new PlaytestBegin(intent, state.Token, projection.Receipt.Id, projection.Generation);
        var reply = session.Control.BeginPlaytest(request);
        if (reply.Value is not { Phase: PlaytestPhase.Starting } accepted ||
            accepted.Intent != intent || accepted.Generation != request.Generation)
        {
            if (reply.Error is null) throw new RemoteException(RemoteError.ProtocolError, "invalid Play receipt");
            Refuse("Play unavailable. " + reply.Error);
            return;
        }
        _playtestRun = request;
        _playtestPhase = accepted.Phase;
        PublishPlaytest(intent, accepted, null);
    });

    internal long SetPlaytestInput(bool active)
    {
        long epoch = Interlocked.Increment(ref _playtestInputEpoch);
        Interlocked.Exchange(ref _playtestActiveInput, active ? epoch : 0);
        return epoch;
    }

    internal void StopPlaytest(ulong intent)
    {
        Interlocked.Exchange(ref _playtestActiveInput, 0);
        Enqueue(session =>
        {
            if (_playtestRun?.Intent == intent) EndPlaytest(session, intent);
        });
    }

    internal void SendPlaytestPose(ulong intent, ulong generation, long inputEpoch, ulong sequence, CameraPose camera, Action complete)
    {
        Enqueue(session =>
        {
            try
            {
                if (inputEpoch == 0 || Interlocked.Read(ref _playtestActiveInput) != inputEpoch ||
                    _playtestRun?.Intent != intent || _playtestPhase != PlaytestPhase.Playing)
                    return;
                var pose = new PlaytestPose(intent, generation, sequence, SceneReader.ToViewportCamera(camera));
                var reply = session.Control.SetPlaytestPose(pose);
                if (reply.Value is { } value && value.Intent == intent && value.Generation == generation &&
                    value.Sequence == sequence && value.Phase == PlaytestPhase.Playing)
                {
                    if (_playtestLoggedInput != inputEpoch)
                    {
                        _playtestLoggedInput = inputEpoch;
                        _log.Write(FormattableString.Invariant(
                            $"playtest first pose accepted intent {intent} capture {inputEpoch} sequence {sequence}"));
                    }
                    return;
                }
                EndPlaytest(session, intent);
            }
            finally { _post(complete); }
        });
    }

    private void EndPlaytest(RemoteSession session, ulong intent)
    {
        Interlocked.Exchange(ref _playtestActiveInput, 0);
        var reply = session.Control.EndPlaytest(intent);
        if (reply.Value is { } value && value.Intent == intent)
        {
            AcceptPlaytestStatus(value);
            return;
        }
        throw new RemoteException(RemoteError.ProtocolError, "Stop outcome unknown. The play view will be released on disconnect.");
    }

    private void PollPlaytest(RemoteSession session)
    {
        if (_playtestRun is not { } run) return;
        bool contextChanged = NavigationGeneration > run.Generation ||
            (_persistence.Availability == DocumentAvailability.Known && _persistence.State?.Token != run.Document);
        if (_playtestPhase == PlaytestPhase.Playing && !contextChanged) return;
        var reply = session.Control.PlaytestStatus(run.Intent);
        if (reply.Value is not { } status || status.Intent != run.Intent || status.Generation != run.Generation)
            throw new RemoteException(RemoteError.ProtocolError, "Playtest view outcome unknown. The play view will be released on disconnect.");
        if (contextChanged && status.Phase is PlaytestPhase.Starting or PlaytestPhase.Playing)
        {
            EndPlaytest(session, run.Intent);
            return;
        }
        AcceptPlaytestStatus(status);
    }

    private void AcceptPlaytestStatus(PlaytestStatus status)
    {
        if (_playtestPhase == status.Phase) return;
        _playtestPhase = status.Phase;
        if (status.Phase is PlaytestPhase.Stopped or PlaytestPhase.Invalidated)
            _playtestRun = null;
        PublishPlaytest(status.Intent, status, null);
    }

    private void PublishPlaytest(ulong intent, PlaytestStatus? status, string? message) =>
        _post(() => PlaytestChanged?.Invoke(intent, status, message));
}
