using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Windows.ApplicationModel.Calls;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;

namespace DarkHoney.PhoneMcpBridge.Telephony;

/// <summary>
/// Windows HFP phone-line bridge. Status only enumerates transports/lines and
/// never registers, connects or places a call. The host must enforce user
/// authorization before calling PrepareTransportAsync, DialAsync or EndCallAsync.
/// Requires a Windows SDK target of at least 20348 (22621 is recommended).
/// </summary>
internal sealed class WindowsTelephonyService : IDisposable
{
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CallOperation> _operations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _requestOperations = new(StringComparer.Ordinal);
    private bool _disposed;

    public static bool IsAvailable =>
        ApiInformation.IsTypePresent("Windows.ApplicationModel.Calls.PhoneLineTransportDevice") &&
        ApiInformation.IsTypePresent("Windows.ApplicationModel.Calls.PhoneCall") &&
        ApiInformation.IsMethodPresent("Windows.ApplicationModel.Calls.PhoneLine", "DialWithResultAsync");

    /// <summary>Only reads transport, line and this process's call state.</summary>
    public async Task<TelephonyStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var diagnostics = new List<TelephonyDiagnostic>();
        if (!IsAvailable)
        {
            return new(DateTimeOffset.UtcNow, false, null, null, [], [], [],
                [new("availability", "phone_call_api_unavailable")]);
        }

        var transports = await FindTransportsAsync(diagnostics, cancellationToken);
        var lines = await FindLinesAsync(transports, diagnostics, cancellationToken);
        bool? active = null;
        bool? incoming = null;
        try
        {
            // These are system-wide aggregate indicators, not proof that a
            // particular requested call reached its recipient.
            active = PhoneCallManager.IsCallActive;
            incoming = PhoneCallManager.IsCallIncoming;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.Add(Failure("aggregate_state", ex));
        }

        return new(DateTimeOffset.UtcNow, true, active, incoming,
            transports.Select(ToPublicTransport).ToArray(),
            lines.Select(ToPublicLine).ToArray(),
            _operations.Values.OrderByDescending(static operation => operation.RequestedAtUtc)
                .Select(Snapshot).ToArray(), diagnostics);
    }

    /// <summary>
    /// Explicitly registers this application and requests an HFP connection.
    /// This can display a Windows access prompt. Call it from a foreground UI
    /// context when user consent is required. It never dials a number.
    /// </summary>
    public async Task<TelephonyPrepareResult> PrepareTransportAsync(
        string transportKey,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _mutationLock.WaitAsync(cancellationToken);
        var registered = false;
        var access = "unknown";
        var connectionRequested = false;
        bool? connectResult = null;
        try
        {
            if (!IsAvailable)
            {
                return new("unavailable", transportKey, false, access, false, null, [],
                    new("availability", "phone_call_api_unavailable"));
            }

            var diagnostics = new List<TelephonyDiagnostic>();
            var transports = await FindTransportsAsync(diagnostics, cancellationToken);
            var target = transports.SingleOrDefault(device => device.Key == transportKey);
            if (target is null)
            {
                return new("not_found", transportKey, false, access, false, null, [],
                    new("transport", "transport_not_found"));
            }

            registered = target.Transport.IsRegistered();
            // Generic device access can be Allowed while this app is denied
            // the phoneLineTransportManagement capability. The transport's
            // explicit access result is the authoritative check.
            var accessResult = await target.Transport.RequestAccessAsync().AsTask(cancellationToken);
            access = accessResult.ToString();
            if (accessResult != DeviceAccessStatus.Allowed)
            {
                return new("access_required", transportKey, registered, access, false, null, [],
                    new("access", "transport_access_not_allowed"));
            }

            if (!registered)
            {
                target.Transport.RegisterApp();
                // Reopen the WinRT object so that the result is not tied to
                // the pre-registration wrapper. This is a bounded read-only
                // observation window, not another registration attempt.
                for (var attempt = 0; attempt <= 10; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var refreshed = PhoneLineTransportDevice.FromId(target.Device.Id);
                    if (refreshed is not null)
                    {
                        target = target with { Transport = refreshed };
                        registered = refreshed.IsRegistered();
                    }
                    if (registered || attempt == 10) { break; }
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                }
            }
            if (!registered)
            {
                // Some Windows builds return false even after RegisterApp
                // completes. Preserve that fact and let the documented
                // ConnectAsync call enforce its own access requirements.
                diagnostics.Add(new("registration", "registration_not_verified"));
            }

            // ConnectAsync returns whether the transport connected. Only a
            // matching PhoneLine below proves a dialable line is exposed.
            connectionRequested = true;
            connectResult = await target.Transport.ConnectAsync().AsTask(cancellationToken);
            var lines = await FindLinesAsync(transports, diagnostics, cancellationToken);
            var matching = lines.Where(line => line.TransportKey == transportKey).ToArray();
            var ready = matching.Any(static line => line.Line.CanDial);
            return new(ready ? "ready" : connectResult == true ? "connection_requested" : "not_connected",
                transportKey, registered, access, true, connectResult,
                matching.Select(ToPublicLine).ToArray(), diagnostics.FirstOrDefault());
        }
        catch (OperationCanceledException)
        {
            return new(connectionRequested ? "unknown" : "cancelled", transportKey, registered, access,
                connectionRequested, connectResult, [], new("prepare", "cancelled"));
        }
        catch (Exception ex)
        {
            return new(connectionRequested ? "unknown" : "failed", transportKey, registered, access,
                connectionRequested, connectResult, [], Failure("prepare", ex));
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    /// <summary>
    /// Places exactly one call on an already prepared, unambiguously selected
    /// Bluetooth phone line. Reuse requestId after an HTTP timeout: it returns
    /// the earlier operation and does not dial again. No number is retained.
    /// </summary>
    public async Task<TelephonyCallResult> DialAsync(
        string transportKey,
        string phoneNumber,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(transportKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var normalizedNumber = NormalizeNumber(phoneNumber);
        await _mutationLock.WaitAsync(cancellationToken);
        CallOperation? operation = null;
        try
        {
            if (_requestOperations.TryGetValue(requestId, out var existingId) &&
                _operations.TryGetValue(existingId, out var existing))
            {
                return Snapshot(existing);
            }

            if (!IsAvailable)
            {
                return Unsubmitted(transportKey, "unavailable", "phone_call_api_unavailable");
            }

            // A prior unknown outcome blocks automatic retries as well as
            // overlapping calls. End a tracked live call before dialing anew.
            if (_operations.Values.Any(IsPotentiallyActive))
            {
                return Unsubmitted(transportKey, "blocked", "previous_call_not_terminal");
            }

            var diagnostics = new List<TelephonyDiagnostic>();
            var transports = await FindTransportsAsync(diagnostics, cancellationToken);
            var target = transports.SingleOrDefault(device => device.Key == transportKey);
            if (target is null)
            {
                return Unsubmitted(transportKey, "not_found", "transport_not_found");
            }
            // A matching, currently dialable Bluetooth line is required.
            // IsRegistered alone is not reliable evidence either way; the
            // Windows dialing API performs its own capability/access checks.
            var matching = (await FindLinesAsync(transports, diagnostics, cancellationToken))
                .Where(line => line.TransportKey == transportKey && line.Line.CanDial).ToArray();
            if (matching.Length != 1)
            {
                return Unsubmitted(transportKey, "not_ready",
                    matching.Length == 0 ? "no_dialable_line" : "ambiguous_dialable_lines");
            }

            cancellationToken.ThrowIfCancellationRequested();
            operation = new CallOperation(Guid.NewGuid().ToString("N"), transportKey);
            _operations[operation.Id] = operation;
            _requestOperations[requestId] = operation.Id;
            operation.RequestSubmitted = true;

            // After this point an exception or cancellation is an unknown
            // outcome, never permission to retry the outbound action.
            var result = await matching[0].Line.DialWithResultAsync(normalizedNumber, string.Empty)
                .AsTask(cancellationToken);
            operation.ApiStatus = result.DialCallStatus.ToString();
            operation.Call = result.DialedCall;
            if (result.DialCallStatus != PhoneCallOperationStatus.Succeeded)
            {
                operation.TerminalFailure = true;
                operation.Error = new("dial", "dial_operation_failed");
            }
            return Snapshot(operation);
        }
        catch (OperationCanceledException)
        {
            if (operation is null)
            {
                return Unsubmitted(transportKey, "cancelled", "cancelled_before_dial");
            }
            operation.Error = new("dial", "cancelled_after_submission");
            return Snapshot(operation);
        }
        catch (Exception ex)
        {
            if (operation is null)
            {
                return Unsubmitted(transportKey, "failed", "dial_precondition_failed", Failure("dial", ex));
            }
            operation.Error = Failure("dial", ex);
            return Snapshot(operation);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    /// <summary>Re-reads only the PhoneCall returned for this operation.</summary>
    public TelephonyCallResult? GetOperationStatus(string operationId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _operations.TryGetValue(operationId, out var operation) ? Snapshot(operation) : null;
    }

    /// <summary>
    /// Ends only a call started and tracked by this service; it never hangs up
    /// an arbitrary system-wide call. The host must authorize this action.
    /// </summary>
    public async Task<TelephonyCallResult?> EndCallAsync(
        string operationId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _mutationLock.WaitAsync(cancellationToken);
        try
        {
            if (!_operations.TryGetValue(operationId, out var operation))
            {
                return null;
            }
            if (operation.Call is null || Snapshot(operation).State == "ended")
            {
                return Snapshot(operation);
            }

            operation.EndRequested = true;
            try
            {
                var result = await operation.Call.EndAsync().AsTask(cancellationToken);
                operation.ApiStatus = $"End:{result}";
                if (result != PhoneCallOperationStatus.Succeeded)
                {
                    operation.Error = new("end", "end_operation_failed");
                }
            }
            catch (Exception ex)
            {
                operation.Error = ex is OperationCanceledException
                    ? new("end", "cancelled_after_submission")
                    : Failure("end", ex);
            }
            return Snapshot(operation);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public void Dispose()
    {
        // Disposing a tray app must never hang up a user's call. PhoneCall
        // objects and request deduplication state are memory-only.
        _disposed = true;
        _operations.Clear();
        _requestOperations.Clear();
        _mutationLock.Dispose();
    }

    private static async Task<IReadOnlyList<TransportHandle>> FindTransportsAsync(
        List<TelephonyDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var result = new List<TransportHandle>();
        try
        {
            var devices = await DeviceInformation.FindAllAsync(
                PhoneLineTransportDevice.GetDeviceSelector(PhoneLineTransport.Bluetooth)).AsTask(cancellationToken);
            foreach (var device in devices)
            {
                try
                {
                    var transport = PhoneLineTransportDevice.FromId(device.Id);
                    if (transport is not null)
                    {
                        result.Add(new(Key("transport", transport.DeviceId), device, transport));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    diagnostics.Add(Failure("transport", ex));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.Add(Failure("transport_enumeration", ex));
        }
        return result;
    }

    private static async Task<IReadOnlyList<LineHandle>> FindLinesAsync(
        IReadOnlyList<TransportHandle> transports,
        List<TelephonyDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var result = new List<LineHandle>();
        try
        {
            var store = await PhoneCallManager.RequestStoreAsync().AsTask(cancellationToken);
            if (store is null)
            {
                diagnostics.Add(new("lines", "phone_call_store_unavailable"));
                return result;
            }

            var ids = new ConcurrentDictionary<Guid, byte>();
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watcher = store.RequestLineWatcher();
            watcher.LineAdded += (_, change) => ids.TryAdd(change.LineId, 0);
            watcher.EnumerationCompleted += (_, _) => completed.TrySetResult(true);
            watcher.Stopped += (_, _) => completed.TrySetResult(false);
            watcher.Start();
            try
            {
                await completed.Task.WaitAsync(EnumerationTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                diagnostics.Add(new("lines", "enumeration_timeout"));
            }
            finally
            {
                watcher.Stop();
            }

            foreach (var id in ids.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await PhoneLine.FromIdAsync(id).AsTask(cancellationToken);
                if (line is null || line.Transport != PhoneLineTransport.Bluetooth)
                {
                    continue;
                }
                var owner = transports.SingleOrDefault(transport =>
                    string.Equals(transport.Transport.DeviceId, line.TransportDeviceId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(transport.Device.Id, line.TransportDeviceId, StringComparison.OrdinalIgnoreCase));
                result.Add(new(Key("line", id.ToString("D")), owner?.Key, line));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.Add(Failure("line_enumeration", ex));
        }
        return result;
    }

    private static TelephonyTransportInfo ToPublicTransport(TransportHandle handle) => new(
        handle.Key, handle.Device.Name, handle.Device.IsEnabled,
        handle.Transport.IsRegistered(), ReadAccessStatus(handle.Device.Id));

    private static TelephonyLineInfo ToPublicLine(LineHandle handle) => new(
        handle.Key, handle.TransportKey, handle.Line.Transport.ToString(),
        handle.Line.CanDial, handle.Line.NetworkState.ToString());

    private static string ReadAccessStatus(string id)
    {
        try { return DeviceAccessInformation.CreateFromId(id).CurrentStatus.ToString(); }
        catch { return "unknown"; }
    }

    private static TelephonyCallResult Snapshot(CallOperation operation)
    {
        var state = operation.TerminalFailure ? "failed" : operation.Error is not null ? "unknown" : "requested";
        var verified = false;
        try
        {
            if (operation.Call is not null)
            {
                state = operation.Call.Status switch
                {
                    PhoneCallStatus.Dialing => "dialing",
                    PhoneCallStatus.Talking => "connected",
                    PhoneCallStatus.Incoming => "incoming",
                    PhoneCallStatus.Held => "held",
                    PhoneCallStatus.Ended => "ended",
                    _ => "unknown"
                };
                verified = state != "unknown";
            }
        }
        catch (Exception ex)
        {
            operation.Error = Failure("call_state", ex);
            state = "unknown";
        }
        return new(operation.Id, state, operation.RequestSubmitted, operation.ApiStatus, verified,
            operation.RequestedAtUtc, DateTimeOffset.UtcNow, operation.TransportKey,
            operation.EndRequested, operation.Error);
    }

    private static bool IsPotentiallyActive(CallOperation operation) =>
        Snapshot(operation).State is not ("ended" or "failed");

    private static TelephonyCallResult Unsubmitted(
        string transportKey, string state, string code, TelephonyDiagnostic? diagnostic = null) =>
        new(string.Empty, state, false, "NotSubmitted", false, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, transportKey, false, diagnostic ?? new("dial", code));

    private static TelephonyDiagnostic Failure(string stage, Exception exception) =>
        new(stage, "windows_api_failure", exception.GetType().Name, exception.HResult.ToString("X8"));

    private static string Key(string prefix, string raw) =>
        $"{prefix}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw.ToUpperInvariant())))[..16].ToLowerInvariant()}";

    private static string NormalizeNumber(string number)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(number);
        var normalized = new string(number.Where(character => character is not (' ' or '-' or '(' or ')')).ToArray());
        var digits = normalized.StartsWith('+') ? normalized[1..] : normalized;
        if (digits.Length is < 3 or > 20 || digits.Any(static character => character is < '0' or > '9'))
        {
            throw new ArgumentException("Use a telephone number containing digits and an optional leading plus sign.", nameof(number));
        }
        return normalized;
    }

    private sealed record TransportHandle(string Key, DeviceInformation Device, PhoneLineTransportDevice Transport);
    private sealed record LineHandle(string Key, string? TransportKey, PhoneLine Line);

    private sealed class CallOperation(string id, string transportKey)
    {
        public string Id { get; } = id;
        public string TransportKey { get; } = transportKey;
        public DateTimeOffset RequestedAtUtc { get; } = DateTimeOffset.UtcNow;
        public bool RequestSubmitted { get; set; }
        public string ApiStatus { get; set; } = "Requested";
        public PhoneCall? Call { get; set; }
        public bool EndRequested { get; set; }
        public bool TerminalFailure { get; set; }
        public TelephonyDiagnostic? Error { get; set; }
    }
}
