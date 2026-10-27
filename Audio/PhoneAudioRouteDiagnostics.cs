using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace DarkHoney.PhoneMcpBridge.Audio;

/// <summary>
/// Read-only, fresh endpoint enumeration for one explicitly identified paired
/// phone. Never opens IAudioClient, a capture/render stream, or a phone service.
/// Device/container IDs and full addresses never leave this class.
/// </summary>
internal sealed class PhoneAudioRouteDiagnostics
{
    private const string ContainerProperty = "System.Devices.ContainerId";
    private const string AepContainerProperty = "System.Devices.Aep.ContainerId";
    private const string AepServiceContainerProperty = "System.Devices.AepService.ContainerId";
    private static readonly string[] AdditionalProperties =
        [ContainerProperty, AepContainerProperty, AepServiceContainerProperty];

    public async Task<PhoneAudioRouteDiagnosticResult> ProbeAsync(
        string expectedDeviceName,
        string expectedConnectionKey,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(expectedDeviceName))
        {
            return IdentityFailure("invalid_expected_device_name");
        }
        if (!IsHfpKey(expectedConnectionKey))
        {
            return IdentityFailure("invalid_expected_connection_key");
        }

        DeviceInformation[] matches;
        try
        {
            var paired = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true), AdditionalProperties).AsTask(cancellationToken);
            // The paired=true selector is authoritative here. On some Windows
            // builds an interface's Pairing.IsPaired still reads false.
            matches = paired.Where(device =>
                string.Equals(device.Name, expectedDeviceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return IdentityFailure("paired_bluetooth_enumeration_failed");
        }
        if (matches.Length != 1)
        {
            return IdentityFailure(matches.Length == 0 ? "target_paired_device_not_found" : "target_paired_device_ambiguous");
        }

        string suffix;
        Guid? targetContainer;
        try
        {
            using var bluetooth = await BluetoothDevice.FromIdAsync(matches[0].Id).AsTask(cancellationToken);
            if (bluetooth is null || bluetooth.BluetoothAddress == 0)
            {
                return IdentityFailure("target_bluetooth_unavailable");
            }
            var address = bluetooth.BluetoothAddress.ToString("X12");
            var key = "hfp-" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(address))).ToLowerInvariant();
            if (!string.Equals(key, expectedConnectionKey, StringComparison.OrdinalIgnoreCase))
            {
                return IdentityFailure("target_connection_key_mismatch");
            }
            suffix = $"…{address[^4..]}";
            targetContainer = ReadContainer(matches[0]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            return IdentityFailure("target_bluetooth_properties_failed");
        }

        var inputTask = ReadWinRtMatchesAsync(MediaDevice.GetAudioCaptureSelector, targetContainer, "winrt_input_enumeration_failed", cancellationToken);
        var outputTask = ReadWinRtMatchesAsync(MediaDevice.GetAudioRenderSelector, targetContainer, "winrt_output_enumeration_failed", cancellationToken);
        var activeTask = Task.Run(() => CoreAudio.ReadActive(targetContainer, cancellationToken), cancellationToken);
        await Task.WhenAll(inputTask, outputTask, activeTask).ConfigureAwait(false);
        var input = await inputTask.ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var active = await activeTask.ConfigureAwait(false);

        var errors = new List<string>();
        if (targetContainer is null) errors.Add("target_container_unavailable");
        if (input.ErrorCode is not null) errors.Add(input.ErrorCode);
        if (output.ErrorCode is not null) errors.Add(output.ErrorCode);
        errors.AddRange(active.ErrorCodes);
        var candidates = targetContainer is not null &&
            (input.MatchCount > 0 || output.MatchCount > 0 || active.Input.TargetMatches > 0 || active.Output.TargetMatches > 0);

        return new(DateTimeOffset.UtcNow, candidates ? "candidates_only" : "not_found", true,
            targetContainer is not null, suffix,
            active.Input.Total, active.Output.Total,
            active.Input.TargetMatches, active.Output.TargetMatches,
            input.MatchCount, output.MatchCount,
            active.Input.MissingContainerCount, active.Output.MissingContainerCount,
            errors.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static bool IsHfpKey(string? key) => key is { Length: 68 } &&
        key.StartsWith("hfp-", StringComparison.OrdinalIgnoreCase) &&
        key.AsSpan(4).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private static PhoneAudioRouteDiagnosticResult IdentityFailure(string code) => new(
        DateTimeOffset.UtcNow, "not_found", false, false, null,
        null, null, null, null, null, null, null, null, [code]);

    private static async Task<WinRtSnapshot> ReadWinRtMatchesAsync(
        Func<string> getSelector, Guid? targetContainer, string failureCode, CancellationToken cancellationToken)
    {
        try
        {
            var devices = await DeviceInformation.FindAllAsync(getSelector(), AdditionalProperties).AsTask(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new(targetContainer is null ? null : devices.Count(device =>
                device.IsEnabled && ReadContainer(device) == targetContainer), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return new(null, failureCode); }
    }

    private static Guid? ReadContainer(DeviceInformation device)
    {
        // Bluetooth selectors return AssociationEndpoint on this Windows
        // build; its container property differs from DeviceInterface audio.
        var property = device.Kind switch
        {
            DeviceInformationKind.AssociationEndpoint => AepContainerProperty,
            DeviceInformationKind.AssociationEndpointService => AepServiceContainerProperty,
            _ => ContainerProperty
        };
        if (!device.Properties.TryGetValue(property, out var value)) return null;
        var container = value is Guid guid ? guid : value is string text && Guid.TryParse(text, out var parsed) ? parsed : Guid.Empty;
        return container == Guid.Empty ? null : container;
    }

    private sealed record WinRtSnapshot(int? MatchCount, string? ErrorCode);
    private sealed record ActiveDirection(int? Total, int? TargetMatches, int? MissingContainerCount);
    private sealed record ActiveSnapshot(ActiveDirection Input, ActiveDirection Output, IReadOnlyList<string> ErrorCodes);

    private static class CoreAudio
    {
        private const uint DeviceStateActive = 1;
        private static readonly PropertyKey DeviceContainerKey = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);

        public static ActiveSnapshot ReadActive(Guid? targetContainer, CancellationToken cancellationToken)
        {
            var errors = new List<string>();
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                var input = ReadDirection(enumerator, 1, targetContainer, "active_input_enumeration_failed", errors, cancellationToken);
                var output = ReadDirection(enumerator, 0, targetContainer, "active_output_enumeration_failed", errors, cancellationToken);
                return new(input, output, errors);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                errors.Add("core_audio_enumeration_failed");
                return new(new(null, null, null), new(null, null, null), errors);
            }
            finally { Release(enumerator); }
        }

        private static ActiveDirection ReadDirection(
            IMMDeviceEnumerator enumerator, int flow, Guid? targetContainer,
            string failureCode, List<string> errors, CancellationToken cancellationToken)
        {
            IMMDeviceCollection? devices = null;
            try
            {
                Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, DeviceStateActive, out devices));
                Marshal.ThrowExceptionForHR(devices.GetCount(out var count));
                var matches = 0;
                var missing = 0;
                for (uint i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IMMDevice? device = null;
                    IPropertyStore? store = null;
                    try
                    {
                        Marshal.ThrowExceptionForHR(devices.Item(i, out device));
                        Marshal.ThrowExceptionForHR(device.OpenPropertyStore(0, out store));
                        var container = ReadContainer(store);
                        if (container is null) missing++;
                        else if (targetContainer is not null && container == targetContainer) matches++;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch { missing++; }
                    finally
                    {
                        Release(store);
                        Release(device);
                    }
                }
                if (missing > 0)
                {
                    errors.Add(flow == 1 ? "active_input_container_unavailable" : "active_output_container_unavailable");
                }
                return new(checked((int)count), targetContainer is null ? null : matches, missing);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch
            {
                errors.Add(failureCode);
                return new(null, null, null);
            }
            finally { Release(devices); }
        }

        private static Guid? ReadContainer(IPropertyStore store)
        {
            var key = DeviceContainerKey;
            if (store.GetValue(ref key, out var value) < 0) return null;
            try
            {
                var container = value.VariantType == 72 && value.Pointer != IntPtr.Zero
                    ? Marshal.PtrToStructure<Guid>(value.Pointer)
                    : value.VariantType == 31 && Guid.TryParse(Marshal.PtrToStringUni(value.Pointer), out var parsed)
                        ? parsed : Guid.Empty;
                return container == Guid.Empty ? null : container;
            }
            finally { PropVariantClear(ref value); }
        }

        private static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropVariant value);

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey(Guid formatId, uint propertyId)
        {
            public Guid FormatId = formatId;
            public uint PropertyId = propertyId;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort VariantType;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int flow, uint states, out IMMDeviceCollection devices);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            // The first vtable slot must be declared for COM ABI alignment. It is never called.
            [PreserveSig] int Activate(ref Guid id, uint context, IntPtr parameters, out IntPtr result);
            [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        }
    }
}
