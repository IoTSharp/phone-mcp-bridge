using System.Security.Cryptography;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.Security;

// Tokens bind an authorized client's preview to a single execution. They are
// not a substitute for the client's obtaining the user's authorization.
internal sealed class ActionConfirmationStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public string Prepare(string action, string recipient, string body)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var key in _entries.Where(pair =>
                (pair.Value.Expires < now && pair.Value.Execution is null) ||
                (pair.Value.RetainUntil < now && pair.Value.Execution?.IsCompleted == true)).Select(pair => pair.Key).ToArray())
                _entries.Remove(key);
            if (_entries.Count >= 1000)
            {
                // Eviction makes an old token invalid; it never authorizes a replay.
                var completed = _entries.Where(pair => pair.Value.Execution?.IsCompleted == true)
                    .OrderBy(pair => pair.Value.RetainUntil).Select(pair => pair.Key).FirstOrDefault();
                if (completed is not null) _entries.Remove(completed);
            }
            if (_entries.Count >= 1000) throw new InvalidOperationException("Confirmation capacity reached.");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _entries.Add(token, new Entry(Fingerprint(action, recipient, body), now.AddMinutes(5)));
            return token;
        }
    }

    public Task<object> ExecuteAsync(string token, string action, string recipient, string body, Func<Task<object>> execute)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(token, out var entry) || entry.Fingerprint != Fingerprint(action, recipient, body))
                throw new ArgumentException("Confirmation is missing or does not match the action.");
            if (entry.Execution is not null) return entry.Execution;
            if (entry.Expires < DateTimeOffset.UtcNow) throw new ArgumentException("Confirmation expired.");
            // Install the task before running any code that could touch the phone.
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.Execution = completion.Task;
            entry.RetainUntil = DateTimeOffset.UtcNow.AddHours(24);
            _ = CompleteAsync(completion, execute);
            return completion.Task;
        }
    }

    private static async Task CompleteAsync(TaskCompletionSource<object> completion, Func<Task<object>> execute)
    {
        try { completion.SetResult(await execute()); }
        catch
        {
            completion.SetResult(new { state = "unknown", message = "执行异常，结果未知；禁止自动重新准备或提交此动作。" });
        }
    }

    private static string Fingerprint(string action, string recipient, string body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{action}\0{recipient}\0{body}")));

    private sealed class Entry(string fingerprint, DateTimeOffset expires)
    {
        public string Fingerprint { get; } = fingerprint;
        public DateTimeOffset Expires { get; } = expires;
        public DateTimeOffset RetainUntil { get; set; } = expires;
        public Task<object>? Execution { get; set; }
    }
}
