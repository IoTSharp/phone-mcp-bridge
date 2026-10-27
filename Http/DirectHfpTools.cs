using System.Text.Json;
using DarkHoney.PhoneMcpBridge.DirectHfp;

namespace DarkHoney.PhoneMcpBridge.Http;

internal sealed partial class McpHttpServer
{
    private readonly DirectHfpClient _directHfp = new();

    private async Task<object> HandleDirectHfpAsync(JsonElement id, string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            if (name is "hfp_connect" or "connect_phone")
            {
                var status = await _directHfp.ConnectAsync("iPhone", cancellationToken);
                return JsonRpcResult(id, ToolResult(status, !status.ServiceLevelConnected));
            }
            if (name == "hfp_status")
                return JsonRpcResult(id, ToolResult(await _directHfp.GetStatusAsync(false, cancellationToken)));

            if (name is "call_status" or "prepare_hangup" or "hangup_call")
            {
                var operationId = RequiredString(arguments, "operationId");
                var call = _directHfp.GetOperationStatus(operationId);
                if (call is null) throw new ArgumentException("Unknown direct HFP call operation.");
                if (name == "call_status")
                {
                    await _directHfp.GetStatusAsync(true, cancellationToken);
                    return JsonRpcResult(id, ToolResult(_directHfp.GetOperationStatus(operationId)!));
                }
                var current = _directHfp.GetSnapshot();
                if (name == "prepare_hangup")
                {
                    if (current.CurrentOperationId != operationId || current.ConnectionKey != call.ConnectionKey)
                        throw new ArgumentException("Only the current tracked call can be ended.");
                    return JsonRpcResult(id, ToolResult(new
                    {
                        state = "prepared", operationId,
                        confirmationToken = _confirmations.Prepare("hangup_call", operationId, call.ConnectionKey ?? string.Empty), expiresInSeconds = 300
                    }));
                }
                var token = RequiredString(arguments, "confirmationToken");
                // The original call's connection is stable even after it ends or
                // another call arrives. Replays must return the first result;
                // first execution still rechecks the live binding inside HFP.
                var result = await _confirmations.ExecuteAsync(token, "hangup_call", operationId, call.ConnectionKey ?? string.Empty,
                    async () => await _directHfp.HangupAsync(token, cancellationToken, operationId, call.ConnectionKey));
                return JsonRpcResult(id, ToolResult(result, DirectActionFailed(result)));
            }

            var snapshot = _directHfp.GetSnapshot();
            var transportKey = RequiredString(arguments, "transportKey");
            if (name is "prepare_answer" or "answer_call")
            {
                var operationId = RequiredString(arguments, "operationId");
                if (name == "prepare_answer")
                {
                    if (!snapshot.ServiceLevelConnected || !snapshot.CommandStreamSynchronized || snapshot.ConnectionKey != transportKey ||
                        snapshot.CurrentOperationId != operationId || snapshot.CallState != "incoming")
                        throw new ArgumentException("The prepared incoming call is no longer current.");
                    return JsonRpcResult(id, ToolResult(new
                    {
                        state = "prepared", operationId, transportKey,
                        confirmationToken = _confirmations.Prepare("answer_call", operationId, transportKey), expiresInSeconds = 300
                    }));
                }
                var token = RequiredString(arguments, "confirmationToken");
                var result = await _confirmations.ExecuteAsync(token, "answer_call", operationId, transportKey,
                    async () => await _directHfp.AnswerAsync(token, cancellationToken, operationId, transportKey));
                return JsonRpcResult(id, ToolResult(result, DirectActionFailed(result)));
            }

            var recipient = RequiredString(arguments, "recipient");
            ValidateRecipient(recipient);
            if (name == "prepare_call")
            {
                if (!snapshot.ServiceLevelConnected || !snapshot.CommandStreamSynchronized || snapshot.ConnectionKey != transportKey)
                    throw new ArgumentException("The prepared direct HFP connection is not ready or changed.");
                return JsonRpcResult(id, ToolResult(new
                {
                    state = "prepared", recipient, transportKey,
                    confirmationToken = _confirmations.Prepare("dial_number", recipient, transportKey), expiresInSeconds = 300,
                    backend = "direct_hfp", phoneLinkDependency = false,
                    message = "仅预览。客户端取得用户对目标手机及号码的授权后可调用 dial_number 一次；通话音频需独立验证。"
                }));
            }
            var confirmation = RequiredString(arguments, "confirmationToken");
            var dial = await _confirmations.ExecuteAsync(confirmation, "dial_number", recipient, transportKey,
                async () => await _directHfp.DialAsync(recipient, confirmation, cancellationToken, transportKey));
            return JsonRpcResult(id, ToolResult(dial, DirectActionFailed(dial)));
        }
        catch (ArgumentException ex) { return JsonRpcError(id, -32602, ex.Message); }
    }

    private static bool DirectActionFailed(object result) =>
        result is not DirectHfpActionResult { RequestSubmitted: true, Error: null } ||
        result is DirectHfpActionResult { State: "unknown" or "failed" or "rejected" };
}
