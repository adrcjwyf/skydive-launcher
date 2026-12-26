using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Collections.Generic;
using SkyLaunch;
class BuildTools {
 static byte[] Render(Visual v,int n,int h){
  var bitmap=new RenderTargetBitmap(n,h,96,96,PixelFormats.Pbgra32);
  bitmap.Render(v);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bitmap));
  using(var ms=new MemoryStream()){enc.Save(ms);return ms.ToArray();}
 }
 static void Art(){
  var parts=new List<byte[]>();int[] sizes={16,20,24,32,40,48,64,128,256};
  foreach(int n in sizes){
   var vis=new DrawingVisual();
   using(var g=vis.RenderOpen()){
    g.PushTransform(new ScaleTransform(n/64.0,n/64.0));
    g.DrawRoundedRectangle(new LinearGradientBrush(Color.FromRgb(12,38,68),Color.FromRgb(15,100,92),55),null,new Rect(1,1,62,62),15,15);
    g.DrawGeometry(Brushes.White,null,Geometry.Parse("M 9,28 L 54,11 23,36 Z"));
    g.DrawGeometry(new SolidColorBrush(Color.FromRgb(98,230,205)),null,Geometry.Parse("M 27,39 L 54,11 39,54 Z"));
    g.DrawGeometry(new SolidColorBrush(Color.FromRgb(144,222,250)),null,Geometry.Parse("M 22,40 L 25,43 11,52 Z"));
    g.Pop();
   }
   parts.Add(Render(vis,n,n));if(n==128)File.WriteAllBytes("IconPreview.png",parts[parts.Count-1]);
  }
  using(var w=new BinaryWriter(File.Create("Launcher.ico"))){
   w.Write((ushort)0);w.Write((ushort)1);w.Write((ushort)sizes.Length);int pos=6+16*sizes.Length;
   for(int i=0;i<sizes.Length;i++){
    w.Write((byte)sizes[i]);w.Write((byte)sizes[i]);w.Write((ushort)0);w.Write((ushort)1);w.Write((ushort)32);
    w.Write(parts[i].Length);w.Write(pos);pos+=parts[i].Length;
   }
   foreach(var p in parts)w.Write(p);
  }
 }
 static void Assert(bool pass,string detail){if(!pass)throw new Exception(detail);Console.WriteLine("OK "+detail);}
 [STAThread] static int Main(){
  try{Run();return 0;}
  catch(Exception error){Console.Error.WriteLine("FAIL "+error.GetBaseException().Message);return 2;}
 }
 static void Run(){
  Art();
  var w=Launcher.MakeWindow();
  foreach(string k in "Hide Open Check Stop Gpt Net Access Proxy State Dot When Hint Note Flow Engine Folder Retry Voice Mic Setup WindowReply DropVoice SessionUse DesktopStatus DisplayResult TestDisplay".Split(' '))Assert(w.FindName(k)!=null,k);
  Func<string,SetupState.Kind> xml=body=>SetupState.Parse(System.Text.Encoding.UTF8.GetBytes("<plist version='1.0'><dict>"+body+"</dict></plist>"));
  Assert(SetupState.Parse(System.Text.Encoding.UTF8.GetBytes("<plist version='1.0'><dict/></plist>"))==SetupState.Kind.Empty,"empty file is not completion");
  Assert(xml("<key>skydive.bundledSetupComplete</key><true/>")==SetupState.Kind.Saved,"read completed XML");
  Assert(xml("<key>skydive.bundledSetupComplete</key><false/>")==SetupState.Kind.Empty,"false is not completion");
  Assert(xml("<key>skydive.bundledSetupStep</key><string>test</string>")==SetupState.Kind.Pending,"read partial XML");
  Assert(xml("<key>other</key><dict><key>skydive.bundledSetupComplete</key><true/></dict>")==SetupState.Kind.Empty,"ignore nested flag");
  Assert(xml("<key>skydive.bundledSetupComplete</key><string>true</string>")==SetupState.Kind.Unknown,"non-boolean must not infer consent");
  Assert(SetupState.Parse(new byte[]{3,2,1})==SetupState.Kind.Unknown,"unreadable file does not imply consent");
  var cases=new[]{"YnBsaXN0MDDTAQIDBAUFW25vdF90aGVfa2V5VW90aGVyXxAcc2t5ZGl2ZS5idW5kbGVkU2V0dXBDb21wbGV0ZRAqCQgPGyFAQgAAAAAAAAEBAAAAAAAAAAYAAAAAAAAAAAAAAAAAAABD","YnBsaXN0MDDTAQIDBAUGW25vdF90aGVfa2V5VW90aGVyXxAcc2t5ZGl2ZS5idW5kbGVkU2V0dXBDb21wbGV0ZRAqCQgIDxshQEJDAAAAAAAAAQEAAAAAAAAABwAAAAAAAAAAAAAAAAAAAEQ=","YnBsaXN0MDDSAQIDBFtub3RfdGhlX2tleVVvdGhlchAqCQgNGR8hAAAAAAAAAQEAAAAAAAAABQAAAAAAAAAAAAAAAAAAACI=","YnBsaXN0MDDTAQIDBAUGW25vdF90aGVfa2V5VW90aGVyXxAYc2t5ZGl2ZS5idW5kbGVkU2V0dXBTdGVwECoJVmhvdGtleQgPGyE8Pj8AAAAAAAABAQAAAAAAAAAHAAAAAAAAAAAAAAAAAAAARg==","YnBsaXN0MDDSAQIDBFtub3RfdGhlX2tleVVvdGhlchAqXxAcc2t5ZGl2ZS5idW5kbGVkU2V0dXBDb21wbGV0ZQgNGR8hAAAAAAAAAQEAAAAAAAAABQAAAAAAAAAAAAAAAAAAAEA="};
  var expect=new[]{SetupState.Kind.Saved,SetupState.Kind.Empty,SetupState.Kind.Empty,SetupState.Kind.Pending,SetupState.Kind.Empty};
  for(int i=0;i<cases.Length;i++)Assert(SetupState.Parse(Convert.FromBase64String(cases[i]))==expect[i],"binary preferences case "+i);
  var sample=Convert.FromBase64String(cases[0]);
  for(int i=0;i<sample.Length;i++)AssertTruncation(sample,i);
  var url=new Uri("https://chatgpt.com/");
  Assert(Bridge.Describe(url,url)=="系统直连","system direct");
  Assert(Bridge.Describe(url,new Uri("http://127.0.0.1:18080")).Contains("18080"),"loopback endpoint");
  Assert(!Bridge.Describe(url,new Uri("http://sample:placeholder@proxy.invalid:80")).Contains("placeholder"),"redacted details");
  Assert(Route.ProfileText(18080).Contains("Skydive.exe"),"application rule");
  Assert(!Route.ProfileText(18080).Contains("ChatGPT.exe"),"GPT excluded");
  Assert(Relay.Eligible("chatgpt.com")&&!Relay.Eligible("chatgpt.com.example.org"),"domain boundary");
  Assert(Relay.VoiceAddress("102.37.57.54")&&Relay.VoiceAddress("104.211.223.134"),"two entries from the public voice list");
  Assert(!Relay.VoiceAddress("127.0.0.1")&&!Relay.VoiceAddress("192.0.2.9")&&!Relay.VoiceAddress("10.0.0.1")&&!Relay.VoiceAddress("102.37.57.54.example.com"),"reject unlisted voice targets");
  Assert(LaunchOrder.Decide(true,0,0,false)==StartStep.OpenChatGPT,"closed GPT prompts normal launch first");
  Assert(LaunchOrder.Decide(true,1,0,false)==StartStep.OpenSkydive,"open GPT retained");
  Assert(LaunchOrder.Decide(true,1,1,true)==StartStep.ReturnToExisting,"no second activation for routed window");
  Assert(LaunchOrder.Decide(true,1,1,false)==StartStep.Previous,"preserve active user session");
  Assert(LaunchOrder.Decide(true,0,1,false)==StartStep.Stale,"stale process");
  Assert(LaunchOrder.Decide(false,0,0,false)==StartStep.Unknown,"unknown process state");
  var trial=new Bridge.Snapshot();
  trial.RecordSky(101,true,true,1);
  Assert(trial.Sky.Count==0&&trial.Exiting.Contains(101)&&!trial.Single(101),"pending cleanup does not count as active");
  Assert(trial.PauseLaunch,"one pending exit pauses reactivation even with GPT closed");
  trial.Gpt.Add(100);
  Assert(!trial.CanPrepare(0),"an unresolved process cannot authorize a new proxy before teardown");
  trial.RecordSky(102,true,true,259);
  Assert(trial.Single(102)&&!trial.CanPrepare(0)&&trial.CanPrepare(102)&&!trial.CanPrepare(101),"one live plus one exiting, preserve live PID");
  Assert(LaunchOrder.Decide(trial.Known,1,trial.Sky.Count,false)==StartStep.Previous,"existing open window retained with optional routing");
  trial.RecordSky(9,true,true,0);
  Assert(trial.Single(102)&&trial.Exiting.Count==2,"normal and abnormal exit ignored");
  Assert(!trial.RepeatedExit,"active session still accessible with stale processes");
  var leftovers=new Bridge.Snapshot();leftovers.RecordSky(101,true,true,1);
  Assert(leftovers.PauseLaunch,"one pending exit with an unknown parent still owns resources");
  leftovers.RecordSky(102,true,true,1);
  Assert(leftovers.RepeatedExit&&leftovers.Sky.Count==0,"multiple pending exits show status without automatically starting another");
  leftovers.Gpt.Add(100);
  Assert(!leftovers.CanPrepare(0),"two pending exits with unknown owners cannot authorize a new driver request");
  var reused=new Bridge.Snapshot();
  reused.Gpt.Add(100);
  reused.RecordSky(103,true,true,1);
  Assert(!reused.CanPrepare(0),"pending exit created by this ChatGPT pauses new routing even with a single old process");
  reused.RecordSky(104,true,true,1);
  Assert(!reused.CanPrepare(0),"one current and one previous exit block activation on the old host");
  reused.Gpt.Clear();reused.Gpt.Add(110);
  Assert(reused.PauseLaunch&&!reused.CanPrepare(0),"old resources survive across GPT restarts");
  var backlog=new Bridge.Snapshot();
  for(int i=1;i<=5;i++)backlog.RecordSky(300+i,true,true,1);
  backlog.Gpt.Add(500);
  Assert(backlog.PauseLaunch&&!backlog.CanPrepare(0),"five pending exits must prevent reactivation even on a new host");
  backlog.Gpt.Clear();
  Assert(backlog.PauseLaunch,"closing GPT does not clear old desktop resources");
  var ready=new Bridge.Snapshot();ready.Gpt.Add(501);
  Assert(ready.CanPrepare(0)&&!ready.PauseLaunch,"a clean system can launch without a manual restart");
  reused.Gpt.Clear();reused.Gpt.Add(100);
  reused.RecordSky(105,true,true,259);
  Assert(reused.CanPrepare(105)&&!reused.CanPrepare(0),"a live session takes priority over stale siblings");
  CheckRecovery();
  CheckWarmUp();
  CheckV36Additions();
  trial.RecordSky(222,true,true,259);
  Assert(!trial.Single(102)&&!trial.CanPrepare(102)&&LaunchOrder.Decide(trial.Known,1,trial.Sky.Count,true)==StartStep.Multiple,"two live sessions protected");
  var uncertain=new Bridge.Snapshot();uncertain.Gpt.Add(1);uncertain.RecordSky(1,true,false,0);
  Assert(!uncertain.Known&&!uncertain.CanPrepare(0),"failed status query cannot authorize new route");
  var spoof=new Bridge.Snapshot();spoof.Gpt.Add(1);spoof.RecordSky(1,false,true,259);
  Assert(!spoof.Known&&!spoof.CanPrepare(1),"matching name alone does not count");
  Assert(new Inputs.Summary{count=0}.Unavailable,"detect no input without recording");
  var device=new System.Threading.Tasks.TaskCompletionSource<Inputs.Summary>();
  bool slow=false;
  var probe=Inputs.Observe(device.Task,()=>slow=true,0);
  Assert(slow&&!probe.IsCompleted,"slow device enumeration remains a single outstanding read");
  Assert(!Inputs.Delayed.Unavailable&&Inputs.Delayed.Text.Contains("较慢"),"slow device query is distinct from an absent microphone");
  device.SetResult(new Inputs.Summary{count=1,comms=true});
  Assert(probe.GetAwaiter().GetResult().comms,"a recovered device read replaces the delay warning");
  slow=false;
  Inputs.Observe(device.Task,()=>slow=true,0).GetAwaiter().GetResult();
  Assert(!slow,"a prompt endpoint result does not show a delay");
  CheckResourceUse();
  string expected=Path.Combine(Route.Root,"WinDivert64.sys");
  Assert(DriverCleanup.Classify(null,0,0,0,expected)==DriverCleanup.Kind.Missing,"driver absent");
  Assert(DriverCleanup.Classify(@"\??\"+expected,1,4,1,expected)==DriverCleanup.Kind.Own,"temporary driver matches");
  Assert(DriverCleanup.Classify(expected+".other",1,4,1,expected)==DriverCleanup.Kind.Other,"preserve other location");
  Assert(DriverCleanup.Classify(expected,1,2,0,expected)==DriverCleanup.Kind.Other,"preserve persistent service");
  Assert(DriverCleanup.Classify(expected,1,4,0,expected)==DriverCleanup.Kind.Other,"preserve non-temporary service");
  var flow=new Connections();
  var child=new Sockets.Row{pid=222,loop=true,dest=18080,state=5};
  var blocked=new Sockets.Row{pid=111,loop=false,dest=443,state=3};
  flow.Observe(111,18080,new[]{child});
  Assert(!flow.Through&&!flow.Remote&&!flow.Waiting,"ignore child traffic");
  for(int i=0;i<3;i++)flow.Observe(111,18080,new[]{blocked,child});
  Assert(flow.Waiting&&!flow.Through,"pending external connection");
  child.pid=111;
  flow.Observe(111,18080,new[]{child});
  Assert(flow.Through,"local proxy detected");
  flow.Observe(333,18080,new[]{child});
  Assert(!flow.Through&&!flow.Remote&&!flow.Waiting,"discard prior process state");
  blocked.pid=333;blocked.state=5;blocked.v6=true;
  flow.Observe(333,18080,new[]{blocked});
  Assert(!flow.Through&&flow.Remote,"external IPv6 connection separate");
  flow.Observe(0,18080,new[]{blocked});
  Assert(!flow.Through&&!flow.Remote&&!flow.Waiting,"empty state reset");
  int self=System.Diagnostics.Process.GetCurrentProcess().Id;
  bool refused=false;try{Bridge.StopOne(self,()=>false).GetAwaiter().GetResult();}catch(InvalidOperationException){refused=true;}
  Assert(refused,"reject unrelated process without termination");
  var el=(FrameworkElement)w.Content;
  var names=new Dictionary<string,object>();foreach(string key in "Hide Open Check Stop Gpt Net Access Proxy State Dot When Hint Note Flow Engine Folder Retry Voice Mic Setup WindowReply DropVoice SessionUse DesktopStatus DisplayResult TestDisplay".Split(' '))names[key]=w.FindName(key);
  w.Content=null;
  foreach(string view in new[]{"Panel","PanelFail","Recovery","Waiting","Warming","Stalled","Cleared","Emergency"}){
   bool fail=view=="PanelFail";
   Action<string,string> set=(key,value)=>((TextBlock)names[key]).Text=value;
   set("Hint",fail?"Skydive 正在运行。可直接返回当前窗口，或为新连接启用分流。现有连接会保留。":"已启用新连接分流，现有会话已保留。未连接时可在 Skydive 内重试。");
   set("Mic",fail?"未检测到可用麦克风":"1 个可用  ·  通话输入就绪");set("Flow",fail?"等待外部连接":"已收到主站 TLS 响应");set("Engine","仅 Skydive  ·  便携模式");set("Gpt","已运行  ·  PID 10000");set("Proxy","本机代理  ·  18080");set("Net",fail?"连接超时":"可访问  ·  HTTP 200  ·  1357 ms");
   set("State",fail?"已打开":"主站有响应");set("Access","录屏 允许   ·   麦克风 允许");
   set("Setup",SetupState.Describe(fail?SetupState.Kind.Empty:SetupState.Kind.Saved));
   set("When","16:30:00 检查");set("Note",fail?"网站检测只验证本机代理。它不能保证 Skydive 会话或语音正常。":"本轮 TCP 最近发送 刚刚，最近收到 刚刚。\n仅统计经过本机中继的连接，静音或使用 UDP 时可能没有数据。");
   ((Button)names["Open"]).Content="返回 Skydive";
   ((Button)names["Retry"]).Content=fail?"启用分流":"分流说明";
   set("WindowReply",fail?"暂时无法确认":"已响应  ·  12 ms");
   set("Voice",fail?"暂无 TCP 连接":"2 路 · 刚收到数据");
   ((Button)names["DropVoice"]).IsEnabled=!fail;
   set("SessionUse",fail?"暂时无法确认":"当前 Skydive 正在使用");
   set("DesktopStatus","控制助手已启动  ·  同屏工具 2 类  ·  1 类未核实");
   set("DisplayResult",DesktopCheck.Text(DesktopCheck.Kind.Untested));
   ((Button)names["TestDisplay"]).IsEnabled=false;
   if(view=="Recovery"||view=="Waiting"||view=="Cleared"){
    bool waiting=view=="Waiting";
    set("State",waiting?"旧会话占麦克风":"旧进程未释放");
    set("Hint",waiting?"建议关注：Windows 仍将 2 个旧 Skydive 列为正在用麦克风。你仍可点「继续启动 Skydive」，但建议先将耳机静音。":LaunchRecovery.Prompt(5));
    set("Note",LaunchRecovery.Reminder);
    set("Flow","5 个旧进程未释放");
    set("SessionUse",waiting?"2 个旧进程仍在使用":"未发现活动录音会话");
    set("DisplayResult",DesktopCheck.Text(waiting?DesktopCheck.Kind.Untested:DesktopCheck.Kind.Busy));
    ((Button)names["TestDisplay"]).IsEnabled=true;
    set("Engine","未启用");set("Voice","暂无会话");set("Setup",SetupState.Describe(SetupState.Kind.Empty));
    ((Button)names["Open"]).Content=LaunchRecovery.ContinueText;
    ((Button)names["Stop"]).IsEnabled=false;
    ((Button)names["Retry"]).Content=LaunchRecovery.ActionText;
    ((Button)names["Retry"]).IsEnabled=true;
    set("WindowReply","暂无会话");
    ((Button)names["DropVoice"]).IsEnabled=false;
   }
   if(view=="Recovery"){
    set("Hint","上次检测主屏捕获暂不可用（0x887A0022），控屏可能报错。仍可直接点「继续启动 Skydive」进入（建议用于语音或文字）。");
    set("State","捕获暂不可用");
   }
   if(view=="Cleared"){
    set("State","可手动试开");
    set("DisplayResult",DesktopCheck.Text(DesktopCheck.Kind.Ready));
    set("Hint","旧进程还在，但本次捕获接口可用且无旧录音占用。点「启动 Skydive」即可直接进入。");
    ((Button)names["Open"]).Content="启动 Skydive";
   }
   if(view=="Emergency"){
    var stuckSnap=new Bridge.Snapshot();stuckSnap.Gpt.Add(10);
    for(int si=0;si<5;si++)stuckSnap.RecordSky(900+si,true,true,1,100+si,(uint)(si==0?1:2));
    set("State","旧进程内核挂起");
    set("Flow","已关窗口  ·  5 个进程退出中");
    set("Engine","未启用");set("Voice","暂无会话");set("WindowReply","暂无会话");
    set("SessionUse","未发现活动录音会话");
    set("DisplayResult",DesktopCheck.Text(DesktopCheck.Kind.Busy));
    set("Hint",LaunchRecovery.StuckHint);
    set("Note",LaunchRecovery.StuckSummary(stuckSnap));
    ((Button)names["Open"]).Content=LaunchRecovery.ContinueText;
    ((Button)names["Retry"]).Content=LaunchRecovery.ActionText;((Button)names["Retry"]).IsEnabled=true;
    ((Button)names["TestDisplay"]).IsEnabled=true;
    ((Button)names["Stop"]).IsEnabled=false;((Button)names["DropVoice"]).IsEnabled=false;
   }
   if(view=="Warming"){
    set("SessionUse","未发现活动录音会话");
    set("State","正在打开");set("Flow","尚未启动");set("Engine","未启用");
    set("Voice","暂无会话");set("WindowReply","暂无会话");
    set("Hint","正在等待 ChatGPT 初始化，已等 12 秒。可取消后续启动，ChatGPT 会保留。");
    set("Note","语音也可能使用 UDP。没有观察到 TCP 连接时，请以实际回复为准。");
    ((Button)names["Open"]).Content="取消启动";
    ((Button)names["Stop"]).IsEnabled=((Button)names["Retry"]).IsEnabled=((Button)names["DropVoice"]).IsEnabled=false;
   }
   if(view=="Stalled"){
    set("Mic",Inputs.Delayed.Text);
    set("WindowReply","连续 3 次无响应");set("State","浮窗无响应");
    set("Voice","2 路 · 128 秒前回包");
    set("Hint","浮窗连续多次未响应。可以先断开语音 TCP，再回到 Skydive 重试。仍无响应时可只结束本轮 Skydive。");
    set("Note","断开语音可能中断本轮通话。强制结束 Skydive 会丢失未保存任务且可能保留系统占用。");
    ((Button)names["Stop"]).Content="关闭 Skydive…";((Button)names["Stop"]).IsEnabled=true;
    ((Button)names["Open"]).Content="复查浮窗";
    ((Button)names["Retry"]).IsEnabled=true;
   }
   var root=new Border{Background=w.Background,Resources=w.Resources,Child=el};root.SetValue(Control.FontFamilyProperty,w.FontFamily);root.SetValue(Control.FontSizeProperty,w.FontSize);root.SetValue(Control.ForegroundProperty,w.Foreground);
   root.Measure(new Size(488,710));root.Arrange(new Rect(0,0,488,710));root.UpdateLayout();
   Assert(((ScrollViewer)el).ScrollableHeight<1,view+" fits window");
   var button=(Button)names["Open"];
   var label=new TextBlock{Text=(string)button.Content,FontFamily=button.FontFamily,FontSize=button.FontSize,FontWeight=button.FontWeight};
   label.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
   Assert(label.DesiredSize.Width<=button.ActualWidth-button.Padding.Left-button.Padding.Right,view+" primary action fits");
   var voice=(TextBlock)names["Voice"];
   var full=new TextBlock{Text=voice.Text,FontSize=voice.FontSize,FontWeight=voice.FontWeight,FontFamily=voice.FontFamily};
   full.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
   Assert(full.DesiredSize.Width<=voice.ActualWidth+1&&((Button)names["DropVoice"]).ActualWidth>=60,view+" voice status fits next to action");
   foreach(string key in new[]{"SessionUse","DesktopStatus","DisplayResult"}){
    var val=(TextBlock)names[key];
    var test=new TextBlock{Text=val.Text,FontSize=val.FontSize,FontWeight=val.FontWeight,FontFamily=val.FontFamily};
    test.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
    Assert(test.DesiredSize.Width<=val.ActualWidth+1,view+" fits "+key);
   }
   File.WriteAllBytes(view+".png",Render(root,488,710));root.Child=null;
  }
 }
 static void CheckResourceUse(){
  var owners=new RecordingOwners();
  var s=new Bridge.Snapshot();s.Gpt.Add(70);
  s.RecordSky(71,true,true,1);s.RecordSky(72,true,true,1);
  Assert(owners.Text(s).Contains("无法确认"),"unread session data is not a clean microphone");
  owners.complete=true;
  owners.Note(71,0,true);owners.Note(72,2,true);
  Assert(owners.Stale(s)==0&&owners.Text(s).Contains("未发现"),"skip idle and expired microphone sessions");
  owners.Note(71,1,true);owners.Note(71,1,true);owners.Note(72,1,true);
  Assert(owners.Stale(s)==2&&owners.Text(s).Contains("2 个旧"),"two stale owners with active microphone sessions are shown once per process");
  s.RecordSky(73,true,true,259);owners.Note(73,1,true);
  Assert(owners.Stale(s)==2&&owners.Current(s)==1,"separate current and abandoned recording sessions");
  var other=new Bridge.Snapshot();other.Gpt.Add(70);other.RecordSky(73,true,true,259);
  Assert(owners.Stale(other)==0&&owners.Text(other).Contains("当前"),"removed processes cannot keep an obsolete recording warning");
  var unknown=new Bridge.Snapshot{Known=false};
  Assert(owners.Stale(unknown)==0&&owners.Text(unknown).Contains("无法确认"),"uncertain application identity is never blamed");
  owners=new RecordingOwners{complete=true};
  owners.Note(99,1,true);
  Assert(owners.Stale(s)==0&&owners.Text(s).Contains("其他"),"do not assign unrelated input sessions to Skydive");
  owners.Note(71,1,false);owners.Note(0,1,true);
  Assert(owners.Stale(s)==0&&owners.Text(s).Contains("归属"),"do not guess who owns a shared active session");
 }
 static void CheckWarmUp(){
  var boot=new HostWarmup();
  bool tooEarly=false;
  for(int i=0;i<10;i++)tooEarly|=boot.Ready(321,i*400,false,i*400);
  Assert(!tooEarly,"cold host must not activate at the observed four-second race");
  var early=new HostWarmup();
  early.Ready(321,0,true,0);
  Assert(!early.Ready(321,4100,true,4100),"early companion process is not sufficient for immediate activation");
  Assert(early.Ready(321,10000,true,10000),"a stable early companion avoids the full fallback wait");
  Assert(!boot.Ready(321,19800,true,19800),"a newly observed desktop component needs time to settle");
  Assert(boot.Ready(321,21700,true,21700),"cold start continues after initialization settles");
  boot=new HostWarmup();
  Assert(boot.Ready(417,60000,false,0),"running ChatGPT has no cold-start delay");
  boot=new HostWarmup();
  Assert(!boot.Ready(417,20,false,0)&&boot.Ready(417,22500,false,22500),"optional component cannot block launch forever");
  boot=new HostWarmup();
  boot.Ready(417,100,true,0);
  Assert(!boot.Ready(418,400,true,6000),"replacement host cannot inherit the previous readiness");
  Assert(!boot.Ready(0,36000,true,26000),"missing or ambiguous host can never become ready");
  boot=new HostWarmup();
  boot.Ready(419,2000,true,2000);boot.Ready(419,2400,false,2400);
  Assert(!boot.Ready(419,6000,true,6000),"a disappearing initialization hint must be checked again");
  boot.Cancel(false,false);
  Assert(boot.Cancelled&&!boot.Quit&&!boot.Ready(419,32000,true,32000),"cancelled warmup must never activate an app");
  boot=new HostWarmup();
  boot.Cancel(true,true);
  Assert(boot.Cancelled&&boot.Quit&&boot.Interactive&&!boot.Ready(1,32000,false,32000),"tray exit while warming cancels activation and keeps the normal exit confirmation");
  boot=new HostWarmup();
  boot.Cancel(true,false);
  Assert(boot.Cancelled&&boot.Quit&&!boot.Interactive,"noninteractive launcher exit can cancel startup too");
 }
 static void CheckRecovery(){
  var old=new Bridge.Snapshot{HostCreated=1000};old.Gpt.Add(120);old.RecordSky(132,true,true,1,2000);
  var absent=new Bridge.Snapshot();absent.RecordSky(132,true,true,1);
  var fresh=new Bridge.Snapshot();fresh.Gpt.Add(121);fresh.RecordSky(132,true,true,1);
  var live=new Bridge.Snapshot();live.Gpt.Add(121);live.RecordSky(133,true,true,259);
  var unknown=new Bridge.Snapshot{Known=false};
  Assert(LaunchRecovery.ReleaseAttempt(true,true,false,false,old),"activation with no new child releases the newly created route on timeout");
  Assert(!LaunchRecovery.ReleaseAttempt(false,true,false,false,old),"a timeout never tears down a pre-existing route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,false,live),"a late active session keeps its new route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,false,unknown),"uncertain session state preserves a running route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,true,live),"an active session must not lose its route on a late launch error");
  Assert(LaunchRecovery.ReleaseAttempt(true,false,false,true,unknown),"a failed route setup releases partial resources");
  Assert(LaunchRecovery.ReleaseAttempt(true,true,true,true,live),"a failed attachment rolls back the newly created route");
  Assert(old.Decide(false)==StartStep.PendingExit&&absent.Decide(false)==StartStep.PendingExit,"pending previous session blocks the normal and GPT-absent launch paths");
  Assert(fresh.Decide(true)==StartStep.PendingExit&&fresh.Decide(false)==StartStep.PendingExit,"a different host or pre-existing route cannot bypass a pending exit");
  Assert(live.Decide(true)==StartStep.ReturnToExisting,"keep a valid live session usable");
  Assert(Bridge.Snapshot.DesktopTool("NVIDIA Overlay.exe")=="NVIDIA 浮层"&&Bridge.Snapshot.DesktopTool("RUSTDESK.EXE")=="RustDesk","recognize desktop companions case-insensitively");
  Assert(Bridge.Snapshot.DesktopTool("NotRustdesk.exe")==null,"desktop companion names require an exact match");
  var tools=new Bridge.Snapshot();
  tools.DesktopTools.Add(Bridge.Snapshot.DesktopTool("obs32.exe"));
  tools.DesktopTools.Add(Bridge.Snapshot.DesktopTool("obs64.exe"));
  tools.Gpt.Add(7);tools.DesktopComponentSeen=true;
  Assert(tools.DesktopTools.Count==1&&tools.CanPrepare(0),"running capture tools are context, not evidence of a conflict");
  tools.NoteDesktopTool("GameViewer",false,0);
  Assert(tools.CompanionHint.Contains("GameViewer")&&tools.CompanionHint.Contains("未核实"),"do not silently discard a companion with restricted session information");
  tools.NoteDesktopTool("GameViewer",true,(uint)Bridge.Session);
  Assert(tools.DesktopTools.Count==2&&!tools.CompanionHint.Contains("未核实"),"deduplicate restricted companion after identifying its session");
  tools.NoteDesktopTool("unrelated",true,(uint)Bridge.Session+1);
  Assert(!tools.CompanionHint.Contains("unrelated"),"ignore known other-session tools");
  Assert(DesktopCheck.Classify(unchecked((int)0x887A0022))==DesktopCheck.Kind.Busy,"unavailable capture slot is not a microphone or network failure");
  Assert(DesktopCheck.Classify(unchecked((int)0x80070005))==DesktopCheck.Kind.Denied,"capture denial stays distinct from unavailable capacity");
  Assert(DesktopCheck.Classify(0)==DesktopCheck.Kind.Ready,"successful slot creation only verifies interface availability");
  Assert(DesktopCheck.Classify(-1)==DesktopCheck.Kind.Unknown,"unrecognized failure never implies readiness");
  Assert(!DesktopCheck.CanProbe(live)&&!DesktopCheck.CanProbe(unknown)&&DesktopCheck.CanProbe(old),"capture checks require a verified idle state");
  Assert(DesktopCheck.Text(DesktopCheck.Kind.Ready).Contains("未取画面"),"never report real desktop control from a slot check");
  var clear=new RecordingOwners{complete=true};
  Assert(CheckedStart.Offer(old,old,DesktopCheck.Kind.Busy,clear)==null,"busy desktop must not allow a retry");
  Assert(CheckedStart.Offer(old,old,DesktopCheck.Kind.Ready,null)==null,"no new launch on missing audio data");
  var busy=new RecordingOwners{complete=true};busy.Note(132,1,true);
  Assert(CheckedStart.Offer(old,old,DesktopCheck.Kind.Ready,busy)==null,"old microphone use blocks a retry even after a successful capture check");
  Assert(CheckedStart.Offer(old,fresh,DesktopCheck.Kind.Ready,clear)==null,"changing GPT mid-check invalidates a retry");
  Assert(CheckedStart.Offer(old,live,DesktopCheck.Kind.Ready,clear)==null,"a new active session invalidates an old clearance");
  var permit=CheckedStart.Offer(old,old,DesktopCheck.Kind.Ready,clear);
  Assert(permit!=null&&old.CanPrepare(0,permit)&&!old.CanPrepare(0),"only an explicit verified retry may proceed past a pending exit");
  Assert(!fresh.CanPrepare(0,permit)&&!live.CanPrepare(0,permit),"do not transfer a retry across host or active session boundaries");
  Assert(!permit.Matches(old,60000),"a stale check expires without starting anything");
  var recycled=new Bridge.Snapshot{HostCreated=1000};recycled.Gpt.Add(120);recycled.RecordSky(132,true,true,1,3011);
  Assert(!recycled.CanPrepare(0,permit),"recycled process IDs do not inherit a one-time check");
  old.RecordSky(133,true,true,1);
  Assert(!old.CanPrepare(0,permit),"a new pending exit invalidates the entire check");
 }
 static void AssertTruncation(byte[] input,int count){
  var partial=new byte[count];Array.Copy(input,partial,count);
  if(SetupState.Parse(partial)==SetupState.Kind.Saved)throw new InvalidDataException("Truncated settings appear saved");
 }
 static void CheckV36Additions(){
  // Logger redaction and rotation
  string logDir=Path.Combine(Path.GetTempPath(),"SkyLaunchLogTest_"+Guid.NewGuid().ToString("N"));
  try{
   using(var logger=new Logger(logDir,8192)){
    logger.Write("token=secret123 Bearer abc.def.ghi https://chatgpt.com/api?code=xyz\r\nnewline");
    string content=File.ReadAllText(logger.LogFilePath);
    Assert(!content.Contains("secret123")&&!content.Contains("abc.def.ghi")&&!content.Contains("code=xyz"),"logger sanitizes sensitive tokens and query strings");
    Assert(content.Contains("[redacted]"),"logger marks redacted segments");
    for(int i=0;i<220;i++)logger.Write("rotation entry "+i+" padding-0123456789-0123456789-0123456789");
    Assert(File.Exists(Path.Combine(logDir,"launcher.previous.log")),"logger rotates log file when exceeding cap");
   }
  }finally{
   try{if(Directory.Exists(logDir))Directory.Delete(logDir,true);}catch{}
  }

  // Sockets IPv4/IPv6 loopback fields and OtherRoute non-leaking lookup
  var v4Row=new Sockets.Row{localLoop=true,loop=true,port=12345,dest=27153,state=5,pid=42};
  Assert(v4Row.localLoop&&v4Row.loop,"sockets row tracks local and remote loopback independently");
  Assert(!Support.OtherRoute("NoSuchProcess_"+Guid.NewGuid().ToString("N")),"OtherRoute handles absent processes cleanly");

  // Bridge.Snapshot multi-GPT resets HostCreated/GptAgeMs
  var singleHost=new Bridge.Snapshot{HostCreated=123456,GptAgeMs=5000};singleHost.Gpt.Add(10);
  Assert(singleHost.HostCreated==123456,"single host retains creation time");
  var exitingSnap=new Bridge.Snapshot();exitingSnap.RecordSky(901,true,true,1,111,2);
  Assert(exitingSnap.ExitingDetails.Count==1&&exitingSnap.FormatExitingDetails().Contains("PID=901 code=1 threads=2"),"snapshot preserves exiting thread and exit code detail");

  // LaunchRecovery.ShouldRecycleRoute
  var idleSnap=new Bridge.Snapshot();idleSnap.Gpt.Add(10);
  var activeSnap=new Bridge.Snapshot();activeSnap.Gpt.Add(10);activeSnap.RecordSky(20,true,true,259,500,8);
  Assert(!LaunchRecovery.ShouldRecycleRoute(false,false,18080,18081,idleSnap),"absent route does not trigger recycle");
  Assert(LaunchRecovery.ShouldRecycleRoute(true,false,18080,18080,activeSnap),"dead route triggers recycle");
  Assert(LaunchRecovery.ShouldRecycleRoute(true,true,18080,18081,idleSnap),"proxy port change recycles idle route");
  Assert(!LaunchRecovery.ShouldRecycleRoute(true,true,18080,18081,activeSnap),"proxy port change does not tear down active Skydive route mid-call");

  // SetupState UTF-8 binary plist & multi-file consistent Saved evaluation
  var keyBytes=System.Text.Encoding.UTF8.GetBytes("skydive.bundledSetupComplete");
  var bplist=new List<byte>();
  bplist.AddRange(System.Text.Encoding.ASCII.GetBytes("bplist00"));
  int dictOff=bplist.Count;
  bplist.Add(0xD1);bplist.Add(1);bplist.Add(2);
  int keyOff=bplist.Count;
  bplist.Add(0x7F);bplist.Add(0x10);bplist.Add((byte)keyBytes.Length);bplist.AddRange(keyBytes);
  int valOff=bplist.Count;
  bplist.Add(0x09);
  int tableOff=bplist.Count;
  bplist.Add((byte)dictOff);bplist.Add((byte)keyOff);bplist.Add((byte)valOff);
  var trailer=new byte[32];
  trailer[6]=1;trailer[7]=1;trailer[15]=3;trailer[23]=0;trailer[31]=(byte)tableOff;
  bplist.AddRange(trailer);
  Assert(SetupState.Parse(bplist.ToArray())==SetupState.Kind.Saved,"binary plist decodes UTF-8 setup key");

  string setupDir=Path.Combine(Path.GetTempPath(),"SkyLaunchSetupTest_"+Guid.NewGuid().ToString("N"));
  try{
   Directory.CreateDirectory(setupDir);
   string p1=Path.Combine(setupDir,"a.plist"),p2=Path.Combine(setupDir,"b.plist"),p3=Path.Combine(setupDir,"c.plist");
   File.WriteAllText(p1,"<plist version='1.0'><dict><key>skydive.bundledSetupComplete</key><true/></dict></plist>");
   File.WriteAllText(p2,"<plist version='1.0'><dict><key>skydive.bundledSetupComplete</key><true/></dict></plist>");
   File.WriteAllText(p3,"<plist version='1.0'><dict><key>skydive.bundledSetupComplete</key><false/></dict></plist>");
   var bothSaved=SetupState.EvaluateCandidates(new List<KeyValuePair<string,SetupState.LocationKind>>{
    new KeyValuePair<string,SetupState.LocationKind>(p1,SetupState.LocationKind.Standard),
    new KeyValuePair<string,SetupState.LocationKind>(p2,SetupState.LocationKind.LoginMismatchFallback)
   },true);
   Assert(bothSaved.state==SetupState.Kind.Saved&&bothSaved.location==SetupState.LocationKind.MultipleConsistent,"consistent duplicate setup files report Saved");
   var conflicted=SetupState.EvaluateCandidates(new List<KeyValuePair<string,SetupState.LocationKind>>{
    new KeyValuePair<string,SetupState.LocationKind>(p1,SetupState.LocationKind.Standard),
    new KeyValuePair<string,SetupState.LocationKind>(p3,SetupState.LocationKind.LoginMismatchFallback)
   },true);
   Assert(conflicted.state==SetupState.Kind.Ambiguous,"conflicting duplicate setup files report Ambiguous");
  }finally{
   try{if(Directory.Exists(setupDir))Directory.Delete(setupDir,true);}catch{}
  }

  // v3.6.1: CheckedStart.OfferVoiceOnly and LaunchRecovery.StuckSummary
  var vHost=new Bridge.Snapshot{HostCreated=1000};vHost.Gpt.Add(50);vHost.RecordSky(51,true,true,1,2001,1);vHost.RecordSky(52,true,true,1,2002,2);
  var vClean=new RecordingOwners{complete=true};
  var vStale=new RecordingOwners{complete=true};vStale.Note(51,1,true);
  var vAmbig=new RecordingOwners{complete=true,ambiguous=true};
  var vMultiGpt=new Bridge.Snapshot{HostCreated=1000};vMultiGpt.Gpt.Add(50);vMultiGpt.Gpt.Add(51);vMultiGpt.RecordSky(52,true,true,1,2002,2);
  var vChanged=new Bridge.Snapshot{HostCreated=1000};vChanged.Gpt.Add(50);vChanged.RecordSky(51,true,true,1,2001,1);
  var vPermit=CheckedStart.OfferVoiceOnly(vHost,vHost,vClean);
  Assert(vPermit!=null&&vPermit.VoiceOnly&&vHost.CanPrepare(0,vPermit),"OfferVoiceOnly grants voice-only permit when mic is clean");
  Assert(CheckedStart.OfferVoiceOnly(vHost,vHost,vStale)==null,"OfferVoiceOnly rejects stale microphone owner");
  Assert(CheckedStart.OfferVoiceOnly(vHost,vHost,null)==null&&CheckedStart.OfferVoiceOnly(vHost,vHost,vAmbig)==null,"OfferVoiceOnly rejects missing or ambiguous audio");
  Assert(CheckedStart.OfferVoiceOnly(vMultiGpt,vMultiGpt,vClean)==null,"OfferVoiceOnly rejects ambiguous ChatGPT host count");
  Assert(CheckedStart.OfferVoiceOnly(vHost,vChanged,vClean)==null,"OfferVoiceOnly rejects changed exiting set");
  Assert(!vPermit.Matches(vHost,60000),"OfferVoiceOnly permit expires after 60s");
  string stuckText=LaunchRecovery.StuckSummary(vHost);
  Assert(stuckText.Contains("2 个旧进程")&&stuckText.Contains("3 个等待线程"),"StuckSummary reports count and lingering threads");

  // v3.6.2: CheckedStart.AllowWithExiting (advisory override)
  var vOverride=CheckedStart.AllowWithExiting(vHost);
  Assert(vOverride!=null&&vOverride.UserOverride&&vHost.CanPrepare(0,vOverride),"AllowWithExiting grants override with GPT open");
  var vShrunk=new Bridge.Snapshot{HostCreated=1000};vShrunk.Gpt.Add(50);vShrunk.RecordSky(51,true,true,1,2001,1);
  Assert(vOverride.MatchesExitingSubset(vShrunk)&&vShrunk.CanPrepare(0,vOverride),"AllowWithExiting permits shrunk exiting set");
  var vCleared=new Bridge.Snapshot{HostCreated=1000};vCleared.Gpt.Add(50);
  Assert(vOverride.MatchesExitingSubset(vCleared)&&vCleared.CanPrepare(0,vOverride),"AllowWithExiting permits cleared exiting set");
  var vAdded=new Bridge.Snapshot{HostCreated=1000};vAdded.Gpt.Add(50);vAdded.RecordSky(51,true,true,1,2001,1);vAdded.RecordSky(52,true,true,1,2002,2);vAdded.RecordSky(53,true,true,1,2003,1);
  Assert(!vOverride.Matches(vAdded)&&!vAdded.CanPrepare(0,vOverride),"AllowWithExiting rejects unexpected new exiting process");
  var vWithLive=new Bridge.Snapshot{HostCreated=1000};vWithLive.Gpt.Add(50);vWithLive.RecordSky(51,true,true,1,2001,1);vWithLive.RecordSky(99,true,true,259,9001,4);
  Assert(!vOverride.Matches(vWithLive)&&!vWithLive.CanPrepare(0,vOverride),"AllowWithExiting rejects live Skydive");
  Assert(!vOverride.Matches(vHost,180000),"AllowWithExiting expires after 180s");
  Assert(CheckedStart.AllowWithExiting(vMultiGpt)==null,"AllowWithExiting rejects multiple ChatGPT hosts");
  var vNoGpt=new Bridge.Snapshot();vNoGpt.RecordSky(51,true,true,1,2001,1);
  var vNoGptOverride=CheckedStart.AllowWithExiting(vNoGpt);
  Assert(vNoGptOverride!=null&&vNoGptOverride.Matches(vNoGpt)&&vNoGptOverride.Matches(vShrunk),"AllowWithExiting allows GPT closed then warming up");
 }
}
