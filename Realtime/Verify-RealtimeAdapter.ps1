param()

$ErrorActionPreference = 'Stop'
$probeRoot = Join-Path ([IO.Path]::GetTempPath()) ('darkhoney-realtime-probe-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($probeRoot) | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$sourceRoot = [Security.SecurityElement]::Escape($PSScriptRoot)
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><Compile Include="$sourceRoot\RealtimeModels.cs" Link="RealtimeModels.cs" /><Compile Include="$sourceRoot\OpenAiRealtimeSession.cs" Link="OpenAiRealtimeSession.cs" /></ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Probe.csproj'), $project, $utf8)
$program = @'
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Realtime;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var ct = timeout.Token;
var freePort = new TcpListener(IPAddress.Loopback, 0);
freePort.Start();
var port = ((IPEndPoint)freePort.LocalEndpoint).Port;
freePort.Stop();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Start();
var audioReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var vadReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var errorReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var doneReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var outputCount = 0;
var clearCount = 0;

var fake = Task.Run(async () =>
{
    var context = await listener.GetContextAsync().WaitAsync(ct);
    Check(context.Request.Url?.Query.Contains("model=local-test-model", StringComparison.Ordinal) == true, "model injection");
    Check(context.Request.Headers["Authorization"] == "Bearer local-probe-dummy-key", "in-memory authorization");
    using var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
    using var update = await Receive(socket);
    Check(update.RootElement.GetProperty("type").GetString() == "session.update", "session update");
    var session = update.RootElement.GetProperty("session");
    Check(session.GetProperty("type").GetString() == "realtime", "GA realtime session");
    Check(session.GetProperty("model").GetString() == "local-test-model", "configured model");
    foreach (var direction in new[] { "input", "output" })
    {
        var format = session.GetProperty("audio").GetProperty(direction).GetProperty("format");
        Check(format.GetProperty("type").GetString() == "audio/pcm" && format.GetProperty("rate").GetInt32() == 24000, "PCM 24 kHz");
    }
    await Send(socket, new { type = "session.updated", session = session.Clone() });
    foreach (var expected in new[] { "input_audio_buffer.append", "input_audio_buffer.commit", "input_audio_buffer.clear", "response.create" })
    {
        using var next = await Receive(socket);
        Check(next.RootElement.GetProperty("type").GetString() == expected, expected);
        if (expected == "input_audio_buffer.append")
        {
            Check(Convert.FromBase64String(next.RootElement.GetProperty("audio").GetString()!).Length == 4800, "input base64 samples");
        }
    }
    await Send(socket, new { type = "response.created", response = new { id = "resp_test" } });
    await Send(socket, new { type = "response.output_audio.delta", response_id = "resp_test", item_id = "item_test", content_index = 0, delta = Convert.ToBase64String(new byte[2400]) });
    using var cancel = await Receive(socket);
    Check(cancel.RootElement.GetProperty("type").GetString() == "response.cancel", "response cancel");
    using var truncate = await Receive(socket);
    Check(truncate.RootElement.GetProperty("type").GetString() == "conversation.item.truncate", "truncate type");
    Check(truncate.RootElement.GetProperty("item_id").GetString() == "item_test", "truncate item");
    Check(truncate.RootElement.GetProperty("audio_end_ms").GetInt32() == 25, "actual playback duration");
    await Send(socket, new { type = "response.output_audio.delta", response_id = "resp_test", item_id = "item_test", content_index = 0, delta = Convert.ToBase64String(new byte[2400]) });
    await Send(socket, new { type = "input_audio_buffer.speech_started", item_id = "input_test", audio_start_ms = 100 });
    await Send(socket, new { type = "error", error = new { code = "response_cancel_not_active", message = "private-message-do-not-expose" } });
    await Send(socket, new { type = "response.done", response = new { id = "resp_test", status = "cancelled" } });
    await doneReceived.Task.WaitAsync(ct);
    await Task.Delay(50, ct);
}, ct);

await using (var adapter = new OpenAiRealtimeSession(new RealtimeSessionOptions
{
    Endpoint = new Uri($"http://127.0.0.1:{port}/v1/realtime"),
    Model = "local-test-model",
    Vad = new ServerVadOptions { InterruptResponse = false }
}))
{
    adapter.OutputAudio += delta =>
    {
        Check(delta.ItemId == "item_test" && delta.ContentIndex == 0 && delta.ResponseId == "resp_test" && delta.Audio.Length == 2400, "audio metadata");
        Interlocked.Increment(ref outputCount);
        audioReceived.TrySetResult();
    };
    adapter.InputSpeechStarted += speech => { Check(speech.ItemId == "input_test", "VAD metadata"); vadReceived.TrySetResult(); };
    adapter.PlaybackClearRequested += () => Interlocked.Increment(ref clearCount);
    adapter.Error += error =>
    {
        Check(!error.Message.Contains("private-message", StringComparison.Ordinal) && !error.IsFatal, "redacted nonfatal provider error");
        errorReceived.TrySetResult();
    };
    adapter.ResponseFinished += _ => doneReceived.TrySetResult();
    await adapter.ConnectAsync("local-probe-dummy-key", ct);
    Check(adapter.State == RealtimeConnectionState.Ready, "ready after session.updated");
    await adapter.AppendAudioAsync(new byte[4800], ct);
    await adapter.CommitInputAsync(ct);
    await adapter.ClearInputAsync(ct);
    await adapter.RequestResponseAsync(ct);
    await audioReceived.Task.WaitAsync(ct);
    await adapter.InterruptAsync(new RealtimePlaybackPosition("item_test", 0, 25), ct);
    await vadReceived.Task.WaitAsync(ct);
    await errorReceived.Task.WaitAsync(ct);
    await doneReceived.Task.WaitAsync(ct);
    Check(outputCount == 1, "late cancelled audio discarded");
    Check(clearCount >= 1, "local queue cleared");
    Check(adapter.State == RealtimeConnectionState.Ready, "cancel race does not close session");
    await fake.WaitAsync(ct);
}
listener.Stop();
try
{
    _ = new OpenAiRealtimeSession(new RealtimeSessionOptions { Endpoint = new Uri("ws://192.0.2.1/realtime"), Model = "local-test-model" });
    throw new InvalidOperationException("insecure remote endpoint accepted");
}
catch (ArgumentException) { }
Console.WriteLine("PASS: local Realtime GA configuration, PCM24k, append/commit/clear/create, output metadata, interruption/truncation, VAD, error redaction, late audio discard, endpoint validation.");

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
'@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Program.cs'), $program, $utf8)
dotnet run --project (Join-Path $probeRoot 'Probe.csproj') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Realtime local probe failed.' }
