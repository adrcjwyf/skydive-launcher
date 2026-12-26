using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using Microsoft.Win32;

namespace SkyLaunch {
 // Only the disposable service entry created for this install can be stopped here.
 // Windows removes it when the driver unloads. Never change a service or its start type.
 internal static class DriverCleanup {
  internal enum Kind { Missing, Own, Other }

  internal static Kind Classify(string image, int type, int start, int pending, string expected) {
   if (image == null) return Kind.Missing;
   if (type != 1 || start != 4 || pending != 1 || String.IsNullOrEmpty(expected)) return Kind.Other;
   string normalized = image.Trim().Trim('"');
   if (normalized.StartsWith(@"\??\", StringComparison.Ordinal)) normalized = normalized.Substring(4);
   if (!String.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase)) return Kind.Other;
   return Kind.Own;
  }

  internal static Kind Query() {
   try {
    using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinDivert", false)) {
     if (k == null) return Kind.Missing;
     return Classify(
      Convert.ToString(k.GetValue("ImagePath", "")),
      Convert.ToInt32(k.GetValue("Type", 0)),
      Convert.ToInt32(k.GetValue("Start", -1)),
      Convert.ToInt32(k.GetValue("DeleteFlag", 0)),
      Path.Combine(Route.Root, "WinDivert64.sys"));
    }
   } catch {
    return Kind.Other;
   }
  }

  internal static bool InUse() {
   string[] apps = new[] { "ProxyBridge_CLI", "ProxyBridge", "ProxyBridgeSvc" };
   for (int a = 0; a < apps.Length; a++) {
    Process[] procs = null;
    try {
     procs = Process.GetProcessesByName(apps[a]);
     if (procs.Length != 0) return true;
    } finally {
     if (procs != null) {
      for (int i = 0; i < procs.Length; i++) {
       try { procs[i].Dispose(); } catch { }
      }
     }
    }
   }
   return false;
  }

  internal static string StopAfterConsent() {
   try {
    if (Query() == Kind.Missing) return null;
    if (InUse() || Query() != Kind.Own) return "另有组件在使用网络驱动，或安装位置不匹配。已保留驱动。";
    Route.Verify();
    var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
    if (!File.Exists(sc) || Query() != Kind.Own || InUse()) return "无法安全核实临时驱动的状态，未请求停止。";
    var info = new ProcessStartInfo(sc, "stop WinDivert") {
     UseShellExecute = true,
     Verb = "runas",
     WindowStyle = ProcessWindowStyle.Hidden,
     WorkingDirectory = Environment.SystemDirectory
    };
    using (var proc = Process.Start(info)) {
     if (proc == null || !proc.WaitForExit(9500)) return "Windows 尚未确认驱动停止。分流进程已关闭。";
    }
    for (int i = 0; i < 20; i++) {
     if (Query() == Kind.Missing) return null;
     Thread.Sleep(150);
    }
    return "分流进程已关闭，Windows 仍保留驱动。它不会随系统自动启动。";
   } catch (System.ComponentModel.Win32Exception e) {
    return e.NativeErrorCode == 1223
     ? "已取消权限请求。分流已经停止，临时驱动可能仍在内存中。"
     : "分流已停止，Windows 未确认驱动卸载。";
   } catch {
    return "分流已停止，临时驱动的状态无法核实。";
   }
  }
 }
}
