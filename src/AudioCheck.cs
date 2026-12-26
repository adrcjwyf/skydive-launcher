using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
namespace SkyLaunch{
 // Read endpoint availability only. No audio client, voice stream or microphone session is opened.
 internal static class Inputs{
  [ComImport,Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]class Devices{}
  [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IDevices{
   [PreserveSig]int EnumAudioEndpoints(int flow,uint state,out IItems collection);
   [PreserveSig]int GetDefaultAudioEndpoint(int flow,int role,out IItem device);
  }
  [ComImport,Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IItems{
   [PreserveSig]int GetCount(out uint n);
   [PreserveSig]int Item(uint i,out IItem d);
  }
  [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IItem{
   [PreserveSig]int Activate(ref Guid id,uint cls,IntPtr arg,out IntPtr value);
   [PreserveSig]int OpenPropertyStore(int mode,out IntPtr store);
   [PreserveSig]int GetId(out IntPtr s);
   [PreserveSig]int GetState(out uint state);
  }
  [DllImport("winmm.dll")]static extern uint waveInGetNumDevs();
  internal struct Summary{
   internal int count;internal bool normal,comms,delayed;internal bool Unavailable{get{return count==0||(count>0&&!normal&&!comms);}}
   internal string Text{get{return delayed?"设备查询较慢，等待 Windows":count<0?"暂时无法确认":count==0?"未检测到可用麦克风":!normal&&!comms?"请设置默认输入设备":count+" 个可用  ·  "+(comms?"通话输入就绪":"默认输入就绪");}}
  }
  internal static readonly Summary Delayed=new Summary{count=-1,delayed=true};
  // Report a slow endpoint query without starting overlapping device enumerations.
  internal static async Task<Summary> Observe(Task<Summary> query,Action onSlow,int limitMs){
   if(!query.IsCompleted&&await Task.WhenAny(query,Task.Delay(limitMs))!=query&&!query.IsCompleted)onSlow();
   return await query.ConfigureAwait(false);
  }
  static void Free(object o){if(o!=null&&Marshal.IsComObject(o))Marshal.ReleaseComObject(o);}
  static bool Default(IDevices d,int role){
   IItem i=null;
   try{uint state;return d.GetDefaultAudioEndpoint(1,role,out i)>=0&&i!=null&&i.GetState(out state)>=0&&(state&1)!=0;}
   finally{Free(i);}
  }
  internal static Summary Read(){
   object obj=null;IItems coll=null;
   try{
    obj=new Devices();var d=(IDevices)obj;uint n;
    if(d.EnumAudioEndpoints(1,1,out coll)>=0&&coll!=null&&coll.GetCount(out n)>=0)
     return new Summary{count=(int)n,normal=n>0&&Default(d,1),comms=n>0&&Default(d,2)};
   }catch{}finally{Free(coll);Free(obj);}
   try{var n=waveInGetNumDevs();if(n>0)return new Summary{count=(int)n,normal=true};}catch{}
   return new Summary{count=-1};
  }
 }
 internal enum StartStep{Unknown,Multiple,Stale,OpenChatGPT,Previous,ReturnToExisting,OpenSkydive}
 internal static class LaunchOrder{
  internal static StartStep Decide(bool known,int gpt,int sky,bool routed){
   if(!known)return StartStep.Unknown;
   if(sky>1)return StartStep.Multiple;
   if(gpt==0)return sky>0?StartStep.Stale:StartStep.OpenChatGPT;
   if(sky!=0)return routed?StartStep.ReturnToExisting:StartStep.Previous;
   return StartStep.OpenSkydive;
  }
 }
}
