using System;
using System.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

namespace SkyLaunch {
 internal sealed class Relay : IDisposable {
  const int DefaultMaxConnections = 128;
  const int DefaultHalfCloseDrainMs = 10000;
  const int HandshakeTimeoutMs = 6500;
  const int ConnectTimeoutMs = 5200;
  const int ProxyReplyTimeoutMs = 7200;
  const uint KeepAliveTimeMs = 20000;
  const uint KeepAliveIntervalMs = 5000;

  static readonly byte[] KeepAliveBytes = BuildKeepAliveBytes(1, KeepAliveTimeMs, KeepAliveIntervalMs);

  readonly TcpListener listener;
  readonly Func<int, int> sessionForSource;
  readonly Action<string> Log;
  readonly int maxConnections;
  readonly int halfCloseDrainMs;
  readonly object gate = new object();
  readonly CancellationTokenSource shutdownCts = new CancellationTokenSource();
  readonly Dictionary<long, ActiveConn> connections = new Dictionary<long, ActiveConn>();
  readonly List<VoiceLink> voiceLinks = new List<VoiceLink>();
  readonly Task acceptTask;
  long nextConnId;
  int slotCount;

  internal readonly int port, upstream;
  internal int replied, primary, failures, active, voiceAttempts, voiceReplies;
  internal int rejectedSlots, rejectedSource, rejectedPolicy, halfClosedCount;
  internal volatile bool closed;

  sealed class ActiveConn {
   internal readonly long id;
   internal readonly TcpClient source;
   internal readonly TcpClient upstream;
   internal readonly CancellationTokenSource cts;
   internal Task task;

   internal ActiveConn(long connId, TcpClient client, TcpClient remote, CancellationToken parentToken) {
    id = connId;
    source = client;
    upstream = remote;
    cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
   }
  }

  sealed class HelloResult {
   internal string Host;
   internal byte[] Wire;
  }

  internal sealed class VoiceLink {
   internal int pid;
   internal TcpClient source, upstream;
   internal CancellationTokenSource cts;
   internal long lastReply, lastSent;
   internal volatile string closeReason;
  }

  internal sealed class VoiceStatus {
   internal readonly VoiceLink[] links;
   internal readonly int pid;
   internal readonly int seconds, sentSeconds;

   internal static int Age(long value) {
    return value == 0 ? -1 : (int)Math.Max(0, (Stopwatch.GetTimestamp() - value) / Stopwatch.Frequency);
   }

   internal VoiceStatus(int owner, VoiceLink[] items) {
    pid = owner;
    links = items;
    long newest = 0, sent = 0;
    foreach (var item in items) {
     newest = Math.Max(newest, Interlocked.Read(ref item.lastReply));
     sent = Math.Max(sent, Interlocked.Read(ref item.lastSent));
    }
    seconds = Age(newest);
    sentSeconds = Age(sent);
   }

   internal int Count { get { return links.Length; } }

   static string When(int age) {
    return age < 0 ? "暂无" : age < 2 ? "刚刚" : age > 3600 ? "超过 1 小时前" : age + " 秒前";
   }

   internal string Detail {
    get {
     return "本轮 TCP 最近发送 " + When(sentSeconds) + "，最近收到 " + When(seconds) + "。\n仅统计经过本机中继的连接，静音或使用 UDP 时可能没有数据。";
    }
   }

   internal string Text {
    get {
     if (Count == 0) return "暂无 TCP 连接";
     return Count + " 路 · " + (seconds < 0 ? "等待回包" : seconds < 2 ? "刚收到数据" : seconds > 3600 ? "超过 1 小时无回包" : seconds + " 秒前回包");
    }
   }
  }

  internal int ActiveConnections {
   get { return Volatile.Read(ref slotCount); }
  }

  static byte[] BuildKeepAliveBytes(uint enabled, uint timeMs, uint intervalMs) {
   var buf = new byte[12];
   BitConverter.GetBytes(enabled).CopyTo(buf, 0);
   BitConverter.GetBytes(timeMs).CopyTo(buf, 4);
   BitConverter.GetBytes(intervalMs).CopyTo(buf, 8);
   return buf;
  }

  static void EnableKeepAlive(TcpClient client) {
   try {
    client.Client.IOControl(IOControlCode.KeepAliveValues, KeepAliveBytes, null);
   } catch { }
  }

  static void CloseSafe(TcpClient client) {
   if (client == null) return;
   try { client.Close(); } catch { }
  }

  static void ShutdownSendSafe(TcpClient client) {
   if (client == null) return;
   try {
    var sock = client.Client;
    if (sock != null && sock.Connected) sock.Shutdown(SocketShutdown.Send);
   } catch { }
  }

  static void CancelSafe(CancellationTokenSource cts) {
   if (cts == null) return;
   try { cts.Cancel(); } catch { }
  }

  void SafeLog(string message) {
   if (Log == null) return;
   try { Log(message); } catch { }
  }

  internal VoiceStatus ReadVoice(int pid) {
   lock (gate) {
    return new VoiceStatus(pid, voiceLinks.Where(x => x.pid == pid && pid > 0).ToArray());
   }
  }

  // Only disconnect the exact channels present when the user was asked.
  // Any new connections (including a reconnect during confirmation) survive.
  internal int DisconnectVoice(VoiceStatus requested, int currentPid) {
   return CloseVoice(requested, currentPid, "manual");
  }

  internal int ReleaseExited(VoiceStatus selected, ExitWatch last, Bridge.Snapshot verified) {
   if (last == null || !last.Matches(verified)) return 0;
   return CloseVoice(selected, last.pid, "exited");
  }

  internal int ReleaseForPid(int pid, string reason) {
   if (pid <= 0) return 0;
   var closing = new List<VoiceLink>();
   lock (gate) {
    if (closed) return 0;
    for (int i = voiceLinks.Count - 1; i >= 0; i--) {
     var channel = voiceLinks[i];
     if (channel.pid != pid) continue;
     voiceLinks.RemoveAt(i);
     channel.closeReason = reason;
     closing.Add(channel);
    }
   }
   for (int i = 0; i < closing.Count; i++) {
    CancelSafe(closing[i].cts);
    CloseSafe(closing[i].source);
    CloseSafe(closing[i].upstream);
   }
   return closing.Count;
  }

  int CloseVoice(VoiceStatus requested, int currentPid, string reason) {
   if (requested == null || currentPid <= 0 || requested.pid != currentPid) return 0;
   var closing = new List<VoiceLink>();
   lock (gate) {
    if (closed) return 0;
    foreach (var channel in requested.links) {
     if (channel.pid != currentPid || !voiceLinks.Remove(channel)) continue;
     channel.closeReason = reason;
     closing.Add(channel);
    }
   }
   foreach (var channel in closing) {
    CancelSafe(channel.cts);
    CloseSafe(channel.source);
    CloseSafe(channel.upstream);
   }
   return closing.Count;
  }

  // Exact IPv4 addresses from OpenAI's public chatgpt-voice.json. No DNS or address ranges are added to Windows.
  static readonly HashSet<string> voice = LoadVoice();

  static HashSet<string> LoadVoice() {
   var allowed = new HashSet<string>(StringComparer.Ordinal);
   using (var file = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("VoiceRanges.txt"))
   using (var reader = new StreamReader(file)) {
    string line;
    while ((line = reader.ReadLine()) != null) {
     var parts = line.Trim().Split('/');
     IPAddress ip;
     if (parts.Length != 2 || parts[1] != "32" || !IPAddress.TryParse(parts[0], out ip) ||
         ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) {
      throw new InvalidDataException();
     }
     allowed.Add(ip.ToString());
    }
   }
   return allowed;
  }

  internal static bool VoiceAddress(string ip) { return voice.Contains(ip); }

  internal Relay(int bind, int dest, Func<int, int> resolve, Action<string> logger)
   : this(bind, dest, resolve, logger, DefaultMaxConnections, DefaultHalfCloseDrainMs) {
  }

  internal Relay(int bind, int dest, Func<int, int> resolve, Action<string> logger, int maxConns, int drainTimeoutMs) {
   sessionForSource = resolve;
   Log = logger;
   upstream = dest;
   maxConnections = maxConns > 0 ? maxConns : DefaultMaxConnections;
   halfCloseDrainMs = drainTimeoutMs > 0 ? drainTimeoutMs : DefaultHalfCloseDrainMs;
   listener = new TcpListener(IPAddress.Loopback, bind);
   listener.ExclusiveAddressUse = true;
   listener.Start(128);
   port = ((IPEndPoint)listener.LocalEndpoint).Port;
   acceptTask = Task.Run((Func<Task>)AcceptLoopAsync);
  }

  bool TryAcquireSlot() {
   while (true) {
    int current = Volatile.Read(ref slotCount);
    if (current >= maxConnections) return false;
    if (Interlocked.CompareExchange(ref slotCount, current + 1, current) == current) return true;
   }
  }

  void ReleaseSlot() {
   Interlocked.Decrement(ref slotCount);
  }

  async Task AcceptLoopAsync() {
   CancellationToken ct = shutdownCts.Token;
   while (!closed && !ct.IsCancellationRequested) {
    bool retryDelay = false;
    try {
     var c = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
     if (closed || ct.IsCancellationRequested) {
      CloseSafe(c);
      return;
     }
     if (!TryAcquireSlot()) {
      Interlocked.Increment(ref rejectedSlots);
      CloseSafe(c);
      continue;
     }
     var remote = new TcpClient(AddressFamily.InterNetwork);
     long connId = Interlocked.Increment(ref nextConnId);
     var conn = new ActiveConn(connId, c, remote, ct);
     bool registered = false;
     lock (gate) {
      if (!closed) {
       connections[connId] = conn;
       registered = true;
      }
     }
     if (!registered) {
      conn.cts.Dispose();
      CloseSafe(remote);
      CloseSafe(c);
      ReleaseSlot();
      return;
     }
     conn.task = Task.Run(() => HandleClientAsync(conn));
    } catch (ObjectDisposedException) {
     return;
    } catch (SocketException) {
     if (closed || ct.IsCancellationRequested) return;
     retryDelay = true;
    } catch {
     if (closed || ct.IsCancellationRequested) return;
     retryDelay = true;
    }
    if (retryDelay) {
     try { await Task.Delay(150, ct).ConfigureAwait(false); } catch { return; }
    }
   }
  }

  static void Ensure(bool success) { if (!success) throw new InvalidDataException(); }

  static int U16(byte[] b, int p) {
   Ensure(p >= 0 && p + 1 < b.Length);
   return 256 * b[p] + b[p + 1];
  }

  static byte[] Read(Stream s, int n) {
   Ensure(n > 0 && n <= 18432);
   var b = new byte[n];
   int k = 0;
   while (k < n) {
    int cnt = s.Read(b, k, n - k);
    if (cnt == 0) throw new EndOfStreamException();
    k += cnt;
   }
   return b;
  }

  static async Task<byte[]> ReadExactAsync(Stream s, int n, CancellationToken ct) {
   Ensure(n > 0 && n <= 18432);
   var b = new byte[n];
   int k = 0;
   while (k < n) {
    int cnt = await s.ReadAsync(b, k, n - k, ct).ConfigureAwait(false);
    if (cnt == 0) throw new EndOfStreamException();
    k += cnt;
   }
   return b;
  }

  internal static bool Eligible(string host) {
   if (String.IsNullOrEmpty(host) || host.Length > 253 || host.Contains("..") || host.StartsWith(".") ||
       !host.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.')) return false;
   foreach (var domain in new[] { "chatgpt.com", "openai.com", "oaiusercontent.com", "oaistatic.com", "oai.live", "oaistatsig.com" }) {
    if (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal)) return true;
   }
   return false;
  }

  // Read only the public server name in the initial TLS handshake. Keep the TLS stream intact.
  internal static string Host(byte[] b) {
   Ensure(b.Length > 42 && b[0] == 1);
   int i = 38;
   i += 1 + b[i];
   i += 2 + U16(b, i);
   Ensure(i < b.Length);
   i += 1 + b[i];
   int end = i + 2 + U16(b, i);
   Ensure(end <= b.Length);
   i += 2;
   while (i + 4 <= end) {
    int kind = U16(b, i), len = U16(b, i + 2);
    i += 4;
    Ensure(i + len <= end);
    if (kind == 0) {
     Ensure(len > 5 && b[i + 2] == 0);
     int n = U16(b, i + 3);
     Ensure(n > 0 && n <= 253 && n + 5 <= len);
     string name = Encoding.ASCII.GetString(b, i + 5, n).ToLowerInvariant();
     Ensure(Eligible(name));
     return name;
    }
    i += len;
   }
   throw new InvalidDataException();
  }

  static void Write(Stream s, byte[] b) { s.Write(b, 0, b.Length); }

  // A ClientHello can be split between TLS records. Forward each byte unchanged.
  internal static string ReadHello(Stream input, out byte[] wire) {
   using (var raw = new MemoryStream())
   using (var hello = new MemoryStream()) {
    for (int n = 0; n < 16; n++) {
     var h = Read(input, 5);
     Ensure(h[0] == 22 && h[1] == 3);
     var fragment = Read(input, U16(h, 3));
     Write(raw, h);
     Write(raw, fragment);
     Write(hello, fragment);
     Ensure(hello.Length <= 81920);
     if (hello.Length < 4) continue;
     var body = hello.GetBuffer();
     Ensure(body[0] == 1);
     int size = 4 + 65536 * body[1] + U16(body, 2);
     Ensure(size >= 43 && size <= 65540);
     if (hello.Length < size) continue;
     wire = raw.ToArray();
     hello.SetLength(size);
     return Host(hello.ToArray());
    }
    throw new InvalidDataException();
   }
  }

  static async Task<HelloResult> ReadHelloAsync(Stream input, CancellationToken ct) {
   using (var raw = new MemoryStream())
   using (var hello = new MemoryStream()) {
    for (int n = 0; n < 16; n++) {
     var h = await ReadExactAsync(input, 5, ct).ConfigureAwait(false);
     Ensure(h[0] == 22 && h[1] == 3);
     var fragment = await ReadExactAsync(input, U16(h, 3), ct).ConfigureAwait(false);
     raw.Write(h, 0, h.Length);
     raw.Write(fragment, 0, fragment.Length);
     hello.Write(fragment, 0, fragment.Length);
     Ensure(hello.Length <= 81920);
     if (hello.Length < 4) continue;
     var body = hello.GetBuffer();
     Ensure(body[0] == 1);
     int size = 4 + 65536 * body[1] + U16(body, 2);
     Ensure(size >= 43 && size <= 65540);
     if (hello.Length < size) continue;
     hello.SetLength(size);
     return new HelloResult { Host = Host(hello.ToArray()), Wire = raw.ToArray() };
    }
    throw new InvalidDataException();
   }
  }

  static async Task<string> HandshakeAsync(Stream s, CancellationToken ct) {
   var h = await ReadExactAsync(s, 2, ct).ConfigureAwait(false);
   Ensure(h[0] == 5 && h[1] > 0);
   var methods = await ReadExactAsync(s, h[1], ct).ConfigureAwait(false);
   Ensure(methods.Contains((byte)0));
   var okMethod = new byte[] { 5, 0 };
   await s.WriteAsync(okMethod, 0, okMethod.Length, ct).ConfigureAwait(false);
   var cmd = await ReadExactAsync(s, 4, ct).ConfigureAwait(false);
   Ensure(cmd[0] == 5 && cmd[1] == 1 && cmd[2] == 0);
   string destination;
   if (cmd[3] == 1) {
    destination = new IPAddress(await ReadExactAsync(s, 4, ct).ConfigureAwait(false)).ToString();
   } else if (cmd[3] == 3) {
    var lenByte = await ReadExactAsync(s, 1, ct).ConfigureAwait(false);
    destination = Encoding.ASCII.GetString(await ReadExactAsync(s, lenByte[0], ct).ConfigureAwait(false));
   } else if (cmd[3] == 4) {
    var addr = new IPAddress(await ReadExactAsync(s, 16, ct).ConfigureAwait(false));
    destination = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4().ToString() : addr.ToString();
   } else {
    throw new InvalidDataException();
   }
   Ensure(U16(await ReadExactAsync(s, 2, ct).ConfigureAwait(false), 0) == 443);
   var reply = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 };
   await s.WriteAsync(reply, 0, reply.Length, ct).ConfigureAwait(false);
   return destination;
  }

  static async Task ConnectUpstreamAsync(TcpClient remote, int upstreamPort, string host, CancellationToken connToken) {
   using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(connToken)) {
    connectCts.CancelAfter(ConnectTimeoutMs);
    using (connectCts.Token.Register(() => CloseSafe(remote))) {
     var conn = remote.ConnectAsync(IPAddress.Loopback, upstreamPort);
     var done = await Task.WhenAny(conn, Task.Delay(ConnectTimeoutMs, connectCts.Token)).ConfigureAwait(false);
     if (done != conn) {
      var ignoredFault = conn.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
      throw new TimeoutException();
     }
     await conn.ConfigureAwait(false);
    }
   }
   remote.NoDelay = true;
   remote.ReceiveTimeout = 0;
   remote.SendTimeout = 0;

   var link = remote.GetStream();
   using (var replyCts = CancellationTokenSource.CreateLinkedTokenSource(connToken)) {
    replyCts.CancelAfter(ProxyReplyTimeoutMs);
    using (replyCts.Token.Register(() => CloseSafe(remote))) {
     byte[] req = Encoding.ASCII.GetBytes("CONNECT " + host + ":443 HTTP/1.1\r\nHost: " + host + ":443\r\n\r\n");
     await link.WriteAsync(req, 0, req.Length, replyCts.Token).ConfigureAwait(false);

     var reply = new byte[4096];
     int total = 0;
     while (total < reply.Length) {
      int n = await link.ReadAsync(reply, total, reply.Length - total, replyCts.Token).ConfigureAwait(false);
      if (n <= 0) break;
      total += n;
      for (int i = Math.Max(3, total - n); i < total; i++) {
       if (reply[i - 3] == 13 && reply[i - 2] == 10 && reply[i - 1] == 13 && reply[i] == 10) {
        string first = Encoding.ASCII.GetString(reply, 0, i + 1).Split('\r')[0];
        Ensure(first.StartsWith("HTTP/1.", StringComparison.Ordinal) && first.Split(' ').ElementAtOrDefault(1) == "200");
        return;
       }
      }
     }
     throw new IOException("CONNECT refused");
    }
   }
  }

  async Task PumpDirectionAsync(
   Stream input,
   Stream output,
   TcpClient destClient,
   VoiceLink channel,
   bool returning,
   CancellationTokenSource connCts,
   CancellationTokenSource drainCts,
   int[] halfClosedFlag) {
   byte[] buffer = new byte[32768];
   try {
    while (!closed && !connCts.IsCancellationRequested && !drainCts.IsCancellationRequested) {
     int n = await input.ReadAsync(buffer, 0, buffer.Length, drainCts.Token).ConfigureAwait(false);
     if (n == 0) {
      // Clean TCP half-close: propagate FIN to the peer write side and allow a bounded drain window.
      // Client-initiated FIN waits up to halfCloseDrainMs so delayed server replies arrive intact.
      // Server-initiated FIN uses a shorter drain window so closed tunnels leave voice/active state promptly.
      if (Interlocked.Exchange(ref halfClosedFlag[0], 1) == 0) {
       Interlocked.Increment(ref halfClosedCount);
       int drainMs = returning ? Math.Min(halfCloseDrainMs, 500) : halfCloseDrainMs;
       try { drainCts.CancelAfter(drainMs); } catch { }
      }
      if (returning && channel != null) {
       lock (gate) { voiceLinks.Remove(channel); }
      }
      ShutdownSendSafe(destClient);
      return;
     }
     await output.WriteAsync(buffer, 0, n, drainCts.Token).ConfigureAwait(false);
     if (channel != null) {
      if (!returning) {
       Interlocked.Exchange(ref channel.lastSent, Stopwatch.GetTimestamp());
      } else if (Interlocked.Exchange(ref channel.lastReply, Stopwatch.GetTimestamp()) == 0) {
       Interlocked.Increment(ref voiceReplies);
       SafeLog("voice TCP server data returned");
      }
     }
    }
   } catch (OperationCanceledException) {
    // Bounded drain timeout or explicit shutdown/disconnect.
   } catch (IOException) {
    CancelSafe(connCts);
   } catch (ObjectDisposedException) {
    CancelSafe(connCts);
   } catch (SocketException) {
    CancelSafe(connCts);
   }
  }

  async Task PumpPairAsync(TcpClient client, TcpClient remote, VoiceLink channel, CancellationTokenSource connCts) {
   var clientStream = client.GetStream();
   var remoteStream = remote.GetStream();
   using (var drainCts = CancellationTokenSource.CreateLinkedTokenSource(connCts.Token)) {
    using (drainCts.Token.Register(() => { CloseSafe(client); CloseSafe(remote); })) {
     int[] halfClosedFlag = new int[1];
     Task upToDown = PumpDirectionAsync(clientStream, remoteStream, remote, channel, false, connCts, drainCts, halfClosedFlag);
     Task downToUp = PumpDirectionAsync(remoteStream, clientStream, client, channel, true, connCts, drainCts, halfClosedFlag);
     await Task.WhenAll(upToDown, downToUp).ConfigureAwait(false);
    }
   }
  }

  async Task HandleClientAsync(ActiveConn conn) {
   TcpClient c = conn.source;
   TcpClient remote = conn.upstream;
   VoiceLink channel = null;
   bool counted = false, approved = false, media = false;
   string stage = "source";
   try {
    var remoteEp = c.Client.RemoteEndPoint as IPEndPoint;
    if (remoteEp == null) {
     Interlocked.Increment(ref rejectedSource);
     return;
    }
    int source = remoteEp.Port;
    int id = Sockets.Client(source, port);
    int session = id == 0 ? 0 : sessionForSource(id);
    if (session <= 0) {
     Interlocked.Increment(ref rejectedSource);
     return;
    }
    approved = true;
    c.NoDelay = true;
    c.SendTimeout = 0;
    c.ReceiveTimeout = 0;

    var stream = c.GetStream();
    string destination;
    HelloResult hello = null;
    string host;

    using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(conn.cts.Token)) {
     hsCts.CancelAfter(HandshakeTimeoutMs);
     using (hsCts.Token.Register(() => CloseSafe(c))) {
      stage = "SOCKS";
      destination = await HandshakeAsync(stream, hsCts.Token).ConfigureAwait(false);
      media = VoiceAddress(destination);
      if (media) {
       host = destination;
       Interlocked.Increment(ref voiceAttempts);
       channel = new VoiceLink { pid = session, source = c, upstream = remote, cts = conn.cts };
       lock (gate) {
        if (closed) return;
        voiceLinks.Add(channel);
       }
       SafeLog("voice endpoint matched official list");
      } else {
       stage = "TLS name";
       try {
        hello = await ReadHelloAsync(stream, hsCts.Token).ConfigureAwait(false);
        host = hello.Host;
       } catch (InvalidDataException) {
        Interlocked.Increment(ref rejectedPolicy);
        throw;
       }
      }
     }
    }

    if (closed || conn.cts.IsCancellationRequested) return;

    stage = "upstream";
    await ConnectUpstreamAsync(remote, upstream, host, conn.cts.Token).ConfigureAwait(false);
    EnableKeepAlive(c);
    EnableKeepAlive(remote);

    var link = remote.GetStream();
    if (media) {
     stage = "voice";
     counted = true;
     Interlocked.Increment(ref active);
     SafeLog("voice TCP tunnel via local Clash");
     await PumpPairAsync(c, remote, channel, conn.cts).ConfigureAwait(false);
     return;
    }

    stage = "TLS reply";
    using (var replyCts = CancellationTokenSource.CreateLinkedTokenSource(conn.cts.Token)) {
     replyCts.CancelAfter(ProxyReplyTimeoutMs);
     using (replyCts.Token.Register(() => { CloseSafe(c); CloseSafe(remote); })) {
      await link.WriteAsync(hello.Wire, 0, hello.Wire.Length, replyCts.Token).ConfigureAwait(false);
      byte[] first = await ReadExactAsync(link, 5, replyCts.Token).ConfigureAwait(false);
      await stream.WriteAsync(first, 0, first.Length, replyCts.Token).ConfigureAwait(false);
      bool handshake = first[0] == 22 && first[1] == 3 && U16(first, 3) >= 4;
      if (handshake) {
       byte[] start = await ReadExactAsync(link, 4, replyCts.Token).ConfigureAwait(false);
       await stream.WriteAsync(start, 0, start.Length, replyCts.Token).ConfigureAwait(false);
       handshake = start[0] == 2;
      }
      if (handshake) {
       counted = true;
       Interlocked.Increment(ref active);
       Interlocked.Increment(ref replied);
       bool primaryHost = host == "chatgpt.com" || host == "api.openai.com";
       if (primaryHost) Interlocked.Increment(ref primary);
       SafeLog("TLS server reply via " + upstream + " endpoint=" + (primaryHost ? host : "other approved host"));
      } else {
       Interlocked.Increment(ref failures);
       SafeLog("Unexpected upstream response");
      }
     }
    }

    await PumpPairAsync(c, remote, null, conn.cts).ConfigureAwait(false);
   } catch (Exception ex) {
    if (!closed && approved && !counted && (channel == null || channel.closeReason == null)) {
     Interlocked.Increment(ref failures);
     SafeLog("relay " + stage + " " + ex.GetType().Name);
    }
   } finally {
    CloseSafe(c);
    CloseSafe(remote);
    lock (gate) {
     if (channel != null) voiceLinks.Remove(channel);
     connections.Remove(conn.id);
    }
    if (channel != null && !closed) {
     SafeLog("voice TCP closed (" + (channel.closeReason ?? "normal or peer") +
      ") last send/receive seconds=" + VoiceStatus.Age(Interlocked.Read(ref channel.lastSent)) + "/" + VoiceStatus.Age(Interlocked.Read(ref channel.lastReply)));
    }
    if (counted) Interlocked.Decrement(ref active);
    conn.cts.Dispose();
    ReleaseSlot();
   }
  }

  public void Dispose() {
   VoiceStatus last;
   ActiveConn[] pending;
   Task[] pendingTasks;
   lock (gate) {
    if (closed) return;
    closed = true;
    last = new VoiceStatus(0, voiceLinks.ToArray());
    voiceLinks.Clear();
    pending = connections.Values.ToArray();
    pendingTasks = pending.Where(x => x.task != null).Select(x => x.task).ToArray();
   }

   CancelSafe(shutdownCts);
   try { listener.Stop(); } catch { }
   for (int i = 0; i < pending.Length; i++) {
    CancelSafe(pending[i].cts);
    CloseSafe(pending[i].source);
    CloseSafe(pending[i].upstream);
   }

   try {
    var waitList = new List<Task>();
    if (acceptTask != null) waitList.Add(acceptTask);
    waitList.AddRange(pendingTasks);
    if (waitList.Count > 0) Task.WaitAll(waitList.ToArray(), 1500);
   } catch { }

   if (last.Count > 0) {
    SafeLog("voice TCP at route shutdown count=" + last.Count + " last send/receive seconds=" + last.sentSeconds + "/" + last.seconds);
   }
   try { shutdownCts.Dispose(); } catch { }
  }

  internal static int Probe(StreamWriter output) {
   var self = Process.GetCurrentProcess().Id;
   using (var t = new Relay(0, Support.Target(), i => i == self ? self : 0, s => output.WriteLine("Test: " + s)))
   using (var c = new TcpClient(AddressFamily.InterNetwork)) {
    c.ReceiveTimeout = 9000;
    c.SendTimeout = 8000;
    c.Connect(IPAddress.Loopback, t.port);
    var s = c.GetStream();
    Write(s, new byte[] { 5, 1, 0 });
    Ensure(Read(s, 2)[1] == 0);
    // Reserved documentation address ensures the relay routes by name, never by local DNS.
    Write(s, new byte[] { 5, 1, 0, 1, 192, 0, 2, 9, 1, 187 });
    Ensure(Read(s, 10)[1] == 0);
    using (var ssl = new System.Net.Security.SslStream(s, false)) {
     ssl.AuthenticateAsClient("chatgpt.com", null, System.Security.Authentication.SslProtocols.Tls12, false);
     Write(ssl, Encoding.ASCII.GetBytes("HEAD / HTTP/1.1\r\nHost: chatgpt.com\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) SkydiveLink/2.1\r\nConnection: close\r\n\r\n"));
     string res = new StreamReader(ssl).ReadLine();
     output.WriteLine("TLS verified=" + ssl.IsAuthenticated + " " + res + " (control only)");
     return ssl.IsAuthenticated && res != null && res.Contains(" 200 ") && t.primary == 1 ? 0 : 2;
    }
   }
  }
 }
}
