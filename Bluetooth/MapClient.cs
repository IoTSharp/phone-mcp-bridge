using System.Buffers.Binary;
using System.Text;
using System.Xml;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

/// <summary>
/// Bluetooth MAP client. Public list reads return metadata only. PushMessage is an
/// explicit single attempt and is never automatically retried.
/// </summary>
internal sealed partial class MapClient
{
    private const byte ObexConnect = 0x80;
    private const byte ObexDisconnect = 0x81;
    private const byte ObexGetFinal = 0x83;
    private const byte ObexSetPath = 0x85;
    private const byte ObexSuccess = 0xA0;
    private const byte ObexContinue = 0x90;
    private const byte ObexBadRequest = 0xC0;
    private const byte HeaderConnectionId = 0xCB;
    private const byte HeaderName = 0x01;
    private const byte HeaderType = 0x42;
    private const byte HeaderBody = 0x48;
    private const byte HeaderEndOfBody = 0x49;
    private const byte HeaderApplicationParameters = 0x4C;

    private const string FolderListingType = "x-obex/folder-listing";
    private const string MessageListingType = "x-bt/MAP-msg-listing";

    // MAP MAS target UUID, in the byte order used in the OBEX Target header.
    private static readonly byte[] MasTarget =
    [
        0xBB, 0x58, 0x2B, 0x40, 0x42, 0x0C, 0x11, 0xDB,
        0xB0, 0xDE, 0x08, 0x00, 0x20, 0x0C, 0x9A, 0x66
    ];

    private readonly TimeSpan _operationTimeout = TimeSpan.FromSeconds(12);

    public async Task<MapProbeResult> ProbeAsync(
        BluetoothServiceInfo serviceInfo,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(serviceInfo.Profile, "MAP", StringComparison.OrdinalIgnoreCase))
        {
            return MapProbeResult.Failed("提供的蓝牙服务不是 MAP。", null);
        }

        try
        {
            using var session = await OpenSessionAsync(serviceInfo, cancellationToken);
            var folders = await GetFolderListingAsync(session, cancellationToken);
            return new MapProbeResult(
                true,
                serviceInfo.Name,
                serviceInfo.Uuid,
                session.MaxPacketSize,
                session.ConnectionId,
                folders,
                null,
                "MAP OBEX 会话已建立，读取根文件夹列表成功；未修改手机消息状态。" );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MapProbeResult.Failed($"MAP 只读探测失败：{ex.Message}", serviceInfo);
        }
    }

    public async Task<MapMessageReadResult> ReadRecentMessagesAsync(
        BluetoothServiceInfo serviceInfo,
        int limit,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 50);
        if (!string.Equals(serviceInfo.Profile, "MAP", StringComparison.OrdinalIgnoreCase))
        {
            return MapMessageReadResult.Failed("提供的蓝牙服务不是 MAP。", serviceInfo);
        }

        try
        {
            using var session = await OpenSessionAsync(serviceInfo, cancellationToken);

            // Navigation only. SETPATH does not change the phone's messages.
            await SetPathAsync(session, "telecom", cancellationToken);
            await SetPathAsync(session, "msg", cancellationToken);
            var messages = await GetMessageListingAsync(session, "inbox", limit, cancellationToken);

            return new MapMessageReadResult(
                true,
                serviceInfo.Name,
                serviceInfo.Uuid,
                messages,
                false,
                null,
                "只读取 MAP 收件箱列表；未读取短信正文、未修改已读状态、未发送短信。" );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MapMessageReadResult.Failed($"MAP 短信列表读取失败：{ex.Message}", serviceInfo);
        }
    }

    private async Task<MapSession> OpenSessionAsync(
        BluetoothServiceInfo serviceInfo,
        CancellationToken cancellationToken)
    {
        var rfcommService = await RfcommDeviceService.FromIdAsync(serviceInfo.DeviceId)
            .AsTask(cancellationToken)
            ?? throw new InvalidOperationException("Windows 无法重新打开 MAP RFCOMM 服务。");

        var socket = new StreamSocket();
        try
        {
            socket.Control.NoDelay = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_operationTimeout);
            await socket.ConnectAsync(
                    rfcommService.ConnectionHostName,
                    rfcommService.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                .AsTask(timeout.Token);

            var session = new MapSession(socket);
            try
            {
                await SendAsync(session, BuildConnectRequest(), timeout.Token);
                var response = await ReadPacketAsync(session, timeout.Token, connectResponse: true);
                EnsureResponse(response, "OBEX CONNECT");
                if (response.Payload.Length < 4)
                {
                    throw new InvalidDataException("MAP CONNECT 响应缺少版本或最大包长。");
                }

                session.MaxPacketSize = BinaryPrimitives.ReadUInt16BigEndian(response.Payload.AsSpan(2, 2));
                session.ConnectionId = response.Headers
                    .FirstOrDefault(static header => header.Id == HeaderConnectionId)
                    ?.GetUInt32();
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<IReadOnlyList<string>> GetFolderListingAsync(
        MapSession session,
        CancellationToken cancellationToken)
    {
        var appParameters = BuildApplicationParameters(
            (0x01, UInt16Bytes(0x0400)), // MaxListCount
            (0x02, UInt16Bytes(0x0000))); // StartOffset
        var request = BuildGetRequest(session, FolderListingType, null, appParameters);
        var response = await GetCompleteAsync(session, request, cancellationToken);
        var body = response.Body;
        if (body.Length == 0)
        {
            return [];
        }

        return ParseFolderListing(body);
    }

    private async Task<IReadOnlyList<MapMessageSummary>> GetMessageListingAsync(
        MapSession session,
        string folder,
        int limit,
        CancellationToken cancellationToken)
    {
        const uint fields =
            (1u << 1) | // datetime
            (1u << 2) | // sender_name
            (1u << 3) | // sender_addressing
            (1u << 6) | // type
            (1u << 12); // read

        var appParameters = BuildApplicationParameters(
            (0x01, UInt16Bytes((ushort)limit)), // MaxListCount
            (0x02, UInt16Bytes(0)), // StartOffset
            // FilterMessageType is a bit mask where 1 means "filter out";
            // keep GSM SMS (bit 0 clear) and filter CDMA, email, MMS and IM.
            (0x03, new byte[] { 0x1E }),
            (0x10, UInt32Bytes(fields))); // ParameterMask
        var request = BuildGetRequest(session, MessageListingType, folder, appParameters);
        var response = await GetCompleteAsync(session, request, cancellationToken);
        return ParseMessageListing(response.Body);
    }

    private async Task SetPathAsync(MapSession session, string folder, CancellationToken cancellationToken)
    {
        var name = EncodeUnicodeHeader(folder);
        var packet = new List<byte>(16 + name.Length)
        {
            // SetPath flags: bit 1 requests "no create". iPhone rejects a
            // request that leaves folder creation enabled, even for existing
            // MAP folders.
            ObexSetPath, 0, 0, 0x02, 0x00
        };
        if (session.ConnectionId is uint connectionId)
        {
            packet.Add(HeaderConnectionId);
            packet.AddRange(UInt32Bytes(connectionId));
        }
        AddLengthHeader(packet, HeaderName, name);
        WritePacketLength(packet);
        var response = await ExchangeAsync(session, packet.ToArray(), cancellationToken);
        EnsureResponse(response, $"OBEX SETPATH {folder}");
    }

    private static byte[] BuildConnectRequest()
    {
        var packet = new List<byte>(32)
        {
            ObexConnect, 0, 0,
            0x10, // OBEX 1.0
            0x00, // flags
            0x10, 0x00 // max packet length (4096)
        };
        AddLengthHeader(packet, 0x46, MasTarget);
        WritePacketLength(packet);
        return packet.ToArray();
    }

    private static byte[] BuildGetRequest(
        MapSession session,
        string type,
        string? name,
        byte[] appParameters)
    {
        var packet = new List<byte>(128)
        {
            ObexGetFinal, 0, 0
        };
        if (session.ConnectionId is uint connectionId)
        {
            packet.Add(HeaderConnectionId);
            packet.AddRange(UInt32Bytes(connectionId));
        }

        if (name is not null)
        {
            AddLengthHeader(packet, HeaderName, EncodeUnicodeHeader(name));
        }

        AddLengthHeader(packet, HeaderType, Encoding.UTF8.GetBytes(type + "\0"));
        AddLengthHeader(packet, HeaderApplicationParameters, appParameters);
        WritePacketLength(packet);
        return packet.ToArray();
    }

    private static byte[] BuildApplicationParameters(params (byte Tag, byte[] Value)[] values)
    {
        var bytes = new List<byte>();
        foreach (var (tag, value) in values)
        {
            if (value.Length > 255)
            {
                throw new ArgumentOutOfRangeException(nameof(values), "MAP 应用参数过长。");
            }
            bytes.Add(tag);
            bytes.Add((byte)value.Length);
            bytes.AddRange(value);
        }

        return bytes.ToArray();
    }

    private async Task<ObexPacket> GetCompleteAsync(
        MapSession session,
        byte[] firstRequest,
        CancellationToken cancellationToken)
    {
        var response = await ExchangeAsync(session, firstRequest, cancellationToken);
        var body = new List<byte>(response.Body);
        while (response.ResponseCode == ObexContinue)
        {
            var next = BuildGetContinuationRequest(session);
            response = await ExchangeAsync(session, next, cancellationToken);
            body.AddRange(response.Body);
        }

        EnsureResponse(response, "OBEX GET");
        return response with { Body = body.ToArray() };
    }

    private static byte[] BuildGetContinuationRequest(MapSession session)
    {
        var packet = new List<byte>(8)
        {
            ObexGetFinal, 0, 0
        };
        if (session.ConnectionId is uint connectionId)
        {
            packet.Add(HeaderConnectionId);
            packet.AddRange(UInt32Bytes(connectionId));
        }
        WritePacketLength(packet);
        return packet.ToArray();
    }

    private async Task<ObexPacket> ExchangeAsync(
        MapSession session,
        byte[] request,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_operationTimeout);
        await SendAsync(session, request, timeout.Token);
        return await ReadPacketAsync(session, timeout.Token);
    }

    private static async Task SendAsync(MapSession session, byte[] packet, CancellationToken cancellationToken)
    {
        var writer = new DataWriter(session.Socket.OutputStream)
        {
            UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8
        };
        try
        {
            writer.WriteBytes(packet);
            await writer.StoreAsync().AsTask(cancellationToken);
            await writer.FlushAsync().AsTask(cancellationToken);
        }
        finally
        {
            writer.DetachStream();
            writer.Dispose();
        }
    }

    private static async Task<ObexPacket> ReadPacketAsync(
        MapSession session,
        CancellationToken cancellationToken,
        bool connectResponse = false)
    {
        var reader = new DataReader(session.Socket.InputStream)
        {
            InputStreamOptions = InputStreamOptions.Partial
        };
        try
        {
            var prefix = await ReadExactAsync(reader, 3, cancellationToken);
            var length = BinaryPrimitives.ReadUInt16BigEndian(prefix.AsSpan(1, 2));
            if (length < 3 || length > 65535)
            {
                throw new InvalidDataException($"OBEX 响应长度无效：{length}（opcode=0x{prefix[0]:X2}，prefix={Convert.ToHexString(prefix)}）。");
            }

            var payloadLength = length - 3;
            var payload = await ReadExactAsync(reader, payloadLength, cancellationToken);
            var headerOffset = connectResponse ? 4 : 0;
            if (headerOffset > payload.Length)
            {
                throw new InvalidDataException("OBEX CONNECT 响应缺少固定字段。");
            }
            var headers = ParseHeaders(payload, headerOffset, out var body);
            return new ObexPacket(prefix[0], payload, headers, body);
        }
        finally
        {
            reader.DetachStream();
            reader.Dispose();
        }
    }

    private static async Task<byte[]> ReadExactAsync(DataReader reader, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var loaded = await reader.LoadAsync((uint)(count - offset)).AsTask(cancellationToken);
            if (loaded == 0)
            {
                throw new EndOfStreamException("MAP RFCOMM 在 OBEX 响应完成前断开。");
            }

            var read = Math.Min((int)loaded, count - offset);
            var chunk = new byte[read];
            reader.ReadBytes(chunk);
            System.Buffer.BlockCopy(chunk, 0, buffer, offset, read);
            offset += read;
        }

        return buffer;
    }

    private static IReadOnlyList<ObexHeader> ParseHeaders(byte[] payload, int offset, out byte[] body)
    {
        var headers = new List<ObexHeader>();
        var bodyBytes = new List<byte>();
        while (offset < payload.Length)
        {
            var id = payload[offset++];
            var kind = id & 0xC0;
            switch (kind)
            {
                case 0x00:
                case 0x40:
                    if (offset + 2 > payload.Length)
                    {
                        throw new InvalidDataException("OBEX 字节序列头不完整。");
                    }
                    var length = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset, 2));
                    offset += 2;
                    var bytesLength = length - 3;
                    if (length < 3 || offset + bytesLength > payload.Length)
                    {
                        throw new InvalidDataException("OBEX 字节序列头长度无效。");
                    }
                    var value = payload.AsSpan(offset, bytesLength).ToArray();
                    offset += bytesLength;
                    if (id == HeaderBody || id == HeaderEndOfBody)
                    {
                        bodyBytes.AddRange(value);
                    }
                    headers.Add(new ObexHeader(id, value));
                    break;
                case 0x80:
                    if (offset >= payload.Length)
                    {
                        throw new InvalidDataException("OBEX 单字节头不完整。");
                    }
                    headers.Add(new ObexHeader(id, new[] { payload[offset++] }));
                    break;
                case 0xC0:
                    if (offset + 4 > payload.Length)
                    {
                        throw new InvalidDataException("OBEX 四字节头不完整。");
                    }
                    headers.Add(new ObexHeader(id, payload.AsSpan(offset, 4).ToArray()));
                    offset += 4;
                    break;
                default:
                    throw new InvalidDataException($"未知 OBEX 头类型：0x{id:X2}。");
            }
        }

        body = bodyBytes.ToArray();
        return headers;
    }

    private static IReadOnlyList<string> ParseFolderListing(byte[] body)
    {
        var result = new List<string>();
        using var stream = new MemoryStream(body, writable: false);
        using var reader = XmlReader.Create(stream, SafeXmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element &&
                reader.Name.Equals("folder", StringComparison.OrdinalIgnoreCase))
            {
                var name = reader.GetAttribute("name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }
        }
        return result;
    }

    private static IReadOnlyList<MapMessageSummary> ParseMessageListing(byte[] body)
    {
        var result = new List<MapMessageSummary>();
        using var stream = new MemoryStream(body, writable: false);
        using var reader = XmlReader.Create(stream, SafeXmlSettings);
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element ||
                !reader.Name.Equals("msg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var handle = reader.GetAttribute("handle") ?? string.Empty;
            var sender = reader.GetAttribute("sender_addressing");
            var senderName = reader.GetAttribute("sender_name");
            var timestamp = reader.GetAttribute("datetime");
            var type = reader.GetAttribute("type");
            var read = reader.GetAttribute("read");

            result.Add(new MapMessageSummary(
                handle,
                MaskAddress(sender),
                MaskSenderName(senderName),
                timestamp,
                type,
                string.Equals(read, "yes", StringComparison.OrdinalIgnoreCase))
            {
                // Keep a one-way identity over the unmasked source values so
                // same-suffix numbers and truncated names cannot alias.
                SourceIdentityFingerprint = HashMetadataFields(
                    handle.ToUpperInvariant(), sender, senderName, timestamp, type, read)
            });
        }
        return result;
    }

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        // Ignore the iPhone listing DTD and never resolve external resources.
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        MaxCharactersFromEntities = 1024,
        MaxCharactersInDocument = 256 * 1024
    };

    private static string? MaskAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var suffix = trimmed.Length <= 4 ? trimmed : trimmed[^4..];
        return $"…{suffix}";
    }

    private static string? MaskSenderName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var looksLikeNumber = trimmed.Any(char.IsDigit) &&
            trimmed.All(static character => char.IsDigit(character) || character is '+' or '-' or ' ' or '(' or ')');
        if (looksLikeNumber)
        {
            return MaskAddress(trimmed);
        }

        return trimmed.Length <= 16 ? trimmed : $"{trimmed[..16]}…";
    }

    private static byte[] EncodeUnicodeHeader(string value)
    {
        return Encoding.BigEndianUnicode.GetBytes(value + "\0");
    }

    private static byte[] UInt16Bytes(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] UInt32Bytes(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static void AddLengthHeader(List<byte> packet, byte id, byte[] value)
    {
        var length = checked(value.Length + 3);
        if (length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "OBEX 头过长。");
        }

        packet.Add(id);
        packet.Add((byte)(length >> 8));
        packet.Add((byte)length);
        packet.AddRange(value);
    }

    private static void WritePacketLength(List<byte> packet)
    {
        if (packet.Count > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(packet), "OBEX 包过长。");
        }

        packet[1] = (byte)(packet.Count >> 8);
        packet[2] = (byte)packet.Count;
    }

    private static void EnsureResponse(ObexPacket response, string operation)
    {
        if (response.ResponseCode is ObexSuccess or ObexContinue)
        {
            return;
        }

        if (response.ResponseCode == 0xC3)
        {
            throw new InvalidOperationException(
                $"{operation} 被 iPhone 以 OBEX Forbidden (0xC3) 拒绝；请在 iPhone 设置→蓝牙→IPhone→ⓘ 中开启“显示通知”，再重试。" );
        }

        throw new InvalidOperationException($"{operation} 被手机拒绝，OBEX 响应码 0x{response.ResponseCode:X2}。" );
    }

    private sealed class MapSession(StreamSocket socket) : IDisposable
    {
        public StreamSocket Socket { get; } = socket;
        public ushort MaxPacketSize { get; set; } = 4096;
        public uint? ConnectionId { get; set; }

        public void Dispose() => Socket.Dispose();
    }

    private sealed record ObexPacket(
        byte ResponseCode,
        byte[] Payload,
        IReadOnlyList<ObexHeader> Headers,
        byte[] Body);

    private sealed record ObexHeader(byte Id, byte[] Value)
    {
        public uint GetUInt32() => Value.Length == 4
            ? BinaryPrimitives.ReadUInt32BigEndian(Value)
            : throw new InvalidDataException("OBEX 四字节头长度无效。");
    }
}

internal sealed record MapProbeResult(
    bool Succeeded,
    string? ServiceName,
    string? ServiceUuid,
    ushort MaxPacketSize,
    uint? ConnectionId,
    IReadOnlyList<string> Folders,
    string? Error,
    string Message)
{
    public static MapProbeResult Failed(string error, BluetoothServiceInfo? service) =>
        new(false, service?.Name, service?.Uuid, 0, null, [], error, error);
}

internal sealed record MapMessageSummary(
    string Handle,
    string? SenderAddressSuffix,
    string? SenderName,
    string? Timestamp,
    string? Type,
    bool IsRead)
{
    internal string? SourceIdentityFingerprint { get; init; }
}

internal sealed record MapMessageReadResult(
    bool Succeeded,
    string? ServiceName,
    string? ServiceUuid,
    IReadOnlyList<MapMessageSummary> Messages,
    bool BodyAvailable,
    string? Error,
    string Message)
{
    public static MapMessageReadResult Failed(string error, BluetoothServiceInfo? service) =>
        new(false, service?.Name, service?.Uuid, [], false, error, error);
}
