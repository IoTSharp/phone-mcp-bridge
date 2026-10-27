# Realtime WebSocket adapter

`OpenAiRealtimeSession` is a transport adapter. The caller supplies endpoint, model, optional instructions/voice, an in-memory key, and audio from a verified active call. This component never opens a microphone, reads user configuration, persists messages or keys, or starts a connection by itself.

`ConnectAsync` completes after `session.updated` confirms PCM at 24 kHz for both input and output. Input and output are signed little-endian PCM16, one channel. `OutputAudio` includes `itemId`, `contentIndex`, and `responseId`; the playback device must record actual rendered samples to calculate `RealtimePlaybackPosition.AudioEndMs`. Audio in a queue is not played audio.

With server VAD enabled, `InputSpeechStarted` asks the coordinator to call `InterruptAsync(lastActuallyPlayedPosition)`. `InterruptResponse` defaults to false so this coordinator owns cancellation. `InterruptAsync` raises `PlaybackClearRequested`, cancels any tracked response, and truncates conversation audio to the supplied rendered position. When `InterruptResponse` is enabled, VAD additionally raises the clear event immediately; it does not call `InterruptAsync` itself. The coordinator must retain the current item/position across queue clearing. A `response_cancel_not_active` error is a benign race with server VAD cancellation. For WebSocket connections, there is no supported server `output_audio_buffer.clear` event; queue clearing is local. `ClearInputAsync` clears uncommitted microphone/call input separately.

Dispose a session on hangup. Construct a fresh instance for each call. Subscriber exceptions are isolated from the receive loop; subscribers remain responsible for their own failures. Audio and transcript callbacks contain sensitive content and must not be logged. The adapter's error callback contains only a bounded provider code and a generic message. The provider's raw error message is discarded.

Run `Verify-RealtimeAdapter.ps1` to compile the adapter in a temporary .NET 10 project and exercise it against a loopback-only fake WebSocket server. The probe uses synthetic silence and a dummy in-memory key; it never contacts OpenAI.

`Verify-ConversationCoordinator.ps1` additionally links the current coordinator and audio contracts without modifying them. It checks configuration failure cleanup, a first caller utterance before assistant playback, barge-in queue clearing, verified truncation, a benign cancellation race and hangup cleanup. Its fake audio route opens no device.

Official schemas checked 2026-10-20:

- https://developers.openai.com/api/docs/guides/realtime-websocket
- https://developers.openai.com/api/docs/guides/realtime-conversations
- https://developers.openai.com/api/reference/resources/realtime/client-events
- https://developers.openai.com/api/reference/resources/realtime/server-events

Real service access, model availability, call audio routing, voice selection, resampling, latency and real barge-in remain integration tests. No real API call or phone audio was used to verify this adapter.
