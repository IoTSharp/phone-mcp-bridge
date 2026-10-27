using System.Buffers.Binary;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

/// <summary>Reads only RFCOMM protocol descriptors from an SDP data-element tree.</summary>
internal static class SdpRfcommChannelParser
{
    public static IReadOnlyList<int> ReadChannels(ReadOnlySpan<byte> bytes)
    {
        var channels = new HashSet<int>();
        var offset = 0;
        while (offset < bytes.Length)
        {
            if (!TryRead(bytes, ref offset, 0, channels, out _)) { break; }
        }
        return channels.Order().ToArray();
    }

    private static bool TryRead(ReadOnlySpan<byte> bytes, ref int offset, int depth,
        HashSet<int> channels, out Element element)
    {
        element = default;
        if (offset >= bytes.Length || depth > 20) { return false; }
        var header = bytes[offset++];
        var type = header >> 3;
        var sizeIndex = header & 7;
        int length;
        if (type == 0) { length = 0; }
        else if (sizeIndex < 5) { length = 1 << sizeIndex; }
        else
        {
            var lengthBytes = 1 << (sizeIndex - 5);
            if (bytes.Length - offset < lengthBytes) { return false; }
            var encodedLength = lengthBytes switch
            {
                1 => bytes[offset],
                2 => BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2)),
                4 => BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4)),
                _ => uint.MaxValue
            };
            if (encodedLength > int.MaxValue) { return false; }
            length = (int)encodedLength;
            offset += lengthBytes;
        }
        if (length > bytes.Length - offset) { return false; }
        var payload = bytes.Slice(offset, length);
        offset += length;

        ulong? unsigned = type is 1 or 3 && length is > 0 and <= 8 ? 0UL : null;
        if (unsigned is not null)
        {
            foreach (var value in payload) { unsigned = (unsigned.Value << 8) | value; }
        }
        element = new(type, unsigned);
        if (type is 6 or 7)
        {
            var childOffset = 0;
            var children = new List<Element>();
            while (childOffset < payload.Length)
            {
                if (!TryRead(payload, ref childOffset, depth + 1, channels, out var child)) { return false; }
                children.Add(child);
            }
            // ProtocolDescriptorList RFCOMM descriptor is [UUID(0x0003),
            // uint8 server-channel]. It must not be inferred from a random
            // byte matching a channel elsewhere in the record.
            if (children.Count >= 2 && children[0].Type == 3 && children[0].Unsigned == 3 &&
                children[1].Type == 1 && children[1].Unsigned is ulong rfcommChannel && rfcommChannel is >= 1 and <= 30)
            {
                channels.Add((int)rfcommChannel);
            }
        }
        return true;
    }

    private readonly record struct Element(int Type, ulong? Unsigned);
}
