param([switch]$SkipMachineProbe)

$ErrorActionPreference = 'Stop'
$bridgeRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$header = [IO.File]::ReadAllText((Join-Path $bridgeRoot 'Driver\DarkHoneyScoContract.h'), [Text.Encoding]::UTF8)
foreach ($pattern in @(
    '#define\s+DHSCO_ABI_VERSION\s+1u',
    'IOCTL_DHSCO_GET_CAPABILITIES\s+CTL_CODE\(FILE_DEVICE_UNKNOWN,\s*0x800,\s*METHOD_BUFFERED,\s*FILE_READ_DATA\)',
    'IOCTL_DHSCO_GET_STATE\s+CTL_CODE\(FILE_DEVICE_UNKNOWN,\s*0x801,\s*METHOD_BUFFERED,\s*FILE_READ_DATA\)',
    'sizeof\(DHSCO_CAPABILITIES\)\s*==\s*40',
    'sizeof\(DHSCO_STATE\)\s*==\s*64'
)) {
    if (-not [Text.RegularExpressions.Regex]::IsMatch($header, $pattern)) {
        throw 'SCO driver V1 contract changed; review the probe before querying it.'
    }
}
$expectedDefines = @{
    DHSCO_FEATURE_QUERY_CAPABILITIES = '0x0000000000000001ull'
    DHSCO_FEATURE_QUERY_STATE = '0x0000000000000002ull'
    DHSCO_FEATURE_BIND_TARGET = '0x0000000000000004ull'
    DHSCO_FEATURE_SCO_SERVER = '0x0000000000000008ull'
    DHSCO_FEATURE_RECEIVE_AUDIO = '0x0000000000000010ull'
    DHSCO_FEATURE_TRANSMIT_AUDIO = '0x0000000000000020ull'
    DHSCO_SCO_SUPPORT_UNKNOWN = '0u'
    DHSCO_SCO_SUPPORT_NOT_SUPPORTED = '1u'
    DHSCO_SCO_SUPPORT_SUPPORTED = '2u'
    DHSCO_DEVICE_NOT_STARTED = '0u'
    DHSCO_DEVICE_READY = '1u'
    DHSCO_DEVICE_STOPPING = '2u'
    DHSCO_DEVICE_REMOVED = '3u'
    DHSCO_AUDIO_UNBOUND = '0u'
    DHSCO_AUDIO_BOUND = '1u'
    DHSCO_AUDIO_REGISTERED = '2u'
    DHSCO_AUDIO_OPENING = '3u'
    DHSCO_AUDIO_STREAMING = '4u'
    DHSCO_AUDIO_CLOSED = '5u'
    DHSCO_AUDIO_BLOCKED = '6u'
    DHSCO_AUDIO_ERROR = '7u'
    DHSCO_AUDIO_CHANNEL_READY = '8u'
}
foreach ($entry in $expectedDefines.GetEnumerator()) {
    $pattern = '#define\s+' + [regex]::Escape($entry.Key) + '\s+' + [regex]::Escape($entry.Value) + '(?=\s|$)'
    if (-not [regex]::IsMatch($header, $pattern)) { throw 'SCO driver feature or enum ABI changed; review the probe.' }
}
$probeRoot = Join-Path (Join-Path $bridgeRoot '..\output\private\phone-mcp\sco-contract-tests') ([Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($probeRoot) | Out-Null
$utf8 = [Text.UTF8Encoding]::new($false)
$escapedRoot = [Security.SecurityElement]::Escape($bridgeRoot)
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><Compile Include="$escapedRoot\Audio\ScoDriverModels.cs" Link="ScoDriverModels.cs"/><Compile Include="$escapedRoot\Audio\ScoDriverDiagnostics.cs" Link="ScoDriverDiagnostics.cs"/></ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Probe.csproj'), $project, $utf8)
$program = @'
using System.Buffers.Binary;
using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Audio;

var cases = 0;
Check(ScoDriverDiagnostics.DeviceInterfaceId == new Guid("0F629E50-1545-46F5-B907-DB19E7369808"), "interface GUID");
Check(ScoDriverDiagnostics.GetCapabilitiesIoctl == 0x226000 && ScoDriverDiagnostics.GetStateIoctl == 0x226004, "read-only IOCTL numbers");

var none = new FakeNative { Paths = [] };
var noneResult = await Probe(none);
Check(noneResult.State == "driver_interface_not_present" && none.Opens == 0, "missing interface does not claim the package is uninstalled");
var ambiguous = new FakeNative { Paths = ["private-path-a", "private-path-b"] };
Check((await Probe(ambiguous)).State == "driver_interface_ambiguous" && ambiguous.Opens == 0, "multiple drivers refused");

var normal = new FakeNative();
var valid = await Probe(normal);
Check(valid.State == "query_available" && valid.ProbeAvailable && normal.Calls.SequenceEqual(new[] { ScoDriverQueryKind.Capabilities, ScoDriverQueryKind.State }), "exactly two allowed queries");
Check(valid.Capabilities!.ImplementedFeatureNames.Contains("receive_audio") && !valid.Capabilities.EnabledFeatureNames.Contains("receive_audio"), "implemented features do not become enabled");
Check(normal.Disposed, "read-only query handle closed");

var full = new FakeNative();
Put64(full.Capabilities, 16, 63);
Put32(full.State, 12, 4);
var streaming = await Probe(full);
Check(streaming.DriverState!.AudioState == "streaming" && !streaming.VerifiedDuplex, "reported streaming never proves PCM duplex");

var connected = new FakeNative();
Put32(connected.State, 12, 8);
var channelReady = await Probe(connected);
Check(channelReady.DriverState!.AudioState == "channel_ready" && !channelReady.VerifiedDuplex,
    "channel ready is not verified duplex");

var disabled = new FakeNative();
Put64(disabled.Capabilities, 16, 0);
Check(!(await Probe(disabled)).ProbeAvailable, "disabled query flags do not become ready");

foreach (var mutate in new Action<FakeNative>[]
{
    n => n.Capabilities = n.Capabilities[..39],
    n => n.Capabilities = [..n.Capabilities, 0],
    n => n.CapabilitiesReturned = 39,
    n => Put32(n.Capabilities, 0, 39),
    n => Put32(n.Capabilities, 4, 2),
    n => Put32(n.Capabilities, 36, 1),
    n => Put64(n.Capabilities, 8, 64),
    n => Put64(n.Capabilities, 16, 64),
    n => { Put64(n.Capabilities, 8, 3); Put64(n.Capabilities, 16, 7); },
    n => Put32(n.Capabilities, 28, 3)
})
{
    var native = new FakeNative(); mutate(native);
    var result = await Probe(native);
    Check(result.State == "driver_contract_invalid" && native.Calls.Count == 1 && native.Disposed, "malformed capabilities refused before state query");
}
foreach (var mutate in new Action<FakeNative>[]
{
    n => n.State = n.State[..63],
    n => n.State = [..n.State, 0],
    n => n.StateReturned = 63,
    n => Put32(n.State, 0, 65),
    n => Put32(n.State, 4, 2),
    n => Put64(n.State, 56, 1),
    n => Put32(n.State, 8, 4),
    n => Put32(n.State, 12, 9),
    n => Put32(n.State, 48, 2)
})
{
    var native = new FakeNative(); mutate(native);
    var result = await Probe(native);
    Check(result.State == "driver_contract_invalid" && result.DriverState is null && native.Calls.Count == 2 && native.Disposed, "malformed state refused");
}

foreach (var error in new[] { "driver_ioctl_not_supported", "private-path-never-report" })
{
    var native = new FakeNative { QueryError = error };
    var result = await Probe(native);
    Check(result.State == "driver_query_failed" && !JsonSerializer.Serialize(result).Contains("private-path"), "fixed redacted IOCTL errors");
}
var busy = new FakeNative { OpenError = "driver_busy" };
Check((await Probe(busy)).State == "driver_busy" && busy.Calls.Count == 0, "existing owner is not disturbed");
var failing = new FakeNative { Throw = true };
Check((await Probe(failing)).ErrorCodes.SequenceEqual(new[] { "driver_probe_failed" }), "native exception details redacted");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    var native = new FakeNative();
    try { await new ScoDriverDiagnostics(native).GetStatusAsync(cancelled.Token); throw new InvalidOperationException("cancellation ignored"); }
    catch (OperationCanceledException) { Check(native.Opens == 0, "pre-cancelled probe performs no device access"); }
}
using (var blockedNative = new BlockingNative())
using (var runningCancellation = new CancellationTokenSource())
{
    var diagnostics = new ScoDriverDiagnostics(blockedNative);
    var running = diagnostics.GetStatusAsync(runningCancellation.Token);
    try
    {
        await blockedNative.FirstQueryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runningCancellation.Cancel();
        using var queuedCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var queued = diagnostics.GetStatusAsync(queuedCancellation.Token);
        try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("queued cancellation ignored"); }
        catch (OperationCanceledException) when (queuedCancellation.IsCancellationRequested) { }
        Check(blockedNative.Enumerations == 1 && blockedNative.Opens == 1 && blockedNative.QueryCalls == 1 &&
              blockedNative.MaxActiveHandles == 1 && blockedNative.DisposedHandles == 0 && !running.IsCompleted,
            "cancelled waiter starts no native access while the running query still drains");
        cases++;

        using var nextCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var next = diagnostics.GetStatusAsync(nextCancellation.Token);
        blockedNative.ReleaseFirstQuery.Set();
        try { await running.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("running cancellation ignored after drain"); }
        catch (OperationCanceledException) when (runningCancellation.IsCancellationRequested) { }
        var nextResult = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Check(nextResult.State == "query_available" && blockedNative.MaxActiveHandles == 1 &&
              blockedNative.Opens == 2 && blockedNative.DisposedHandles == 2 && blockedNative.QueryCalls == 3,
            "next probe starts only after the first query drains and closes its handle");
        cases++;
    }
    finally
    {
        blockedNative.ReleaseFirstQuery.Set();
        try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (runningCancellation.IsCancellationRequested) { }
    }
}
Console.WriteLine($"PASS: {cases} fake SCO contract cases, exact read-only query allowlist, malformed ABI/flags/enums/reserved fields, disabled capabilities, redaction, disposal, cancellation and serialized native-query draining.");
if (!args.Contains("--skip-machine"))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var actual = await new ScoDriverDiagnostics().GetStatusAsync(timeout.Token);
    Check(!actual.VerifiedDuplex && !actual.AudioReadOrWritten, "real read-only probe does not prove duplex");
    Console.WriteLine(JsonSerializer.Serialize(actual, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}

async Task<ScoDriverDiagnosticResult> Probe(FakeNative native)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var result = await new ScoDriverDiagnostics(native).GetStatusAsync(timeout.Token);
    Check(!result.VerifiedDuplex && !result.AudioReadOrWritten && !JsonSerializer.Serialize(result).Contains("private-path", StringComparison.Ordinal), "no audio or private path disclosure");
    cases++;
    return result;
}
static void Check(bool passed, string name) { if (!passed) throw new InvalidOperationException("SCO contract probe failed: " + name); }
static void Put32(byte[] b, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), value);
static void Put64(byte[] b, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(offset), value);

sealed class FakeNative : IScoDriverNativeAccess, IScoDriverQueryHandle
{
    public string[] Paths = ["private-path-never-report"];
    public byte[] Capabilities = MakeCapabilities();
    public byte[] State = MakeState();
    public int CapabilitiesReturned = 40, StateReturned = 64, Opens;
    public bool Disposed, Throw;
    public string? OpenError, QueryError;
    public List<ScoDriverQueryKind> Calls = [];
    public ScoDriverEnumeration Enumerate()
    {
        if (Throw) throw new InvalidOperationException("private-path-never-report");
        return new(Paths);
    }
    public ScoDriverOpenResult OpenReadOnly(string path)
    { Opens++; return OpenError is null ? new(this) : new(null, OpenError); }
    public ScoDriverQueryResult Query(ScoDriverQueryKind query, ReadOnlySpan<byte> request, int expectedOutputBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Length != 8 || BinaryPrimitives.ReadUInt32LittleEndian(request) != 8 || BinaryPrimitives.ReadUInt32LittleEndian(request[4..]) != 1)
            throw new InvalidOperationException("wrong request header");
        Calls.Add(query);
        if (QueryError is not null) return new(null, 0, QueryError);
        return query switch
        {
            ScoDriverQueryKind.Capabilities when expectedOutputBytes == 40 => new(Capabilities, CapabilitiesReturned),
            ScoDriverQueryKind.State when expectedOutputBytes == 64 => new(State, StateReturned),
            _ => throw new InvalidOperationException("not a read-only query")
        };
    }
    public void Dispose() => Disposed = true;
    private static byte[] MakeCapabilities()
    {
        var bytes = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 40);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), 63);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), 3);
        return bytes;
    }
    private static byte[] MakeState()
    {
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 64);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 1);
        return bytes;
    }
}

// The first query deliberately ignores cancellation until its simulated native
// operation has drained. Each open gets its own handle, exposing any overlap.
sealed class BlockingNative : IScoDriverNativeAccess, IDisposable
{
    private readonly object _metrics = new();
    private readonly FakeNative _valid = new();
    private int _activeHandles;
    public readonly TaskCompletionSource FirstQueryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly ManualResetEventSlim ReleaseFirstQuery = new(false);
    public int Enumerations, Opens, QueryCalls, MaxActiveHandles, DisposedHandles;

    public ScoDriverEnumeration Enumerate()
    {
        Interlocked.Increment(ref Enumerations);
        return new(["private-path-blocked"]);
    }

    public ScoDriverOpenResult OpenReadOnly(string path)
    {
        lock (_metrics)
        {
            Opens++;
            MaxActiveHandles = Math.Max(MaxActiveHandles, ++_activeHandles);
            return new(new Handle(this, Opens == 1));
        }
    }

    public void Dispose() => ReleaseFirstQuery.Dispose();

    private sealed class Handle(BlockingNative owner, bool first) : IScoDriverQueryHandle
    {
        public ScoDriverQueryResult Query(ScoDriverQueryKind query, ReadOnlySpan<byte> request,
            int expectedOutputBytes, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref owner.QueryCalls);
            if (first && query == ScoDriverQueryKind.Capabilities)
            {
                owner.FirstQueryEntered.TrySetResult();
                owner.ReleaseFirstQuery.Wait();
            }
            cancellationToken.ThrowIfCancellationRequested();
            return query == ScoDriverQueryKind.Capabilities
                ? new(owner._valid.Capabilities, 40)
                : new(owner._valid.State, 64);
        }

        public void Dispose()
        {
            lock (owner._metrics)
            {
                owner._activeHandles--;
                owner.DisposedHandles++;
            }
        }
    }
}
'@
[IO.File]::WriteAllText((Join-Path $probeRoot 'Program.cs'), $program, $utf8)
if ($SkipMachineProbe) {
    dotnet run --project (Join-Path $probeRoot 'Probe.csproj') --nologo -- --skip-machine
} else {
    dotnet run --project (Join-Path $probeRoot 'Probe.csproj') --nologo
}
if ($LASTEXITCODE -ne 0) { throw 'SCO driver contract verification failed.' }
