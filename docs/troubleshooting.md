# Skydive 故障排查、技术边界与回滚说明

[返回启动器说明](../README.md) · [分流组件与权限](network.md)

本文区分三类问题来源：**启动器自身缺陷（已在 3.6.0 修复）**、**官方 Skydive / WindowsAppRuntime 内部缺陷**、以及 **Windows 系统 / 驱动 / 硬件环境因素**。

## 一、核心故障归因与边界

### P0：Skydive 退出后进程残留与 GPU / 编码会话未释放
- **常见现象**：浮窗关闭后，系统进程列表仍保留旧 `Skydive.exe`（无顶层窗口、非零退出码、`WaitForSingleObject` 超时、残留 1–2 个等待线程），部分进程仍持有 0 FPS 编码会话或未释放的本地 UDP 绑定端口。
- **责任边界**：属于 **官方 Skydive 内部进程退出与非托管资源释放缺陷 + Windows 异步终止机制**。普通权限外部启动器无法替官方进程强行释放其内核态图形/编码/音频句柄；反复调用 `TerminateProcess` 也无法加速释放。
- **3.6.0 改善**：改为 **先释放语音 TCP、再 `WM_CLOSE` 正常关窗**，减少异常强杀导致新残留的概率；`--inspect` 输出残留进程的退出码与线程数详情；存在未释放残留时默认暂停叠加启动，仅在用户手动检测通过后开放一次性试开。

### P0：屏幕控制失败（`Couldn't capture your screen` / `0x887A0022`）与鼠标消失
- **常见现象**：申请主屏 DXGI Desktop Duplication 返回 `0x887A0022`（`DXGI_ERROR_NOT_CURRENTLY_AVAILABLE`），或屏幕控制时指针暂时消失并在退出后恢复。
- **常见并存组件**：虚拟显示适配器驱动、GPU 录屏浮层（如即时重放/覆盖层）、远程桌面工具与系统内置桌面控制助手。注意：硬件编码会话（如 NVENC）与 DXGI 桌面复制名额属于不同资源，不能直接画等号；仅凭进程存在也不能断定唯一占用者。
- **责任边界**：属于 **Windows DXGI Desktop Duplication 并发名额限制 / 捕获接口状态 + 官方 Skydive 捕获实现问题**。
- **3.6.0 改善**：`DesktopCheck.ListAdapters()` 仅以只读方式枚举 DXGI 显卡与虚拟显示适配器（不调用 `DuplicateOutput`，不占用名额），帮助排查虚拟显示器或浮层竞争；不触碰鼠标主题与光标设置。
- **排查建议**：如持续报 `0x887A0022`，可按需手动暂时退出不需要的远程桌面/录屏工具或关闭覆盖层录屏，然后点「检测捕获…」复测一次（无需反复重启 ChatGPT）。

### P0：麦克风无法释放
- **常见现象**：语音卡顿或浮窗关闭后，Windows 仍将退出中的旧 `Skydive.exe` 列为活动录音会话；断开网络或切换蓝牙本身无法强制释放录音设备。
- **责任边界**：属于 **官方 Skydive / WASAPI 会话生命周期滞留**，外部启动器不能（也不应）自动重启 Windows Audio 服务或强行修改系统权限。
- **3.6.0 改善**：
  - 修复 `AudioCheck.cs` 在 0 个输入设备时误判 `complete = false` 的缺陷；
  - 新增隐私安全的默认输入设备短哈希变更检测，在耳机切换或掉线时记录状态变更与恢复事件；
  - 正常退出与异常退出过渡时立即调用 `ReleaseForPid` 清理中继语音 TCP，并在旧进程进入 `Exiting` 时延后复查录音占用并提示。

### P1：语音和浮窗卡死、`Slow connection`
- **旧版启动器缺陷（已在 3.6.0 修复）**：
  - 旧版中继使用同步 `Read` / `Write`、`ReadByte()` 逐字节读 HTTP 头、`async void` 未追踪任务、直接丢弃半关闭连接且未全量追踪非语音上游 `TcpClient`，可能导致连接滞留；
  - 缺少 TCP Keep-Alive，静音或网络抖动时状态不透明；
  - 多处 `Process` 查询未释放句柄，控制台 `Ctrl+C` 处理未在 `finally` 恢复。
- **3.6.0 改善**：全面重构为全异步 I/O + 双向非对称 TCP 半关闭排空 + TCP Keep-Alive + 原子槽位控制 + `Route` 缓存与异常自动回收；`--verify` 增加本机回环 SOCKS5 `UDP ASSOCIATE` 探测，方便排查代理端口是否宣告支持 UDP 转发（`Slow connection` 常与 WebRTC UDP 不可达、回落 TCP 有关）。

### P1：蓝牙与 Wi-Fi 同时掉线
- **排查要点**：若无线网卡与蓝牙共享同一个 USB 复合设备，应核查 Windows 系统日志中的 `Kernel-PnP`、`WLAN` 与 `BTHUSB` 事件（如控制器硬件错误、认证失败、驱动卸载等）。如果在未加载 WinDivert 之前或分流未运行期间也出现同类错误，则更可能是复合设备自身驱动、供电或 USB 接口稳定性问题；高负载语音与网络并发可能放大掉线频率。
- **建议**：启动器不改网卡、蓝牙或 USB 电源设置。复发时可先退出分流观察，并在方便断网时尝试更换主板直连 USB 口或核对厂商驱动。

### P1：重复首次引导
- **常见原因**：当 Windows 登录名与实际用户文件夹名不一致时，部分跨平台运行时（如 Foundation）可能按登录名寻找偏好设置路径，导致无法持久化首次引导完成标记。
- **3.6.0 改善**：`SetupState.ReadDetail()` 支持 UTF-8 二进制 plist 键名解码，区分多份记录「一致已保存」与「真实冲突」，并在面板悬停提示与 `--inspect` 中以脱敏方式报告记录来源（`LocalAppData` / `PackageCache` / `LoginMismatchFallback`）及 `loginDiffers` 状态。

## 二、测试与实际验证边界

- 离线测试套件（`BuildTools`、`VoiceTest`、`WindowTest`、`StressTest`）验证启动器自身代码、状态机、异步中继（含分片 TLS、SNI 策略拒绝、半关闭排空、并发突发）、超时/取消与 150 轮混合启停回收稳定性。
- 本机实机验收还需配合用户侧的真实语音通话、麦克风切换与主屏捕获测试；离线测试通过不能替代端到端真机体验。

## 三、回滚方案

1. **备份旧版**：更新正式安装版前，建议将原 `SkydiveLauncher.exe` 备份为独立文件（如 `SkydiveLauncher-backup.exe`）。需要回退时，右键托盘退出启动器并还原备份文件即可。
2. **源码回滚**：可通过 Git 标签回退到任意历史版本（例如 `git checkout v3.5.0`），重新运行 `Build.ps1` 构建。
