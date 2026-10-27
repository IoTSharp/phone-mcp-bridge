using System.Security.Cryptography;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.Security;

internal sealed class LocalTokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DarkHoney.PhoneMcpBridge.mcp-token.v1");
    private readonly string _path;
    private readonly string _legacyPath;

    public LocalTokenStore(string path)
    {
        _path = path;
        _legacyPath = path.EndsWith(".dpapi", StringComparison.OrdinalIgnoreCase)
            ? path[..^".dpapi".Length]
            : string.Empty;
    }

    public string LoadOrCreate()
    {
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("MCP token path has no parent directory.");
        Directory.CreateDirectory(directory);

        if (TryReadToken(_path, out var existing))
        {
            if (TryUnprotect(File.ReadAllBytes(_path)) is null)
            {
                try
                {
                    WriteProtected(existing, _path);
                    SetHidden(_path);
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep a readable legacy token if a previous installation made
                    // the file temporarily non-replaceable. The next launch retries.
                }
                catch (IOException)
                {
                    // Treat a transient file-system failure like the access case.
                }
            }
            return existing;
        }

        if (!string.IsNullOrWhiteSpace(_legacyPath) && TryReadToken(_legacyPath, out existing))
        {
            try
            {
                WriteProtected(existing, _path);
                SetHidden(_path);
                TryDeleteLegacy();
            }
            catch (UnauthorizedAccessException)
            {
                // The old file can still be used for this run if migration is
                // blocked by its ACL or an external scanner.
            }
            catch (IOException)
            {
                // Retry the migration on a later launch.
            }
            return existing;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace("+", "-", StringComparison.Ordinal)
            .Replace("/", "_", StringComparison.Ordinal)
            .TrimEnd('=');
        WriteProtected(token, _path);
        SetHidden(_path);

        return token;
    }

    private static bool TryReadToken(string path, out string token)
    {
        token = string.Empty;
        if (!File.Exists(path))
        {
            return false;
        }

        var stored = File.ReadAllBytes(path);
        token = TryUnprotect(stored) ?? TryReadLegacyPlaintext(stored) ?? string.Empty;
        return token.Length >= 32;
    }

    private void TryDeleteLegacy()
    {
        if (string.IsNullOrWhiteSpace(_legacyPath) ||
            string.Equals(_legacyPath, _path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            File.Delete(_legacyPath);
        }
        catch (UnauthorizedAccessException)
        {
            // Cleanup is best-effort; the protected token is already active.
        }
        catch (IOException)
        {
            // Cleanup is best-effort; the protected token is already active.
        }
    }

    private static void SetHidden(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Hidden);
        }
        catch (IOException)
        {
            // Hiding the file is cosmetic; the token remains protected by loopback binding and bearer auth.
        }
    }

    private static string? TryUnprotect(byte[] stored)
    {
        try
        {
            var clear = ProtectedData.Unprotect(stored, Entropy, DataProtectionScope.CurrentUser);
            var token = Encoding.UTF8.GetString(clear).Trim();
            return token.Length >= 32 ? token : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? TryReadLegacyPlaintext(byte[] stored)
    {
        try
        {
            var token = Encoding.UTF8.GetString(stored).Trim();
            return token.Length >= 32 ? token : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static void WriteProtected(string token, string path)
    {
        var clear = Encoding.UTF8.GetBytes(token);
        var protectedBytes = ProtectedData.Protect(clear, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, protectedBytes);
    }
}
