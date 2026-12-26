# 分流组件与网络权限

[返回启动器说明](../README.md) · [故障排查与回滚](troubleshooting.md)

启动器使用 Windows 当前启用的本机代理。它不会修改系统代理、全局 DNS、路由表或 Clash 配置，也不会安装证书。**启用分流仍需管理员确认。** ProxyBridge 会加载 [WinDivert 网络驱动](https://reqrypt.org/windivert-doc.html)。该驱动有能力处理系统流量，规则按进程名筛选，不能提供进程级安全隔离。只需要查看状态时，使用 `--inspect` 即可。

## 替代分流方案评估

结合对 ChatGPT / OpenAI.Codex Windows 桌面安装包的只读检查，已评估以下常见替代方案：

| 方案 | 可行性与结论 |
| --- | --- |
| **环境变量（`HTTPS_PROXY` / `ALL_PROXY`）** | `FoundationNetworking.dll` 与 `SkydiveRTC.dll` 内含代理字符串，但官方由 ChatGPT 通过 Windows AppX 激活入口拉起 `Skydive.exe`，无法从外部在不改动宿主环境的前提下稳定注入，且 WebRTC UDP 媒体流不受 HTTP 代理环境变量覆盖。 |
| **DLL 注入 / API Hook / 篡改官方包** | 违反安全边界，破坏 OpenAI 数字签名且会在 Microsoft Store 更新时失效，**明确排除**。 |
| **Clash 全局 TUN 模式** | 会接管整机全部流量，影响 GPT、Codex 及其他应用，不符合“仅限 Skydive”的需求，**明确排除**。 |
| **Proxifier 等商业软件** | 需付费或受试用期限制，不符合零商业依赖要求，**明确排除**。 |
| **WinDivert + ProxyBridge 4.4.0 便携版 + 本地 SNI/语音中继（当前）** | 免费开源、免安装常驻服务、规则限定于 `Skydive.exe` 指定端口，经本机代理精准转发。代价是仍需 UAC 提权及内核驱动，底层数据包过滤在退出后通过 `sc.exe stop WinDivert` 卸载。 |

结论：在不修改官方程序、不开全局 TUN、不使用付费软件的前提下，当前“限定进程便携分流 + 本机异步中继”仍是可验证的最小侵入方案；3.6.0 已将中继全面升级为异步 I/O 并补齐半关闭排空与连接回收，降低网络层引发卡死的概率。

## 准备条件

1. 使用 Windows x64 和 Clash Verge。系统代理应指向本机 `127.0.0.1` 或 `localhost` 的监听端口，监听进程名为 `verge-mihomo` 或 `verge-mihomo-alpha`。为同时支持 HTTP CONNECT 和 SOCKS5，请使用已有的混合端口。启动器不会替你开启代理或 TUN。
2. 将构建出的 `SkydiveLauncher.exe` 放在可信且其他普通用户不可改写的目录。紧邻它新建 `Network` 子目录。不要从陌生网盘获取驱动，也不要混用多个版本。
3. 从下方上游发布页取得对应的 64 位文件并保留适用的许可说明。启动器不负责下载和安装。只需以下四个文件：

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

另允许 `ProxyBridge-LICENSE.txt`、`WinDivert-LICENSE.txt` 及启动器自动生成的 `Skydive.pbprofile`。不要添加其他子目录、链接或可执行文件。

## 启动前核对

```powershell
Get-ChildItem -LiteralPath .\Network -File | Get-FileHash -Algorithm SHA256
.\SkydiveLauncher.exe --verify | Out-Host
```

3.6.0 的 `--verify` 除校验四个文件 SHA-256 与上游监听外，还会向本机回环代理发送一次纯本地 SOCKS5 `UDP ASSOCIATE` 握手（不发任何外网包，立刻关闭），报告 Clash 混合端口是否宣告支持 UDP 转发。

[Route.cs](../src/Route.cs) 内置 SHA-256：

| 文件 | SHA-256 |
| --- | --- |
| `ProxyBridge_CLI.exe` | `6D0DAED1D0B2FE733BDFA21DDDAEAB74DD01ADA5233B24B13CCD41F4EC761970` |
| `ProxyBridgeCore.dll` | `0E94DD60C1EAB81F37C8F571E31B7D410DE0187B5D053B78844C17E0BB68F2E3` |
| `WinDivert.dll` | `C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2` |
| `WinDivert64.sys` | `8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2` |

## 哪些连接会走分流

规则只为名为 `Skydive.exe` 的进程配置，排除回环目标。本机需留出 TCP `27153`、`34010` 及 UDP `34011` 端口。

| 目标端口 | 处理方式 |
| --- | --- |
| TCP 443 | 转给本机异步中继，再通过 Clash 的 HTTP CONNECT 转发。普通 TLS 请求需匹配许可域名，语音备用通道需匹配公开地址清单 |
| TCP 3478、5349 | 转给本机 Clash 的 SOCKS5 端口 |
| UDP 443、3478、5349、19302–19309 | 转给本机 Clash 的 SOCKS5 端口，转发效果取决于上游节点与代理模式 |

### 3.6.0 异步中继与半关闭行为

- **全链路追踪与异步 I/O**：中继改为 `Task` + `CancellationToken` 全异步管线，同时追踪客户端与上游两端 Socket。采用原子槽位计数（默认上限 `128`），消除 `SemaphoreSlim` 释放竞态与 `async void` 漏错。
- **双向 TCP 半关闭（Half-Close）**：任意一端发送 `FIN`（读返回 `0`）时，中继向对端发送 `Shutdown(SocketShutdown.Send)` 并启动有界排空窗口（客户端发起的半关闭最长等待 `10` 秒以确保延迟响应完整送回；服务端发起的半关闭最长等待 `0.5` 秒并立即移出活跃语音列表，避免已断开隧道滞留）。若对端异常挂起则超时回收。
- **TCP Keep-Alive**：隧道建立后清除短读超时（避免静音期间误断开），并启用系统级 TCP Keep-Alive（空闲 20s，间隔 5s）。
- **源校验缓存**：`Route.SessionForSource` 对 `Bridge.Inspect()` 增加 350ms 短缓存并对 `ProxyBridge_CLI.exe` 路径做一次验证后复用，避免突发连接风暴频繁枚举进程表。
- **崩溃与会话结束兜底**：`SessionEnding`、`UnhandledException` 与 `Dispose` 均触发幂等的 `EmergencyStopRoute()`，立即关闭本机中继与分流子进程。

## 退出与清理

- 优先通过 Skydive 界面退出，或使用面板 **「关闭 Skydive…」**（先释放语音 TCP 再发 `WM_CLOSE`）。
- 退出启动器时如检测到匹配的临时 WinDivert 服务项，会询问是否一并执行 `sc.exe stop WinDivert` 停止驱动。
- ProxyBridge 在管理员权限下可能添加指向自身的防火墙入站允许规则；启动器不会自动修改或删除防火墙规则。
