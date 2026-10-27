using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

internal sealed record HfpTransportConnection(IHfpAtTransport Transport, string ConnectionKey, string DeviceName, string AddressSuffix);

internal interface IHfpAtTransportFactory
{
    Task<HfpTransportConnection> OpenAsync(string expectedDeviceName, CancellationToken cancellationToken);
}

internal sealed class WindowsHfpAtTransportFactory : IHfpAtTransportFactory
{
    public async Task<HfpTransportConnection> OpenAsync(string expectedDeviceName, CancellationToken cancellationToken)
    {
        var devices = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelector()).AsTask(cancellationToken);
        var matches = devices.Where(device => string.Equals(device.Name, expectedDeviceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) { throw new InvalidOperationException("exact_named_target_required"); }
        using var device = await BluetoothDevice.FromIdAsync(matches[0].Id).AsTask(cancellationToken)
            ?? throw new InvalidOperationException("bluetooth_device_unavailable");
        var result = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(DirectHfpProbe.HfpAudioGatewayUuid),
            BluetoothCacheMode.Uncached).AsTask(cancellationToken);
        if (result.Error != BluetoothError.Success || result.Services.Count != 1)
            throw new InvalidOperationException("unique_hfp_ag_service_required");
        using var service = result.Services[0];
        var socket = new StreamSocket();
        try
        {
            // The fresh service's actual endpoint is used; no RFCOMM channel
            // number is hardcoded or inferred from an older SDP snapshot.
            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(cancellationToken);
            var address = device.BluetoothAddress.ToString("X12");
            var key = "hfp-" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(address))).ToLowerInvariant();
            return new(new WindowsHfpAtTransport(socket), key, device.Name, $"…{address[^4..]}");
        }
        catch { socket.Dispose(); throw; }
    }
}

internal sealed class WindowsHfpAtTransport : IHfpAtTransport
{
    private readonly IDisposable _socket;
    private readonly Stream _output;
    private readonly StreamReader _reader;
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeStarted;

    public WindowsHfpAtTransport(StreamSocket socket) : this(
        socket, socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite()) { }

    internal WindowsHfpAtTransport(IDisposable socket, Stream input, Stream output)
    {
        _socket = socket;
        _output = output;
        _reader = new(input, Encoding.ASCII, false, 1024, false);
    }

    public async Task WriteAsync(string command, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        var bytes = Encoding.ASCII.GetBytes(command + "\r");
        await _output.WriteAsync(bytes, cancellationToken);
        await _output.FlushAsync(cancellationToken);
    }

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        return await _reader.ReadLineAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0)
        {
            List<Exception> errors = [];
            // Stream adapters can touch their WinRT streams while closing.
            // Release them before the socket, including after a remote EOF.
            foreach (var resource in new IDisposable[] { _reader, _output, _socket })
            {
                try { resource.Dispose(); }
                catch (Exception exception) when (HfpTransportLifetime.IsAlreadyClosed(exception)) { }
                catch (Exception exception) { errors.Add(exception); }
            }
            if (errors.Count == 0) _disposeCompletion.TrySetResult();
            else _disposeCompletion.TrySetException(errors);
        }
        return new(_disposeCompletion.Task);
    }
}

internal static class HfpTransportLifetime
{
    // WinRT projects RO_E_CLOSED either as ObjectDisposedException or as an
    // HRESULT-bearing exception. Other IO/COM failures remain observable.
    internal static bool IsAlreadyClosed(Exception exception) =>
        exception is ObjectDisposedException || exception.HResult == unchecked((int)0x80000013) ||
        exception is IOException { InnerException: { } inner } && IsAlreadyClosed(inner);
}
