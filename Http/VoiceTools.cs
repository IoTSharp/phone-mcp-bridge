using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Audio;
using DarkHoney.PhoneMcpBridge.Realtime;

namespace DarkHoney.PhoneMcpBridge.Http;

internal sealed partial class McpHttpServer
{
    private async Task<object> HandleScoDriverDiagnosticsAsync(JsonElement id, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var diagnostic = await _scoDriverDiagnostics.GetStatusAsync(deadline.Token).WaitAsync(deadline.Token);
            return JsonRpcResult(id, ToolResult(new
            {
                diagnostic,
                readOnly = true,
                phoneLinkDependency = false
            }));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return JsonRpcResult(id, ToolResult(new
            {
                state = "unknown",
                error = "sco_driver_diagnostics_timeout",
                verifiedDuplex = false,
                audioReadOrWritten = false,
                readOnly = true
            }, true));
        }
    }

    private async Task<object> HandleAudioRouteDiagnosticsAsync(JsonElement id, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            var transportKey = RequiredString(arguments, "transportKey");
            var before = _directHfp.GetSnapshot();
            if (!before.Connected || !before.ServiceLevelConnected || before.ConnectionKey != transportKey)
                return JsonRpcResult(id, ToolResult(new { state = "not_ready", error = "target_connection_not_ready" }, true));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var diagnostic = await new PhoneAudioRouteDiagnostics().ProbeAsync("iPhone", transportKey, deadline.Token).WaitAsync(deadline.Token);
            var after = _directHfp.GetSnapshot();
            if (!after.Connected || !after.ServiceLevelConnected || after.ConnectionKey != transportKey)
                return JsonRpcResult(id, ToolResult(new { state = "unknown", error = "target_connection_changed", verifiedDuplex = false }, true));

            return JsonRpcResult(id, ToolResult(new
            {
                diagnostic,
                callStateBefore = before.CallState,
                callStateAfter = after.CallState,
                sameTrackedCall = before.CurrentOperationId == after.CurrentOperationId,
                verifiedDuplex = false,
                readOnly = true
            }));
        }
        catch (ArgumentException ex) { return JsonRpcError(id, -32602, ex.Message); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return JsonRpcResult(id, ToolResult(new { state = "unknown", error = "audio_route_diagnostics_timeout", verifiedDuplex = false }, true));
        }
    }

    private async Task<object> HandleVoiceAsync(JsonElement id, string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            var operationId = RequiredString(arguments, "operationId");
            var transportKey = RequiredString(arguments, "transportKey");
            var phone = _directHfp.GetSnapshot();
            if (!phone.Connected || !phone.ServiceLevelConnected || phone.CallState != "connected" ||
                phone.CurrentOperationId != operationId || phone.ConnectionKey != transportKey)
                return JsonRpcResult(id, ToolResult(new { state = "not_ready", error = "tracked_call_not_connected" }, true));
            var route = _callAudio.GetStatus();
            if (!route.CallerAudioAvailable || !route.AiAudioAvailable)
                return JsonRpcResult(id, ToolResult(new { state = "not_ready", error = route.ErrorCode ?? "phone_duplex_audio_unverified" }, true));

            var model = Environment.GetEnvironmentVariable("DARKHONEY_REALTIME_MODEL")?.Trim();
            if (string.IsNullOrWhiteSpace(model))
                return JsonRpcResult(id, ToolResult(new { state = "not_ready", error = "realtime_model_not_configured" }, true));
            var instructions = Environment.GetEnvironmentVariable("DARKHONEY_REALTIME_INSTRUCTIONS") ??
                "你是AI电话助手。用简洁自然的中文交流，介绍自己的AI助手身份；不能确认的信息应说明尚未核实。";
            var binding = transportKey + "\0" + model + "\0" + instructions;
            if (name == "prepare_ai_conversation") return JsonRpcResult(id, ToolResult(new
            {
                state = "prepared", operationId, transportKey, model,
                confirmationToken = _confirmations.Prepare("start_ai_conversation", operationId, binding), expiresInSeconds = 300,
                message = "客户端取得本次通话上传音频和AI发声的用户授权后再执行；不会保存音频或转写。"
            }));

            var token = RequiredString(arguments, "confirmationToken");
            var result = await _confirmations.ExecuteAsync(token, "start_ai_conversation", operationId, binding, async () =>
            {
                var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? string.Empty;
                return await _conversation.StartAsync(operationId, transportKey, new RealtimeSessionOptions
                {
                    Endpoint = new Uri("wss://api.openai.com/v1/realtime"),
                    Model = model,
                    Instructions = instructions,
                    Vad = new ServerVadOptions { InterruptResponse = false }
                }, apiKey, cancellationToken);
            });
            return JsonRpcResult(id, ToolResult(result,
                result is not Voice.PhoneConversationStatus { State: "active", RealtimeConnected: true }));
        }
        catch (ArgumentException ex) { return JsonRpcError(id, -32602, ex.Message); }
    }
}
