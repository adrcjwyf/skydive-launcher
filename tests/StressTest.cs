using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SkyLaunch;

// Comprehensive offline scenario & 120-cycle stress harness.
// Uses ONLY loopback sockets and fake system adapters. Never touches ChatGPT,
// Skydive, WinDivert, DXGI capture, microphone devices, or global network state.
class StressTest {
 static void Assert(bool pass, string name) {
  if (!pass) throw new Exception(name);
  Console.WriteLine("OK " + name);
 }

 static bool HasLog(List<string> logs, string needle) {
  lock (logs) return logs.Any(l => l.Contains(needle));
 }

 sealed class FakeRouteEngine : IRouteEngine {
  readonly int upstreamPort;
  readonly Func<int, int> resolver;
  readonly Action<string> logger;
  Relay relay;
  bool alive;
  bool running;
  int pid;
  int stopCalls;

  internal bool FailStart;
  internal bool DieOnDemand;
  internal int StopCalls { get { return Volatile.Read(ref stopCalls); } }

  internal FakeRouteEngine(int upstream, Func<int, int> resolve, Action<string> log, int fakePid) {
   upstreamPort = upstream;
   resolver = resolve;
   logger = log;
   pid = fakePid;
  }

  public bool Running { get { return running; } }
  public bool Alive { get { return alive && !DieOnDemand; } }
  public int Pid { get { return pid; } }
  public int Upstream { get { return upstreamPort; } }
  public Relay Gate { get { return relay; } }

  public Task StartAsync(int existing, CheckedStart check, CancellationToken ct) {
   ct.ThrowIfCancellationRequested();
   if (FailStart) throw new IOException("simulated route start failure");
   relay = new Relay(0, upstreamPort, resolver, logger, 64, 500);
   alive = true;
   running = true;
   return Task.FromResult(0);
  }

  public bool Stop() {
   Interlocked.Increment(ref stopCalls);
   running = false;
   alive = false;
   if (relay != null) {
    relay.Dispose();
    relay = null;
   }
   return true;
  }

  public void Dispose() { Stop(); }
 }

 sealed class FakePrompt : IUserPrompt {
  internal bool OpenGpt = true;
  internal bool Attach = true;
  internal bool TestDisplay = true;
  internal bool DropVoice = true;
  internal bool GracefulClose = true;
  internal bool ForceClose = false;
  internal ShutdownChoice Shutdown = ShutdownChoice.StopRouteOnly;
  internal CloseBeforeQuitChoice CloseBeforeQuit = CloseBeforeQuitChoice.CloseSkydiveFirst;
  internal bool ContinueWithExiting = false;
  internal int AdvicePromptCount;
  internal ExitingAdvice LastAdvice;
  internal int BalloonCount;
  internal int InfoCount;
  internal int OptionsCount;
  internal string LastBalloon = "";

  public bool ConfirmOpenChatGpt() { return OpenGpt; }
  public bool ConfirmAttachRoute() { return Attach; }
  public bool ConfirmTestDisplay() { return TestDisplay; }
  public bool ConfirmDisconnectVoice(int count) { return DropVoice; }
  public bool ConfirmGracefulClose(int pid) { return GracefulClose; }
  public bool ConfirmForceClose(int pid) { return ForceClose; }
  public ShutdownChoice ConfirmShutdown(bool askDriver, bool activeSky) { return Shutdown; }
  public CloseBeforeQuitChoice ConfirmCloseSkydiveBeforeQuit(int pid) { return CloseBeforeQuit; }
  public bool ConfirmLaunchWithAdvice(ExitingAdvice advice) {
   Interlocked.Increment(ref AdvicePromptCount);
   LastAdvice = advice;
   return ContinueWithExiting;
  }
  public void ShowInfo(string title, string message) { Interlocked.Increment(ref InfoCount); }
  public void ShowOptions() { Interlocked.Increment(ref OptionsCount); }
  public void ShowBalloon(string title, string message, bool warning) {
   Interlocked.Increment(ref BalloonCount);
   LastBalloon = title;
  }
 }

 sealed class FakeSystem : ISystemAdapter {
  readonly object gate = new object();
  internal Bridge.Snapshot Snap = new Bridge.Snapshot();
  internal string ProxyVer = "1|127.0.0.1:18080";
  internal int ProxyPort = 18080;
  internal bool ProxyPortThrows;
  internal Bridge.Result ProbeResult = new Bridge.Result { Port = 18080, Route = "本机代理  ·  18080", Status = 200, Message = "可访问  ·  HTTP 200  ·  12 ms" };
  internal Inputs.Summary Mic = new Inputs.Summary { count = 1, comms = true, normal = true, endpointHash = "aaaa1111", owners = new RecordingOwners { complete = true } };
  internal int MicDelayMs;
  internal SetupState.Detail Setup = new SetupState.Detail { state = SetupState.Kind.Saved, location = SetupState.LocationKind.LoginMismatchFallback, loginDiffers = true };
  internal Sockets.Row[] TcpRows = new Sockets.Row[0];
  internal WindowHealth.Sample WindowSample = new WindowHealth.Sample(WindowHealth.State.Responsive, 7, 10);
  internal DesktopCheck.Kind DisplayKind = DesktopCheck.Kind.Ready;
  internal DriverCleanup.Kind Driver = DriverCleanup.Kind.Missing;
  internal int UpstreamEchoPort;
  internal bool AutoSpawnSkyOnActivate = true;
  internal bool AutoSpawnGptOnActivate = true;
  internal bool ReturnOk = true;
  internal bool NextRouteFail;
  internal Bridge.GracefulCloseResult GracefulOutcome = Bridge.GracefulCloseResult.ExitedCleanly;

  internal int ActivateGptCalls;
  internal int ActivateSkyCalls;
  internal int InspectCalls;
  internal int AccessCalls;
  internal int InputCalls;
  internal int SetupCalls;
  internal int SocketCalls;
  internal int ReturnCalls;
  internal int RouteCreateCalls;
  internal int FakePidSeed = 50000;
  internal FakeRouteEngine LastRoute;
  DateTime fakeUtc = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
  long fakeMs = 1000;

  internal void SetGpt(int pid, long ageMs, bool companion) {
   lock (gate) {
    Snap = new Bridge.Snapshot { HostCreated = 100000 + pid, GptAgeMs = ageMs, DesktopComponentSeen = companion };
    if (pid > 0) Snap.Gpt.Add(pid);
   }
  }

  internal void SetSky(int gptPid, int skyPid, long skyCreated = 200000) {
   lock (gate) {
    var s = new Bridge.Snapshot { HostCreated = 100000 + gptPid, GptAgeMs = 30000, DesktopComponentSeen = true };
    if (gptPid > 0) s.Gpt.Add(gptPid);
    if (skyPid > 0) s.RecordSky(skyPid, true, true, 259, skyCreated, 8);
    Snap = s;
   }
  }

  internal void AddExiting(int pid, long created, uint exitCode = 1, uint threads = 2) {
   lock (gate) {
    Snap.RecordSky(pid, true, true, exitCode, created, threads);
   }
  }

  public Bridge.Snapshot Inspect() {
   Interlocked.Increment(ref InspectCalls);
   lock (gate) return Snap;
  }

  public string ProxyVersion() { lock (gate) return ProxyVer; }

  public int ResolveProxyPort() {
   lock (gate) {
    if (ProxyPortThrows) throw new IOException("系统代理未开启。请先检查 Clash。");
    return ProxyPort;
   }
  }

  public Bridge.Result ProbeProxy(CancellationToken ct) {
   lock (gate) return ProbeResult;
  }

  public string ReadAccess() { Interlocked.Increment(ref AccessCalls); return "录屏 允许   ·   麦克风 允许"; }

  public Inputs.Summary ReadInputs() {
   Interlocked.Increment(ref InputCalls);
   int d;
   lock (gate) d = MicDelayMs;
   if (d > 0) Thread.Sleep(d);
   lock (gate) return Mic;
  }

  public SetupState.Detail ReadSetup() { Interlocked.Increment(ref SetupCalls); lock (gate) return Setup; }
  public Sockets.Row[] ReadSockets() { Interlocked.Increment(ref SocketCalls); lock (gate) return TcpRows; }
  public WindowHealth.Sample CheckVisibleWindow(int pid) { lock (gate) return WindowSample; }

  public string Activate(bool main) {
   if (main) {
    Interlocked.Increment(ref ActivateGptCalls);
    if (AutoSpawnGptOnActivate) SetGpt(1001, 30000, true);
    return "fake gpt activate";
   }
   Interlocked.Increment(ref ActivateSkyCalls);
   if (AutoSpawnSkyOnActivate) {
    lock (gate) {
     int gpt = Snap.Gpt.Count > 0 ? Snap.Gpt[0] : 1001;
     int skyPid = Interlocked.Increment(ref FakePidSeed);
     var s = new Bridge.Snapshot { HostCreated = Snap.HostCreated > 0 ? Snap.HostCreated : 100000 + gpt, GptAgeMs = 30000, DesktopComponentSeen = true };
     s.Gpt.Add(gpt);
     foreach (var ex in Snap.ExitingDetails) s.RecordSky(ex.pid, true, true, ex.exitCode, ex.created, ex.threads);
     s.RecordSky(skyPid, true, true, 259, 300000 + skyPid, 8);
     Snap = s;
    }
   }
   return "fake sky activate";
  }

  public bool ReturnToSession(int pid) { Interlocked.Increment(ref ReturnCalls); return ReturnOk; }

  public Task<Bridge.GracefulCloseResult> CloseGracefullyAsync(int pid, int timeoutMs, CancellationToken ct) {
   if (GracefulOutcome == Bridge.GracefulCloseResult.ExitedCleanly) {
    lock (gate) {
     int gpt = Snap.Gpt.Count > 0 ? Snap.Gpt[0] : 0;
     SetGpt(gpt, 30000, true);
    }
   }
   return Task.FromResult(GracefulOutcome);
  }

  public Task<string> StopSessionAsync(int pid, Action beforeClose, Func<bool> confirmGraceful, Func<bool> confirmForce, CancellationToken ct) {
   if (!confirmGraceful()) return Task.FromResult<string>(null);
   if (beforeClose != null) beforeClose();
   if (GracefulOutcome == Bridge.GracefulCloseResult.ExitedCleanly) {
    lock (gate) {
     int gpt = Snap.Gpt.Count > 0 ? Snap.Gpt[0] : 0;
     SetGpt(gpt, 30000, true);
    }
    return Task.FromResult("graceful");
   }
   if (!confirmForce()) return Task.FromResult<string>(null);
   lock (gate) {
    int gpt = Snap.Gpt.Count > 0 ? Snap.Gpt[0] : 0;
    SetGpt(gpt, 30000, true);
   }
   return Task.FromResult("forced");
  }

  public DesktopCheck.Kind RunDisplayProbe(CancellationToken ct) { lock (gate) return DisplayKind; }
  public DriverCleanup.Kind QueryDriver() { lock (gate) return Driver; }
  public string StopDriverAfterConsent() { return null; }

  internal int ActiveSkyOrSelfPid() {
   lock (gate) {
    return Snap.Sky.Count == 1 ? Snap.Sky[0] : Process.GetCurrentProcess().Id;
   }
  }

  public IRouteEngine CreateRoute(Action<string> logger) {
   Interlocked.Increment(ref RouteCreateCalls);
   var engine = new FakeRouteEngine(UpstreamEchoPort, p => p == Process.GetCurrentProcess().Id ? ActiveSkyOrSelfPid() : 0, logger, 88000 + RouteCreateCalls);
   engine.FailStart = NextRouteFail;
   NextRouteFail = false;
   LastRoute = engine;
   return engine;
  }

  public long NowMs() { return Interlocked.Add(ref fakeMs, 50); }
  public DateTime UtcNow() { lock (gate) { fakeUtc = fakeUtc.AddSeconds(10); return fakeUtc; } }
  public DateTime LocalNow() { return DateTime.Now; }
 }

 static FakeSystem MakeSystem(int echoPort) {
  return new FakeSystem {
   UpstreamEchoPort = echoPort,
   ProxyPort = echoPort,
   ProxyVer = "1|127.0.0.1:" + echoPort,
   ProbeResult = new Bridge.Result {
    Port = echoPort,
    Route = "本机代理  ·  " + echoPort,
    Status = 200,
    Message = "可访问  ·  HTTP 200  ·  12 ms"
   }
  };
 }

 static LauncherController MakeController(FakeSystem sys, FakePrompt prompt, List<string> logs) {
  var c = new LauncherController(sys, prompt, msg => { lock (logs) logs.Add(msg); });
  c.ActivationPollCount = 8;
  c.ActivationPollDelayMs = 5;
  c.WarmupPollDelayMs = 5;
  c.WarmupTimeoutMs = 500;
  c.ExitCheckDelayMs = 15;
  c.ExitRecheckDelayMs = 15;
  c.AudioSlowMs = 40;
  c.AudioCooldownSec = 0;
  c.SetupCooldownSec = 0;
  c.WindowCooldownMs = 0;
  c.RouteStartDelayMs = 0;
  c.LaunchDebounceMs = 0;
  return c;
 }

 static TcpListener StartLoopbackEchoServer(CancellationToken ct, out Task serverTask) {
  var listener = new TcpListener(IPAddress.Loopback, 0);
  listener.Start(64);
  serverTask = Task.Run(async () => {
   while (!ct.IsCancellationRequested) {
    try {
     var peer = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
     var ignored = Task.Run(async () => {
      try {
       using (peer) {
        peer.NoDelay = true;
        var s = peer.GetStream();
        var head = new byte[512];
        int total = 0;
        bool done = false;
        while (!done && total < head.Length) {
         int n = await s.ReadAsync(head, total, head.Length - total, ct).ConfigureAwait(false);
         if (n <= 0) return;
         total += n;
         for (int i = Math.Max(3, total - n); i < total; i++) {
          if (head[i - 3] == 13 && head[i - 2] == 10 && head[i - 1] == 13 && head[i] == 10) { done = true; break; }
         }
        }
        byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n");
        await s.WriteAsync(ok, 0, ok.Length, ct).ConfigureAwait(false);
        var buf = new byte[256];
        while (!ct.IsCancellationRequested) {
         int n = await s.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
         if (n <= 0) return;
         await s.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
        }
       }
      } catch { }
     });
    } catch {
     if (ct.IsCancellationRequested) return;
    }
   }
  });
  return listener;
 }

 static TcpClient ConnectVoiceAndEcho(Relay relay, byte payload) {
  var c = new TcpClient("127.0.0.1", relay.port);
  c.ReceiveTimeout = 3000;
  c.NoDelay = true;
  var s = c.GetStream();
  s.Write(new byte[] { 5, 1, 0 }, 0, 3);
  var gr = new byte[2];
  if (s.Read(gr, 0, 2) != 2 || gr[1] != 0) throw new IOException("SOCKS greeting failed");
  var req = new byte[] { 5, 1, 0, 1, 102, 37, 57, 54, 1, 187 };
  s.Write(req, 0, req.Length);
  var rep = new byte[10];
  int off = 0;
  while (off < 10) { int n = s.Read(rep, off, 10 - off); if (n <= 0) throw new IOException("short rep"); off += n; }
  if (rep[1] != 0) throw new IOException("SOCKS connect failed");
  s.WriteByte(payload);
  int echoed = s.ReadByte();
  if (echoed != payload) throw new IOException("voice echo mismatch");
  return c;
 }

 static int Main() {
  try {
   RunAllAsync().GetAwaiter().GetResult();
   return 0;
  } catch (Exception ex) {
   Console.Error.WriteLine("FAIL " + ex.GetBaseException().Message);
   return 2;
  }
 }

 static async Task RunAllAsync() {
  using (var serverCts = new CancellationTokenSource()) {
   Task serverTask;
   var echoServer = StartLoopbackEchoServer(serverCts.Token, out serverTask);
   int echoPort = ((IPEndPoint)echoServer.LocalEndpoint).Port;
   try {
    // Scenario 1: GPT not running -> prompts, opens, warms up, starts route & Skydive
    {
     var sys = MakeSystem(echoPort);
     var prompt = new FakePrompt { OpenGpt = true };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(sys.ActivateGptCalls == 1 && sys.ActivateSkyCalls == 1 && c.HasActiveRoute, "S1 GPT closed prompts, opens GPT, and starts Skydive");
     }
    }

    // Scenario 1b: GPT warmup cancellation preserves GPT and never activates Skydive
    {
     var sys = MakeSystem(echoPort);
     sys.AutoSpawnGptOnActivate = false;
     var prompt = new FakePrompt { OpenGpt = true };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      c.WarmupTimeoutMs = 5000;
      c.WarmupPollDelayMs = 20;
      var launchTask = c.LaunchAsync();
      await Task.Delay(60);
      await c.PrimaryActionAsync(); // cancel warmup
      await launchTask;
      Assert(sys.ActivateGptCalls == 1 && sys.ActivateSkyCalls == 0 && !c.HasActiveRoute, "S1b warmup cancel preserves GPT and skips Skydive activation");
     }
    }

    // Scenario 2: GPT already open -> reused without relaunching GPT
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(sys.ActivateGptCalls == 0 && sys.ActivateSkyCalls == 1 && c.HasActiveRoute, "S2 open GPT reused without restart");
     }
    }

    // Scenario 3: Skydive already running -> returns to existing window, optional attach
    {
     var sys = MakeSystem(echoPort);
     sys.SetSky(2002, 3003);
     var prompt = new FakePrompt { Attach = true };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(sys.ReturnCalls == 1 && sys.ActivateSkyCalls == 0, "S3 running Skydive returns to existing window");
      await c.RefreshAsync(true, true);
      await c.SecondaryActionAsync();
      Assert(c.HasActiveRoute && sys.ActivateSkyCalls == 0, "S3b attach route enables routing without relaunching");
     }
    }

    // Scenario 4, 4b, 4c, 4d: Dead/exiting zombies advise rather than hard-block
    {
     var sys = MakeSystem(echoPort);
     sys.DisplayKind = DesktopCheck.Kind.Busy;
     sys.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sys.AddExiting(4000 + i, 5000 + i, 1, 2);
     var prompt = new FakePrompt { ContinueWithExiting = false };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(sys.ActivateSkyCalls == 0 && c.CurrentPhase == LauncherPhase.PendingExit && prompt.AdvicePromptCount == 1, "S4 five stale zombies advise and respect user decline");
      prompt.ContinueWithExiting = true;
      await c.LaunchAsync();
      Assert(sys.ActivateSkyCalls == 1 && c.HasActiveRoute && prompt.AdvicePromptCount == 2, "S4 accepting advisory lets user launch past five stale zombies");
      // S4b: Clean exit of live session + repeat launch with same 5 exiting PIDs skips duplicate prompt
      sys.SetGpt(2002, 40000, true);
      for (int i = 0; i < 5; i++) sys.AddExiting(4000 + i, 5000 + i, 1, 2);
      await c.RefreshAsync(true, true);
      await c.EndRouteAsync();
      await c.LaunchAsync();
      Assert(sys.ActivateSkyCalls == 2 && c.HasActiveRoute && prompt.AdvicePromptCount == 2, "S4b same acknowledged exiting set skips duplicate prompt");
      // S4c: A 6th unexpected exiting PID re-prompts
      sys.SetGpt(2002, 40000, true);
      for (int i = 0; i < 6; i++) sys.AddExiting(4000 + i, 5000 + i, 1, 2);
      await c.RefreshAsync(true, true);
      await c.EndRouteAsync();
      prompt.ContinueWithExiting = false;
      await c.LaunchAsync();
      Assert(sys.ActivateSkyCalls == 2 && prompt.AdvicePromptCount == 3, "S4c new 6th exiting process triggers fresh advice prompt");
     }

     // S4d: GPT CLOSED + 5 dead zombies -> accepts advice, opens GPT, warms up without aborting, starts Skydive
     var sysClosed = MakeSystem(echoPort);
     for (int i = 0; i < 5; i++) sysClosed.AddExiting(4050 + i, 5050 + i, 1, 2);
     var promptClosed = new FakePrompt { ContinueWithExiting = true, OpenGpt = true };
     using (var c = MakeController(sysClosed, promptClosed, logs)) {
      await c.LaunchAsync();
      Assert(sysClosed.ActivateGptCalls == 1 && sysClosed.ActivateSkyCalls == 1 && c.HasActiveRoute && promptClosed.LastAdvice != null && promptClosed.LastAdvice.GptClosed, "S4d GPT closed with dead zombies opens GPT, warms up, and launches Skydive");
     }
    }

    // Scenario 10, 10b, 10c: Capture unavailable advises and still allows launch; Ready enables direct launch
    {
     var sys = MakeSystem(echoPort);
     sys.DisplayKind = DesktopCheck.Kind.Busy;
     sys.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sys.AddExiting(4000 + i, 5000 + i, 1, 2);
     var prompt = new FakePrompt { ContinueWithExiting = true };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.TestDisplayAsync();
      Assert(c.CurrentPhase == LauncherPhase.CaptureUnavailable, "S10 capture 0x887A0022 sets CaptureUnavailable");
      await c.PrimaryActionAsync();
      Assert(sys.ActivateSkyCalls == 1 && c.HasActiveRoute && prompt.AdvicePromptCount == 1, "S10 busy capture advises yet permits launch on consent");
     }
     var sysReady = MakeSystem(echoPort);
     sysReady.DisplayKind = DesktopCheck.Kind.Ready;
     sysReady.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sysReady.AddExiting(4000 + i, 5000 + i, 1, 2);
     var promptReady = new FakePrompt { ContinueWithExiting = false };
     using (var c = MakeController(sysReady, promptReady, logs)) {
      await c.TestDisplayAsync();
      Assert(c.CurrentPhase == LauncherPhase.ReadyForCheckedRetry, "S10b cleared capture + clean mic offers CheckedStart");
      await c.PrimaryActionAsync();
      Assert(sysReady.ActivateSkyCalls == 1 && c.HasActiveRoute, "S10c explicit CheckedStart launches once");
     }
    }

    // Scenario 6 & 7: Proxy unavailable fails cleanly; port change recycles idle route
    {
     var sys = MakeSystem(echoPort);
     sys.ProxyPortThrows = true;
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(!c.HasActiveRoute && sys.RouteCreateCalls == 0 && sys.ActivateSkyCalls == 0, "S7 unavailable proxy aborts launch without partial route");
      sys.ProxyPortThrows = false;
      sys.ProxyPort = echoPort;
      await c.LaunchAsync();
      Assert(c.HasActiveRoute, "S6 recovered proxy permits launch");
      // End Skydive cleanly and change Clash port -> idle refresh recycles route
      sys.SetGpt(2002, 40000, true);
      await c.RefreshAsync(true, true);
      sys.ProxyVer = "1|127.0.0.1:" + (echoPort + 1);
      sys.ProxyPort = echoPort + 1;
      await c.RefreshAsync(true, true);
      Assert(!c.HasActiveRoute && sys.LastRoute.StopCalls >= 1, "S6b Clash port change recycles idle route automatically");
     }
    }

    // Scenario 8: Mic disconnect (0 devs complete), endpoint hash switch, slow query recovery, stale mic balloon
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      sys.Mic = new Inputs.Summary { count = 0, owners = new RecordingOwners { complete = true } };
      await c.ReadAudioAsync(true);
      Assert(c.BuildViewModel().MicText.Contains("未检测到"), "S8 zero microphones detected cleanly");
      sys.Mic = new Inputs.Summary { count = 1, comms = true, normal = true, endpointHash = "hashA", owners = new RecordingOwners { complete = true } };
      await c.ReadAudioAsync(true);
      sys.Mic = new Inputs.Summary { count = 1, comms = true, normal = true, endpointHash = "hashB", owners = new RecordingOwners { complete = true } };
      await c.ReadAudioAsync(true);
      Assert(HasLog(logs, "audio capture endpoint changed"), "S8b endpoint hash switch logged without PII");
      sys.MicDelayMs = 120;
      await c.ReadAudioAsync(true);
      Assert(HasLog(logs, "audio endpoint query exceeded limit"), "S8c slow audio query detected and recovered");
      sys.MicDelayMs = 0;

      // Stale mic warning on exiting process
      sys.SetSky(2002, 7777, 999);
      await c.RefreshAsync(true, true);
      var staleOwners = new RecordingOwners { complete = true };
      staleOwners.Note(7777, 1, true);
      sys.Mic = new Inputs.Summary { count = 1, comms = true, normal = true, owners = staleOwners };
      sys.SetGpt(2002, 40000, true);
      sys.AddExiting(7777, 999, 1, 2);
      await c.RefreshAsync(true, true);
      await Task.Delay(120);
      Assert(prompt.BalloonCount >= 1, "S8d stale mic owner triggers warning balloon");
     }
    }

    // Scenario 9: Voice channel cleanup on clean exit AND pending exit
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      Assert(c.HasActiveRoute, "S9 route live");
      int activePid = c.Snapshot.Sky[0];
      using (var voice = ConnectVoiceAndEcho(sys.LastRoute.Gate, 42)) {
       // Simulate clean exit (not PauseLaunch)
       sys.SetGpt(2002, 40000, true);
       await c.RefreshAsync(true, true);
       Assert(SpinWait.SpinUntil(() => sys.LastRoute.Gate.ActiveConnections == 0, 2000), "S9 clean Skydive exit closes lingering voice TCP channel immediately");
      }
      Assert(activePid > 0, "S9 verified active PID");
     }
    }

    // Scenario 11: EmergencyStopRoute mid-voice tears down route & relay safely
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     var c = MakeController(sys, prompt, logs);
     await c.LaunchAsync();
     var routeRef = sys.LastRoute;
     using (var voice = ConnectVoiceAndEcho(routeRef.Gate, 77)) {
      c.EmergencyStopRoute();
      Assert(!c.HasActiveRoute && !routeRef.Running && routeRef.StopCalls >= 1, "S11 EmergencyStopRoute closes route and relay immediately");
     }
     c.Dispose();
    }

    // Scenario 12: ProxyBridge dies while active -> RunningDirect; dies while idle -> clean Idle notice
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      sys.LastRoute.DieOnDemand = true;
      await c.RefreshAsync(true, true);
      Assert(!c.HasActiveRoute && c.CurrentPhase == LauncherPhase.RunningDirect && c.BuildViewModel().RetryText == "启用分流", "S12 route crash while active transitions to RunningDirect with re-attach");

      // Idle crash notice should not claim window retained
      sys.SetGpt(2002, 40000, true);
      await c.LaunchAsync();
      sys.SetGpt(2002, 40000, true);
      sys.LastRoute.DieOnDemand = true;
      await c.RefreshAsync(true, true);
      Assert(!c.HasActiveRoute && c.BuildViewModel().HintText.Contains("下次启动"), "S12b route crash while idle gives clean idle notice");
     }
    }

    // Scenario 13: Multiple desktop plugins present simultaneously
    {
     var snap = new Bridge.Snapshot();
     snap.Gpt.Add(100);
     snap.DesktopComponentSeen = true;
     snap.NoteDesktopTool(Bridge.Snapshot.DesktopTool("NVIDIA Overlay.exe"), true, (uint)Bridge.Session);
     snap.NoteDesktopTool(Bridge.Snapshot.DesktopTool("GameViewerServer.exe"), false, 0);
     snap.NoteDesktopTool(Bridge.Snapshot.DesktopTool("rustdesk.exe"), true, (uint)Bridge.Session);
     Assert(snap.DesktopTools.Count == 2 && snap.CompanionHint.Contains("GameViewer") && snap.CanPrepare(0), "S13 multiple desktop tools reported accurately without blocking launch");
    }

    // Scenario 14: 250 hidden-panel background monitor ticks suppress audio/setup probes and stay flat
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      for (int i = 0; i < 250; i++) await c.TickAsync(false);
      Assert(sys.InputCalls == 0 && sys.SetupCalls == 0 && sys.SocketCalls == 0, "S14 hidden tray ticks suppress audio, setup, and socket probes");
      Assert(c.NextIntervalMs(false) == 8000 && c.NextIntervalMs(true) == 2000, "S14b adaptive polling interval scales down while hidden");
     }
    }

    // Scenario 15: 10 concurrent LaunchAsync calls serialize cleanly -> at most 1 activation
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      var burst = new Task[10];
      for (int i = 0; i < burst.Length; i++) burst[i] = Task.Run(() => c.LaunchAsync());
      await Task.WhenAll(burst);
      Assert(sys.ActivateSkyCalls == 1 && sys.RouteCreateCalls == 1, "S15 10 concurrent LaunchAsync calls activate exactly once");
     }
    }

    // Scenario 16: Graceful-first StopSkydiveAsync vs escalation to force-close
    {
     var sys = MakeSystem(echoPort);
     sys.GracefulOutcome = Bridge.GracefulCloseResult.ExitedCleanly;
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt { GracefulClose = true, ForceClose = false };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.LaunchAsync();
      await c.StopSkydiveAsync();
      Assert(c.Snapshot.Sky.Count == 0 && HasLog(logs, "gracefully"), "S16 graceful WM_CLOSE closes Skydive without force-kill");

      sys.GracefulOutcome = Bridge.GracefulCloseResult.StillRunning;
      await c.LaunchAsync();
      await c.StopSkydiveAsync();
      Assert(c.Snapshot.Sky.Count == 1, "S16b declined second force-close prompt leaves Skydive running");
      prompt.ForceClose = true;
      await c.StopSkydiveAsync();
      Assert(c.Snapshot.Sky.Count == 0 && HasLog(logs, "force-stopped"), "S16c confirmed second force-close prompt terminates Skydive");
     }
    }

    // Scenario 17: Kernel-stuck exiting detection (by elapsed threshold and by repeated recheck)
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sys.AddExiting(4100 + i, 5100 + i, 1, (uint)(i == 0 ? 1 : 2));
     var prompt = new FakePrompt();
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      c.StuckExitThresholdMs = 5000;
      await c.RefreshAsync(true, true);
      Assert(c.CurrentPhase == LauncherPhase.PendingExit, "S17 fresh exiting starts as PendingExit");
      // Secondary button ("复查占用") rechecks without launching and marks non-zero exiting processes as StuckExiting
      Assert(c.BuildViewModel().RetryText == LaunchRecovery.ActionText, "S17b secondary button shows recheck");
      await c.SecondaryActionAsync();
      Assert(sys.ActivateSkyCalls == 0 && c.CurrentPhase == LauncherPhase.StuckExiting && c.BuildViewModel().StateText == "旧进程内核挂起", "S17b recheck marks non-zero exiting processes with waiting threads as StuckExiting without launching");
     }
     using (var c = MakeController(sys, prompt, logs)) {
      c.StuckExitThresholdMs = 250;
      await c.RefreshAsync(true, true);
      // FakeSystem.NowMs() advances +50ms per call; subsequent refreshes push elapsed past 250ms
      for (int i = 0; i < 4; i++) await c.RefreshAsync(true, false);
      Assert(c.CurrentPhase == LauncherPhase.StuckExiting, "S17c elapsed threshold transitions to StuckExiting automatically");
     }
    }

    // Scenario 18: Safe shutdown order guard ("先正常关 Skydive，再退分流")
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     sys.GracefulOutcome = Bridge.GracefulCloseResult.ExitedCleanly;
     var prompt = new FakePrompt { CloseBeforeQuit = CloseBeforeQuitChoice.CloseSkydiveFirst, Shutdown = ShutdownChoice.StopRouteOnly };
     var logs = new List<string>();
     bool appShutdownCalled = false;
     using (var c = MakeController(sys, prompt, logs)) {
      c.RequestAppShutdown += () => { appShutdownCalled = true; };
      await c.LaunchAsync();
      using (var v = ConnectVoiceAndEcho(sys.LastRoute.Gate, 88)) {
       await c.ShutdownAsync(true);
       Assert(appShutdownCalled && !c.HasActiveRoute && c.Snapshot.Sky.Count == 0 && HasLog(logs, "closed Skydive gracefully before launcher shutdown"), "S18a shutdown closes Skydive gracefully before stopping route");
      }
     }

     appShutdownCalled = false;
     sys.GracefulOutcome = Bridge.GracefulCloseResult.StillRunning;
     sys.SetGpt(2002, 40000, true);
     using (var c = MakeController(sys, prompt, logs)) {
      c.RequestAppShutdown += () => { appShutdownCalled = true; };
      await c.LaunchAsync();
      await c.ShutdownAsync(true);
      Assert(!appShutdownCalled && c.HasActiveRoute && prompt.InfoCount >= 1, "S18b shutdown aborts safely when Skydive fails to exit gracefully");
     }
    }

    // Scenario 19: Advisory-only launch from panel (clean mic enters directly; stale mic warns yet respects override)
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sys.AddExiting(4200 + i, 5200 + i, 1, 2);
     var prompt = new FakePrompt { ContinueWithExiting = false };
     var logs = new List<string>();
     using (var c = MakeController(sys, prompt, logs)) {
      await c.RefreshAsync(true, true);
      Assert(c.BuildViewModel().OpenText == LaunchRecovery.ContinueText, "S19a panel offers ContinueText on exiting zombies");
      await c.PrimaryActionAsync();
      Assert(prompt.AdvicePromptCount == 0 && sys.ActivateSkyCalls == 1 && c.HasActiveRoute && HasLog(logs, "advisory launch proceeded"), "S19a panel click with clean mic launches directly without extra popup");
     }

     var sys2 = MakeSystem(echoPort);
     sys2.SetGpt(2002, 40000, true);
     for (int i = 0; i < 5; i++) sys2.AddExiting(4200 + i, 5200 + i, 1, 2);
     var staleMic = new RecordingOwners { complete = true };
     staleMic.Note(4200, 1, true);
     sys2.Mic = new Inputs.Summary { count = 1, comms = true, normal = true, owners = staleMic };
     var prompt2 = new FakePrompt { ContinueWithExiting = false };
     using (var c = MakeController(sys2, prompt2, logs)) {
      await c.RefreshAsync(true, true);
      await c.ReadAudioAsync(true);
      await c.PrimaryActionAsync();
      Assert(prompt2.LastAdvice != null && prompt2.LastAdvice.StaleMicCount == 1 && sys2.ActivateSkyCalls == 0, "S19b stale mic warns and respects user decline");
      prompt2.ContinueWithExiting = true;
      await c.PrimaryActionAsync();
      Assert(sys2.ActivateSkyCalls == 1 && c.HasActiveRoute, "S19b stale mic warning is advisory and permits user override");
     }
    }

    // Scenario 5: 150-cycle mixed launch / voice / disconnect / route crash / proxy recycle stress test
    {
     var sys = MakeSystem(echoPort);
     sys.SetGpt(2002, 40000, true);
     var prompt = new FakePrompt();
     var logs = new List<string>();
     var selfProc = Process.GetCurrentProcess();
     int baseHandles = 0, baseThreads = 0, baseListeners = 0;
     long baseMem = 0;
     int endHandles = 0, endThreads = 0, endListeners = 0;
     long endMem = 0;
     var netProps = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();

     using (var c = MakeController(sys, prompt, logs)) {
      for (int cycle = 1; cycle <= 150; cycle++) {
       sys.ProxyPort = echoPort;
       sys.ProxyVer = "1|127.0.0.1:" + echoPort;
       sys.SetGpt(2002, 40000, true);
       await c.LaunchAsync();
       if (!c.HasActiveRoute) throw new Exception("stress cycle " + cycle + " missing active route");
       var cycleRelay = sys.LastRoute.Gate;
       using (var v = ConnectVoiceAndEcho(cycleRelay, (byte)(cycle & 0x7f))) {
        if (cycle % 30 == 0) {
         await c.RefreshAsync(true, false);
         await c.DisconnectVoiceAsync();
        } else if (cycle % 3 == 0) {
         await c.RefreshAsync(true, false);
        }
       }
       if (cycle % 15 == 0) {
        // Simulate route crash while Skydive active, then clean exit
        sys.LastRoute.DieOnDemand = true;
        await c.RefreshAsync(true, false);
        if (c.HasActiveRoute) throw new Exception("stress cycle " + cycle + " dead route stayed active");
        sys.SetGpt(2002, 40000, true);
        await c.RefreshAsync(false, false);
       } else if (cycle % 25 == 0) {
        // Simulate clean exit followed by Clash port change triggering idle route recycle
        sys.SetGpt(2002, 40000, true);
        await c.RefreshAsync(false, false);
        if (!SpinWait.SpinUntil(() => cycleRelay.ActiveConnections == 0, 1500)) {
         throw new Exception("stress cycle " + cycle + " leaked relay connection");
        }
        sys.ProxyPort = echoPort + 1;
        sys.ProxyVer = "1|127.0.0.1:" + (echoPort + 1);
        await c.RefreshAsync(false, false);
        if (c.HasActiveRoute) throw new Exception("stress cycle " + cycle + " port-changed route was not recycled");
       } else {
        // Simulate clean exit & route teardown
        sys.SetGpt(2002, 40000, true);
        await c.RefreshAsync(false, false);
        if (!SpinWait.SpinUntil(() => cycleRelay.ActiveConnections == 0, 1500)) {
         throw new Exception("stress cycle " + cycle + " leaked relay connection");
        }
        await c.EndRouteAsync();
       }
       if (cycle == 15) {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        selfProc.Refresh();
        baseHandles = selfProc.HandleCount;
        baseThreads = selfProc.Threads.Count;
        baseMem = GC.GetTotalMemory(true);
        baseListeners = netProps.GetActiveTcpListeners().Length;
       }
      }
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
      selfProc.Refresh();
      endHandles = selfProc.HandleCount;
      endThreads = selfProc.Threads.Count;
      endMem = GC.GetTotalMemory(true);
      endListeners = netProps.GetActiveTcpListeners().Length;
     }
     int handleDrift = endHandles - baseHandles;
     int threadDrift = endThreads - baseThreads;
     int listenerDrift = endListeners - baseListeners;
     double memDriftMb = (endMem - baseMem) / (1024.0 * 1024.0);
     Console.WriteLine("METRICS 150-cycle: handles=" + baseHandles + "->" + endHandles + " (drift=" + handleDrift +
      ") threads=" + baseThreads + "->" + endThreads + " (drift=" + threadDrift +
      ") listeners=" + baseListeners + "->" + endListeners + " (drift=" + listenerDrift +
      ") heapMB=" + (baseMem / (1024.0 * 1024.0)).ToString("F2") + "->" + (endMem / (1024.0 * 1024.0)).ToString("F2") +
      " (drift=" + memDriftMb.ToString("F2") + "MB)");
     Assert(handleDrift <= 40, "S5 150-cycle handle drift bounded (" + handleDrift + ")");
     Assert(threadDrift <= 8, "S5 150-cycle thread drift bounded (" + threadDrift + ")");
     Assert(listenerDrift <= 2, "S5 150-cycle listener drift bounded (" + listenerDrift + ")");
     Assert(memDriftMb <= 8.0, "S5 150-cycle managed heap drift bounded (" + memDriftMb.ToString("F2") + " MB)");
    }
   } finally {
    serverCts.Cancel();
    try { echoServer.Stop(); } catch { }
    try { serverTask.Wait(1500); } catch { }
   }
  }
 }
}
