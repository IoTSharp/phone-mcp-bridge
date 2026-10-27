param()

$ErrorActionPreference = 'Stop'
$probeRoot = Join-Path ([IO.Path]::GetTempPath()) ('darkhoney-voice-probe-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($probeRoot) | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$bridgeRoot = [Security.SecurityElement]::Escape([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')))
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows10.0.22621.0</TargetFramework><UseWindowsForms>true</UseWindowsForms><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <Compile Include="$bridgeRoot\Realtime\RealtimeModels.cs" Link="RealtimeModels.cs" />
    <Compile Include="$bridgeRoot\Realtime\OpenAiRealtimeSession.cs" Link="OpenAiRealtimeSession.cs" />
    <Compile Include="$bridgeRoot\Audio\*.cs" LinkBase="Audio" />
    <Compile Include="$bridgeRoot\Voice\PhoneConversationCoordinator.cs" Link="PhoneConversationCoordinator.cs" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Probe.csproj'), $project, $utf8)
$program = @'
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Audio;
using DarkHoney.PhoneMcpBridge.Realtime;
using DarkHoney.PhoneMcpBridge.Voice;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var ct = timeout.Token;
var checks = new List<string>();

// Invalid configuration must release a route that was already started.
var invalidAudio = new ProbeAudio();
await using (var invalid = new PhoneConversationCoordinator(invalidAudio, (_, _) => true))
{
    try
    {
        await invalid.StartAsync("operation", "transport", new RealtimeSessionOptions
        {
            Endpoint = new Uri("ws://192.0.2.1/realtime"), Model = "local-test-model"
        }, "local-probe-dummy-key", ct);
    }
    catch (ArgumentException) { }
    Check(invalidAudio.StopCount > 0, "invalid configuration releases started phone route");
    checks.Add("configuration failure cleanup");
}

var freePort = new TcpListener(IPAddress.Loopback, 0);
freePort.Start();
var port = ((IPEndPoint)freePort.LocalEndpoint).Port;
freePort.Stop();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sendFirstSpeech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var speechSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sendOutput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var outputQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var interruptionSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var probeComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var audio = new ProbeAudio();
audio.OnEnqueued = () => outputQueued.TrySetResult();

var fake = Task.Run(async () =>
{
    var context = await listener.GetContextAsync().WaitAsync(ct);
    using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
    using var update = await Receive(socket);
    var session = update.RootElement.GetProperty("session").Clone();
    await Send(socket, new { type = "session.updated", session });
    configured.TrySetResult();
    await sendFirstSpeech.Task.WaitAsync(ct);
    await Send(socket, new { type = "input_audio_buffer.speech_started", item_id = "first_utterance", audio_start_ms = 0 });
    speechSent.TrySetResult();
    await sendOutput.Task.WaitAsync(ct);
    await Send(socket, new { type = "response.created", response = new { id = "response_one" } });
    await Send(socket, new { type = "response.output_audio.delta", response_id = "response_one", item_id = "assistant_one", content_index = 0, delta = Convert.ToBase64String(new byte[2400]) });
    await outputQueued.Task.WaitAsync(ct);
    await Send(socket, new { type = "input_audio_buffer.speech_started", item_id = "barge_in", audio_start_ms = 300 });
    // A real generated frame can already be in flight when cancellation is processed.
    await Send(socket, new { type = "response.output_audio.delta", response_id = "response_one", item_id = "assistant_one", content_index = 0, delta = Convert.ToBase64String(new byte[2400]) });
    var gotCancel = false;
    var gotTruncate = false;
    while (!gotCancel || !gotTruncate)
    {
        using var next = await Receive(socket);
        var type = next.RootElement.GetProperty("type").GetString();
        if (type == "response.cancel") gotCancel = true;
        if (type == "conversation.item.truncate")
        {
            gotTruncate = true;
            Check(next.RootElement.GetProperty("audio_end_ms").GetInt32() == 25, "verified rendered duration forwarded");
        }
    }
    await Send(socket, new { type = "error", error = new { code = "response_cancel_not_active", message = "private-provider-details" } });
    await Send(socket, new { type = "response.done", response = new { id = "response_one", status = "cancelled" } });
    interruptionSent.TrySetResult();
    await probeComplete.Task.WaitAsync(ct);
}, ct);

await using (var coordinator = new PhoneConversationCoordinator(audio, (_, _) => true))
{
    var started = await coordinator.StartAsync("operation", "transport", new RealtimeSessionOptions
    {
        Endpoint = new Uri($"http://127.0.0.1:{port}/realtime"), Model = "local-test-model"
    }, "local-probe-dummy-key", ct);
    Check(started.State == "active", "coordinator becomes active");
    await configured.Task.WaitAsync(ct);
    sendFirstSpeech.TrySetResult();
    await speechSent.Task.WaitAsync(ct);
    await Task.Delay(100, ct);
    Check(coordinator.GetStatus().State == "active", "first caller utterance without assistant audio stays active");
    checks.Add("first utterance without playback");
    var clearsBeforeBargeIn = Volatile.Read(ref audio.ClearCount);
    sendOutput.TrySetResult();
    await interruptionSent.Task.WaitAsync(ct);
    await Task.Delay(100, ct);
    Check(coordinator.GetStatus().State == "active", "already-cancelled provider race stays active");
    Check(audio.PendingCount == 0, "barge-in clears queued assistant audio");
    Check(Volatile.Read(ref audio.ClearCount) - clearsBeforeBargeIn == 1, "barge-in clears exactly one active playback queue");
    checks.Add("VAD barge-in / queue clear / actual truncation / benign cancel race");
    probeComplete.TrySetResult();
    await fake.WaitAsync(ct);
    await coordinator.StopAsync(ct);
    Check(audio.StopCount > 0, "hangup cleanup stops audio");
}
listener.Stop();
Console.WriteLine("PASS: " + string.Join("; ", checks) + ". No real API, microphone or phone audio used.");

async Task Send(WebSocket socket, object payload)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
    await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct);
}

async Task<JsonDocument> Receive(WebSocket socket)
{
    var buffer = new byte[16384];
    using var message = new MemoryStream();
    ValueWebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
        Check(result.MessageType == WebSocketMessageType.Text, "text frame");
        message.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);
    return JsonDocument.Parse(message.ToArray());
}

static void Check(bool condition, string check)
{
    if (!condition) throw new InvalidOperationException($"Probe failed: {check}");
}

sealed class ProbeAudio : IPhoneCallAudio
{
    private bool _started;
    private string? _transport;
    private bool _hasOutput;
    public int StopCount;
    public int ClearCount;
    public int PendingCount;
    public Action? OnEnqueued;
    public event EventHandler<CallerPcm24kFrame>? CallerPcm24kReceived { add { } remove { } }
    public PhoneCallAudioStatus GetStatus() => new(DateTimeOffset.UtcNow, _started ? "active" : "idle", "local-probe", _started, _started, _started, _transport, PhoneCallAudioFormat.Pcm24kMono16, null, "Synthetic local probe audio route.");
    public Task<PhoneCallAudioStatus> StartAsync(string transportKey, CancellationToken cancellationToken = default)
    { _started = true; _transport = transportKey; return Task.FromResult(GetStatus()); }
    public Task StopAsync(CancellationToken cancellationToken = default)
    { _started = false; Interlocked.Increment(ref StopCount); return Task.CompletedTask; }
    public ValueTask EnqueueAiAudioAsync(string itemId, int contentIndex, ReadOnlyMemory<byte> pcm24k, CancellationToken cancellationToken = default)
    { _hasOutput = true; Interlocked.Increment(ref PendingCount); OnEnqueued?.Invoke(); return ValueTask.CompletedTask; }
    public Task<AudioPlaybackClearResult> ClearPlaybackAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref ClearCount);
        Interlocked.Exchange(ref PendingCount, 0);
        return Task.FromResult(_hasOutput
            ? new AudioPlaybackClearResult("cleared", true, "assistant_one", 0, 25, true, null)
            : new AudioPlaybackClearResult("empty", true, null, null, null, false, null));
    }
}
'@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Program.cs'), $program, $utf8)
dotnet run --project (Join-Path $probeRoot 'Probe.csproj') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Conversation coordinator local probe failed.' }
