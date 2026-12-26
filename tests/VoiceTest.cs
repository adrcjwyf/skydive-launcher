using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Text;
using SkyLaunch;

class VoiceTest {
 static void Check(bool x, string name) { if (!x) throw new Exception(name); Console.WriteLine("OK " + name); }

 static byte[] Read(NetworkStream s, int n) {
  var b = new byte[n];
  int p = 0;
  while (p < n) { var got = s.Read(b, p, n - p); if (got < 1) throw new IOException(); p += got; }
  return b;
 }

 static void Send(Stream s, byte[] b) { s.Write(b, 0, b.Length); }

 static void Try(string ip) {
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  var request = new byte[] { 0, 11, 67, 100, 0, 65, 88, 9, 11, 3, 27, 15, 241 };
  var response = new byte[] { 2, 3, 4, 5, 6, 7 };
  var answer = Task.Run(() => {
   using (var c = server.AcceptTcpClient()) {
    c.ReceiveTimeout = 4000;
    var stream = c.GetStream();
    string header = "";
    while (header.Length < 250 && !header.EndsWith("\r\n\r\n")) header += (char)stream.ReadByte();
    Check(header.StartsWith("CONNECT " + ip + ":443 HTTP/1.1\r\n"), "voice destination preserved " + ip);
    Send(stream, Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));
    Check(Read(stream, request.Length).SequenceEqual(request), "non-HTTP bytes unchanged");
    Send(stream, response);
    Thread.Sleep(75);
   }
  });
  int self = Process.GetCurrentProcess().Id;
  try {
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, p => p == self ? self : 0, t => { }))
   using (var client = new TcpClient("127.0.0.1", r.port)) {
    client.ReceiveTimeout = 4500;
    var stream = client.GetStream();
    Send(stream, new byte[] { 5, 1, 0 });
    Check(Read(stream, 2)[1] == 0, "local channel");
    Send(stream, new byte[] { 5, 1, 0, 1 }.Concat(IPAddress.Parse(ip).GetAddressBytes()).Concat(new byte[] { 1, 187 }).ToArray());
    Check(Read(stream, 10)[1] == 0, "accepted destination");
    Send(stream, request);
    Check(Read(stream, response.Length).SequenceEqual(response), "server reply delivered");
    Check(answer.Wait(2500) && r.primary == 0 && r.voiceReplies == 1 && r.voiceAttempts == 1 && r.failures == 0, "voice counted separately");
    Check(SpinWait.SpinUntil(() => r.active == 0, 2000), "completed stream leaves the relay");
    Check(r.ReadVoice(self).seconds < 0 && r.ReadVoice(self).Count == 0, "a closed stream must not appear as a live voice reply");
   }
  } finally {
   server.Stop();
  }
 }

 static Task EchoOne(TcpListener server) {
  return Task.Run(async () => {
   using (var peer = await server.AcceptTcpClientAsync()) {
    peer.ReceiveTimeout = 6000;
    var data = peer.GetStream();
    string head = "";
    while (!head.EndsWith("\r\n\r\n") && head.Length < 256) {
     int value = data.ReadByte();
     if (value < 0) throw new EndOfStreamException();
     head += (char)value;
    }
    if (!head.StartsWith("CONNECT 102.37.57.54:443 ")) throw new IOException("unexpected destination");
    Send(data, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
    var buf = new byte[128];
    int n;
    try {
     while ((n = await data.ReadAsync(buf, 0, buf.Length)) > 0) {
      int start = buf[0] == 99 ? 1 : 0;
      if (n > start) await data.WriteAsync(buf, start, n - start);
     }
    } catch (IOException) { }
   }
  });
 }

 static TcpClient StartLocalClient(Relay r) {
  var c = new TcpClient("127.0.0.1", r.port);
  c.ReceiveTimeout = 5000;
  var stream = c.GetStream();
  Send(stream, new byte[] { 5, 1, 0 });
  Read(stream, 2);
  Send(stream, new byte[] { 5, 1, 0, 1, 102, 37, 57, 54, 1, 187 });
  if (Read(stream, 10)[1] != 0) throw new IOException("local proxy refused");
  return c;
 }

 static bool Echo(TcpClient c, byte value) {
  var s = c.GetStream();
  s.WriteByte(value);
  return s.ReadByte() == value;
 }

 static bool Ended(TcpClient c) {
  try { return c.GetStream().ReadByte() == -1; }
  catch (IOException e) { return !(e.InnerException is SocketException) || ((SocketException)e.InnerException).SocketErrorCode != SocketError.TimedOut; }
 }

 static void CheckVoiceReset() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   var one = EchoOne(server);
   var two = EchoOne(server);
   var three = EchoOne(server);
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }))
   using (var a = StartLocalClient(r)) {
    Check(SpinWait.SpinUntil(() => r.ReadVoice(self).Count == 1, 2200) && r.ReadVoice(self).seconds < 0, "open voice tunnel without a reply is still waiting");
    Check(r.ReadVoice(self).sentSeconds < 0, "SOCKS handshake is not counted as sent voice data");
    a.GetStream().WriteByte(99);
    Check(SpinWait.SpinUntil(() => r.ReadVoice(self).sentSeconds >= 0, 1800) && r.ReadVoice(self).seconds < 0, "outgoing voice data alone is not a reply");
    Check(Echo(a, 33) && SpinWait.SpinUntil(() => r.ReadVoice(self).seconds >= 0, 1200), "live voice return tracked");
    using (var b = StartLocalClient(r)) {
     Check(Echo(b, 31) && r.ReadVoice(self).Count == 2, "pair of simultaneous voice tunnels established");
     var requested = r.ReadVoice(self);
     Check(r.ReadVoice(self + 1).Count == 0 && r.DisconnectVoice(requested, self + 1) == 0 && Echo(a, 34), "wrong session cannot close a voice tunnel");
     using (var newer = StartLocalClient(r)) {
      Check(Echo(newer, 35) && r.ReadVoice(self).Count == 3, "third voice tunnel connected during confirmation");
      Check(r.DisconnectVoice(requested, self) == 2, "disconnect only the pair of confirmed voice tunnels");
      Check(Ended(a) && Ended(b) && r.DisconnectVoice(requested, self) == 0, "both old voice channels released exactly once");
      Check(Echo(newer, 36) && r.ReadVoice(self).Count == 1, "newer voice connection retained");
     }
    }
    Check(SpinWait.SpinUntil(() => r.ReadVoice(self).Count == 0, 2400), "the last disconnect clears live timing data");
    Check(r.ReadVoice(self).sentSeconds < 0 && r.ReadVoice(self).seconds < 0, "old traffic cannot carry into a new session");
   }
   Check(Task.WaitAll(new[] { one, two, three }, 4500), "all loopback channels released");
  } finally {
   server.Stop();
  }
 }

 static void CheckAbandonedVoice() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   var one = EchoOne(server);
   var two = EchoOne(server);
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }))
   using (var a = StartLocalClient(r)) {
    Check(Echo(a, 20), "first voice channel responds before process exit");
    var selected = r.ReadVoice(self);
    var previous = new Bridge.Snapshot();
    previous.RecordSky(self, true, true, 259, 101);
    var closed = new Bridge.Snapshot();
    closed.RecordSky(self, true, true, 1, 101);
    var changed = new Bridge.Snapshot();
    changed.RecordSky(self, true, true, 1, 202);
    var unknown = new Bridge.Snapshot { Known = false };
    var old = new ExitWatch(previous, self);
    Check(!old.Matches(previous) && !old.Matches(unknown) && !old.Matches(changed), "never clean a live, uncertain or recycled voice owner");
    Check(r.ReleaseExited(selected, old, previous) == 0 && r.ReleaseExited(selected, old, changed) == 0 && Echo(a, 21), "invalid exit cannot interrupt live voice");
    using (var b = StartLocalClient(r)) {
     Check(Echo(b, 22), "new voice channel can arrive after exit snapshot");
     Check(r.ReleaseExited(selected, old, closed) == 1 && Ended(a), "verified exit closes its obsolete relay channel");
     Check(r.ReleaseExited(selected, old, closed) == 0 && Echo(b, 23), "exit cleanup is idempotent and preserves later connections");
    }
    var owners = new RecordingOwners { complete = true };
    owners.Note(self + 1, 1, true);
    Check(!old.Warn(closed, owners), "another microphone user cannot trigger a stale warning");
    owners.Note(self, 1, true);
    Check(old.Warn(closed, owners) && !old.Warn(changed, owners), "only confirmed leftover input gets a tray warning");
   }
   Check(Task.WaitAll(new[] { one, two }, 4500), "release fake sessions after exit checks");
  } finally {
   server.Stop();
  }
 }

 static void CheckWhileQuitting() {
  int self = Process.GetCurrentProcess().Id;
  int summaries = 0;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   var echo = EchoOne(server);
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => {
    if (t.StartsWith("voice TCP at route shutdown count=1 last send/receive seconds=")) Interlocked.Increment(ref summaries);
   }))
   using (var a = StartLocalClient(r)) {
    Check(Echo(a, 37), "voice still connected before route shutdown");
    var requested = r.ReadVoice(self);
    r.Dispose();
    Check(Ended(a) && r.ReadVoice(self).Count == 0 && r.DisconnectVoice(requested, self) == 0, "shutdown invalidates all pending voice confirmations");
    Check(echo.Wait(2200), "shutdown releases the other end of a busy tunnel");
   }
   Check(summaries == 1, "record only one age summary if the launcher quits during voice");
  } finally {
   server.Stop();
  }
 }

 static void CheckHalfClosePreserved() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   byte[] expectedReply = Encoding.ASCII.GetBytes("HALF_CLOSE_OK_PAYLOAD");
   var serverTask = Task.Run(() => {
    using (var peer = server.AcceptTcpClient()) {
     peer.ReceiveTimeout = 4000;
     var s = peer.GetStream();
     string head = "";
     while (!head.EndsWith("\r\n\r\n") && head.Length < 256) head += (char)s.ReadByte();
     Send(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
     var req = new byte[4];
     int n = s.Read(req, 0, req.Length);
     if (n != 4) throw new IOException("short req");
     // Wait for client FIN (half-close), then delay 150ms before sending response.
     int eof = s.ReadByte();
     if (eof != -1) throw new IOException("expected FIN");
     Thread.Sleep(150);
     Send(s, expectedReply);
     peer.Client.Shutdown(SocketShutdown.Send);
    }
   });
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }, 128, 3000))
   using (var c = StartLocalClient(r)) {
    var cs = c.GetStream();
    Send(cs, new byte[] { 1, 2, 3, 4 });
    c.Client.Shutdown(SocketShutdown.Send);
    var got = Read(cs, expectedReply.Length);
    Check(got.SequenceEqual(expectedReply), "TCP half-close preserves delayed server response");
    Check(r.halfClosedCount >= 1, "half-close metric incremented");
    Check(serverTask.Wait(3000), "half-close server completed cleanly");
    Check(SpinWait.SpinUntil(() => r.active == 0 && r.ActiveConnections == 0, 2000), "half-close tunnel released all slots");
   }
  } finally {
   server.Stop();
  }
 }

 static void CheckHalfCloseDrainTimeout() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  var serverDone = new ManualResetEventSlim();
  try {
   var serverTask = Task.Run(() => {
    using (var peer = server.AcceptTcpClient()) {
     peer.ReceiveTimeout = 4000;
     var s = peer.GetStream();
     string head = "";
     while (!head.EndsWith("\r\n\r\n") && head.Length < 256) head += (char)s.ReadByte();
     Send(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
     // Stall forever after reading client FIN.
     try { while (s.ReadByte() != -1) { } } catch { }
     serverDone.Wait(3000);
    }
   });
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }, 128, 300))
   using (var c = StartLocalClient(r)) {
    c.GetStream().WriteByte(7);
    c.Client.Shutdown(SocketShutdown.Send);
    var sw = Stopwatch.StartNew();
    Check(SpinWait.SpinUntil(() => r.active == 0 && r.ActiveConnections == 0, 2500), "half-close drain timeout reclaims stalled tunnel");
    Check(sw.ElapsedMilliseconds >= 200 && sw.ElapsedMilliseconds < 2500, "half-close drain timeout bounded (~300ms)");
    serverDone.Set();
    Check(serverTask.Wait(3000), "stalled half-close server released");
   }
  } finally {
   serverDone.Set();
   serverDone.Dispose();
   server.Stop();
  }
 }

 static void CheckUpstreamErrors() {
  int self = Process.GetCurrentProcess().Id;
  // 1) Refused upstream port
  var temp = new TcpListener(IPAddress.Loopback, 0);
  temp.Start();
  int deadPort = ((IPEndPoint)temp.LocalEndpoint).Port;
  temp.Stop();
  using (var r = new Relay(0, deadPort, id => id == self ? self : 0, t => { }))
  using (var c = StartLocalClient(r)) {
   Check(Ended(c), "upstream connect refused closes client promptly");
   Check(SpinWait.SpinUntil(() => r.failures >= 1 && r.ActiveConnections == 0, 2500), "refused upstream increments failures and frees slot");
  }

  // 2) HTTP 502 CONNECT response
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   var badServer = Task.Run(() => {
    using (var peer = server.AcceptTcpClient()) {
     var s = peer.GetStream();
     string head = "";
     while (!head.EndsWith("\r\n\r\n") && head.Length < 256) head += (char)s.ReadByte();
     Send(s, Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n"));
    }
   });
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }))
   using (var c = StartLocalClient(r)) {
    Check(Ended(c), "HTTP 502 CONNECT closes client promptly");
    Check(badServer.Wait(2500) && SpinWait.SpinUntil(() => r.failures >= 1 && r.ActiveConnections == 0, 2500), "HTTP 502 increments failures and frees slot");
   }
  } finally {
   server.Stop();
  }
 }

 static void CheckDisposeClosesConcurrentTunnels() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  var serverTasks = new List<Task>();
  try {
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { })) {
    var acceptTask = Task.Run(() => {
     for (int i = 0; i < 16; i++) {
      try { serverTasks.Add(EchoOne(server)); } catch { break; }
     }
    });
    var clients = new List<TcpClient>();
    try {
     for (int i = 0; i < 16; i++) {
      var c = StartLocalClient(r);
      Check(Echo(c, (byte)(40 + i)), "concurrent tunnel " + i + " alive");
      clients.Add(c);
     }
     var sw = Stopwatch.StartNew();
     r.Dispose();
     Check(sw.ElapsedMilliseconds < 2000 && r.active == 0 && r.ActiveConnections == 0, "Dispose closes 16 concurrent tunnels promptly");
     for (int i = 0; i < clients.Count; i++) {
      Check(Ended(clients[i]), "concurrent client " + i + " disconnected on Dispose");
     }
     acceptTask.Wait(1500);
    } finally {
     foreach (var c in clients) try { c.Dispose(); } catch { }
    }
   }
  } finally {
   server.Stop();
  }
 }

 static async Task ReadExactAsync(NetworkStream s, byte[] buf, int count) {
  int off = 0;
  while (off < count) {
   int n = await s.ReadAsync(buf, off, count - off).ConfigureAwait(false);
   if (n < 1) throw new IOException("unexpected EOF");
   off += n;
  }
 }

 static async Task StartAndEchoAsync(int relayPort, byte val) {
  using (var c = new TcpClient(AddressFamily.InterNetwork)) {
   c.NoDelay = true;
   await c.ConnectAsync(IPAddress.Loopback, relayPort).ConfigureAwait(false);
   var s = c.GetStream();
   var greet = new byte[] { 5, 1, 0 };
   await s.WriteAsync(greet, 0, greet.Length).ConfigureAwait(false);
   var gr = new byte[2];
   await ReadExactAsync(s, gr, 2).ConfigureAwait(false);
   if (gr[1] != 0) throw new IOException("greeting refused");
   var req = new byte[] { 5, 1, 0, 1, 102, 37, 57, 54, 1, 187 };
   await s.WriteAsync(req, 0, req.Length).ConfigureAwait(false);
   var rep = new byte[10];
   await ReadExactAsync(s, rep, 10).ConfigureAwait(false);
   if (rep[1] != 0) throw new IOException("local proxy refused");
   var payload = new byte[] { val };
   await s.WriteAsync(payload, 0, 1).ConfigureAwait(false);
   var echoed = new byte[1];
   await ReadExactAsync(s, echoed, 1).ConfigureAwait(false);
   if (echoed[0] != val) throw new Exception("burst echo mismatch " + val);
  }
 }

 static void CheckConcurrencyBurstAndSlotLimit() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start(128);
  try {
   // Slot limit test (maxConnections = 2)
   var holdTasks = new List<Task>();
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }, 2, 2000)) {
    holdTasks.Add(EchoOne(server));
    holdTasks.Add(EchoOne(server));
    using (var c1 = StartLocalClient(r))
    using (var c2 = StartLocalClient(r)) {
     Check(Echo(c1, 11) && Echo(c2, 12), "first two tunnels fill configured slot limit");
     using (var c3 = new TcpClient("127.0.0.1", r.port)) {
      c3.ReceiveTimeout = 2000;
      Check(Ended(c3), "third tunnel rejected when slot limit reached");
     }
     Check(SpinWait.SpinUntil(() => r.rejectedSlots >= 1, 1500), "slot limit increments rejectedSlots");
    }
   }
   Task.WaitAll(holdTasks.ToArray(), 3000);
  } finally {
   server.Stop();
  }

  // 48-tunnel concurrent burst test (fully async listener + async clients)
  var burstListener = new TcpListener(IPAddress.Loopback, 0);
  burstListener.Start(128);
  var burstCts = new CancellationTokenSource();
  try {
   var burstHandlers = new List<Task>();
   object listGate = new object();
   var burstServer = Task.Run(async () => {
    while (!burstCts.IsCancellationRequested) {
     TcpClient peer = null;
     try { peer = await burstListener.AcceptTcpClientAsync().ConfigureAwait(false); }
     catch { if (burstCts.IsCancellationRequested) break; continue; }
     var t = Task.Run(async () => {
      try {
       using (peer) {
        peer.NoDelay = true;
        var data = peer.GetStream();
        var head = new byte[256];
        int total = 0;
        bool done = false;
        while (!done && total < head.Length) {
         int n = await data.ReadAsync(head, total, head.Length - total, burstCts.Token).ConfigureAwait(false);
         if (n <= 0) return;
         total += n;
         for (int i = Math.Max(3, total - n); i < total; i++) {
          if (head[i - 3] == 13 && head[i - 2] == 10 && head[i - 1] == 13 && head[i] == 10) { done = true; break; }
         }
        }
        string headerStr = Encoding.ASCII.GetString(head, 0, total);
        if (!headerStr.StartsWith("CONNECT 102.37.57.54:443 ")) return;
        byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n");
        await data.WriteAsync(ok, 0, ok.Length, burstCts.Token).ConfigureAwait(false);
        var buf = new byte[128];
        int rlen;
        while ((rlen = await data.ReadAsync(buf, 0, buf.Length, burstCts.Token).ConfigureAwait(false)) > 0) {
         await data.WriteAsync(buf, 0, rlen, burstCts.Token).ConfigureAwait(false);
        }
       }
      } catch { }
     });
     lock (listGate) { burstHandlers.Add(t); }
    }
    Task[] snap;
    lock (listGate) { snap = burstHandlers.ToArray(); }
    await Task.WhenAll(snap).ConfigureAwait(false);
   });
   using (var r = new Relay(0, ((IPEndPoint)burstListener.LocalEndpoint).Port, id => id == self ? self : 0, t => { })) {
    var tasks = new Task[48];
    for (int i = 0; i < 48; i++) {
     tasks[i] = StartAndEchoAsync(r.port, (byte)(i + 1));
    }
    bool allDone = false;
    try { allDone = Task.WaitAll(tasks, 10000); } catch { }
    if (!allDone) {
     int completed = tasks.Count(t => t.Status == TaskStatus.RanToCompletion);
     int faulted = tasks.Count(t => t.IsFaulted);
     var firstErr = tasks.FirstOrDefault(t => t.IsFaulted);
     string errMsg = firstErr != null ? firstErr.Exception.GetBaseException().ToString() : "none";
     Console.WriteLine("BURST DIAG: completed=" + completed + " faulted=" + faulted + " activeConns=" + r.ActiveConnections + " failures=" + r.failures + " rejectedSlots=" + r.rejectedSlots + " rejectedSource=" + r.rejectedSource + " err=" + errMsg);
    }
    Check(allDone && tasks.All(t => t.Status == TaskStatus.RanToCompletion), "48 concurrent tunnels echo cleanly");
    Check(SpinWait.SpinUntil(() => r.ActiveConnections == 0 && r.active == 0, 3000), "burst leaves zero active connections");
   }
   burstCts.Cancel();
   burstListener.Stop();
   burstServer.Wait(3000);
  } finally {
   burstCts.Cancel();
   burstListener.Stop();
   burstCts.Dispose();
  }
 }

 static void CheckReleaseForPid() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start();
  try {
   var t1 = EchoOne(server);
   var t2 = EchoOne(server);
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }))
   using (var a = StartLocalClient(r))
   using (var b = StartLocalClient(r)) {
    Check(Echo(a, 51) && Echo(b, 52), "two channels live for ReleaseForPid");
    Check(r.ReleaseForPid(self + 99, "closed") == 0, "ReleaseForPid ignores non-matching PID");
    Check(r.ReleaseForPid(self, "closed") == 2 && Ended(a) && Ended(b), "ReleaseForPid closes all matching channels cleanly");
    Check(SpinWait.SpinUntil(() => r.ReadVoice(self).Count == 0 && r.ActiveConnections == 0, 2000), "ReleaseForPid clears voice status and slots");
   }
   Check(Task.WaitAll(new[] { t1, t2 }, 3000), "ReleaseForPid upstream peers released");
  } finally {
   server.Stop();
  }
 }

 static byte[] BuildClientHello(string sni) {
  byte[] nameBytes = Encoding.ASCII.GetBytes(sni);
  var sniExt = new List<byte>();
  sniExt.Add(0); sniExt.Add(0); // extension_type = server_name
  int listLen = 3 + nameBytes.Length;
  int extLen = 2 + listLen;
  sniExt.Add((byte)(extLen >> 8)); sniExt.Add((byte)(extLen & 255));
  sniExt.Add((byte)(listLen >> 8)); sniExt.Add((byte)(listLen & 255));
  sniExt.Add(0); // name_type = host_name
  sniExt.Add((byte)(nameBytes.Length >> 8)); sniExt.Add((byte)(nameBytes.Length & 255));
  sniExt.AddRange(nameBytes);

  var body = new List<byte>();
  body.Add(3); body.Add(3); // TLS 1.2
  body.AddRange(new byte[32]); // random
  body.Add(0); // session_id_len
  body.Add(0); body.Add(2); body.Add(0xC0); body.Add(0x2F); // cipher suites
  body.Add(1); body.Add(0); // compression methods
  body.Add((byte)(sniExt.Count >> 8)); body.Add((byte)(sniExt.Count & 255));
  body.AddRange(sniExt);

  var hs = new List<byte>();
  hs.Add(1); // ClientHello
  hs.Add((byte)((body.Count >> 16) & 255));
  hs.Add((byte)((body.Count >> 8) & 255));
  hs.Add((byte)(body.Count & 255));
  hs.AddRange(body);
  return hs.ToArray();
 }

 static void SendTlsRecord(Stream s, byte[] fragment) {
  var rec = new byte[5 + fragment.Length];
  rec[0] = 22; rec[1] = 3; rec[2] = 3;
  rec[3] = (byte)(fragment.Length >> 8);
  rec[4] = (byte)(fragment.Length & 255);
  Buffer.BlockCopy(fragment, 0, rec, 5, fragment.Length);
  s.Write(rec, 0, rec.Length);
 }

 static void CheckFragmentedTlsAndPolicy() {
  int self = Process.GetCurrentProcess().Id;
  var server = new TcpListener(IPAddress.Loopback, 0);
  server.Start(16);
  try {
   byte[] expectedReply = Encoding.ASCII.GetBytes("TLS_FRAG_OK");
   byte[] serverHello = new byte[] { 22, 3, 3, 0, 6, 2, 0, 0, 2, 0, 0 };
   byte[] expectedHello = BuildClientHello("chatgpt.com");
   int expectedWireLen = expectedHello.Length + 15; // 3 TLS records * 5-byte header
   var serverTask = Task.Run(() => {
    using (var peer = server.AcceptTcpClient()) {
     peer.ReceiveTimeout = 4000;
     var s = peer.GetStream();
     string head = "";
     while (!head.EndsWith("\r\n\r\n") && head.Length < 256) head += (char)s.ReadByte();
     if (!head.StartsWith("CONNECT chatgpt.com:443 ")) throw new IOException("expected chatgpt.com CONNECT");
     Send(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
     // Consume exact length of the 3 TLS ClientHello records, then reply with ServerHello.
     Read(s, expectedWireLen);
     Send(s, serverHello);
     // Wait for client half-close FIN after TLS handshake before returning delayed payload.
     if (s.ReadByte() != -1) throw new IOException("expected FIN after ClientHello");
     Thread.Sleep(120);
     Send(s, expectedReply);
     peer.Client.Shutdown(SocketShutdown.Send);
    }
   });

   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => id == self ? self : 0, t => { }, 64, 3000)) {
    // 1) Valid ClientHello split across 3 separate TLS records + post-ServerHello client half-close
    using (var c = new TcpClient("127.0.0.1", r.port)) {
     c.ReceiveTimeout = 4000;
     var cs = c.GetStream();
     Send(cs, new byte[] { 5, 1, 0 }); Read(cs, 2);
     Send(cs, new byte[] { 5, 1, 0, 1, 192, 0, 2, 9, 1, 187 });
     Check(Read(cs, 10)[1] == 0, "SOCKS accepted placeholder IP for SNI routing");
     int part1 = 10, part2 = 30;
     SendTlsRecord(cs, expectedHello.Take(part1).ToArray());
     SendTlsRecord(cs, expectedHello.Skip(part1).Take(part2 - part1).ToArray());
     SendTlsRecord(cs, expectedHello.Skip(part2).ToArray());
     byte[] gotHello = Read(cs, serverHello.Length);
     c.Client.Shutdown(SocketShutdown.Send);
     byte[] gotPayload = Read(cs, expectedReply.Length);
     Check(gotHello.SequenceEqual(serverHello) && gotPayload.SequenceEqual(expectedReply), "fragmented 3-record TLS ClientHello routed and delayed reply delivered");
     Check(serverTask.Wait(3000), "fragmented TLS mock server finished");
     Check(SpinWait.SpinUntil(() => r.replied == 1 && r.primary == 1 && r.ActiveConnections == 0, 2000), "fragmented TLS counted as primary and drained cleanly");
    }

    // 2) Disallowed SNI rejected by policy
    using (var c = new TcpClient("127.0.0.1", r.port)) {
     c.ReceiveTimeout = 3000;
     var cs = c.GetStream();
     Send(cs, new byte[] { 5, 1, 0 }); Read(cs, 2);
     Send(cs, new byte[] { 5, 1, 0, 1, 192, 0, 2, 9, 1, 187 });
     Read(cs, 10);
     SendTlsRecord(cs, BuildClientHello("evil.example.com"));
     Check(Ended(c), "disallowed SNI closed promptly");
     Check(SpinWait.SpinUntil(() => r.rejectedPolicy >= 1 && r.failures >= 1 && r.ActiveConnections == 0, 2000), "disallowed SNI increments rejectedPolicy and frees slot");
    }
   }

   // 3) Unauthorized source PID rejected cleanly
   using (var r = new Relay(0, ((IPEndPoint)server.LocalEndpoint).Port, id => 0, t => { }))
   using (var c = new TcpClient("127.0.0.1", r.port)) {
    c.ReceiveTimeout = 3000;
    Check(Ended(c), "unauthorized source PID closed promptly");
    Check(SpinWait.SpinUntil(() => r.rejectedSource >= 1 && r.ActiveConnections == 0, 2000), "unauthorized source increments rejectedSource and frees slot");
   }
  } finally {
   server.Stop();
  }
 }

 static int Main(string[] args) {
  try {
   Try("102.37.57.54");
   Try("104.211.223.134");
   CheckVoiceReset();
   CheckWhileQuitting();
   CheckAbandonedVoice();
   CheckHalfClosePreserved();
   CheckHalfCloseDrainTimeout();
   CheckUpstreamErrors();
   CheckDisposeClosesConcurrentTunnels();
   CheckConcurrencyBurstAndSlotLimit();
   CheckReleaseForPid();
   CheckFragmentedTlsAndPolicy();
   if (args.Contains("--live-https")) return Relay.Probe(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
   return 0;
  } catch (Exception e) {
   Console.WriteLine("FAIL " + e.GetBaseException().Message);
   Console.WriteLine(e.ToString());
   return 2;
  }
 }
}
