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
  foreach(string k in "Hide Open Check Stop Gpt Net Access Proxy State Dot When Hint Note Flow Engine Folder Retry Voice Mic Setup".Split(' '))Assert(w.FindName(k)!=null,k);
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
  Assert(LaunchOrder.Decide(trial.Known,0,trial.Sky.Count,false)==StartStep.OpenChatGPT,"exiting only, GPT absent");
  trial.Gpt.Add(100);
  Assert(trial.CanPrepare(0)&&LaunchOrder.Decide(trial.Known,1,trial.Sky.Count,false)==StartStep.OpenSkydive,"exiting only, GPT open");
  trial.RecordSky(102,true,true,259);
  Assert(trial.Single(102)&&!trial.CanPrepare(0)&&trial.CanPrepare(102)&&!trial.CanPrepare(101),"one live plus one exiting, preserve live PID");
  Assert(LaunchOrder.Decide(trial.Known,1,trial.Sky.Count,false)==StartStep.Previous,"existing open window retained with optional routing");
  trial.RecordSky(9,true,true,0);
  Assert(trial.Single(102)&&trial.Exiting.Count==2,"normal and abnormal exit ignored");
  Assert(!trial.RepeatedExit,"active session still accessible with stale processes");
  var leftovers=new Bridge.Snapshot();leftovers.RecordSky(101,true,true,1);
  Assert(!leftovers.RepeatedExit,"one pending exit cannot block ordinary launch");
  leftovers.RecordSky(102,true,true,1);
  Assert(leftovers.RepeatedExit&&leftovers.Sky.Count==0,"multiple pending exits show status without automatically starting another");
  leftovers.Gpt.Add(100);
  Assert(!leftovers.CanPrepare(0),"two pending exits with unknown owners cannot authorize a new driver request");
  var reused=new Bridge.Snapshot();
  reused.Gpt.Add(100);
  reused.RecordSky(103,true,true,1,100);
  Assert(!reused.CanPrepare(0),"pending exit created by this ChatGPT pauses new routing even with a single old process");
  reused.RecordSky(104,true,true,1,90);
  Assert(!reused.CanPrepare(0),"one current and one previous exit block activation on the old host");
  reused.Gpt.Clear();reused.Gpt.Add(110);
  Assert(reused.CanPrepare(0),"two pending exits from previous hosts cannot block a fresh ChatGPT");
  reused.Gpt.Clear();reused.Gpt.Add(100);
  reused.RecordSky(105,true,true,259,100);
  Assert(reused.CanPrepare(105)&&!reused.CanPrepare(0),"a live session takes priority over stale siblings");
  CheckRecovery();
  trial.RecordSky(222,true,true,259);
  Assert(!trial.Single(102)&&!trial.CanPrepare(102)&&LaunchOrder.Decide(trial.Known,1,trial.Sky.Count,true)==StartStep.Multiple,"two live sessions protected");
  var uncertain=new Bridge.Snapshot();uncertain.Gpt.Add(1);uncertain.RecordSky(1,true,false,0);
  Assert(!uncertain.Known&&!uncertain.CanPrepare(0),"failed status query cannot authorize new route");
  var spoof=new Bridge.Snapshot();spoof.Gpt.Add(1);spoof.RecordSky(1,false,true,259);
  Assert(!spoof.Known&&!spoof.CanPrepare(1),"matching name alone does not count");
  Assert(new Inputs.Summary{count=0}.Unavailable,"detect no input without recording");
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
  var names=new Dictionary<string,object>();foreach(string key in "Hide Open Check Stop Gpt Net Access Proxy State Dot When Hint Note Flow Engine Folder Retry Voice Mic Setup".Split(' '))names[key]=w.FindName(key);
  w.Content=null;
  foreach(string view in new[]{"Panel","PanelFail","Recovery","Waiting"}){
   bool fail=view=="PanelFail";
   Action<string,string> set=(key,value)=>((TextBlock)names[key]).Text=value;
   set("Hint",fail?"Skydive 正在运行。可直接返回当前窗口，或为新连接启用分流。现有连接会保留。":"已启用新连接分流，现有会话已保留。未连接时可在 Skydive 内重试。");
   set("Mic",fail?"未检测到可用麦克风":"1 个可用  ·  通话输入就绪");set("Voice",fail?"未观察到备用连接":"已收到语音服务器数据");set("Flow",fail?"等待外部连接":"已收到主站 TLS 响应");set("Engine","仅 Skydive  ·  便携模式");set("Gpt","已运行  ·  PID 10000");set("Proxy","本机代理  ·  18080");set("Net",fail?"连接超时":"可访问  ·  HTTP 200  ·  1357 ms");
   set("State",fail?"已打开":"主站有响应");set("Access","录屏 允许   ·   麦克风 允许");
   set("Setup",SetupState.Describe(fail?SetupState.Kind.Empty:SetupState.Kind.Saved));
   set("When","16:30:00 检查");set("Note","网站检测只验证 Clash。主程序一栏只统计 Skydive 自己的 TCP 连接，不含子进程和语音媒体。");
   ((Button)names["Open"]).Content=fail?"返回 Skydive":"启动 Skydive";
   ((Button)names["Retry"]).Content=fail?"启用分流":"分流说明";
   if(view=="Recovery"||view=="Waiting"){
    bool waiting=view=="Waiting";
    set("State",waiting?"等待退出":"旧会话未退出");
    set("Hint",waiting?LaunchRecovery.Countdown(180):LaunchRecovery.Prompt);
    set("Note",LaunchRecovery.Reminder);
    set("Flow","已关窗口  ·  2 个进程退出中");
    set("Engine","未启用");set("Voice","暂无会话");set("Setup",SetupState.Describe(SetupState.Kind.Empty));
    ((Button)names["Open"]).Content=waiting?"取消等待":LaunchRecovery.ActionText;
    ((Button)names["Stop"]).Content="结束当前会话…";((Button)names["Stop"]).IsEnabled=false;
    ((Button)names["Retry"]).IsEnabled=!waiting;
   }
   var root=new Border{Background=w.Background,Resources=w.Resources,Child=el};root.SetValue(Control.FontFamilyProperty,w.FontFamily);root.SetValue(Control.FontSizeProperty,w.FontSize);root.SetValue(Control.ForegroundProperty,w.Foreground);
   root.Measure(new Size(488,656));root.Arrange(new Rect(0,0,488,656));root.UpdateLayout();
   Assert(((ScrollViewer)el).ScrollableHeight<1,view+" fits window");
   var button=(Button)names["Open"];
   var label=new TextBlock{Text=(string)button.Content,FontFamily=button.FontFamily,FontSize=button.FontSize,FontWeight=button.FontWeight};
   label.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
   Assert(label.DesiredSize.Width<=button.ActualWidth-button.Padding.Left-button.Padding.Right,view+" primary action fits");
   File.WriteAllBytes(view+".png",Render(root,488,656));root.Child=null;
  }
 }
 static void CheckRecovery(){
  var old=new Bridge.Snapshot();old.Gpt.Add(120);old.RecordSky(132,true,true,1,120);
  var absent=new Bridge.Snapshot();absent.RecordSky(132,true,true,1,120);
  var fresh=new Bridge.Snapshot();fresh.Gpt.Add(121);fresh.RecordSky(132,true,true,1,120);
  var live=new Bridge.Snapshot();live.Gpt.Add(121);live.RecordSky(133,true,true,259,121);
  var unknown=new Bridge.Snapshot{Known=false};
  Assert(LaunchRecovery.ReleaseAttempt(true,true,false,false,old),"activation with no new child releases the newly created route on timeout");
  Assert(!LaunchRecovery.ReleaseAttempt(false,true,false,false,old),"a timeout never tears down a pre-existing route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,false,live),"a late active session keeps its new route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,false,unknown),"uncertain session state preserves a running route");
  Assert(!LaunchRecovery.ReleaseAttempt(true,true,false,true,live),"an active session must not lose its route on a late launch error");
  Assert(LaunchRecovery.ReleaseAttempt(true,false,false,true,unknown),"a failed route setup releases partial resources");
  Assert(LaunchRecovery.ReleaseAttempt(true,true,true,true,live),"a failed attachment rolls back the newly created route");
  var wait=new LaunchRecovery(120);
  Assert(wait.Poll(absent,false,5000)==RecoveryStep.Waiting,"a transient missing host never triggers a restart");
  Assert(wait.Poll(old,true,5500)==RecoveryStep.Waiting,"wait for old host to disappear from verified processes");
  Assert(wait.Poll(absent,true,6000)==RecoveryStep.Waiting,"allow host teardown to settle before activating");
  Assert(wait.Poll(unknown,true,8300)==RecoveryStep.Waiting,"uncertain inventory is never permission to start");
  Assert(wait.Poll(absent,true,9000)==RecoveryStep.Waiting,"recheck after an uncertain inventory");
  Assert(wait.Poll(absent,true,11800)==RecoveryStep.Resume,"manual exit permits a single normal start after a stable interval");
  Assert(wait.Poll(absent,true,16000)==RecoveryStep.Stopped,"the same request cannot open twice");
  wait=new LaunchRecovery(120);
  wait.Poll(fresh,true,1000);
  Assert(wait.Poll(fresh,true,4000)==RecoveryStep.Resume,"user already reopened ChatGPT so reuse the fresh instance");
  wait=new LaunchRecovery(120);
  Assert(wait.Poll(live,false,500)==RecoveryStep.Stopped,"a session that appeared independently cancels the wait");
  wait=new LaunchRecovery(120);
  Assert(wait.Poll(old,false,180000)==RecoveryStep.Expired,"waiting for manual exit has a bounded lifetime");
  Assert(wait.Poll(fresh,true,184000)==RecoveryStep.Stopped,"an expired request cannot run when the user later exits");
  wait=new LaunchRecovery(120);
  wait.Cancel();
  Assert(wait.Poll(fresh,true,6000)==RecoveryStep.Stopped,"cancelled requests never re-open the app");
  wait=new LaunchRecovery(120);
  wait.Poll(absent,true,1000);
  Assert(wait.Poll(fresh,true,4200)==RecoveryStep.Waiting,"a changing host must have its own stable interval");
  Assert(wait.Poll(fresh,true,6300)==RecoveryStep.Resume,"fresh host can be reused once stable");
  wait=new LaunchRecovery(120);
  var two=new Bridge.Snapshot();two.Gpt.Add(121);two.Gpt.Add(122);
  wait.Poll(two,true,1000);
  Assert(wait.Poll(two,true,6000)==RecoveryStep.Waiting,"never guess which of two replacement hosts to use");
  bool rejected=false;
  try{using(Bridge.WatchHostExit(System.Diagnostics.Process.GetCurrentProcess().Id)){}}
  catch(IOException){rejected=true;}
  Assert(rejected,"refuse to monitor an unrelated process as ChatGPT");
 }
 static void AssertTruncation(byte[] input,int count){
  var partial=new byte[count];Array.Copy(input,partial,count);
  if(SetupState.Parse(partial)==SetupState.Kind.Saved)throw new InvalidDataException("Truncated settings appear saved");
 }
}
