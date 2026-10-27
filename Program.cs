using System.Text;
using DarkHoney.PhoneMcpBridge.Bluetooth;
using DarkHoney.PhoneMcpBridge.Http;
using DarkHoney.PhoneMcpBridge.Security;
using DarkHoney.PhoneMcpBridge.Tray;

namespace DarkHoney.PhoneMcpBridge;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ApplicationConfiguration.Initialize();

        using var instanceMutex = new Mutex(true, "Local\\DarkHoney.PhoneMcpBridge", out var isFirstInstance);
        if (!isFirstInstance)
        {
            MessageBox.Show(
                "手机桥接已在系统托盘运行。",
                "DarkHoney 手机桥接",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var settings = BridgeSettings.FromEnvironment();
        var tokenStore = new LocalTokenStore(settings.TokenPath);
        var token = tokenStore.LoadOrCreate();
        var pairing = new BluetoothPairingService();
        using var server = new McpHttpServer(settings, token, pairing);

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"无法启动本地 MCP 服务。\n\n{ex.Message}",
                "DarkHoney 手机桥接",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        using var tray = new TrayApplicationContext(server, pairing, token);
        Application.Run(tray);
    }
}
