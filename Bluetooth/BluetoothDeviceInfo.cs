namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed record BluetoothDeviceInfo(
    string Id,
    string Name,
    string Address,
    bool IsPaired,
    bool IsConnected,
    IReadOnlyList<BluetoothServiceInfo> Services,
    string? ServiceDiscoveryError = null)
{
    public bool IsLikelyPhone =>
        Name.Contains("iphone", StringComparison.OrdinalIgnoreCase) ||
        Name.Equals("IPhone", StringComparison.OrdinalIgnoreCase);
}

internal sealed record BluetoothServiceInfo(
    string Profile,
    string Name,
    string Uuid,
    string DeviceId,
    bool IsConnected,
    bool IsPaired);

internal sealed record BluetoothPhoneStatus(
    DateTimeOffset CheckedAtUtc,
    string Backend,
    bool Paired,
    bool Connected,
    IReadOnlyList<BluetoothDeviceInfo> Devices,
    IReadOnlyList<BluetoothDeviceInfo> PhoneCandidates,
    string Message);
