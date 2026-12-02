# 自有 SCO 驱动进展

本目录是 KMDF 蓝牙能力探针。它为后续电话音频后端保留私有 ABI，但当前没有实现 SCO 音频连接和 PCM 收发。

2026-10-27 用户要求不必限定为驱动方式，当前已暂停本路线并优先复查 Windows 现有组件和应用接口。这里的签名及加载说明只适用于继续该实验，不是托盘应用的安装前提。

## 已实现的范围

- 通过蓝牙栈的正式 `BTH_PROFILE_DRIVER_INTERFACE` 分配 BRB，并查询 `BRB_SCO_GET_SYSTEM_INFO`。
- 返回真实下层调用状态；未加载、查询失败或控制器能力未知不解释为支持音频。
- 查询版本、能力、绑定代数与状态。绑定只更新内存，关闭所属句柄、设备睡眠或移除会使绑定失效。
- 注册 SCO、读取和写入音频均返回 `STATUS_NOT_SUPPORTED`。停止操作仅撤销本地绑定，不挂断电话。
- INF 只匹配自有本地服务 `{A7E81487-8239-4B38-A7A1-8267C7559F34}`；它不匹配远端 HFP AG 服务，也不替换 Windows 蓝牙驱动。
- 自有设备接口为 `{0F629E50-1545-46F5-B907-DB19E7369808}`。SYSTEM 和管理员有写权限，交互用户只有读权限；设备句柄独占。

托盘的 `sco_driver_diagnostics` 只枚举该私有接口，并只执行能力、状态两个查询。它不读取微软 HFP bypass 接口，不绑定手机，不录音、不播放、不启动 Realtime。`driver_interface_not_present` 表示当前没有可查询的私有设备接口，不能单凭这个结果判断驱动包是否已在 Driver Store 中。

## 构建与检查

在仓库根目录运行：

```powershell
pwsh -NoProfile -File .\tools\Build-ScoDriver.ps1 -Restore
pwsh -NoProfile -File .\tools\Verify-ScoDriverContract.ps1
```

恢复脚本把固定版本 `10.0.28000.2526` 的 SDK/WDK 放在 `output/private/phone-mcp/wdk-cache`，不会把工具链安装到系统。构建需要已有的 Visual C++ x64 工具；输出在 `output/private/phone-mcp/sco-driver-build`。

构建脚本运行 `/W4 /WX` 原生编译、内核链接、`InfVerif /w` 和 PE 检查，并生成 `build-result.json`。C 头中的布局断言及用户态测试检查 ABI 尺寸和 IOCTL；模拟通过不等于真实内核驱动已验证。

输出的 `DarkHoneySco.sys` **未签名**。构建脚本不会安装驱动、登记本地蓝牙服务、修改驱动权限或启动安全配置。编译、INF 校验、系统加载、硬件能力查询和双向通话音频验证是独立步骤。

## 实机验证的下一步

首先需要符合当前 Windows 驱动签名策略的驱动包和管理员安装环境，再按正式本地蓝牙服务枚举方式加载该私有设备。单独启动驱动服务不能代替蓝牙 PDO 枚举；普通 root 设备不能提供所需的蓝牙 profile interface。

不要在这台业务电脑上用关闭 Secure Boot 或内存完整性来代替签名。当前源码也不能因为成功加载就用于客户通话；必须先取得真实 SCO 能力、完成音频收发后端并在用户确认的测试电话中验证同一通话的双向 PCM。

Windows 的 HFP bypass 接口提供连接、描述符和流控制，公开合同没有用户态 PCM 读写。它存在不等于已找到可供 Realtime 使用的双向音轨。


## Draft incoming-channel qualification experiment

The ordinary build remains capability-only. To compile the opt-in experiment
on an isolated, recoverable development system:

    pwsh -NoProfile -File .\tools\Build-ScoDriver.ps1 -ExperimentalScoChannel

This draft implements the existing REGISTER_SERVER IOCTL and a new
POLL_CHANNEL IOCTL (0x807), with no PCM or Realtime changes. It has not been
WDK-compiled, signed, installed or hardware-tested in this repository.
Review kernel lifetime, PnP/power and cancellation paths before loading.

Sequence: query radio capabilities, bind an explicit paired device and opaque
test call ID, register for incoming SCO/eSCO before HFP negotiation, receive
one selected-peer indication, respond at PASSIVE_LEVEL, query negotiated
channel parameters, unregister the one-shot server, close the owned channel
on stop/file cleanup. POLL_CHANNEL uses the V1 bound request and returns a
56-byte DHSCO_CHANNEL_REPORT. Stage 4 means an encrypted CVSD channel was
reported with the requested host voice settings; it does NOT establish
valid PCM in either direction. Report stage, operation NTSTATUS, submission
NTSTATUS, BRB status, Bluetooth status and negotiated settings separately.
If no BRB was issued for a stage, BluetoothStatus is MAXULONG.

STATUS_CONFLICTING_ADDRESSES (0xC0000018) at registration may indicate that
the Windows stack already owns a server for the selected phone. Do not
unregister another driver's handle or automatically stop Windows services.
Ambiguous failures quarantine the driver instance and preserve callback
references until cleanup can be confirmed. This draft requires further
review of failed/unavailable unregister, surprise removal, duplicate
indications, timeouts and reconnect behavior. No automatic installation,
boot policy changes, or security weakening.

READ_AUDIO and WRITE_AUDIO deliberately remain unsupported. The next
increment must support concurrent asynchronous BRB_SCO_TRANSFER requests
(at least two receive requests and one transmit request), bounded buffers,
lifetime-safe completion/cancellation, and independently demonstrate
remote-party PCM in both directions. Negotiate CVSD before opening audio;
eSCO does not imply mSBC. Adapt to 24 kHz only at the existing IPhoneCallAudio
boundary and retain verified-duplex gating. Do not use for critical calls.

References:
- https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_sco_register_server
- https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_sco_open_channel
- https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_sco_get_channel_info
- https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_sco_unregister_server
- https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/bthddi/ns-bthddi-_brb_sco_transfer


### Standalone qualification client

From the x64 Native Tools Command Prompt for Visual Studio, at the repository root:

    cl /nologo /EHsc /std:c++17 /W4 tools\sco-channel-probe.cpp /Fe:sco-channel-probe.exe /link Setupapi.lib Bthprops.lib Advapi32.lib Ole32.lib

The probe is separate from the tray and Realtime. Its provisioning operation
uses BluetoothSetLocalServiceInfo for only the private local service after
enabling SeLoadDriverPrivilege, with one radio required. It does not install
a driver. After separately staging an appropriately signed experimental
driver package, from an elevated prompt:

    sco-channel-probe.exe --provision
    sco-channel-probe.exe --query
    sco-channel-probe.exe --listen AABBCCDDEEFF

The read-only query can run without elevation under the existing ACL. Use
the actual paired phone's address privately, never in a bug report. While
the listener is armed, establish direct HFP control and manually make or
answer an authorized test call; select the PC in the phone's audio chooser.
The listener accepts one channel and reports negotiation, then closes it.
There is no PCM read/write, local microphone, network upload, automated
dialing, or service takeover. The 120-second user-mode wait can exceed its
deadline if a lower-stack operation is pending; cancellation drains the
request before releasing buffers. If cleanup fails, recover the isolated
test system rather than repeatedly reopening. End the test call manually.
After the test, use the explicit --disable operation for the private service
and remove only the test driver package if appropriate.

The client and experimental driver still need Windows compilation and
hardware validation; the existing fake diagnostic tests do not prove audio.
