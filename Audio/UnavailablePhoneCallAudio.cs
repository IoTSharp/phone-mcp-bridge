namespace DarkHoney.PhoneMcpBridge.Audio;

// Fail closed until a phone-specific bidirectional PCM route has been
// demonstrated. This implementation never opens any Windows audio device.
internal sealed class UnavailablePhoneCallAudio : IPhoneCallAudio
{
    public const string UnavailableCode = "hfp_pcm_route_unverified";

    public event EventHandler<CallerPcm24kFrame>? CallerPcm24kReceived
    {
        add { }
        remove { }
    }

    public PhoneCallAudioStatus GetStatus() => new(
        DateTimeOffset.UtcNow,
        "not_ready",
        "unavailable",
        false,
        false,
        false,
        null,
        PhoneCallAudioFormat.Pcm24kMono16,
        UnavailableCode,
        "尚未验证当前 iPhone 向本应用提供双向通话 PCM 通道；未打开录音或播放设备。");

    public Task<PhoneCallAudioStatus> StartAsync(string transportKey, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(transportKey);
        return Task.FromResult(GetStatus());
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public ValueTask EnqueueAiAudioAsync(
        string itemId,
        int contentIndex,
        ReadOnlyMemory<byte> pcm24k,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentOutOfRangeException.ThrowIfNegative(contentIndex);
        PhoneCallAudioFormat.ValidateFrame(pcm24k);
        return ValueTask.FromException(new InvalidOperationException(UnavailableCode));
    }

    public Task<AudioPlaybackClearResult> ClearPlaybackAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new AudioPlaybackClearResult(
            "not_ready", false, null, null, null, false, UnavailableCode));
    }
}
