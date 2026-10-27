namespace DarkHoney.PhoneMcpBridge.Audio;

/// <summary>
/// Enumeration facts only. A candidate with the same device container is not
/// proof that an application can capture and render phone-call audio.
/// </summary>
internal sealed record PhoneAudioRouteDiagnosticResult(
    DateTimeOffset CheckedAtUtc,
    string Readiness,
    bool IdentityMatched,
    bool TargetContainerKnown,
    string? TargetAddressSuffix,
    int? TotalActiveInputCount,
    int? TotalActiveOutputCount,
    int? TargetActiveInputCount,
    int? TargetActiveOutputCount,
    int? TargetWinRtInputCount,
    int? TargetWinRtOutputCount,
    int? ActiveInputsMissingContainerCount,
    int? ActiveOutputsMissingContainerCount,
    IReadOnlyList<string> ErrorCodes)
{
    public bool VerifiedDuplex => false;
    public bool AudioDeviceOpened => false;
}
