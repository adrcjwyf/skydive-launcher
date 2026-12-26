using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace SkyLaunch {
 internal interface IRouteEngine : IDisposable {
  bool Running { get; }
  bool Alive { get; }
  int Pid { get; }
  int Upstream { get; }
  Relay Gate { get; }
  Task StartAsync(int existing, CheckedStart check, CancellationToken ct);
  bool Stop();
 }

 internal sealed class Route : IRouteEngine {
  internal const int Port = 27153;
  internal static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Network");
  internal static readonly string Cli = Path.Combine(Root, "ProxyBridge_CLI.exe");
  internal static readonly string Profile = Path.Combine(Root, "Skydive.pbprofile");

  static readonly Dictionary<string, string> known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
   { "ProxyBridge_CLI.exe", "6D0DAED1D0B2FE733BDFA21DDDAEAB74DD01ADA5233B24B13CCD41F4EC761970" },
   { "ProxyBridgeCore.dll", "0E94DD60C1EAB81F37C8F571E31B7D410DE0187B5D053B78844C17E0BB68F2E3" },
   { "WinDivert.dll", "C1E060EE19444A259B2162F8AF0F3FE8C4428A1C6F694DCE20DE194AC8D7D9A2" },
   { "WinDivert64.sys", "8DA085332782708D8767BCACE5327A6EC7283C17CFB85E40B03CD2323A90DDC2" }
  };

  internal static string ProfileText(int port) {
   if (port <= 0 || port > 65535 || port == Port || port == 34010 || port == 34011) {
    throw new IOException("本机代理端口冲突。");
   }
   string proxy = "{\"Id\":#,\"Type\":\"SOCKS5\",\"Host\":\"127.0.0.1\",\"Port\":\"@\",\"SendDomainToProxy\":true}";
   string rule = "{\"ProcessName\":\"Skydive.exe\",\"TargetHosts\":\"*\",\"TargetPorts\":\"@\",\"Protocol\":\"%\",\"Action\":\"PROXY\",\"ProxyConfigId\":#,\"IsEnabled\":true,\"LocalhostViaProxy\":false}";
   return "{\"Version\":\"1.0\",\"IsTrafficLoggingEnabled\":false,\"LocalhostViaProxy\":false,\"DefaultProxyConfigId\":1,\"ProxyConfigs\":[" +
     proxy.Replace("#", "1").Replace("@", Port.ToString()).Replace("true", "false") + "," +
     proxy.Replace("#", "2").Replace("@", port.ToString()) +
     "],\"ProxyRules\":[" +
     rule.Replace("#", "1").Replace("@", "443").Replace("%", "TCP") + "," +
     rule.Replace("#", "2").Replace("@", "443;3478;5349;19302-19309").Replace("%", "UDP") + "," +
     rule.Replace("#", "2").Replace("@", "3478;5349").Replace("%", "TCP") + "]}";
  }

  internal static void Verify() {
   if (!Directory.Exists(Root)) throw new IOException("缺少分流组件，未请求权限。");
   if ((new DirectoryInfo(Root).Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("分流目录异常，已暂停。");
   foreach (string f in Directory.GetFileSystemEntries(Root)) {
    var name = Path.GetFileName(f);
    if ((File.GetAttributes(f) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
        (!known.ContainsKey(name) && name != "Skydive.pbprofile" && name != "ProxyBridge-LICENSE.txt" && name != "WinDivert-LICENSE.txt")) {
     throw new IOException("分流目录内有其他文件，未请求权限。");
    }
   }
   foreach (var k in known) {
    using (var sha = SHA256.Create())
    using (var file = File.OpenRead(Path.Combine(Root, k.Key))) {
     if (BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") != k.Value) {
      throw new IOException("分流组件校验失败，未请求权限。");
     }
    }
   }
  }

  readonly Action<string> log;
  readonly List<FileStream> opened = new List<FileStream>();
  readonly object cacheGate = new object();
  Bridge.Snapshot cachedSnapshot;
  long cachedSnapshotAt;
  long lastRejectLogAt;
  int cachedPid;
  int verifiedCliPid;

  internal Process owner;
  internal Relay gate;
  internal int upstream;
  internal bool running;

  public bool Running { get { return running; } }
  public int Pid { get { return cachedPid; } }
  public int Upstream { get { return upstream; } }
  public Relay Gate { get { return gate; } }

  public bool Alive {
   get {
    try { return owner != null && !owner.HasExited; }
    catch { return false; }
   }
  }

  internal Route(Action<string> logger) {
   log = logger;
  }

  void SafeLog(string message) {
   if (log == null) return;
   try { log(message); } catch { }
  }

  void LogRejectionThrottled(string reason) {
   long now = Stopwatch.GetTimestamp();
   long prev = Interlocked.Read(ref lastRejectLogAt);
   if (prev == 0 || (now - prev) >= Stopwatch.Frequency * 2) {
    Interlocked.Exchange(ref lastRejectLogAt, now);
    SafeLog("relay rejected source: " + reason);
   }
  }

  Bridge.Snapshot GetCachedSnapshot(bool forceFresh) {
   long now = Stopwatch.GetTimestamp();
   lock (cacheGate) {
    if (!forceFresh && cachedSnapshot != null && (now - cachedSnapshotAt) * 1000 / Stopwatch.Frequency < 350) {
     return cachedSnapshot;
    }
   }
   var fresh = Bridge.Inspect();
   lock (cacheGate) {
    cachedSnapshot = fresh;
    cachedSnapshotAt = now;
   }
   return fresh;
  }

  int SessionForSource(int id) {
   int pid = Pid;
   if (id <= 0 || id != pid || !Alive) {
    LogRejectionThrottled("pid mismatch or route exited");
    return 0;
   }
   if (verifiedCliPid != id) {
    if (!String.Equals(Support.Image(id), Cli, StringComparison.OrdinalIgnoreCase)) {
     LogRejectionThrottled("image verification failed");
     return 0;
    }
    verifiedCliPid = id;
   }
   var s = GetCachedSnapshot(false);
   if (s.Known && s.Sky.Count == 1) return s.Sky[0];
   s = GetCachedSnapshot(true);
   if (s.Known && s.Sky.Count == 1) return s.Sky[0];
   LogRejectionThrottled(s.Known ? "active skydive count=" + s.Sky.Count : "snapshot unknown");
   return 0;
  }

  void ReleaseLocalResources() {
   if (gate != null) {
    try { gate.Dispose(); } catch { }
    gate = null;
   }
   for (int i = 0; i < opened.Count; i++) {
    try { opened[i].Dispose(); } catch { }
   }
   opened.Clear();
  }

  internal void Prepare() {
   Verify();
   if (DriverCleanup.Query() == DriverCleanup.Kind.Other) {
    throw new IOException("检测到其他来源的 WinDivert 驱动。为避免冲突，未启动专用分流。");
   }
   if (Support.OtherRoute("ProxyBridge") || Support.OtherRoute("ProxyBridge_CLI") || Support.OtherRoute("Proxifier")) {
    throw new IOException("已有其他分流实例，保留其现有设置。");
   }
   upstream = Support.Target();
   if (Sockets.Read().Any(x => x.state == 2 && (x.port == 34010 || x.port == Port))) {
    throw new IOException("本机分流端口已占用。");
   }
   if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Any(x => x.Port == 34011)) {
    throw new IOException("本机 UDP 转发端口已占用。");
   }
   var profile = ProfileText(upstream);
   if (!File.Exists(Profile) || File.ReadAllText(Profile) != profile) {
    File.WriteAllText(Profile, profile, new UTF8Encoding(false));
   }
   try {
    foreach (var key in known.Keys) {
     opened.Add(new FileStream(Path.Combine(Root, key), FileMode.Open, FileAccess.Read, FileShare.Read));
    }
    opened.Add(new FileStream(Profile, FileMode.Open, FileAccess.Read, FileShare.Read));
    Verify();
    if (File.ReadAllText(Profile) != profile) throw new IOException("分流规则校验失败。");
    gate = new Relay(Port, upstream, SessionForSource, log);
    SafeLog("verified local components and Skydive-only policy; listener " + Port + " -> " + upstream);
   } catch {
    ReleaseLocalResources();
    throw;
   }
  }

  internal Task Start(int existing, CheckedStart check = null) {
   return StartAsync(existing, check, CancellationToken.None);
  }

  public async Task StartAsync(int existing, CheckedStart check, CancellationToken ct) {
   try {
    ct.ThrowIfCancellationRequested();
    if (!Bridge.Inspect().CanPrepare(existing, check)) throw new IOException("当前会话已变化，分流未启动。");
    Prepare();
    ct.ThrowIfCancellationRequested();
    if (!Bridge.Inspect().CanPrepare(existing, check)) throw new IOException("当前会话已变化，未切换。");
    var info = new ProcessStartInfo(Cli, "--profile \"" + Profile + "\" --verbose 0") {
     WorkingDirectory = Root,
     UseShellExecute = true,
     Verb = "runas",
     WindowStyle = ProcessWindowStyle.Hidden
    };
    owner = Process.Start(info);
    if (owner == null) throw new IOException("分流程序没有成功启动。");
    cachedPid = owner.Id;
    SafeLog("standalone network process started pid=" + cachedPid);
    for (int i = 0; i < 70; i++) {
     ct.ThrowIfCancellationRequested();
     await Task.Delay(160, ct).ConfigureAwait(false);
     if (!Alive) throw new IOException("分流程序已退出。请检查系统的驱动兼容性提示。");
     if (i >= 5 && Sockets.Read().Any(x => x.pid == cachedPid && x.state == 2 && x.port == 34010)) {
      if (!String.Equals(Support.Image(cachedPid), Cli, StringComparison.OrdinalIgnoreCase)) {
       throw new IOException("无法核实分流组件，已暂停。");
      }
      verifiedCliPid = cachedPid;
      if (existing != 0 && !Bridge.Inspect().CanPrepare(existing)) {
       throw new IOException("原有 Skydive 会话已结束，将关闭本次分流。");
      }
      running = true;
      SafeLog("network engine ready pid=" + cachedPid);
      return;
     }
    }
    throw new IOException("分流组件没有及时就绪。请退出后重试。");
   } catch {
    Stop();
    throw;
   }
  }

  [DllImport("kernel32.dll")] static extern bool AttachConsole(uint id);
  [DllImport("kernel32.dll")] static extern uint GetConsoleProcessList([Out] uint[] list, uint length);
  [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(IntPtr callback, bool ignore);
  [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint kind, uint group);
  [DllImport("kernel32.dll")] static extern bool FreeConsole();

  // Request the documented console shutdown only for our own isolated CLI.
  bool TryClose() {
   if (!Alive) return true;
   int pid = cachedPid;
   if (!String.Equals(Support.Image(pid), Cli, StringComparison.OrdinalIgnoreCase)) return false;
   int me = Process.GetCurrentProcess().Id;
   if (AttachConsole((uint)pid)) {
    bool handlerIgnored = false;
    try {
     uint[] ids = new uint[8];
     var n = GetConsoleProcessList(ids, (uint)ids.Length);
     if (n == 2 && ids.Contains((uint)me) && ids.Contains((uint)pid)) {
      handlerIgnored = SetConsoleCtrlHandler(IntPtr.Zero, true);
      if (handlerIgnored && GenerateConsoleCtrlEvent(0, 0)) {
       owner.WaitForExit(3800);
      }
     }
    } catch (Exception ex) {
     SafeLog("route console close " + ex.GetType().Name);
    } finally {
     if (handlerIgnored) {
      try { SetConsoleCtrlHandler(IntPtr.Zero, false); } catch { }
     }
     try { FreeConsole(); } catch { }
    }
   } else {
    int err = Marshal.GetLastWin32Error();
    SafeLog("AttachConsole failed code=" + err);
   }
   if (Alive && String.Equals(Support.Image(pid), Cli, StringComparison.OrdinalIgnoreCase)) {
    try {
     owner.Kill();
     owner.WaitForExit(1900);
    } catch (System.ComponentModel.Win32Exception wx) {
     SafeLog("route kill failed code=" + wx.NativeErrorCode);
    } catch (Exception ex) {
     SafeLog("route kill " + ex.GetType().Name);
    }
   }
   return !Alive;
  }

  public bool Stop() {
   running = false;
   bool stopped = TryClose();
   if (stopped) {
    if (owner != null) {
     try { owner.Dispose(); } catch { }
     owner = null;
    }
    verifiedCliPid = 0;
   }
   ReleaseLocalResources();
   if (stopped) SafeLog("network helper closed, port released");
   return stopped;
  }

  public void Dispose() {
   Stop();
  }
 }
}
