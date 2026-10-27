namespace DarkHoney.PhoneMcpBridge.Telephony;

// These are the only types intended to leave the telephony service. They do
// not contain phone numbers, contacts, OS call IDs or Windows device IDs.
internal sealed record TelephonyDiagnostic(
    string Stage,
    string Code,
    string? ExceptionType = null,
    string? HResult = null);

internal sealed record TelephonyTransportInfo(
    string TransportKey,
    string Name,
    bool IsEnabled,
    bool IsRegistered,
    string AccessStatus);

internal sealed record TelephonyLineInfo(
    string LineKey,
    string? TransportKey,
    string Transport,
    bool CanDial,
    string NetworkState);

internal sealed record TelephonyStatus(
    DateTimeOffset CheckedAtUtc,
    bool ApiAvailable,
    bool? IsAnyCallActive,
    bool? IsAnyCallIncoming,
    IReadOnlyList<TelephonyTransportInfo> Transports,
    IReadOnlyList<TelephonyLineInfo> Lines,
    IReadOnlyList<TelephonyCallResult> Operations,
    IReadOnlyList<TelephonyDiagnostic> Diagnostics);

internal sealed record TelephonyPrepareResult(
    string State,
    string TransportKey,
    bool IsRegistered,
    string AccessStatus,
    bool ConnectionRequested,
    bool? ConnectResult,
    IReadOnlyList<TelephonyLineInfo> Lines,
    TelephonyDiagnostic? Error = null);

internal sealed record TelephonyCallResult(
    string OperationId,
    string State,
    bool RequestSubmitted,
    string ApiStatus,
    bool StateVerified,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset CheckedAtUtc,
    string TransportKey,
    bool EndRequested,
    TelephonyDiagnostic? Error = null);
