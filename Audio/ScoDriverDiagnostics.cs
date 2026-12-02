using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DarkHoney.PhoneMcpBridge.Audio;

/// <summary>
/// Read-only DarkHoneyScoContract.h V1 probe. Opens one exclusively owned
/// GENERIC_READ handle and sends only GET_CAPABILITIES and GET_STATE. It never
/// binds a phone, registers a SCO server, starts/stops audio, or transfers PCM.
/// </summary>
internal sealed class ScoDriverDiagnostics
{
    internal static readonly Guid DeviceInterfaceId = new("0F629E50-1545-46F5-B907-DB19E7369808");
    internal const uint GetCapabilitiesIoctl = 0x00226000;
    internal const uint GetStateIoctl = 0x00226004;
    private const ulong KnownFeatures = 0x3f;
    private const ulong QueryFeatures = 0x03;
    private readonly IScoDriverNativeAccess _native;
    private readonly SemaphoreSlim _probeGate = new(1, 1);

    public ScoDriverDiagnostics(IScoDriverNativeAccess? native = null) =>
        _native = native ?? new WindowsScoDriverNativeAccess();

    public async Task<ScoDriverDiagnosticResult> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Keep ownership until native cancellation has actually drained.
            // A caller may stop waiting, but another probe must not open a
            // handle or occupy a worker while the first query is still live.
            return await Task.Run(() => Probe(cancellationToken), CancellationToken.None).ConfigureAwait(false);
        }
        finally { _probeGate.Release(); }
    }

    private ScoDriverDiagnosticResult Probe(CancellationToken cancellationToken)
    {
        int? interfaceCount = null;
        ScoDriverCapabilities? capabilities = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = _native.Enumerate();
            if (found.ErrorCode is not null)
                return Result("driver_probe_failed", null, false, null, null, "driver_interface_enumeration_failed");
            interfaceCount = found.Paths.Count;
            if (interfaceCount == 0)
                return Result("driver_interface_not_present", 0, false, null, null);
            if (interfaceCount != 1)
                return Result("driver_interface_ambiguous", interfaceCount, false, null, null, "driver_interface_not_unique");

            cancellationToken.ThrowIfCancellationRequested();
            var opened = _native.OpenReadOnly(found.Paths[0]);
            using var handle = opened.Handle;
            if (handle is null)
            {
                var error = SafeNativeError(opened.ErrorCode);
                return Result(error == "driver_busy" ? "driver_busy" : "driver_open_failed", interfaceCount, false, null, null, error);
            }

            Span<byte> header = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], 1);
            var caps = handle.Query(ScoDriverQueryKind.Capabilities, header, 40, cancellationToken);
            if (caps.ErrorCode is not null)
                return Result("driver_query_failed", interfaceCount, false, null, null, SafeNativeError(caps.ErrorCode));
            var invalidCaps = ValidateCapabilities(caps, out capabilities);
            if (invalidCaps is not null)
                return Result("driver_contract_invalid", interfaceCount, false, null, null, invalidCaps);

            cancellationToken.ThrowIfCancellationRequested();
            var state = handle.Query(ScoDriverQueryKind.State, header, 64, cancellationToken);
            if (state.ErrorCode is not null)
                return Result("driver_query_failed", interfaceCount, false, capabilities, null, SafeNativeError(state.ErrorCode));
            var invalidState = ValidateState(state, out var driverState);
            if (invalidState is not null)
                return Result("driver_contract_invalid", interfaceCount, false, capabilities, null, invalidState);

            var queriesEnabled = (capabilities!.ImplementedFeatures & QueryFeatures) == QueryFeatures &&
                                 (capabilities.EnabledFeatures & QueryFeatures) == QueryFeatures;
            return Result(queriesEnabled ? "query_available" : "query_features_not_enabled", interfaceCount,
                queriesEnabled, capabilities, driverState,
                queriesEnabled ? [] : ["query_features_not_enabled"]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return Result("driver_probe_failed", interfaceCount, false, capabilities, null, "driver_probe_failed");
        }
    }

    private static string? ValidateCapabilities(ScoDriverQueryResult result, out ScoDriverCapabilities? capabilities)
    {
        capabilities = null;
        var headerError = ValidateBuffer(result, 40);
        if (headerError is not null) return headerError;
        var bytes = result.Payload!.AsSpan();
        var implemented = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        var enabled = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        var scoSupport = BinaryPrimitives.ReadUInt32LittleEndian(bytes[28..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[36..]) != 0) return "capabilities_reserved_nonzero";
        if ((implemented & ~KnownFeatures) != 0 || (enabled & ~KnownFeatures) != 0) return "capabilities_unknown_feature_bits";
        if ((enabled & ~implemented) != 0) return "capabilities_enabled_not_implemented";
        if (scoSupport > 2) return "capabilities_invalid_sco_support";
        capabilities = new(1, implemented, enabled,
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]),
            scoSupport switch { 0 => "unknown", 1 => "not_supported", _ => "supported" },
            StatusResult(BinaryPrimitives.ReadInt32LittleEndian(bytes[32..])),
            FeatureNames(implemented), FeatureNames(enabled));
        return null;
    }

    private static string? ValidateState(ScoDriverQueryResult result, out ScoDriverState? state)
    {
        state = null;
        var headerError = ValidateBuffer(result, 64);
        if (headerError is not null) return headerError;
        var bytes = result.Payload!.AsSpan();
        var device = BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
        var audio = BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        var bound = BinaryPrimitives.ReadUInt32LittleEndian(bytes[48..]);
        if (BinaryPrimitives.ReadUInt64LittleEndian(bytes[56..]) != 0) return "state_reserved_nonzero";
        if (device > 3) return "state_invalid_device_enum";
        if (audio > 8) return "state_invalid_audio_enum";
        if (bound > 1) return "state_invalid_binding_boolean";
        state = new(
            device switch { 0 => "not_started", 1 => "ready", 2 => "stopping", _ => "removed" },
            audio switch { 0 => "unbound", 1 => "bound", 2 => "registered", 3 => "opening", 4 => "streaming", 5 => "closed", 6 => "blocked", 8 => "channel_ready", _ => "error" },
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]), bound == 1,
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]),
            BinaryPrimitives.ReadUInt64LittleEndian(bytes[40..]),
            StatusResult(BinaryPrimitives.ReadInt32LittleEndian(bytes[52..])));
        return null;
    }

    private static string? ValidateBuffer(ScoDriverQueryResult result, int expectedSize)
    {
        if (result.Payload is null || result.BytesReturned != expectedSize || result.Payload.Length != expectedSize)
            return "driver_response_size_mismatch";
        var bytes = result.Payload.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != expectedSize) return "driver_header_size_mismatch";
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) != 1) return "driver_abi_version_mismatch";
        return null;
    }

    private static string[] FeatureNames(ulong bits)
    {
        string[] names = ["query_capabilities", "query_state", "bind_target", "sco_server", "receive_audio", "transmit_audio"];
        return names.Where((_, index) => (bits & (1ul << index)) != 0).ToArray();
    }

    private static string StatusResult(int status) => unchecked((uint)status) switch
    {
        0 => "success",
        0x00000103 => "pending",
        0xC00000BB => "not_supported",
        0xC0000022 => "access_denied",
        0xC000000D => "invalid_parameter",
        _ => status >= 0 ? "success_or_information" : "failed"
    };

    private static string SafeNativeError(string? error) => error switch
    {
        "driver_busy" or "driver_access_denied" or "driver_disappeared" or "driver_readonly_open_failed" or
        "driver_ioctl_access_denied" or "driver_ioctl_not_supported" or "driver_ioctl_rejected" or
        "driver_ioctl_timeout" or "driver_ioctl_failed" => error,
        _ => "driver_native_query_failed"
    };

    private static ScoDriverDiagnosticResult Result(
        string state, int? count, bool available, ScoDriverCapabilities? capabilities,
        ScoDriverState? driverState, params string[] errors) =>
        new(DateTimeOffset.UtcNow, state, count, available, capabilities, driverState, errors);

    private sealed class WindowsScoDriverNativeAccess : IScoDriverNativeAccess
    {
        public ScoDriverEnumeration Enumerate()
        {
            var classId = DeviceInterfaceId;
            using var devices = Native.SetupDiGetClassDevs(ref classId, null, IntPtr.Zero, 0x12);
            if (devices.IsInvalid) return new([], "enumeration_failed");
            var paths = new List<string>();
            for (uint index = 0; index < 256; index++)
            {
                var data = new Native.DeviceInterfaceData { Size = Marshal.SizeOf<Native.DeviceInterfaceData>() };
                if (!Native.SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref classId, index, ref data))
                {
                    return Marshal.GetLastWin32Error() == 259 ? new(paths) : new([], "enumeration_failed");
                }
                Native.SetupDiGetDeviceInterfaceDetail(devices, ref data, IntPtr.Zero, 0, out var required, IntPtr.Zero);
                if (Marshal.GetLastWin32Error() != 122 || required < 6 || required > 65536)
                    return new([], "enumeration_failed");
                var detail = Marshal.AllocHGlobal(checked((int)required));
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetail(devices, ref data, detail, required, out _, IntPtr.Zero))
                        return new([], "enumeration_failed");
                    var text = Marshal.PtrToStringUni(detail + 4, checked(((int)required - 4) / 2));
                    var terminator = text?.IndexOf('\0') ?? -1;
                    if (string.IsNullOrEmpty(text) || terminator < 0) return new([], "enumeration_failed");
                    var path = text[..terminator];
                    if (path.Length == 0) return new([], "enumeration_failed");
                    paths.Add(path);
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            return new([], "enumeration_failed");
        }

        public ScoDriverOpenResult OpenReadOnly(string path)
        {
            // No GENERIC_WRITE. share=0 refuses an existing owner instead of
            // intruding into that owner's call binding or handle lifecycle.
            var handle = Native.CreateFile(path, 0x80000000, 0, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (!handle.IsInvalid) return new(new WindowsScoDriverQueryHandle(handle));
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return new(null, error switch
            {
                5 => "driver_access_denied", 32 => "driver_busy", 2 or 3 => "driver_disappeared", _ => "driver_readonly_open_failed"
            });
        }
    }

    private sealed class WindowsScoDriverQueryHandle(SafeFileHandle handle) : IScoDriverQueryHandle
    {
        public ScoDriverQueryResult Query(ScoDriverQueryKind query, ReadOnlySpan<byte> request, int expectedOutputBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = query switch
            {
                ScoDriverQueryKind.Capabilities when expectedOutputBytes == 40 => GetCapabilitiesIoctl,
                ScoDriverQueryKind.State when expectedOutputBytes == 64 => GetStateIoctl,
                _ => throw new InvalidOperationException("unsupported_readonly_query")
            };
            if (request.Length != 8) throw new InvalidOperationException("invalid_query_header");
            using var completion = new EventWaitHandle(false, EventResetMode.ManualReset);
            var input = IntPtr.Zero;
            var output = IntPtr.Zero;
            var overlapped = IntPtr.Zero;
            var pending = false;
            try
            {
                input = Marshal.AllocHGlobal(request.Length);
                output = Marshal.AllocHGlobal(expectedOutputBytes);
                overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<Native.Overlapped>());
                Marshal.Copy(request.ToArray(), 0, input, request.Length);
                Marshal.Copy(new byte[expectedOutputBytes], 0, output, expectedOutputBytes);
                Marshal.StructureToPtr(new Native.Overlapped { Event = completion.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);
                var completed = Native.DeviceIoControl(handle, code, input, (uint)request.Length,
                    output, (uint)expectedOutputBytes, out _, overlapped);
                if (!completed && Marshal.GetLastWin32Error() != 997) return Failure(Marshal.GetLastWin32Error());
                pending = !completed;
                if (!completed)
                {
                    var signaled = WaitHandle.WaitAny([completion, cancellationToken.WaitHandle], TimeSpan.FromSeconds(3));
                    if (signaled != 0)
                    {
                        Native.CancelIoEx(handle, overlapped);
                        // Drain this exact query before freeing its native buffers.
                        Native.GetOverlappedResult(handle, overlapped, out _, true);
                        pending = false;
                        cancellationToken.ThrowIfCancellationRequested();
                        return new(null, 0, "driver_ioctl_timeout");
                    }
                }
                if (!Native.GetOverlappedResult(handle, overlapped, out var returned, false)) return Failure(Marshal.GetLastWin32Error());
                pending = false;
                cancellationToken.ThrowIfCancellationRequested();
                if (returned > expectedOutputBytes) return new(null, 0, "driver_ioctl_failed");
                var payload = new byte[expectedOutputBytes];
                Marshal.Copy(output, payload, 0, payload.Length);
                return new(payload, checked((int)returned));
            }
            finally
            {
                if (pending)
                {
                    Native.CancelIoEx(handle, overlapped);
                    Native.GetOverlappedResult(handle, overlapped, out _, true);
                }
                if (overlapped != IntPtr.Zero) Marshal.FreeHGlobal(overlapped);
                if (output != IntPtr.Zero) Marshal.FreeHGlobal(output);
                if (input != IntPtr.Zero) Marshal.FreeHGlobal(input);
            }
        }

        public void Dispose() => handle.Dispose();

        private static ScoDriverQueryResult Failure(int error) => new(null, 0, error switch
        {
            5 => "driver_ioctl_access_denied", 50 => "driver_ioctl_not_supported", 87 => "driver_ioctl_rejected", _ => "driver_ioctl_failed"
        });
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct DeviceInterfaceData
        {
            public int Size;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public UIntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Overlapped
        {
            public UIntPtr Internal;
            public UIntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr Event;
        }

        internal sealed class DeviceInfoSetHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private DeviceInfoSetHandle() : base(true) { }
            protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
        }

        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern DeviceInfoSetHandle SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(DeviceInfoSetHandle set, IntPtr deviceInfoData, ref Guid classGuid, uint index, ref DeviceInterfaceData data);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(DeviceInfoSetHandle set, ref DeviceInterfaceData data, IntPtr detail, uint detailBytes, out uint requiredBytes, IntPtr deviceInfoData);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputBytes, IntPtr output, uint outputBytes, out uint returnedBytes, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(SafeFileHandle handle, IntPtr overlapped, out uint transferredBytes, [MarshalAs(UnmanagedType.Bool)] bool wait);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
    }
}
