using System.Security.Cryptography;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.Security;

// Authorization is consumed before a sensitive read begins. No read result,
// message body, verification code, plaintext token or plaintext binding is kept.
internal sealed class SensitiveReadAuthorizationStore(TimeProvider? timeProvider = null)
{
    internal const int LifetimeSeconds = 60;
    internal const int Capacity = 256;
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(LifetimeSeconds);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public string Prepare(string binding)
    {
        if (!ValidBinding(binding)) throw new ArgumentException("A bounded nonempty read binding is required.", nameof(binding));
        lock (_gate)
        {
            var timestamp = _timeProvider.GetTimestamp();
            Prune(timestamp);
            if (_entries.Count >= Capacity) throw new InvalidOperationException("Sensitive read authorization capacity reached.");
            var bytes = RandomNumberGenerator.GetBytes(32);
            try
            {
                var token = Convert.ToHexString(bytes);
                _entries.Add(TokenHash(bytes), new Entry(BindingHash(binding), timestamp));
                return token;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public bool TryConsume(string? token, string binding)
    {
        if (token is null || token.Length != 64 || !ValidBinding(binding) ||
            token.Any(value => value is not (>= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f'))) return false;
        var bytes = Convert.FromHexString(token);
        var tokenHash = TokenHash(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        var bindingHash = BindingHash(binding);
        try
        {
            lock (_gate)
            {
                Prune(_timeProvider.GetTimestamp());
                if (!_entries.TryGetValue(tokenHash, out var entry) ||
                    !CryptographicOperations.FixedTimeEquals(entry.BindingHash, bindingHash)) return false;
                _entries.Remove(tokenHash);
                CryptographicOperations.ZeroMemory(entry.BindingHash);
                return true;
            }
        }
        finally { CryptographicOperations.ZeroMemory(bindingHash); }
    }

    public void Consume(string? token, string binding)
    {
        if (!TryConsume(token, binding))
            throw new ArgumentException("Sensitive read authorization is missing, expired, consumed, or does not match this request.", nameof(token));
    }

    private void Prune(long timestamp)
    {
        foreach (var key in _entries.Where(pair => Expired(pair.Value.Timestamp, timestamp)).Select(pair => pair.Key).ToArray())
        {
            CryptographicOperations.ZeroMemory(_entries[key].BindingHash);
            _entries.Remove(key);
        }
    }

    private bool Expired(long created, long now)
    {
        var elapsed = _timeProvider.GetElapsedTime(created, now);
        return elapsed < TimeSpan.Zero || elapsed >= Lifetime;
    }

    private static bool ValidBinding(string? binding) => !string.IsNullOrWhiteSpace(binding) && binding.Length <= 4096;
    private static string TokenHash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] BindingHash(string binding) => SHA256.HashData(Encoding.UTF8.GetBytes("sensitive-message-read-v1\0" + binding));
    private sealed record Entry(byte[] BindingHash, long Timestamp);
}
