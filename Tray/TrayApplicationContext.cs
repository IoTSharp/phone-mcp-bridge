using DarkHoney.PhoneMcpBridge.Bluetooth;
using DarkHoney.PhoneMcpBridge.Http;
using System.Runtime.InteropServices;

namespace DarkHoney.PhoneMcpBridge.Tray;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly McpHttpServer _server;
    private readonly BluetoothPairingService _pairing;
    private readonly string _token;
    private readonly NotifyIcon _notifyIcon;

    public TrayApplicationContext(McpHttpServer server, BluetoothPairingService pairing, string token)
    {
        _server = server;
        _pairing = pairing;
        _token = token;
        _notifyIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "DarkHoney 手机桥接",
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };
        _notifyIcon.DoubleClick += (_, _) => ShowAbout();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _server.Dispose();
        }
        base.Dispose(disposing);
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("配对 iPhone…", null, async (_, _) => await ShowPairingAsync());
        menu.Items.Add("复制 MCP 令牌", null, (_, _) => CopyToken());
        menu.Items.Add("复制 MCP 地址", null, (_, _) => CopyEndpoint());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("服务状态", null, (_, _) => ShowAbout());
        menu.Items.Add("退出", null, (_, _) => ExitThread());
        return menu;
    }

    private async Task ShowPairingAsync()
    {
        using var form = new PairingForm(_pairing);
        form.ShowDialog();
        await Task.CompletedTask;
    }

    private void CopyToken()
    {
        try
        {
            Clipboard.SetText(_token);
            _notifyIcon.ShowBalloonTip(1500, "DarkHoney 手机桥接", "MCP 令牌已复制到剪贴板。", ToolTipIcon.Info);
        }
        catch (ExternalException)
        {
            MessageBox.Show("无法访问剪贴板。", "DarkHoney 手机桥接", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void CopyEndpoint()
    {
        Clipboard.SetText(_server.Endpoint);
        _notifyIcon.ShowBalloonTip(1500, "DarkHoney 手机桥接", "MCP 地址已复制到剪贴板。", ToolTipIcon.Info);
    }

    private void ShowAbout()
    {
        MessageBox.Show(
            $"本地 HTTP MCP 服务：{_server.Endpoint}\n\n" +
            "当前状态：已启动\n" +
            "短信：可读取列表；发送提交与送达分别核验\n" +
            "电话：本应用调用蓝牙接口，不依赖手机连接程序\n" +
            "AI 通话：双向电话音频验证完成后才可启用\n" +
            "配对入口：右键托盘图标 → 配对 iPhone",
            "DarkHoney 手机桥接",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
