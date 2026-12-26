using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SkyLaunch {
 internal enum LauncherPhase {
  Idle,
  WarmingHost,
  StartingRoute,
  ActivatingSkydive,
  RunningDirect,
  RunningRouted,
  StalledWindow,
  PendingExit,
  StuckExiting,
  ReadyForCheckedRetry,
  CaptureUnavailable,
  StaleMicHolding,
  MultipleSessions,
  TestingDisplay,
  ClosingSkydive,
  StoppingRoute,
  ShuttingDown,
  UnknownState
 }

 internal enum Severity { Muted, Good, Warn }
 internal enum DotKind { Idle, Good, Warn }
 internal enum ShutdownChoice { Cancel, StopRouteOnly, StopRouteAndDriver }
 internal enum CloseBeforeQuitChoice { Cancel, CloseSkydiveFirst, KeepSkydiveAndQuit }

 internal interface ISystemAdapter {
  Bridge.Snapshot Inspect();
  string ProxyVersion();
  int ResolveProxyPort();
  Bridge.Result ProbeProxy(CancellationToken ct);
  string ReadAccess();
  Inputs.Summary ReadInputs();
  SetupState.Detail ReadSetup();
  Sockets.Row[] ReadSockets();
  WindowHealth.Sample CheckVisibleWindow(int pid);
  string Activate(bool main);
  bool ReturnToSession(int pid);
  Task<Bridge.GracefulCloseResult> CloseGracefullyAsync(int pid, int timeoutMs, CancellationToken ct);
  Task<string> StopSessionAsync(int pid, Action beforeClose, Func<bool> confirmGraceful, Func<bool> confirmForce, CancellationToken ct);
  DesktopCheck.Kind RunDisplayProbe(CancellationToken ct);
  DriverCleanup.Kind QueryDriver();
  string StopDriverAfterConsent();
  IRouteEngine CreateRoute(Action<string> logger);
  long NowMs();
  DateTime UtcNow();
  DateTime LocalNow();
 }

 internal interface IUserPrompt {
  bool ConfirmOpenChatGpt();
  bool ConfirmAttachRoute();
  bool ConfirmTestDisplay();
  bool ConfirmDisconnectVoice(int count);
  bool ConfirmGracefulClose(int pid);
  bool ConfirmForceClose(int pid);
  ShutdownChoice ConfirmShutdown(bool askDriver, bool activeSky);
  CloseBeforeQuitChoice ConfirmCloseSkydiveBeforeQuit(int pid);
  bool ConfirmLaunchWithAdvice(ExitingAdvice advice);
  void ShowInfo(string title, string message);
  void ShowOptions();
  void ShowBalloon(string title, string message, bool warning);
 }

 internal sealed class LauncherViewModel {
  internal LauncherPhase Phase;
  internal DotKind Dot;
  internal string StateText = "正在检查";
  internal string HintText = "正在读取应用状态…";
  internal string NoteText = "";
  internal string WhenText = "等待检测";
  internal string GptText = "";
  internal Severity GptSeverity = Severity.Muted;
  internal string ProxyText = "";
  internal string NetText = "";
  internal Severity NetSeverity = Severity.Muted;
  internal string AccessText = "";
  internal Severity AccessSeverity = Severity.Muted;
  internal string EngineText = "未启用";
  internal Severity EngineSeverity = Severity.Muted;
  internal string FlowText = "";
  internal Severity FlowSeverity = Severity.Muted;
  internal string WindowReplyText = "暂无会话";
  internal Severity WindowReplySeverity = Severity.Muted;
  internal string VoiceText = "暂无会话";
  internal string VoiceToolTip = "";
  internal Severity VoiceSeverity = Severity.Muted;
  internal string MicText = "暂时无法确认";
  internal Severity MicSeverity = Severity.Muted;
  internal string SessionUseText = "暂时无法确认";
  internal Severity SessionUseSeverity = Severity.Muted;
  internal string DesktopStatusText = "";
  internal string DesktopStatusToolTip = "";
  internal string DisplayResultText = "未检测";
  internal Severity DisplayResultSeverity = Severity.Muted;
  internal string SetupText = "正在核对…";
  internal string SetupToolTip = "只读检查 Skydive 在本机保存的引导状态。不代替你点击同意或授予权限。";
  internal Severity SetupSeverity = Severity.Muted;

  internal string OpenText = "启动 Skydive";
  internal string OpenToolTip;
  internal bool OpenEnabled = true;
  internal string RetryText = "分流说明";
  internal string RetryToolTip = "查看分流范围和使用说明。";
  internal bool RetryEnabled = true;
  internal bool CheckEnabled = true;
  internal bool DropVoiceEnabled;
  internal bool TestDisplayEnabled;
  internal bool StopEnabled;
  internal string StopText = "关闭 Skydive…";
  internal bool QuitEnabled = true;
  internal string TrayText = "Skydive 启动器";
 }

 internal sealed class LauncherController : IDisposable {
  readonly ISystemAdapter sys;
  readonly IUserPrompt prompt;
  readonly Action<string> log;
  readonly object stateLock = new object();

  // Configurable timings for deterministic stress/unit testing.
  internal int ActivationPollCount = 55;
  internal int ActivationPollDelayMs = 350;
  internal int WarmupPollDelayMs = 400;
  internal int WarmupTimeoutMs = 45000;
  internal int ExitCheckDelayMs = 1300;
  internal int ExitRecheckDelayMs = 1800;
  internal int AudioSlowMs = 3000;
  internal int AudioCooldownSec = 8;
  internal int SetupCooldownSec = 5;
  internal int WindowCooldownMs = 1300;
  internal int ProbeTimeoutMs = 10000;
  internal int RouteStartDelayMs = 200;
  internal int LaunchDebounceMs = 1900;
  internal int StuckExitThresholdMs = 30000;

  internal event Action<LauncherViewModel> ViewModelChanged;
  internal event Action RequestShowPanel;
  internal event Action RequestHidePanel;
  internal event Action RequestAppShutdown;

  Bridge.Snapshot current = new Bridge.Snapshot();
  readonly Connections flow = new Connections();
  readonly WindowHealth health = new WindowHealth();
  readonly Stopwatch debounce = Stopwatch.StartNew();
  readonly System.Collections.Generic.Dictionary<string, long> exitingSeenSinceMs = new System.Collections.Generic.Dictionary<string, long>(StringComparer.Ordinal);
  string lastRecheckedExitingKey = "";
  string acknowledgedExitingKey = "";

  IRouteEngine route;
  HostWarmup warmup;
  CheckedStart offeredStart;
  CancellationTokenSource opCts = new CancellationTokenSource();
  Task<string> activationTask;
  Task<Inputs.Summary> audioQuery;

  bool probing, busy, quitting, confirming, healthy, stoppingRoute, testingDisplay, closingSkydive;
  bool refreshing, readingAudio, readingFlow, readingSetup, inspectingWindow, launched;
  bool panelIsVisible, netChecked;
  int clashPort, lastId, baseline, totalBase, failBase, mediaBase, windowGeneration;
  int exitTransitionGeneration;
  string config = "", notice = "", previous = "", progress = "正在启动…", voiceNotice = "", lastState = "";
  string lastEndpointHash;
  bool? lastMicUnavailable;
  string netMessage = "", proxyRoute = "", whenText = "等待检测", accessText = "";
  SetupState.Detail setupDetail = new SetupState.Detail { state = SetupState.Kind.Unknown };
  Inputs.Summary mic = new Inputs.Summary { count = -1 };
  DesktopCheck.Kind display = DesktopCheck.Kind.Untested;
  DateTime displayAt = DateTime.MinValue, recheckedAt = DateTime.MinValue;
  DateTime nextAudio = DateTime.MinValue, nextSetup = DateTime.MinValue, nextWindow = DateTime.MinValue;
  DateTime voiceNoticeUntil = DateTime.MinValue;
  bool disposed;

  internal LauncherController(ISystemAdapter adapter, IUserPrompt userPrompt, Action<string> logger) {
   sys = adapter;
   prompt = userPrompt;
   log = logger;
   try { config = sys.ProxyVersion(); } catch { config = "unknown"; }
  }

  internal LauncherPhase CurrentPhase { get { return BuildViewModel().Phase; } }
  internal bool IsBusy { get { lock (stateLock) return busy || closingSkydive || testingDisplay || stoppingRoute; } }
  internal bool IsQuitting { get { lock (stateLock) return quitting; } }
  internal bool HasActiveRoute { get { lock (stateLock) return IsLinkedLocked(); } }
  internal Bridge.Snapshot Snapshot { get { lock (stateLock) return current; } }

  void SafeLog(string msg) {
   if (log == null) return;
   try { log(msg); } catch { }
  }

  void RaiseShow() { var h = RequestShowPanel; if (h != null) h(); }
  void RaiseHide() { var h = RequestHidePanel; if (h != null) h(); }
  void RaiseShutdown() { var h = RequestAppShutdown; if (h != null) h(); }

  void Publish() {
   var vm = BuildViewModel();
   var h = ViewModelChanged;
   if (h != null) h(vm);
  }

  bool IsLinkedLocked() {
   return !stoppingRoute && route != null && route.Running && route.Alive && route.Gate != null;
  }

  bool CanAttachLocked() {
   return !quitting && !busy && !confirming && !stoppingRoute && !closingSkydive &&
          current.Known && current.Gpt.Count > 0 && current.Sky.Count == 1 && !IsLinkedLocked();
  }

  static string ExitingKeySet(Bridge.Snapshot s) {
   if (s == null || s.Exiting.Count == 0) return "";
   return String.Join(",", s.Exiting.OrderBy(i => i).Select(i => i + "/" + s.Birth(i)));
  }

  void TrackExitingLocked(Bridge.Snapshot s) {
   long nowMs = sys.NowMs();
   var aliveKeys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
   for (int i = 0; i < s.Exiting.Count; i++) {
    int pid = s.Exiting[i];
    string k = pid + "/" + s.Birth(pid);
    aliveKeys.Add(k);
    if (!exitingSeenSinceMs.ContainsKey(k)) exitingSeenSinceMs[k] = nowMs;
   }
   if (exitingSeenSinceMs.Count > aliveKeys.Count) {
    var staleKeys = exitingSeenSinceMs.Keys.Where(k => !aliveKeys.Contains(k)).ToList();
    for (int i = 0; i < staleKeys.Count; i++) exitingSeenSinceMs.Remove(staleKeys[i]);
   }
   if (s.Exiting.Count == 0) { lastRecheckedExitingKey = ""; acknowledgedExitingKey = ""; }
  }

  bool IsStuckExitingLocked() {
   if (!current.PauseLaunch || current.Exiting.Count == 0) return false;
   long nowMs = sys.NowMs();
   foreach (var kv in exitingSeenSinceMs) {
    if (nowMs - kv.Value >= StuckExitThresholdMs) return true;
   }
   string key = ExitingKeySet(current);
   if (!String.IsNullOrEmpty(lastRecheckedExitingKey) && key == lastRecheckedExitingKey) {
    return current.ExitingDetails.Any(d => d.exitCode != 0 && d.exitCode != 259 && d.threads > 0);
   }
   return false;
  }

  int CountStuckLocked(Bridge.Snapshot s) {
   if (s == null || s.Exiting.Count == 0) return 0;
   if (IsStuckExitingLocked()) {
    int detailStuck = s.ExitingDetails.Count(d => d.exitCode != 0 && d.exitCode != 259 && d.threads > 0);
    return detailStuck > 0 ? detailStuck : s.Exiting.Count;
   }
   return 0;
  }

  internal int NextIntervalMs(bool panelVisible) {
   lock (stateLock) {
    if (busy || warmup != null || testingDisplay || closingSkydive || stoppingRoute) return 500;
    if (panelVisible || current.Sky.Count > 0 || current.PauseLaunch) return 2000;
    return 8000;
   }
  }

  internal void SetPanelVisible(bool visible) {
   lock (stateLock) { panelIsVisible = visible; }
   if (visible) Publish();
  }

  internal bool HasCheckedNetwork {
   get { lock (stateLock) return netChecked; }
  }

  internal Task TickAsync(bool panelVisible) {
   return RefreshAsync(panelVisible, false);
  }

  internal async Task RefreshAsync(bool panelVisible, bool forceHeavy) {
   CancellationToken ct;
   string oldConfig;
   bool shouldCheckProxy = false;
   bool needRecycleCheck = false;
   bool routeDead = false;
   bool skyActiveAtCrash = false;
   int currentClashPort;
   int targetId = 0;

   lock (stateLock) {
    panelIsVisible = panelVisible;
    if (quitting || stoppingRoute || refreshing) return;
    refreshing = true;
    ct = opCts.Token;
    oldConfig = config;
    currentClashPort = clashPort;
   }

   try {
    Bridge.Snapshot snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    string newConfig = await Task.Run(() => sys.ProxyVersion()).ConfigureAwait(false);
    string newAccess = null;
    if (panelVisible || forceHeavy || String.IsNullOrEmpty(accessText)) {
     newAccess = await Task.Run(() => sys.ReadAccess()).ConfigureAwait(false);
    }

    int endedPid = 0;
    bool endedPaused = false;
    ExitWatch exitWatch = null;
    Relay exitRelay = null;
    bool triggerAudio = false;
    bool triggerSetup = false;
    bool triggerFlow = false;
    bool triggerWindow = false;
    bool readPortForRecycle = false;

    lock (stateLock) {
     if (quitting) return;
     var prior = current;
     current = snap;
     TrackExitingLocked(current);
     if (newAccess != null) accessText = newAccess;

     if (offeredStart != null && (!offeredStart.Matches(current) || mic.owners == null || !mic.owners.complete ||
         mic.owners.ambiguous || mic.owners.Stale(current) > 0)) {
      offeredStart = null;
     }
     DateTime nowLocal = sys.LocalNow();
     if (!testingDisplay && (current.Sky.Count != 0 || (displayAt != DateTime.MinValue && nowLocal - displayAt > TimeSpan.FromMinutes(2)))) {
      display = DesktopCheck.Kind.Untested;
     }

     string summary = "ChatGPT=" + Bridge.Ids(current.Gpt) + "  Skydive=" + Bridge.Ids(current.Sky) + "  exiting=" + Bridge.Ids(current.Exiting);
     if (summary != previous) {
      previous = summary;
      SafeLog(summary);
     }

     if (!busy && !confirming && !stoppingRoute && route != null) {
      if (route.Running && !route.Alive) {
       routeDead = true;
       skyActiveAtCrash = current.Sky.Count > 0;
      } else if (route.Running && route.Alive && current.Known && current.Sky.Count == 0 && newConfig != oldConfig) {
       readPortForRecycle = true;
      }
     }

     if (newConfig != oldConfig && !probing) {
      shouldCheckProxy = true;
     }

     int id = current.Known && current.Sky.Count == 1 ? current.Sky[0] : 0;
     bool linked = IsLinkedLocked();
     if (lastId != id) {
      if (lastId > 0 && id == 0) {
       endedPid = lastId;
       exitRelay = linked ? route.Gate : null;
       if (current.PauseLaunch) {
        endedPaused = true;
        exitWatch = new ExitWatch(prior, lastId);
       }
      }
      if (lastId > 0 && linked) {
       baseline = route.Gate.primary;
       totalBase = route.Gate.replied;
       failBase = route.Gate.failures;
       mediaBase = route.Gate.voiceAttempts;
      }
      windowGeneration++;
      health.Observe(id, default(WindowHealth.Sample));
      nextWindow = DateTime.MinValue;
      lastId = id;
      flow.Clear(id);
      if (endedPid == 0) { notice = ""; voiceNotice = ""; }
     }

     if (linked && id > 0) {
      int main = Math.Max(0, route.Gate.primary - baseline);
      bool other = route.Gate.replied > totalBase, fail = route.Gate.failures > failBase;
      flow.Label = main > 0 ? "主站有响应" : other ? "部分接入" : fail ? "转发未完成" : "等待主站";
      flow.Text = main > 0 ? "主站 TLS 响应  ·  " + main + " 次" : other ? "仅其他服务有响应" : fail ? "已接入，未收到有效回应" : "尚未收到主站响应";
      flow.Through = main > 0;
      flow.Waiting = fail && !other;
     } else if (id == 0) {
      flow.Clear(0);
     } else if (panelVisible || forceHeavy) {
      triggerFlow = true;
      targetId = id;
     }

     if (id > 0 && !inspectingWindow && sys.UtcNow() >= nextWindow) {
      triggerWindow = true;
      targetId = id;
     }
     if ((panelVisible || forceHeavy) && !readingAudio && (forceHeavy || sys.UtcNow() >= nextAudio)) {
      triggerAudio = true;
     }
     if ((panelVisible || forceHeavy) && !readingSetup && (forceHeavy || sys.UtcNow() >= nextSetup)) {
      triggerSetup = true;
     }
     currentClashPort = clashPort;
    }

    if (routeDead) {
     await EndRouteAsync().ConfigureAwait(false);
     lock (stateLock) {
      notice = skyActiveAtCrash
       ? "分流已关闭，当前窗口已保留。可选「启用分流」接管后续新连接。"
       : "分流组件已退出，将在下次启动时重新建立。";
     }
     SafeLog(skyActiveAtCrash ? "route exited while Skydive active" : "route exited while idle");
    } else if (readPortForRecycle) {
     int detectedPort = 0;
     try { detectedPort = await Task.Run(() => sys.ResolveProxyPort()).ConfigureAwait(false); } catch { }
     lock (stateLock) {
      if (route != null && LaunchRecovery.ShouldRecycleRoute(route.Running, route.Alive, route.Upstream, detectedPort, current)) {
       needRecycleCheck = true;
       clashPort = detectedPort;
      }
     }
     if (needRecycleCheck) {
      await EndRouteAsync().ConfigureAwait(false);
      lock (stateLock) {
       notice = "Clash 端口已变化，旧分流已释放。下次启动将自动使用新端口。";
      }
      SafeLog("stale route recycled due to proxy port change");
     }
    }

    if (endedPid > 0 && exitRelay != null) {
     int closedCount = await Task.Run(() => exitRelay.ReleaseForPid(endedPid, endedPaused ? "exited" : "closed")).ConfigureAwait(false);
     if (closedCount > 0) SafeLog("released voice channels on session exit count=" + closedCount + " pending=" + endedPaused);
    }
    if (endedPaused && exitWatch != null) {
     int gen = Interlocked.Increment(ref exitTransitionGeneration);
     var ignoredExit = Task.Run(() => AfterExitAsync(exitWatch, exitRelay, gen));
    }

    if (triggerFlow && targetId > 0) {
     var ignored = ReadFlowAsync(targetId, currentClashPort);
    }
    if (triggerWindow && targetId > 0) {
     var ignored = ReadWindowAsync(targetId);
    }
    if (triggerAudio) {
     var ignored = ReadAudioAsync(forceHeavy);
    }
    if (triggerSetup) {
     var ignored = ReadSetupAsync(forceHeavy);
    }
    if (shouldCheckProxy && !ct.IsCancellationRequested) {
     var ignored = CheckProxyAsync();
    }

    Publish();
   } catch (Exception ex) {
    SafeLog("monitor " + ex.GetType().Name);
   } finally {
    lock (stateLock) { refreshing = false; }
   }
  }

  async Task AfterExitAsync(ExitWatch old, Relay relay, int gen) {
   try {
    Relay.VoiceStatus selected = relay == null ? null : relay.ReadVoice(old.pid);
    if (ExitCheckDelayMs > 0) await Task.Delay(ExitCheckDelayMs).ConfigureAwait(false);
    lock (stateLock) { if (quitting || gen != exitTransitionGeneration || !old.Matches(current)) return; }
    var verified = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    bool stillLinked;
    lock (stateLock) {
     if (quitting || !old.Matches(verified)) return;
     stillLinked = IsLinkedLocked() && relay != null && relay == route.Gate;
    }
    if (selected != null && selected.Count > 0 && stillLinked) {
     int count = await Task.Run(() => relay.ReleaseExited(selected, old, verified)).ConfigureAwait(false);
     if (count > 0) SafeLog("released voice channels after verified exit count=" + count);
    }
    if (ExitRecheckDelayMs > 0) await Task.Delay(ExitRecheckDelayMs).ConfigureAwait(false);
    lock (stateLock) { if (quitting || !old.Matches(current)) return; }
    var result = await CurrentInputAsync().ConfigureAwait(false);
    var latestSnap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    bool warn;
    lock (stateLock) { warn = !quitting && old.Warn(latestSnap, result.owners); }
    if (warn) {
     SafeLog("previous Skydive still has an active input session");
     prompt.ShowBalloon("旧 Skydive 仍在使用麦克风", "可先将耳机静音。点击纸飞机查看录音占用。", true);
    }
   } catch (Exception ex) {
    SafeLog("exit check " + ex.GetType().Name);
   }
  }

  async Task ReadFlowAsync(int id, int port) {
   lock (stateLock) {
    if (readingFlow || quitting || id == 0) return;
    readingFlow = true;
   }
   try {
    var rows = await Task.Run(() => sys.ReadSockets()).ConfigureAwait(false);
    lock (stateLock) {
     if (!quitting && !IsLinkedLocked() && current.Single(id) && clashPort == port) {
      flow.Observe(id, port, rows);
     }
    }
   } catch {
    lock (stateLock) {
     if (!quitting && !IsLinkedLocked() && current.Single(id)) flow.Clear(id);
    }
   } finally {
    lock (stateLock) { readingFlow = false; }
   }
   Publish();
  }

  async Task ReadWindowAsync(int id) {
   int generation;
   lock (stateLock) {
    if (id <= 0 || inspectingWindow || quitting || sys.UtcNow() < nextWindow) return;
    generation = windowGeneration;
    inspectingWindow = true;
   }
   try {
    var result = await Task.Run(() => {
     var s = sys.Inspect();
     return s.Single(id) ? sys.CheckVisibleWindow(id) : default(WindowHealth.Sample);
    }).ConfigureAwait(false);
    bool changed = false;
    bool stalled = false;
    lock (stateLock) {
     if (quitting || generation != windowGeneration || !current.Single(id)) return;
     bool before = health.Stalled;
     health.Observe(id, result);
     stalled = health.Stalled;
     changed = before != stalled;
     nextWindow = sys.UtcNow().AddMilliseconds(WindowCooldownMs);
    }
    if (changed) SafeLog(stalled ? "floating window missed three bounded checks" : "floating window timeout streak cleared");
    Publish();
   } catch {
    lock (stateLock) { nextWindow = sys.UtcNow().AddSeconds(2); }
   } finally {
    lock (stateLock) { inspectingWindow = false; }
   }
  }

  internal async Task ReadAudioAsync(bool requested) {
   Task<Inputs.Summary> query;
   lock (stateLock) {
    if ((!panelIsVisible && !requested) || quitting || readingAudio || (!requested && sys.UtcNow() < nextAudio)) return;
    readingAudio = true;
    query = Task.Run(() => sys.ReadInputs());
    audioQuery = query;
   }
   try {
    Inputs.Summary summary = await Inputs.Observe(query, () => {
     lock (stateLock) {
      if (quitting) return;
      mic = Inputs.Delayed;
     }
     SafeLog("audio endpoint query exceeded limit");
     Publish();
    }, AudioSlowMs).ConfigureAwait(false);
    string switchLog = null;
    lock (stateLock) {
     mic = summary;
     if (!summary.delayed && summary.count >= 0) {
      if (lastMicUnavailable.HasValue && lastMicUnavailable.Value != summary.Unavailable) {
       switchLog = summary.Unavailable ? "audio capture device unavailable" : "audio capture device recovered";
      } else if (!String.IsNullOrEmpty(lastEndpointHash) && !String.IsNullOrEmpty(summary.endpointHash) && lastEndpointHash != summary.endpointHash) {
       switchLog = "audio capture endpoint changed";
      }
      lastMicUnavailable = summary.Unavailable;
      if (!String.IsNullOrEmpty(summary.endpointHash)) lastEndpointHash = summary.endpointHash;
     }
    }
    if (switchLog != null) SafeLog(switchLog);
   } catch {
    lock (stateLock) { mic = new Inputs.Summary { count = -1 }; }
   } finally {
    lock (stateLock) {
     nextAudio = sys.UtcNow().AddSeconds(AudioCooldownSec);
     readingAudio = false;
    }
   }
   Publish();
  }

  async Task<Inputs.Summary> CurrentInputAsync() {
   Task<Inputs.Summary> input;
   lock (stateLock) {
    if (!readingAudio) {
     readingAudio = true;
     audioQuery = Task.Run(() => sys.ReadInputs());
    }
    input = audioQuery;
   }
   if (input == null) return Inputs.Delayed;
   int waitMs = Math.Max(300, AudioSlowMs + 300);
   if (await Task.WhenAny(input, Task.Delay(waitMs)).ConfigureAwait(false) != input) {
    return Inputs.Delayed;
   }
   Inputs.Summary answer;
   try { answer = await input.ConfigureAwait(false); }
   catch { answer = new Inputs.Summary { count = -1 }; }
   lock (stateLock) {
    if (input == audioQuery) {
     mic = answer;
     readingAudio = false;
     nextAudio = sys.UtcNow().AddSeconds(AudioCooldownSec);
    }
   }
   return answer;
  }

  async Task ReadSetupAsync(bool requested) {
   lock (stateLock) {
    if ((!panelIsVisible && !requested) || quitting || readingSetup || (!requested && sys.UtcNow() < nextSetup)) return;
    readingSetup = true;
   }
   try {
    var detail = await Task.Run(() => sys.ReadSetup()).ConfigureAwait(false);
    lock (stateLock) {
     if (quitting) return;
     setupDetail = detail;
    }
   } catch {
    lock (stateLock) {
     if (quitting) return;
     setupDetail = new SetupState.Detail { state = SetupState.Kind.Unknown, location = SetupState.LocationKind.Unknown };
    }
   } finally {
    lock (stateLock) {
     readingSetup = false;
     nextSetup = sys.UtcNow().AddSeconds(SetupCooldownSec);
    }
   }
   Publish();
  }

  internal async Task CheckProxyAsync() {
   CancellationToken outer;
   lock (stateLock) {
    if (probing || quitting) return;
    probing = true;
    nextAudio = nextSetup = DateTime.MinValue;
    config = sys.ProxyVersion();
    whenText = "正在检查…";
    netMessage = "正在连接…";
    proxyRoute = "正在读取…";
    outer = opCts.Token;
   }
   var ignoredSetup = ReadSetupAsync(true);
   Publish();
   try {
    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(outer)) {
     cts.CancelAfter(ProbeTimeoutMs);
     var task = Task.Run(() => sys.ProbeProxy(cts.Token));
     var complete = await Task.WhenAny(task, Task.Delay(ProbeTimeoutMs, cts.Token)).ConfigureAwait(false);
     Bridge.Result r;
     if (complete == task) {
      r = await task.ConfigureAwait(false);
     } else {
      cts.Cancel();
      var ignoredFault = task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
      r = new Bridge.Result { Message = "检测超时" };
     }
     lock (stateLock) {
      if (quitting) return;
      clashPort = r.Port;
      healthy = r.Good;
      netMessage = r.Message;
      proxyRoute = r.Route;
      whenText = sys.LocalNow().ToString("HH:mm:ss") + " 检查";
      netChecked = true;
     }
     SafeLog("HTTPS " + r.Route + "  " + r.Message);
    }
   } catch {
    lock (stateLock) {
     if (!quitting) {
      healthy = false;
      netMessage = "检测异常";
      whenText = sys.LocalNow().ToString("HH:mm:ss") + " 检查";
      netChecked = true;
     }
    }
   } finally {
    lock (stateLock) { probing = false; }
    Publish();
   }
  }

  internal async Task PrimaryActionAsync() {
   bool cancelWarm = false;
   CheckedStart validOffer = null;
   bool unknownState = false;
   int activeId = 0;
   bool delayed = false;
   bool multi = false;
   bool startNew = false;

   lock (stateLock) {
    if (warmup != null) {
     warmup.Cancel(false, false);
     cancelWarm = true;
    } else if (busy || quitting || confirming || stoppingRoute || testingDisplay || closingSkydive) {
     return;
    } else {
     validOffer = offeredStart;
    }
   }
   if (cancelWarm) { Publish(); return; }

   await RefreshAsync(true, true).ConfigureAwait(false);

   lock (stateLock) {
    if (quitting || busy || confirming || stoppingRoute || testingDisplay || closingSkydive) return;
    if (!current.Known) {
     unknownState = true;
     recheckedAt = sys.LocalNow();
     nextAudio = nextSetup = DateTime.MinValue;
    } else if (current.Sky.Count > 1) {
     multi = true;
    } else if (current.Sky.Count == 1) {
     activeId = current.Sky[0];
     delayed = health.Delayed;
     if (delayed) {
      nextWindow = DateTime.MinValue;
      notice = voiceNotice = "";
     }
    } else {
     if (validOffer != null && validOffer == offeredStart && validOffer.Matches(current)) {
      offeredStart = null;
     } else {
      validOffer = null;
     }
     startNew = true;
    }
   }

   if (multi) { Publish(); return; }
   if (activeId > 0) {
    if (delayed) { await ReadWindowAsync(activeId).ConfigureAwait(false); return; }
    ReturnToCurrent(activeId);
    return;
   }
   if (startNew) {
    await LaunchCoreAsync(false, validOffer, true).ConfigureAwait(false);
    return;
   }
   if (unknownState) {
    var ignoredAudio = ReadAudioAsync(true);
    var ignoredSetup = ReadSetupAsync(true);
    Publish();
   }
  }

  internal Task SecondaryActionAsync() {
   bool attach, recheck, blocked;
   lock (stateLock) {
    attach = CanAttachLocked();
    recheck = !attach && (current.PauseLaunch || !current.Known);
    blocked = confirming || busy || quitting || closingSkydive || stoppingRoute || testingDisplay;
   }
   if (attach) return LaunchCoreAsync(true, null, true);
   if (recheck) return RecheckOccupancyAsync();
   if (!blocked) prompt.ShowOptions();
   return Task.FromResult(0);
  }

  async Task RecheckOccupancyAsync() {
   lock (stateLock) {
    if (quitting || busy || confirming || stoppingRoute || testingDisplay || closingSkydive) return;
   }
   await RefreshAsync(true, true).ConfigureAwait(false);
   lock (stateLock) {
    if (quitting) return;
    recheckedAt = sys.LocalNow();
    nextAudio = nextSetup = DateTime.MinValue;
    if (current.PauseLaunch) {
     lastRecheckedExitingKey = ExitingKeySet(current);
     notice = "";
    } else if (current.Known && current.Sky.Count == 0) {
     notice = "已确认旧进程退出，现在可直接点击「启动 Skydive」。";
    }
   }
   var ignoredAudio = ReadAudioAsync(true);
   var ignoredSetup = ReadSetupAsync(true);
   Publish();
  }

  internal async Task LaunchAsync() {
   bool showOnly;
   lock (stateLock) showOnly = busy || stoppingRoute || closingSkydive;
   if (showOnly) {
    bool canShow;
    lock (stateLock) canShow = !confirming && !quitting;
    if (canShow) RaiseShow();
    return;
   }
   await LaunchCoreAsync(false, null, false).ConfigureAwait(false);
  }

  async Task ActivateOnceAsync(bool main, CancellationToken ct) {
   Task<string> pending;
   lock (stateLock) {
    if (activationTask != null && !activationTask.IsCompleted) {
     throw new IOException("Windows 仍在处理上次打开请求，未重复启动。");
    }
    pending = Task.Run(() => sys.Activate(main));
    activationTask = pending;
   }
   var done = await Task.WhenAny(pending, Task.Delay(12000, ct)).ConfigureAwait(false);
   if (done != pending) {
    var ignoredFault = pending.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    throw new IOException("Windows 响应较慢，已停止等待。稍后可查看状态。");
   }
   SafeLog(await pending.ConfigureAwait(false));
  }

  async Task<bool> WaitForHostReadyAsync(CancellationToken ct, CheckedStart check) {
   HostWarmup local;
   lock (stateLock) {
    local = new HostWarmup();
    warmup = local;
   }
   var elapsed = Stopwatch.StartNew();
   try {
    RaiseShow();
    while (!ct.IsCancellationRequested && elapsed.ElapsedMilliseconds < WarmupTimeoutMs) {
     bool cancelExit = false;
     if (local.Cancelled) {
      lock (stateLock) {
       notice = "已取消启动 Skydive。已打开的 ChatGPT 会保留。";
       cancelExit = local.Quit;
      }
      SafeLog("user cancelled host warmup quit=" + cancelExit);
      return false;
     }
     var snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
     lock (stateLock) {
      current = snap;
      TrackExitingLocked(current);
      if (current.Sky.Count > 0) return false;
      if (current.PauseLaunch && (check == null || !check.UserOverride || !check.MatchesExitingSubset(current))) return false;
      int host = current.Known && current.Gpt.Count == 1 ? current.Gpt[0] : 0;
      long ms = elapsed.ElapsedMilliseconds;
      if (local.Ready(host, current.GptAgeMs, current.DesktopComponentSeen, ms)) {
       SafeLog("host warmup complete after " + ms + " ms");
       return true;
      }
      progress = "正在等待 ChatGPT 初始化，已等 " + (ms / 1000) + " 秒。可取消后续启动，ChatGPT 会保留。";
     }
     Publish();
     if (WarmupPollDelayMs > 0) await Task.Delay(WarmupPollDelayMs, ct).ConfigureAwait(false);
    }
    if (ct.IsCancellationRequested) return false;
    throw new IOException("ChatGPT 尚未就绪。请确认它已打开并登录，再试一次。");
   } finally {
    lock (stateLock) {
     if (warmup == local && !local.Quit) warmup = null;
    }
   }
  }

  void ReturnToCurrent(int id) {
   bool delayed;
   lock (stateLock) delayed = health.Delayed;
   if (delayed) {
    lock (stateLock) { notice = ""; nextWindow = DateTime.MinValue; }
    RaiseShow();
    Publish();
    return;
   }
   if (sys.ReturnToSession(id)) {
    RaiseHide();
    return;
   }
   lock (stateLock) { notice = "已保留当前 Skydive。可用 Ctrl+Shift+空格或你设置的快捷键唤起，无需退出。"; }
   RaiseShow();
   Publish();
  }

  internal async Task LaunchCoreAsync(bool attach, CheckedStart check, bool fromPanel = false) {
   int existing = 0;
   CancellationToken ct;
   bool shouldProbe = false;

   lock (stateLock) {
    if (quitting || busy || confirming || stoppingRoute || testingDisplay || closingSkydive) return;
    if (!attach && check == null && !fromPanel && launched && LaunchDebounceMs > 0 && debounce.ElapsedMilliseconds < LaunchDebounceMs) {
     RaiseShow();
     return;
    }
    busy = true;
    ct = opCts.Token;
   }

   bool releaseBusyManually = true;
   try {
    Bridge.Snapshot first = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    bool checkAdvisory = false;
    bool hasExiting = false;
    bool recentBusy = false;
    bool recentReady = false;
    lock (stateLock) {
     current = first;
     TrackExitingLocked(current);
     if (!first.Known) { RaiseShow(); return; }
     if (check != null && !check.Matches(first)) {
      if (fromPanel) check = null;
      else { RaiseShow(); return; }
     }
     if (!attach && first.Sky.Count == 0 && check == null) {
      hasExiting = first.PauseLaunch;
      DateTime nowLocal = sys.LocalNow();
      bool withinWindow = displayAt != DateTime.MinValue && nowLocal - displayAt < TimeSpan.FromMinutes(2);
      recentBusy = display == DesktopCheck.Kind.Busy && withinWindow;
      recentReady = display == DesktopCheck.Kind.Ready && withinWindow;
      checkAdvisory = hasExiting || recentBusy;
     }
     if (attach) {
      if (!current.Known || current.Gpt.Count == 0 || current.Sky.Count != 1 || IsLinkedLocked()) return;
      existing = current.Sky[0];
      confirming = true;
     }
    }

    if (checkAdvisory) {
     bool haveFreshAudio = false;
     Inputs.Summary freshAudio = default(Inputs.Summary);
     if (hasExiting) {
      freshAudio = await CurrentInputAsync().ConfigureAwait(false);
      haveFreshAudio = true;
      first = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) {
       current = first;
       TrackExitingLocked(current);
       if (!first.Known) { RaiseShow(); return; }
       hasExiting = first.PauseLaunch;
      }
     }
     if (first.Sky.Count == 0 && (hasExiting || recentBusy)) {
      ExitingAdvice advice;
      string curKey;
      bool cleanAndClear;
      bool needConfirm;
      DesktopCheck.Kind currentDisplay;
      lock (stateLock) {
       long threads = 0;
       for (int i = 0; i < first.ExitingDetails.Count; i++) threads += first.ExitingDetails[i].threads;
       int staleMicCount = 0;
       if (hasExiting) {
        staleMicCount = (haveFreshAudio && !freshAudio.delayed && freshAudio.owners != null &&
                         freshAudio.owners.complete && !freshAudio.owners.ambiguous)
         ? freshAudio.owners.Stale(first)
         : -1;
       }
       currentDisplay = display;
       advice = new ExitingAdvice {
        ExitingCount = first.Exiting.Count,
        StuckCount = hasExiting ? CountStuckLocked(first) : 0,
        LingeringThreads = threads,
        StaleMicCount = staleMicCount,
        DisplayKind = currentDisplay,
        DisplayRecent = recentBusy || recentReady,
        GptClosed = first.Gpt.Count == 0
       };
       curKey = ExitingKeySet(first);
       cleanAndClear = advice.StaleMicCount == 0 && !recentBusy;
       bool alreadyAcked = hasExiting && !String.IsNullOrEmpty(curKey) && curKey == acknowledgedExitingKey;
       needConfirm = !(cleanAndClear && (fromPanel || alreadyAcked));
      }
      if (needConfirm) {
       bool agree = false;
       RaiseShow();
       lock (stateLock) { confirming = true; }
       try { agree = prompt.ConfirmLaunchWithAdvice(advice); }
       finally { lock (stateLock) { confirming = false; } }
       if (!agree) { Publish(); return; }
      }
      if (hasExiting && cleanAndClear) {
       lock (stateLock) { acknowledgedExitingKey = curKey; }
      }
      if (hasExiting) {
       check = CheckedStart.AllowWithExiting(first);
       if (check == null) {
        lock (stateLock) { notice = "检测到多个 ChatGPT 主进程或状态异常，请先核对后再试。"; }
        RaiseShow();
        Publish();
        return;
       }
      }
      SafeLog("advisory launch proceeded exiting=" + advice.ExitingCount + " staleMic=" + advice.StaleMicCount + " display=" + currentDisplay + " fromPanel=" + fromPanel);
     }
    }

    if (attach) {
     bool agree = false;
     try { agree = prompt.ConfirmAttachRoute(); }
     finally { lock (stateLock) { confirming = false; } }
     if (!agree) return;
    }

    lock (stateLock) {
     launched = true;
     debounce.Restart();
     notice = "";
     progress = "正在确认 ChatGPT 状态…";
     shouldProbe = !probing;
    }
    Publish();
    if (shouldProbe) { var ignored = CheckProxyAsync(); }

    bool cleanup = false, created = false;
    bool doShutdownAfter = false;
    bool interactiveQuitAfter = false;
    try {
     bool needCatchInspect = false;
     bool isCancelled = false;
     string catchMsg = null;
     try {
      StartStep step;
      Bridge.Snapshot snap;
      lock (stateLock) {
       snap = current;
       step = (check != null && check.UserOverride)
        ? LaunchOrder.Decide(snap.Known, snap.Gpt.Count, snap.Sky.Count, IsLinkedLocked())
        : snap.Decide(IsLinkedLocked());
      }
      if (step == StartStep.Unknown) throw new IOException("无法安全核实应用状态，请稍后再试。");
      if (check != null && !check.Matches(snap)) { RaiseShow(); return; }
      if (snap.PauseLaunch && check == null) { RaiseShow(); return; }
      if (attach && (!snap.CanPrepare(existing) || step != StartStep.Previous)) {
       throw new IOException("当前会话已发生变化，未启用分流。");
      }
      if (step == StartStep.Multiple) throw new IOException("有多个活动中的 Skydive。为保护现有会话，未重复启动。");
      if (step == StartStep.ReturnToExisting || step == StartStep.Stale || (!attach && step == StartStep.Previous)) {
       ReturnToCurrent(snap.Sky[0]);
       return;
      }

      if (step == StartStep.OpenChatGPT) {
       bool openGpt = false;
       lock (stateLock) { confirming = true; }
       try { openGpt = prompt.ConfirmOpenChatGpt(); }
       finally { lock (stateLock) { confirming = false; } }
       if (!openGpt) { RaiseShow(); return; }
       lock (stateLock) { progress = "正在正常启动 ChatGPT，等它就绪后再打开 Skydive…"; }
       Publish();
       snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
       lock (stateLock) { current = snap; TrackExitingLocked(current); }
       bool allowedExiting = check != null && check.UserOverride && check.MatchesExitingSubset(snap);
       if (snap.Sky.Count > 0 || !snap.Known || (snap.PauseLaunch && !allowedExiting)) { RaiseShow(); return; }
       if (snap.Gpt.Count == 0) await ActivateOnceAsync(true, ct).ConfigureAwait(false);
      }

      bool needWarmup;
      lock (stateLock) {
       needWarmup = !attach && (check == null || check.UserOverride) && (step == StartStep.OpenChatGPT || current.Gpt.Count != 1 || current.GptAgeMs < HostWarmup.GraceMs);
      }
      if (needWarmup) {
       if (!(await WaitForHostReadyAsync(ct, check).ConfigureAwait(false))) return;
      }

      snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) { current = snap; TrackExitingLocked(current); }
      if (!attach && (snap.Sky.Count > 0 || (snap.PauseLaunch && check == null))) { RaiseShow(); return; }
      if (!snap.CanPrepare(existing, check)) throw new IOException("会话状态已变化，请稍后查看。");

      int liveProxyPort = await Task.Run(() => sys.ResolveProxyPort()).ConfigureAwait(false);
      IRouteEngine activeRoute;
      bool needNewRoute;
      lock (stateLock) {
       activeRoute = route;
       needNewRoute = activeRoute == null || !activeRoute.Running || !activeRoute.Alive ||
                      LaunchRecovery.ShouldRecycleRoute(activeRoute.Running, activeRoute.Alive, activeRoute.Upstream, liveProxyPort, snap);
      }

      if (needNewRoute) {
       if (activeRoute != null && !(await EndRouteAsync().ConfigureAwait(false))) {
        throw new IOException("上次的分流组件尚未退出，请稍后再试。");
       }
       var next = sys.CreateRoute(SafeLog);
       lock (stateLock) {
        baseline = totalBase = failBase = mediaBase = 0;
        route = next;
        created = true;
        progress = "请核对发布者 Sourav Kalal。批准将加载网络驱动，可能添加该程序的防火墙规则。";
       }
       Publish();
       RaiseShow();
       if (RouteStartDelayMs > 0) await Task.Delay(RouteStartDelayMs, ct).ConfigureAwait(false);
       await Task.Run(() => next.StartAsync(existing, check, ct)).ConfigureAwait(false);
       activeRoute = next;
      }

      if (!activeRoute.Alive || !activeRoute.Running) throw new IOException("分流组件尚未就绪。");
      if (await Task.Run(() => sys.ResolveProxyPort()).ConfigureAwait(false) != activeRoute.Upstream) {
       throw new IOException("Clash 端口有变化。请从托盘退出分流后再试。");
      }

      lock (stateLock) { progress = "分流已就绪，正在通过当前 ChatGPT 打开 Skydive…"; }
      Publish();
      snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) { current = snap; }
      if (!snap.Known || snap.Gpt.Count == 0) throw new IOException("未能核实当前 ChatGPT，已暂停。");

      if (attach) {
       if (!snap.CanPrepare(existing)) throw new IOException("会话已变化，未重复打开 Skydive。");
       lock (stateLock) { notice = "已启用新连接分流，现有会话已保留。未连接时可在 Skydive 内重试。"; }
       SafeLog("route attached to existing session " + existing);
       RaiseShow();
       return;
      }

      if (snap.Sky.Count != 0) { RaiseShow(); return; }
      if (!snap.CanPrepare(0, check)) throw new IOException("会话已变化或检查已过期，已暂停打开 Skydive。");
      if (check != null && !check.UserOverride) {
       lock (stateLock) { progress = "正在复核本次录音占用和进程状态…"; }
       Publish();
       var latest = await CurrentInputAsync().ConfigureAwait(false);
       if (latest.delayed) throw new IOException("录音设备查询较慢，已取消本次试开。");
       var verifySnap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
       lock (stateLock) { current = verifySnap; TrackExitingLocked(current); }
       if (!check.Matches(verifySnap) || latest.owners == null || !latest.owners.complete ||
           latest.owners.ambiguous || latest.owners.Stale(verifySnap) > 0) {
        throw new IOException("会话或录音状态已变化，请先复查占用。");
       }
      } else if (check != null && check.UserOverride) {
       var verifySnap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
       lock (stateLock) { current = verifySnap; TrackExitingLocked(current); }
       if (!check.Matches(verifySnap)) {
        throw new IOException("会话状态已变化，请先复查占用。");
       }
      }

      await ActivateOnceAsync(false, ct).ConfigureAwait(false);
      lock (stateLock) { progress = "已向 ChatGPT 请求打开 Skydive，正在确认是否启动…"; }
      Publish();

      int found = 0;
      for (int i = 0; i < ActivationPollCount && !ct.IsCancellationRequested; i++) {
       if (ActivationPollDelayMs > 0) await Task.Delay(ActivationPollDelayMs, ct).ConfigureAwait(false);
       bool stopNow;
       lock (stateLock) { stopNow = quitting; }
       if (stopNow) return;
       await RefreshAsync(true, false).ConfigureAwait(false);
       Bridge.Snapshot checkSnap;
       bool aliveNow, stalledNow, delayedNow, throughNow;
       lock (stateLock) {
        checkSnap = current;
        aliveNow = route != null && route.Alive;
        stalledNow = health.Stalled;
        delayedNow = health.Delayed;
        throughNow = flow.Through;
       }
       if (!aliveNow) throw new IOException("分流进程已退出。");
       if (!checkSnap.Known || checkSnap.Sky.Count != 1) { found = 0; continue; }
       if (++found < 4) continue;
       if (stalledNow) { RaiseShow(); return; }
       if (delayedNow) continue;
       if (throughNow) { RaiseHide(); return; }
       if (found > 22) { RaiseShow(); return; }
      }

      Bridge.Snapshot finalSnap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) { current = finalSnap; }
      if (finalSnap.Sky.Count > 0) { RaiseShow(); return; }
      if (!ct.IsCancellationRequested) {
       lock (stateLock) {
        notice = finalSnap.Known
         ? "已向 ChatGPT 发送打开请求，但没有检测到新的 Skydive。请核对官方入口和登录状态。"
         : "暂时无法确认 Skydive 是否已启动，未重复请求。";
       }
       SafeLog("activation unconfirmed after waiting, active=" + finalSnap.Sky.Count + " exiting=" + finalSnap.Exiting.Count);
       cleanup = route != null && LaunchRecovery.ReleaseAttempt(created, route.Running, attach, false, finalSnap);
      } else {
       cleanup = created && route != null && finalSnap.Known && finalSnap.Sky.Count == 0;
      }
     } catch (OperationCanceledException) {
      isCancelled = true;
      needCatchInspect = true;
     } catch (Exception e) {
      var native = e as System.ComponentModel.Win32Exception;
      catchMsg = native != null && native.NativeErrorCode == 1223
       ? "已取消分流授权。现有窗口已保留。"
       : e is IOException ? e.Message
       : e is System.Net.Sockets.SocketException ? "分流端口已被占用，已暂停。"
       : "启动未完成。请检查应用权限和分流组件。";
      SafeLog("startup " + e.GetType().Name + " " + e.HResult.ToString("X8") + " " + catchMsg);
      needCatchInspect = true;
     }
     if (needCatchInspect) {
      var cur = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) {
       current = cur;
       if (isCancelled) {
        notice = "启动已取消。";
        cleanup = created && route != null && cur.Known && cur.Sky.Count == 0;
       } else {
        notice = catchMsg;
        cleanup = route != null && LaunchRecovery.ReleaseAttempt(created, route.Running, attach, true, cur);
       }
      }
     }
     if (cleanup && !(await EndRouteAsync().ConfigureAwait(false))) {
      lock (stateLock) { notice = "分流程序未退出，请稍后查看。"; }
     }
    } finally {
     HostWarmup prevWarmup;
     lock (stateLock) {
      busy = false;
      releaseBusyManually = false;
      prevWarmup = warmup;
      warmup = null;
      doShutdownAfter = prevWarmup != null && prevWarmup.Quit;
      interactiveQuitAfter = prevWarmup != null && prevWarmup.Interactive;
     }
    }
    if (doShutdownAfter) {
     await ShutdownAsync(interactiveQuitAfter).ConfigureAwait(false);
    } else {
     Publish();
     bool showAfter;
     lock (stateLock) showAfter = !quitting && !IsLinkedLocked();
     if (showAfter) RaiseShow();
    }
   } finally {
    if (releaseBusyManually) {
     lock (stateLock) { busy = false; }
     Publish();
    }
   }
  }

  internal async Task TestDisplayAsync() {
   Bridge.Snapshot before;
   CancellationToken ct;
   lock (stateLock) {
    if (quitting || confirming || busy || testingDisplay || stoppingRoute || closingSkydive) return;
    before = current;
    confirming = true;
    offeredStart = null;
    ct = opCts.Token;
   }
   try {
    before = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    if (!DesktopCheck.CanProbe(before)) { Publish(); return; }
    if (!prompt.ConfirmTestDisplay()) return;
    lock (stateLock) {
     testingDisplay = true;
     display = DesktopCheck.Kind.Checking;
     notice = "";
    }
    Publish();
    DesktopCheck.Kind result = await Task.Run(() => sys.RunDisplayProbe(ct)).ConfigureAwait(false);
    Inputs.Summary fresh = await CurrentInputAsync().ConfigureAwait(false);
    Bridge.Snapshot after = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    CheckedStart offer;
    lock (stateLock) {
     current = after;
     display = DesktopCheck.CanProbe(after) ? result : DesktopCheck.Kind.Untested;
     displayAt = sys.LocalNow();
     offer = CheckedStart.Offer(before, after, display, fresh.owners);
     offeredStart = offer;
    }
    SafeLog("manual desktop interface check " + result + " retry=" + (offer != null));
   } catch {
    lock (stateLock) {
     display = DesktopCheck.Kind.Unknown;
     offeredStart = null;
    }
   } finally {
    lock (stateLock) {
     confirming = false;
     testingDisplay = false;
    }
    Publish();
   }
  }

  internal async Task DisconnectVoiceAsync() {
   int pid;
   Relay relay;
   Relay.VoiceStatus selected;
   lock (stateLock) {
    if (confirming || busy || quitting || stoppingRoute || closingSkydive) return;
    if (!IsLinkedLocked() || !current.Single(lastId)) return;
    pid = lastId;
    relay = route.Gate;
    selected = relay.ReadVoice(pid);
    voiceNotice = "";
    if (selected.Count == 0) {
     voiceNotice = "当前没有可断开的语音 TCP 连接。";
     voiceNoticeUntil = sys.UtcNow().AddSeconds(8);
     Publish();
     return;
    }
    confirming = true;
   }
   try {
    if (!prompt.ConfirmDisconnectVoice(selected.Count)) return;
    bool stillSame;
    lock (stateLock) stillSame = IsLinkedLocked() && route.Gate == relay;
    if (!stillSame) {
     lock (stateLock) { voiceNotice = "连接已变化，未断开。"; }
     return;
    }
    int removed = await Task.Run(() => sys.Inspect().Single(pid) ? relay.DisconnectVoice(selected, pid) : 0).ConfigureAwait(false);
    SafeLog("user disconnected voice TCP channels=" + removed);
    lock (stateLock) {
     voiceNotice = removed > 0
      ? "已断开 " + removed + " 条语音连接。请在 Skydive 点 Retry 或麦克风重新连接。"
      : "原连接已结束或会话已变化，保留当前连接。";
    }
   } catch {
    lock (stateLock) { voiceNotice = "未能确认断开结果，请核对当前连接。"; }
   } finally {
    lock (stateLock) {
     confirming = false;
     voiceNoticeUntil = sys.UtcNow().AddSeconds(10);
    }
    Publish();
   }
  }

  internal async Task StopSkydiveAsync() {
   int id;
   Relay activeRelay;
   CancellationToken ct;
   lock (stateLock) {
    if (confirming || busy || quitting || stoppingRoute || closingSkydive) return;
    confirming = true;
    ct = opCts.Token;
   }
   try {
    var snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    lock (stateLock) {
     current = snap;
     if (!snap.Known || snap.Sky.Count != 1) return;
     id = snap.Sky[0];
     activeRelay = IsLinkedLocked() ? route.Gate : null;
     closingSkydive = true;
    }
    Publish();
    string outcome = await sys.StopSessionAsync(
     id,
     () => {
      if (activeRelay != null) {
       int dropped = activeRelay.ReleaseForPid(id, "closing");
       if (dropped > 0) SafeLog("released voice channels before closing Skydive count=" + dropped);
      }
     },
     () => prompt.ConfirmGracefulClose(id),
     () => prompt.ConfirmForceClose(id),
     ct).ConfigureAwait(false);
    if (outcome == "graceful" || outcome == "forced") {
     var afterSnap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
     lock (stateLock) {
      current = afterSnap;
      notice = outcome == "graceful"
       ? "Skydive 已正常退出。ChatGPT 保持运行。"
       : "已结束该轮 Skydive。ChatGPT 保持运行。";
     }
     SafeLog(outcome == "graceful"
      ? "user closed Skydive gracefully " + id
      : "user force-stopped Skydive " + id);
    }
   } catch (Exception e) {
    prompt.ShowInfo("未结束进程", e.Message);
   } finally {
    lock (stateLock) {
     confirming = false;
     closingSkydive = false;
    }
    Publish();
   }
  }

  internal async Task<bool> EndRouteAsync() {
   IRouteEngine pending;
   lock (stateLock) {
    if (route == null) return true;
    if (stoppingRoute) return false;
    stoppingRoute = true;
    pending = route;
   }
   Publish();
   try {
    bool done = await Task.Run(() => pending.Stop()).ConfigureAwait(false);
    lock (stateLock) {
     if (done) {
      if (route == pending) route = null;
      flow.Clear(0);
     }
    }
    return done;
   } catch (Exception e) {
    SafeLog("close helper " + e.GetType().Name);
    return false;
   } finally {
    lock (stateLock) { stoppingRoute = false; }
    Publish();
   }
  }

  internal async Task ShutdownAsync(bool interactive) {
   bool askDriver = false;
   bool activeSky = false;
   bool needEndRoute = false;
   CancellationToken ct;

   lock (stateLock) {
    if (confirming || quitting || stoppingRoute) return;
    if (warmup != null) {
     warmup.Cancel(true, interactive);
     return;
    }
    if (busy) {
     if (interactive) { RaiseShow(); return; }
     try { opCts.Cancel(); } catch { }
     return;
    }
    needEndRoute = route != null && route.Alive;
    confirming = true;
    ct = opCts.Token;
   }

   bool stopDriver = false;
   bool proceeded = false;
   bool abortedForRunningSky = false;
   try {
    var snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
    activeSky = needEndRoute && snap.Sky.Count != 0;
    if (interactive && activeSky && snap.Known && snap.Sky.Count == 1) {
     int skyPid = snap.Sky[0];
     CloseBeforeQuitChoice preChoice = prompt.ConfirmCloseSkydiveBeforeQuit(skyPid);
     if (preChoice == CloseBeforeQuitChoice.Cancel) return;
     if (preChoice == CloseBeforeQuitChoice.CloseSkydiveFirst) {
      Relay activeRelay;
      lock (stateLock) {
       activeRelay = IsLinkedLocked() ? route.Gate : null;
       closingSkydive = true;
      }
      Publish();
      if (activeRelay != null) {
       int dropped = activeRelay.ReleaseForPid(skyPid, "closing");
       if (dropped > 0) SafeLog("released voice channels before launcher shutdown count=" + dropped);
      }
      Bridge.GracefulCloseResult gres;
      try {
       gres = await sys.CloseGracefullyAsync(skyPid, 5000, ct).ConfigureAwait(false);
      } catch {
       gres = Bridge.GracefulCloseResult.StillRunning;
      }
      snap = await Task.Run(() => sys.Inspect()).ConfigureAwait(false);
      lock (stateLock) {
       current = snap;
       TrackExitingLocked(current);
       closingSkydive = false;
      }
      if (gres == Bridge.GracefulCloseResult.ExitedCleanly || snap.Sky.Count == 0) {
       SafeLog("closed Skydive gracefully before launcher shutdown");
       activeSky = false;
      } else {
       abortedForRunningSky = true;
      }
     }
    }
    if (abortedForRunningSky) {
     prompt.ShowInfo("退出已取消", "Skydive 尚未完全退出。为避免产生残留进程，已取消退出启动器；请先在 Skydive 内退出，或点「关闭 Skydive…」后再退出。");
     return;
    }
    askDriver = interactive && await Task.Run(() => sys.QueryDriver() == DriverCleanup.Kind.Own).ConfigureAwait(false);
    if (askDriver || activeSky) {
     ShutdownChoice choice = prompt.ConfirmShutdown(askDriver, activeSky);
     if (choice == ShutdownChoice.Cancel) return;
     stopDriver = choice == ShutdownChoice.StopRouteAndDriver;
    }
    proceeded = true;
   } finally {
    lock (stateLock) {
     confirming = false;
     closingSkydive = false;
    }
   }

   if (!proceeded) return;
   if (!(await EndRouteAsync().ConfigureAwait(false))) {
    lock (stateLock) { notice = "分流组件仍在运行，请先退出本次 ProxyBridge_CLI，再退出启动器。"; }
    RaiseShow();
    Publish();
    return;
   }
   lock (stateLock) {
    quitting = true;
    try { opCts.Cancel(); } catch { }
   }
   Publish();
   if (stopDriver) {
    var msg = await Task.Run(() => sys.StopDriverAfterConsent()).ConfigureAwait(false);
    SafeLog(msg == null ? "temporary driver stopped" : "driver stop unconfirmed");
    if (msg != null) prompt.ShowInfo("退出 Skydive 启动器", msg);
   }
   SafeLog("tray exit");
   RaiseShutdown();
  }

  internal void EmergencyStopRoute() {
   IRouteEngine pending;
   lock (stateLock) {
    quitting = true;
    try { opCts.Cancel(); } catch { }
    pending = route;
    route = null;
   }
   if (pending != null) {
    try { pending.Stop(); } catch { }
   }
  }

  internal LauncherViewModel BuildViewModel() {
   var vm = new LauncherViewModel();
   string stateChangedLog = null;
   lock (stateLock) {
    bool sky = current.Sky.Count > 0, gpt = current.Gpt.Count > 0;
    int id = current.Known && current.Sky.Count == 1 ? current.Sky[0] : 0;
    bool linked = IsLinkedLocked();
    bool frozen = id > 0 && health.Stalled;
    var voice = linked && id > 0 ? route.Gate.ReadVoice(id) : null;
    bool canDrop = voice != null && voice.Count > 0;
    bool voiceReply = canDrop && voice.seconds >= 0;
    bool voiceAttempt = linked && id > 0 && route.Gate.voiceAttempts > mediaBase;
    int staleMic = mic.owners == null ? 0 : mic.owners.Stale(current);
    bool pending = current.PauseLaunch;
    bool stuckExiting = IsStuckExitingLocked();
    bool canRetry = offeredStart != null;
    bool unavailable = display == DesktopCheck.Kind.Busy && !sky;
    bool available = !busy && !confirming && !stoppingRoute && !quitting && !closingSkydive;

    vm.WhenText = whenText;
    vm.ProxyText = proxyRoute;
    vm.NetText = netMessage;
    vm.NetSeverity = !netChecked ? Severity.Muted : (healthy ? Severity.Good : Severity.Warn);
    vm.CheckEnabled = !probing && !quitting;

    vm.WindowReplyText = id == 0 && sky ? "无法确认当前会话" : health.Text;
    vm.WindowReplySeverity = health.Delayed ? Severity.Warn : Severity.Muted;

    vm.VoiceText = !sky ? "暂无会话" : voice == null ? "未接管" : canDrop ? voice.Text : voiceAttempt ? "TCP 已断开" : "暂无 TCP 连接";
    vm.VoiceToolTip = canDrop ? voice.Detail : "只统计经过本机中继的语音 TCP 连接。语音也可能走 UDP。";
    vm.VoiceSeverity = voiceReply && voice.seconds < 10 ? Severity.Good : Severity.Muted;

    vm.MicText = mic.Text;
    vm.MicSeverity = mic.Unavailable || mic.delayed ? Severity.Warn : (mic.count > 0 ? Severity.Good : Severity.Muted);
    vm.SessionUseText = mic.count == 0 ? "没有可用输入" : (mic.owners != null ? mic.owners.Text(current) : (readingAudio ? "正在核对…" : "暂时无法确认"));
    vm.SessionUseSeverity = staleMic > 0 ? Severity.Warn : Severity.Muted;

    vm.DesktopStatusText = current.CompanionText;
    vm.DesktopStatusToolTip = current.CompanionHint;
    vm.DisplayResultText = DesktopCheck.Text(display);
    vm.DisplayResultSeverity = display == DesktopCheck.Kind.Ready ? Severity.Good : (display == DesktopCheck.Kind.Untested ? Severity.Muted : Severity.Warn);

    vm.GptText = !current.Known ? "状态未知" : (gpt ? "已运行  ·  PID " + current.Gpt.First() : "未打开");
    vm.GptSeverity = gpt ? Severity.Good : Severity.Muted;
    vm.AccessText = String.IsNullOrEmpty(accessText) ? "待核对" : accessText;
    vm.AccessSeverity = vm.AccessText.Contains("已拒绝") ? Severity.Warn : Severity.Muted;

    vm.EngineText = stoppingRoute ? "正在关闭" : (linked ? "Skydive 规则  ·  便携模式" : (route != null && route.Alive ? "正在确认组件" : "未启用"));
    vm.EngineSeverity = linked ? Severity.Good : Severity.Muted;

    vm.FlowText = current.Sky.Count > 1 ? "多个活动实例，暂停判断"
     : !current.Known ? "正在核对进程"
     : id > 0 && !linked ? "PID " + id + "  ·  " + flow.Text
     : id == 0 && current.Exiting.Count > 0 ? "已关窗口  ·  " + current.Exiting.Count + " 个进程退出中"
     : flow.Text;
    vm.FlowSeverity = pending ? Severity.Warn : (flow.Through ? Severity.Good : (flow.Waiting ? Severity.Warn : Severity.Muted));

    vm.SetupText = SetupState.Describe(setupDetail.state);
    string setupLocText = setupDetail.location == SetupState.LocationKind.Standard ? "标准目录"
     : setupDetail.location == SetupState.LocationKind.PackageCache ? "应用缓存目录"
     : setupDetail.location == SetupState.LocationKind.LoginMismatchFallback ? "登录名兼容目录"
     : setupDetail.location == SetupState.LocationKind.MultipleConsistent ? "多份一致记录"
     : setupDetail.location == SetupState.LocationKind.Ambiguous ? "存在冲突记录"
     : "未定位到记录";
    vm.SetupToolTip = "只读检查 Skydive 在本机保存的引导状态（来源：" + setupLocText + (setupDetail.loginDiffers ? "，登录名与目录名不同" : "") + "）。不代替你点击同意或授予权限。";
    vm.SetupSeverity = setupDetail.state == SetupState.Kind.Saved ? Severity.Good : (setupDetail.state == SetupState.Kind.Unknown ? Severity.Muted : Severity.Warn);

    if (quitting) { vm.Phase = LauncherPhase.ShuttingDown; vm.StateText = "正在退出"; }
    else if (stoppingRoute) { vm.Phase = LauncherPhase.StoppingRoute; vm.StateText = "正在关闭"; }
    else if (closingSkydive) { vm.Phase = LauncherPhase.ClosingSkydive; vm.StateText = "正在结束"; }
    else if (busy && warmup != null) { vm.Phase = LauncherPhase.WarmingHost; vm.StateText = "正在打开"; }
    else if (busy && route != null && !route.Running) { vm.Phase = LauncherPhase.StartingRoute; vm.StateText = "正在打开"; }
    else if (busy) { vm.Phase = LauncherPhase.ActivatingSkydive; vm.StateText = "正在打开"; }
    else if (testingDisplay) { vm.Phase = LauncherPhase.TestingDisplay; vm.StateText = "正在检测"; }
    else if (staleMic > 0) { vm.Phase = LauncherPhase.StaleMicHolding; vm.StateText = "旧会话占麦克风"; }
    else if (frozen) { vm.Phase = LauncherPhase.StalledWindow; vm.StateText = "浮窗无响应"; }
    else if (!current.Known) { vm.Phase = LauncherPhase.UnknownState; vm.StateText = "状态未知"; }
    else if (unavailable) { vm.Phase = LauncherPhase.CaptureUnavailable; vm.StateText = "捕获暂不可用"; }
    else if (canRetry) { vm.Phase = LauncherPhase.ReadyForCheckedRetry; vm.StateText = "可手动试开"; }
    else if (stuckExiting) { vm.Phase = LauncherPhase.StuckExiting; vm.StateText = "旧进程内核挂起"; }
    else if (pending) { vm.Phase = LauncherPhase.PendingExit; vm.StateText = "旧进程未释放"; }
    else if (current.Sky.Count > 1) { vm.Phase = LauncherPhase.MultipleSessions; vm.StateText = "多个实例"; }
    else if (sky && !linked) { vm.Phase = LauncherPhase.RunningDirect; vm.StateText = "已打开"; }
    else if (sky && linked) { vm.Phase = LauncherPhase.RunningRouted; vm.StateText = flow.Label; }
    else { vm.Phase = LauncherPhase.Idle; vm.StateText = flow.Label; }

    if (vm.StateText != lastState) {
     lastState = vm.StateText;
     stateChangedLog = "state " + vm.StateText;
    }

    vm.Dot = (frozen || pending || staleMic > 0 || unavailable) ? DotKind.Warn : (flow.Through ? DotKind.Good : DotKind.Idle);

    vm.HintText = busy ? progress
     : closingSkydive ? "正在请求 Skydive 正常关闭，如超时将再次询问是否强制结束。"
     : testingDisplay ? "正在检测主屏捕获接口和录音会话。不取画面、不开麦，不会自动启动应用。"
     : staleMic > 0 ? "建议关注：Windows 仍将 " + staleMic + " 个旧 Skydive 列为正在用麦克风。你仍可点「继续启动 Skydive」，但建议先将耳机静音。"
     : unavailable && pending ? "上次检测主屏捕获暂不可用（0x887A0022），控屏可能报错。仍可直接点「继续启动 Skydive」进入（建议用于语音或文字）。"
     : unavailable ? "上次检测主屏捕获暂不可用（0x887A0022）。建议先关闭其他录屏或共享再复测，但仍可直接点「继续启动 Skydive」。"
     : canRetry ? "旧进程还在，但本次捕获接口可用且无旧录音占用。点「启动 Skydive」即可直接进入。"
     : pending && notice != "" ? notice
     : pending && display == DesktopCheck.Kind.Ready && current.Gpt.Count == 0 ? "主屏接口可用。可直接点「继续启动 Skydive」（会先提示打开 ChatGPT）。"
     : pending && display == DesktopCheck.Kind.Ready ? "主屏接口上次检测可用。可直接点「继续启动 Skydive」，或点「复查占用」再确认。"
     : stuckExiting ? LaunchRecovery.StuckHint
     : pending ? LaunchRecovery.Prompt(current.Exiting.Count)
     : voiceNotice != "" && sys.UtcNow() < voiceNoticeUntil ? voiceNotice
     : frozen && canDrop ? "浮窗连续多次未响应。可以先断开语音 TCP，再回到 Skydive 重试。仍无响应时可关闭本轮 Skydive。"
     : frozen ? "浮窗连续多次未响应。可先点「复查浮窗」，仍然卡住时选择「关闭 Skydive」。ChatGPT 会保留。"
     : notice != "" ? notice
     : !current.Known ? "无法核对进程，稍后将自动复查。"
     : current.Sky.Count > 1 ? "检测到多个活动会话，未打开新窗口。请在 Skydive 内退出不需要的会话。"
     : !gpt ? "ChatGPT 还没打开。启动时会先提示你，正常打开 ChatGPT 后再进入 Skydive。"
     : mic.delayed && sky ? "Windows 仍在查询录音设备。若刚切换耳机，请等设备就绪后再打开麦克风。"
     : mic.Unavailable && sky ? "Windows 暂无默认录音设备。请连接耳机后点 Retry，或选 Continue without voice 继续打字。"
     : !sky && linked ? "专用分流已就绪。重新打开 Skydive 会沿用本次分流，无需再次授权。"
     : !sky ? "ChatGPT 已打开。启动时只为 Skydive 分流，保留 GPT 当前连接。"
     : !linked ? "Skydive 正在运行。可直接返回当前窗口，或为新连接启用分流。现有连接会保留。"
     : voiceReply && voice.seconds >= 10 ? "语音 TCP 上次收到数据已有 " + voice.seconds + " 秒。静音时可能正常。一直没有回答时可断开语音后重试。"
     : voiceReply ? "语音 TCP 已收到数据。若说话后一直没反应，可尝试断开语音连接，再在 Skydive 内重试。"
     : canDrop ? "语音 TCP 正在等待回包。若一直没有回答，可断开语音连接后重试。"
     : flow.Through ? "已收到 Skydive 主站的加密握手响应。请用一条文字回复和一次语音分别确认实际体验。"
     : flow.Waiting ? "Skydive 已进入专用端口，但尚未完成转发。请检查 Clash 线路。"
     : "正在等待 Skydive 主站响应。若有设置或用量提示，请先查看提示。";

    vm.OpenText = warmup != null ? "取消启动"
     : busy ? "正在打开…"
     : canRetry ? "启动 Skydive"
     : !current.Known ? "复查状态"
     : pending || unavailable ? LaunchRecovery.ContinueText
     : health.Delayed ? "复查浮窗"
     : sky ? "返回 Skydive"
     : "启动 Skydive";

    vm.OpenToolTip = warmup != null ? "仅取消后续启动，保留 ChatGPT。"
     : pending || unavailable ? "跳过旧进程/捕获告警，直接尝试启动新会话（建议方便时重启清理）。"
     : null;

    vm.NoteText = frozen ? "断开语音可能中断本轮通话。强制结束 Skydive 会丢失未保存任务且可能保留系统占用。"
     : staleMic > 0 ? "启动器不会自动重启音频服务；若持续占用且无通话，可在方便时重启 Windows Audio 或重启系统。"
     : unavailable ? "Windows 返回 0x887A0022。浮层或远程工具在运行，不代表它们就是占用者。"
     : canRetry ? "本次检测只确认接口可以申请，不保证 Skydive 能控制屏幕。"
     : stuckExiting ? LaunchRecovery.StuckSummary(current)
     : pending && recheckedAt != DateTime.MinValue ? recheckedAt.ToString("HH:mm:ss") + " 已复查。可直接点「继续启动 Skydive」，也可先点「检测捕获…」核对接口。"
     : pending ? LaunchRecovery.Reminder
     : canDrop ? voice.Detail
     : current.Exiting.Count > 0 ? "另有 " + current.Exiting.Count + " 个旧进程尚未释放。保留当前会话，不重复开启。"
     : !probing ? (healthy ? "网站可用，屏幕捕获和语音仍需单独确认。" : "网站检测只验证本机代理。它不能保证 Skydive 会话或语音正常。")
     : "检测沿用 Windows 系统代理，不会更改 Clash、路由或权限。";

    vm.TestDisplayEnabled = available && DesktopCheck.CanProbe(current);
    vm.OpenEnabled = warmup != null ? !warmup.Cancelled : (available && current.Sky.Count <= 1);
    vm.RetryEnabled = available;
    vm.RetryText = CanAttachLocked() ? "启用分流" : (pending || !current.Known ? LaunchRecovery.ActionText : "分流说明");
    vm.RetryToolTip = CanAttachLocked() ? "保留当前窗口，只对后续新连接使用分流。需要管理员确认。"
     : (pending || !current.Known ? "只复查进程、录音和引导状态，不启动 Skydive。" : "查看分流范围和使用说明。");
    vm.DropVoiceEnabled = canDrop && available;
    vm.StopEnabled = current.Single(id) && available;
    vm.StopText = "关闭 Skydive…";
    vm.QuitEnabled = available || (warmup != null && !warmup.Cancelled);
    vm.TrayText = "Skydive 启动器 · " + vm.StateText + (probing ? " · 检查中" : (healthy ? " · 网站可访问" : " · 网站待检查"));
   }
   if (stateChangedLog != null) SafeLog(stateChangedLog);
   return vm;
  }

  public void Dispose() {
   bool shouldDispose;
   lock (stateLock) {
    shouldDispose = !disposed;
    disposed = true;
   }
   if (!shouldDispose) return;
   EmergencyStopRoute();
   try { opCts.Dispose(); } catch { }
  }
 }
}
