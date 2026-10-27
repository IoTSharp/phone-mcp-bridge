using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Bluetooth.Rfcomm;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed partial class BluetoothPairingService
{
    private readonly MapClient _mapClient = new();
    private readonly SemaphoreSlim _mapGate = new(1, 1);

    private static readonly IReadOnlyList<RfcommProfileDefinition> RfcommProfiles =
    [
        // The UUIDs below are the Bluetooth SIG service class UUIDs. An iPhone
        // acts as the gateway/server for these profiles when Windows exposes
        // the corresponding classic Bluetooth service.
        new("HFP", "Hands-Free Audio Gateway", Guid.Parse("0000111F-0000-1000-8000-00805F9B34FB")),
        new("HFP", "Hands-Free Unit", Guid.Parse("0000111E-0000-1000-8000-00805F9B34FB")),
        new("PBAP", "Phone Book Access Server", Guid.Parse("0000112F-0000-1000-8000-00805F9B34FB")),
        new("PBAP", "Phone Book Access Client", Guid.Parse("00001130-0000-1000-8000-00805F9B34FB")),
        new("MAP", "Message Access Server", Guid.Parse("00001132-0000-1000-8000-00805F9B34FB")),
        new("MAP", "Message Access Client", Guid.Parse("00001133-0000-1000-8000-00805F9B34FB"))
    ];

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> ListDevicesAsync(CancellationToken cancellationToken = default)
    {
        return await ListDevicesCoreAsync(includeUnpaired: false, cancellationToken);
    }

    public async Task<IReadOnlyList<BluetoothDeviceInfo>> ListPairingCandidatesAsync(CancellationToken cancellationToken = default)
    {
        return await ListDevicesCoreAsync(includeUnpaired: true, cancellationToken);
    }

    private static async Task<IReadOnlyList<BluetoothDeviceInfo>> ListDevicesCoreAsync(
        bool includeUnpaired,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pairedSelector = BluetoothDevice.GetDeviceSelector();
        var pairedDevices = await DeviceInformation.FindAllAsync(pairedSelector).AsTask(cancellationToken);
        IEnumerable<DeviceInformation> devices = pairedDevices;
        if (includeUnpaired)
        {
            try
            {
                var unpairedSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
                var unpairedDevices = await DeviceInformation.FindAllAsync(unpairedSelector)
                    .AsTask(cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                devices = devices.Concat(unpairedDevices);
            }
            catch (TimeoutException)
            {
                // Discovery is best-effort; keep already paired devices visible.
            }
        }

        var uniqueDevices = devices
            .GroupBy(static device => device.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
        var result = new List<BluetoothDeviceInfo>(uniqueDevices.Length);

        foreach (var device in uniqueDevices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bluetooth = await BluetoothDevice.FromIdAsync(device.Id).AsTask(cancellationToken);
                var address = bluetooth?.BluetoothAddress.ToString("X12") ?? string.Empty;
                var services = await DiscoverRfcommServicesAsync(address, cancellationToken);
                var isPaired = device.Pairing.IsPaired || services.Services.Any(static service => service.IsPaired);
                result.Add(new BluetoothDeviceInfo(
                    device.Id,
                    string.IsNullOrWhiteSpace(device.Name) ? "未命名蓝牙设备" : device.Name,
                    address,
                    isPaired,
                    bluetooth?.ConnectionStatus == BluetoothConnectionStatus.Connected,
                    services.Services,
                    services.Error));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A stale Bluetooth device record should not make status
                // unusable. Keep the device visible and report the diagnostic.
                result.Add(new BluetoothDeviceInfo(
                    device.Id,
                    string.IsNullOrWhiteSpace(device.Name) ? "未命名蓝牙设备" : device.Name,
                    string.Empty,
                    device.Pairing.IsPaired,
                    false,
                    [],
                    ex.Message));
            }
        }

        return result;
    }

    public async Task<BluetoothPhoneStatus> GetPhoneStatusAsync(CancellationToken cancellationToken = default)
    {
        var devices = await ListDevicesAsync(cancellationToken);
        var candidates = devices.Where(static device => device.IsLikelyPhone).ToArray();
        var scopedDevices = candidates.Length > 0
            ? candidates
            : devices.Where(static device => device.IsConnected).ToArray();

        var paired = scopedDevices.Any(static device => device.IsPaired);
        var connected = scopedDevices.Any(static device => device.IsConnected);
        var message = scopedDevices.Length == 0
            ? "未找到名称包含 iPhone 的设备；请确认 Windows 蓝牙设置中已配对，并保持手机名称为 IPhone。"
            : connected
                ? "已发现目标手机的 Windows 蓝牙连接状态；服务列表仅反映当前 RFCOMM SDP 可见结果。"
                : "已找到目标手机但当前未连接；请在 Windows 蓝牙设置中连接 IPhone。";

        return new BluetoothPhoneStatus(
            DateTimeOffset.UtcNow,
            "windows-rfcomm-diagnostic",
            paired,
            connected,
            devices,
            scopedDevices,
            message);
    }

    public async Task<MapProbeResult> ProbeMapAsync(CancellationToken cancellationToken = default)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
        var service = await SelectMapServiceAsync(cancellationToken);
        if (service is null)
        {
            return MapProbeResult.Failed(
                "未找到已连接的 IPhone MAP RFCOMM 服务；请先确认 Windows 蓝牙连接和手机授权。",
                null);
        }

        return await _mapClient.ProbeAsync(service, cancellationToken);
        }
        finally { _mapGate.Release(); }
    }

    public async Task<MapMessageReadResult> ReadRecentMessagesAsync(
        int limit,
        CancellationToken cancellationToken = default)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
        var service = await SelectMapServiceAsync(cancellationToken);
        if (service is null)
        {
            return MapMessageReadResult.Failed(
                "未找到已连接的 IPhone MAP RFCOMM 服务；未读取或修改任何短信。",
                null);
        }

        return await _mapClient.ReadRecentMessagesAsync(service, limit, cancellationToken);
        }
        finally { _mapGate.Release(); }
    }

    public async Task<MapSendResult> SendSmsAsync(string recipient, string body, string phoneKey, CancellationToken cancellationToken = default)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
            var service = await SelectMapServiceAsync(cancellationToken);
            if (service is null || !string.Equals(MapPhoneKey(service), phoneKey, StringComparison.Ordinal))
                return new("not_sent", false, false, null, "目标手机或 MAP 服务不唯一、未配对或未连接；未发送。", "target_unavailable");
            return await _mapClient.SendSmsAsync(service, recipient, body, cancellationToken);
        }
        finally { _mapGate.Release(); }
    }

    public async Task<string?> GetSmsPhoneKeyAsync(CancellationToken cancellationToken)
    {
        var service = await SelectMapServiceAsync(cancellationToken);
        return service is null ? null : MapPhoneKey(service);
    }

    private static string MapPhoneKey(BluetoothServiceInfo service) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(service.DeviceId)));

    private async Task<BluetoothServiceInfo?> SelectMapServiceAsync(CancellationToken cancellationToken)
    {
        var phones = (await ListDevicesAsync(cancellationToken))
            .Where(static device => device.Name.Equals("iPhone", StringComparison.OrdinalIgnoreCase) && device.IsPaired && device.IsConnected)
            .ToArray();
        if (phones.Length != 1) return null;
        var services = phones[0].Services.Where(static service =>
            service.Profile.Equals("MAP", StringComparison.OrdinalIgnoreCase) && service.IsConnected).ToArray();
        return services.Length == 1 ? services[0] : null;
    }

    public async Task<MapSendResult> VerifySentAsync(string handle, CancellationToken cancellationToken)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
            var service = await SelectMapServiceAsync(cancellationToken);
            if (service is null)
                return new("unknown", false, false, handle, "目标手机不可用，无法独立确认发送状态；请勿重发。", "target_unavailable");
            return await _mapClient.VerifySentAsync(service, handle, cancellationToken);
        }
        finally { _mapGate.Release(); }
    }

    public async Task<string> PairAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            throw new ArgumentException("必须提供蓝牙设备 ID。", nameof(deviceId));
        }

        var device = await DeviceInformation.CreateFromIdAsync(deviceId).AsTask(cancellationToken);
        if (device is null)
        {
            throw new InvalidOperationException("蓝牙设备已不存在，请刷新列表。");
        }

        if (device.Pairing.IsPaired)
        {
            return "设备已经配对。";
        }

        var result = await device.Pairing.PairAsync(DevicePairingProtectionLevel.None).AsTask(cancellationToken);
        return result.Status switch
        {
            DevicePairingResultStatus.Paired => "配对成功。",
            DevicePairingResultStatus.AlreadyPaired => "设备已经配对。",
            DevicePairingResultStatus.PairingCanceled => "配对被取消。",
            DevicePairingResultStatus.AuthenticationFailure => "配对认证失败，请在手机上确认配对码。",
            DevicePairingResultStatus.ConnectionRejected => "手机拒绝了配对请求。",
            _ => $"配对未完成：{result.Status}。"
        };
    }

    private static async Task<RfcommDiscoveryResult> DiscoverRfcommServicesAsync(
        string bluetoothAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(bluetoothAddress))
        {
            return new RfcommDiscoveryResult([], "Windows 未返回蓝牙地址，无法按设备筛选 RFCOMM 服务。" );
        }

        var services = new List<BluetoothServiceInfo>();
        var errors = new List<string>();

        foreach (var profile in RfcommProfiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var serviceId = RfcommServiceId.FromUuid(profile.Uuid);
                var selector = RfcommDeviceService.GetDeviceSelector(serviceId);
                var serviceDevices = await DeviceInformation.FindAllAsync(selector).AsTask(cancellationToken);

                foreach (var serviceDevice in serviceDevices)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var service = await RfcommDeviceService.FromIdAsync(serviceDevice.Id).AsTask(cancellationToken);
                        var owner = service?.Device;
                        if (owner is null || !AddressEquals(owner.BluetoothAddress, bluetoothAddress))
                        {
                            continue;
                        }

                        services.Add(new BluetoothServiceInfo(
                            profile.Profile,
                            profile.Name,
                            profile.Uuid.ToString("D"),
                            serviceDevice.Id,
                            owner.ConnectionStatus == BluetoothConnectionStatus.Connected,
                            owner.DeviceInformation.Pairing.IsPaired));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        errors.Add($"{profile.Profile} {profile.Name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{profile.Profile} {profile.Name}: {ex.Message}");
            }
        }

        var distinct = services
            .GroupBy(static service => service.DeviceId, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();
        return new RfcommDiscoveryResult(
            distinct,
            errors.Count == 0 ? null : string.Join(" | ", errors));
    }

    private static bool AddressEquals(ulong address, string formattedAddress)
    {
        return string.Equals(address.ToString("X12"), formattedAddress, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record RfcommProfileDefinition(string Profile, string Name, Guid Uuid);

    private sealed record RfcommDiscoveryResult(
        IReadOnlyList<BluetoothServiceInfo> Services,
        string? Error);
}
