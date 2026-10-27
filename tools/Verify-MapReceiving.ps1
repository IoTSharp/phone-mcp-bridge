[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$mapRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$mapTestRoot = Join-Path (Join-Path $mapRoot '..\output\private\phone-mcp\map-receiving-tests') ([Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($mapTestRoot) | Out-Null
$mapUtf8 = [Text.UTF8Encoding]::new($false)
$mapEscapedRoot = [Security.SecurityElement]::Escape($mapRoot)
$mapProject = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows10.0.22621.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup>
    <Compile Include="$mapEscapedRoot\Bluetooth\BluetoothDeviceInfo.cs" Link="BluetoothDeviceInfo.cs" />
    <Compile Include="$mapEscapedRoot\Bluetooth\MapClient.cs" Link="MapClient.cs" />
    <Compile Include="$mapEscapedRoot\Bluetooth\MapReceiving.cs" Link="MapReceiving.cs" />
    <Compile Include="$mapEscapedRoot\Bluetooth\BMessageParser.cs" Link="BMessageParser.cs" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $mapTestRoot 'Probe.csproj'), $mapProject, $mapUtf8)
$mapProgram = @'
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Bluetooth;

var cases = 0;
const string handle = "00000000000000AF";
var message = new MapMessageSummary(handle, "…0001", "Example", "20261027T030000", "SMS_GSM", false);
var fingerprint = MapClient.MetadataFingerprint(message);
var service = new BluetoothServiceInfo("MAP", "Fake", "fake", "never-opened", true, true);

Check(fingerprint.Length == 64 && fingerprint == MapClient.MetadataFingerprint(message), "stable fingerprint");
Check(fingerprint != MapClient.MetadataFingerprint(message with { Timestamp = "20261027T030001" }), "timestamp fingerprint");
Check(fingerprint != MapClient.MetadataFingerprint(message with { IsRead = true }), "read state fingerprint");
Check(MapClient.MetadataFingerprint(message with { SenderName = "a|b", SenderAddressSuffix = "c" }) !=
      MapClient.MetadataFingerprint(message with { SenderName = "a", SenderAddressSuffix = "b|c" }), "length-prefixed fingerprint");
var raw1 = MapClient.ParseTestListing("<MAP-msg-listing><msg handle=\"00000000000000AF\" sender_addressing=\"18000000001\" sender_name=\"Example\" datetime=\"20261027T030000\" type=\"SMS_GSM\" read=\"no\"/></MAP-msg-listing>")[0];
var raw2 = MapClient.ParseTestListing("<MAP-msg-listing><msg handle=\"00000000000000AF\" sender_addressing=\"19000000001\" sender_name=\"Example\" datetime=\"20261027T030000\" type=\"SMS_GSM\" read=\"no\"/></MAP-msg-listing>")[0];
Check(raw1.SenderAddressSuffix == raw2.SenderAddressSuffix && MapClient.MetadataFingerprint(raw1) != MapClient.MetadataFingerprint(raw2), "unmasked source identity prevents suffix collisions");
Check(!JsonSerializer.Serialize(raw1).Contains("SourceIdentityFingerprint", StringComparison.Ordinal), "private identity not serialized");

var normal = BMessageParser.ParseSms(Message("验证码是123456。"));
Check(normal.Succeeded && normal.Body == "验证码是123456。", "UTF-8 SMS bytes and LENGTH");
Check(BMessageParser.ParseSms(Message(string.Empty)).Succeeded, "empty UTF-8 SMS");
Check(BMessageParser.ParseSms(Message("line one\r\nline two")).Body == "line one\r\nline two", "multiline text");
Check(BMessageParser.ParseSms(Message("/END:MSG\r\n//END:MSG text")).Body == "END:MSG\r\n/END:MSG text", "exact one-slash unescape");
Check(BMessageParser.ParseSms(Message("Example", type: "SMS_CDMA")).Succeeded, "UTF-8 CDMA SMS");
foreach (var mutate in new Func<byte[], byte[]>[] {
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("LENGTH:", "LENGTH:9")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("CHARSET:UTF-8", "ENCODING:8BIT\r\nCHARSET:UTF-8")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("CHARSET:UTF-8", "ENCODING:G-7BIT")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("TYPE:SMS_GSM", "TYPE:MMS")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("TYPE:SMS_GSM", "TYPE:EMAIL")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("CHARSET:UTF-8", "CHARSET:ISO-8859-1")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("BEGIN:BBODY", "BEGIN:BENV\r\nBEGIN:BBODY")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("CHARSET:UTF-8", "PARTID:1\r\nCHARSET:UTF-8")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("telecom/msg/inbox", "telecom/msg/sent")),
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n")),
    bytes => [..bytes, 0],
    bytes => bytes[..^2],
    bytes => [0xff, ..bytes],
    bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("N:Example", "PHOTO:binary")),
}) {
    var rejected = BMessageParser.ParseSms(mutate(Message("test only")));
    Check(!rejected.Succeeded && rejected.Body is null, "malformed/non-SMS/attachment rejected");
}
Check(!BMessageParser.ParseSms(Message("first\r\nEND:MSG\r\nsecond")).Succeeded, "unescaped delimiter rejected");
Check(!BMessageParser.ParseSms(Message("first\r\nBEGIN:MSG\r\nsecond")).Succeeded, "nested MSG rejected");
Check(!BMessageParser.ParseSms(new byte[65537]).Succeeded, "whole bMessage bound");

var request = MapClient.BuildMessageBodyGetRequest(0x12345678, handle.ToLowerInvariant());
var headers = Headers(request);
Check(request[0] == 0x83 && BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(1, 2)) == request.Length, "GET-final opcode and packet length");
Check(Encoding.ASCII.GetString(headers[0x42]) == "x-bt/message\0", "GetMessage Type");
Check(Encoding.BigEndianUnicode.GetString(headers[0x01]) == handle + "\0", "16-digit Unicode handle");
Check(headers[0x4c].SequenceEqual(new byte[] { 0x0a, 1, 0, 0x14, 1, 1 }), "Attachment OFF and Charset UTF-8 only");
Check(BinaryPrimitives.ReadUInt32BigEndian(headers[0xcb]) == 0x12345678, "bound session connection ID");
Check(!headers.ContainsKey(0x48) && !headers.ContainsKey(0x49), "read request has no outgoing body");
foreach (var invalid in new[] { "AF", "00000000000000AG", "../inbox/secret", "00000000000000AF\0" }) {
    try { MapClient.BuildMessageBodyGetRequest(null, invalid); throw new Exception("invalid handle accepted"); }
    catch (MapBodyProtocolException) { cases++; }
}

var exchanges = 0;
var collected = await MapClient.CollectMessageGetAsync([1], [2], (sent, _) => {
    exchanges++;
    Check(sent.SequenceEqual(new byte[] { exchanges == 1 ? (byte)1 : (byte)2 }), "first request versus continuation");
    return Task.FromResult(exchanges == 1 ? new MapBodyChunk(0x90, [4, 5], false) : new MapBodyChunk(0xa0, [6], true));
}, CancellationToken.None);
Check(collected.SequenceEqual(new byte[] { 4, 5, 6 }), "bounded OBEX continuation bytes");
await RejectCollection(new MapBodyChunk(0xc3, [], false), "message_get_rejected");
await RejectCollection(new MapBodyChunk(0xa0, [], false), "message_get_invalid_framing");
await RejectCollection(new MapBodyChunk(0x90, [], true), "message_get_invalid_framing");
await RejectCollection(new MapBodyChunk(0xa0, [], true, false), "message_get_invalid_framing");
await RejectCollection(new MapBodyChunk(0xa0, new byte[65537], true), "message_get_too_large");
var continued = 0;
try {
    await MapClient.CollectMessageGetAsync([], [], (_, _) => { continued++; return Task.FromResult(new MapBodyChunk(0x90, [], false)); }, CancellationToken.None);
    throw new Exception("continuation bound missing");
} catch (MapBodyProtocolException ex) { Check(ex.Code == "message_get_continuation_limit" && continued == MapClient.MaximumGetResponses, "empty continuation bound"); }
var max = await MapClient.CollectMessageGetAsync([], [], (_, _) => Task.FromResult(new MapBodyChunk(0xa0, new byte[65536], true)), CancellationToken.None);
Check(max.Length == 65536, "64KiB exact bound");
var split = 0;
try {
    await MapClient.CollectMessageGetAsync([], [], (_, _) => Task.FromResult(++split == 1 ? new MapBodyChunk(0x90, new byte[65536], false) : new MapBodyChunk(0xa0, [0], true)), CancellationToken.None);
    throw new Exception("total bound missing");
} catch (MapBodyProtocolException ex) { Check(ex.Code == "message_get_too_large", "aggregate body bound"); }

var goodFactory = new FakeFactory(message);
var good = await new MapClient(goodFactory).ReadMessageBodyAsync(service, handle, fingerprint, CancellationToken.None);
Check(good.Succeeded && good.Body == "fake body" && good.Message == message && goodFactory.Session.Reads == 1 && goodFactory.Session.Lists == 2 && goodFactory.Session.Disposed, "same-session before/body/after read");
var staleFactory = new FakeFactory(message);
var stale = await new MapClient(staleFactory).ReadMessageBodyAsync(service, handle, new string('0',64), CancellationToken.None);
Check(!stale.Succeeded && stale.Body is null && staleFactory.Session.Reads == 0, "stale preview never reads body");
var invalidFactory = new FakeFactory(message);
Check((await new MapClient(invalidFactory).ReadMessageBodyAsync(service, "AF", fingerprint, CancellationToken.None)).ErrorCode == "invalid_message_handle" && invalidFactory.Opens == 0, "invalid handle never opens");
Check((await new MapClient(invalidFactory).ReadMessageBodyAsync(service, handle, "bad", CancellationToken.None)).ErrorCode == "invalid_metadata_fingerprint" && invalidFactory.Opens == 0, "invalid fingerprint never opens");
Check((await new MapClient(invalidFactory).ReadMessageBodyAsync(service with { Profile = "PBAP" }, handle, fingerprint, CancellationToken.None)).ErrorCode == "invalid_map_service" && invalidFactory.Opens == 0, "wrong service never opens");
var changedFactory = new FakeFactory(message) { ChangeAfterRead = true };
var changed = await new MapClient(changedFactory).ReadMessageBodyAsync(service, handle, fingerprint, CancellationToken.None);
Check(!changed.Succeeded && changed.Body is null && changed.ErrorCode == "message_metadata_changed_after_read", "changed post-read metadata withholds body");
var duplicateFactory = new FakeFactory(message) { Duplicate = true };
var duplicate = await new MapClient(duplicateFactory).ReadMessageBodyAsync(service, handle, fingerprint, CancellationToken.None);
Check(!duplicate.Succeeded && duplicateFactory.Session.Reads == 0, "ambiguous inbox handle refused");
var failingFactory = new FakeFactory(message) { ThrowBody = true };
var failing = await new MapClient(failingFactory).ReadMessageBodyAsync(service, handle, fingerprint, CancellationToken.None);
Check(!failing.Succeeded && failing.Body is null && !JsonSerializer.Serialize(failing).Contains("secret body"), "raw exception/body never exposed");
var wrongTypeFactory = new FakeFactory(message with { Type = "EMAIL" });
Check(!(await new MapClient(wrongTypeFactory).ReadMessageBodyAsync(service, handle, MapClient.MetadataFingerprint(wrongTypeFactory.Session.Message), CancellationToken.None)).Succeeded && wrongTypeFactory.Session.Reads == 0, "non-SMS metadata refused before get");
var mismatchFactory = new FakeFactory(message) { Payload = Message("fake", isRead: true) };
Check((await new MapClient(mismatchFactory).ReadMessageBodyAsync(service, handle, fingerprint, CancellationToken.None)).ErrorCode == "bmessage_metadata_mismatch", "body status must match listing");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
var cancelledFactory = new FakeFactory(message);
Check((await new MapClient(cancelledFactory).ReadMessageBodyAsync(service, handle, fingerprint, cancelled.Token)).ErrorCode == "cancelled" && cancelledFactory.Opens == 0, "cancelled request never opens");
using var midReadCancellation = new CancellationTokenSource();
var midReadFactory = new FakeFactory(message) { CancelBody = midReadCancellation.Cancel };
var midRead = await new MapClient(midReadFactory).ReadMessageBodyAsync(service, handle, fingerprint, midReadCancellation.Token);
Check(!midRead.Succeeded && midRead.Body is null && midRead.ErrorCode == "cancelled" && midReadFactory.Session.Disposed && midReadFactory.Session.Payload.All(value => value == 0), "mid-read cancellation clears byte buffer and returns no body");
Console.WriteLine($"PASS: {cases} synthetic MAP receiving checks; no Bluetooth session, phone operation, real SMS or verification code access.");

void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); cases++; }
async Task RejectCollection(MapBodyChunk chunk, string code) {
    try { await MapClient.CollectMessageGetAsync([], [], (_, _) => Task.FromResult(chunk), CancellationToken.None); throw new Exception("invalid collection accepted"); }
    catch (MapBodyProtocolException ex) { Check(ex.Code == code, "bounded GET rejects invalid response"); }
}
static byte[] Message(string text, string type = "SMS_GSM", bool isRead = false) {
    var content = "BEGIN:MSG\r\n" + text + "\r\nEND:MSG\r\n";
    return Encoding.UTF8.GetBytes("BEGIN:BMSG\r\nVERSION:1.0\r\nSTATUS:" + (isRead ? "READ" : "UNREAD") + "\r\nTYPE:" + type +
        "\r\nFOLDER:telecom/msg/inbox\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nN:Example\r\nTEL:18000000001\r\nEND:VCARD\r\n" +
        "BEGIN:BENV\r\nBEGIN:BBODY\r\nCHARSET:UTF-8\r\nLENGTH:" + Encoding.UTF8.GetByteCount(content) + "\r\n" + content + "END:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n");
}
static Dictionary<byte, byte[]> Headers(byte[] packet) {
    var result = new Dictionary<byte, byte[]>();
    for (var index = 3; index < packet.Length;) {
        var id = packet[index++];
        if ((id & 0xc0) == 0xc0) { result.Add(id, packet.AsSpan(index,4).ToArray()); index += 4; }
        else { var length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(index,2)); index += 2; result.Add(id,packet.AsSpan(index,length-3).ToArray()); index += length-3; }
    }
    return result;
}

sealed class FakeFactory(MapMessageSummary message) : IMapMessageBodySessionFactory {
    public FakeSession Session { get; } = new(message);
    public int Opens;
    public bool ChangeAfterRead { init => Session.ChangeAfterRead = value; }
    public bool Duplicate { init => Session.Duplicate = value; }
    public bool ThrowBody { init => Session.ThrowBody = value; }
    public Action CancelBody { init => Session.CancelBody = value; }
    public byte[] Payload { init => Session.Payload = value; }
    public Task<IMapMessageBodySession> OpenAsync(BluetoothServiceInfo _, CancellationToken token) { token.ThrowIfCancellationRequested(); Opens++; return Task.FromResult<IMapMessageBodySession>(Session); }
}
sealed class FakeSession(MapMessageSummary message) : IMapMessageBodySession {
    public MapMessageSummary Message { get; } = message;
    public int Lists, Reads;
    public bool Disposed, ChangeAfterRead, Duplicate, ThrowBody;
    public Action? CancelBody;
    public byte[] Payload = ProgramMessage();
    public Task<IReadOnlyList<MapMessageSummary>> GetInboxAsync(CancellationToken token) {
        token.ThrowIfCancellationRequested(); Lists++;
        IReadOnlyList<MapMessageSummary> messages = Duplicate ? [Message, Message] : ChangeAfterRead && Lists > 1 ? [Message with { IsRead = !Message.IsRead }] : [Message];
        return Task.FromResult(messages);
    }
    public Task<byte[]> GetMessageAsync(string _, CancellationToken token) { token.ThrowIfCancellationRequested(); Reads++; if (ThrowBody) throw new InvalidDataException("secret body"); CancelBody?.Invoke(); return Task.FromResult(Payload); }
    public void Dispose() => Disposed = true;
    private static byte[] ProgramMessage() {
        const string content = "BEGIN:MSG\r\nfake body\r\nEND:MSG\r\n";
        return Encoding.UTF8.GetBytes("BEGIN:BMSG\r\nVERSION:1.0\r\nSTATUS:UNREAD\r\nTYPE:SMS_GSM\r\nFOLDER:telecom/msg/inbox\r\nBEGIN:BENV\r\nBEGIN:BBODY\r\nCHARSET:UTF-8\r\nLENGTH:" + Encoding.UTF8.GetByteCount(content) + "\r\n" + content + "END:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n");
    }
}

namespace DarkHoney.PhoneMcpBridge.Bluetooth {
    internal sealed partial class MapClient {
        internal static IReadOnlyList<MapMessageSummary> ParseTestListing(string xml) => ParseMessageListing(Encoding.UTF8.GetBytes(xml));
    }
}
'@
[IO.File]::WriteAllText((Join-Path $mapTestRoot 'Program.cs'), $mapProgram, $mapUtf8)
& dotnet run --project (Join-Path $mapTestRoot 'Probe.csproj') --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Synthetic MAP receiving checks failed.' }
