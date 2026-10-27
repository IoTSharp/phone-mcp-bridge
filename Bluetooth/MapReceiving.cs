using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed partial class MapClient
{
    internal const int MaximumMessageBytes = 64 * 1024;
    internal const int MaximumGetResponses = 128;
    private readonly IMapMessageBodySessionFactory? _bodySessionFactory;

    internal MapClient(IMapMessageBodySessionFactory? bodySessionFactory = null) =>
        _bodySessionFactory = bodySessionFactory;

    internal async Task<MapMessageBodyResult> ReadMessageBodyAsync(
        BluetoothServiceInfo serviceInfo, string handle, string expectedMetadataFingerprint,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(serviceInfo.Profile, "MAP", StringComparison.OrdinalIgnoreCase))
            return BodyFailure("invalid_map_service");
        if (!IsCanonicalMessageHandle(handle)) return BodyFailure("invalid_message_handle");
        if (expectedMetadataFingerprint is null || expectedMetadataFingerprint.Length != 64 || !expectedMetadataFingerprint.All(char.IsAsciiHexDigit))
            return BodyFailure("invalid_metadata_fingerprint");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var session = _bodySessionFactory is null
                ? await OpenBodySessionAsync(serviceInfo, deadline.Token)
                : await _bodySessionFactory.OpenAsync(serviceInfo, deadline.Token);
            var before = MatchMessage(await session.GetInboxAsync(deadline.Token), handle);
            deadline.Token.ThrowIfCancellationRequested();
            if (before is null) return BodyFailure("message_not_unique_in_inbox");
            if (!IsSms(before.Type)) return BodyFailure("message_type_not_sms");
            if (!FingerprintsEqual(MetadataFingerprint(before), expectedMetadataFingerprint))
                return BodyFailure("message_metadata_changed");

            var payload = await session.GetMessageAsync(handle.ToUpperInvariant(), deadline.Token);
            BMessageParseResult parsed;
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                parsed = BMessageParser.ParseSms(payload);
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
            if (!parsed.Succeeded) return BodyFailure(parsed.ErrorCode ?? "invalid_bmessage");
            if (parsed.Type != before.Type || parsed.IsRead != before.IsRead)
                return BodyFailure("bmessage_metadata_mismatch");

            // The handle is session-local. Verify the same record before any
            // plaintext can leave this internal method; never set read status.
            var after = MatchMessage(await session.GetInboxAsync(deadline.Token), handle);
            deadline.Token.ThrowIfCancellationRequested();
            if (after is null || !FingerprintsEqual(MetadataFingerprint(after), expectedMetadataFingerprint))
                return BodyFailure("message_metadata_changed_after_read");
            return new("read", true, parsed.Body, after, null);
        }
        catch (OperationCanceledException)
        {
            return BodyFailure(cancellationToken.IsCancellationRequested ? "cancelled" : "message_read_timeout");
        }
        catch (MapBodyProtocolException ex) { return BodyFailure(ex.Code); }
        catch { return BodyFailure("message_read_failed"); }
    }

    internal static string MetadataFingerprint(MapMessageSummary message) => HashMetadataFields(
        message.Handle.ToUpperInvariant(), message.SenderAddressSuffix, message.SenderName,
        message.Timestamp, message.Type, message.IsRead ? "yes" : "no", message.SourceIdentityFingerprint);

    private static string HashMetadataFields(params string?[] fields)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields)
        {
            var bytes = field is null ? null : Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes?.Length ?? -1);
            hash.AppendData(length);
            if (bytes is not null) hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool FingerprintsEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));

    private static bool IsCanonicalMessageHandle(string? handle) =>
        handle is { Length: 16 } && handle.All(char.IsAsciiHexDigit);

    private static bool IsSms(string? type) => type is "SMS_GSM" or "SMS_CDMA";

    private static MapMessageSummary? MatchMessage(IReadOnlyList<MapMessageSummary> messages, string handle)
    {
        var matching = messages.Where(message => string.Equals(message.Handle, handle, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    private static MapMessageBodyResult BodyFailure(string code) => new("not_read", false, null, null, code);

    private async Task<IMapMessageBodySession> OpenBodySessionAsync(BluetoothServiceInfo serviceInfo, CancellationToken cancellationToken)
    {
        var session = await OpenSessionAsync(serviceInfo, cancellationToken);
        try
        {
            await SetPathAsync(session, "telecom", cancellationToken);
            await SetPathAsync(session, "msg", cancellationToken);
            return new NativeBodySession(this, session);
        }
        catch { session.Dispose(); throw; }
    }

    // MAP 1.4.2 sections 5.6 and 6.3.1: no attachment, UTF-8 text,
    // no FractionRequest and no SetMessageStatus/PUT operation.
    internal static byte[] BuildMessageBodyGetRequest(uint? connectionId, string handle)
    {
        if (!IsCanonicalMessageHandle(handle)) throw new MapBodyProtocolException("invalid_message_handle");
        return BuildGetPacket(connectionId, "x-bt/message", handle.ToUpperInvariant(), BuildApplicationParameters(
            (0x0A, new byte[] { 0 }), (0x14, new byte[] { 1 })));
    }

    private static byte[] BuildGetPacket(uint? connectionId, string type, string? name, byte[] parameters)
    {
        var packet = new List<byte> { ObexGetFinal, 0, 0 };
        if (connectionId is uint value) { packet.Add(HeaderConnectionId); packet.AddRange(UInt32Bytes(value)); }
        if (name is not null) AddLengthHeader(packet, HeaderName, EncodeUnicodeHeader(name));
        AddLengthHeader(packet, HeaderType, Encoding.ASCII.GetBytes(type + "\0"));
        AddLengthHeader(packet, HeaderApplicationParameters, parameters);
        WritePacketLength(packet);
        return packet.ToArray();
    }

    internal static async Task<byte[]> CollectMessageGetAsync(
        byte[] firstRequest, byte[] continuationRequest,
        Func<byte[], CancellationToken, Task<MapBodyChunk>> exchange,
        CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        for (var index = 0; index < MaximumGetResponses; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await exchange(index == 0 ? firstRequest : continuationRequest, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.ResponseCode is not (ObexContinue or ObexSuccess))
                throw new MapBodyProtocolException("message_get_rejected");
            if (!response.ValidHeaders || response.EndOfBody != (response.ResponseCode == ObexSuccess))
                throw new MapBodyProtocolException("message_get_invalid_framing");
            if (response.Body.Length > MaximumMessageBytes - body.Length)
                throw new MapBodyProtocolException("message_get_too_large");
            body.Write(response.Body);
            if (response.ResponseCode == ObexSuccess) return body.ToArray();
        }
        throw new MapBodyProtocolException("message_get_continuation_limit");
    }

    private sealed class NativeBodySession(MapClient owner, MapSession session) : IMapMessageBodySession
    {
        public async Task<IReadOnlyList<MapMessageSummary>> GetInboxAsync(CancellationToken cancellationToken)
        {
            const uint fields = (1u << 1) | (1u << 2) | (1u << 3) | (1u << 6) | (1u << 12);
            var parameters = BuildApplicationParameters((0x01, UInt16Bytes(50)), (0x02, UInt16Bytes(0)),
                (0x03, new byte[] { 0x1E }), (0x10, UInt32Bytes(fields)));
            var payload = await ReadAsync(BuildGetPacket(session.ConnectionId, MessageListingType, "inbox", parameters), cancellationToken);
            return ParseMessageListing(payload);
        }

        public Task<byte[]> GetMessageAsync(string handle, CancellationToken cancellationToken) =>
            ReadAsync(BuildMessageBodyGetRequest(session.ConnectionId, handle), cancellationToken);

        private Task<byte[]> ReadAsync(byte[] first, CancellationToken cancellationToken) => CollectMessageGetAsync(
            first, BuildGetContinuationRequest(session), async (packet, token) =>
            {
                var response = await owner.ExchangeAsync(session, packet, token);
                var bodyHeaders = response.Headers.Where(header => header.Id is HeaderBody or HeaderEndOfBody).ToArray();
                var valid = bodyHeaders.Length > 0 && bodyHeaders.Count(header => header.Id == HeaderEndOfBody) <= 1 &&
                    !bodyHeaders.Take(Math.Max(0, bodyHeaders.Length - 1)).Any(header => header.Id == HeaderEndOfBody);
                // Unrequested fraction delivery means this is not a complete SMS.
                foreach (var header in response.Headers.Where(header => header.Id == HeaderApplicationParameters))
                {
                    for (var offset = 0; offset < header.Value.Length;)
                    {
                        if (offset + 2 > header.Value.Length) { valid = false; break; }
                        var tag = header.Value[offset++];
                        var length = header.Value[offset++];
                        if (offset + length > header.Value.Length || tag == 0x16) { valid = false; break; }
                        offset += length;
                    }
                }
                return new(response.ResponseCode, response.Body,
                    bodyHeaders.LastOrDefault()?.Id == HeaderEndOfBody, valid);
            }, cancellationToken);

        public void Dispose() => session.Dispose();
    }
}

internal sealed record MapMessageBodyResult(string State, bool Succeeded, string? Body, MapMessageSummary? Message, string? ErrorCode);
internal sealed record MapBodyChunk(byte ResponseCode, byte[] Body, bool EndOfBody, bool ValidHeaders = true);
internal sealed class MapBodyProtocolException(string code) : Exception("MAP body protocol rejected") { internal string Code { get; } = code; }
internal interface IMapMessageBodySession : IDisposable
{
    Task<IReadOnlyList<MapMessageSummary>> GetInboxAsync(CancellationToken cancellationToken);
    Task<byte[]> GetMessageAsync(string handle, CancellationToken cancellationToken);
}
internal interface IMapMessageBodySessionFactory
{
    Task<IMapMessageBodySession> OpenAsync(BluetoothServiceInfo serviceInfo, CancellationToken cancellationToken);
}
