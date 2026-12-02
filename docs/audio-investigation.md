# Help wanted: iPhone call control works, bidirectional audio is unresolved

Last observed: October 28, 2026 (Asia/Shanghai).

This is a sanitized account of local experiments. It contains no telephone numbers, Bluetooth addresses, device container IDs, message bodies or credentials. Raw machine captures and the separate UWP diagnostic harness are not included in this repository. Results from that harness are historical observations, not tests provided by the tray build.

## What worked

The direct HFP backend established an RFCOMM service-level connection. A real incoming test call was answered with `ATA`, observed as connected, then ended with `CHUP`. An outgoing test reached the dialing state; that does not establish that the recipient answered. This path does not invoke or automate Phone Link.

MAP inbox metadata could be read. An SMS PushMessage was accepted by the phone, but the user observed a sending failure and manually retried on the phone before it succeeded. The application did not automatically resend. The reason for the initial failure, including any possible lock-screen effect, remains unverified. Verification-code parsing and authorization have synthetic coverage; real iPhone message-body compatibility has not been demonstrated.

## Where audio stops

| Layer | Observation | Interpretation |
| --- | --- | --- |
| Direct HFP control | RFCOMM handshake, answer and hang-up worked | Call control is available on the tested device |
| Direct HFP audio | No implemented SCO/eSCO PCM backend | AT command success does not provide audio samples |
| Packaged desktop telephony experiment, October 27 | Access reported Allowed; registration remained false; ConnectAsync returned 0x80070005; zero PhoneLine objects | Windows telephone registration did not succeed in that experiment |
| Separate UWP experiment, October 28 | Foreground, STA and AppContainer confirmed; ordinary phoneCall consent allowed; transport RequestAccessAsync returned DeniedBySystem (3) | The transport gate rejected access; RegisterApp and ConnectAsync were not invoked in this run |
| Audio endpoints | Zero matching CoreAudio and WinRT input/output endpoints for the target phone | No phone-specific endpoint was available to open |
| Realtime | Local fake WebSocket and synthetic PCM checks passed | No real phone audio or end-to-end AI call was tested |

The endpoint diagnostic matched the target phone's container identity. It reported zero matching endpoints both during the October 20 answered test call and at idle on October 28. The machine's unrelated microphone and speakers were not treated as telephone audio.

The October 28 DeniedBySystem result is an access-status value, not a ConnectAsync HRESULT from that run. Keep it separate from the earlier desktop experiment's 0x80070005 result.

Microsoft HFP binaries were found in DriverStore. That finding does not establish that the phone has a usable audio endpoint. The experimental driver in this repository only queries capabilities and state; it has not been signed, installed or loaded, and its audio operations are not implemented.

## What the evidence does not establish

- It does not prove that a Microsoft application allowlist is the sole cause.
- It does not prove that a custom kernel driver is necessary.
- It does not prove that all Windows user-mode audio routes are unavailable.
- It does not prove that changing the phone lock state, ordinary privacy switch or thread apartment will solve the transport gate. Foreground STA/AppContainer and allowed phoneCall consent were already tested.
- It does not prove that an audio endpoint, if discovered, will expose both directions of the same call. Capture and transmission still need separate verification.

## Entry points for contributors

| Area | Files |
| --- | --- |
| RFCOMM, AT and call state | `DirectHfp/WindowsHfpAtTransport.cs`, `DirectHfp/HfpAtChannel.cs`, `DirectHfp/DirectHfpClient.cs` |
| Windows telephone transport | `Telephony/WindowsTelephonyService.cs`, `Telephony/PhoneCapabilityDiagnostics.cs`, `Packaging/` |
| Matching phone audio endpoints | `Audio/PhoneAudioRouteDiagnostics.cs` |
| Audio backend contract | `Audio/IPhoneCallAudio.cs`, `Audio/PhoneCallAudioModels.cs` |
| Intentionally unavailable default | `Audio/UnavailablePhoneCallAudio.cs` |
| Audio/session lifecycle | `Voice/PhoneConversationCoordinator.cs` |
| Realtime adapter | `Realtime/OpenAiRealtimeSession.cs`, `Realtime/README.md` |
| Optional capability-only kernel experiment | `Driver/README.md` |

## Useful reproduction reports

1. Record Windows build, iOS version, Bluetooth adapter/driver version, application package type, and declared capabilities. Remove personal device identifiers.
2. Read `phone_status`, `hfp_diagnostics`, `telephony_status` and `telephony_capability_diagnostics`. Treat general capability checks, transport-specific access, registration and connection as separate results.
3. With permission for a particular test call, exercise the direct HFP path and read `call_status`. Do not run competing system and direct HFP connection attempts concurrently without an explicit experiment design.
4. Run `audio_route_diagnostics` with the current transport key before and during that call. Report counts and error codes, not device addresses or unrelated microphone content. This diagnostic does not open audio devices and always leaves verifiedDuplex false.
5. For a proposed audio backend, demonstrate that incoming samples come from the remote caller and outgoing test samples reach that same caller. Report sample format, cancellation, hang-up cleanup and measured latency. Merely opening a local microphone or hearing sound from a PC speaker is insufficient.
6. Integrate Realtime only after the phone-specific duplex path works. Keep recordings and transcripts out of commits and public issue attachments.

A useful contribution may be a documented Windows audio route, a separate supported backend, or a reproducible explanation of the transport denial. The current default remains `not_ready` until such a backend has been implemented and verified.


## Draft channel-only experiment

See [the opt-in native qualification path](../Driver/README.md#draft-incoming-channel-qualification-experiment). The ordinary build and verified-duplex gate remain unchanged; successful channel establishment is not PCM verification.
