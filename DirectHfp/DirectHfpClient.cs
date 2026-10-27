using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

/// <summary>Owns one HFP control session. Closing it never ends a telephone call.</summary>
internal sealed class DirectHfpClient : IAsyncDisposable
{
    private readonly IHfpAtTransportFactory _factory;
    private readonly TimeSpan _commandTimeout;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly Dictionary<string, int> _indicators = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _indicatorNames = [];
    private readonly List<HfpEvent> _events = [];
    private readonly Dictionary<string, StoredOperation> _operations = new(StringComparer.Ordinal);
    private HfpAtChannel? _channel;
    private HfpCallSummary[] _calls = [];
    private string? _connectionKey, _deviceName, _addressSuffix, _currentOperationId, _error;
    private string _callState = "unknown";
    private bool _slc;
    private DateTimeOffset _checkedAtUtc = DateTimeOffset.UtcNow;

    public DirectHfpClient(IHfpAtTransportFactory? factory = null, TimeSpan? commandTimeout = null)
    {
        _factory = factory ?? new WindowsHfpAtTransportFactory();
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(8);
        if (_commandTimeout <= TimeSpan.Zero) { throw new ArgumentOutOfRangeException(nameof(commandTimeout)); }
    }

    public DirectHfpStatus GetSnapshot()
    {
        lock (_stateGate)
        {
            ObserveChannelLoss();
            var connected = _channel?.Connected == true;
            var synchronized = connected && _channel!.Synchronized;
            return new(_checkedAtUtc, connected, connected && _slc, synchronized,
                _connectionKey, _deviceName, _addressSuffix, _callState, _currentOperationId,
                new Dictionary<string, int>(_indicators, StringComparer.OrdinalIgnoreCase),
                _calls.ToArray(), _events.ToArray(), "not_ready",
                _error ?? (connected && !synchronized ? "channel_not_synchronized" : null));
        }
    }

    public DirectHfpActionResult? GetOperationStatus(string operationId)
    {
        lock (_stateGate) { ObserveChannelLoss(); return _operations.GetValueOrDefault(operationId)?.Result; }
    }

    public async Task<DirectHfpStatus> ConnectAsync(string expectedDeviceName = "iPhone", CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            lock (_stateGate)
            {
                if (_channel?.Connected == true)
                {
                    if (!string.Equals(_deviceName, expectedDeviceName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("disconnect_before_changing_target");
                    return GetSnapshot();
                }
            }
            await CloseChannelAsync();
            HfpTransportConnection connection;
            using var connectionDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectionDeadline.CancelAfter(TimeSpan.FromSeconds(15));
            try { connection = await _factory.OpenAsync(expectedDeviceName, connectionDeadline.Token).WaitAsync(connectionDeadline.Token); }
            catch (Exception exception)
            {
                lock (_stateGate)
                {
                    _error = $"connect_failed:{exception.GetType().Name}:{exception.HResult:X8}";
                    _checkedAtUtc = DateTimeOffset.UtcNow;
                }
                return GetSnapshot();
            }
            var channel = new HfpAtChannel(connection.Transport);
            channel.UnsolicitedLine += HandleUnsolicitedLine;
            lock (_stateGate)
            {
                _channel = channel;
                _connectionKey = connection.ConnectionKey;
                _deviceName = connection.DeviceName;
                _addressSuffix = connection.AddressSuffix;
                _currentOperationId = null;
                _callState = "unknown";
                _calls = [];
                _slc = false;
                _error = null;
                _indicators.Clear();
                _indicatorNames.Clear();
                _events.Clear();
                _checkedAtUtc = DateTimeOffset.UtcNow;
            }

            // Advertise only the basic HF feature set. Codec negotiation and
            // enhanced audio are not claimed by this control-only backend.
            var response = await channel.ExecuteAsync("AT+BRSF=0", _commandTimeout, cancellationToken);
            if (!response.Succeeded || !response.Lines.Any(line => Regex.IsMatch(line, @"^\+BRSF:\s*\d+\s*$")))
                return await HandshakeFailedAsync(response, "brsf_invalid");
            response = await channel.ExecuteAsync("AT+CIND=?", _commandTimeout, cancellationToken);
            if (!response.Succeeded || !ReadIndicatorDefinitions(response.Lines))
                return await HandshakeFailedAsync(response, "cind_definitions_invalid");
            response = await channel.ExecuteAsync("AT+CIND?", _commandTimeout, cancellationToken);
            if (!response.Succeeded || !ReadIndicatorValues(response.Lines))
                return await HandshakeFailedAsync(response, "cind_values_invalid");
            response = await channel.ExecuteAsync("AT+CMER=3,0,0,1", _commandTimeout, cancellationToken);
            if (!response.Succeeded) { return await HandshakeFailedAsync(response, "cmer_rejected"); }
            lock (_stateGate) { _slc = true; _checkedAtUtc = DateTimeOffset.UtcNow; }

            // Caller ID is optional: a definitive ERROR leaves the mandatory
            // service connection usable; an unknown response requires reconnect.
            response = await channel.ExecuteAsync("AT+CLIP=1", _commandTimeout, cancellationToken);
            if (!channel.Synchronized)
                return await HandshakeFailedAsync(response, "clip_outcome_unknown");
            return GetSnapshot();
        }
        finally { _sessionGate.Release(); }
    }

    public async Task<DirectHfpStatus> GetStatusAsync(bool queryCalls = false, CancellationToken cancellationToken = default)
    {
        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            if (!Ready()) { return GetSnapshot(); }
            var response = await _channel!.ExecuteAsync("AT+CIND?", _commandTimeout, cancellationToken);
            if (!response.Succeeded || !ReadIndicatorValues(response.Lines))
            {
                SetError(response.Error ?? "cind_values_invalid");
                return GetSnapshot();
            }
            if (queryCalls) { await QueryCallsAsync(cancellationToken); }
            return GetSnapshot();
        }
        finally { _sessionGate.Release(); }
    }

    public Task<DirectHfpActionResult> DialAsync(string phoneNumber, string requestId, CancellationToken cancellationToken = default, string? expectedConnectionKey = null)
    {
        // Only ASCII digits and one optional leading plus can reach an ATD.
        if (string.IsNullOrWhiteSpace(phoneNumber) || !Regex.IsMatch(phoneNumber, @"^\+?[0-9]{3,20}$"))
            throw new ArgumentException("invalid_phone_number", nameof(phoneNumber));
        var signature = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(phoneNumber)));
        return ActAsync("dial", "ATD" + phoneNumber + ";", signature, requestId, cancellationToken, null, expectedConnectionKey);
    }

    public Task<DirectHfpActionResult> AnswerAsync(string requestId, CancellationToken cancellationToken = default,
        string? expectedOperationId = null, string? expectedConnectionKey = null) =>
        ActAsync("answer", "ATA", "answer", requestId, cancellationToken, expectedOperationId, expectedConnectionKey);

    public Task<DirectHfpActionResult> HangupAsync(string requestId, CancellationToken cancellationToken = default,
        string? expectedOperationId = null, string? expectedConnectionKey = null) =>
        ActAsync("hangup", "AT+CHUP", "hangup", requestId, cancellationToken, expectedOperationId, expectedConnectionKey);

    private async Task<DirectHfpActionResult> ActAsync(string action, string command, string signature,
        string requestId, CancellationToken cancellationToken, string? expectedOperationId = null, string? expectedConnectionKey = null)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
            throw new ArgumentException("request_id_required", nameof(requestId));
        await _sessionGate.WaitAsync(cancellationToken);
        try
        {
            StoredOperation operation;
            lock (_stateGate)
            {
                if (_operations.TryGetValue(requestId, out var existing))
                {
                    if (existing.Result.Action != action || existing.Signature != signature)
                        throw new InvalidOperationException("request_id_conflict");
                    return existing.Result;
                }
                if (_operations.Count >= 256) { throw new InvalidOperationException("operation_capacity_reached"); }
                var now = DateTimeOffset.UtcNow;
                var callId = action == "dial" ? requestId : _currentOperationId ?? requestId;
                operation = new(signature, new(callId, action, "not_submitted", false, false,
                    _connectionKey, now, now));
                _operations.Add(requestId, operation);
                if (!Ready()) { return Reject(operation, "hfp_not_ready"); }
                if ((expectedOperationId is not null && expectedOperationId != _currentOperationId) ||
                    (expectedConnectionKey is not null && expectedConnectionKey != _connectionKey))
                    return Reject(operation, "prepared_call_or_connection_changed");
                if (action == "dial" && (_callState != "idle" && _callState != "ended"))
                    return Reject(operation, "phone_not_verified_idle");
                if (action == "dial" && _currentOperationId is not null &&
                    _operations.TryGetValue(_currentOperationId, out var previous) &&
                    previous.Result.RequestSubmitted && previous.Result.State is "unknown" or "requested")
                    return Reject(operation, "previous_call_outcome_unknown");
                if (action == "answer" && _callState != "incoming")
                    return Reject(operation, "incoming_call_not_verified");
                if (action == "hangup" && (_currentOperationId is null || _callState is "idle" or "ended" or "unknown"))
                    return Reject(operation, "tracked_active_call_required");
                if (action == "dial") { _currentOperationId = requestId; }
                operation.Result = operation.Result with { State = "requested" };
            }

            var response = await _channel!.ExecuteAsync(command, _commandTimeout, cancellationToken);
            lock (_stateGate)
            {
                var unknown = response.Terminal == "Unknown";
                operation.Result = operation.Result with
                {
                    RequestSubmitted = response.RequestSubmitted,
                    State = response.Succeeded ? operation.Result.StateVerified ? operation.Result.State : "requested" : unknown ? "unknown" : "failed",
                    StateVerified = response.Succeeded && operation.Result.StateVerified,
                    CheckedAtUtc = DateTimeOffset.UtcNow,
                    Error = response.Error
                };
                if (unknown) { _callState = "unknown"; }
                _checkedAtUtc = DateTimeOffset.UtcNow;
            }
            if (response.Succeeded && _channel.Synchronized)
                await QueryCallsAsync(cancellationToken);
            lock (_stateGate) { return operation.Result; }
        }
        finally { _sessionGate.Release(); }
    }

    private DirectHfpActionResult Reject(StoredOperation operation, string error)
    {
        operation.Result = operation.Result with { State = "not_submitted", Error = error, CheckedAtUtc = DateTimeOffset.UtcNow };
        return operation.Result;
    }

    private bool Ready()
    {
        lock (_stateGate) { return _slc && _channel is { Connected: true, Synchronized: true }; }
    }

    private bool ReadIndicatorDefinitions(IReadOnlyList<string> lines)
    {
        var line = lines.FirstOrDefault(value => value.StartsWith("+CIND:", StringComparison.Ordinal));
        if (line is null) { return false; }
        var matches = Regex.Matches(line, "\\(\\s*\"(?<name>[A-Za-z][A-Za-z0-9_-]*)\"\\s*,");
        var names = matches.Select(match => match.Groups["name"].Value.ToLowerInvariant()).ToArray();
        if (names.Length is < 2 or > 32 || names.Distinct().Count() != names.Length ||
            !names.Contains("call") || !names.Contains("callsetup")) { return false; }
        lock (_stateGate) { _indicatorNames.Clear(); _indicatorNames.AddRange(names); }
        return true;
    }

    private bool ReadIndicatorValues(IReadOnlyList<string> lines)
    {
        var line = lines.FirstOrDefault(value => value.StartsWith("+CIND:", StringComparison.Ordinal));
        if (line is null) { return false; }
        var fields = line[(line.IndexOf(':') + 1)..].Split(',');
        lock (_stateGate)
        {
            if (fields.Length != _indicatorNames.Count) { return false; }
            var values = new int[fields.Length];
            for (var index = 0; index < fields.Length; index++)
                if (!int.TryParse(fields[index].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out values[index])) { return false; }
            for (var index = 0; index < values.Length; index++) { _indicators[_indicatorNames[index]] = values[index]; }
            ApplyIndicators();
            _checkedAtUtc = DateTimeOffset.UtcNow;
            return true;
        }
    }

    private async Task<bool> QueryCallsAsync(CancellationToken cancellationToken)
    {
        var response = await _channel!.ExecuteAsync("AT+CLCC", _commandTimeout, cancellationToken);
        if (!response.Succeeded)
        {
            lock (_stateGate)
            {
                _error = response.Error ?? "clcc_failed";
                foreach (var operation in _operations.Values.Where(value => value.Result.OperationId == _currentOperationId && value.Result.State == "requested"))
                    operation.Result = operation.Result with { State = "unknown", StateVerified = false, Error = "call_readback_failed", CheckedAtUtc = DateTimeOffset.UtcNow };
            }
            return false;
        }
        var calls = new List<HfpCallSummary>();
        foreach (var line in response.Lines.Where(value => value.StartsWith("+CLCC:", StringComparison.Ordinal)))
        {
            // Deliberately ignore all optional caller number and name fields.
            var match = Regex.Match(line, @"^\+CLCC:\s*(\d+)\s*,\s*([01])\s*,\s*([0-6])\s*,\s*\d+\s*,\s*([01])(?:\s*,|\s*$)");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out var index))
            {
                SetError("clcc_response_invalid");
                return false;
            }
            var state = match.Groups[3].Value switch { "0" => "connected", "1" => "held", "2" or "3" => "dialing", "4" or "5" => "incoming", _ => "unknown" };
            calls.Add(new(index, match.Groups[2].Value == "0" ? "outgoing" : "incoming", state, match.Groups[4].Value == "1"));
        }
        lock (_stateGate)
        {
            var prior = _callState;
            _calls = calls.ToArray();
            if (_calls.Length > 0)
            {
                _callState = _calls.Any(call => call.State == "connected") ? "connected" :
                    _calls.Any(call => call.State == "incoming") ? "incoming" : _calls[0].State;
                if (_callState == "incoming") { EnsureIncomingOperation(); }
                VerifyOperation(_callState);
            }
            else if (_currentOperationId is not null && _operations.TryGetValue(_currentOperationId, out var operation))
            {
                if (_operations.Values.Any(value => value.Result.OperationId == _currentOperationId && value.Result.Action == "hangup" && value.Result.State == "requested") ||
                    prior is "connected" or "held" or "dialing" or "incoming")
                {
                    _callState = "ended";
                    VerifyOperation("ended");
                }
                // An empty list immediately following ATD OK does not establish
                // completion, connection, or a reason to resubmit the dial.
            }
            else { ApplyIndicators(); }
            _checkedAtUtc = DateTimeOffset.UtcNow;
            _error = null;
        }
        return true;
    }

    private void HandleUnsolicitedLine(string line)
    {
        lock (_stateGate)
        {
            if (line.StartsWith("+CIEV:", StringComparison.Ordinal))
            {
                var fields = line[6..].Split(',');
                if (fields.Length == 2 && int.TryParse(fields[0].Trim(), out var index) &&
                    int.TryParse(fields[1].Trim(), out var value) && index > 0 && index <= _indicatorNames.Count)
                {
                    _indicators[_indicatorNames[index - 1]] = value;
                    ApplyIndicators();
                }
            }
            else if (line == "RING")
            {
                EnsureIncomingOperation();
                _callState = "incoming";
                AddEvent("ring");
            }
            else if (line.StartsWith("+CLIP:", StringComparison.Ordinal) || line.StartsWith("+CCWA:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, "^\\+(?:CLIP|CCWA):\\s*\"(?<number>[^\"]{0,40})\"");
                var digits = match.Success ? new string(match.Groups["number"].Value.Where(char.IsAsciiDigit).ToArray()) : "";
                AddEvent(line.StartsWith("+CLIP:", StringComparison.Ordinal) ? "caller_id" : "call_waiting",
                    digits.Length >= 4 ? "…" + digits[^4..] : null);
            }
            else if (line is "NO CARRIER" or "BUSY" or "NO ANSWER")
            {
                _callState = "ended";
                _calls = [];
                VerifyOperation("ended");
                AddEvent(line.ToLowerInvariant().Replace(' ', '_'));
            }
            _checkedAtUtc = DateTimeOffset.UtcNow;
        }
    }

    private void ApplyIndicators()
    {
        var previous = _callState;
        var call = _indicators.GetValueOrDefault("call", -1);
        var setup = _indicators.GetValueOrDefault("callsetup", -1);
        _callState = setup == 1 ? "incoming" : call == 1 ?
            (_indicators.GetValueOrDefault("callheld") == 2 ? "held" : "connected") :
            setup is 2 or 3 ? "dialing" : call == 0 && setup == 0 ?
            (previous is "connected" or "held" or "dialing" or "incoming" or "ended" ? "ended" : "idle") : "unknown";
        if (_callState == "incoming") { EnsureIncomingOperation(); }
        if (_callState is "connected" or "held" or "dialing" or "incoming" or "ended") { VerifyOperation(_callState); }
    }

    private void VerifyOperation(string state)
    {
        if (_currentOperationId is null) { return; }
        foreach (var operation in _operations.Values.Where(value => value.Result.OperationId == _currentOperationId))
        {
            if (operation.Result.State is "failed" or "not_submitted") { continue; }
            // A still-active call cannot prove that a submitted hangup completed.
            if (operation.Result.Action == "hangup" && state != "ended") { continue; }
            if (operation.Result.Action == "answer" && state == "incoming") { continue; }
            operation.Result = operation.Result with { State = state, StateVerified = true, CheckedAtUtc = DateTimeOffset.UtcNow, Error = null };
        }
    }

    private void EnsureIncomingOperation()
    {
        if (_currentOperationId is not null && _operations.TryGetValue(_currentOperationId, out var current) &&
            current.Result.State is not ("ended" or "failed" or "not_submitted")) { return; }
        if (_operations.Count >= 256) { _error = "operation_capacity_reached"; return; }
        var id = "incoming-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        _currentOperationId = id;
        _operations.Add(id, new("incoming", new(id, "incoming", "incoming", false, true,
            _connectionKey, now, now)));
    }

    private void AddEvent(string kind, string? numberSuffix = null)
    {
        _events.Add(new(DateTimeOffset.UtcNow, kind, numberSuffix));
        if (_events.Count > 20) { _events.RemoveAt(0); }
    }

    private void SetError(string error)
    {
        lock (_stateGate) { _error = error; _checkedAtUtc = DateTimeOffset.UtcNow; }
    }

    private void ObserveChannelLoss()
    {
        if (!_slc || _channel is not { Connected: false }) { return; }
        _slc = false;
        _error = "transport_closed";
        _checkedAtUtc = DateTimeOffset.UtcNow;
        if (_callState is not ("idle" or "ended")) { _callState = "unknown"; }
        foreach (var operation in _operations.Values.Where(value => value.Result.OperationId == _currentOperationId &&
            value.Result.State is not ("ended" or "failed" or "not_submitted")))
            operation.Result = operation.Result with { State = "unknown", StateVerified = false,
                Error = "control_channel_closed", CheckedAtUtc = _checkedAtUtc };
    }

    private async Task<DirectHfpStatus> HandshakeFailedAsync(HfpAtResponse response, string fallback)
    {
        SetError(response.Error ?? fallback);
        await CloseChannelAsync();
        return GetSnapshot();
    }

    private async Task CloseChannelAsync()
    {
        HfpAtChannel? channel;
        lock (_stateGate)
        {
            channel = _channel;
            _channel = null;
            _slc = false;
            if (_callState is not ("idle" or "ended")) { _callState = "unknown"; }
            foreach (var operation in _operations.Values.Where(value => value.Result.OperationId == _currentOperationId &&
                value.Result.State is not ("ended" or "failed" or "not_submitted")))
                operation.Result = operation.Result with { State = "unknown", StateVerified = false, Error = "control_channel_closed", CheckedAtUtc = DateTimeOffset.UtcNow };
            _checkedAtUtc = DateTimeOffset.UtcNow;
        }
        if (channel is not null)
        {
            channel.UnsolicitedLine -= HandleUnsolicitedLine;
            await channel.DisposeAsync();
        }
    }

    public async Task DisconnectAsync()
    {
        await _sessionGate.WaitAsync();
        try { await CloseChannelAsync(); }
        finally { _sessionGate.Release(); }
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();

    private sealed class StoredOperation(string signature, DirectHfpActionResult result)
    {
        public string Signature { get; } = signature;
        public DirectHfpActionResult Result { get; set; } = result;
    }
}
