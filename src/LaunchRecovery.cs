using System;
using System.Diagnostics;
using System.Linq;

namespace SkyLaunch {
 internal sealed class ExitWatch {
  internal readonly int pid;
  readonly long created;

  internal ExitWatch(Bridge.Snapshot live, int id) {
   pid = id;
   if (live.Single(id)) created = live.Birth(id);
  }

  internal bool Matches(Bridge.Snapshot s) {
   return created > 0 && s.PauseLaunch && s.Exiting.Contains(pid) && s.Birth(pid) == created;
  }

  internal bool Warn(Bridge.Snapshot s, RecordingOwners owners) {
   return Matches(s) && owners != null && owners.Contains(pid);
  }
 }

 // One offer in the visible panel. Never used by tray activation or repeated
 // shortcut opens. The controller consumes it on the first explicit attempt.
 internal sealed class CheckedStart {
  readonly int host;
  readonly long created;
  readonly string old;
  readonly Stopwatch age = Stopwatch.StartNew();

  static string Keys(Bridge.Snapshot s) {
   return String.Join(",", s.Exiting.OrderBy(i => i).Select(i => i + "/" + s.Birth(i)));
  }

  CheckedStart(Bridge.Snapshot s) {
   host = s.Gpt[0];
   created = s.HostCreated;
   old = Keys(s);
  }

  internal static CheckedStart Offer(Bridge.Snapshot before, Bridge.Snapshot now, DesktopCheck.Kind result, RecordingOwners audio) {
   if (result != DesktopCheck.Kind.Ready || !before.PauseLaunch || before.Gpt.Count != 1 ||
       before.HostCreated <= 0 || before.Exiting.Any(i => before.Birth(i) <= 0) ||
       audio == null || !audio.complete || audio.ambiguous || audio.Stale(now) > 0) return null;
   var ticket = new CheckedStart(before);
   return ticket.Matches(now) ? ticket : null;
  }

  internal bool Matches(Bridge.Snapshot s) { return Matches(s, age.ElapsedMilliseconds); }

  internal bool Matches(Bridge.Snapshot s, long elapsed) {
   return elapsed >= 0 && elapsed < 60000 && s.PauseLaunch && s.Gpt.Count == 1 && s.Gpt[0] == host && s.HostCreated == created && old == Keys(s);
  }
 }

 internal sealed class HostWarmup {
  internal const int GraceMs = 22000;
  int host;
  long since, seen = -1;
  internal bool Cancelled { get; private set; }
  internal bool Quit { get; private set; }
  internal bool Interactive { get; private set; }

  internal void Cancel(bool exit, bool interactive) {
   Cancelled = true;
   if (exit) {
    Quit = true;
    Interactive |= interactive;
   }
  }

  internal bool Ready(int pid, long ageMs, bool desktopReady, long nowMs) {
   if (Cancelled) return false;
   if (host != pid) { host = pid; since = nowMs; seen = -1; }
   if (pid <= 0) return false;
   if (ageMs >= GraceMs || nowMs - since >= GraceMs) return true;
   if (!desktopReady) { seen = -1; return false; }
   if (seen < 0) seen = nowMs;
   // An early helper can exist while the host is still initializing.
   return Math.Max(ageMs, nowMs - since) >= 8000 && nowMs - since >= 2400 && nowMs - seen >= 1600;
  }
 }

 internal static class LaunchRecovery {
  internal const string ActionText = "复查占用";

  internal static string Prompt(int n) {
   return "Windows 还在处理 " + n + " 个旧 Skydive 进程。先不叠加新会话。ChatGPT 可以继续用，稍后点「复查占用」。";
  }

  internal const string Reminder = "旧进程可能继续占用桌面或麦克风。重开 GPT 不一定能释放它们。启动器不会自动结束应用。";

  internal static bool ReleaseAttempt(bool created, bool running, bool attach, bool failed, Bridge.Snapshot current) {
   return created && (!running || (failed && attach) || (current.Known && current.Sky.Count == 0));
  }

  internal static bool ShouldRecycleRoute(bool routeRunning, bool routeAlive, int routeUpstream, int currentProxyPort, Bridge.Snapshot current) {
   if (!routeRunning && !routeAlive) return false;
   if (!routeAlive) return true;
   if (currentProxyPort > 0 && routeUpstream > 0 && routeUpstream != currentProxyPort) {
    return current != null && current.Known && current.Sky.Count == 0;
   }
   return false;
  }
 }
}
