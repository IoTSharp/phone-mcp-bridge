using System.Text;

namespace DarkHoney.PhoneMcpBridge.DirectHfp;

internal interface IHfpAtTransport : IAsyncDisposable
{
    Task WriteAsync(string command, CancellationToken cancellationToken);
    Task<string?> ReadLineAsync(CancellationToken cancellationToken);
}

internal sealed record HfpAtResponse(bool RequestSubmitted, bool Succeeded, string Terminal,
    IReadOnlyList<string> Lines, string? Error = null);

/// <summary>One reader and one outstanding AT command; URCs never complete a command.</summary>
internal sealed class HfpAtChannel : IAsyncDisposable
{
    private readonly IHfpAtTransport _transport;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _pendingGate = new();
    private readonly Task _reader;
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeStarted;
    private PendingCommand? _pending;
    private volatile bool _connected = true;
    private volatile bool _synchronized = true;

    public HfpAtChannel(IHfpAtTransport transport)
    {
        _transport = transport;
        _reader = Task.Run(ReadLoopAsync);
    }

    public bool Connected => _connected;
    public bool Synchronized => _synchronized;
    public event Action<string>? UnsolicitedLine;

    public async Task<HfpAtResponse> ExecuteAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (command.Contains('\r') || command.Contains('\n'))
            throw new ArgumentException("An AT command cannot contain line breaks.", nameof(command));
        await _commandGate.WaitAsync(cancellationToken);
        var attempted = false;
        PendingCommand? pending = null;
        try
        {
            if (!_connected || !_synchronized)
                return new(false, false, "NotSubmitted", [], "channel_not_synchronized");
            pending = new();
            lock (_pendingGate) { _pending = pending; }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
            deadline.CancelAfter(timeout);
            attempted = true;
            await _transport.WriteAsync(command, deadline.Token).WaitAsync(deadline.Token);
            return await pending.Completion.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (attempted) { _synchronized = false; }
            return new(attempted, false, "Unknown", [], cancellationToken.IsCancellationRequested ? "cancelled_after_submission" : "command_timeout");
        }
        catch (Exception exception)
        {
            if (attempted) { _synchronized = false; }
            return new(attempted, false, "Unknown", [], $"{exception.GetType().Name}:{exception.HResult:X8}");
        }
        finally
        {
            lock (_pendingGate) { if (ReferenceEquals(_pending, pending)) { _pending = null; } }
            _commandGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                var raw = await _transport.ReadLineAsync(_shutdown.Token);
                if (raw is null) { break; }
                var line = raw.Trim();
                if (line.Length == 0) { continue; }
                var urc = line == "RING" || line.StartsWith("+CIEV:", StringComparison.Ordinal) ||
                    line.StartsWith("+CLIP:", StringComparison.Ordinal) || line.StartsWith("+CCWA:", StringComparison.Ordinal) ||
                    line is "NO CARRIER" or "BUSY" or "NO ANSWER";
                if (urc) { UnsolicitedLine?.Invoke(line); }
                lock (_pendingGate)
                {
                    var pending = _pending;
                    if (pending is null) { continue; }
                    if (line == "OK")
                        pending.Completion.TrySetResult(new(true, true, line, pending.Lines.ToArray()));
                    else if (line is "ERROR" or "NO CARRIER" or "BUSY" or "NO ANSWER" || line.StartsWith("+CME ERROR:", StringComparison.Ordinal))
                        pending.Completion.TrySetResult(new(true, false, line.StartsWith("+CME ERROR:", StringComparison.Ordinal) ? "+CME ERROR" : line, pending.Lines.ToArray(), "ag_rejected_command"));
                    else if (!urc && !line.StartsWith("AT", StringComparison.Ordinal))
                    {
                        // An unbounded or malformed peer response must not
                        // become an unlimited sensitive in-memory transcript.
                        if (pending.Lines.Count >= 128 || line.Length > 4096)
                        {
                            _synchronized = false;
                            pending.Completion.TrySetResult(new(true, false, "Unknown", [], "response_limit"));
                        }
                        else { pending.Lines.Add(line); }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { /* Peer/transport failure is reported without its raw contents. */ }
        finally
        {
            _connected = false;
            _synchronized = false;
            lock (_pendingGate)
                _pending?.Completion.TrySetResult(new(true, false, "Unknown", [], "transport_closed"));
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) == 0) _ = DisposeCoreAsync();
        return new(_disposeCompletion.Task);
    }

    private async Task DisposeCoreAsync()
    {
        List<Exception> errors = [];
        _connected = false;
        _synchronized = false;
        try { _shutdown.Cancel(); }
        catch (Exception exception) when (HfpTransportLifetime.IsAlreadyClosed(exception)) { }
        catch (Exception exception) { errors.Add(exception); }
        try { await _transport.DisposeAsync(); }
        catch (Exception exception) when (HfpTransportLifetime.IsAlreadyClosed(exception)) { }
        catch (Exception exception) { errors.Add(exception); }
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { /* A faulty transport must not block closing indefinitely. */ }
        catch (Exception exception) when (HfpTransportLifetime.IsAlreadyClosed(exception)) { }
        catch (Exception exception) { errors.Add(exception); }
        try { _shutdown.Dispose(); }
        catch (Exception exception) { errors.Add(exception); }
        if (errors.Count == 0) _disposeCompletion.TrySetResult();
        else _disposeCompletion.TrySetException(errors);
        // Disposing the RFCOMM control channel never sends CHUP/ATH.
    }

    private sealed class PendingCommand
    {
        public List<string> Lines { get; } = [];
        public TaskCompletionSource<HfpAtResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
