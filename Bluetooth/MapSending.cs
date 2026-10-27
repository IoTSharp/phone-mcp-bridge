using System.Text;
using System.Text.RegularExpressions;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed partial class MapClient
{
    public async Task<MapSendResult> SendSmsAsync(
        BluetoothServiceInfo serviceInfo,
        string recipient,
        string body,
        CancellationToken cancellationToken = default)
    {
        var attempted = false;
        var accepted = false;
        string? handle = null;
        try
        {
            // All validation is complete before the first side effect.
            var bMessage = EncodeSms(recipient, body);
            using var session = await OpenSessionAsync(serviceInfo, cancellationToken);
            await SetPathAsync(session, "telecom", cancellationToken);
            await SetPathAsync(session, "msg", cancellationToken);
            var packet = BuildPushRequest(session, bMessage);
            if (packet.Length > session.MaxPacketSize)
            {
                return new("not_sent", false, false, null,
                    "短信超出当前手机单个 OBEX 包的容量；未发送。", null);
            }

            // A failure after this point is ambiguous; callers must not retry.
            attempted = true;
            var response = await ExchangeAsync(session, packet, cancellationToken);
            if (response.ResponseCode == ObexContinue)
            {
                return new("unknown", false, false, null,
                    "手机要求继续传输，但当前最终包已提交；状态未知，请勿重发。", "unexpected_continue");
            }
            if (response.ResponseCode != ObexSuccess)
            {
                return new("rejected", false, false, null,
                    "手机拒绝了短信提交；未自动重试。", $"obex_0x{response.ResponseCode:X2}");
            }

            accepted = true;
            var name = response.Headers.FirstOrDefault(static header => header.Id == HeaderName);
            handle = name is null ? null : Encoding.BigEndianUnicode.GetString(name.Value).TrimEnd('\0');
            if (string.IsNullOrWhiteSpace(handle))
            {
                return new("accepted", true, false, null,
                    "手机已接受短信提交，但未返回消息句柄；送达状态未知，请勿直接重发。", null);
            }

            // A GET does not change read state. A matching handle proves the
            // phone retained the message in Sent; it is not a delivery receipt.
            var sent = await GetMessageListingAsync(session, "sent", 20, cancellationToken);
            var verified = sent.Any(message => SameHandle(message.Handle, handle));
            return new(verified ? "sent_confirmed" : "accepted", true, verified, handle,
                verified
                    ? "手机已接受提交，并在已发送列表中回读到对应消息；收件方送达未验证。"
                    : "手机已接受提交，已发送列表尚未回读到对应消息；请勿直接重发。", null);
        }
        catch (Exception ex)
        {
            // Error messages deliberately omit body, recipient and raw packets.
            var state = accepted ? "accepted" : attempted ? "unknown" : "not_sent";
            return new(state, accepted, false, handle,
                accepted
                    ? "手机已接受短信提交，但后续回读失败；请勿直接重发。"
                    : attempted
                        ? "短信提交结果未知；禁止自动重发，请先核手机已发送记录。"
                        : "短信提交前失败，未执行发送。",
                ex is OperationCanceledException ? "timeout_or_cancelled" : $"{ex.GetType().Name}:0x{ex.HResult:X8}");
        }
    }

    public Task<MapSendResult> VerifySentAsync(BluetoothServiceInfo serviceInfo, string handle, CancellationToken cancellationToken)
    {
        if (handle.Length is < 1 or > 16 || !handle.All(Uri.IsHexDigit))
            return Task.FromResult(new MapSendResult("unknown", false, false, null,
                "消息句柄无效，无法确认实际发送状态；请在手机中核对，禁止自动重发。", "invalid_handle"));

        // MAP handles are not guaranteed to survive a connection. Without
        // persistent-handle and database-identifier support, a fresh session
        // could match an unrelated message with the same numeric handle.
        return Task.FromResult(new MapSendResult("unknown", false, false, handle,
            "跨蓝牙会话的消息句柄尚未验证，无法确认实际发送状态；请在手机中核对，禁止自动重发。",
            "cross_session_handle_unverified"));
    }

    private static bool SameHandle(string left, string right) =>
        string.Equals(left.TrimStart('0'), right.TrimStart('0'), StringComparison.OrdinalIgnoreCase);

    private static byte[] EncodeSms(string recipient, string body)
    {
        if (recipient.Length is < 3 or > 16 ||
            !recipient.TrimStart('+').All(char.IsAsciiDigit) ||
            recipient.Count(static character => character == '+') > (recipient.StartsWith('+') ? 1 : 0))
        {
            throw new ArgumentException("Invalid recipient.", nameof(recipient));
        }
        if (string.IsNullOrWhiteSpace(body) || body.Length > 480 || body.Contains('\0'))
        {
            throw new ArgumentException("Invalid SMS body.", nameof(body));
        }

        var escaped = Regex.Replace(body.ReplaceLineEndings("\r\n"), @"(?m)^(?=/*END:MSG)", "/");
        var content = $"BEGIN:MSG\r\n{escaped}\r\nEND:MSG\r\n";
        var length = Encoding.UTF8.GetByteCount(content);
        return Encoding.UTF8.GetBytes(
            "BEGIN:BMSG\r\nVERSION:1.0\r\nSTATUS:UNREAD\r\nTYPE:SMS_GSM\r\nFOLDER:\r\n" +
            "BEGIN:BENV\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nN:\r\nTEL:" + recipient + "\r\nEND:VCARD\r\n" +
            "BEGIN:BBODY\r\nCHARSET:UTF-8\r\nLENGTH:" + length + "\r\n" + content +
            "END:BBODY\r\nEND:BENV\r\nEND:BMSG\r\n");
    }

    private static byte[] BuildPushRequest(MapSession session, byte[] message)
    {
        var packet = new List<byte>(message.Length + 80) { 0x82, 0, 0 };
        if (session.ConnectionId is uint connectionId)
        {
            packet.Add(HeaderConnectionId);
            packet.AddRange(UInt32Bytes(connectionId));
        }
        AddLengthHeader(packet, HeaderType, Encoding.ASCII.GetBytes("x-bt/message\0"));
        AddLengthHeader(packet, HeaderName, EncodeUnicodeHeader("outbox"));
        AddLengthHeader(packet, HeaderApplicationParameters, BuildApplicationParameters(
            (0x0B, new byte[] { 0 }), // Transparent: retain Sent copy
            (0x0C, new byte[] { 0 }), // Retry: disabled
            (0x14, new byte[] { 1 }))); // Charset: UTF-8
        AddLengthHeader(packet, HeaderEndOfBody, message);
        WritePacketLength(packet);
        return packet.ToArray();
    }
}

internal sealed record MapSendResult(
    string State,
    bool Accepted,
    bool SentFolderVerified,
    string? MessageHandle,
    string Message,
    string? Error)
{
    public bool DeliveryConfirmed => false;
}
