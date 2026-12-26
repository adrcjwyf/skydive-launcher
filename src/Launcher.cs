using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Security.Principal;
using Forms=System.Windows.Forms;
[assembly: AssemblyTitle("Skydive 启动器")]
[assembly: AssemblyProduct("Skydive 启动器")]
[assembly: AssemblyDescription("个人版 Skydive 托盘启动与连接检查工具")]
[assembly: AssemblyVersion("3.5.0.0")]
namespace SkyLaunch {
 internal sealed class Launcher : IDisposable {
  readonly Application app;readonly Window win;
  readonly Forms.NotifyIcon tray;readonly Forms.ContextMenuStrip menu;
  readonly Forms.ToolStripItem voiceCommand,stopCommand;
  readonly DispatcherTimer timer;
  readonly string data=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SkydiveLauncher");
  readonly System.Drawing.Icon mark;
  string config,notice="",previous="";bool probing,busy,quitting,confirming,healthy;
  Bridge.Snapshot current=new Bridge.Snapshot();
  readonly Stopwatch debounce=Stopwatch.StartNew();
  bool launched;
  HostWarmup warmup;
  bool warmingUp{get{return warmup!=null;}}
  readonly Connections flow=new Connections();
  int clashPort,cycles,lastId,baseline,totalBase,failBase,mediaBase;
  readonly WindowHealth health=new WindowHealth();
  bool inspectingWindow;
  DateTime nextWindow,voiceNoticeUntil;
  string voiceNotice="";
  int windowGeneration;
  Inputs.Summary mic=new Inputs.Summary{count=-1};DateTime nextAudio;
  bool readingAudio,stoppingRoute,readingFlow,readingSetup;
  DesktopCheck.Kind display;
  DateTime displayAt;
  CheckedStart offeredStart;
  bool testingDisplay;
  DateTime recheckedAt;
  DateTime nextSetup;
  Task<string> activation;
  Route route;string progress="正在启动…";
  string lastState="";
  readonly Brush good=new SolidColorBrush(Color.FromRgb(12,116,93)),warn=new SolidColorBrush(Color.FromRgb(161,77,22)),muted=new SolidColorBrush(Color.FromRgb(69,93,116));
  static string Key(string part){return @"Local\SkyLaunch_3_"+WindowsIdentity.GetCurrent().User.Value+"_"+part;}
  TextBlock Txt(string n){return (TextBlock)win.FindName(n);}
  Button Btn(string n){return (Button)win.FindName(n);}
  internal static Window MakeWindow(){
   using(var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("Panel.xaml"))return (Window)XamlReader.Load(s);
  }
  internal Launcher(Application a,bool idle=false){
   app=a;win=MakeWindow();
   mark=System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
   win.Icon=System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(mark.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
   win.MaxHeight=Math.Max(320,SystemParameters.WorkArea.Height-28);
   win.MaxWidth=Math.Max(320,SystemParameters.WorkArea.Width-28);
   win.Closing+=(s,e)=>{if(!quitting){e.Cancel=true;win.Hide();}};
   win.StateChanged+=(s,e)=>{if(win.WindowState==WindowState.Minimized)win.Hide();};
   win.PreviewKeyDown+=(s,e)=>{if(e.Key==System.Windows.Input.Key.Escape)win.Hide();};
   Btn("Hide").Click+=(s,e)=>win.Hide();
   Btn("Retry").Click+=(s,e)=>{if(CanAttach())LaunchCore(true);else Options();};
   Btn("Folder").Click+=(s,e)=>QuitInteractive();
   Btn("Stop").Click+=(s,e)=>Stop();
   Btn("DropVoice").Click+=(s,e)=>DisconnectVoice();
   Btn("TestDisplay").Click+=(s,e)=>TestDisplay();
   Btn("Open").Click+=(s,e)=>PrimaryAction();
   Btn("Check").Click+=(s,e)=>Check();
   menu=new Forms.ContextMenuStrip();menu.ShowImageMargin=false;
   menu.Items.Add("打开 Skydive",null,(s,e)=>Launch());
   menu.Items.Add("查看状态与检查连接",null,(s,e)=>{Panel();Check();});
   menu.Items.Add("分流说明",null,(s,e)=>{Panel();Options();});
   menu.Items.Add(new Forms.ToolStripSeparator());
   voiceCommand=menu.Items.Add("断开本轮语音 TCP…",null,(s,e)=>{Panel();DisconnectVoice();});
   stopCommand=menu.Items.Add("只结束 Skydive…",null,(s,e)=>{Panel();Stop();});
   menu.Items.Add(new Forms.ToolStripSeparator());
   menu.Items.Add("退出启动器和分流…",null,(s,e)=>QuitInteractive());
   tray=new Forms.NotifyIcon{Icon=mark,Text="Skydive 启动器",ContextMenuStrip=menu};
   tray.MouseClick+=(s,e)=>{if(e.Button==Forms.MouseButtons.Left)Panel();};
   tray.BalloonTipClicked+=(s,e)=>Panel();
   tray.Visible=true;
   timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};
   timer.Tick+=async(s,e)=>{try{
    if(quitting||stoppingRoute)return;
    if(!busy&&!confirming&&route!=null&&route.running&&!route.Alive){await EndRoute();notice="分流已关闭，当前窗口已保留。可选「启用分流」接管后续新连接。";}
    if(++cycles>18)timer.Interval=TimeSpan.FromSeconds(win.IsVisible||lastId>0?2:6);
    Refresh();
    if(config!=Bridge.ProxyVersion()&&!probing)Check();
   }catch(Exception ex){Log("monitor "+ex.GetType().Name);}};
   timer.Start();
   Log("tray ready 3.5.0"+(idle?" (idle)":""));config=Bridge.ProxyVersion();Refresh();if(!idle)Check();
  }
  internal void Log(string s) {
   try{
    Directory.CreateDirectory(data);
    string file=Path.Combine(data,"launcher.log");
    if(File.Exists(file)&&new FileInfo(file).Length>98304){File.Copy(file,Path.Combine(data,"launcher.previous.log"),true);File.WriteAllText(file,"");}
    File.AppendAllText(file,DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  "+s+Environment.NewLine);
   }catch{}
  }
  internal void Panel(){if(quitting)return;win.WindowState=WindowState.Normal;win.Show();win.Activate();Refresh();if(!probing&&Txt("When").Text=="等待检测")Check();}
  void PrimaryAction(){
   if(warmingUp){warmup.Cancel(false,false);Btn("Open").IsEnabled=false;return;}
   if(busy||quitting||confirming||stoppingRoute||testingDisplay)return;
   var retry=offeredStart;
   bool checking=current.PauseLaunch||!current.Known;
   Refresh();
   if(!current.PauseLaunch&&DesktopCheck.CanProbe(current)&&display==DesktopCheck.Kind.Busy){TestDisplay();return;}
   if(retry!=null&&retry==offeredStart&&retry.Matches(current)){
    offeredStart=null;LaunchCore(false,retry);return;
   }
   if(checking||current.PauseLaunch||!current.Known){
    recheckedAt=DateTime.Now;
    nextAudio=nextSetup=DateTime.MinValue;ReadAudio();ReadSetup();
    notice=current.PauseLaunch?"":current.Known&&current.Sky.Count==0?"已确认旧进程退出。现在可点击「启动 Skydive」。":"";
    Refresh();return;
   }
   if(current.Sky.Count>1)return;
   if(current.Sky.Count==1){
    if(health.Delayed){nextWindow=DateTime.MinValue;notice=voiceNotice="";ReadWindow(current.Sky[0]);return;}
    ReturnToCurrent(current.Sky[0]);return;
   }
   LaunchCore(false);
  }
  async void TestDisplay(){
   if(quitting||confirming||busy||testingDisplay||stoppingRoute)return;
   var before=Bridge.Inspect();
   if(!DesktopCheck.CanProbe(before)){Refresh();return;}
   confirming=true;offeredStart=null;
   try{
    const string explanation="只测试主屏的 Windows 桌面复制接口。独立检测程序会申请一次接口并立即释放，不获取画面，不操作鼠标，也不会打开 Skydive。\n\n检测会同时核对旧进程的录音会话。没有发现占用时，可以手动尝试启动一次。\n\n现在检测吗？";
    if(MessageBox.Show(win,explanation,"检测主屏捕获接口",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
    testingDisplay=true;display=DesktopCheck.Kind.Checking;notice="";Refresh();
    var result=await Task.Run(()=>DesktopCheck.RunIsolated());
    var fresh=await CurrentInput();
    var after=Bridge.Inspect();
    display=DesktopCheck.CanProbe(after)?result:DesktopCheck.Kind.Untested;
    displayAt=DateTime.Now;
    offeredStart=CheckedStart.Offer(before,after,display,fresh.owners);
    Log("manual desktop interface check "+display+" retry="+(offeredStart!=null));
   }catch{display=DesktopCheck.Kind.Unknown;offeredStart=null;}
   finally{confirming=false;testingDisplay=false;if(!quitting)Refresh();}
  }
  Task<Inputs.Summary> audioQuery;
  async Task<Inputs.Summary> CurrentInput(){
   if(!readingAudio)ReadAudio(true);
   var input=audioQuery;
   if(input==null||await Task.WhenAny(input,Task.Delay(3300))!=input)return Inputs.Delayed;
   var answer=await input;
   if(input==audioQuery)mic=answer;
   return answer;
  }
  bool Linked(){return !stoppingRoute&&route!=null&&route.running&&route.Alive&&route.gate!=null;}
  bool CanAttach(){return !quitting&&!busy&&!confirming&&!stoppingRoute&&current.Known&&current.Gpt.Count>0&&current.Sky.Count==1&&!Linked();}
  // The audio service can stall while a USB or Bluetooth device reconnects.
  // Only one outstanding query. No polling while hidden. An observed exit
  // with a retained process can trigger one delayed privacy check.
  async void ReadAudio(bool requested=false){
   if((!win.IsVisible&&!requested)||quitting||readingAudio||(!requested&&DateTime.UtcNow<nextAudio))return;
   readingAudio=true;
   try{
    audioQuery=Task.Run(()=>Inputs.Read());
    mic=await Inputs.Observe(audioQuery,()=>{
     if(quitting)return;
     mic=Inputs.Delayed;Log("audio endpoint query exceeded three seconds");
     if(win.IsVisible){Txt("Mic").Text=mic.Text;Txt("Mic").Foreground=warn;}
    },3000);
   }
   catch{mic=new Inputs.Summary{count=-1};}
   finally{nextAudio=DateTime.UtcNow.AddSeconds(8);readingAudio=false;}
   if(!quitting&&win.IsVisible)Refresh();
  }
  async void AfterExit(ExitWatch old){
   if(!old.Matches(current))return;
   try{
    var relay=Linked()?route.gate:null;
    var selected=relay==null?null:relay.ReadVoice(old.pid);
    await Task.Delay(1300);
    if(quitting||!old.Matches(current))return;
    var verified=await Task.Run(()=>Bridge.Inspect());
    if(quitting||!old.Matches(verified))return;
    if(selected!=null&&selected.Count>0&&Linked()&&relay==route.gate){
     int count=await Task.Run(()=>relay.ReleaseExited(selected,old,verified));
     if(count>0)Log("released voice channels after verified exit count="+count);
    }
    await Task.Delay(1800);
    if(quitting||!old.Matches(current))return;
    var result=await CurrentInput();
    if(!quitting&&old.Warn(Bridge.Inspect(),result.owners)){
     Log("previous Skydive still has an active input session");
     tray.ShowBalloonTip(8000,"旧 Skydive 仍在使用麦克风","可先将耳机静音。点击纸飞机查看录音占用。",Forms.ToolTipIcon.Warning);
    }
   }catch(Exception ex){Log("exit check "+ex.GetType().Name);}
  }
  async void ReadFlow(int id){
   if(readingFlow||!win.IsVisible||quitting||id==0)return;
   readingFlow=true;int port=clashPort;
   try{
    var rows=await Task.Run(()=>Sockets.Read().Concat(Sockets.Read(true)).ToArray());
    if(!quitting&&!Linked()&&current.Single(id)&&clashPort==port)flow.Observe(id,port,rows);
   }catch{if(!quitting&&!Linked()&&current.Single(id))flow.Clear(id);}
   finally{readingFlow=false;}
  }
  async void ReadWindow(int id){
   if(id<=0||inspectingWindow||quitting||DateTime.UtcNow<nextWindow)return;
   int generation=windowGeneration;
   inspectingWindow=true;
   try{
    var result=await Task.Run(()=>Bridge.Inspect().Single(id)?WindowHealth.CheckVisible(id):default(WindowHealth.Sample));
    if(quitting||generation!=windowGeneration||!current.Single(id))return;
    bool before=health.Stalled;
    health.Observe(id,result);
    if(before!=health.Stalled)Log(health.Stalled?"floating window missed three bounded checks":"floating window timeout streak cleared");
    nextWindow=DateTime.UtcNow.AddMilliseconds(1300);
    Refresh();
   }catch{nextWindow=DateTime.UtcNow.AddSeconds(2);}
   finally{inspectingWindow=false;}
  }
  async void ReadSetup(){
   if(!win.IsVisible||quitting||readingSetup||DateTime.UtcNow<nextSetup)return;
   readingSetup=true;
   try{
    var value=await Task.Run(()=>SetupState.Read());
    if(quitting)return;
    Txt("Setup").Text=SetupState.Describe(value);
    Txt("Setup").Foreground=value==SetupState.Kind.Saved?good:value==SetupState.Kind.Unknown?muted:warn;
   }finally{readingSetup=false;nextSetup=DateTime.UtcNow.AddSeconds(5);}
  }
  async Task ActivateOnce(bool main){
   if(activation!=null&&!activation.IsCompleted)throw new IOException("Windows 仍在处理上次打开请求，未重复启动。");
   activation=Task.Run(()=>Bridge.Activate(main));
   if(await Task.WhenAny(activation,Task.Delay(12000))!=activation)throw new IOException("Windows 响应较慢，已停止等待。稍后可查看状态。");
   Log(await activation);
  }
  async Task<bool> WaitForHostReady(){
   warmup=new HostWarmup();
   var elapsed=Stopwatch.StartNew();
   try{
    Panel();
    while(!quitting&&elapsed.ElapsedMilliseconds<45000){
     if(warmup.Cancelled){
      notice="已取消启动 Skydive。已打开的 ChatGPT 会保留。";
      Log("user cancelled host warmup");return false;
     }
     if(current.Sky.Count>0||current.PauseLaunch)return false;
     int host=current.Known&&current.Gpt.Count==1?current.Gpt[0]:0;
     long ms=elapsed.ElapsedMilliseconds;
     if(warmup.Ready(host,current.GptAgeMs,current.DesktopComponentSeen,ms)){
      Log("host warmup complete after "+ms+" ms");return true;
     }
     progress="正在等待 ChatGPT 初始化，已等 "+(ms/1000)+" 秒。可取消后续启动，ChatGPT 会保留。";
     await Task.Delay(400);
     if(!quitting)Refresh();
    }
    if(quitting)return false;
    throw new IOException("ChatGPT 尚未就绪。请确认它已打开并登录，再试一次。");
   }finally{if(!warmup.Quit)warmup=null;}
  }
  void ReturnToCurrent(int id){
   if(health.Delayed){notice="";nextWindow=DateTime.MinValue;Panel();return;}
   if(Bridge.ReturnToSession(id)){win.Hide();return;}
   notice="已保留当前 Skydive。可用 Ctrl+Shift+空格或你设置的快捷键唤起，无需退出。";Panel();
  }
  void Refresh(){
   var prior=current;
   current=Bridge.Inspect();
   if(offeredStart!=null&&(!offeredStart.Matches(current)||mic.owners==null||!mic.owners.complete||
      mic.owners.ambiguous||mic.owners.Stale(current)>0))offeredStart=null;
   if(!testingDisplay&&(current.Sky.Count!=0||DateTime.Now-displayAt>TimeSpan.FromMinutes(2)))display=DesktopCheck.Kind.Untested;
   string summary="ChatGPT="+Bridge.Ids(current.Gpt)+"  Skydive="+Bridge.Ids(current.Sky)+"  exiting="+Bridge.Ids(current.Exiting);
   if(summary!=previous){previous=summary;Log(summary);cycles=0;timer.Interval=TimeSpan.FromMilliseconds(450);}
   bool sky=current.Sky.Count>0,gpt=current.Gpt.Count>0;
   int id=current.Known&&current.Sky.Count==1?current.Sky[0]:0;
   bool linked=Linked();
   if(lastId!=id){
    if(lastId>0&&id==0&&current.PauseLaunch)AfterExit(new ExitWatch(prior,lastId));
    if(lastId>0&&linked){baseline=route.gate.primary;totalBase=route.gate.replied;failBase=route.gate.failures;mediaBase=route.gate.voiceAttempts;}
    ++windowGeneration;health.Observe(id,default(WindowHealth.Sample));nextWindow=DateTime.MinValue;
    lastId=id;flow.Clear(id);notice="";voiceNotice="";
   }
   if(linked&&id>0){
    int main=Math.Max(0,route.gate.primary-baseline);
    bool other=route.gate.replied>totalBase,fail=route.gate.failures>failBase;
    flow.Label=main>0?"主站有响应":other?"部分接入":fail?"转发未完成":"等待主站";
    flow.Text=main>0?"主站 TLS 响应  ·  "+main+" 次":other?"仅其他服务有响应":fail?"已接入，未收到有效回应":"尚未收到主站响应";
    flow.Through=main>0;flow.Waiting=fail&&!other;
   }else if(id==0)flow.Clear(0);else ReadFlow(id);
   ReadWindow(id);
   bool frozen=id>0&&health.Stalled;
   Txt("WindowReply").Text=id==0&&sky?"无法确认当前会话":health.Text;
   Txt("WindowReply").Foreground=health.Delayed?warn:muted;
   var voice=linked&&id>0?route.gate.ReadVoice(id):null;
   bool canDrop=voice!=null&&voice.Count>0;
   bool voiceReply=canDrop&&voice.seconds>=0;
   bool voiceAttempt=linked&&id>0&&route.gate.voiceAttempts>mediaBase;
   Txt("Voice").Text=!sky?"暂无会话":voice==null?"未接管":canDrop?voice.Text:voiceAttempt?"TCP 已断开":"暂无 TCP 连接";
   Txt("Voice").ToolTip=canDrop?voice.Detail:"只统计经过本机中继的语音 TCP 连接。语音也可能走 UDP。";
   Txt("Voice").Foreground=voiceReply&&voice.seconds<10?good:muted;
   ReadAudio();ReadSetup();
   Txt("Mic").Text=mic.Text;Txt("Mic").Foreground=mic.Unavailable||mic.delayed?warn:mic.count>0?good:muted;
   int staleMic=mic.owners==null?0:mic.owners.Stale(current);
   Txt("SessionUse").Text=mic.count==0?"没有可用输入":mic.owners!=null?mic.owners.Text(current):readingAudio?"正在核对…":"暂时无法确认";
   Txt("SessionUse").Foreground=staleMic>0?warn:muted;
   Txt("DesktopStatus").Text=current.CompanionText;
   Txt("DesktopStatus").ToolTip=current.CompanionHint;
   Txt("DisplayResult").Text=DesktopCheck.Text(display);
   Txt("DisplayResult").Foreground=display==DesktopCheck.Kind.Ready?good:display==DesktopCheck.Kind.Untested?muted:warn;
   Txt("Gpt").Text=!current.Known?"状态未知":gpt?"已运行  ·  PID "+current.Gpt.First():"未打开";
   Txt("Gpt").Foreground=gpt?good:muted;
   Txt("Access").Text=Bridge.Access();Txt("Access").Foreground=Txt("Access").Text.Contains("已拒绝")?warn:muted;
   Txt("Engine").Text=stoppingRoute?"正在关闭":linked?"Skydive 规则  ·  便携模式":route!=null&&route.Alive?"正在确认组件":"未启用";
   Txt("Engine").Foreground=linked?good:muted;
   Txt("Flow").Text=current.Sky.Count>1?"多个活动实例，暂停判断":!current.Known?"正在核对进程":id>0&&!linked?"PID "+id+"  ·  "+flow.Text:id==0&&current.Exiting.Count>0?"已关窗口  ·  "+current.Exiting.Count+" 个进程退出中":flow.Text;
   Txt("Flow").Foreground=current.PauseLaunch?warn:flow.Through?good:flow.Waiting?warn:muted;
   bool pending=current.PauseLaunch;
   bool canRetry=offeredStart!=null;
   bool unavailable=display==DesktopCheck.Kind.Busy&&!sky;
   string label=stoppingRoute?"正在关闭":busy?"正在打开":testingDisplay?"正在检测":staleMic>0?"旧会话占麦克风":frozen?"浮窗无响应":!current.Known?"状态未知":unavailable?"捕获暂不可用":canRetry?"可手动试开":pending?"旧进程未释放":current.Sky.Count>1?"多个实例":sky&&!linked?"已打开":flow.Label;
   Txt("State").Text=label;
   if(label!=lastState){Log("state "+label);lastState=label;}
   ((System.Windows.Shapes.Ellipse)win.FindName("Dot")).Fill=new SolidColorBrush(frozen||pending?Color.FromRgb(255,148,111):flow.Through?Color.FromRgb(112,243,198):Color.FromRgb(238,209,151));
   Txt("Hint").Text=busy?progress:testingDisplay?"正在检测主屏捕获接口和录音会话。不取画面、不开麦，不会自动启动应用。":
    staleMic>0?"Windows 仍将 "+staleMic+" 个旧 Skydive 列为正在用麦克风。请先保护谈话隐私，断开语音 TCP 不会释放录音设备。":
    unavailable?"主屏捕获接口暂不可用。请先停止其他录屏或共享，再点「检测捕获」。无需反复重开 GPT。":
    canRetry?"旧进程还在，但本次捕获接口可用，未发现旧录音占用。可在 60 秒内手动试开一次。":
    pending&&notice!=""?notice:
    pending&&display==DesktopCheck.Kind.Ready&&current.Gpt.Count==0?"主屏接口可用。请先正常打开 ChatGPT，再点「检测捕获」复核。":
    pending&&display==DesktopCheck.Kind.Ready?"接口上次检测可用。检查已过期或会话有变化。可点「检测捕获」重新核实。":
    pending?LaunchRecovery.Prompt(current.Exiting.Count):
    voiceNotice!=""&&DateTime.UtcNow<voiceNoticeUntil?voiceNotice:
    frozen&&canDrop?"浮窗连续多次未响应。可以先断开语音 TCP，再回到 Skydive 重试。仍无响应时可只结束本轮 Skydive。":
    frozen?"浮窗连续多次未响应。可先点「复查浮窗」，仍然卡住时选择「只结束 Skydive」。ChatGPT 会保留。":
    notice!=""?notice:
    !current.Known?"无法核对进程，稍后将自动复查。":
    current.Sky.Count>1?"检测到多个活动会话，未打开新窗口。请在 Skydive 内退出不需要的会话。":
    !gpt?"ChatGPT 还没打开。启动时会先提示你，正常打开 ChatGPT 后再进入 Skydive。":
    mic.delayed&&sky?"Windows 仍在查询录音设备。若刚切换耳机，请等设备就绪后再打开麦克风。":
    mic.Unavailable&&sky?"Windows 暂无默认录音设备。请连接耳机后点 Retry，或选 Continue without voice 继续打字。":
    !sky&&linked?"专用分流已就绪。重新打开 Skydive 会沿用本次分流，无需再次授权。":
    !sky?"ChatGPT 已打开。启动时只为 Skydive 分流，保留 GPT 当前连接。":
    !linked?"Skydive 正在运行。可直接返回当前窗口，或为新连接启用分流。现有连接会保留。":
    voiceReply&&voice.seconds>=10?"语音 TCP 上次收到数据已有 "+voice.seconds+" 秒。静音时可能正常。一直没有回答时可断开语音后重试。":
    voiceReply?"语音 TCP 已收到数据。若说话后一直没反应，可尝试断开语音连接，再在 Skydive 内重试。":
    canDrop?"语音 TCP 正在等待回包。若一直没有回答，可断开语音连接后重试。":
    flow.Through?"已收到 Skydive 主站的加密握手响应。请用一条文字回复和一次语音分别确认实际体验。":
    flow.Waiting?"Skydive 已进入专用端口，但尚未完成转发。请检查 Clash 线路。":
    "正在等待 Skydive 主站响应。若有设置或用量提示，请先查看提示。";
   Btn("Open").Content=warmingUp?"取消启动":busy?"正在打开…":canRetry?"尝试启动一次":pending||!current.Known?LaunchRecovery.ActionText:unavailable?"重新检测捕获…":health.Delayed?"复查浮窗":sky?"返回 Skydive":"启动 Skydive";
   Btn("Open").ToolTip=warmingUp?"仅取消后续启动，保留 ChatGPT。":canRetry?"复用已运行的 GPT，仅请求一次。若状态变化会自动取消。":pending?"只检查占用，即使刚好释放也不会自动打开 Skydive。":null;
   if(frozen)Txt("Note").Text="断开语音可能中断本轮通话。只结束 Skydive 会丢失未保存的任务，请先确认。";
   else if(staleMic>0)Txt("Note").Text="可先把耳机静音。若持续占用，确认没有通话后可在 Windows 服务中重启 Windows Audio。所有应用的声音会短暂中断。";
   else if(unavailable)Txt("Note").Text="Windows 返回 0x887A0022。浮层或远程工具在运行，不代表它们就是占用者。";
   else if(canRetry)Txt("Note").Text="本次检测只确认接口可以申请，不保证 Skydive 能控制屏幕。不会自动重试。";
   else if(pending&&recheckedAt!=DateTime.MinValue)Txt("Note").Text=recheckedAt.ToString("HH:mm:ss")+" 已复查。若已停止其他录屏和共享，可点「检测捕获」检查接口。";
   else if(pending)Txt("Note").Text=LaunchRecovery.Reminder;
   else if(canDrop)Txt("Note").Text=voice.Detail;
   else if(current.Exiting.Count>0)Txt("Note").Text="另有 "+current.Exiting.Count+" 个旧进程尚未释放。保留当前会话，不重复开启。";
   else if(!probing)Txt("Note").Text=healthy?"网站可用，屏幕捕获和语音仍需单独确认。":"网站检测只验证本机代理。它不能保证 Skydive 会话或语音正常。";
   bool available=!busy&&!confirming&&!stoppingRoute&&!quitting;
   Btn("TestDisplay").IsEnabled=available&&DesktopCheck.CanProbe(current);
   Btn("Open").IsEnabled=warmingUp?!warmup.Cancelled:available&&current.Sky.Count<=1;
   Btn("Retry").IsEnabled=available;
   Btn("Retry").Content=CanAttach()?"启用分流":"分流说明";
   Btn("Retry").ToolTip=CanAttach()?"保留当前窗口，只对后续新连接使用分流。需要管理员确认。":"查看分流范围和使用说明。";
   voiceCommand.Enabled=Btn("DropVoice").IsEnabled=canDrop&&available;
   stopCommand.Enabled=Btn("Stop").IsEnabled=current.Single(id)&&available;
   Btn("Stop").Content="只结束 Skydive…";
   Btn("Folder").IsEnabled=available||warmingUp&&!warmup.Cancelled;
   tray.Text="Skydive 启动器 · "+label+(probing?" · 检查中":healthy?" · 网站可访问":" · 网站待检查");
  }
  void Options(){
   if(confirming||busy||quitting)return;
   MessageBox.Show(win,"保留当前 ChatGPT。它未打开时，启动器会先提示再打开它。\n\n分流规则只针对 Skydive 指定端口。ProxyBridge 使用 WinDivert 驱动，底层可处理其他应用的流量，并可能留下该程序的防火墙入站规则。授权时核对发布者 Sourav Kalal。不会开启 TUN 或更改系统代理。\n\n已有窗口可直接返回。启用分流只影响后续新连接，已有连接不会自动迁移。「主站有响应」只表示收到握手响应。\n\n结束使用时先在 Skydive 内退出，再选「退出启动器」。选择「是」可请求 Windows 停止本次驱动。","分流说明",MessageBoxButton.OK,MessageBoxImage.Information);
  }

  async void Check(){
   if(probing||quitting)return;
   nextAudio=nextSetup=DateTime.MinValue;ReadSetup();probing=true;config=Bridge.ProxyVersion();Btn("Check").IsEnabled=false;Txt("When").Text="正在检查…";
   Txt("Net").Text="正在连接…";Txt("Net").Foreground=muted;Txt("Proxy").Text="正在读取…";
   Txt("Note").Text="检测沿用 Windows 系统代理，不会更改 Clash、路由或权限。";
   var task=Task.Run(()=>Bridge.Probe());
   var complete=await Task.WhenAny(task,Task.Delay(10000));
   if(quitting)return;
   var r=complete==task?task.Result:new Bridge.Result{Message="检测超时"};
   clashPort=r.Port;
   healthy=r.Good;probing=false;
   Txt("Net").Text=r.Message;Txt("Net").Foreground=healthy?good:warn;
   Txt("Proxy").Text=r.Route;
   Txt("When").Text=DateTime.Now.ToString("HH:mm:ss")+" 检查";
   Txt("Note").Text=healthy?"语音也可能使用 UDP。没有观察到 TCP 连接时，请以实际回复为准。":"请核对系统代理和网络后重试。网站检测失败时仍可尝试打开 Skydive。";
   Btn("Check").IsEnabled=true;Log("HTTPS "+r.Route+"  "+r.Message);Refresh();
  }
  internal void Launch(){
   if(busy||stoppingRoute){if(!confirming&&!quitting)Panel();return;}
   LaunchCore(false);
  }
  async void LaunchCore(bool attach,CheckedStart check=null){
   if(quitting||busy||confirming||stoppingRoute)return;
   if(!attach&&check==null&&launched&&debounce.ElapsedMilliseconds<1900){Panel();return;}
   var first=Bridge.Inspect();
   if(check!=null&&!check.Matches(first)){Panel();return;}
   if(!attach&&first.PauseLaunch&&check==null){notice="";Panel();return;}
   if(!attach&&first.Sky.Count==0&&display==DesktopCheck.Kind.Busy&&DateTime.Now-displayAt<TimeSpan.FromMinutes(2)){Panel();return;}
   int existing=0;
   if(attach){
    if(!CanAttach())return;
    existing=current.Sky[0];
    confirming=true;
    try{
     if(MessageBox.Show(win,"保留你正在使用的 Skydive，仅为后续新连接启用本机分流。已经建立的连接不会切换。\n\n需要管理员确认。ProxyBridge 会加载 WinDivert 网络驱动，可能添加本程序的入站放行规则。若无线或蓝牙不稳定，可取消并继续使用现有窗口。\n\n是否继续？","为当前 Skydive 启用分流",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
    }finally{confirming=false;}
   }
   launched=true;debounce.Restart();busy=true;notice="";cycles=0;timer.Interval=TimeSpan.FromMilliseconds(450);
   progress="正在确认 ChatGPT 状态…";Refresh();if(!probing)Check();
   bool cleanup=false,created=false;
   try{
   try{
    var step=current.Decide(Linked());
    if(step==StartStep.Unknown)throw new IOException("无法安全核实应用状态，请稍后再试。");
    if(check!=null&&!check.Matches(current)){Panel();return;}
    if(current.PauseLaunch&&check==null){Panel();return;}
    if(attach&&(!current.CanPrepare(existing)||step!=StartStep.Previous))throw new IOException("当前会话已发生变化，未启用分流。");
    if(step==StartStep.Multiple)throw new IOException("有多个活动中的 Skydive。为保护现有会话，未重复启动。");
    if(step==StartStep.ReturnToExisting||step==StartStep.Stale){ReturnToCurrent(current.Sky[0]);return;}
    if(step==StartStep.OpenChatGPT){
     if(MessageBox.Show("ChatGPT 还没有打开。现在正常打开 ChatGPT，等它就绪后再启动 Skydive 吗？","Skydive 启动器",MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK){Panel();return;}
     progress="正在正常启动 ChatGPT，等它就绪后再打开 Skydive…";Refresh();
     if(current.Sky.Count>0||!current.Known||current.PauseLaunch){Panel();return;}
     if(current.Gpt.Count==0)await ActivateOnce(true);
    }
    if(!attach&&check==null&&(step==StartStep.OpenChatGPT||current.Gpt.Count!=1||current.GptAgeMs<HostWarmup.GraceMs)){
     if(!(await WaitForHostReady()))return;
    }
    if(!attach&&(current.Sky.Count>0||(current.PauseLaunch&&check==null))){Panel();return;}
    if(!current.CanPrepare(existing,check))throw new IOException("会话状态已变化，请稍后查看。");
    if(route==null||!route.running||!route.Alive){
     if(route!=null&&!(await EndRoute()))throw new IOException("上次的分流组件尚未退出，请稍后再试。");
     baseline=totalBase=failBase=mediaBase=0;route=new Route(Log);created=true;
     progress="请核对发布者 Sourav Kalal。批准将加载网络驱动，可能添加该程序的防火墙规则。";Refresh();
     Panel();
     await Task.Delay(200);
     var next=route;
     await Task.Run(()=>next.Start(existing,check));
    }
    if(!route.Alive||!route.running)throw new IOException("分流组件尚未就绪。");
    if(await Task.Run(()=>Support.Target())!=route.upstream)throw new IOException("Clash 端口有变化。请从托盘退出分流后再试。");
    progress="分流已就绪，正在通过当前 ChatGPT 打开 Skydive…";Refresh();
    if(!current.Known||current.Gpt.Count==0)throw new IOException("未能核实当前 ChatGPT，已暂停。");
    if(attach){
     if(!current.CanPrepare(existing))throw new IOException("会话已变化，未重复打开 Skydive。");
     notice="已启用新连接分流，现有会话已保留。未连接时可在 Skydive 内重试。";
     Log("route attached to existing session "+existing);Panel();return;
    }
    if(current.Sky.Count!=0){Panel();return;}
    if(!current.CanPrepare(0,check))throw new IOException("会话已变化或检查已过期，已暂停打开 Skydive。");
    if(check!=null){
     progress="正在复核本次录音占用和进程状态…";Refresh();
     var latest=await CurrentInput();
     if(latest.delayed)throw new IOException("录音设备查询较慢，已取消本次试开。");
     var snapshot=Bridge.Inspect();
     if(!check.Matches(snapshot)||latest.owners==null||!latest.owners.complete||latest.owners.ambiguous||latest.owners.Stale(snapshot)>0)
      throw new IOException("会话或录音状态已变化，请先复查占用。");
    }
    await ActivateOnce(false);
    progress="已向 ChatGPT 请求打开 Skydive，正在确认是否启动…";Refresh();
    int found=0;
    for(int i=0;i<55&&!quitting;i++){
     await Task.Delay(350);if(quitting)return;Refresh();
     if(!route.Alive)throw new IOException("分流进程已退出。");
     if(!current.Known||current.Sky.Count!=1){found=0;continue;}
     if(++found<4)continue;
     if(health.Stalled){Panel();return;}
     if(health.Delayed)continue;
     if(flow.Through){win.Hide();return;}
     if(found>22){Panel();return;}
    }
    Refresh();
    if(current.Sky.Count>0){Panel();return;}
    notice=current.Known?"已向 ChatGPT 发送打开请求，但没有检测到新的 Skydive。请核对官方入口和登录状态。":"暂时无法确认 Skydive 是否已启动，未重复请求。";
    Log("activation unconfirmed after waiting, active="+current.Sky.Count+" exiting="+current.Exiting.Count);
    cleanup=route!=null&&LaunchRecovery.ReleaseAttempt(created,route.running,attach,false,current);
   }catch(Exception e){
    var native=e as System.ComponentModel.Win32Exception;
    notice=native!=null&&native.NativeErrorCode==1223?"已取消分流授权。现有窗口已保留。":e is IOException?e.Message:e is System.Net.Sockets.SocketException?"分流端口已被占用，已暂停。":"启动未完成。请检查应用权限和分流组件。";
    Log("startup "+e.GetType().Name+" "+e.HResult.ToString("X8")+" "+notice);
    current=Bridge.Inspect();
    cleanup=route!=null&&LaunchRecovery.ReleaseAttempt(created,route.running,attach,true,current);
   }
   if(cleanup&&!(await EndRoute()))notice="分流程序未退出，请稍后查看。";
   }finally{
    busy=false;
    var previousWait=warmup;warmup=null;
    if(previousWait!=null&&previousWait.Quit)Shutdown(previousWait.Interactive);
    else if(!quitting)Refresh();
   }
   if(!quitting)Panel();
  }
  async Task<bool> EndRoute(){
   if(route==null)return true;
   if(stoppingRoute)return false;
   stoppingRoute=true;
   try{
    var pending=route;
    bool done=await Task.Run(()=>pending.Stop());
    if(done){route=null;flow.Clear(0);}
    return done;
   }catch(Exception e){Log("close helper "+e.GetType().Name);return false;}
   finally{stoppingRoute=false;}
  }

  async void DisconnectVoice(){
   if(confirming||busy||quitting||stoppingRoute)return;
   Refresh();
   if(!Linked()||!current.Single(lastId))return;
   int pid=lastId;
   var relay=route.gate;
   var selected=relay.ReadVoice(pid);voiceNotice="";
   if(selected.Count==0){voiceNotice="当前没有可断开的语音 TCP 连接。";voiceNoticeUntil=DateTime.UtcNow.AddSeconds(8);Refresh();return;}
   confirming=true;
   try{
    var message="仅断开当前 "+selected.Count+" 条语音 TCP 连接，正在进行的语音可能中断。不会退出 Skydive 或 GPT，也不会操作麦克风、UDP 或其他连接。\n\n请回到 Skydive 使用 Retry 或麦克风按钮重试。是否断开？";
    if(MessageBox.Show(win,message,"断开本轮语音连接",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
    if(!Linked()||route.gate!=relay){voiceNotice="连接已变化，未断开。";return;}
    int removed=await Task.Run(()=>Bridge.Inspect().Single(pid)?relay.DisconnectVoice(selected,pid):0);
    Log("user disconnected voice TCP channels="+removed);
    voiceNotice=removed>0?"已断开 "+removed+" 条语音连接。请在 Skydive 点 Retry 或麦克风重新连接。":"原连接已结束或会话已变化，保留当前连接。";
   }catch{voiceNotice="未能确认断开结果，请核对当前连接。";}
   finally{confirming=false;voiceNoticeUntil=DateTime.UtcNow.AddSeconds(10);Refresh();}
  }
  async void Stop(){
   if(confirming||busy||quitting||stoppingRoute)return;
   Refresh();if(!current.Known||current.Sky.Count!=1)return;
   int id=current.Sky[0];confirming=true;
   try{
    if(await Bridge.StopOne(id,()=>MessageBox.Show(win,"将强制结束当前正在使用的 Skydive（PID "+id+"）。未完成的会话会中断，首次设置可能无法保存。ChatGPT 主窗口和启动器会保留。\n\n确认结束这个活动会话？","处理卡住的 Skydive",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)){
     notice="该轮 Skydive 已结束。ChatGPT 保持运行。";Log("user ended Skydive "+id);
    }
   }catch(Exception e){MessageBox.Show(win,e.Message,"未结束进程",MessageBoxButton.OK,MessageBoxImage.Information);}
   finally{confirming=false;Refresh();}
  }
  internal void Quit(){Shutdown(false);}
  void QuitInteractive(){Shutdown(true);}
  async void Shutdown(bool interactive){
   if(confirming||quitting||stoppingRoute)return;
   if(warmingUp){warmup.Cancel(true,interactive);return;}
   if(busy){if(interactive)Panel();return;}
   bool askDriver=interactive&&DriverCleanup.Query()==DriverCleanup.Kind.Own;
   bool stopDriver=false;
   bool activeSky=route!=null&&route.Alive&&Bridge.Inspect().Sky.Count!=0;
   if(askDriver){
    string note=activeSky?"当前 Skydive 仍在运行。退出分流可能中断本次会话，ChatGPT 会保留。\n\n":"";
    confirming=true;
    try{
     var decision=MessageBox.Show(note+"退出启动器时，要同时停止本次临时网络驱动吗？\n\n「是」关闭分流并请求 Windows 停止驱动。请确认 sc.exe 的发布者为 Microsoft Windows。\n「否」关闭分流，驱动可能保留到系统重启。\n「取消」继续使用。","退出 Skydive 启动器",MessageBoxButton.YesNoCancel,MessageBoxImage.Question,activeSky?MessageBoxResult.Cancel:MessageBoxResult.Yes);
     if(decision==MessageBoxResult.Cancel)return;
     stopDriver=decision==MessageBoxResult.Yes;
    }finally{confirming=false;}
   }else if(activeSky){
    confirming=true;bool end=false;
    try{end=MessageBox.Show("退出会停止专用分流，可能中断 Skydive 当前会话。ChatGPT 和 Skydive 窗口将保留。确认退出吗？","退出启动器",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;}
    finally{confirming=false;}
    if(!end)return;
   }
   if(!(await EndRoute())){notice="分流组件仍在运行，请先退出本次 ProxyBridge_CLI，再退出启动器。";Panel();return;}
   quitting=true;timer.Stop();tray.Visible=false;
   if(stopDriver){
    var msg=await Task.Run(()=>DriverCleanup.StopAfterConsent());
    Log(msg==null?"temporary driver stopped":"driver stop unconfirmed");
    if(msg!=null)MessageBox.Show(msg,"退出 Skydive 启动器",MessageBoxButton.OK,MessageBoxImage.Information);
   }
   Log("tray exit");app.Shutdown();
  }
  public void Dispose(){timer.Stop();if(route!=null&&!stoppingRoute)route.Stop();tray.Visible=false;tray.Dispose();menu.Dispose();mark.Dispose();}
  static int Verify(){
   var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true};
   try{
    Route.Verify();
    int p=Support.Target();
    output.WriteLine("Component hashes matched. Port "+p+".");
    output.WriteLine(Route.ProfileText(p));
    return 0;
   }catch(Exception e){output.WriteLine(e.GetBaseException().Message);return 2;}
  }
  static int Diagnose(){
   var output=new System.IO.StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true};
   var s=Bridge.Inspect();var n=Bridge.Probe();
   var f=new Connections();
   int port=0;try{port=Support.Target();}catch{}
   if(s.Sky.Count==1)f.Sample(s.Sky[0],port);
   output.WriteLine("Microphone="+Inputs.Read().Text);
   output.WriteLine("Skydive TCP="+f.Text);
   output.WriteLine("ChatGPT="+Bridge.Ids(s.Gpt)+" Skydive="+Bridge.Ids(s.Sky));
   output.WriteLine(Bridge.Access()+" / "+n.Route+" / "+n.Message);
   return n.Good?0:2;
  }
  static int InspectOnly(){
   var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true};
   var s=Bridge.Inspect();
   output.WriteLine("ChatGPT="+Bridge.Ids(s.Gpt)+" Skydive="+Bridge.Ids(s.Sky)+" exiting="+Bridge.Ids(s.Exiting)+" known="+s.Known);
   output.WriteLine("Setup="+SetupState.Describe(SetupState.Read()));
   output.WriteLine(s.PauseLaunch?"Pending Skydive resources. Recheck only, no activation or new route.":"No route / already routed: "+s.Decide(false)+" / "+s.Decide(true));
   output.WriteLine("Desktop="+s.CompanionText);
   return s.Known?0:2;
  }
  static int InspectInput(){
   var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false)){AutoFlush=true};
   var query=Task.Run(()=>Inputs.Read());
   if(!query.Wait(4000)){output.WriteLine(Inputs.Delayed.Text);return 2;}
   var m=query.Result;var s=Bridge.Inspect();
   output.WriteLine("Input="+m.Text);
   output.WriteLine("Sessions="+(m.owners==null?"暂时无法确认":m.owners.Text(s)));
   if(m.owners==null||!s.Known||!m.owners.complete)return 2;
   return m.owners.Stale(s)>0?3:0;
  }
  [STAThread] static int Main(string[] args){
   if(args.Contains(DesktopCheck.Argument))return DesktopCheck.Worker();
   try{
    ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
    if(args.Contains("--verify"))return Verify();
    if(args.Contains("--inspect"))return InspectOnly();
    if(args.Contains("--input-status"))return InspectInput();
    if(args.Contains("--diagnose"))return Diagnose();
    bool panel=args.Contains("--panel"),idle=args.Contains("--tray-only");bool first;
    using(var mutex=new Mutex(false,Key("Single"),out first)){
     using(var open=new EventWaitHandle(false,EventResetMode.AutoReset,Key("Open")))
     using(var stop=new EventWaitHandle(false,EventResetMode.AutoReset,Key("Stop")))
     using(var show=new EventWaitHandle(false,EventResetMode.AutoReset,Key("Show"))){
      if(args.Contains("--quit")){if(!first)stop.Set();return 0;}
      if(!first){
       // Another copy may be from an earlier version. Never forward Start
       // across versions while stale processes still hold shared resources.
       if(!idle){
        var state=Bridge.Inspect();
        (panel||!state.Known||state.PauseLaunch?show:open).Set();
       }
       return 0;
      }
      var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
      using(var controller=new Launcher(app,idle)){
       var a=ThreadPool.RegisterWaitForSingleObject(open,(o,t)=>app.Dispatcher.BeginInvoke(new Action(controller.Launch)),null,-1,false);
       var b=ThreadPool.RegisterWaitForSingleObject(show,(o,t)=>app.Dispatcher.BeginInvoke(new Action(controller.Panel)),null,-1,false);
       var c=ThreadPool.RegisterWaitForSingleObject(stop,(o,t)=>app.Dispatcher.BeginInvoke(new Action(controller.Quit)),null,-1,false);
       app.Startup+=(s,e)=>{if(panel)controller.Panel();else if(!idle)controller.Launch();};
       try{return app.Run();}finally{a.Unregister(null);b.Unregister(null);c.Unregister(null);}
      }
     }
    }
   }catch(Exception e){MessageBox.Show("启动器无法运行。\n"+e.GetBaseException().Message,"Skydive 启动器",MessageBoxButton.OK,MessageBoxImage.Error);return 1;}
  }
 }
}
