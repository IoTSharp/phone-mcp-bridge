namespace DarkHoney.PhoneMcpBridge.Audio;

internal sealed record PhoneCallAudioFormat(
    int SampleRateHz,
    int Channels,
    int BitsPerSample,
    string Encoding)
{
    public static PhoneCallAudioFormat Pcm24kMono16 { get; } = new(24_000, 1, 16, "pcm_s16le");

    public static void ValidateFrame(ReadOnlyMemory<byte> pcm24k)
    {
        if (pcm24k.IsEmpty || pcm24k.Length % 2 != 0)
            throw new ArgumentException("PCM24k mono PCM16 requires a nonempty whole number of 2-byte samples.", nameof(pcm24k));
    }
}

internal sealed record PhoneCallAudioStatus(
    DateTimeOffset CheckedAtUtc,
    string State,
    string Backend,
    bool IsStarted,
    bool CallerAudioAvailable,
    bool AiAudioAvailable,
    string? TransportKey,
    PhoneCallAudioFormat Format,
    string? ErrorCode,
    string Message);

// Own the frame memory so a capture implementation cannot overwrite a reused
// native buffer while a Realtime consumer is sending it.
internal sealed class CallerPcm24kFrame : EventArgs
{
    public CallerPcm24kFrame(ReadOnlyMemory<byte> pcm24k, DateTimeOffset capturedAtUtc)
    {
        PhoneCallAudioFormat.ValidateFrame(pcm24k);
        Pcm24k = pcm24k.ToArray();
        CapturedAtUtc = capturedAtUtc;
    }

    public ReadOnlyMemory<byte> Pcm24k { get; }
    public DateTimeOffset CapturedAtUtc { get; }
}

internal sealed record AudioPlaybackClearResult(
    string State,
    bool Cleared,
    string? ItemId,
    int? ContentIndex,
    int? PlayedMilliseconds,
    bool PositionVerified,
    string? ErrorCode);
