using System.Runtime.InteropServices;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

internal sealed record NativeSdpQueryResult(
    string State,
    string ServiceUuid,
    bool CacheFlushed,
    int RecordCount,
    IReadOnlyList<int> RfcommChannels,
    int? WinSockError,
    string? ErrorCode = null);

/// <summary>
/// Performs only a remote Bluetooth namespace SDP lookup. It creates no
/// RFCOMM socket, sends no AT command and creates no SCO/eSCO connection.
/// </summary>
internal static class NativeBluetoothSdp
{
    private const uint NsBluetooth = 16;
    private const uint ReturnName = 0x10;
    private const uint ReturnAddress = 0x100;
    private const uint ReturnBlob = 0x200;
    private const uint FlushCache = 0x1000;
    private const int WsaFault = 10014;
    private const int WsaNoMore = 10110;
    private const int WsaNoMoreLegacy = 10102;
    private const int WsaServiceNotFound = 10108;

    public static NativeSdpQueryResult Query(ulong bluetoothAddress, Guid serviceUuid)
    {
        var uuidText = serviceUuid.ToString("D");
        var channels = new HashSet<int>();
        var records = 0;
        var lookup = IntPtr.Zero;
        var uuidPointer = IntPtr.Zero;
        var addressPointer = IntPtr.Zero;
        var wsaData = Marshal.AllocHGlobal(512);
        var started = false;
        try
        {
            var startup = WSAStartup(0x0202, wsaData);
            if (startup != 0) { return new("failed", uuidText, false, 0, [], startup, "winsock_startup_failed"); }
            started = true;
            var address = new SockaddrBluetooth { AddressFamily = 32, BluetoothAddress = bluetoothAddress };
            addressPointer = Marshal.AllocHGlobal(Marshal.SizeOf<SockaddrBluetooth>());
            Marshal.StructureToPtr(address, addressPointer, false);
            var text = new StringBuilder(256);
            var textLength = text.Capacity;
            if (WSAAddressToString(addressPointer, Marshal.SizeOf<SockaddrBluetooth>(), IntPtr.Zero, text, ref textLength) != 0)
            {
                return new("failed", uuidText, false, 0, [], WSAGetLastError(), "address_format_failed");
            }
            uuidPointer = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
            Marshal.StructureToPtr(serviceUuid, uuidPointer, false);
            var query = new WsaQuerySet
            {
                Size = (uint)Marshal.SizeOf<WsaQuerySet>(),
                ServiceClassId = uuidPointer,
                NameSpace = NsBluetooth,
                Context = text.ToString()
            };
            var flags = ReturnName | ReturnAddress | ReturnBlob | FlushCache;
            if (WSALookupServiceBegin(ref query, flags, out lookup) != 0)
            {
                var error = WSAGetLastError();
                return new(error == WsaServiceNotFound ? "not_found" : "failed", uuidText, true,
                    0, [], error, error == WsaServiceNotFound ? null : "lookup_begin_failed");
            }

            var length = 65536U;
            for (var record = 0; record < 32; record++)
            {
                var buffer = Marshal.AllocHGlobal((int)length);
                try
                {
                    Marshal.StructureToPtr(new WsaQuerySet { Size = (uint)Marshal.SizeOf<WsaQuerySet>() }, buffer, false);
                    var returnedLength = length;
                    var next = WSALookupServiceNext(lookup, flags & ~FlushCache, ref returnedLength, buffer);
                    if (next != 0)
                    {
                        var error = WSAGetLastError();
                        if (error == WsaFault && returnedLength > length && returnedLength <= 1024 * 1024)
                        {
                            length = returnedLength;
                            record--;
                            continue;
                        }
                        if (error is WsaNoMore or WsaNoMoreLegacy or WsaServiceNotFound)
                        {
                            return new(records > 0 ? "found" : "not_found", uuidText, true,
                                records, channels.Order().ToArray(), null);
                        }
                        return new("failed", uuidText, true, records, channels.Order().ToArray(), error, "lookup_next_failed");
                    }

                    records++;
                    var result = Marshal.PtrToStructure<WsaQuerySet>(buffer);
                    if (result.AddressCount > 0 && result.Addresses != IntPtr.Zero)
                    {
                        var addressSize = Marshal.SizeOf<CsAddressInfo>();
                        for (var index = 0U; index < Math.Min(result.AddressCount, 32); index++)
                        {
                            var remote = Marshal.PtrToStructure<CsAddressInfo>(IntPtr.Add(result.Addresses, checked((int)index * addressSize))).Remote;
                            if (remote.Address != IntPtr.Zero && remote.Length >= Marshal.SizeOf<SockaddrBluetooth>())
                            {
                                var remoteAddress = Marshal.PtrToStructure<SockaddrBluetooth>(remote.Address);
                                if (remoteAddress.AddressFamily == 32 && remoteAddress.Port is >= 1 and <= 30)
                                {
                                    channels.Add((int)remoteAddress.Port);
                                }
                            }
                        }
                    }
                    if (result.Blob != IntPtr.Zero)
                    {
                        var blob = Marshal.PtrToStructure<Blob>(result.Blob);
                        if (blob.Data != IntPtr.Zero && blob.Size is > 0 and <= 1024 * 1024)
                        {
                            var bytes = new byte[blob.Size];
                            Marshal.Copy(blob.Data, bytes, 0, bytes.Length);
                            foreach (var channel in SdpRfcommChannelParser.ReadChannels(bytes)) { channels.Add(channel); }
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return new("record_limit", uuidText, true, records, channels.Order().ToArray(), null, "record_limit_reached");
        }
        catch (Exception exception)
        {
            // Error messages may contain device identifiers; expose only type.
            return new("failed", uuidText, started, records, channels.Order().ToArray(),
                null, $"{exception.GetType().Name}:{exception.HResult:X8}");
        }
        finally
        {
            if (lookup != IntPtr.Zero) { WSALookupServiceEnd(lookup); }
            if (uuidPointer != IntPtr.Zero) { Marshal.FreeHGlobal(uuidPointer); }
            if (addressPointer != IntPtr.Zero) { Marshal.FreeHGlobal(addressPointer); }
            if (started) { WSACleanup(); }
            Marshal.FreeHGlobal(wsaData);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WsaQuerySet
    {
        public uint Size;
        public string? ServiceInstanceName;
        public IntPtr ServiceClassId;
        public IntPtr Version;
        public string? Comment;
        public uint NameSpace;
        public IntPtr NamespaceProviderId;
        public string? Context;
        public uint ProtocolCount;
        public IntPtr Protocols;
        public string? QueryString;
        public uint AddressCount;
        public IntPtr Addresses;
        public uint OutputFlags;
        public IntPtr Blob;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SockaddrBluetooth
    {
        public ushort AddressFamily;
        public ulong BluetoothAddress;
        public Guid ServiceClassId;
        public uint Port;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SocketAddress { public IntPtr Address; public int Length; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CsAddressInfo { public SocketAddress Local; public SocketAddress Remote; public int SocketType; public int Protocol; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public uint Size; public IntPtr Data; }

    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAStartup(ushort version, IntPtr data);
    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSACleanup();
    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAGetLastError();
    [DllImport("Ws2_32.dll", EntryPoint = "WSAAddressToStringW", CharSet = CharSet.Unicode)]
    private static extern int WSAAddressToString(IntPtr address, int length, IntPtr protocolInfo, StringBuilder text, ref int textLength);
    [DllImport("Ws2_32.dll", EntryPoint = "WSALookupServiceBeginW", CharSet = CharSet.Unicode)]
    private static extern int WSALookupServiceBegin(ref WsaQuerySet query, uint flags, out IntPtr lookup);
    [DllImport("Ws2_32.dll", EntryPoint = "WSALookupServiceNextW", CharSet = CharSet.Unicode)]
    private static extern int WSALookupServiceNext(IntPtr lookup, uint flags, ref uint length, IntPtr result);
    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSALookupServiceEnd(IntPtr lookup);
}
