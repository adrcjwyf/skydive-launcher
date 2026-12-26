using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace SkyLaunch {
 // A user-requested availability check on the primary monitor. The duplication
 // object is released immediately. No frame, cursor or pixel API is ever called.
 internal static class DesktopCheck {
  internal enum Kind { Untested, Checking, Ready, Busy, Denied, Unsupported, Timeout, Unknown }
  const int Unavailable = unchecked((int)0x887A0022);
  const int Unsupported = unchecked((int)0x887A0004);
  const int Denied = unchecked((int)0x80070005);
  const int End = unchecked((int)0x887A0002);
  const int Answer = 17400;
  internal const string Argument = "--probe-display-interface";

  internal static bool CanProbe(Bridge.Snapshot s) { return s.Known && s.Sky.Count == 0; }

  internal static Kind Classify(int hr) {
   return hr == 0 ? Kind.Ready
    : hr == Unavailable ? Kind.Busy
    : hr == Denied ? Kind.Denied
    : hr == Unsupported ? Kind.Unsupported
    : Kind.Unknown;
  }

  internal static string Text(Kind value) {
   switch (value) {
    case Kind.Ready: return "接口可用 · 未取画面";
    case Kind.Busy: return "暂不可用 · 0x887A0022";
    case Kind.Denied: return "访问被拒绝";
    case Kind.Unsupported: return "系统或显卡不支持";
    case Kind.Checking: return "正在检查接口…";
    case Kind.Timeout: return "检测超时";
    case Kind.Unknown: return "暂时无法确认";
    default: return "未检测";
   }
  }

  // Run only after an explicit click and confirmation. Isolate a slow graphics
  // driver from the panel. Never terminate any process except this child.
  internal static Kind RunIsolated() {
   return RunIsolated(CancellationToken.None);
  }

  internal static Kind RunIsolated(CancellationToken ct) {
   if (ct.IsCancellationRequested || !CanProbe(Bridge.Inspect())) return Kind.Unknown;
   try {
    var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, Argument + " --tray-only") {
     UseShellExecute = false,
     CreateNoWindow = true,
     WindowStyle = ProcessWindowStyle.Hidden
    };
    using (var child = Process.Start(info)) {
     if (child == null) return Kind.Unknown;
     var watch = Stopwatch.StartNew();
     while (watch.ElapsedMilliseconds < 6000) {
      if (ct.IsCancellationRequested) {
       KillChildSafe(child);
       return Kind.Unknown;
      }
      if (child.WaitForExit(100)) {
       int result = child.ExitCode - Answer;
       return result >= (int)Kind.Ready && result <= (int)Kind.Unsupported ? (Kind)result : Kind.Unknown;
      }
     }
     KillChildSafe(child);
     return Kind.Timeout;
    }
   } catch {
    return Kind.Unknown;
   }
  }

  static void KillChildSafe(Process child) {
   try {
    if (!child.HasExited) child.Kill();
    child.WaitForExit(1500);
   } catch { }
  }

  internal static int Worker() {
   try {
    if (CanProbe(Bridge.Inspect())) return Answer + (int)Classify(Primary());
   } catch { }
   return Answer + (int)Kind.Unknown;
  }

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct OutputDescription {
   [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string name;
   internal int left, top, right, bottom, attached, rotation;
   internal IntPtr monitor;
  }

  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
  struct AdapterDesc1 {
   [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string description;
   internal uint vendorId, deviceId, subSysId, revision;
   internal UIntPtr dedicatedVideoMemory, dedicatedSystemMemory, sharedSystemMemory;
   internal uint luidLow;
   internal int luidHigh;
   internal uint flags;
  }

  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [DllImport("dxgi.dll", ExactSpelling = true)]
  static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);

  [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
  [DllImport("d3d11.dll", ExactSpelling = true)]
  static extern int D3D11CreateDevice(IntPtr adapter, uint type, IntPtr software, uint flags, IntPtr levels,
   uint count, uint sdk, out IntPtr device, out uint feature, IntPtr context);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  delegate int Enumerate(IntPtr owner, uint index, out IntPtr value);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  delegate int GetDesc(IntPtr output, out OutputDescription desc);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  delegate int GetAdapterDesc1(IntPtr adapter, out AdapterDesc1 desc);

  [UnmanagedFunctionPointer(CallingConvention.StdCall)]
  delegate int Duplicate(IntPtr output, IntPtr device, out IntPtr lease);

  // Public COM slots for IDXGIFactory1::EnumAdapters1, IDXGIAdapter1::GetDesc1,
  // IDXGIAdapter::EnumOutputs, IDXGIOutput::GetDesc and IDXGIOutput1::DuplicateOutput only.
  static T Method<T>(IntPtr obj, int slot) where T : class {
   IntPtr table = Marshal.ReadIntPtr(obj);
   return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T));
  }

  static void Free(IntPtr obj) { if (obj != IntPtr.Zero) Marshal.Release(obj); }

  // Strictly read-only DXGI adapter enumeration. Never creates a D3D device or requests DuplicateOutput.
  internal static List<string> ListAdapters() {
   var names = new List<string>();
   var iid = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
   IntPtr factory = IntPtr.Zero;
   try {
    int hr = CreateDXGIFactory1(ref iid, out factory);
    if (hr < 0 || factory == IntPtr.Zero) return names;
    var adapters = Method<Enumerate>(factory, 12);
    for (uint a = 0; a < 32; a++) {
     IntPtr card = IntPtr.Zero;
     try {
      hr = adapters(factory, a, out card);
      if (hr == End || hr < 0 || card == IntPtr.Zero) break;
      AdapterDesc1 desc;
      if (Method<GetAdapterDesc1>(card, 10)(card, out desc) >= 0 && !String.IsNullOrEmpty(desc.description)) {
       bool isSoftware = (desc.flags & 2) != 0;
       string label = desc.description.Trim();
       if (isSoftware) label += " [software]";
       else if (label.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) label += " [virtual]";
       names.Add(label);
      }
     } finally {
      Free(card);
     }
    }
   } catch { }
   finally {
    Free(factory);
   }
   return names;
  }

  static int Primary() {
   var iid = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
   IntPtr factory = IntPtr.Zero;
   try {
    int hr = CreateDXGIFactory1(ref iid, out factory);
    if (hr < 0) return hr;
    var adapters = Method<Enumerate>(factory, 12);
    for (uint a = 0; a < 32; a++) {
     IntPtr card = IntPtr.Zero;
     try {
      hr = adapters(factory, a, out card);
      if (hr == End) break;
      if (hr < 0) return hr;
      var outputs = Method<Enumerate>(card, 7);
      for (uint o = 0; o < 32; o++) {
       IntPtr output = IntPtr.Zero;
       try {
        hr = outputs(card, o, out output);
        if (hr == End) break;
        if (hr < 0) return hr;
        OutputDescription desc;
        if (Method<GetDesc>(output, 7)(output, out desc) < 0) continue;
        if (desc.attached != 0 && desc.left == 0 && desc.top == 0) return TestOne(card, output);
       } finally {
        Free(output);
       }
      }
     } finally {
      Free(card);
     }
    }
    return End;
   } finally {
    Free(factory);
   }
  }

  static int TestOne(IntPtr card, IntPtr output) {
   var iid = new Guid("00CDDEA8-939B-4B83-A340-A685226666CC");
   IntPtr output1 = IntPtr.Zero, device = IntPtr.Zero, lease = IntPtr.Zero;
   try {
    int hr = Marshal.QueryInterface(output, ref iid, out output1);
    if (hr < 0) return hr;
    uint feature;
    hr = D3D11CreateDevice(card, 0, IntPtr.Zero, 32, IntPtr.Zero, 0, 7, out device, out feature, IntPtr.Zero);
    if (hr < 0) return hr;
    if (!CanProbe(Bridge.Inspect())) return -1;
    hr = Method<Duplicate>(output1, 22)(output1, device, out lease);
    return hr == 0 && lease == IntPtr.Zero ? -1 : hr;
   } finally {
    Free(lease);
    Free(device);
    Free(output1);
   }
  }
 }
}
