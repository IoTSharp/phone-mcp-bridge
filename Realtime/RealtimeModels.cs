namespace DarkHoney.PhoneMcpBridge.Realtime;

/// <summary>PCM signed 16-bit little-endian, 24 kHz, one channel.</summary>
internal static class RealtimePcmFormat
{
    public const int SampleRate = 24_000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int BytesPerSecond = SampleRate * Channels * BitsPerSample / 8;

    public static int DurationMs(long bytes) => checked((int)(bytes * 1000 / BytesPerSecond));
}

internal sealed record RealtimeSessionOptions
{
    public required Uri Endpoint { get; init; }
    public required string Model { get; init; }
    public string? Instructions { get; init; }
    public string? Voice { get; init; }
    public ServerVadOptions? Vad { get; init; } = new();
    public TimeSpan ConfigurationTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxIncomingMessageBytes { get; init; } = 8 * 1024 * 1024;
}

internal sealed record ServerVadOptions
{
    public double Threshold { get; init; } = 0.5;
    public int PrefixPaddingMs { get; init; } = 300;
    public int SilenceDurationMs { get; init; } = 500;
    public bool CreateResponse { get; init; } = true;
    public bool InterruptResponse { get; init; }
}

internal enum RealtimeConnectionState
{
    Disconnected,
    Connecting,
    Configuring,
    Ready,
    Closing,
    Faulted
}

internal sealed record RealtimeAudioDelta(
    byte[] Audio,
    string ItemId,
    int ContentIndex,
    string ResponseId);

internal sealed record RealtimePlaybackPosition(string ItemId, int ContentIndex, int AudioEndMs);
internal sealed record RealtimeSpeechStarted(string ItemId, int AudioStartMs);
internal sealed record RealtimeSpeechStopped(string ItemId, int AudioEndMs);
internal sealed record RealtimeResponseFinished(string ResponseId, string Status);
internal sealed record RealtimeTranscript(string ItemId, string Text, bool IsFinal, bool IsInput);

/// <summary>Does not contain raw provider messages, endpoints, transcripts, or credentials.</summary>
internal sealed record RealtimeError(string Code, string Message, bool IsFatal = false);
