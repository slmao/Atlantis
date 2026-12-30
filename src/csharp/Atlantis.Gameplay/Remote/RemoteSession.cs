// Spec 0058 R1, ADR-0112 D1, Plan 0058 P6: one attached session over
// atlantis.remote/1 -- a loopback TCP socket, the hello, JSON-lines framing,
// request ids from 1 and pipelining (send several, then await each), with
// the C++ client half's limits and timeouts (src/remote/src/remote_client.cpp).
// Each connection.* method is one request whose result decodes into the
// SDK's value types; the schema is fetched once at connect.
//
// Failures are thrown as RemoteException. After the first one the session is
// failed: every later call throws again with that first failure.
//
// Not thread-safe: one thread uses a session. Each call blocks until its
// answer arrives, at the Runtime's next frame boundary.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Atlantis.Gameplay.Remote;

public sealed class RemoteOptions
{
    public int ConnectTimeoutMilliseconds { get; init; } = 5000;

    /// <summary>
    /// How long one response may take. A response comes at the Runtime's next
    /// frame boundary, but a first frame that realizes a large scene's
    /// materials can take long.
    /// </summary>
    public int ResponseTimeoutMilliseconds { get; init; } = 120000;
}

public sealed class RemoteSession : IDisposable
{
    private const int MaxResponseLineBytes = 256 * 1024 * 1024;  // a large scene's listEntities
    private const int ChunkBytes = 64 * 1024;

    private readonly Socket _socket;
    private readonly RemoteOptions _options;
    private readonly Dictionary<ulong, JsonValue> _responses = new();  // by id: arrived, not yet taken
    private readonly List<byte> _partial = new();
    private readonly byte[] _chunk = new byte[ChunkBytes];
    private ulong _nextId = 1;
    private RemoteException? _failure;
    private IReadOnlyList<SchemaType> _schema = Array.Empty<SchemaType>();
    private AssetSession? _assets;
    private AuthoringSession? _authoring;

    private RemoteSession(Socket socket, RemoteOptions options)
    {
        _socket = socket;
        _options = options;
        Control = new RemoteControl(this);
    }

    /// <summary>Connects to the session's port, says hello with its token, and fetches the schema.</summary>
    public static RemoteSession Connect(SessionInfo session, RemoteOptions? options = null)
    {
        options ??= new RemoteOptions();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (!socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, session.Port)).Wait(options.ConnectTimeoutMilliseconds))
            {
                throw new SocketException((int)SocketError.TimedOut);
            }
        }
        catch (Exception e) when (e is SocketException or AggregateException)
        {
            socket.Dispose();
            throw new RemoteException(RemoteError.ConnectFailed, "127.0.0.1:" + session.Port);
        }

        var remote = new RemoteSession(socket, options);
        try
        {
            remote.Hello(session.Token);
            JsonValue schema = remote.Call("connection.schema");
            remote._schema = Codec.DecodeSchema(schema) ?? throw remote.Fail(RemoteError.ProtocolError, "a malformed schema");
            return remote;
        }
        catch
        {
            remote.Dispose();
            throw;
        }
    }

    private void Hello(string token)
    {
        JsonValue hello = JsonValue.NewObject().Set("protocol", JsonValue.String(SessionFile.Protocol))
            .Set("token", JsonValue.String(token));
        JsonValue response = AwaitResponse(Send("hello", hello));
        if (response.Find("error") is JsonValue error)
        {
            string code = error.Find("code") is { IsString: true } c ? c.AsString : "";
            throw Fail(code switch
            {
                "BadToken" => RemoteError.BadToken,
                "WrongProtocol" => RemoteError.WrongProtocol,
                _ => RemoteError.ProtocolError,
            }, "hello refused: " + code);
        }
        if (response.Find("result") is not JsonValue result || result.Find("scene") is not JsonValue scene ||
            Codec.DecodeAsset(scene) is not AssetGuid sceneGuid)
        {
            throw Fail(RemoteError.ProtocolError, "a malformed hello result");
        }
        Scene = sceneGuid;
    }

    /// <summary>The Runtime's scene, from the hello.</summary>
    public AssetGuid Scene { get; private set; }

    /// <summary>The Runtime's schema, fetched once at connect.</summary>
    public IReadOnlyList<SchemaType> Schema => _schema;

    /// <summary>control.* over this session.</summary>
    public RemoteControl Control { get; }

    /// <summary>Plan 0065 P6: authoring.* over this session -- the Runtime's authoring document.</summary>
    public AssetSession Assets => _assets ??= new AssetSession(this);

    public AuthoringSession Authoring => _authoring ??= new AuthoringSession(this);

    /// <summary>The first failure, once the session has failed.</summary>
    public RemoteError? Failure => _failure?.Error;

    public void Dispose()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        _socket.Dispose();
    }

    // --- Raw requests: the protocol itself (remote_protocol.md section 4).

    /// <summary>Sends one request without waiting; its id (from 1).</summary>
    public ulong Send(string method, JsonValue? parameters = null)
    {
        ThrowIfFailed();
        ulong id = _nextId++;
        JsonValue request = JsonValue.NewObject().Set("id", JsonValue.Number(id)).Set("method", JsonValue.String(method))
            .Set("params", parameters ?? JsonValue.NewObject());
        SendLine(Json.Write(request));
        return id;
    }

    /// <summary>Sends one raw line (a newline is appended). For protocol tests.</summary>
    public void SendLine(string line)
    {
        ThrowIfFailed();
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        try
        {
            int sent = 0;
            while (sent < bytes.Length) sent += _socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            throw Fail(RemoteError.Disconnected, "sending: " + e.Message);
        }
    }

    /// <summary>The whole response envelope for <paramref name="id"/>, once it arrives.</summary>
    public JsonValue AwaitResponse(ulong id)
    {
        ThrowIfFailed();
        long deadline = Environment.TickCount64 + _options.ResponseTimeoutMilliseconds;
        while (true)
        {
            if (_responses.Remove(id, out JsonValue? response)) return response;
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw Fail(RemoteError.Timeout, "no response to request " + id);
            Receive((int)Math.Min(remaining, 50));
        }
    }

    /// <summary>The result of <paramref name="id"/>; an error response fails the session (ProtocolError).</summary>
    public JsonValue AwaitResult(ulong id)
    {
        JsonValue response = AwaitResponse(id);
        if (response.Find("result") is JsonValue result) return result;
        string detail = response.Find("error") is JsonValue error ? Json.Write(error) : "no result";
        throw Fail(RemoteError.ProtocolError, detail);
    }

    public JsonValue Call(string method, JsonValue? parameters = null) => AwaitResult(Send(method, parameters));

    // Takes in every complete response line available within the wait.
    private void Receive(int waitMilliseconds)
    {
        int received;
        try
        {
            if (!_socket.Poll(waitMilliseconds * 1000, SelectMode.SelectRead)) return;
            received = _socket.Receive(_chunk);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            throw Fail(RemoteError.Disconnected, e.Message);
        }
        if (received == 0) throw Fail(RemoteError.Disconnected, "the Runtime closed the connection");
        int start = 0;
        for (int i = 0; i < received; ++i)
        {
            if (_chunk[i] != (byte)'\n') continue;
            AppendPartial(start, i - start);
            int length = _partial.Count;
            if (length > 0 && _partial[length - 1] == (byte)'\r') --length;
            TakeLine(_partial.GetRange(0, length).ToArray());
            _partial.Clear();
            start = i + 1;
        }
        AppendPartial(start, received - start);
    }

    private void AppendPartial(int start, int count)
    {
        for (int i = 0; i < count; ++i) _partial.Add(_chunk[start + i]);
        if (_partial.Count > MaxResponseLineBytes) throw Fail(RemoteError.ProtocolError, "a response line over the limit");
    }

    private void TakeLine(byte[] line)
    {
        JsonValue parsed;
        try
        {
            parsed = Json.Parse(line);
        }
        catch (FormatException e)
        {
            throw Fail(RemoteError.ProtocolError, e.Message);
        }
        if (!parsed.IsObject || parsed.Find("id") is not JsonValue id || !id.TryGetUInt64(out ulong key))
        {
            throw Fail(RemoteError.ProtocolError, "a response without an integer id");
        }
        _responses[key] = parsed;
    }

    internal void ThrowIfFailed()
    {
        if (_failure is not null) throw _failure;
    }

    // Records the first failure; returns the exception to throw (always the first).
    internal RemoteException Fail(RemoteError error, string detail)
    {
        _failure ??= new RemoteException(error, detail);
        return _failure;
    }

    internal RemoteException Malformed(string method) => Fail(RemoteError.ProtocolError, "a malformed " + method + " result");

    // Decodes an in-band {"ok":...}/{"err":"..."} result.
    internal Outcome<T, TError> InBand<T, TError>(JsonValue result, string method, Func<JsonValue, T?> decodeOk,
                                                  Func<JsonValue, TError?> decodeErr)
        where TError : struct, Enum
    {
        if (result.Find("ok") is JsonValue ok)
        {
            T? value = decodeOk(ok);
            return value is not null ? Outcome<T, TError>.Ok(value) : throw Malformed(method);
        }
        if (result.Find("err") is JsonValue err)
        {
            return decodeErr(err) is TError error ? Outcome<T, TError>.Err(error) : throw Malformed(method);
        }
        throw Malformed(method);
    }

    // --- connection.* (remote_protocol.md section 5).

    private static JsonValue EntityParams(EntityGuid entity) => JsonValue.NewObject().Set("entity", Codec.Encode(entity));

    private static JsonValue AddressParams(PropertyAddress address) =>
        JsonValue.NewObject().Set("address", Codec.Encode(address));

    private static JsonValue SubscriptionParams(SubscriptionId subscription) =>
        JsonValue.NewObject().Set("subscription", JsonValue.Number(subscription.Value));

    public bool FindEntity(EntityGuid entity)
    {
        JsonValue result = Call("connection.findEntity", EntityParams(entity));
        return result.IsBool ? result.AsBool : throw Malformed("connection.findEntity");
    }

    /// <summary>Every entity, sorted by GUID.</summary>
    public IReadOnlyList<EntityGuid> ListEntities()
    {
        JsonValue result = Call("connection.listEntities");
        if (!result.IsArray) throw Malformed("connection.listEntities");
        var entities = new List<EntityGuid>(result.Items.Count);
        foreach (JsonValue item in result.Items)
        {
            entities.Add(Codec.DecodeEntity(item) ?? throw Malformed("connection.listEntities"));
        }
        return entities;
    }

    public Outcome<IReadOnlyList<TypeId>, AccessError> ListComponents(EntityGuid entity) =>
        DecodeComponents(AwaitResult(Send("connection.listComponents", EntityParams(entity))));

    public Outcome<PropertyValue, AccessError> GetProperty(PropertyAddress address) =>
        DecodeProperty(AwaitResult(Send("connection.getProperty", AddressParams(address))));

    /// <summary>Pipelined: every request is sent before any answer is awaited; answers in input order.</summary>
    public IReadOnlyList<Outcome<IReadOnlyList<TypeId>, AccessError>> ListComponents(IReadOnlyList<EntityGuid> entities)
    {
        var ids = new List<ulong>(entities.Count);
        foreach (EntityGuid entity in entities) ids.Add(Send("connection.listComponents", EntityParams(entity)));
        var answers = new List<Outcome<IReadOnlyList<TypeId>, AccessError>>(ids.Count);
        foreach (ulong id in ids) answers.Add(DecodeComponents(AwaitResult(id)));
        return answers;
    }

    /// <summary>Pipelined: every request is sent before any answer is awaited; answers in input order.</summary>
    public IReadOnlyList<Outcome<PropertyValue, AccessError>> GetProperties(IReadOnlyList<PropertyAddress> addresses)
    {
        var ids = new List<ulong>(addresses.Count);
        foreach (PropertyAddress address in addresses) ids.Add(Send("connection.getProperty", AddressParams(address)));
        var answers = new List<Outcome<PropertyValue, AccessError>>(ids.Count);
        foreach (ulong id in ids) answers.Add(DecodeProperty(AwaitResult(id)));
        return answers;
    }

    private Outcome<IReadOnlyList<TypeId>, AccessError> DecodeComponents(JsonValue result) =>
        InBand<IReadOnlyList<TypeId>, AccessError>(result, "connection.listComponents", ok =>
        {
            if (!ok.IsArray) return null;
            var types = new List<TypeId>(ok.Items.Count);
            foreach (JsonValue item in ok.Items)
            {
                if (Codec.DecodeTypeId(item) is not TypeId type) return null;
                types.Add(type);
            }
            return types;
        }, Codec.DecodeAccessError);

    private Outcome<PropertyValue, AccessError> DecodeProperty(JsonValue result)
    {
        Outcome<PropertyValue?, AccessError> decoded =
            InBand<PropertyValue?, AccessError>(result, "connection.getProperty", Codec.DecodePropertyValue, Codec.DecodeAccessError);
        return decoded.IsOk ? Outcome<PropertyValue, AccessError>.Ok(decoded.Value!.Value)
                            : Outcome<PropertyValue, AccessError>.Err(decoded.Error);
    }

    public CommandTicket Submit(Command command)
    {
        JsonValue result = Call("connection.submit", JsonValue.NewObject().Set("command", Codec.Encode(command)));
        return Codec.DecodeUInt64(result) is ulong ticket ? new CommandTicket(ticket) : throw Malformed("connection.submit");
    }

    public TransactionTicket SubmitTransaction(IReadOnlyList<Command> commands)
    {
        JsonValue list = JsonValue.NewArray();
        foreach (Command command in commands) list.Push(Codec.Encode(command));
        JsonValue result = Call("connection.submitTransaction", JsonValue.NewObject().Set("commands", list));
        return Codec.DecodeTransactionTicket(result) ?? throw Malformed("connection.submitTransaction");
    }

    public SubscriptionId Subscribe(EventFilter filter)
    {
        JsonValue result = Call("connection.subscribe", JsonValue.NewObject().Set("filter", Codec.Encode(filter)));
        return Codec.DecodeUInt64(result) is ulong id ? new SubscriptionId(id) : throw Malformed("connection.subscribe");
    }

    /// <summary>Null when released; UnknownSubscription otherwise.</summary>
    public ConnectionError? Unsubscribe(SubscriptionId subscription)
    {
        JsonValue result = Call("connection.unsubscribe", SubscriptionParams(subscription));
        if (result.Find("ok") is JsonValue ok) return ok.IsNull ? null : throw Malformed("connection.unsubscribe");
        if (result.Find("err") is JsonValue err)
        {
            return Codec.DecodeConnectionError(err) ?? throw Malformed("connection.unsubscribe");
        }
        throw Malformed("connection.unsubscribe");
    }

    /// <summary>The matching events since the last drain, in application order.</summary>
    public Outcome<IReadOnlyList<Event>, ConnectionError> DrainEvents(SubscriptionId subscription)
    {
        JsonValue result = Call("connection.drainEvents", SubscriptionParams(subscription));
        return InBand<IReadOnlyList<Event>, ConnectionError>(result, "connection.drainEvents", ok =>
        {
            if (!ok.IsArray) return null;
            var events = new List<Event>(ok.Items.Count);
            foreach (JsonValue item in ok.Items)
            {
                if (Codec.DecodeEvent(item) is not Event evt) return null;
                events.Add(evt);
            }
            return events;
        }, Codec.DecodeConnectionError);
    }

    /// <summary>Failures of this connection's commands since the last drain.</summary>
    public IReadOnlyList<CommandFailure> DrainFailures()
    {
        JsonValue result = Call("connection.drainFailures");
        if (!result.IsArray) throw Malformed("connection.drainFailures");
        var failures = new List<CommandFailure>(result.Items.Count);
        foreach (JsonValue item in result.Items)
        {
            failures.Add(Codec.DecodeFailure(item) ?? throw Malformed("connection.drainFailures"));
        }
        return failures;
    }
}

/// <summary>
/// control.* over a session (ADR-0106 D3). A step is answered after its last
/// frame; <see cref="SendStep"/> and <see cref="AwaitStep"/> let a client do
/// other work meanwhile. Not thread-safe (the session's thread).
/// </summary>
public sealed class RemoteControl
{
    private readonly RemoteSession _session;

    internal RemoteControl(RemoteSession session) => _session = session;

    public RuntimeStatus Status() =>
        Codec.DecodeStatus(_session.Call("control.status")) ?? throw _session.Malformed("control.status");

    public MaterialDiagnosticResult CaptureMaterialDiagnostic(MaterialDiagnosticRequest request)
    {
        const string method = "control.captureMaterialDiagnostic";
        if (!request.Extent.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        if (!Status().SupportsMaterialDiagnosticCapture) return new(null, RenderLookCaptureError.Unsupported);
        try
        {
            var outcome = _session.InBand<MaterialDiagnosticPair, RenderLookCaptureError>(
                _session.Call(method, Codec.Encode(request)), method,
                value => Codec.DecodeMaterialDiagnosticPair(value, request), Codec.DecodeRenderLookCaptureError);
            return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
        }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error,
                "Capture outcome unknown. Verify both output paths and the current projection before retrying. " + error.Message);
        }
    }

    public GlassBindingPickResult PickGlassMaterialBinding(GlassObservation observation)
    {
        const string method = "control.pickGlassMaterialBinding";
        if (!observation.IsValid) return new(null, MaterialBindingPickError.InvalidRequest);
        if (!Status().SupportsGlassDiagnosticCapture) return new(null, MaterialBindingPickError.Unsupported);
        var outcome = _session.InBand<GlassBindingPick, MaterialBindingPickError>(
            _session.Call(method, Codec.Encode(observation)), method,
            value => Codec.DecodeGlassBindingPick(value, observation), Codec.DecodeGlassBindingError);
        return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
    }

    public GlassDiagnosticResult CaptureGlassDiagnostic(GlassDiagnosticRequest request)
    {
        const string method = "control.captureGlassDiagnostic";
        if (!request.Observation.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        if (!Status().SupportsGlassDiagnosticCapture) return new(null, RenderLookCaptureError.Unsupported);
        var id = _session.Send(method, Codec.Encode(request));
        try
        {
            var outcome = _session.InBand<GlassDiagnosticPair, RenderLookCaptureError>(
                _session.AwaitResult(id), method,
                value => Codec.DecodeGlassDiagnosticPair(value, request), Codec.DecodeRenderLookCaptureError);
            return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
        }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error, "Glass capture outcome unknown. Check both paths and confirm " +
                $"the request finished before retrying: {request.NormalPath}, {request.BlendAlphaPath}. " + error.Message);
        }
    }

    public MetallicEnvironmentDiagnosticResult CaptureMetallicEnvironmentDiagnostic(MetallicEnvironmentDiagnosticRequest request)
    {
        const string method = "control.captureMetallicEnvironmentDiagnostic";
        if (!request.Extent.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        if (!Status().SupportsMetallicEnvironmentDiagnosticCapture) return new(null, RenderLookCaptureError.Unsupported);
        var id = _session.Send(method, Codec.Encode(request));
        try
        {
            var outcome = _session.InBand<MetallicEnvironmentDiagnosticTriplet, RenderLookCaptureError>(
                _session.AwaitResult(id), method,
                value => Codec.DecodeMetallicEnvironmentDiagnosticTriplet(value, request), Codec.DecodeRenderLookCaptureError);
            return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
        }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error, "Metallic environment capture outcome unknown. Check all three paths and confirm " +
                $"the request finished before retrying: {request.NormalPath}, {request.WithoutTargetEnvironmentSpecularPath}, {request.MetallicPath}. " + error.Message);
        }
    }

    public NormalRoughnessDiagnosticResult CaptureNormalRoughnessDiagnostic(NormalRoughnessDiagnosticRequest request)
    {
        const string method = "control.captureNormalRoughnessDiagnostic";
        if (!request.Extent.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        if (!Status().SupportsNormalRoughnessDiagnosticCapture) return new(null, RenderLookCaptureError.Unsupported);
        try
        {
            var outcome = _session.InBand<NormalRoughnessDiagnosticTriplet, RenderLookCaptureError>(
                _session.Call(method, Codec.Encode(request)), method,
                value => Codec.DecodeNormalRoughnessDiagnosticTriplet(value, request), Codec.DecodeRenderLookCaptureError);
            return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
        }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error,
                "Capture outcome unknown. Verify all three output paths and the current projection before retrying. " + error.Message);
        }
    }

    public DirectionalShadowDiagnosticResult CaptureDirectionalShadowDiagnostic(DirectionalShadowDiagnosticRequest request)
    {
        const string method = "control.captureDirectionalShadowDiagnostic";
        if (!request.Extent.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        if (!Status().SupportsDirectionalShadowDiagnosticCapture) return new(null, RenderLookCaptureError.Unsupported);
        try
        {
            var outcome = _session.InBand<DirectionalShadowDiagnosticPair, RenderLookCaptureError>(
                _session.Call(method, Codec.Encode(request)), method,
                value => Codec.DecodeDirectionalShadowDiagnosticPair(value, request), Codec.DecodeRenderLookCaptureError);
            return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
        }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error,
                "Capture outcome unknown. Verify both output paths and the current projection before retrying. " + error.Message);
        }
    }

    public RenderLookCaptureResult CaptureRenderLook(RenderLookCaptureRequest request)
    {
        const string method = "control.captureRenderLook";
        if (!request.Extent.IsValid) return new(null, RenderLookCaptureError.InvalidRequest);
        var status = Status();
        if (!status.SupportsRenderLookCapture ||
            (request.Extent != RenderLookExtent.Default && !status.SupportsRenderLookCaptureExtent))
            return new(null, RenderLookCaptureError.Unsupported);
        var outcome = _session.InBand<RenderLookCapturedPair, RenderLookCaptureError>(
            _session.Call(method, Codec.Encode(request)), method,
            value => Codec.DecodeRenderLookCapturedPair(value, request), Codec.DecodeRenderLookCaptureError);
        return outcome.IsOk ? new(outcome.Value, null) : new(null, outcome.Error);
    }

    public void Pause() => _session.Call("control.pause");

    public void Resume() => _session.Call("control.resume");

    /// <summary>Runs the request's frames and waits for its report.</summary>
    public StepResult Step(StepRequest request) => AwaitStep(SendStep(request));

    /// <summary>Asks for a step without waiting; pass the id to <see cref="AwaitStep"/>.</summary>
    public ulong SendStep(StepRequest request) =>
        _session.Send("control.step", JsonValue.NewObject().Set("request", Codec.Encode(request)));

    public StepResult AwaitStep(ulong id)
    {
        Outcome<FrameReport, ControlError> outcome = _session.InBand<FrameReport, ControlError>(
            _session.AwaitResult(id), "control.step", Codec.DecodeFrameReport, Codec.DecodeControlError);
        return outcome.IsOk ? new StepResult(outcome.Value, null) : new StepResult(null, outcome.Error);
    }

    /// <summary>Spec 0192 / ADR-0233 D1: captures one exact rendered frame into a RenderDoc .rdc file.</summary>
    public RenderDocCaptureResult CaptureRenderDoc(RenderDocCaptureRequest? request = null)
    {
        const string method = "control.captureRenderDoc";
        var response = _session.AwaitResponse(_session.Send(method,
            JsonValue.NewObject().Set("request", Codec.Encode(request ?? new RenderDocCaptureRequest()))));
        if (response.Find("error") is JsonValue error && response.Find("result") is null)
        {
            if (error.Find("code") is { IsString: true, AsString: "BadRequest" } &&
                error.Find("message") is { IsString: true } msg &&
                msg.AsString == "unknown method " + method)
                return new RenderDocCaptureResult(null, RenderDocCaptureError.Unsupported);
            return new RenderDocCaptureResult(null, RenderDocCaptureError.InvalidRequest);
        }
        if (response.Find("result") is not JsonValue result)
            throw _session.Malformed(method);
        Outcome<RenderDocCaptureReport, RenderDocCaptureError> outcome =
            _session.InBand<RenderDocCaptureReport, RenderDocCaptureError>(
                result, method, Codec.DecodeRenderDocCaptureReport, Codec.DecodeRenderDocCaptureError);
        return outcome.IsOk ? new RenderDocCaptureResult(outcome.Value, null) : new RenderDocCaptureResult(null, outcome.Error);
    }

    /// <summary>Diagnostics with a sequence after <paramref name="afterSequence"/>, at most <paramref name="max"/>.</summary>
    public DiagnosticBatch Diagnostics(ulong afterSequence, ulong max) =>
        Codec.DecodeDiagnosticBatch(_session.Call("control.diagnostics",
            JsonValue.NewObject().Set("after", JsonValue.Number(afterSequence)).Set("max", JsonValue.Number(max))))
        ?? throw _session.Malformed("control.diagnostics");

    /// <summary>
    /// Spec 0064 / ADR-0128 D1: the camera the Runtime draws from, from its next frame; null restores the scene's.
    /// The Runtime clears it when this session closes.
    /// </summary>
    public void SetViewportCamera(ViewportCamera? camera) =>
        _session.Call("control.setViewportCamera",
            JsonValue.NewObject().Set("camera", camera is null ? JsonValue.Null() : Codec.Encode(camera)));

    /// <summary>Reads bounds and the Runtime's active scene camera in one snapshot. Empty targets read only the camera.</summary>
    public PlaytestReply PlaytestStatus(ulong? intent = null) => Playtest(Codec.PlaytestParameters("status", intent));
    public PlaytestReply BeginPlaytest(PlaytestBegin request) => Playtest(Codec.Encode(request));
    public PlaytestReply SetPlaytestPose(PlaytestPose request) => Playtest(Codec.Encode(request));
    public PlaytestReply EndPlaytest(ulong intent) => Playtest(Codec.PlaytestParameters("end", intent));

    private PlaytestReply Playtest(JsonValue parameters)
    {
        const string method = "control.playtestView";
        var response = _session.AwaitResponse(_session.Send(method, parameters));
        return Codec.DecodePlaytestReply(response) ?? throw _session.Malformed(method);
    }

    public ViewportReply<ViewportVisibility> ViewportVisibility() =>
        ViewportCall("control.viewportVisibility", JsonValue.NewObject(), Codec.DecodeViewportVisibility);

    public ViewportReply<ViewportVisibility> SetViewportVisibility(ViewportStamp expected, ViewportPolicy? policy)
    {
        if (policy?.Validate() is { } error) return new(null, new(error));
        var parameters = Codec.Encode(expected).Set("policy", policy is null ? JsonValue.Null() : Codec.Encode(policy));
        return ViewportCall("control.setViewportVisibility", parameters, value =>
            Codec.DecodeViewportVisibility(value) is { } state && state.Acknowledges(expected, policy) ? state : null);
    }

    public ViewportReply<ViewportPick> PickViewport(ViewportStamp expected, ViewportPickKind kind, IReadOnlyList<Ray> rays)
    {
        if (!Enum.IsDefined(kind) || rays.Count == 0 ||
            rays.Count > (kind == ViewportPickKind.Alignment ? 2 : 1))
            return new(null, new(ViewportVisibilityError.InvalidRequest));
        var items = JsonValue.NewArray();
        foreach (var ray in rays)
        {
            if (!Codec.IsAlignmentRay(ray)) return new(null, new(ViewportVisibilityError.InvalidRequest));
            items.Push(Codec.Encode(ray));
        }
        var parameters = Codec.Encode(expected).Set("kind", JsonValue.String(kind.ToString())).Set("rays", items);
        return ViewportCall("control.pickViewport", parameters,
            value => Codec.DecodeViewportPick(value, expected, kind, rays), kind == ViewportPickKind.Alignment ? rays : null);
    }

    public ViewportReply<ViewportRectanglePick> PickViewportRectangle(ViewportRectangleRequest request)
    {
        if (!request.Valid()) return new(null, new(ViewportVisibilityError.InvalidRequest));
        return ViewportCall("control.pickViewportRectangle", Codec.Encode(request),
            value => Codec.DecodeViewportRectanglePick(value, request));
    }

    private ViewportReply<T> ViewportCall<T>(string method, JsonValue parameters, Func<JsonValue,T?> decode,
        IReadOnlyList<Ray>? alignmentRays = null) where T : class
    {
        var response = _session.AwaitResponse(_session.Send(method, parameters));
        return Codec.DecodeViewportReply(response, method, decode, alignmentRays) ?? throw _session.Malformed(method);
    }

    public MaterialBindingPickResult PickMaterialBinding(MaterialBindingPickRequest request)
    {
        const string method = "control.pickMaterialBinding";
        if (!Codec.IsMaterialBindingRequest(request)) return new(null, MaterialBindingPickError.InvalidRequest);
        return Codec.DecodeMaterialBindingResponse(_session.AwaitResponse(_session.Send(method, Codec.Encode(request))), request)
            ?? throw _session.Malformed(method);
    }

    public AlignmentFacesResult PickAlignmentFaces(IReadOnlyList<Ray> rays)
    {
        const string method = "control.pickAlignmentFaces";
        if (rays.Count is < 1 or > 2) return new(null, new(AlignmentFaceError.InvalidRequest));
        var items = JsonValue.NewArray();
        foreach (var ray in rays)
        {
            if (!Codec.IsAlignmentRay(ray)) return new(null, new(AlignmentFaceError.InvalidRequest));
            items.Push(Codec.Encode(ray));
        }
        JsonValue response = _session.AwaitResponse(_session.Send(method, JsonValue.NewObject().Set("rays", items)));
        return Codec.DecodeAlignmentFacesResponse(response, rays) ?? throw _session.Malformed(method);
    }

    public ViewportNavigationResult ViewportNavigation(IReadOnlyList<EntityGuid> targets)
    {
        const string method = "control.viewportNavigation";
        if (targets.Count > global::Atlantis.Gameplay.ViewportNavigation.MaxTargets)
            return new(null, new(ViewportNavigationError.InvalidRequest));
        var seen = new HashSet<EntityGuid>();
        JsonValue items = JsonValue.NewArray();
        foreach (EntityGuid target in targets)
        {
            if (target.IsNil || !seen.Add(target)) return new(null, new(ViewportNavigationError.InvalidRequest));
            items.Push(Codec.Encode(target));
        }
        JsonValue response = _session.AwaitResponse(_session.Send(method, JsonValue.NewObject().Set("targets", items)));
        return Codec.DecodeViewportNavigationResponse(response, targets) ?? throw _session.Malformed(method);
    }

    /// <summary>
    /// Spec 0066 R2 / ADR-0132 D2 (Plan 0066 P2): this session's Viewport overlay, drawn from the Runtime's next frame
    /// with every other client's; null clears it. InvalidRequest (and nothing changed) for one not well formed or over
    /// its limits. The Runtime removes it when this session closes.
    /// </summary>
    public ControlError? SetViewportOverlay(ViewportOverlay? overlay)
    {
        JsonValue result = _session.Call("control.setViewportOverlay",
            JsonValue.NewObject().Set("overlay", overlay is null ? JsonValue.Null() : Codec.Encode(overlay)));
        if (result.Find("ok") is { IsNull: true }) return null;
        if (result.Find("err") is JsonValue err && Codec.DecodeControlError(err) is ControlError error) return error;
        throw _session.Malformed("control.setViewportOverlay");
    }

    /// <summary>
    /// Spec 0064 / ADR-0128 D2: the nearest Renderable <paramref name="ray"/> hits (Hit null for a miss), or
    /// NoGeometry when the Runtime keeps no pick geometry.
    /// </summary>
    public RaycastResult Raycast(Ray ray)
    {
        JsonValue result = _session.Call("control.raycast", JsonValue.NewObject().Set("ray", Codec.Encode(ray)));
        if (result.Find("ok") is JsonValue ok)
        {
            if (ok.IsNull) return new RaycastResult(null, null);
            return Codec.DecodeRayHit(ok) is RayHit hit ? new RaycastResult(hit, null) : throw _session.Malformed("control.raycast");
        }
        if (result.Find("err") is JsonValue err && Codec.DecodeControlError(err) is ControlError error)
        {
            return new RaycastResult(null, error);
        }
        throw _session.Malformed("control.raycast");
    }

    /// <summary>Spec 0358 R4 / ADR 0392 D3: queries live GI state and VRAM telemetry.</summary>
    public GiStateResult GiState() => CallGiControl("control.giState", JsonValue.NewObject());

    /// <summary>Spec 0358 R4 / ADR 0392 D3: sets live GI debug view and/or quality tier.</summary>
    public GiStateResult SetGiView(SetGiViewRequest request) =>
        CallGiControl("control.setGiView", JsonValue.NewObject().Set("request", Codec.Encode(request)));

    private GiStateResult CallGiControl(string method, JsonValue parameters)
    {
        var response = _session.AwaitResponse(_session.Send(method, parameters));
        if (response.Find("error") is JsonValue error && response.Find("result") is null)
        {
            if (error.Find("code") is { IsString: true, AsString: "BadRequest" } &&
                error.Find("message") is { IsString: true } msg &&
                msg.AsString == "unknown method " + method)
                return new GiStateResult(null, GiControlError.Unsupported);
            return new GiStateResult(null, GiControlError.InvalidRequest);
        }
        if (response.Find("result") is not JsonValue result)
            throw _session.Malformed(method);
        Outcome<GiState, GiControlError> outcome =
            _session.InBand<GiState, GiControlError>(result, method, Codec.DecodeGiState, Codec.DecodeGiControlError);
        return outcome.IsOk ? new GiStateResult(outcome.Value, null) : new GiStateResult(null, outcome.Error);
    }
}
