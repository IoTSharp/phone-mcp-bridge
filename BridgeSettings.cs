namespace DarkHoney.PhoneMcpBridge;

internal sealed record BridgeSettings(int Port, string TokenPath)
{
    public string Endpoint => $"http://127.0.0.1:{Port}/mcp";

    public static BridgeSettings FromEnvironment()
    {
        var port = 8765;
        var configuredPort = Environment.GetEnvironmentVariable("DARKHONEY_PHONE_BRIDGE_PORT");
        if (int.TryParse(configuredPort, out var parsedPort) && parsedPort is >= 1024 and <= 65535)
        {
            port = parsedPort;
        }

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DarkHoney",
            "PhoneMcpBridge");
        return new BridgeSettings(port, Path.Combine(root, "mcp-token.dpapi"));
    }
}
