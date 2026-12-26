using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using System.Linq;
using System.Text;
using System.Security.Principal;
using Microsoft.Win32;
using System.Collections.Generic;

namespace SkyLaunch {
 internal static class Bridge {
  internal const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
  internal const string AppId = Family + "!Skydive";
  const uint WmClose = 0x0010;

  internal enum GracefulCloseResult {
   ExitedCleanly,
   StillRunning,
   PendingExit,
   Changed,
   NoWindow,
   AccessDenied
  }

  internal struct ExitingInfo {
   internal int pid;
   internal uint exitCode;
   internal uint threads;
   internal long created;
  }

  [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")] class Manager { }
  [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IActivate {
   [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.LPWStr)] string args, uint options, out uint pid);
  }

  internal static string Activate(bool main = false) {
   string appId = main ? Family + "!App" : AppId;
   object manager = null;
   try {
    manager = new Manager();
    uint id;
    int hr = ((IActivate)manager).ActivateApplication(appId, "", 0, out id);
    if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    return "Windows activation " + id;
   } catch (COMException) {
    using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), @"shell:AppsFolder\" + appId) { UseShellExecute = false })) {
     return "Windows AppsFolder" + (p != null ? " " + p.Id : "");
    }
   } finally {
    if (manager != null) Marshal.ReleaseComObject(manager);
   }
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  static extern int GetPackageFamilyName(IntPtr h, ref uint len, StringBuilder buf);
  [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, uint flags, StringBuilder b, ref int length);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr h, uint exitCode);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out uint status);
  [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint time);
  [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long exited, out long kernel, out long user);
  [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
  [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
  [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)] static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
  [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct Entry {
   public uint size, cnt, pid;
   public UIntPtr heap;
   public uint module, threads, parent;
   public int pri;
   public uint flags;
   [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string exe;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32First(IntPtr snap, ref Entry e);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32Next(IntPtr snap, ref Entry e);
  [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(uint pid, out uint session);

  internal static readonly int Session = Process.GetCurrentProcess().SessionId;

  internal class Snapshot {
   internal readonly List<int> Gpt = new List<int>(), Sky = new List<int>(), Exiting = new List<int>();
   internal readonly List<ExitingInfo> ExitingDetails = new List<ExitingInfo>();
   internal readonly HashSet<string> DesktopTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
   readonly HashSet<string> unverified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

   internal void NoteDesktopTool(string group, bool verified, uint sessionId) {
    if (!verified) {
     if (!DesktopTools.Contains(group)) unverified.Add(group);
     return;
    }
    if (sessionId != Session) return;
    DesktopTools.Add(group);
    unverified.Remove(group);
   }

   internal static string DesktopTool(string process) {
    switch (process.ToLowerInvariant()) {
     case "nvidia overlay.exe": case "nvidia share.exe": return "NVIDIA 浮层";
     case "gameviewerserver.exe": return "GameViewer";
     case "rustdesk.exe": return "RustDesk";
     case "obs64.exe": case "obs32.exe": return "OBS";
     case "todesk.exe": return "ToDesk";
     case "sunshine.exe": return "Sunshine";
     case "gamebar.exe": case "gamebarftserver.exe": return "Xbox Game Bar";
     case "anydesk.exe": return "AnyDesk";
     default: return null;
    }
   }

   internal string CompanionText {
    get {
     if (!Known) return "暂时无法确认";
     return (Gpt.Count == 0 ? "GPT 未打开" : DesktopComponentSeen ? "控制助手已启动" : "未见控制助手") +
       (DesktopTools.Count == 0 ? "" : "  ·  同屏工具 " + DesktopTools.Count + " 类") +
       (unverified.Count == 0 ? "" : "  ·  " + unverified.Count + " 类未核实");
    }
   }

   internal string CompanionHint {
    get {
     return "按进程名识别，不会连接或操作这些程序。" +
      (DesktopTools.Count == 0 ? "" : "\n" + String.Join("、", DesktopTools.OrderBy(x => x)) + " 正在运行。") +
      (unverified.Count == 0 ? "" : "\n" + String.Join("、", unverified.OrderBy(x => x)) + " 的登录会话未核实。") +
      "\n看到进程不能证明屏幕捕获被占用。";
    }
   }

   internal long GptAgeMs = -1;
   internal long HostCreated;
   readonly Dictionary<int, long> births = new Dictionary<int, long>();
   internal long Birth(int pid) { long time; return births.TryGetValue(pid, out time) ? time : 0; }
   internal bool DesktopComponentSeen;
   internal bool Known = true;

   // A terminating process can still be enumerated while Windows drains I/O.
   // Do not classify by CPU time, age, thread count, parent loss, or window visibility.
   internal void RecordSky(int pid, bool official, bool haveStatus, uint status, long created = 0, uint threadCount = 0) {
    if (!official || !haveStatus) { Known = false; return; }
    births[pid] = created;
    if (status == 259) {
     Sky.Add(pid);
    } else {
     Exiting.Add(pid);
     ExitingDetails.Add(new ExitingInfo { pid = pid, exitCode = status, threads = threadCount, created = created });
    }
   }

   internal bool Single(int pid) { return Known && pid > 0 && Sky.Count == 1 && Sky[0] == pid; }
   internal bool RepeatedExit { get { return Known && Sky.Count == 0 && Exiting.Count > 1; } }

   // A different ChatGPT parent says nothing about retained GPU/audio handles.
   // An existing active session remains accessible. No new launch while exiting.
   internal bool PauseLaunch { get { return Known && Sky.Count == 0 && Exiting.Count > 0; } }

   internal StartStep Decide(bool routed) {
    return PauseLaunch ? StartStep.PendingExit : LaunchOrder.Decide(Known, Gpt.Count, Sky.Count, routed);
   }

   internal bool CanPrepare(int existing, CheckedStart check = null) {
    if (!Known || Gpt.Count != 1) return false;
    if (check != null) return existing == 0 && Sky.Count == 0 && check.Matches(this);
    return existing == 0 ? Sky.Count == 0 && !PauseLaunch : Single(existing);
   }

   internal string FormatExitingDetails() {
    if (ExitingDetails.Count == 0) return "";
    return String.Join("; ", ExitingDetails.Select(d => "PID=" + d.pid + " code=" + d.exitCode + " threads=" + d.threads));
   }
  }

  static bool Official(IntPtr h, string leaf) {
   if (h == IntPtr.Zero) return false;
   uint length = 256;
   var b = new StringBuilder((int)length);
   if (GetPackageFamilyName(h, ref length, b) != 0 || !Family.Equals(b.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
   int n = 4096;
   var path = new StringBuilder(n);
   return QueryFullProcessImageName(h, 0, path, ref n) && path.ToString().EndsWith(leaf, StringComparison.OrdinalIgnoreCase);
  }

  static long Creation(IntPtr h) {
   long created, exit, kernel, user;
   return GetProcessTimes(h, out created, out exit, out kernel, out user) ? created : 0;
  }

  static bool IsParent(int id, out long created) {
   created = 0;
   IntPtr h = OpenProcess(0x1000, false, id);
   try {
    uint code;
    if (!Official(h, @"\app\ChatGPT.exe") || !GetExitCodeProcess(h, out code) || code != 259) return false;
    created = Creation(h);
    return true;
   } finally {
    if (h != IntPtr.Zero) CloseHandle(h);
   }
  }

  const string SkyPath = @"\app\resources\skydive\Skydive.exe";

  internal static Snapshot Inspect() {
   var s = new Snapshot();
   var candidates = new List<Entry>();
   var mains = new List<Entry>();
   var companions = new List<Entry>();
   IntPtr h = CreateToolhelp32Snapshot(2, 0);
   if (h == new IntPtr(-1)) { s.Known = false; return s; }
   try {
    var e = new Entry();
    e.size = (uint)Marshal.SizeOf(e);
    if (!Process32First(h, ref e)) { s.Known = false; return s; }
    do {
     bool sky = String.Equals(e.exe, "Skydive.exe", StringComparison.OrdinalIgnoreCase);
     bool companion = String.Equals(e.exe, "codex-computer-use-swift.exe", StringComparison.OrdinalIgnoreCase);
     if (!sky && !companion && !String.Equals(e.exe, "ChatGPT.exe", StringComparison.OrdinalIgnoreCase)) {
      string group = Snapshot.DesktopTool(e.exe);
      if (group != null) {
       uint toolSession;
       bool ok = ProcessIdToSessionId(e.pid, out toolSession);
       s.NoteDesktopTool(group, ok, toolSession);
      }
      continue;
     }
     uint session;
     if (!ProcessIdToSessionId(e.pid, out session) || session != Session) continue;
     if (sky) candidates.Add(e);
     else if (companion) companions.Add(e);
     else mains.Add(e);
    } while (Process32Next(h, ref e));
   } finally {
    CloseHandle(h);
   }
   long singleCreated = 0;
   foreach (var p in mains) {
    long created;
    if (!mains.Any(x => x.pid == p.parent) && IsParent((int)p.pid, out created)) {
     s.Gpt.Add((int)p.pid);
     singleCreated = created;
    }
   }
   if (s.Gpt.Count == 1) {
    s.HostCreated = singleCreated;
    s.GptAgeMs = singleCreated > 0 ? Math.Max(0, (DateTime.UtcNow.ToFileTimeUtc() - singleCreated) / TimeSpan.TicksPerMillisecond) : -1;
   } else {
    s.HostCreated = 0;
    s.GptAgeMs = -1;
   }
   // A startup timing hint from the same process snapshot, never a dependency.
   s.DesktopComponentSeen = s.Gpt.Count == 1 && companions.Any(x => x.parent == (uint)s.Gpt[0]);
   foreach (var p in candidates) {
    IntPtr probe = OpenProcess(0x101000, false, (int)p.pid);
    bool canWait = probe != IntPtr.Zero;
    if (!canWait) probe = OpenProcess(0x1000, false, (int)p.pid);
    try {
     if (probe == IntPtr.Zero && Marshal.GetLastWin32Error() == 87) continue;
     uint code = 0;
     bool official = Official(probe, SkyPath);
     bool read = official && GetExitCodeProcess(probe, out code);
     if (canWait && read && WaitForSingleObject(probe, 0) == 0) continue;
     s.RecordSky((int)p.pid, official, read, code, read ? Creation(probe) : 0, p.threads);
    } finally {
     if (probe != IntPtr.Zero) CloseHandle(probe);
    }
   }
   return s;
  }

  // Only used on explicit launch/return. Do not send hotkeys or create a second session.
  internal static bool ReturnToSession(int pid) {
   try {
    if (!Inspect().Single(pid)) return false;
    IntPtr target = IntPtr.Zero;
    using (var p = Process.GetProcessById(pid)) {
     IntPtr w = p.MainWindowHandle;
     uint source;
     if (w != IntPtr.Zero && IsWindowVisible(w) && GetWindowThreadProcessId(w, out source) != 0 && source == (uint)pid) {
      target = w;
     }
    }
    if (target == IntPtr.Zero) {
     var windows = WindowHealth.FindVisibleWindows(pid, 4);
     if (windows.Count > 0) target = windows[0];
    }
    if (target == IntPtr.Zero) return false;
    if (IsIconic(target)) ShowWindowAsync(target, 9);
    return SetForegroundWindow(target);
   } catch {
    return false;
   }
  }

  internal static async Task<GracefulCloseResult> CloseGracefullyAsync(int pid, int timeoutMs, CancellationToken ct) {
   IntPtr h = OpenProcess(0x101000, false, pid);
   if (h == IntPtr.Zero) return GracefulCloseResult.AccessDenied;
   try {
    uint code;
    if (!Official(h, SkyPath) || !GetExitCodeProcess(h, out code) || code != 259 || !Inspect().Single(pid) || WaitForSingleObject(h, 0) != 258) {
     return GracefulCloseResult.Changed;
    }
    var targets = WindowHealth.FindVisibleWindows(pid, 8);
    try {
     using (var p = Process.GetProcessById(pid)) {
      if (p.MainWindowHandle != IntPtr.Zero && !targets.Contains(p.MainWindowHandle)) {
       targets.Insert(0, p.MainWindowHandle);
      }
     }
    } catch { }
    if (targets.Count == 0) return GracefulCloseResult.NoWindow;
    int posted = 0;
    for (int i = 0; i < targets.Count; i++) {
     uint owner;
     if (GetWindowThreadProcessId(targets[i], out owner) != 0 && owner == (uint)pid) {
      if (PostMessageW(targets[i], WmClose, IntPtr.Zero, IntPtr.Zero)) posted++;
     }
    }
    if (posted == 0) return GracefulCloseResult.NoWindow;

    var watch = Stopwatch.StartNew();
    while (watch.ElapsedMilliseconds < timeoutMs) {
     ct.ThrowIfCancellationRequested();
     if (WaitForSingleObject(h, 0) == 0) return GracefulCloseResult.ExitedCleanly;
     if (GetExitCodeProcess(h, out code) && code != 259) return GracefulCloseResult.PendingExit;
     await Task.Delay(150, ct).ConfigureAwait(false);
    }
    if (WaitForSingleObject(h, 0) == 0) return GracefulCloseResult.ExitedCleanly;
    if (GetExitCodeProcess(h, out code) && code != 259) return GracefulCloseResult.PendingExit;
    return GracefulCloseResult.StillRunning;
   } finally {
    CloseHandle(h);
   }
  }

  // Graceful WM_CLOSE first; escalate to TerminateProcess only on explicit second consent.
  internal static async Task<string> StopSessionAsync(int pid, Action beforeClose, Func<bool> confirmGraceful, Func<bool> confirmForce, CancellationToken ct) {
   if (!Inspect().Single(pid)) throw new InvalidOperationException("会话已改变或正在退出，未执行关闭。");
   if (!confirmGraceful()) return null;
   if (beforeClose != null) {
    try { beforeClose(); } catch { }
   }
   GracefulCloseResult graceful = await CloseGracefullyAsync(pid, 4800, ct).ConfigureAwait(false);
   if (graceful == GracefulCloseResult.ExitedCleanly) return "graceful";
   if (graceful == GracefulCloseResult.Changed) throw new InvalidOperationException("会话已改变或正在退出，未强制结束。");
   if (graceful == GracefulCloseResult.PendingExit) {
    throw new InvalidOperationException("窗口已响应关闭，Windows 正在收尾退出。请勿反复强杀，稍后可在面板查看状态。");
   }
   if (graceful == GracefulCloseResult.AccessDenied) {
    throw new InvalidOperationException("无法访问该进程。请先尝试在 Skydive 内退出。");
   }
   bool force = await StopOne(pid, confirmForce).ConfigureAwait(false);
   return force ? "forced" : null;
  }

  // Pin the process handle during the confirmation. Never kill a process tree or reopen by reused PID.
  internal static async Task<bool> StopOne(int pid, Func<bool> agree) {
   IntPtr h = OpenProcess(0x101001, false, pid);
   if (h == IntPtr.Zero) throw new InvalidOperationException("无法访问该进程。请先尝试在 Skydive 内退出。");
   try {
    uint code;
    if (!Official(h, SkyPath) || !GetExitCodeProcess(h, out code) || code != 259 || !Inspect().Single(pid) || WaitForSingleObject(h, 0) != 258) {
     throw new InvalidOperationException("会话已改变或正在退出，未强制结束。");
    }
    if (!agree()) return false;
    if (WaitForSingleObject(h, 0) == 0 || (GetExitCodeProcess(h, out code) && code != 259)) return true;
    if (!Inspect().Single(pid) || !TerminateProcess(h, 1)) {
     throw new InvalidOperationException("Windows 未允许结束当前进程。已保留其他应用。");
    }
    uint result = await Task.Run(() => WaitForSingleObject(h, 3000)).ConfigureAwait(false);
    if (result != 0) {
     throw new InvalidOperationException("已发出结束请求，Windows 尚未完成退出。请不要反复结束。ChatGPT 已保留，稍后可回到面板查看状态。");
    }
    return true;
   } finally {
    CloseHandle(h);
   }
  }

  internal const string Consent = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\";

  internal static string Permission(string feature) {
   try {
    string path = Consent + feature;
    string a = Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + path, "Value", null) as string;
    string b = Registry.GetValue(@"HKEY_CURRENT_USER\" + path, "Value", null) as string;
    string c = Registry.GetValue(@"HKEY_CURRENT_USER\" + path + @"\" + Family, "Value", null) as string;
    if (a == "Deny" || b == "Deny" || c == "Deny") return "已拒绝";
    if (c == "Allow") return "允许";
   } catch { }
   return "待确认";
  }

  internal static string Access() {
   return "录屏 " + Permission("graphicsCaptureProgrammatic") + "   ·   麦克风 " + Permission("microphone");
  }

  internal const string Settings = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Internet Settings";

  internal static string ProxyVersion() {
   try {
    return String.Join("\n", new string[] { "ProxyEnable", "ProxyServer", "ProxyOverride", "AutoConfigURL" }.Select(x => Convert.ToString(Registry.GetValue(Settings, x, ""))));
   } catch {
    return "unknown";
   }
  }

  internal class Result {
   internal string Route = "未识别", Message = "暂时无法连接";
   internal int Status, Port;
   internal bool Good { get { return Status >= 200 && Status < 400; } }
  }

  internal static string Describe(Uri url, Uri proxy) {
   if (proxy == null || proxy == url) return "系统直连";
   return proxy.IsLoopback ? "本机代理  ·  " + proxy.Port : "系统代理  ·  " + proxy.Port;
  }

  internal static Result Probe(CancellationToken ct = default(CancellationToken)) {
   var result = new Result();
   var url = new Uri("https://chatgpt.com/");
   var timer = Stopwatch.StartNew();
   try {
    ct.ThrowIfCancellationRequested();
    result.Port = Support.Target();
    var dest = new Uri("http://127.0.0.1:" + result.Port);
    result.Route = Describe(url, dest);
    var req = (HttpWebRequest)WebRequest.Create(url);
    req.Proxy = new WebProxy(dest);
    req.Timeout = 6500;
    req.ReadWriteTimeout = 6500;
    req.Method = "HEAD";
    req.AllowAutoRedirect = false;
    req.KeepAlive = false;
    req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) SkydiveLink/2.1";
    using (ct.Register(() => { try { req.Abort(); } catch { } })) {
     using (var res = (HttpWebResponse)req.GetResponse()) {
      result.Status = (int)res.StatusCode;
      result.Message = (result.Good ? "可访问" : "需检查") + "  ·  HTTP " + result.Status + "  ·  " + timer.ElapsedMilliseconds + " ms";
     }
    }
   } catch (OperationCanceledException) {
    result.Message = "检测已取消";
   } catch (IOException io) {
    result.Message = io.Message;
   } catch (WebException e) {
    if (ct.IsCancellationRequested || e.Status == WebExceptionStatus.RequestCanceled) {
     result.Message = "检测已取消";
    } else {
     using (var res = e.Response as HttpWebResponse) {
      if (res != null) {
       result.Status = (int)res.StatusCode;
       result.Message = "收到 HTTP " + result.Status + "，需检查";
      } else {
       switch (e.Status) {
        case WebExceptionStatus.Timeout: result.Message = "连接超时"; break;
        case WebExceptionStatus.TrustFailure:
        case WebExceptionStatus.SecureChannelFailure: result.Message = "安全连接失败"; break;
        case WebExceptionStatus.NameResolutionFailure:
        case WebExceptionStatus.ProxyNameResolutionFailure: result.Message = "域名解析失败"; break;
        default: result.Message = "无法连接，请检查网络"; break;
       }
      }
     }
    }
   } catch {
    result.Message = "无法读取网络设置";
   }
   return result;
  }

  internal static string Ids(IEnumerable<int> ids) {
   return string.Join(",", ids.Select(x => x.ToString()));
  }
 }
}
