namespace DarkHoney.PhoneMcpBridge.DirectHfp;

internal sealed record HfpCallSummary(int Index, string Direction, string State, bool IsMultiparty);
internal sealed record HfpEvent(DateTimeOffset ReceivedAtUtc, string Kind, string? NumberSuffix = null);

internal sealed record DirectHfpStatus(
    DateTimeOffset CheckedAtUtc,
    bool Connected,
    bool ServiceLevelConnected,
    bool CommandStreamSynchronized,
    string? ConnectionKey,
    string? DeviceName,
    string? AddressSuffix,
    string CallState,
    string? CurrentOperationId,
    IReadOnlyDictionary<string, int> Indicators,
    IReadOnlyList<HfpCallSummary> Calls,
    IReadOnlyList<HfpEvent> RecentEvents,
    string AudioState,
    string? Error = null);

internal sealed record DirectHfpActionResult(
    string OperationId,
    string Action,
    string State,
    bool RequestSubmitted,
    bool StateVerified,
    string? ConnectionKey,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset CheckedAtUtc,
    string? Error = null);
