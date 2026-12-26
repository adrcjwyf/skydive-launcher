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

 internal sealed class ExitingAdvice {
  internal int ExitingCount;
  internal int StuckCount;
  internal long LingeringThreads;
  internal int StaleMicCount;
  internal DesktopCheck.Kind DisplayKind;
  internal bool DisplayRecent;
  internal bool GptClosed;
 }

 // One offer in the visible panel or an explicit user override past exiting/advisory states.
 internal sealed class CheckedStart {
  readonly int host;
  readonly long created;
  readonly string old;
  readonly System.Collections.Generic.HashSet<string> allowedExiting;
  readonly Stopwatch age = Stopwatch.StartNew();
  internal readonly bool VoiceOnly;
  internal readonly bool UserOverride;

  static string Keys(Bridge.Snapshot s) {
   return String.Join(",", s.Exiting.OrderBy(i => i).Select(i => i + "/" + s.Birth(i)));
  }

  CheckedStart(Bridge.Snapshot s, bool voiceOnly) {
   host = s.Gpt[0];
   created = s.HostCreated;
   old = Keys(s);
   VoiceOnly = voiceOnly;
  }

  CheckedStart(int hostPid, long hostCreated, System.Collections.Generic.HashSet<string> exitingKeys) {
   host = hostPid;
   created = hostCreated;
   old = "";
   allowedExiting = exitingKeys;
   UserOverride = true;
  }

  internal static CheckedStart Offer(Bridge.Snapshot before, Bridge.Snapshot now, DesktopCheck.Kind result, RecordingOwners audio) {
   if (result != DesktopCheck.Kind.Ready || !before.PauseLaunch || before.Gpt.Count != 1 ||
       before.HostCreated <= 0 || before.Exiting.Any(i => before.Birth(i) <= 0) ||
       audio == null || !audio.complete || audio.ambiguous || audio.Stale(now) > 0) return null;
   var ticket = new CheckedStart(before, false);
   return ticket.Matches(now) ? ticket : null;
  }

  internal static CheckedStart OfferVoiceOnly(Bridge.Snapshot before, Bridge.Snapshot now, RecordingOwners audio) {
   if (!before.PauseLaunch || before.Gpt.Count != 1 ||
       before.HostCreated <= 0 || before.Exiting.Any(i => before.Birth(i) <= 0) ||
       audio == null || !audio.complete || audio.ambiguous || audio.Stale(now) > 0) return null;
   var ticket = new CheckedStart(before, true);
   return ticket.Matches(now) ? ticket : null;
  }

  internal static CheckedStart AllowWithExiting(Bridge.Snapshot before) {
   if (before == null || !before.Known || before.Sky.Count != 0 || before.Gpt.Count > 1) return null;
   int hostPid = before.Gpt.Count == 1 ? before.Gpt[0] : 0;
   long hostCreated = before.Gpt.Count == 1 ? before.HostCreated : 0;
   var keys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
   for (int i = 0; i < before.Exiting.Count; i++) {
    int pid = before.Exiting[i];
    keys.Add(pid + "/" + before.Birth(pid));
   }
   return new CheckedStart(hostPid, hostCreated, keys);
  }

  internal bool MatchesExitingSubset(Bridge.Snapshot s) {
   return s != null && s.Known && s.Sky.Count == 0 && allowedExiting != null &&
          s.Exiting.All(i => allowedExiting.Contains(i + "/" + s.Birth(i)));
  }

  internal bool Matches(Bridge.Snapshot s) { return Matches(s, age.ElapsedMilliseconds); }

  internal bool Matches(Bridge.Snapshot s, long elapsed) {
   if (UserOverride) {
    return elapsed >= 0 && elapsed < 180000 && s != null && s.Known && s.Sky.Count == 0 &&
           (host == 0 || (s.Gpt.Count == 1 && s.Gpt[0] == host && s.HostCreated == created)) &&
           MatchesExitingSubset(s);
   }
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
  internal const string ContinueText = "继续启动 Skydive";

  internal static string Prompt(int n) {
   return "Windows 仍在处理 " + n + " 个旧 Skydive 进程。建议稍候或点「复查占用」；如需使用，可直接点「继续启动 Skydive」。";
  }

  internal const string StuckHint = "旧 Skydive 已卡在内核退出态，无法强杀。建议方便时重启 Windows 清理，但你仍可直接点「继续启动 Skydive」进入。";

  internal static string StuckSummary(Bridge.Snapshot s) {
   if (s == null || s.Exiting.Count == 0) return Reminder;
   long threads = 0;
   for (int i = 0; i < s.ExitingDetails.Count; i++) threads += s.ExitingDetails[i].threads;
   if (threads > 0) {
    return s.Exiting.Count + " 个旧进程退出码非零，合计残留 " + threads + " 个等待线程。建议方便时重启清理；本轮结束后请用「关闭 Skydive…」正常退出。";
   }
   return s.Exiting.Count + " 个旧进程仍未完成退出。建议方便时重启清理；本轮结束后请用「关闭 Skydive…」正常退出。";
  }

  internal const string Reminder = "旧进程可能占用部分显存、捕获或录音资源。建议方便时重启清理；若仅需继续使用，可直接启动。";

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
