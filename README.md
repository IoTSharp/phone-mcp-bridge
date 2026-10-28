# Phone MCP Bridge

Phone MCP Bridge is an experimental Windows tray application that exposes a local HTTP MCP server for phone connectivity experiments.

The project started as an iPhone Bluetooth bridge. It implements Bluetooth discovery, MAP SMS metadata and sending, PBAP/MAP service discovery, and a user-mode HFP RFCOMM control path. It also contains guarded interfaces for Windows telephony diagnostics and OpenAI Realtime integration.

The project does **not** use or automate Windows Phone Link.

## Current status

The following parts have been exercised on Windows with a paired iPhone:

- Bluetooth device discovery and pairing flow.
- Fresh SDP discovery for HFP, MAP and PBAP services.
- HFP RFCOMM service-level handshake and AT call control.
- User-authorized dial, answer and hang-up state tracking.
- MAP inbox metadata reads and one-shot SMS submission authorization.
- Local loopback HTTP MCP transport with bearer-token authentication.
- Realtime WebSocket adapter tests using a local fake server.

The iPhone audio path is still incomplete. The current HFP implementation controls calls over RFCOMM but does not provide a verified SCO/eSCO PCM path. Windows telephone transport registration also remains system-dependent. Realtime startup is deliberately refused until the same call has a verified bidirectional audio route.

**Help wanted:** see [the audio investigation and reproduction guide](docs/audio-investigation.md) for observed results, unresolved questions and the relevant code. The latest local evidence is dated October 28, 2026; these observations do not establish a limitation on every Windows/iPhone combination.

The `Driver/` directory contains an unsigned, experimental KMDF capability probe. It is not required to build or run the tray application and does not claim to provide working telephone audio.

## Architecture

```text
iPhone Bluetooth services
        |
        +-- SDP / pairing
        +-- MAP / PBAP       -> SMS and phone metadata
        +-- HFP RFCOMM       -> call control
        +-- SCO/eSCO or Windows audio route (not yet verified)
                                      |
                              PCM audio backend
                                      |
                              OpenAI Realtime adapter
                                      |
                              Local HTTP MCP server
```

The code keeps call control, audio routing and Realtime transport as separate contracts. This makes it possible to replace the iPhone Bluetooth backend with a cellular voice modem or another supported audio device without changing the MCP surface.

## MCP endpoint

The tray process listens on loopback by default:

```text
http://127.0.0.1:8765/mcp
```

`/health` is anonymous. `/mcp` requires the bearer token copied from the tray menu. The token is generated locally and stored using Windows DPAPI. The server is not intended to be exposed directly to a LAN or the public Internet.

Available tool groups include:

- Bluetooth and phone status diagnostics.
- MAP SMS metadata, one-shot SMS send authorization and verification-code extraction.
- HFP call preparation, dialing, answering and hang-up.
- Audio-route and Windows telephony diagnostics.
- Guarded Realtime session preparation and lifecycle controls.

Tool results distinguish requested, accepted, sent, delivered and verified states. A successful control command is not reported as verified audio or message delivery.

## Build

Requirements:

- Windows 11 with Bluetooth support.
- .NET 10 SDK.
- Windows SDK 22621 or later.

Build the tray application:

```powershell
dotnet build .\PhoneMcpBridge.csproj
```

Run it locally:

```powershell
dotnet run --project .\PhoneMcpBridge.csproj
```

The application creates its local token under the current user's local application data directory. Do not copy that token into source files, issue reports or logs.

## Verification scripts

The scripts under `tools/` and `Realtime/` compile focused temporary test harnesses and use synthetic data or loopback transports. They do not contact OpenAI or save phone message bodies.

```powershell
pwsh -NoProfile -File .\tools\Verify-MapReceiving.ps1
pwsh -NoProfile -File .\tools\Verify-SensitiveMessageRead.ps1
pwsh -NoProfile -File .\tools\Verify-VerificationCodeTools.ps1
pwsh -NoProfile -File .\Realtime\Verify-RealtimeAdapter.ps1
pwsh -NoProfile -File .\Realtime\Verify-ConversationCoordinator.ps1
```

The SCO driver scripts require a separately installed Visual C++/WDK toolchain. They only build and validate the experimental contract; they do not install a driver or change Secure Boot, Memory Integrity or other system security settings.

## Realtime boundary

`OpenAiRealtimeSession` accepts an endpoint, model, instructions, an in-memory API key and PCM callbacks from its caller. It does not open a microphone, choose a speaker, persist credentials, save transcripts or start a call by itself.

The caller must provide an actual audio backend for the tracked phone call. The default backend is intentionally unavailable, and the MCP layer refuses to start Realtime when audio is missing, unverified or belongs to a different call.

## Contributing

Useful contributions include:

- Reproducible HFP SCO/eSCO or modem audio backends with public documentation.
- Windows and Linux cellular voice-modem adapters that expose SMS, call control and bidirectional PCM.
- Reproducible diagnostics for Windows telephone transport registration and audio endpoint creation.
- Interoperability reports for specific phones, carriers, Bluetooth controllers and modem firmware.

Please remove phone numbers, message bodies, access tokens, cookies, API keys and private system paths from reports and patches. Reproduction steps should use synthetic numbers and messages.

## License

This project is released under the MIT License. See [LICENSE](LICENSE).
