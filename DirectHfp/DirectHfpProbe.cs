using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

internal sealed record HfpRfcommEndpoint(
    int? RfcommChannel,
    IReadOnlyList<int> SdpRfcommChannels,
    IReadOnlyList<uint> SdpAttributeIds,
    string? Error = null);

internal sealed record HfpWinRtProbeResult(
    string CommunicationStatus,
    int ServiceCount,
    IReadOnlyList<HfpRfcommEndpoint> Endpoints,
    string? Error = null);

internal sealed record DirectHfpProbeResult(
    DateTimeOffset CheckedAtUtc,
    string State,
    string? DeviceName,
    string? AddressSuffix,
    bool? IsConnected,
    HfpWinRtProbeResult? WinRt,
    NativeSdpQueryResult? NativeSdp,
    bool AtConnectionAttempted,
    bool AudioConnectionAttempted,
    string? Error = null);

/// <summary>
/// Read-only fresh remote HFP AG SDP probe. Does not dial, accept, hang up,
/// send AT commands, connect RFCOMM or take an audio endpoint.
/// </summary>
internal sealed class DirectHfpProbe
{
    public static readonly Guid HfpAudioGatewayUuid = new("0000111f-0000-1000-8000-00805f9b34fb");

    public async Task<DirectHfpProbeResult> ProbeAsync(
        string expectedDeviceName = "iPhone",
        CancellationToken cancellationToken = default)
    {
        var devices = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelector()).AsTask(cancellationToken);
        var matches = devices.Where(device => string.Equals(device.Name, expectedDeviceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
        {
            return new(DateTimeOffset.UtcNow, matches.Length == 0 ? "not_found" : "ambiguous_target",
                null, null, null, null, null, false, false, "exact_named_target_required");
        }
        using var bluetooth = await BluetoothDevice.FromIdAsync(matches[0].Id).AsTask(cancellationToken);
        if (bluetooth is null)
        {
            return new(DateTimeOffset.UtcNow, "unavailable", matches[0].Name, null, null,
                null, null, false, false, "bluetooth_device_unavailable");
        }

        var winrt = await ProbeWinRtAsync(bluetooth, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var native = await Task.Run(() => NativeBluetoothSdp.Query(bluetooth.BluetoothAddress, HfpAudioGatewayUuid), cancellationToken);
        var channels = native.RfcommChannels.Concat(winrt.Endpoints.SelectMany(endpoint =>
            endpoint.RfcommChannel is int channel ? endpoint.SdpRfcommChannels.Append(channel) : endpoint.SdpRfcommChannels)).Distinct().ToArray();
        var state = channels.Length > 0 ? "rfcomm_channel_discovered" :
            native.State == "failed" && winrt.CommunicationStatus != "Success" ? "inconclusive" : "hfp_service_not_visible";
        var address = bluetooth.BluetoothAddress.ToString("X12");
        return new(DateTimeOffset.UtcNow, state, bluetooth.Name, $"…{address[^4..]}",
            bluetooth.ConnectionStatus == BluetoothConnectionStatus.Connected,
            winrt, native, false, false);
    }

    private static async Task<HfpWinRtProbeResult> ProbeWinRtAsync(BluetoothDevice device, CancellationToken cancellationToken)
    {
        try
        {
            var result = await device.GetRfcommServicesForIdAsync(
                RfcommServiceId.FromUuid(HfpAudioGatewayUuid), BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            var endpoints = new List<HfpRfcommEndpoint>();
            foreach (var service in result.Services)
            {
                using (service)
                {
                    int? channel = int.TryParse(service.ConnectionServiceName, out var port) ? port : null;
                    try
                    {
                        var attributes = await service.GetSdpRawAttributesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
                        var channels = attributes.TryGetValue(4, out var protocolDescriptor)
                            ? SdpRfcommChannelParser.ReadChannels(protocolDescriptor.ToArray()) : [];
                        endpoints.Add(new(channel, channels, attributes.Keys.Order().ToArray()));
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        endpoints.Add(new(channel, [], [], SafeError(exception)));
                    }
                }
            }
            return new(result.Error.ToString(), result.Services.Count, endpoints);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new("Exception", 0, [], SafeError(exception));
        }
    }

    private static string SafeError(Exception exception) => $"{exception.GetType().Name}:{exception.HResult:X8}";
}
