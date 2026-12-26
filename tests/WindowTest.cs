using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using SkyLaunch;

// Only this process's own unshown WinForms control is used. No desktop input.
class WindowTest {
 static void Check(bool success,string text){
  if(!success)throw new Exception(text);
  Console.WriteLine("OK "+text);
 }
 static int Main(){
  var ready=new ManualResetEventSlim();
  var paused=new ManualResetEventSlim();
  var resume=new ManualResetEventSlim();
  Control control=null;IntPtr hwnd=IntPtr.Zero;
  var worker=new Thread(()=>{
   using(control=new Control()){
    hwnd=control.Handle;
    control.BeginInvoke((Action)(()=>ready.Set()));
    Application.Run();
   }
  });
  worker.IsBackground=true;
  worker.SetApartmentState(ApartmentState.STA);worker.Start();
  try{
   Check(ready.Wait(4500),"local window thread ready");
   int self=Process.GetCurrentProcess().Id;
   var ok=WindowHealth.CheckWindow(hwnd,self);
   Check(ok.state==WindowHealth.State.Responsive,"responsive message queue replies to a no-op");
   Check(WindowHealth.CheckWindow(hwnd,self+1).state==WindowHealth.State.Unknown,"wrong window owner rejected");
   Check(WindowHealth.CheckWindow(IntPtr.Zero,self).state==WindowHealth.State.Unknown,"missing handle cannot be called frozen");
   control.BeginInvoke((Action)(()=>{
    var stop=Stopwatch.StartNew();paused.Set();
    // A standard STA wait can dispatch cross-thread messages. Keep this test
    // queue genuinely paused for a bounded interval instead.
    while(!resume.IsSet&&stop.ElapsedMilliseconds<6500)Thread.Sleep(15);
   }));
   Check(paused.Wait(3000),"test window queue paused");
   var health=new WindowHealth();
   var timer=Stopwatch.StartNew();
   for(int i=1;i<=3;i++){
    var hit=WindowHealth.CheckWindow(hwnd,self);
    Check(hit.state==WindowHealth.State.TimedOut,"blocked window times out (observed "+hit.state+" after "+timer.ElapsedMilliseconds+" ms total)");
    health.Observe(self,hit);
    Check(health.Stalled==(i==3),"only repeated timeouts on the same thread count as frozen");
   }
   Check(timer.ElapsedMilliseconds<3500,"window probes never wait indefinitely");
   resume.Set();
   Check(SpinWait.SpinUntil(()=>WindowHealth.CheckWindow(hwnd,self).state==WindowHealth.State.Responsive,2000),"released window responds");
   health.Observe(self,WindowHealth.CheckWindow(hwnd,self));
   Check(!health.Stalled,"responsive window clears stale warning");
   var slow=new WindowHealth.Sample(WindowHealth.State.TimedOut,10,300);
   var other=new WindowHealth.Sample(WindowHealth.State.TimedOut,11,300);
   health.Observe(self,slow);health.Observe(self,slow);health.Observe(self,other);
   Check(!health.Stalled,"different UI threads do not add up to a freeze");
   health.Observe(self,other);health.Observe(self+1,other);
   Check(!health.Stalled,"new process cannot inherit old timeouts");
   health.Observe(self+1,other);health.Observe(self+1,new WindowHealth.Sample(WindowHealth.State.Hidden,0,0));
   Check(!health.Stalled,"hidden panel is not a failed response");
   health.Observe(self,slow);health.Observe(self,slow);
   health.Observe(self,new WindowHealth.Sample(WindowHealth.State.Unknown,0,0));
   Check(!health.Stalled,"a denied check is not a freeze");
   Check(WindowHealth.FindVisibleWindows(0).Count==0,"FindVisibleWindows rejects PID 0 cleanly");
   Check(WindowHealth.FindVisibleWindows(self+999999).Count==0,"FindVisibleWindows returns empty for absent PID");
   return 0;
  }catch(Exception ex){Console.WriteLine("FAIL "+ex.GetBaseException().Message);return 2;}
  finally{
   resume.Set();
   if(control!=null&&control.IsHandleCreated)control.BeginInvoke((Action)Application.ExitThread);
   if(!worker.Join(3000))throw new Exception("test window thread did not exit");
   ready.Dispose();paused.Dispose();resume.Dispose();
  }
 }
}
