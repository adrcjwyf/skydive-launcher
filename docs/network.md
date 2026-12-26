# 分流组件与网络权限

[返回启动器说明](../README.md)

启动器使用 Windows 当前启用的本机代理。它不会修改系统代理、全局 DNS、路由表或 Clash 配置，也不会安装证书。**启用分流仍需管理员确认。** ProxyBridge 会加载 [WinDivert 网络驱动](https://reqrypt.org/windivert-doc.html)。该驱动有能力处理系统流量，规则按进程名筛选，不能提供进程级安全隔离。只需要查看状态时，使用 `--inspect` 即可。

## 准备条件

1. 使用 Windows x64 和 Clash Verge。系统代理应指向本机 `127.0.0.1` 或 `localhost` 的监听端口，监听进程名为 `verge-mihomo`。为同时支持 HTTP CONNECT 和 SOCKS5，请使用已有的混合端口。启动器不会替你开启代理或 TUN。
2. 将构建出的 `SkydiveLauncher.exe` 放在可信且其他普通用户不可改写的目录。紧邻它新建 `Network` 子目录。不要从陌生网盘获取驱动，也不要混用多个版本。
3. 从下方上游发布页取得对应的 64 位文件并保留适用的许可说明。启动器不负责下载和安装。只需以下四个文件，不能直接把整个安装包解压到 `Network`。

| 上游 | 版本与文件 |
| --- | --- |
| [ProxyBridge Windows 4.4.0](https://github.com/InterceptSuite/ProxyBridge/releases/tag/v4.4.0_Windows) | 从 `ProxyBridge-Setup-4.4.0.exe` 发行包提取 `ProxyBridge_CLI.exe` 和 `ProxyBridgeCore.dll` |
| [WinDivert 2.2.2](https://github.com/basil00/WinDivert/releases/tag/v2.2.2) | 从 `WinDivert-2.2.2-A.zip` 的 x64 目录取得 `WinDivert.dll` 和 `WinDivert64.sys` |

```text
SkydiveLauncher.exe
Network/
  ProxyBridge_CLI.exe
  ProxyBridgeCore.dll
  WinDivert.dll
  WinDivert64.sys
```

另允许 `ProxyBridge-LICENSE.txt`、`WinDivert-LICENSE.txt` 及启动器自动生成的 `Skydive.pbprofile`。不要添加其他子目录、链接或可执行文件。分流准备过程会更新同名配置，请勿在此目录存放自己的配置。

## 启动前核对

在启动器所在目录运行以下只读检查。

```powershell
Get-ChildItem -LiteralPath .\Network -File | Get-FileHash -Algorithm SHA256
.\SkydiveLauncher.exe --verify | Out-Host
```

[Route.cs](../src/Route.cs) 内置的 SHA-256 如下。校验用于确认文件版本，不能保证上游软件没有缺陷。若摘要不匹配、UAC 发布者异常或系统阻止加载，请停止操作，保留系统原有安全设置。

| 文件 | SHA-256 |
| --- | --- |
| `ProxyBridge_CLI.exe` | `6D0DAED1D0B2FE733BDFA21DDDAEAB74DD01ADA5233B24B13CCD41F4EC761970` |
| `ProxyBridgeCore.dll` | `0E94DD60C1EAB81F37C8F571E31B7D410DE0187B5D053B78844C17E0BB68F2E3` |
| `WinDivert.dll` | `C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2` |
| `WinDivert64.sys` | `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` |

`--verify` 也会核对当前本机代理监听。启动时如发现其他来源的 WinDivert、正在运行的其他分流工具或端口冲突，程序会暂停。启动器本身以普通权限运行，分流需要对 `ProxyBridge_CLI.exe` 确认 UAC。此版本预期发布者为 Sourav Kalal。

## 哪些连接会走分流

规则只为名为 `Skydive.exe` 的进程配置，排除回环目标。没有给 ChatGPT、浏览器或其他进程添加代理规则。已建立的连接不会迁移。本机需留出 TCP 27153、34010 及 UDP 34011 端口。

| 目标端口 | 处理方式 |
| --- | --- |
| TCP 443 | 转给本机中继，再通过 Clash 的 HTTP CONNECT 转发。普通 TLS 请求需匹配许可域名，语音备用通道需匹配公开地址清单 |
| TCP 3478、5349 | 转给本机 Clash 的 SOCKS5 端口 |
| UDP 443、3478、5349、19302–19309 | 转给本机 Clash 的 SOCKS5 端口，转发效果取决于上游支持 |

[Relay.cs](../src/Relay.cs) 在回环接口监听，检查连接来源并从 TLS 初始握手读取服务器名。它不会解密会话内容。[VoiceRanges.txt](../src/VoiceRanges.txt) 来自 [OpenAI 语音地址清单](https://openai.com/chatgpt-voice.json) 的 2026-12-11 快照，包含 859 个唯一 IPv4 /32 地址。清单编译进程序，不会自动刷新。上游地址可能变化，详见 [OpenAI 网络建议](https://help.openai.com/en/articles/9247338-network-recommendations-for-chatgpt-errors-on-web-and-apps)。

## 语音连接与浮窗

面板只把当前中继接管、命中语音清单的 TCP 443 通道计入「语音 TCP」。显示的收发间隔从仍在线的通道分别取最近一次，两个时间可能来自不同通道。回包只表明传输发生过，不能证明语音已经识别。静音、UDP、未命中清单或在启用分流前就已建立的连接都可能没有可见回包。

「断开语音…」需要手动确认。启动器先记录这一轮的连接，再核对当前 Skydive 和本机中继。只关闭确认前已存在且仍属于这轮的语音 TCP 通道。确认期间新建的连接会保留。此操作不会关闭控制连接、重置网卡、重配蓝牙或禁用麦克风。重连由 Skydive 自身处理。若界面还能操作，可在应用内点 Retry 或麦克风。

程序在后台检查当前 Skydive 的可见窗口是否响应。每次对一个窗口线程最多等待约 300 毫秒，最多检查 4 个线程。收起面板后会停止轮询音频设备。设备查询慢时只保留一个待返回的请求。日志可能包含窗口超时和恢复、设备查询延迟、通道关闭时间、语音通道数量与最近收发间隔。间隔为 -1 表示未观察到对应方向的数据。日志不保存音频、消息内容或网络载荷。

## 会话退出后的清理

观察到刚才唯一的活动 Skydive 进入退出状态后，启动器会记下当时属于它的语音 TCP 连接。稍后再次核实进程号、创建时间和退出状态。如果没有其他活动会话，并且中继仍是原来的中继，才关闭之前记下的连接。期间新开的通道会保留。无法确定归属时跳过清理。

若同一个旧进程仍在退出，启动器会额外检查一次录音会话，必要时发出托盘提醒。此操作只读状态。不重启系统服务，不打开麦克风，不关闭其他应用。桌面捕获接口仅在用户选择检测时由独立进程申请，分流本身不会执行该检测。

## 退出与故障排查

- 优先在 Skydive 内正常结束会话，再从面板选择「退出启动器」。右上角 × 仅隐藏面板。
- 识别到匹配的临时驱动时，启动器会询问是否同时停止。选择「是」后，程序先退出本次分流，再核对服务路径、类型、状态及相关进程，符合条件才请求 Windows 的 `sc.exe` 停止驱动。选择「否」或拒绝 UAC 后，驱动可能继续驻留。详见 [DriverCleanup.cs](../src/DriverCleanup.cs)。
- ProxyBridge 可能添加指向自身的 Windows 防火墙入站规则，退出后仍可能保留。启动器不自动删除防火墙规则。如需检查，可在「高级安全 Windows Defender 防火墙」的入站规则中核对完整程序路径和网络配置文件。
- 如果无线网络和蓝牙同时掉线，先退出分流，记录时间并核对 Windows 系统日志中的 USB、蓝牙与 WLAN 事件。单凭掉线与启动时间接近，无法确定原因。
