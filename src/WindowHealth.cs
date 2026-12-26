using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Collections.Generic;

namespace SkyLaunch {
 internal sealed class WindowHealth {
  internal enum State { Unknown, Hidden, Responsive, TimedOut }

  internal struct Sample {
   internal readonly State state;
   internal readonly uint thread;
   internal readonly long ms;
   internal Sample(State status, uint tid, long elapsed) { state = status; thread = tid; ms = elapsed; }
  }

  const uint Timeout = 300;
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
  static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint ms, out UIntPtr result);
  [DllImport("kernel32.dll")] static extern void SetLastError(uint error);

  static readonly Sample Unknown = new Sample(State.Unknown, 0, 0);

  // A bounded WM_NULL only tests message dispatch. It sends no clicks, keys or data.
  internal static Sample CheckWindow(IntPtr hwnd, int pid) {
   if (hwnd == IntPtr.Zero || hwnd == new IntPtr(0xffff) || pid <= 0) return Unknown;
   uint owner;
   uint tid = GetWindowThreadProcessId(hwnd, out owner);
   if (tid == 0 || owner != (uint)pid) return Unknown;
   var watch = Stopwatch.StartNew();
   UIntPtr unused;
   SetLastError(0);
   var success = SendMessageTimeoutW(hwnd, 0, IntPtr.Zero, IntPtr.Zero, 0x21, Timeout, out unused);
   int error = Marshal.GetLastWin32Error();
   long ms = watch.ElapsedMilliseconds;
   if (GetWindowThreadProcessId(hwnd, out owner) != tid || owner != (uint)pid) return Unknown;
   if (success != IntPtr.Zero) return new Sample(State.Responsive, tid, ms);
   if (error == 1460 || (error == 0 && ms >= Timeout - 15)) return new Sample(State.TimedOut, tid, ms);
   return Unknown;
  }

  delegate bool Visitor(IntPtr hwnd, IntPtr data);
  [DllImport("user32.dll")] static extern bool EnumWindows(Visitor visit, IntPtr data);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);

  internal static List<IntPtr> FindVisibleWindows(int pid, int maxCount = 8) {
   var windows = new List<IntPtr>();
   if (pid <= 0 || maxCount <= 0) return windows;
   EnumWindows(delegate(IntPtr w, IntPtr ignored) {
    uint owner;
    uint tid = GetWindowThreadProcessId(w, out owner);
    if (tid != 0 && owner == (uint)pid && IsWindowVisible(w)) {
     windows.Add(w);
    }
    return windows.Count < maxCount;
   }, IntPtr.Zero);
   return windows;
  }

  // Run on a worker. A floating tool window need not be MainWindowHandle.
  internal static Sample CheckVisible(int pid) {
   if (pid <= 0) return Unknown;
   var threads = new HashSet<uint>();
   var windows = new List<IntPtr>();
   bool enumerated = EnumWindows(delegate(IntPtr w, IntPtr ignored) {
    uint owner;
    uint tid = GetWindowThreadProcessId(w, out owner);
    if (tid != 0 && owner == (uint)pid && IsWindowVisible(w) && !IsIconic(w) && threads.Add(tid)) windows.Add(w);
    return windows.Count < 4;
   }, IntPtr.Zero);
   if (windows.Count == 0) return enumerated ? new Sample(State.Hidden, 0, 0) : Unknown;
   Sample result = Unknown;
   foreach (var window in windows) {
    var sample = CheckWindow(window, pid);
    if (sample.state == State.TimedOut) return sample;
    if (sample.state == State.Responsive && (result.state != State.Responsive || sample.ms > result.ms)) result = sample;
   }
   return result;
  }

  int process, strikes;
  Sample last;
  internal bool Stalled { get { return strikes >= 3; } }
  internal bool Delayed { get { return strikes > 0; } }

  internal string Text {
   get {
    if (process == 0) return "暂无会话";
    if (Stalled) return "连续 3 次无响应";
    if (Delayed) return "复查中  ·  " + strikes + "/3 次超时";
    if (last.state == State.Responsive) return "已响应  ·  " + last.ms + " ms";
    if (last.state == State.Hidden) return "未见可见浮窗";
    return "暂时无法确认";
   }
  }

  internal void Observe(int pid, Sample result) {
   if (pid != process || result.thread != last.thread || result.state != State.TimedOut) strikes = 0;
   if (pid > 0 && result.state == State.TimedOut && result.thread != 0) strikes = Math.Min(3, strikes + 1);
   process = pid;
   last = result;
  }
 }
}
