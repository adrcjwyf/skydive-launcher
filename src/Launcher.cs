using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Skydive 启动器")]
[assembly: AssemblyProduct("Skydive 启动器")]
[assembly: AssemblyDescription("个人版 Skydive 托盘启动与连接检查工具")]
[assembly: AssemblyVersion("3.6.2.0")]

namespace SkyLaunch {
 sealed class RealSystemAdapter : ISystemAdapter {
  public Bridge.Snapshot Inspect() { return Bridge.Inspect(); }
  public string ProxyVersion() { return Bridge.ProxyVersion(); }
  public int ResolveProxyPort() { return Support.Target(); }
  public Bridge.Result ProbeProxy(CancellationToken ct) { return Bridge.Probe(ct); }
  public string ReadAccess() { return Bridge.Access(); }
  public Inputs.Summary ReadInputs() { return Inputs.Read(); }
  public SetupState.Detail ReadSetup() { return SetupState.ReadDetail(); }
  public Sockets.Row[] ReadSockets() { return Sockets.Read().Concat(Sockets.Read(true)).ToArray(); }
  public WindowHealth.Sample CheckVisibleWindow(int pid) { return WindowHealth.CheckVisible(pid); }
  public string Activate(bool main) { return Bridge.Activate(main); }
  public bool ReturnToSession(int pid) { return Bridge.ReturnToSession(pid); }
  public Task<Bridge.GracefulCloseResult> CloseGracefullyAsync(int pid, int timeoutMs, CancellationToken ct) {
   return Bridge.CloseGracefullyAsync(pid, timeoutMs, ct);
  }
  public Task<string> StopSessionAsync(int pid, Action beforeClose, Func<bool> confirmGraceful, Func<bool> confirmForce, CancellationToken ct) {
   return Bridge.StopSessionAsync(pid, beforeClose, confirmGraceful, confirmForce, ct);
  }
  public DesktopCheck.Kind RunDisplayProbe(CancellationToken ct) { return DesktopCheck.RunIsolated(ct); }
  public DriverCleanup.Kind QueryDriver() { return DriverCleanup.Query(); }
  public string StopDriverAfterConsent() { return DriverCleanup.StopAfterConsent(); }
  public IRouteEngine CreateRoute(Action<string> logger) { return new Route(logger); }
  public long NowMs() { return Environment.TickCount & 0x7fffffff; }
  public DateTime UtcNow() { return DateTime.UtcNow; }
  public DateTime LocalNow() { return DateTime.Now; }
 }

 sealed class WpfUserPrompt : IUserPrompt {
  readonly Window owner;
  readonly Forms.NotifyIcon tray;

  internal WpfUserPrompt(Window win, Forms.NotifyIcon notify) {
   owner = win;
   tray = notify;
  }

  T InvokeOnUi<T>(Func<T> fn) {
   if (owner.Dispatcher.CheckAccess()) return fn();
   return owner.Dispatcher.Invoke(fn);
  }

  void InvokeOnUi(Action act) {
   if (owner.Dispatcher.CheckAccess()) act();
   else owner.Dispatcher.Invoke(act);
  }

  public bool ConfirmOpenChatGpt() {
   return InvokeOnUi(() => MessageBox.Show(
    "ChatGPT 还没有打开。现在正常打开 ChatGPT，等它就绪后再启动 Skydive 吗？",
    "Skydive 启动器", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK);
  }

  public bool ConfirmAttachRoute() {
   return InvokeOnUi(() => MessageBox.Show(owner,
    "保留你正在使用的 Skydive，仅为后续新连接启用本机分流。已经建立的连接不会切换。\n\n需要管理员确认。ProxyBridge 会加载 WinDivert 网络驱动，可能添加本程序的入站放行规则。若无线或蓝牙不稳定，可取消并继续使用现有窗口。\n\n是否继续？",
    "为当前 Skydive 启用分流", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
  }

  public bool ConfirmTestDisplay() {
   const string explanation = "只测试主屏的 Windows 桌面复制接口。独立检测程序会申请一次接口并立即释放，不获取画面，不操作鼠标，也不会打开 Skydive。\n\n检测会同时核对旧进程的录音会话。没有发现占用时，可以手动尝试启动一次。\n\n现在检测吗？";
   return InvokeOnUi(() => MessageBox.Show(owner, explanation, "检测主屏捕获接口",
    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
  }

  public bool ConfirmDisconnectVoice(int count) {
   string message = "仅断开当前 " + count + " 条语音 TCP 连接，正在进行的语音可能中断。不会退出 Skydive 或 GPT，也不会操作麦克风、UDP 或其他连接。\n\n请回到 Skydive 使用 Retry 或麦克风按钮重试。是否断开？";
   return InvokeOnUi(() => MessageBox.Show(owner, message, "断开本轮语音连接",
    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
  }

  public bool ConfirmGracefulClose(int pid) {
   return InvokeOnUi(() => MessageBox.Show(owner,
    "将先请求 Skydive（PID " + pid + "）正常关闭窗口并释放语音连接。ChatGPT 主窗口和启动器会保留。\n\n如果窗口没有响应，稍后会再次询问是否强制结束。确认关闭吗？",
    "关闭 Skydive", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
  }

  public bool ConfirmForceClose(int pid) {
   return InvokeOnUi(() => MessageBox.Show(owner,
    "Skydive（PID " + pid + "）未能正常关闭。是否改为强制结束？\n\n注意：强制结束可能丢失未保存内容，也可能让 Windows 暂时保留图形或麦克风资源。ChatGPT 会保留。",
    "强制结束 Skydive", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
  }

  public ShutdownChoice ConfirmShutdown(bool askDriver, bool activeSky) {
   return InvokeOnUi(() => {
    if (askDriver) {
     string note = activeSky ? "当前 Skydive 仍在运行。退出分流可能中断本次会话，ChatGPT 会保留。\n\n" : "";
     var decision = MessageBox.Show(note + "退出启动器时，要同时停止本次临时网络驱动吗？\n\n「是」关闭分流并请求 Windows 停止驱动。请确认 sc.exe 的发布者为 Microsoft Windows。\n「否」关闭分流，驱动可能保留到系统重启。\n「取消」继续使用。",
      "退出 Skydive 启动器", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, activeSky ? MessageBoxResult.Cancel : MessageBoxResult.Yes);
     if (decision == MessageBoxResult.Cancel) return ShutdownChoice.Cancel;
     return decision == MessageBoxResult.Yes ? ShutdownChoice.StopRouteAndDriver : ShutdownChoice.StopRouteOnly;
    }
    bool end = MessageBox.Show("退出会停止专用分流，可能中断 Skydive 当前会话。ChatGPT 和 Skydive 窗口将保留。确认退出吗？",
     "退出启动器", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    return end ? ShutdownChoice.StopRouteOnly : ShutdownChoice.Cancel;
   });
  }

  public CloseBeforeQuitChoice ConfirmCloseSkydiveBeforeQuit(int pid) {
   return InvokeOnUi(() => {
    var decision = MessageBox.Show(owner,
     "Skydive（PID " + pid + "）仍在运行。\n\n为避免在通话/控屏中途断开分流而产生残留死进程，建议先正常关闭 Skydive。\n\n「是」先释放语音连接并正常关闭 Skydive，完全退出后再停分流（推荐）。\n「否」保留 Skydive 窗口，仅退出分流和启动器。\n「取消」继续使用。",
     "退出前先关闭 Skydive", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
    if (decision == MessageBoxResult.Cancel) return CloseBeforeQuitChoice.Cancel;
    return decision == MessageBoxResult.Yes ? CloseBeforeQuitChoice.CloseSkydiveFirst : CloseBeforeQuitChoice.KeepSkydiveAndQuit;
   });
  }

  public bool ConfirmLaunchWithAdvice(ExitingAdvice advice) {
   var sb = new System.Text.StringBuilder();
   if (advice.ExitingCount > 0) {
    sb.Append("检测到 ").Append(advice.ExitingCount).Append(" 个旧 Skydive 进程尚未完成退出");
    if (advice.StuckCount > 0) {
     sb.Append("（其中 ").Append(advice.StuckCount).Append(" 个疑似卡在内核等待态");
     if (advice.LingeringThreads > 0) sb.Append("，合计 ").Append(advice.LingeringThreads).Append(" 个等待线程");
     sb.Append("）");
    }
    sb.Append("。\n");
   }
   if (advice.ExitingCount > 0) {
    if (advice.StaleMicCount == 0) {
     sb.Append("• 麦克风：已确认旧进程未占用麦克风。\n");
    } else if (advice.StaleMicCount > 0) {
     sb.Append("• 麦克风：仍有 ").Append(advice.StaleMicCount).Append(" 个旧进程被列为正在使用麦克风（建议先将耳机静音）。\n");
    } else {
     sb.Append("• 麦克风：暂未能确认旧进程是否占用麦克风。\n");
    }
   }
   if (advice.DisplayRecent && advice.DisplayKind == DesktopCheck.Kind.Busy) {
    sb.Append("• 屏幕捕获：上次检测主屏捕获暂不可用（0x887A0022），控屏可能报错，但语音/文字仍可用。\n");
   } else if (advice.DisplayRecent && advice.DisplayKind == DesktopCheck.Kind.Ready) {
    sb.Append("• 屏幕捕获：上次检测主屏捕获接口可用。\n");
   } else {
    sb.Append("• 屏幕捕获：如控屏报错，可先点「检测捕获…」核对接口。\n");
   }
   if (advice.GptClosed) {
    sb.Append("• ChatGPT：当前未打开，继续后将先询问是否打开 ChatGPT。\n");
   }
   sb.Append("\n建议方便时重启 Windows 清理残留，你现在仍可直接进入。\n是否继续启动 Skydive？");
   MessageBoxResult def = advice.StaleMicCount > 0 ? MessageBoxResult.No : MessageBoxResult.Yes;
   return InvokeOnUi(() => MessageBox.Show(owner, sb.ToString(),
    "旧进程风险提醒（仅作建议）", MessageBoxButton.YesNo,
    advice.StaleMicCount > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information, def) == MessageBoxResult.Yes);
  }

  public void ShowInfo(string title, string message) {
   InvokeOnUi(() => MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information));
  }

  public void ShowOptions() {
   InvokeOnUi(() => MessageBox.Show(owner,
    "保留当前 ChatGPT。它未打开时，启动器会先提示再打开它。\n\n分流规则只针对 Skydive 指定端口。ProxyBridge 使用 WinDivert 驱动，底层可处理其他应用的流量，并可能留下该程序的防火墙入站规则。授权时核对发布者 Sourav Kalal。不会开启 TUN 或更改系统代理。\n\n已有窗口可直接返回。启用分流只影响后续新连接，已有连接不会自动迁移。「主站有响应」只表示收到握手响应。\n\n结束使用时先在 Skydive 内退出（或点「关闭 Skydive…」优先正常关窗），再选「退出启动器」。选择「是」可请求 Windows 停止本次驱动。",
    "分流说明", MessageBoxButton.OK, MessageBoxImage.Information));
  }

  public void ShowBalloon(string title, string message, bool warning) {
   InvokeOnUi(() => {
    try { tray.ShowBalloonTip(8000, title, message, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info); }
    catch { }
   });
  }
 }

 internal sealed class Launcher : IDisposable {
  static readonly Brush GoodBrush = CreateFrozenBrush(12, 116, 93);
  static readonly Brush WarnBrush = CreateFrozenBrush(161, 77, 22);
  static readonly Brush MutedBrush = CreateFrozenBrush(69, 93, 116);
  static readonly Brush DotGoodBrush = CreateFrozenBrush(112, 243, 198);
  static readonly Brush DotWarnBrush = CreateFrozenBrush(255, 148, 111);
  static readonly Brush DotIdleBrush = CreateFrozenBrush(238, 209, 151);

  static Brush CreateFrozenBrush(byte r, byte g, byte b) {
   var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
   brush.Freeze();
   return brush;
  }

  static Brush SeverityBrush(Severity s) {
   return s == Severity.Good ? GoodBrush : (s == Severity.Warn ? WarnBrush : MutedBrush);
  }

  static Brush DotColor(DotKind d) {
   return d == DotKind.Good ? DotGoodBrush : (d == DotKind.Warn ? DotWarnBrush : DotIdleBrush);
  }

  readonly Application app;
  readonly Window win;
  readonly Forms.NotifyIcon tray;
  readonly Forms.ContextMenuStrip menu;
  readonly Forms.ToolStripItem voiceCommand, stopCommand;
  readonly DispatcherTimer timer;
  readonly System.Drawing.Icon mark;
  readonly Logger logger;
  readonly WpfUserPrompt userPrompt;
  readonly LauncherController controller;
  LauncherViewModel lastVm;
  volatile bool closingApp;
  static volatile bool shuttingDown;

  static string Key(string part) {
   return @"Local\SkyLaunch_3_" + WindowsIdentity.GetCurrent().User.Value + "_" + part;
  }

  TextBlock Txt(string n) { return (TextBlock)win.FindName(n); }
  Button Btn(string n) { return (Button)win.FindName(n); }
  Ellipse DotShape() { return (Ellipse)win.FindName("Dot"); }

  internal static Window MakeWindow() {
   using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml")) {
    return (Window)XamlReader.Load(s);
   }
  }

  void RunSafe(string name, Func<Task> action) {
   Task task;
   try {
    task = action();
   } catch (Exception ex) {
    logger.Write(name + " sync " + ex.GetType().Name);
    return;
   }
   if (task == null) return;
   task.ContinueWith(t => {
    if (t.Exception != null) {
     logger.Write(name + " async " + t.Exception.GetBaseException().GetType().Name);
    }
   }, TaskContinuationOptions.OnlyOnFaulted);
  }

  internal Launcher(Application a, bool idle = false) {
   app = a;
   logger = new Logger();
   win = MakeWindow();
   mark = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
   win.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(mark.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
   win.MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 28);
   win.MaxWidth = Math.Max(320, SystemParameters.WorkArea.Width - 28);

   menu = new Forms.ContextMenuStrip();
   menu.ShowImageMargin = false;
   tray = new Forms.NotifyIcon { Icon = mark, Text = "Skydive 启动器", ContextMenuStrip = menu };

   userPrompt = new WpfUserPrompt(win, tray);
   controller = new LauncherController(new RealSystemAdapter(), userPrompt, logger.Write);
   controller.ViewModelChanged += vm => {
    if (closingApp) return;
    if (win.Dispatcher.CheckAccess()) ApplyViewModel(vm);
    else win.Dispatcher.BeginInvoke(new Action(() => ApplyViewModel(vm)));
   };
   controller.RequestShowPanel += () => {
    if (closingApp) return;
    if (win.Dispatcher.CheckAccess()) Panel();
    else win.Dispatcher.BeginInvoke(new Action(Panel));
   };
   controller.RequestHidePanel += () => {
    if (closingApp) return;
    if (win.Dispatcher.CheckAccess()) HidePanel();
    else win.Dispatcher.BeginInvoke(new Action(HidePanel));
   };
   controller.RequestAppShutdown += () => {
    if (closingApp) return;
    closingApp = true;
    if (win.Dispatcher.CheckAccess()) { timer.Stop(); tray.Visible = false; app.Shutdown(); }
    else win.Dispatcher.BeginInvoke(new Action(() => { timer.Stop(); tray.Visible = false; app.Shutdown(); }));
   };

   win.Closing += (s, e) => {
    if (!closingApp && !controller.IsQuitting) {
     e.Cancel = true;
     HidePanel();
    }
   };
   win.StateChanged += (s, e) => {
    if (win.WindowState == WindowState.Minimized) HidePanel();
   };
   win.PreviewKeyDown += (s, e) => {
    if (e.Key == System.Windows.Input.Key.Escape) HidePanel();
   };
   win.IsVisibleChanged += (s, e) => {
    controller.SetPanelVisible(win.IsVisible);
   };

   Btn("Hide").Click += (s, e) => HidePanel();
   Btn("Retry").Click += (s, e) => RunSafe("retry", () => controller.SecondaryActionAsync());
   Btn("Folder").Click += (s, e) => RunSafe("quit", () => controller.ShutdownAsync(true));
   Btn("Stop").Click += (s, e) => RunSafe("stop", () => controller.StopSkydiveAsync());
   Btn("DropVoice").Click += (s, e) => RunSafe("voice", () => controller.DisconnectVoiceAsync());
   Btn("TestDisplay").Click += (s, e) => RunSafe("display", () => controller.TestDisplayAsync());
   Btn("Open").Click += (s, e) => RunSafe("open", () => controller.PrimaryActionAsync());
   Btn("Check").Click += (s, e) => RunSafe("check", () => controller.CheckProxyAsync());

   menu.Items.Add("打开 Skydive", null, (s, e) => Launch());
   menu.Items.Add("查看状态与检查连接", null, (s, e) => { Panel(); RunSafe("check", () => controller.CheckProxyAsync()); });
   menu.Items.Add("分流说明", null, (s, e) => { Panel(); userPrompt.ShowOptions(); });
   menu.Items.Add(new Forms.ToolStripSeparator());
   voiceCommand = menu.Items.Add("断开本轮语音 TCP…", null, (s, e) => { Panel(); RunSafe("voice", () => controller.DisconnectVoiceAsync()); });
   stopCommand = menu.Items.Add("关闭 Skydive…", null, (s, e) => { Panel(); RunSafe("stop", () => controller.StopSkydiveAsync()); });
   menu.Items.Add(new Forms.ToolStripSeparator());
   menu.Items.Add("退出启动器和分流…", null, (s, e) => RunSafe("quit", () => controller.ShutdownAsync(true)));

   tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) Panel(); };
   tray.BalloonTipClicked += (s, e) => Panel();
   tray.Visible = true;

   timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
   timer.Tick += (s, e) => {
    if (closingApp || controller.IsQuitting) return;
    int nextMs = controller.NextIntervalMs(win.IsVisible);
    if ((int)timer.Interval.TotalMilliseconds != nextMs) timer.Interval = TimeSpan.FromMilliseconds(nextMs);
    RunSafe("tick", () => controller.TickAsync(win.IsVisible));
   };
   timer.Start();

   logger.Write("tray ready 3.6.2" + (idle ? " (idle)" : ""));
   RunSafe("init", () => controller.RefreshAsync(win.IsVisible, !idle));
   if (!idle) RunSafe("check", () => controller.CheckProxyAsync());
  }

  void HidePanel() {
   win.Hide();
   controller.SetPanelVisible(false);
  }

  static void SetText(TextBlock block, string value, Severity sev, string tip, bool hasTip) {
   if (block.Text != value) block.Text = value;
   Brush brush = SeverityBrush(sev);
   if (!ReferenceEquals(block.Foreground, brush)) block.Foreground = brush;
   if (hasTip && !Object.Equals(block.ToolTip, tip)) block.ToolTip = tip;
  }

  static void SetButton(Button btn, string text, bool enabled, string tip, bool hasTip) {
   if (!Object.Equals(btn.Content, text)) btn.Content = text;
   if (btn.IsEnabled != enabled) btn.IsEnabled = enabled;
   if (hasTip && !Object.Equals(btn.ToolTip, tip)) btn.ToolTip = tip;
  }

  void ApplyViewModel(LauncherViewModel vm) {
   if (closingApp || vm == null) return;
   if (tray.Text != vm.TrayText) {
    string safeTray = vm.TrayText.Length > 63 ? vm.TrayText.Substring(0, 63) : vm.TrayText;
    tray.Text = safeTray;
   }
   voiceCommand.Enabled = vm.DropVoiceEnabled;
   stopCommand.Enabled = vm.StopEnabled;
   if (!win.IsVisible && lastVm != null) {
    lastVm = vm;
    return;
   }
   lastVm = vm;
   SetText(Txt("When"), vm.WhenText, Severity.Muted, null, false);
   if (Txt("Proxy").Text != vm.ProxyText) Txt("Proxy").Text = vm.ProxyText;
   SetText(Txt("Net"), vm.NetText, vm.NetSeverity, null, false);
   SetText(Txt("Gpt"), vm.GptText, vm.GptSeverity, null, false);
   SetText(Txt("Access"), vm.AccessText, vm.AccessSeverity, null, false);
   SetText(Txt("Engine"), vm.EngineText, vm.EngineSeverity, null, false);
   SetText(Txt("Flow"), vm.FlowText, vm.FlowSeverity, null, false);
   SetText(Txt("WindowReply"), vm.WindowReplyText, vm.WindowReplySeverity, null, false);
   SetText(Txt("Voice"), vm.VoiceText, vm.VoiceSeverity, vm.VoiceToolTip, true);
   SetText(Txt("Mic"), vm.MicText, vm.MicSeverity, null, false);
   SetText(Txt("SessionUse"), vm.SessionUseText, vm.SessionUseSeverity, null, false);
   SetText(Txt("DesktopStatus"), vm.DesktopStatusText, Severity.Muted, vm.DesktopStatusToolTip, true);
   SetText(Txt("DisplayResult"), vm.DisplayResultText, vm.DisplayResultSeverity, null, false);
   SetText(Txt("Setup"), vm.SetupText, vm.SetupSeverity, vm.SetupToolTip, true);
   if (Txt("State").Text != vm.StateText) Txt("State").Text = vm.StateText;
   if (Txt("Hint").Text != vm.HintText) Txt("Hint").Text = vm.HintText;
   if (Txt("Note").Text != vm.NoteText) Txt("Note").Text = vm.NoteText;
   Brush dotBrush = DotColor(vm.Dot);
   if (!ReferenceEquals(DotShape().Fill, dotBrush)) DotShape().Fill = dotBrush;
   SetButton(Btn("Open"), vm.OpenText, vm.OpenEnabled, vm.OpenToolTip, true);
   SetButton(Btn("Retry"), vm.RetryText, vm.RetryEnabled, vm.RetryToolTip, true);
   Btn("Check").IsEnabled = vm.CheckEnabled;
   Btn("DropVoice").IsEnabled = vm.DropVoiceEnabled;
   Btn("TestDisplay").IsEnabled = vm.TestDisplayEnabled;
   SetButton(Btn("Stop"), vm.StopText, vm.StopEnabled, null, false);
   Btn("Folder").IsEnabled = vm.QuitEnabled;
  }

  internal void Panel() {
   if (closingApp || controller.IsQuitting) return;
   win.WindowState = WindowState.Normal;
   win.Show();
   win.Activate();
   controller.SetPanelVisible(true);
   if (lastVm != null) ApplyViewModel(lastVm);
   RunSafe("panel-refresh", () => controller.RefreshAsync(true, false));
   if (!controller.HasCheckedNetwork) RunSafe("check", () => controller.CheckProxyAsync());
  }

  internal void Launch() {
   RunSafe("launch", () => controller.LaunchAsync());
  }

  internal void Quit() {
   RunSafe("quit-bg", () => controller.ShutdownAsync(false));
  }

  internal void EmergencyStop() {
   closingApp = true;
   controller.EmergencyStopRoute();
   logger.Flush();
  }

  public void Dispose() {
   closingApp = true;
   try { timer.Stop(); } catch { }
   try { controller.Dispose(); } catch { }
   try { tray.Visible = false; tray.Dispose(); } catch { }
   try { menu.Dispose(); } catch { }
   try { mark.Dispose(); } catch { }
   try { logger.Dispose(); } catch { }
  }

  static int Verify() {
   var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
   try {
    Route.Verify();
    int p = Support.Target();
    var udp = Support.ProbeSocks5UdpSupport(p);
    output.WriteLine("Component hashes matched. Port " + p + ".");
    output.WriteLine("Clash UDP ASSOCIATE=" + (udp.supported ? "supported" : "unsupported") + " (" + udp.message + ")");
    output.WriteLine(Route.ProfileText(p));
    return 0;
   } catch (Exception e) {
    output.WriteLine(e.GetBaseException().Message);
    return 2;
   }
  }

  static int Diagnose() {
   var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
   var s = Bridge.Inspect();
   var n = Bridge.Probe();
   var f = new Connections();
   int port = 0;
   string portErr = null;
   try { port = Support.Target(); } catch (Exception ex) { portErr = ex.GetBaseException().Message; }
   if (s.Sky.Count == 1) f.Sample(s.Sky[0], port);
   var setup = SetupState.ReadDetail();
   var adapters = DesktopCheck.ListAdapters();
   output.WriteLine("Microphone=" + Inputs.Read().Text);
   output.WriteLine("Skydive TCP=" + f.Text);
   output.WriteLine("ChatGPT=" + Bridge.Ids(s.Gpt) + " Skydive=" + Bridge.Ids(s.Sky) + " exiting=" + Bridge.Ids(s.Exiting));
   if (s.ExitingDetails.Count > 0) output.WriteLine("ExitingDetails=" + s.FormatExitingDetails());
   output.WriteLine("Setup=" + SetupState.Describe(setup.state) + " location=" + SetupState.DescribeLocation(setup.location) + " loginDiffers=" + setup.loginDiffers);
   output.WriteLine("Adapters=" + (adapters.Count == 0 ? "none" : String.Join("; ", adapters)));
   if (port > 0) {
    var udp = Support.ProbeSocks5UdpSupport(port);
    output.WriteLine("Clash UDP ASSOCIATE=" + (udp.supported ? "supported" : "unsupported") + " (" + udp.message + ")");
   } else if (portErr != null) {
    output.WriteLine("ClashPortError=" + portErr);
   }
   output.WriteLine(Bridge.Access() + " / " + n.Route + " / " + n.Message);
   return n.Good ? 0 : 2;
  }

  static int InspectOnly() {
   var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
   var s = Bridge.Inspect();
   var setup = SetupState.ReadDetail();
   var adapters = DesktopCheck.ListAdapters();
   output.WriteLine("ChatGPT=" + Bridge.Ids(s.Gpt) + " Skydive=" + Bridge.Ids(s.Sky) + " exiting=" + Bridge.Ids(s.Exiting) + " known=" + s.Known);
   if (s.ExitingDetails.Count > 0) output.WriteLine("ExitingDetails=" + s.FormatExitingDetails());
   output.WriteLine("Setup=" + SetupState.Describe(setup.state) + " location=" + SetupState.DescribeLocation(setup.location) + " loginDiffers=" + setup.loginDiffers);
   output.WriteLine(s.PauseLaunch ? "Pending Skydive resources. Recheck only, no activation or new route." : "No route / already routed: " + s.Decide(false) + " / " + s.Decide(true));
   output.WriteLine("Desktop=" + s.CompanionText);
   output.WriteLine("Adapters=" + (adapters.Count == 0 ? "none" : String.Join("; ", adapters)));
   return s.Known ? 0 : 2;
  }

  static int InspectInput() {
   var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };
   var query = Task.Run(() => Inputs.Read());
   if (!query.Wait(4000)) { output.WriteLine(Inputs.Delayed.Text); return 2; }
   var m = query.Result;
   var s = Bridge.Inspect();
   output.WriteLine("Input=" + m.Text);
   output.WriteLine("Sessions=" + (m.owners == null ? "暂时无法确认" : m.owners.Text(s)));
   if (m.owners == null || !s.Known || !m.owners.complete) return 2;
   return m.owners.Stale(s) > 0 ? 3 : 0;
  }

  [STAThread]
  static int Main(string[] args) {
   if (args.Contains(DesktopCheck.Argument)) return DesktopCheck.Worker();
   if (args.Contains("--verify") || args.Contains("--inspect") || args.Contains("--input-status") || args.Contains("--diagnose")) {
    Support.TryAttachParentConsole();
   }
   try {
    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
    if (args.Contains("--verify")) return Verify();
    if (args.Contains("--inspect")) return InspectOnly();
    if (args.Contains("--input-status")) return InspectInput();
    if (args.Contains("--diagnose")) return Diagnose();
    bool panel = args.Contains("--panel"), idle = args.Contains("--tray-only");
    bool first;
    using (var mutex = new Mutex(false, Key("Single"), out first)) {
     using (var open = new EventWaitHandle(false, EventResetMode.AutoReset, Key("Open")))
     using (var stop = new EventWaitHandle(false, EventResetMode.AutoReset, Key("Stop")))
     using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, Key("Show"))) {
      if (args.Contains("--quit")) {
       if (!first) stop.Set();
       return 0;
      }
      if (!first) {
       // Another copy may be from an earlier version. Never forward Start
       // across versions while stale processes still hold shared resources.
       if (!idle) {
        var state = Bridge.Inspect();
        (panel || !state.Known ? show : open).Set();
       }
       return 0;
      }
      var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
      using (var controller = new Launcher(app, idle)) {
       shuttingDown = false;
       app.SessionEnding += (s, e) => { shuttingDown = true; controller.EmergencyStop(); };
       AppDomain.CurrentDomain.UnhandledException += (s, e) => { shuttingDown = true; controller.EmergencyStop(); };
       app.DispatcherUnhandledException += (s, e) => {
        try { controller.EmergencyStop(); } catch { }
        shuttingDown = true;
       };
       TaskScheduler.UnobservedTaskException += (s, e) => { e.SetObserved(); };

       using (var doneOpen = new ManualResetEvent(false))
       using (var doneShow = new ManualResetEvent(false))
       using (var doneStop = new ManualResetEvent(false)) {
        var a = ThreadPool.RegisterWaitForSingleObject(open, (o, t) => { if (!shuttingDown) app.Dispatcher.BeginInvoke(new Action(controller.Launch)); }, null, -1, false);
        var b = ThreadPool.RegisterWaitForSingleObject(show, (o, t) => { if (!shuttingDown) app.Dispatcher.BeginInvoke(new Action(controller.Panel)); }, null, -1, false);
        var c = ThreadPool.RegisterWaitForSingleObject(stop, (o, t) => { if (!shuttingDown) app.Dispatcher.BeginInvoke(new Action(controller.Quit)); }, null, -1, false);
        app.Startup += (s, e) => {
         if (panel) controller.Panel();
         else if (!idle) controller.Launch();
        };
        try {
         return app.Run();
        } finally {
         shuttingDown = true;
         a.Unregister(doneOpen);
         b.Unregister(doneShow);
         c.Unregister(doneStop);
         doneOpen.WaitOne(1000);
         doneShow.WaitOne(1000);
         doneStop.WaitOne(1000);
        }
       }
      }
     }
    }
   } catch (Exception e) {
    MessageBox.Show("启动器无法运行。\n" + e.GetBaseException().Message, "Skydive 启动器", MessageBoxButton.OK, MessageBoxImage.Error);
    return 1;
   }
  }
 }
}
