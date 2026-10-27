namespace DarkHoney.PhoneMcpBridge.Audio;

// All samples crossing this boundary are signed little-endian PCM16, 24 kHz,
// mono. Implementations must resample the actual phone route at the boundary.
// A local default microphone or speaker is never an implicit phone route.
internal interface IPhoneCallAudio
{
    event EventHandler<CallerPcm24kFrame>? CallerPcm24kReceived;

    PhoneCallAudioStatus GetStatus();

    Task<PhoneCallAudioStatus> StartAsync(string transportKey, CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    ValueTask EnqueueAiAudioAsync(
        string itemId,
        int contentIndex,
        ReadOnlyMemory<byte> pcm24k,
        CancellationToken cancellationToken = default);

    // Stop queued/current AI audio on interruption. A truncation position is
    // usable only when PositionVerified is true. Count device-consumed audio,
    // not bytes received from Realtime or bytes merely written into a queue.
    Task<AudioPlaybackClearResult> ClearPlaybackAsync(CancellationToken cancellationToken = default);
}
