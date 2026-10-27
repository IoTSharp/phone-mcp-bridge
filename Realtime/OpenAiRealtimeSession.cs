using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace DarkHoney.PhoneMcpBridge.Realtime;

/// <summary>
/// Realtime GA WebSocket transport. The caller owns call/audio routing, consent, and playback.
/// No configuration, credential, recording, or transcript is read from or written to disk.
/// </summary>
internal sealed class OpenAiRealtimeSession : IAsyncDisposable
{
    private readonly RealtimeSessionOptions _options;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _configured = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();
    private readonly HashSet<string> _interruptedResponses = new(StringComparer.Ordinal);
    private ClientWebSocket? _socket;
    private Task? _receiver;
    private string? _activeResponseId;
    private bool _disposed;
    private int _connectStarted;

    public OpenAiRealtimeSession(RealtimeSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        _options = options;
    }

    public RealtimeConnectionState State { get; private set; } = RealtimeConnectionState.Disconnected;

    // Audio buffers are owned by subscribers after this event; do not retain them unnecessarily.
    public event Action<RealtimeAudioDelta>? OutputAudio;
    public event Action<RealtimeSpeechStarted>? InputSpeechStarted;
    public event Action<RealtimeSpeechStopped>? InputSpeechStopped;
    public event Action? PlaybackClearRequested;
    public event Action<RealtimeConnectionState>? StateChanged;
    public event Action<RealtimeResponseFinished>? ResponseFinished;
    public event Action<RealtimeTranscript>? TranscriptReceived;
    public event Action<RealtimeError>? Error;

    /// <summary>Use one adapter per call/session. apiKey remains only in transport memory.</summary>
    public async Task ConnectAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains('\r') || apiKey.Contains('\n'))
        {
            throw new ArgumentException("A valid in-memory API key is required.", nameof(apiKey));
        }
        if (Interlocked.Exchange(ref _connectStarted, 1) != 0)
        {
            throw new InvalidOperationException("Create a new Realtime session to reconnect.");
        }

        _socket = new ClientWebSocket();
        _socket.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            SetState(RealtimeConnectionState.Connecting);
            await _socket.ConnectAsync(BuildWebSocketEndpoint(_options.Endpoint, _options.Model), linked.Token).ConfigureAwait(false);
            SetState(RealtimeConnectionState.Configuring);
            _receiver = ReceiveLoopAsync(_lifetime.Token);
            await SendEventAsync(BuildSessionUpdate(), linked.Token, requireReady: false).ConfigureAwait(false);
            await _configured.Task.WaitAsync(_options.ConfigurationTimeout, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            await StopTransportAsync().ConfigureAwait(false);
            SetState(RealtimeConnectionState.Disconnected);
            throw;
        }
        catch
        {
            await StopTransportAsync().ConfigureAwait(false);
            SetState(RealtimeConnectionState.Faulted);
            throw new InvalidOperationException("Realtime connection or session configuration failed.");
        }
    }

    public Task AppendAudioAsync(ReadOnlyMemory<byte> pcm24kMono16, CancellationToken cancellationToken = default)
    {
        if (pcm24kMono16.Length == 0 || pcm24kMono16.Length % 2 != 0 || pcm24kMono16.Length > 1024 * 1024)
        {
            throw new ArgumentException("Audio must contain 1 to 524288 complete PCM16 samples.", nameof(pcm24kMono16));
        }
        return SendEventAsync(new
        {
            type = "input_audio_buffer.append",
            audio = Convert.ToBase64String(pcm24kMono16.Span)
        }, cancellationToken);
    }

    /// <summary>With server VAD, commit is automatic. Manual mode requires at least 100 ms of audio.</summary>
    public Task CommitInputAsync(CancellationToken cancellationToken = default) =>
        SendEventAsync(new { type = "input_audio_buffer.commit" }, cancellationToken);

    public Task RequestResponseAsync(CancellationToken cancellationToken = default) =>
        SendEventAsync(new { type = "response.create" }, cancellationToken);

    public Task ClearInputAsync(CancellationToken cancellationToken = default) =>
        SendEventAsync(new { type = "input_audio_buffer.clear" }, cancellationToken);

    /// <summary>Clears the caller's playback queue; WebSocket has no server output_audio_buffer.clear.</summary>
    public void ClearPlayback() => InvokeSafely(PlaybackClearRequested);

    /// <summary>Pass only actually played audio, not received or queued audio, for accurate context.</summary>
    public async Task InterruptAsync(RealtimePlaybackPosition? playedAudio = null, CancellationToken cancellationToken = default)
    {
        if (playedAudio is not null &&
            (string.IsNullOrWhiteSpace(playedAudio.ItemId) || playedAudio.ContentIndex < 0 || playedAudio.AudioEndMs < 0))
        {
            throw new ArgumentException("Playback position must identify audio already played.", nameof(playedAudio));
        }

        string? responseId;
        lock (_stateLock)
        {
            responseId = _activeResponseId;
            if (responseId is not null)
            {
                RememberInterruptedResponse(responseId);
                _activeResponseId = null;
            }
        }
        ClearPlayback();

        if (responseId is not null)
        {
            await SendEventAsync(new { type = "response.cancel", response_id = responseId }, cancellationToken).ConfigureAwait(false);
        }
        if (playedAudio is not null)
        {
            await SendEventAsync(new
            {
                type = "conversation.item.truncate",
                item_id = playedAudio.ItemId,
                content_index = playedAudio.ContentIndex,
                audio_end_ms = playedAudio.AudioEndMs
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        SetState(RealtimeConnectionState.Closing);
        ClearPlayback();
        await StopTransportAsync().ConfigureAwait(false);
        _lifetime.Dispose();
        // A concurrent sender may still be leaving the gate during cancellation; no unmanaged resource is retained.
        SetState(RealtimeConnectionState.Disconnected);
    }

    private object BuildSessionUpdate()
    {
        object? turnDetection = _options.Vad is { } vad
            ? new
            {
                type = "server_vad",
                threshold = vad.Threshold,
                prefix_padding_ms = vad.PrefixPaddingMs,
                silence_duration_ms = vad.SilenceDurationMs,
                create_response = vad.CreateResponse,
                interrupt_response = vad.InterruptResponse
            }
            : null;
        var output = new Dictionary<string, object?>
        {
            ["format"] = new { type = "audio/pcm", rate = RealtimePcmFormat.SampleRate }
        };
        if (!string.IsNullOrWhiteSpace(_options.Voice))
        {
            output["voice"] = _options.Voice;
        }
        var session = new Dictionary<string, object?>
        {
            ["type"] = "realtime",
            ["model"] = _options.Model,
            ["output_modalities"] = new[] { "audio" },
            ["audio"] = new
            {
                input = new
                {
                    format = new { type = "audio/pcm", rate = RealtimePcmFormat.SampleRate },
                    turn_detection = turnDetection
                },
                output
            }
        };
        if (_options.Instructions is not null)
        {
            session["instructions"] = _options.Instructions;
        }
        return new { type = "session.update", session };
    }

    private async Task SendEventAsync(object payload, CancellationToken cancellationToken, bool requireReady = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_socket?.State != WebSocketState.Open || (requireReady && State != RealtimeConnectionState.Ready))
        {
            throw new InvalidOperationException("Realtime session is not ready.");
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        try
        {
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            throw new InvalidOperationException("Realtime event could not be sent.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var rented = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket?.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult received;
                do
                {
                    received = await _socket.ReceiveAsync(rented.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        _configured.TrySetException(new InvalidOperationException("Realtime transport closed before configuration."));
                        SetState(RealtimeConnectionState.Disconnected);
                        ClearPlayback();
                        return;
                    }
                    if (received.MessageType != WebSocketMessageType.Text || message.Length + received.Count > _options.MaxIncomingMessageBytes)
                    {
                        throw new InvalidDataException("Invalid Realtime event frame.");
                    }
                    message.Write(rented, 0, received.Count);
                } while (!received.EndOfMessage);

                var bytes = message.GetBuffer();
                try
                {
                    using var document = JsonDocument.Parse(bytes.AsMemory(0, checked((int)message.Length)));
                    HandleServerEvent(document.RootElement);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes.AsSpan(0, checked((int)message.Length)));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected for hangup and disposal.
        }
        catch
        {
            _configured.TrySetException(new InvalidOperationException("Realtime transport failed before configuration."));
            _socket?.Abort();
            SetState(RealtimeConnectionState.Faulted);
            ClearPlayback();
            InvokeSafely(Error, new RealtimeError("transport_failed", "Realtime transport failed.", true));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rented);
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void HandleServerEvent(JsonElement payload)
    {
        var type = StringProperty(payload, "type");
        switch (type)
        {
            case "session.updated":
                ValidateNegotiatedSession(payload);
                SetState(RealtimeConnectionState.Ready);
                _configured.TrySetResult();
                break;
            case "response.created":
                lock (_stateLock)
                {
                    _activeResponseId = payload.TryGetProperty("response", out var response) ? StringProperty(response, "id") : null;
                }
                break;
            case "response.output_audio.delta":
                HandleOutputAudio(payload);
                break;
            case "input_audio_buffer.speech_started":
                if (_options.Vad?.InterruptResponse == true)
                {
                    ClearPlayback();
                    lock (_stateLock)
                    {
                        if (_activeResponseId is not null)
                        {
                            RememberInterruptedResponse(_activeResponseId);
                        }
                    }
                }
                InvokeSafely(InputSpeechStarted, new RealtimeSpeechStarted(StringProperty(payload, "item_id"), IntProperty(payload, "audio_start_ms")));
                break;
            case "input_audio_buffer.speech_stopped":
                InvokeSafely(InputSpeechStopped, new RealtimeSpeechStopped(StringProperty(payload, "item_id"), IntProperty(payload, "audio_end_ms")));
                break;
            case "response.done":
                if (payload.TryGetProperty("response", out var finished))
                {
                    var responseId = StringProperty(finished, "id");
                    lock (_stateLock)
                    {
                        if (_activeResponseId == responseId)
                        {
                            _activeResponseId = null;
                        }
                    }
                    var status = StringProperty(finished, "status");
                    InvokeSafely(ResponseFinished, new RealtimeResponseFinished(responseId,
                        status is "completed" or "cancelled" or "failed" or "incomplete" ? status : "unknown"));
                }
                break;
            case "response.output_audio_transcript.delta":
                InvokeSafely(TranscriptReceived, new RealtimeTranscript(StringProperty(payload, "item_id"), StringProperty(payload, "delta"), false, false));
                break;
            case "response.output_audio_transcript.done":
                InvokeSafely(TranscriptReceived, new RealtimeTranscript(StringProperty(payload, "item_id"), StringProperty(payload, "transcript"), true, false));
                break;
            case "conversation.item.input_audio_transcription.completed":
                InvokeSafely(TranscriptReceived, new RealtimeTranscript(StringProperty(payload, "item_id"), StringProperty(payload, "transcript"), true, true));
                break;
            case "error":
                HandleServerError(payload);
                break;
        }
    }

    private void HandleOutputAudio(JsonElement payload)
    {
        var responseId = StringProperty(payload, "response_id");
        lock (_stateLock)
        {
            if (_interruptedResponses.Contains(responseId))
            {
                return;
            }
        }
        var audio = Convert.FromBase64String(StringProperty(payload, "delta"));
        if (audio.Length % 2 != 0)
        {
            CryptographicOperations.ZeroMemory(audio);
            throw new InvalidDataException("Output audio does not contain complete PCM16 samples.");
        }
        InvokeSafely(OutputAudio, new RealtimeAudioDelta(audio, StringProperty(payload, "item_id"), IntProperty(payload, "content_index"), responseId));
    }

    private void HandleServerError(JsonElement payload)
    {
        var code = "provider_error";
        if (payload.TryGetProperty("error", out var error))
        {
            code = SafeErrorCode(StringProperty(error, "code"));
        }
        // Server VAD may cancel first; a simultaneous explicit cancel is an expected race.
        var message = code == "response_cancel_not_active"
            ? "The response was already stopped."
            : "Realtime rejected an event. Provider details were redacted.";
        if (!_configured.Task.IsCompleted)
        {
            _configured.TrySetException(new InvalidOperationException("Realtime session configuration was rejected."));
        }
        InvokeSafely(Error, new RealtimeError(code, message));
    }

    private async Task StopTransportAsync()
    {
        _lifetime.Cancel();
        _socket?.Abort();
        if (_receiver is not null)
        {
            await _receiver.ConfigureAwait(false);
        }
        _socket?.Dispose();
        _socket = null;
    }

    private void RememberInterruptedResponse(string responseId)
    {
        if (_interruptedResponses.Count >= 64)
        {
            _interruptedResponses.Clear();
        }
        _interruptedResponses.Add(responseId);
    }

    private void SetState(RealtimeConnectionState state)
    {
        State = state;
        InvokeSafely(StateChanged, state);
    }

    private static void ValidateOptions(RealtimeSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.Endpoint);
        if (!options.Endpoint.IsAbsoluteUri || !string.IsNullOrEmpty(options.Endpoint.UserInfo) ||
            !string.IsNullOrEmpty(options.Endpoint.Fragment))
        {
            throw new ArgumentException("Realtime endpoint must be an absolute URI without credentials or a fragment.");
        }
        var scheme = options.Endpoint.Scheme;
        if (scheme is not ("https" or "wss" or "http" or "ws") ||
            (scheme is "http" or "ws" && !options.Endpoint.IsLoopback))
        {
            throw new ArgumentException("Use WSS/HTTPS, or a loopback WS/HTTP endpoint for local tests.");
        }
        if (string.IsNullOrWhiteSpace(options.Model) || options.Model.Contains('\r') || options.Model.Contains('\n'))
        {
            throw new ArgumentException("An explicitly configured Realtime model is required.");
        }
        if (options.ConfigurationTimeout <= TimeSpan.Zero || options.MaxIncomingMessageBytes < 1024)
        {
            throw new ArgumentException("Realtime timeouts and limits must be positive.");
        }
        if (options.Vad is { } vad && (!double.IsFinite(vad.Threshold) || vad.Threshold is < 0 or > 1 || vad.PrefixPaddingMs < 0 || vad.SilenceDurationMs <= 0))
        {
            throw new ArgumentException("Invalid server VAD settings.");
        }
    }

    private static void ValidateNegotiatedSession(JsonElement payload)
    {
        if (!payload.TryGetProperty("session", out var session) || StringProperty(session, "type") != "realtime" ||
            !session.TryGetProperty("audio", out var audio))
        {
            throw new InvalidDataException("Realtime session did not confirm its audio configuration.");
        }
        foreach (var direction in new[] { "input", "output" })
        {
            if (!audio.TryGetProperty(direction, out var config) || !config.TryGetProperty("format", out var format) ||
                StringProperty(format, "type") != "audio/pcm" || IntProperty(format, "rate") != RealtimePcmFormat.SampleRate)
            {
                throw new InvalidDataException("Realtime session did not confirm PCM 24 kHz.");
            }
        }
    }

    private static Uri BuildWebSocketEndpoint(Uri endpoint, string model)
    {
        var builder = new UriBuilder(endpoint)
        {
            Scheme = endpoint.Scheme is "http" or "ws" ? "ws" : "wss"
        };
        // UriBuilder otherwise may keep the original scheme's default port when changing schemes.
        if (endpoint.IsDefaultPort)
        {
            builder.Port = -1;
        }
        var query = endpoint.Query.TrimStart('?');
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !Uri.UnescapeDataString(part.Split('=', 2)[0]).Equals("model", StringComparison.OrdinalIgnoreCase));
        builder.Query = string.Join('&', pairs.Append($"model={Uri.EscapeDataString(model)}"));
        return builder.Uri;
    }

    private static string StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static int IntProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property) && property.TryGetInt32(out var value)
            ? value
            : 0;

    private static string SafeErrorCode(string code) => code switch
    {
        "response_cancel_not_active" or "input_audio_buffer_commit_empty" or "invalid_api_key" or
        "invalid_request_error" or "rate_limit_exceeded" or "insufficient_quota" or "server_error" or
        "session_expired" or "invalid_parameter" => code,
        _ => "provider_error"
    };

    private static void InvokeSafely<T>(Action<T>? callback, T value)
    {
        if (callback is null)
        {
            return;
        }
        foreach (var handler in callback.GetInvocationList().Cast<Action<T>>())
        {
            try { handler(value); } catch { /* A subscriber must not terminate the transport receive loop. */ }
        }
    }

    private static void InvokeSafely(Action? callback)
    {
        if (callback is null)
        {
            return;
        }
        foreach (var handler in callback.GetInvocationList().Cast<Action>())
        {
            try { handler(); } catch { /* A subscriber must not terminate the transport receive loop. */ }
        }
    }
}
