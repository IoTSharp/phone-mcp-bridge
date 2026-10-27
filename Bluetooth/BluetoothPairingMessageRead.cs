namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed partial class BluetoothPairingService
{
    public async Task<MapMessageReadPreview> PrepareMessageReadAsync(
        string handle, CancellationToken cancellationToken)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
            var service = await SelectMapServiceAsync(cancellationToken);
            if (service is null) return new(false, null, null, null, "target_unavailable");
            var listing = await _mapClient.ReadRecentMessagesAsync(service, 50, cancellationToken);
            if (!listing.Succeeded) return new(false, null, null, null, "message_listing_unavailable");
            var matching = listing.Messages.Where(message =>
                string.Equals(message.Handle, handle, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length != 1) return new(false, null, null, null, "message_handle_not_unique_in_recent_inbox");
            var message = matching[0];
            if (message.Type is not ("SMS_GSM" or "SMS_CDMA"))
                return new(false, null, null, null, "message_type_not_supported");
            return new(true, MapPhoneKey(service), message, MapClient.MetadataFingerprint(message), null);
        }
        finally { _mapGate.Release(); }
    }

    public async Task<MapMessageBodyResult> ReadAuthorizedMessageAsync(
        string phoneKey, string handle, string metadataFingerprint, CancellationToken cancellationToken)
    {
        await _mapGate.WaitAsync(cancellationToken);
        try
        {
            var service = await SelectMapServiceAsync(cancellationToken);
            if (service is null || !string.Equals(MapPhoneKey(service), phoneKey, StringComparison.Ordinal))
                return new("not_read", false, null, null, "target_unavailable_or_changed");
            return await _mapClient.ReadMessageBodyAsync(service, handle, metadataFingerprint, cancellationToken);
        }
        finally { _mapGate.Release(); }
    }
}

internal sealed record MapMessageReadPreview(
    bool Succeeded,
    string? PhoneKey,
    MapMessageSummary? Message,
    string? MetadataFingerprint,
    string? ErrorCode);
