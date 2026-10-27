using System.Threading.Channels;
using DarkHoney.PhoneMcpBridge.Audio;
using DarkHoney.PhoneMcpBridge.Realtime;

namespace DarkHoney.PhoneMcpBridge.Voice;

// The phone control backend owns call state; this class owns only the audio
// session for that exact tracked call. It never dials or answers implicitly.
internal sealed class PhoneConversationCoordinator(
    IPhoneCallAudio audio,
    Func<string, string, bool> isConnectedCall) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _playbackGate = new(1, 1);
    private CancellationTokenSource? _lifetime;
    private OpenAiRealtimeSession? _session;
    private Channel<ReadOnlyMemory<byte>>? _input;
    private Channel<OutputFrame>? _output;
    private Channel<bool>? _interrupts;
    private Task[] _workers = [];
    private string _state = "idle";
    private string? _operationId;
    private string? _transportKey;
    private string? _lastError;
    private string? _lastResponseId;
    private string? _interruptedResponseId;
    private int _outputGeneration;
    private int _cleanupRequested;
    private int _interruptionInProgress;
    private bool _outputEverReceived;
    private bool _lastResponseCompleted;

    public PhoneConversationStatus GetStatus() => new(
        DateTimeOffset.UtcNow, _state, _operationId, _transportKey,
        _session is not null && _state == "active", audio.GetStatus(), _lastError,
        false);

    public async Task<PhoneConversationStatus> StartAsync(
        string operationId, string transportKey, RealtimeSessionOptions options,
        string apiKey, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (_session is not null) return GetStatus();
            _lastError = null;
            _cleanupRequested = 0;
            _lastResponseId = null;
            _interruptedResponseId = null;
            _outputEverReceived = false;
            _lastResponseCompleted = false;
            _interruptionInProgress = 0;
            if (!isConnectedCall(operationId, transportKey))
                return Refuse("tracked_call_not_connected");

            var route = await audio.StartAsync(transportKey, cancellationToken);
            if (!route.IsStarted || !route.CallerAudioAvailable || !route.AiAudioAvailable ||
                route.TransportKey != transportKey || route.Format != PhoneCallAudioFormat.Pcm24kMono16)
            {
                await audio.StopAsync(CancellationToken.None);
                return Refuse(route.ErrorCode ?? "phone_duplex_audio_unverified");
            }
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                await audio.StopAsync(CancellationToken.None);
                return Refuse("realtime_api_key_missing");
            }

            _operationId = operationId;
            _transportKey = transportKey;
            _lifetime = new CancellationTokenSource();
            _input = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(64) { SingleReader = true });
            _output = Channel.CreateBounded<OutputFrame>(new BoundedChannelOptions(64) { SingleReader = false });
            _interrupts = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
            _session = new OpenAiRealtimeSession(options);
            _session.OutputAudio += ReceiveOutput;
            _session.InputSpeechStarted += ReceiveSpeechStarted;
            _session.Error += ReceiveError;
            _session.StateChanged += ReceiveConnectionState;
            _session.ResponseFinished += ReceiveResponseFinished;
            audio.CallerPcm24kReceived += ReceiveInput;
            _state = "connecting";
            using var connectCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            await _session.ConnectAsync(apiKey, connectCancellation.Token);
            connectCancellation.Token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _cleanupRequested) != 0) throw new InvalidOperationException("Voice session cancelled during connection.");
            _state = "active";
            _workers = [PumpInputAsync(_lifetime.Token), PumpOutputAsync(_lifetime.Token), PumpInterruptsAsync(_lifetime.Token), WatchCallAsync(_lifetime.Token)];
            return GetStatus();
        }
        catch
        {
            _lastError ??= "voice_start_failed";
            _state = "failed";
            await StopCoreAsync();
            return GetStatus();
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<PhoneConversationStatus> StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try { await StopCoreAsync(); return GetStatus(); }
        finally { _lifecycle.Release(); }
    }

    public void RequestInterruption() => _interrupts?.Writer.TryWrite(true);

    private PhoneConversationStatus Refuse(string code)
    {
        _state = "not_ready";
        _lastError = code;
        return GetStatus();
    }

    private void ReceiveInput(object? sender, CallerPcm24kFrame frame)
    {
        // Bound both frame size and queue size; never save call audio to disk.
        if (frame.Pcm24k.Length > 48_000 || _input?.Writer.TryWrite(frame.Pcm24k) != true)
            Fail("phone_audio_input_backpressure");
    }

    private void ReceiveOutput(RealtimeAudioDelta delta)
    {
        if (Volatile.Read(ref _interruptionInProgress) != 0 || delta.ResponseId == Volatile.Read(ref _interruptedResponseId)) return;
        _outputEverReceived = true;
        if (_lastResponseId != delta.ResponseId) _lastResponseCompleted = false;
        _lastResponseId = delta.ResponseId;
        if (delta.Audio.Length > 96_000 || _output?.Writer.TryWrite(new(delta, Volatile.Read(ref _outputGeneration))) != true)
            Fail("phone_audio_output_backpressure");
    }

    private void ReceiveSpeechStarted(RealtimeSpeechStarted speech) => RequestInterruption();
    private void ReceiveResponseFinished(RealtimeResponseFinished response)
    {
        if (response.ResponseId == _lastResponseId && response.Status == "completed") _lastResponseCompleted = true;
    }
    private void ReceiveError(RealtimeError error)
    {
        if (error.Code != "response_cancel_not_active") Fail("realtime_error");
    }

    private void ReceiveConnectionState(RealtimeConnectionState state)
    {
        if (_state == "active" && state is RealtimeConnectionState.Disconnected or RealtimeConnectionState.Faulted)
            Fail("realtime_connection_lost");
    }

    private async Task PumpInputAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var pcm in _input!.Reader.ReadAllAsync(cancellationToken))
                await _session!.AppendAudioAsync(pcm, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { Fail("realtime_audio_input_failed"); }
    }

    private async Task PumpOutputAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var frame in _output!.Reader.ReadAllAsync(cancellationToken))
            {
                await _playbackGate.WaitAsync(cancellationToken);
                try
                {
                    if (frame.Generation != Volatile.Read(ref _outputGeneration)) continue;
                    await audio.EnqueueAiAudioAsync(frame.Delta.ItemId, frame.Delta.ContentIndex, frame.Delta.Audio, cancellationToken);
                }
                finally { _playbackGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { Fail("phone_audio_playback_failed"); }
    }

    private async Task PumpInterruptsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in _interrupts!.Reader.ReadAllAsync(cancellationToken))
            {
                Interlocked.Exchange(ref _interruptionInProgress, 1);
                try
                {
                Volatile.Write(ref _interruptedResponseId, _lastResponseId);
                Interlocked.Increment(ref _outputGeneration);
                while (_output!.Reader.TryRead(out var discarded)) { }
                AudioPlaybackClearResult cleared;
                await _playbackGate.WaitAsync(cancellationToken);
                try { cleared = await audio.ClearPlaybackAsync(cancellationToken); }
                finally { _playbackGate.Release(); }
                if (!cleared.Cleared) { Fail("phone_audio_clear_failed"); return; }
                RealtimePlaybackPosition? position = cleared.PositionVerified && cleared.ItemId is not null &&
                    cleared.ContentIndex is int index && cleared.PlayedMilliseconds is int ms
                    ? new(cleared.ItemId, index, ms) : null;
                await _session!.InterruptAsync(position, cancellationToken);
                // Unknown played duration cannot safely be invented as zero.
                if (_outputEverReceived && !cleared.PositionVerified && !(cleared.State == "empty" && _lastResponseCompleted))
                { Fail("phone_playback_position_unverified"); return; }
                }
                finally { Volatile.Write(ref _interruptionInProgress, 0); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { Fail("realtime_interruption_failed"); }
    }

    private async Task WatchCallAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(cancellationToken))
                if (!isConnectedCall(_operationId!, _transportKey!)) { Fail("tracked_call_no_longer_connected"); return; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { Fail("tracked_call_state_unavailable"); }
    }

    private void Fail(string code)
    {
        if (Interlocked.Exchange(ref _cleanupRequested, 1) != 0) return;
        _lastError = code;
        _state = "failed";
        _lifetime?.Cancel();
        // Failures stop the route and connection; they never hang up a phone
        // call or start a replacement call without the caller's authorization.
        _ = StopAfterFailureAsync(_lifetime);
    }

    private async Task StopAfterFailureAsync(CancellationTokenSource? expectedLifetime)
    {
        try
        {
            await _lifecycle.WaitAsync();
            try { if (ReferenceEquals(expectedLifetime, _lifetime)) await StopCoreAsync(); }
            finally { _lifecycle.Release(); }
        }
        catch (ObjectDisposedException) { }
    }

    private async Task StopCoreAsync()
    {
        _lifetime?.Cancel();
        audio.CallerPcm24kReceived -= ReceiveInput;
        try { await Task.WhenAll(_workers); } catch { }
        _workers = [];
        if (_session is not null)
        {
            _session.OutputAudio -= ReceiveOutput;
            _session.InputSpeechStarted -= ReceiveSpeechStarted;
            _session.Error -= ReceiveError;
            _session.StateChanged -= ReceiveConnectionState;
            _session.ResponseFinished -= ReceiveResponseFinished;
            try { await _session.DisposeAsync(); } catch { }
            _session = null;
        }
        try { await audio.StopAsync(CancellationToken.None); } catch { }
        _input = null;
        _output = null;
        _interrupts = null;
        _lifetime?.Dispose();
        _lifetime = null;
        if (_lastError is null) _state = "idle";
        _operationId = null;
        _transportKey = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycle.Dispose();
        _playbackGate.Dispose();
    }

    private sealed record OutputFrame(RealtimeAudioDelta Delta, int Generation);
}

internal sealed record PhoneConversationStatus(
    DateTimeOffset CheckedAtUtc,
    string State,
    string? OperationId,
    string? TransportKey,
    bool RealtimeConnected,
    PhoneCallAudioStatus Audio,
    string? ErrorCode,
    bool PhoneLinkDependency);
