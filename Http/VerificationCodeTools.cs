using System.Text.Json;
using DarkHoney.PhoneMcpBridge.Bluetooth;
using DarkHoney.PhoneMcpBridge.Security;

namespace DarkHoney.PhoneMcpBridge.Http;

internal sealed partial class McpHttpServer
{
    private readonly SensitiveReadAuthorizationStore _sensitiveReads = new();

    private async Task<object> HandleVerificationCodeAsync(
        JsonElement id, string name, JsonElement arguments, CancellationToken cancellationToken)
    {
        try
        {
            var handle = RequiredHex(arguments, "messageHandle", 16);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            if (name == "prepare_verification_code_read")
            {
                var preview = await _pairing.PrepareMessageReadAsync(handle, deadline.Token);
                if (!preview.Succeeded)
                    return JsonRpcResult(id, ToolResult(new { state = "not_prepared", error = preview.ErrorCode }, true));
                var previewPhoneKey = preview.PhoneKey!.ToUpperInvariant();
                var previewFingerprint = preview.MetadataFingerprint!.ToUpperInvariant();
                var binding = VerificationReadBinding(previewPhoneKey, handle, previewFingerprint);
                return JsonRpcResult(id, ToolResult(new
                {
                    state = "prepared",
                    messageHandle = handle,
                    phoneKey = previewPhoneKey,
                    metadataFingerprint = previewFingerprint,
                    sourceSenderSuffix = preview.Message!.SenderAddressSuffix,
                    receivedAtRaw = preview.Message.Timestamp,
                    confirmationToken = _sensitiveReads.Prepare(binding),
                    expiresInSeconds = 60,
                    bodyRead = false,
                    message = "仅准备指定短信的取码预览。客户端须取得用户当前会话的明确取码请求后再执行；授权只能消费一次，不自动填写或转发。"
                }));
            }

            var phoneKey = RequiredHex(arguments, "phoneKey", 64);
            var fingerprint = RequiredHex(arguments, "metadataFingerprint", 64);
            var token = RequiredString(arguments, "confirmationToken");
            _sensitiveReads.Consume(token, VerificationReadBinding(phoneKey, handle, fingerprint));
            var message = await _pairing.ReadAuthorizedMessageAsync(phoneKey, handle, fingerprint, deadline.Token);
            if (!message.Succeeded || message.Body is null || message.Message is null)
                return JsonRpcResult(id, ToolResult(new
                {
                    state = "not_read",
                    error = message.ErrorCode ?? "message_body_unavailable",
                    authorizationConsumed = true,
                    autoRetry = false
                }, true));
            var extraction = VerificationCodeExtractor.Extract(message.Body);
            return JsonRpcResult(id, ToolResult(new
            {
                state = extraction.State,
                code = extraction.Code,
                error = extraction.ErrorCode,
                sourceSenderSuffix = message.Message.SenderAddressSuffix,
                receivedAtRaw = message.Message.Timestamp,
                validityVerified = false,
                authorizationConsumed = true,
                resultCached = false,
                bodySuppressed = true,
                markReadRequested = false,
                autoFillOrForward = false
            }, extraction.State != "found"));
        }
        catch (ArgumentException)
        {
            return JsonRpcError(id, -32602, "Invalid message identity, or read authorization missing, consumed, mismatched or expired.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return JsonRpcResult(id, ToolResult(new { state = "unknown", error = "verification_read_timeout", autoRetry = false }, true));
        }
    }

    private static string VerificationReadBinding(string phoneKey, string handle, string fingerprint) =>
        "read_verification_code\0" + phoneKey + "\0" + handle + "\0" + fingerprint;

    private static string RequiredHex(JsonElement arguments, string property, int length)
    {
        var value = RequiredString(arguments, property);
        if (value.Length != length || !value.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid hex identity.");
        return value.ToUpperInvariant();
    }
}
