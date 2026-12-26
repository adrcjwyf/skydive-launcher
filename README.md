# Skydive 启动器

Windows 11 x64 上的个人托盘工具，适用于已在 ChatGPT 桌面应用中获得 Skydive 入口的用户。它能识别现有会话、检查连接和麦克风状态，并通过已有的 Clash Verge 本机代理为 Skydive 建立分流。本项目与 OpenAI 无隶属关系。

**当前版本为 3.6.2**。仓库提供源码、离线测试、150 轮混合压测与说明。启动器不包含 ChatGPT、代理节点、预编译程序或网络驱动。

## 3.6.2 的改进（风险只作建议，不再硬性拦死）

- **旧进程/捕获不可用只做风险提醒**：检测到旧 `Skydive.exe` 未完全退出（含内核挂起）或主屏捕获返回 `0x887A0022` 时，不再强制要求重启 Windows 才能进入。启动器会实时核查旧进程数量、等待线程、麦克风占用、主屏捕获状态与 ChatGPT 状态并给出建议；用户仍可直接点击 **「继续启动 Skydive」** 进入（即使 ChatGPT 尚未打开，也会按流程提示打开并预热后继续）。
- **记忆已确认的旧进程集合**：同一组已确认且无麦克风占用的旧进程在后续启动时不再重复弹窗；只有出现新的异常退出进程或旧进程占用麦克风时才会再次提示。
- **保留纯复查入口**：旧进程存在时，次按钮切换为 **「复查占用」**，点击只刷新状态而不启动会话。

## 3.6.1 的新增防线

- **退出顺序护栏（「先正常关 Skydive，再退分流」）**：点击「退出启动器」时若检测到单个活动 Skydive 仍在运行，优先弹窗建议先释放语音连接并发送 `WM_CLOSE` 正常关窗，确认完全退出后再停分流；若 Skydive 未退出则自动取消退出启动器，减少产生内核残留死进程的风险。
- **区分正常收尾与内核态挂起**：旧进程持续退出超过 30 秒或经「复查占用」确认仍为非零退出码且含等待线程时，状态自动切换为「旧进程内核挂起」并明确说明任何用户态程序都无法强杀，提示择时重启 Windows 彻底释放。

## 3.6.0 的核心改进

- **状态机与并发控制（`LauncherState.cs`）**：将所有耗时检测、网络请求与进程操作移出 UI 线程，显式维护 `LauncherPhase` 状态机，通过单飞锁与可取消令牌防止双击或并发请求重复激活、叠加会话。
- **异步全链路中继与 TCP 半关闭（`Relay.cs`）**：彻底改为异步 I/O，按连接追踪客户端与上游 Socket，支持双向 TCP 半关闭（`FIN` 优雅排空 + 有界超时），启用 TCP Keep-Alive，并修复退出时语音连接滞留问题。
- **正常关窗优先（`SystemChecks.cs`）**：提供「关闭 Skydive…」流程，先释放该轮语音 TCP 通道，再发送 `WM_CLOSE` 等待正常退出；只有超时或无窗口并经二次确认后，才执行锁定句柄的 `TerminateProcess`。
- **句柄泄漏与资源回收修复**：修复 `Support.OtherRoute`、`DriverCleanup.InUse`、`Bridge.Activate` 回退分支中的 `Process` 句柄泄漏，修复 `Route.TryClose` 控制台处理器未恢复问题，以及 `SetupState` UTF-8 二进制 plist 解析与多文件一致性判定。
- **代理变更自动回收与自适应轮询**：托盘隐藏时停止轮询权限、首次引导与非必要音频/Socket 查询，轮询间隔自动放宽至 8 秒；空闲时检测到 Clash 端口变更或分流进程异常退出，会自动回收旧中继并给出准确提示。
- **线程安全脱敏日志（`Logger.cs`）**：串行写入与轮转 `%LOCALAPPDATA%\SkydiveLauncher\launcher.log`，自动过滤令牌、Cookie 和 URL 查询参数。
- **增强只读诊断**：`--inspect` 与 `--diagnose` 增加退出残留线程/退出码详情、首次引导路径来源、只读 DXGI 显卡/虚拟显示器清单及本机回环 SOCKS5 `UDP ASSOCIATE` 支持度探测。

## 旧窗口消失后，启动器如何判断并放行

Windows 接受结束请求后，仍可能在等待输入输出完成或取消。详见[微软的进程结束说明](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-terminateprocess)。即便 ChatGPT 换过进程，先前的 Skydive 也可能还占用设备。

1. 单击托盘纸飞机，查看「Skydive 主程序」和「录音会话」。如果没有活动会话但有旧进程退出中，**双击启动器会先给出风险评估与建议**；确认后可直接继续启动（若想仅刷新状态而不启动，点击面板上的 **「复查占用」**）。
2. 若提示旧进程仍在使用麦克风，建议先将耳机静音，核对 Windows 正在使用麦克风的应用；启动器仍只给建议、不强行拦死。它只读取 Windows 音频会话状态，不录音，不更改权限，也不会自动重启音频服务。
3. 若出现屏幕捕获错误，先结束自己不需要的录屏或共享。没有活动 Skydive 时，可在「主屏捕获」一行点 **「检测捕获…」**。确认后，独立进程只在主屏申请一次桌面复制接口并立即释放，不获取画面或光标，不打开 Skydive。
4. 旧进程未占用麦克风且未发现 `0x887A0022` 时，在面板点 **「继续启动 Skydive」** 可直接进入；同一组已确认过的旧进程后续也不再重复弹窗。

故障边界、原因排查与回滚步骤见 [docs/troubleshooting.md](docs/troubleshooting.md)。

## 构建与测试

准备好 64 位 Windows、.NET Framework 4.8（含 WPF），在仓库根目录执行以下命令（兼容 Windows PowerShell 5.1 与 PowerShell 7）：

```powershell
# Windows PowerShell 5.1
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1

# PowerShell 7
pwsh -NoProfile -File .\Build.ps1

# 只读检查当前系统状态
.\artifacts\SkydiveLauncher.exe --inspect | Out-Host
```

构建会依次运行四组纯本地离线测试：`BuildTools`（界面布局、设置解析、脱敏日志、策略逻辑）、`VoiceTest`（回环转发、分片 TLS 与 SNI 策略、半关闭排空、超时拒绝、并发突发）、`WindowTest`（隐藏测试窗口响应与超时恢复）以及 `StressTest`（19 个模拟场景 + 150 轮混合真实回环中继启停压测），全部通过后生成 `artifacts\SkydiveLauncher.exe`。

测试不会打开 ChatGPT 或 Skydive、不会启用麦克风或屏幕捕获、不会运行分流组件或请求管理员权限。

## 启动和退出

**通过启动器新开 Skydive 需要先[准备分流组件](docs/network.md)。**

| 操作或状态 | 启动器的行为 |
| --- | --- |
| 双击启动器，ChatGPT 尚未运行 | 先询问是否打开 ChatGPT，等主程序就绪后继续 |
| ChatGPT 正在运行，且没有待退出的 Skydive | 保留当前主程序，检查分流后请求 Windows 打开 Skydive |
| 已有一个活动的 Skydive | 优先返回现有窗口。符合条件时可手动点「启用分流」，只影响后续新连接 |
| 多个活动会话或身份无法确认 | 暂停新开和关闭操作，避免误伤其他会话 |
| 点击右上角 × 或「收起到托盘」 | 隐藏面板，停止非必要后台轮询，单击托盘纸飞机重新打开 |
| 点击「关闭 Skydive…」 | 先释放本轮语音 TCP，再发送 `WM_CLOSE` 正常关窗；超时且经二次确认后才强制结束 |
| 点击「退出启动器」 | 尝试关闭本次分流并退出托盘，保留 ChatGPT 和 Skydive 窗口 |

## 其他命令

| 参数 | 用途 |
| --- | --- |
| `--tray-only` | 仅在托盘待机，不自动启动 Skydive |
| `--inspect` | 只读检查进程、残留线程/退出码、首次引导来源、桌面组件与 DXGI 显卡清单 |
| `--input-status` | 只读检查输入设备和活动录音会话（退出码 `3` = 旧进程占用，`2` = 查询不完整或超时） |
| `--verify` | 核对本地组件摘要、代理监听与本机回环 SOCKS5 `UDP ASSOCIATE` 支持度，不启动驱动 |
| `--diagnose` | 主动检测网站并汇总上述全部只读信息 |
| `--quit` | 通知正在运行的启动器实例安全退出 |

排查问题时请先看 [docs/network.md](docs/network.md) 和 [docs/troubleshooting.md](docs/troubleshooting.md)。本地日志位于 `%LOCALAPPDATA%\SkydiveLauncher`，已做脱敏处理，但仍可能含本机进程号与端口，请勿直接公开上传。
