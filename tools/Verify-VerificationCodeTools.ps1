$ErrorActionPreference = 'Stop'
$bridgeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testRoot = Join-Path (Split-Path -Parent $bridgeRoot) ('output\private\phone-mcp\verification-tool-tests\' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$escapedRoot = [Security.SecurityElement]::Escape($bridgeRoot)
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <Compile Include="$escapedRoot\Http\VerificationCodeTools.cs" Link="VerificationCodeTools.cs" />
    <Compile Include="$escapedRoot\Security\SensitiveReadAuthorizationStore.cs" Link="SensitiveReadAuthorizationStore.cs" />
    <Compile Include="$escapedRoot\Bluetooth\VerificationCodeExtractor.cs" Link="VerificationCodeExtractor.cs" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $testRoot 'Test.csproj'), $project, $utf8)
$program = @'
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Bluetooth;
using DarkHoney.PhoneMcpBridge.Http;

const string handle = "0000000000001234";
var pairing = new BluetoothPairingService();
var server = new McpHttpServer(pairing);
var checks = 0;
var preview = Payload(await server.Call("prepare_verification_code_read", new { messageHandle = handle }));
Check(pairing.Reads == 0 && !preview.GetProperty("bodyRead").GetBoolean(), "preview never reads body");
Check(!preview.TryGetProperty("body", out _) && !preview.TryGetProperty("code", out _) && preview.GetProperty("expiresInSeconds").GetInt32() == 60, "preview is metadata only");
var wrong = await server.Call("read_verification_code", Args(preview, phoneKey: new string('B', 64)));
Check(wrong.TryGetProperty("error", out _) && pairing.Reads == 0, "wrong phone refused before read");
var read = Payload(await server.Call("read_verification_code", Args(preview)));
Check(read.GetProperty("state").GetString() == "found" && read.GetProperty("code").GetString() == "654321" && pairing.Reads == 1, "authorized exact message read once");
Check(!read.GetProperty("validityVerified").GetBoolean() && !read.GetProperty("resultCached").GetBoolean() && read.GetProperty("bodySuppressed").GetBoolean(), "response does not claim validity or cache result");
Check(!read.GetRawText().Contains("private-message-sentinel") && !read.TryGetProperty("body", out _) && !read.GetProperty("autoFillOrForward").GetBoolean(), "body stays suppressed");
var replay = await server.Call("read_verification_code", Args(preview));
Check(replay.TryGetProperty("error", out _) && pairing.Reads == 1 && !replay.GetRawText().Contains("654321"), "replay does not read or return cached code");

var next = Payload(await server.Call("prepare_verification_code_read", new { messageHandle = handle }));
var wrongHandle = await server.Call("read_verification_code", Args(next, changedHandle: "0000000000009999"));
Check(wrongHandle.TryGetProperty("error", out _) && pairing.Reads == 1, "wrong handle cannot consume correct grant");
pairing.Unavailable = true;
var unavailable = Payload(await server.Call("read_verification_code", Args(next)));
Check(unavailable.GetProperty("state").GetString() == "not_read" && unavailable.GetProperty("authorizationConsumed").GetBoolean(), "device changed gives no code");
var unavailableReplay = await server.Call("read_verification_code", Args(next));
Check(unavailableReplay.TryGetProperty("error", out _) && pairing.Reads == 2, "failed read authorization cannot retry");
pairing.Unavailable = false;
pairing.Body = "验证码: 111111 或 222222。private-message-sentinel";
var ambiguousPreview = Payload(await server.Call("prepare_verification_code_read", new { messageHandle = handle }));
var ambiguous = Payload(await server.Call("read_verification_code", Args(ambiguousPreview)));
Check(ambiguous.GetProperty("state").GetString() == "ambiguous" && ambiguous.GetProperty("code").ValueKind == JsonValueKind.Null, "ambiguous codes refused");
pairing.Body = "验证码: 654321。private-message-sentinel";
var parallelPreview = Payload(await server.Call("prepare_verification_code_read", new { messageHandle = handle }));
var beforeReads = pairing.Reads;
var parallel = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => server.Call("read_verification_code", Args(parallelPreview))));
Check(parallel.Count(result => !result.TryGetProperty("error", out _)) == 1 && pairing.Reads == beforeReads + 1, "concurrent requests share no authorization");
var invalid = await server.Call("prepare_verification_code_read", new { messageHandle = "not-a-handle" });
Check(invalid.TryGetProperty("error", out _), "invalid handle rejected");
Console.WriteLine($"PASS: {checks} production verification-code handler checks using synthetic messages only; no phone accessed.");

object Args(JsonElement p, string? phoneKey = null, string? changedHandle = null) => new
{
    messageHandle = changedHandle ?? p.GetProperty("messageHandle").GetString(),
    phoneKey = phoneKey ?? p.GetProperty("phoneKey").GetString(),
    metadataFingerprint = p.GetProperty("metadataFingerprint").GetString(),
    confirmationToken = p.GetProperty("confirmationToken").GetString()
};
JsonElement Payload(JsonElement rpc) => JsonDocument.Parse(rpc.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement.Clone();
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); checks++; }
'@
[IO.File]::WriteAllText((Join-Path $testRoot 'Program.cs'), $program, $utf8)
$stubs = @'
using System.Text.Json;

namespace DarkHoney.PhoneMcpBridge.Bluetooth
{
    internal sealed record MapMessageSummary(string Handle, string? SenderAddressSuffix, string? Timestamp);
    internal sealed record MapMessageReadPreview(bool Succeeded, string? PhoneKey, MapMessageSummary? Message, string? MetadataFingerprint, string? ErrorCode);
    internal sealed record MapMessageBodyResult(string State, bool Succeeded, string? Body, MapMessageSummary? Message, string? ErrorCode);
    internal sealed class BluetoothPairingService
    {
        private int _reads;
        public int Reads => _reads;
        public bool Unavailable { get; set; }
        public string Body { get; set; } = "验证码: 654321。private-message-sentinel";
        public Task<MapMessageReadPreview> PrepareMessageReadAsync(string handle, CancellationToken cancellationToken) => Task.FromResult(new MapMessageReadPreview(true, new string('a', 64), new(handle, "…0000", "20261027T031500"), new string('c', 64), null));
        public Task<MapMessageBodyResult> ReadAuthorizedMessageAsync(string phoneKey, string handle, string fingerprint, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult(Unavailable ? new MapMessageBodyResult("not_read", false, null, null, "target_changed") : new MapMessageBodyResult("read", true, Body, new(handle, "…0000", "20261027T031500"), null));
        }
    }
}

namespace DarkHoney.PhoneMcpBridge.Http
{
    internal sealed partial class McpHttpServer
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        private readonly Bluetooth.BluetoothPairingService _pairing;
        public McpHttpServer(Bluetooth.BluetoothPairingService pairing) => _pairing = pairing;
        public async Task<JsonElement> Call(string name, object args)
        {
            var result = await HandleVerificationCodeAsync(JsonSerializer.SerializeToElement(1), name, JsonSerializer.SerializeToElement(args), CancellationToken.None);
            return JsonSerializer.SerializeToElement(result, JsonOptions);
        }
        private static string RequiredString(JsonElement arguments, string property)
        {
            if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) throw new ArgumentException("missing_argument");
            return value.GetString()!;
        }
        private static object ToolResult(object payload, bool isError = false) => new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, JsonOptions) } }, isError };
        private static object JsonRpcResult(JsonElement id, object result) => new { jsonrpc = "2.0", id, result };
        private static object JsonRpcError(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    }
}
'@
[IO.File]::WriteAllText((Join-Path $testRoot 'Stubs.cs'), $stubs, $utf8)
& dotnet run --project (Join-Path $testRoot 'Test.csproj') --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Verification-code tool handler checks failed.' }
