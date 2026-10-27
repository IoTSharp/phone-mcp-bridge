using DarkHoney.PhoneMcpBridge.Bluetooth;

namespace DarkHoney.PhoneMcpBridge.Tray;

internal sealed class PairingForm : Form
{
    private readonly BluetoothPairingService _pairing;
    private readonly ListBox _devices = new() { Dock = DockStyle.Fill };
    private readonly Button _refresh = new() { Text = "刷新", AutoSize = true };
    private readonly Button _pair = new() { Text = "配对选中设备", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Text = "准备扫描。" };
    private IReadOnlyList<BluetoothDeviceInfo> _deviceRecords = [];

    public PairingForm(BluetoothPairingService pairing)
    {
        _pairing = pairing;
        Text = "配对 iPhone";
        StartPosition = FormStartPosition.CenterScreen;
        Width = 640;
        Height = 420;
        MinimizeBox = false;
        MaximizeBox = false;

        var instructions = new Label
        {
            Dock = DockStyle.Top,
            Height = 55,
            Padding = new Padding(8),
            Text = "请先在 iPhone 设置 → 蓝牙中打开蓝牙并保持此页可见。选择设备后点击配对；手机弹出配对请求时请确认。"
        };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 42,
            Padding = new Padding(8),
            FlowDirection = FlowDirection.LeftToRight
        };
        buttons.Controls.Add(_refresh);
        buttons.Controls.Add(_pair);
        buttons.Controls.Add(_status);
        Controls.Add(_devices);
        Controls.Add(buttons);
        Controls.Add(instructions);

        _refresh.Click += async (_, _) => await RefreshDevicesAsync();
        _pair.Click += async (_, _) => await PairSelectedAsync();
        Shown += async (_, _) => await RefreshDevicesAsync();
    }

    private async Task RefreshDevicesAsync()
    {
        ToggleButtons(false);
        _status.Text = "扫描蓝牙设备…";
        try
        {
            _deviceRecords = await _pairing.ListPairingCandidatesAsync();
            _devices.Items.Clear();
            foreach (var device in _deviceRecords)
            {
                var state = device.IsPaired ? "已配对" : "未配对";
                var connection = device.IsConnected ? "，已连接" : string.Empty;
                _devices.Items.Add($"{device.Name} [{device.Address}]（{state}{connection}）");
            }
            _status.Text = $"找到 {_deviceRecords.Count} 个设备。";
        }
        catch (Exception ex)
        {
            _status.Text = $"扫描失败：{ex.Message}";
        }
        finally
        {
            ToggleButtons(true);
        }
    }

    private async Task PairSelectedAsync()
    {
        if (_devices.SelectedIndex < 0 || _devices.SelectedIndex >= _deviceRecords.Count)
        {
            _status.Text = "请先选择一个设备。";
            return;
        }

        ToggleButtons(false);
        try
        {
            _status.Text = "正在请求配对，请在 iPhone 上确认…";
            _status.Text = await _pairing.PairAsync(_deviceRecords[_devices.SelectedIndex].Id);
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            _status.Text = $"配对失败：{ex.Message}";
        }
        finally
        {
            ToggleButtons(true);
        }
    }

    private void ToggleButtons(bool enabled)
    {
        _refresh.Enabled = enabled;
        _pair.Enabled = enabled;
    }
}
