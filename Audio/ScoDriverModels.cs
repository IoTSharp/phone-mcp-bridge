namespace DarkHoney.PhoneMcpBridge.Audio;

internal sealed record ScoDriverDiagnosticResult(
    DateTimeOffset CheckedAtUtc,
    string State,
    int? InterfaceCount,
    bool ProbeAvailable,
    ScoDriverCapabilities? Capabilities,
    ScoDriverState? DriverState,
    IReadOnlyList<string> ErrorCodes)
{
    // Query support, feature bits, counters and driver state never prove a
    // verified call-specific bidirectional PCM route.
    public bool VerifiedDuplex => false;
    public bool AudioReadOrWritten => false;
}

internal sealed record ScoDriverCapabilities(
    uint AbiVersion,
    ulong ImplementedFeatures,
    ulong EnabledFeatures,
    uint BluetoothInterfaceVersion,
    string ScoHardwareSupport,
    string LastScoSystemInfoResult,
    IReadOnlyList<string> ImplementedFeatureNames,
    IReadOnlyList<string> EnabledFeatureNames);

internal sealed record ScoDriverState(
    string DeviceState,
    string AudioState,
    ulong BindingGeneration,
    bool BindingPresent,
    ulong ReceivedBytes,
    ulong TransmittedBytes,
    ulong DroppedReceivePackets,
    string LastOperationResult);

// Deliberately only these two read-only operations exist in this interface.
internal enum ScoDriverQueryKind { Capabilities, State }

internal interface IScoDriverNativeAccess
{
    ScoDriverEnumeration Enumerate();
    ScoDriverOpenResult OpenReadOnly(string path);
}

internal interface IScoDriverQueryHandle : IDisposable
{
    ScoDriverQueryResult Query(
        ScoDriverQueryKind query, ReadOnlySpan<byte> request,
        int expectedOutputBytes, CancellationToken cancellationToken);
}

// Native paths stay inside the internal transport seam and are never copied
// into ScoDriverDiagnosticResult, error messages, logs or exception details.
internal sealed record ScoDriverEnumeration(IReadOnlyList<string> Paths, string? ErrorCode = null);
internal sealed record ScoDriverOpenResult(IScoDriverQueryHandle? Handle, string? ErrorCode = null);
internal sealed record ScoDriverQueryResult(byte[]? Payload, int BytesReturned, string? ErrorCode = null);
