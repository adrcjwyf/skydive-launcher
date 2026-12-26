using System;

namespace SkyLaunch {
 internal sealed class HostWarmup {
  internal const int GraceMs=22000;
  int host;
  long since,seen=-1;
  internal bool Cancelled{get;private set;}
  internal bool Quit{get;private set;}
  internal bool Interactive{get;private set;}
  internal void Cancel(bool exit,bool interactive){
   Cancelled=true;
   if(exit){Quit=true;Interactive|=interactive;}
  }
  internal bool Ready(int pid,long ageMs,bool desktopReady,long nowMs){
   if(Cancelled)return false;
   if(host!=pid){host=pid;since=nowMs;seen=-1;}
   if(pid<=0)return false;
   if(ageMs>=GraceMs||nowMs-since>=GraceMs)return true;
   if(!desktopReady){seen=-1;return false;}
   if(seen<0)seen=nowMs;
   // An early helper can exist while the host is still initializing.
   return Math.Max(ageMs,nowMs-since)>=8000&&nowMs-since>=2400&&nowMs-seen>=1600;
  }
 }
 internal enum RecoveryStep { Waiting, Resume, Stopped, Expired }

 internal sealed class LaunchRecovery {
  internal const int LimitSeconds=180;
  internal const string ActionText="等我退出 GPT 再启动";
  internal const string Prompt="上次的 Skydive 还没退出。点下方按钮后，请自行退出 ChatGPT。启动器会等你 3 分钟。";
  internal const string Reminder="退出 ChatGPT 会中断其中的 Codex 任务，请先保存工作。启动器不会替你退出 GPT 或重启电脑。";
  internal static string Countdown(int remaining){
   return "请在系统托盘右键 ChatGPT，选择退出。随后将重开 ChatGPT 并尝试启动 Skydive 一次。剩余 "+remaining+" 秒。";
  }
  readonly int host;
  long stableSince=-1;
  int stableHost=-1;
  bool stopped;
  internal LaunchRecovery(int hostId){
   if(hostId<=0)throw new ArgumentOutOfRangeException("hostId");
   host=hostId;
  }
  internal void Cancel(){stopped=true;}
  internal RecoveryStep Poll(Bridge.Snapshot current,bool hostExited,long elapsedMs){
   if(stopped)return RecoveryStep.Stopped;
   if(elapsedMs>=LimitSeconds*1000){Cancel();return RecoveryStep.Expired;}
   if(current.Sky.Count!=0){Cancel();return RecoveryStep.Stopped;}
   // A missed process snapshot is not proof of exit. Require the original
   // Windows process handle to signal before considering a new activation.
   if(!hostExited||!current.Known||current.Gpt.Contains(host)||current.Gpt.Count>1||current.PauseLaunch){
    stableSince=-1;
    return RecoveryStep.Waiting;
   }
   int next=current.Gpt.Count==0?0:current.Gpt[0];
   if(stableSince<0||stableHost!=next){stableSince=elapsedMs;stableHost=next;}
   if(elapsedMs-stableSince<2000)return RecoveryStep.Waiting;
   Cancel();
   return RecoveryStep.Resume;
  }
  internal static bool ReleaseAttempt(bool created,bool running,bool attach,bool failed,Bridge.Snapshot current){
   return created&&(!running||(failed&&attach)||(current.Known&&current.Sky.Count==0));
  }
 }
}
