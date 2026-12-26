using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SkyLaunch {
 // Session state is distinct from permission and endpoint availability.
 // Do not obtain an audio client, open a stream or access sample data.
 internal sealed class RecordingOwners {
  readonly HashSet<int> inputs = new HashSet<int>();
  internal bool complete, ambiguous;

  internal bool Contains(int pid) { return inputs.Contains(pid); }

  internal void Note(int id, int state, bool single) {
   if (state != 1) return;
   if (id <= 0 || !single) { ambiguous = true; return; }
   inputs.Add(id);
  }

  internal int Stale(Bridge.Snapshot s) { return s.Known ? s.Exiting.FindAll(inputs.Contains).Count : 0; }
  internal int Current(Bridge.Snapshot s) { return s.Known ? s.Sky.FindAll(inputs.Contains).Count : 0; }

  internal string Text(Bridge.Snapshot s) {
   if (!s.Known) return "暂时无法确认";
   int stale = Stale(s), live = Current(s);
   if (stale > 0) return stale + " 个旧进程仍在使用" + (live > 0 ? " · 当前也在用" : "");
   if (live > 0) return "当前 Skydive 正在使用";
   if (!complete) return "暂时无法确认";
   if (ambiguous) return "有活动输入，归属不明";
   if (inputs.Count > 0) return "其他应用正在使用";
   return "未发现活动录音会话";
  }
 }

 // Read endpoint availability only. No audio client, voice stream or microphone session is opened.
 internal static class Inputs {
  [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Devices { }

  [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IDevices {
   [PreserveSig] int EnumAudioEndpoints(int flow, uint state, out IItems collection);
   [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IItem device);
  }

  [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IItems {
   [PreserveSig] int GetCount(out uint n);
   [PreserveSig] int Item(uint i, out IItem d);
  }

  [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IItem {
   [PreserveSig] int Activate(ref Guid id, uint cls, IntPtr arg, out IntPtr value);
   [PreserveSig] int OpenPropertyStore(int mode, out IntPtr store);
   [PreserveSig] int GetId(out IntPtr s);
   [PreserveSig] int GetState(out uint state);
  }

  // Only the documented metadata methods are called. COM slots before
  // GetSessionEnumerator and GetProcessId are reserved to preserve ABI order.
  [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IManager {
   [PreserveSig] int Reserved3();
   [PreserveSig] int Reserved4();
   [PreserveSig] int GetSessionEnumerator(out ISessions sessions);
  }

  [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface ISessions {
   [PreserveSig] int GetCount(out int n);
   [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object control);
  }

  [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IControl {
   [PreserveSig] int GetState(out int state);
   [PreserveSig] int Reserved4();
   [PreserveSig] int Reserved5();
   [PreserveSig] int Reserved6();
   [PreserveSig] int Reserved7();
   [PreserveSig] int Reserved8();
   [PreserveSig] int Reserved9();
   [PreserveSig] int Reserved10();
   [PreserveSig] int Reserved11();
   [PreserveSig] int Reserved12();
   [PreserveSig] int Reserved13();
   [PreserveSig] int GetProcessId(out int pid);
  }

  static bool ReadSessions(IItems items, uint index, RecordingOwners result) {
   IItem device = null;
   ISessions sessions = null;
   object manager = null;
   try {
    Guid iid = typeof(IManager).GUID;
    IntPtr raw = IntPtr.Zero;
    if (items.Item(index, out device) < 0 || device == null) return false;
    if (device.Activate(ref iid, 23, IntPtr.Zero, out raw) < 0 || raw == IntPtr.Zero) return false;
    try { manager = Marshal.GetObjectForIUnknown(raw); } finally { Marshal.Release(raw); }
    int count;
    if (((IManager)manager).GetSessionEnumerator(out sessions) < 0 || sessions == null ||
        sessions.GetCount(out count) < 0 || count < 0 || count > 4096) return false;
    bool ok = true;
    for (int i = 0; i < count; i++) {
     object control = null;
     try {
      if (sessions.GetSession(i, out control) < 0 || control == null) { ok = false; continue; }
      var c = (IControl)control;
      int state, pid;
      if (c.GetState(out state) < 0) { ok = false; continue; }
      if (state != 1) continue;
      int hr = c.GetProcessId(out pid);
      if (hr < 0) { ok = false; continue; }
      result.Note(pid, state, hr == 0);
     } catch {
      ok = false;
     } finally {
      Free(control);
     }
    }
    return ok;
   } catch {
    return false;
   } finally {
    Free(sessions);
    Free(manager);
    Free(device);
   }
  }

  [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();

  internal struct Summary {
   internal RecordingOwners owners;
   internal int count;
   internal bool normal, comms, delayed;
   internal string endpointHash;
   internal int errorHr;

   internal bool Unavailable {
    get { return count == 0 || (count > 0 && !normal && !comms); }
   }

   internal string Text {
    get {
     return delayed ? "设备查询较慢，等待 Windows"
      : count < 0 ? "暂时无法确认"
      : count == 0 ? "未检测到可用麦克风"
      : !normal && !comms ? "请设置默认输入设备"
      : count + " 个可用  ·  " + (comms ? "通话输入就绪" : "默认输入就绪");
    }
   }
  }

  internal static readonly Summary Delayed = new Summary { count = -1, delayed = true };

  // Report a slow endpoint query without starting overlapping device enumerations.
  internal static async Task<Summary> Observe(Task<Summary> query, Action onSlow, int limitMs) {
   if (!query.IsCompleted && await Task.WhenAny(query, Task.Delay(limitMs)) != query && !query.IsCompleted) onSlow();
   return await query.ConfigureAwait(false);
  }

  static void Free(object o) {
   if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
  }

  static string HashEndpointId(string rawId) {
   if (String.IsNullOrEmpty(rawId)) return "";
   using (var sha = SHA256.Create()) {
    byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(rawId));
    var sb = new StringBuilder(8);
    for (int i = 0; i < 4; i++) sb.Append(digest[i].ToString("x2"));
    return sb.ToString();
   }
  }

  static bool Default(IDevices d, int role, out string endpointHash) {
   endpointHash = "";
   IItem i = null;
   IntPtr idPtr = IntPtr.Zero;
   try {
    uint state;
    if (d.GetDefaultAudioEndpoint(1, role, out i) < 0 || i == null) return false;
    if (i.GetState(out state) < 0 || (state & 1) == 0) return false;
    if (i.GetId(out idPtr) >= 0 && idPtr != IntPtr.Zero) {
     string raw = Marshal.PtrToStringUni(idPtr);
     endpointHash = HashEndpointId(raw);
    }
    return true;
   } catch {
    return false;
   } finally {
    if (idPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(idPtr);
    Free(i);
   }
  }

  internal static Summary Read() {
   object obj = null;
   IItems coll = null;
   int hr = 0;
   try {
    obj = new Devices();
    var d = (IDevices)obj;
    uint n = 0;
    hr = d.EnumAudioEndpoints(1, 1, out coll);
    if (hr >= 0 && coll != null) {
     hr = coll.GetCount(out n);
     if (hr >= 0) {
      var owners = new RecordingOwners { complete = true };
      for (uint i = 0; i < n; i++) {
       if (!ReadSessions(coll, i, owners)) owners.complete = false;
      }
      string consoleHash = "", mmHash = "", commsHash = "";
      bool hasConsole = n > 0 && Default(d, 0, out consoleHash);
      bool hasMm = n > 0 && Default(d, 1, out mmHash);
      bool hasComms = n > 0 && Default(d, 2, out commsHash);
      string chosenHash = !String.IsNullOrEmpty(commsHash) ? commsHash
       : !String.IsNullOrEmpty(consoleHash) ? consoleHash
       : mmHash;
      return new Summary {
       count = (int)n,
       normal = hasConsole || hasMm,
       comms = hasComms,
       owners = owners,
       endpointHash = chosenHash,
       errorHr = 0
      };
     }
    }
   } catch (Exception ex) {
    hr = ex.HResult;
   } finally {
    Free(coll);
    Free(obj);
   }
   try {
    var n = waveInGetNumDevs();
    if (n > 0) return new Summary { count = (int)n, normal = true, errorHr = hr };
   } catch { }
   return new Summary { count = -1, errorHr = hr };
  }
 }

 internal enum StartStep { Unknown, PendingExit, Multiple, Stale, OpenChatGPT, Previous, ReturnToExisting, OpenSkydive }

 internal static class LaunchOrder {
  internal static StartStep Decide(bool known, int gpt, int sky, bool routed) {
   if (!known) return StartStep.Unknown;
   if (sky > 1) return StartStep.Multiple;
   if (gpt == 0) return sky > 0 ? StartStep.Stale : StartStep.OpenChatGPT;
   if (sky != 0) return routed ? StartStep.ReturnToExisting : StartStep.Previous;
   return StartStep.OpenSkydive;
  }
 }
}
