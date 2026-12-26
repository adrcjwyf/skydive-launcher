using System;
using System.IO;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace SkyLaunch {
 internal static class Sockets {
  const uint ErrorInsufficientBuffer = 122;
  [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref int len, bool sort, int af, int kind, uint reserved);

  internal struct Row {
   internal int pid, port, dest, state;
   internal bool localLoop, loop, v6;
  }

  static int Port(int x) { return (x & 255) * 256 + ((x >> 8) & 255); }

  static bool IsLoopbackBytes(byte[] addr) {
   var ip = new IPAddress(addr);
   return IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
  }

  internal static List<Row> Read(bool ipv6 = false) {
   var list = new List<Row>();
   int size = 0;
   int family = ipv6 ? 23 : 2;
   int bytes = ipv6 ? 56 : 24;
   uint first = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
   if (first != 0 && first != ErrorInsufficientBuffer) return list;
   if (size < 4 || size > 64000000) return list;

   for (int attempt = 0; attempt < 4; attempt++) {
    int alloc = size + 8192;
    if (alloc > 64000000) alloc = 64000000;
    IntPtr p = Marshal.AllocHGlobal(alloc);
    try {
     int callSize = alloc;
     uint res = GetExtendedTcpTable(p, ref callSize, false, family, 5, 0);
     if (res == ErrorInsufficientBuffer) {
      size = Math.Max(callSize, alloc + 16384);
      continue;
     }
     if (res != 0) return list;
     int n = Marshal.ReadInt32(p);
     for (int i = 0; i < n && 4 + (i + 1) * bytes <= callSize; i++) {
      int off = 4 + i * bytes;
      if (ipv6) {
       var localAddr = new byte[16];
       var remoteAddr = new byte[16];
       Marshal.Copy(IntPtr.Add(p, off), localAddr, 0, 16);
       Marshal.Copy(IntPtr.Add(p, off + 24), remoteAddr, 0, 16);
       list.Add(new Row {
        v6 = true,
        state = Marshal.ReadInt32(p, off + 48),
        localLoop = IsLoopbackBytes(localAddr),
        port = Port(Marshal.ReadInt32(p, off + 20)),
        loop = IsLoopbackBytes(remoteAddr),
        dest = Port(Marshal.ReadInt32(p, off + 44)),
        pid = Marshal.ReadInt32(p, off + 52)
       });
       continue;
      }
      list.Add(new Row {
       state = Marshal.ReadInt32(p, off),
       localLoop = Marshal.ReadByte(p, off + 4) == 127,
       port = Port(Marshal.ReadInt32(p, off + 8)),
       loop = Marshal.ReadByte(p, off + 12) == 127,
       dest = Port(Marshal.ReadInt32(p, off + 16)),
       pid = Marshal.ReadInt32(p, off + 20)
      });
     }
     return list;
    } finally {
     Marshal.FreeHGlobal(p);
    }
   }
   return list;
  }

  internal static int Client(int src, int dst) {
   var rows = Read();
   for (int i = 0; i < rows.Count; i++) {
    var x = rows[i];
    if (x.port == src && x.dest == dst && x.localLoop && x.loop && (x.state == 5 || x.state == 6 || x.state == 8)) {
     return x.pid;
    }
   }
   return 0;
  }

  internal static Row External(int pid) {
   var row = Read().FirstOrDefault(x => x.pid == pid && !x.loop && x.dest == 443 && (x.state == 3 || x.state == 5));
   return row.pid != 0 ? row : Read(true).FirstOrDefault(x => x.pid == pid && !x.loop && x.dest == 443 && (x.state == 3 || x.state == 5));
  }
 }

 internal static class Support {
  [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr obj);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr handle, int flags, StringBuilder sb, ref int size);
  [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint processId);

  internal struct UdpProbeResult {
   internal bool supported;
   internal byte replyCode;
   internal string message;
  }

  internal static bool TryAttachParentConsole() {
   try {
    if (!Console.IsOutputRedirected) {
     return AttachConsole(uint.MaxValue);
    }
   } catch { }
   return false;
  }

  internal static string Image(int pid) {
   var h = OpenProcess(4096, false, pid);
   if (h == IntPtr.Zero) return "";
   try {
    int size = 3072;
    var sb = new StringBuilder(size);
    return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : "";
   } finally {
    CloseHandle(h);
   }
  }

  internal static bool OtherRoute(string name) {
   Process[] procs = null;
   try {
    procs = Process.GetProcessesByName(name);
    for (int i = 0; i < procs.Length; i++) {
     try {
      if (procs[i].SessionId == Bridge.Session) return true;
     } catch { }
    }
    return false;
   } finally {
    if (procs != null) {
     for (int i = 0; i < procs.Length; i++) {
      try { procs[i].Dispose(); } catch { }
     }
    }
   }
  }

  static bool IsClashProcess(int pid) {
   if (pid <= 0) return false;
   try {
    using (var proc = Process.GetProcessById(pid)) {
     string name = proc.ProcessName;
     return String.Equals(name, "verge-mihomo", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(name, "verge-mihomo-alpha", StringComparison.OrdinalIgnoreCase);
    }
   } catch (ArgumentException) {
    return false;
   } catch (InvalidOperationException) {
    return false;
   } catch {
    return false;
   }
  }

  static int FindListenerPid(int port) {
   var v4 = Sockets.Read();
   for (int i = 0; i < v4.Count; i++) {
    if (v4[i].state == 2 && v4[i].port == port && v4[i].localLoop) return v4[i].pid;
   }
   for (int i = 0; i < v4.Count; i++) {
    if (v4[i].state == 2 && v4[i].port == port) return v4[i].pid;
   }
   var v6 = Sockets.Read(true);
   for (int i = 0; i < v6.Count; i++) {
    if (v6[i].state == 2 && v6[i].port == port) return v6[i].pid;
   }
   return 0;
  }

  internal static int Target() {
   if (!Object.Equals(Registry.GetValue(Bridge.Settings, "ProxyEnable", 0), 1)) {
    throw new IOException("系统代理未开启。请先检查 Clash。");
   }
   string value = Registry.GetValue(Bridge.Settings, "ProxyServer", "") as string;
   if (value == null) throw new IOException("无法读取本机代理。");
   foreach (var item in value.Split(';')) {
    var part = item.Trim();
    if (part.StartsWith("https=", StringComparison.OrdinalIgnoreCase)) part = part.Substring(6);
    if (part.Contains("=")) continue;
    Uri u;
    if (!Uri.TryCreate(part.Contains("://") ? part : "http://" + part, UriKind.Absolute, out u) ||
        u.Scheme != "http" ||
        !(u.Host == "localhost" || u.Host == "127.0.0.1") ||
        u.Port < 1 ||
        u.UserInfo != "") continue;
    if (u.Port == Route.Port || u.Port == 34010 || u.Port == 34011) {
     throw new IOException("上游与转发端口冲突。");
    }
    int pid = FindListenerPid(u.Port);
    if (!IsClashProcess(pid)) {
     throw new IOException("未检测到 Clash Verge 本机监听。");
    }
    return u.Port;
   }
   throw new IOException("仅支持本机 HTTP 或混合代理端口。");
  }

  static bool ReadExact(NetworkStream stream, byte[] buffer, int count) {
   int offset = 0;
   while (offset < count) {
    int n = stream.Read(buffer, offset, count - offset);
    if (n <= 0) return false;
    offset += n;
   }
   return true;
  }

  // Strictly loopback-only SOCKS5 UDP ASSOCIATE capability check.
  // Sends zero external UDP packets and closes the control channel immediately.
  internal static UdpProbeResult ProbeSocks5UdpSupport(int port, int timeoutMs = 1500) {
   var result = new UdpProbeResult();
   if (port <= 0 || port > 65535) {
    result.message = "invalid port";
    return result;
   }
   try {
    using (var client = new TcpClient(AddressFamily.InterNetwork)) {
     client.NoDelay = true;
     client.ReceiveTimeout = timeoutMs;
     client.SendTimeout = timeoutMs;
     var connectTask = client.ConnectAsync(IPAddress.Loopback, port);
     if (!connectTask.Wait(timeoutMs)) {
      result.message = "connect timeout";
      return result;
     }
     var stream = client.GetStream();
     stream.Write(new byte[] { 5, 1, 0 }, 0, 3);
     var greeting = new byte[2];
     if (!ReadExact(stream, greeting, 2) || greeting[0] != 5 || greeting[1] != 0) {
      result.message = "SOCKS5 greeting rejected";
      return result;
     }
     stream.Write(new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 10);
     var head = new byte[4];
     if (!ReadExact(stream, head, 4) || head[0] != 5) {
      result.message = "UDP ASSOCIATE reply invalid";
      return result;
     }
     result.replyCode = head[1];
     if (head[1] == 0) {
      int tailLen = head[3] == 1 ? 6 : (head[3] == 4 ? 18 : 0);
      if (tailLen > 0) {
       var tail = new byte[tailLen];
       ReadExact(stream, tail, tailLen);
      } else if (head[3] == 3) {
       int domainLen = stream.ReadByte();
       if (domainLen >= 0) {
        var tail = new byte[domainLen + 2];
        ReadExact(stream, tail, tail.Length);
       }
      }
      result.supported = true;
      result.message = "supported";
     } else {
      result.message = "refused (rep=" + head[1] + ")";
     }
     return result;
    }
   } catch (Exception ex) {
    result.message = ex.GetBaseException().GetType().Name;
    return result;
   }
  }
 }
}
