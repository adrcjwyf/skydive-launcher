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
 internal sealed class Relay:IDisposable{
  readonly TcpListener listener;
  readonly Func<int,bool> IsAllowed;
  readonly Action<string> Log;
  readonly SemaphoreSlim slots=new SemaphoreSlim(40,40);
  readonly object gate=new object();
  readonly List<TcpClient> clients=new List<TcpClient>();
  internal readonly int port,upstream;
  internal int replied,primary,failures,active,voiceAttempts,voiceReplies;
  // Exact IPv4 addresses from OpenAI's public chatgpt-voice.json. No DNS or address ranges are added to Windows.
  static readonly HashSet<string> voice=LoadVoice();
  static HashSet<string> LoadVoice(){
   var allowed=new HashSet<string>(StringComparer.Ordinal);
   using(var file=System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("VoiceRanges.txt"))
   using(var reader=new StreamReader(file)){
    string line;
    while((line=reader.ReadLine())!=null){
     var parts=line.Trim().Split('/');IPAddress ip;
     if(parts.Length!=2||parts[1]!="32"||!IPAddress.TryParse(parts[0],out ip)||ip.AddressFamily!=AddressFamily.InterNetwork||IPAddress.IsLoopback(ip))throw new InvalidDataException();
     allowed.Add(ip.ToString());
    }
   }
   return allowed;
  }
  internal static bool VoiceAddress(string ip){return voice.Contains(ip);}
  internal volatile bool closed;
  internal Relay(int bind,int dest,Func<int,bool> allow,Action<string> logger) {
   IsAllowed=allow;Log=logger;upstream=dest;
   listener=new TcpListener(IPAddress.Loopback,bind);listener.ExclusiveAddressUse=true;
   listener.Start(32);port=((IPEndPoint)listener.LocalEndpoint).Port;
   Task.Run((Func<Task>)Accept);
  }
  async Task Accept(){
   while(!closed){
    try{
     var c=await listener.AcceptTcpClientAsync().ConfigureAwait(false);
     if(!slots.Wait(0)){c.Close();continue;}
     lock(gate){if(closed){c.Close();slots.Release();return;}clients.Add(c);}
     ThreadPool.QueueUserWorkItem(_=>Handle(c));
    }catch{if(!closed)Thread.Sleep(150);}
   }
  }
  static void Ensure(bool success){if(!success)throw new InvalidDataException();}
  static byte[] Read(Stream s,int n) {
   Ensure(n>0&&n<=18432);
   var b=new byte[n];int k=0;
   while(k<n){int cnt=s.Read(b,k,n-k);if(cnt==0)throw new EndOfStreamException();k+=cnt;}
   return b;
  }
  static int U16(byte[] b,int p){Ensure(p>=0&&p+1<b.Length);return 256*b[p]+b[p+1];}
  internal static bool Eligible(string host){
   if(String.IsNullOrEmpty(host)||host.Length>253||host.Contains("..")||host.StartsWith(".")||
      !host.All(c=>(c>='a'&&c<='z')||(c>='0'&&c<='9')||c=='-'||c=='.'))return false;
   foreach(var domain in new[]{"chatgpt.com","openai.com","oaiusercontent.com","oaistatic.com","oai.live","oaistatsig.com"}){
    if(host==domain||host.EndsWith("."+domain,StringComparison.Ordinal))return true;
   }
   return false;
  }
  // Read only the public server name in the initial TLS handshake. Keep the TLS stream intact.
  internal static string Host(byte[] b){
   Ensure(b.Length>42&&b[0]==1);
   int i=38;
   i+=1+b[i];i+=2+U16(b,i);Ensure(i<b.Length);i+=1+b[i];
   int end=i+2+U16(b,i);Ensure(end<=b.Length);i+=2;
   while(i+4<=end){
    int kind=U16(b,i),len=U16(b,i+2);i+=4;Ensure(i+len<=end);
    if(kind==0){
     Ensure(len>5&&b[i+2]==0);
     int n=U16(b,i+3);Ensure(n>0&&n<=253&&n+5<=len);
     string name=Encoding.ASCII.GetString(b,i+5,n).ToLowerInvariant();
     Ensure(Eligible(name));return name;
    }
    i+=len;
   }
   throw new InvalidDataException();
  }
  static void Write(Stream s,byte[] b){s.Write(b,0,b.Length);}
  // A ClientHello can be split between TLS records. Forward each byte unchanged.
  internal static string ReadHello(Stream input,out byte[] wire){
   using(var raw=new MemoryStream())using(var hello=new MemoryStream()){
    for(int n=0;n<16;n++){
     var h=Read(input,5);Ensure(h[0]==22&&h[1]==3);
     var fragment=Read(input,U16(h,3));Write(raw,h);Write(raw,fragment);Write(hello,fragment);
     Ensure(hello.Length<=81920);
     if(hello.Length<4)continue;
     var body=hello.GetBuffer();Ensure(body[0]==1);
     int size=4+65536*body[1]+U16(body,2);Ensure(size>=43&&size<=65540);
     if(hello.Length<size)continue;
     wire=raw.ToArray();hello.SetLength(size);
     return Host(hello.ToArray());
    }
    throw new InvalidDataException();
   }
  }
  static string Handshake(Stream s){
   var h=Read(s,2);Ensure(h[0]==5&&h[1]>0&&Read(s,h[1]).Contains((byte)0));
   Write(s,new byte[]{5,0});var cmd=Read(s,4);Ensure(cmd[0]==5&&cmd[1]==1&&cmd[2]==0);
   string destination;
   if(cmd[3]==1)destination=new IPAddress(Read(s,4)).ToString();
   else if(cmd[3]==3)destination=Encoding.ASCII.GetString(Read(s,s.ReadByte()));
   else if(cmd[3]==4){
    var addr=new IPAddress(Read(s,16));
    destination=addr.IsIPv4MappedToIPv6?addr.MapToIPv4().ToString():addr.ToString();
   }
   else throw new InvalidDataException();
   Ensure(U16(Read(s,2),0)==443);Write(s,new byte[]{5,0,0,1,127,0,0,1,0,0});
   return destination;
  }
  static void Connect(Stream s,string host){
   Write(s,Encoding.ASCII.GetBytes("CONNECT "+host+":443 HTTP/1.1\r\nHost: "+host+":443\r\n\r\n"));
   var reply=new byte[8192];int n=0;
   while(n<reply.Length){
    int v=s.ReadByte();if(v<0)break;reply[n++]=(byte)v;
    if(n>=4&&reply[n-4]==13&&reply[n-3]==10&&reply[n-2]==13&&reply[n-1]==10){
     string first=Encoding.ASCII.GetString(reply,0,n).Split('\r')[0];
     Ensure(first.StartsWith("HTTP/1.",StringComparison.Ordinal)&&first.Split(' ').ElementAtOrDefault(1)=="200");return;
    }
   }
   throw new IOException("CONNECT refused");
  }
  static async Task Pump(Stream a,Stream b){
   try{await a.CopyToAsync(b,32768).ConfigureAwait(false);}catch{}
  }
  async Task VoiceReturn(Stream upstreamStream,Stream downstreamStream){
   byte[] b=new byte[8192];
   int n=await upstreamStream.ReadAsync(b,0,b.Length).ConfigureAwait(false);
   if(n==0)return;
   await downstreamStream.WriteAsync(b,0,n).ConfigureAwait(false);
   Interlocked.Increment(ref voiceReplies);Log("voice TCP server data returned");
   await Pump(upstreamStream,downstreamStream).ConfigureAwait(false);
  }
  async void Handle(TcpClient c){
   bool counted=false,approved=false,media=false;string stage="source";
   try{
    using(c)using(var remote=new TcpClient(AddressFamily.InterNetwork)){
     int source=((IPEndPoint)c.Client.RemoteEndPoint).Port;
     int id=Sockets.Client(source,port);
     if(id==0||!IsAllowed(id))return;
     approved=true;
     c.NoDelay=true;c.SendTimeout=6500;c.ReceiveTimeout=6500;
     var stream=c.GetStream();stage="SOCKS";string destination=Handshake(stream);
     byte[] hello=null;string host;
     media=VoiceAddress(destination);
     if(media){
      host=destination;Interlocked.Increment(ref voiceAttempts);
      Log("voice endpoint matched official list");
     }else{
      stage="TLS name";host=ReadHello(stream,out hello);
     }
     if(closed) return;
     stage="upstream port";
     var conn=remote.ConnectAsync(IPAddress.Loopback,upstream);
     if(await Task.WhenAny(conn,Task.Delay(5200)).ConfigureAwait(false)!=conn)throw new TimeoutException();
     await conn.ConfigureAwait(false);remote.NoDelay=true;remote.ReceiveTimeout=7200;remote.SendTimeout=7200;
     var link=remote.GetStream();
     stage="CONNECT";Connect(link,host);
     if(media){
      stage="voice";counted=true;Interlocked.Increment(ref active);
      Log("voice TCP tunnel via local Clash");
      var returned=VoiceReturn(link,stream);
      var done=await Task.WhenAny(Pump(stream,link),returned).ConfigureAwait(false);
      await done.ConfigureAwait(false);
      return;
     }
     stage="TLS reply";Write(link,hello);
     byte[] first=Read(link,5);Write(stream,first);
     bool handshake=first[0]==22&&first[1]==3&&U16(first,3)>=4;
     if(handshake){
      byte[] start=Read(link,4);Write(stream,start);
      handshake=start[0]==2;
     }
     if(handshake){
      counted=true; Interlocked.Increment(ref active);Interlocked.Increment(ref replied);
      bool primaryHost=host=="chatgpt.com"||host=="api.openai.com";
      if(primaryHost)Interlocked.Increment(ref primary);
      Log("TLS server reply via "+upstream+" endpoint="+(primaryHost?host:"other approved host"));
     }else {Interlocked.Increment(ref failures);Log("Unexpected upstream response");}
     await Task.WhenAny(Pump(stream,link),Pump(link,stream)).ConfigureAwait(false);
    }
   }catch(Exception ex){if(!closed&&approved&&!counted){Interlocked.Increment(ref failures);Log("relay "+stage+" "+ex.GetType().Name);}}
   finally{
    if(counted)Interlocked.Decrement(ref active);
    lock(gate){clients.Remove(c);}slots.Release();
   }
  }
  public void Dispose(){
   closed=true;listener.Stop();lock(gate){foreach(var c in clients)try{c.Close();}catch{}}
  }
  internal static int Probe(StreamWriter output){
   var self=Process.GetCurrentProcess().Id;
   using(var t=new Relay(0,Support.Target(),i=>i==self,s=>output.WriteLine("Test: "+s)))
   using(var c=new TcpClient(AddressFamily.InterNetwork)){
    c.ReceiveTimeout=9000;c.SendTimeout=8000;
    c.Connect(IPAddress.Loopback,t.port);
    var s=c.GetStream();
    Write(s,new byte[]{5,1,0});Ensure(Read(s,2)[1]==0);
    // Reserved documentation address ensures the relay routes by name, never by local DNS.
    Write(s,new byte[]{5,1,0,1,192,0,2,9,1,187});Ensure(Read(s,10)[1]==0);
    using(var ssl=new System.Net.Security.SslStream(s,false)){
     ssl.AuthenticateAsClient("chatgpt.com",null,System.Security.Authentication.SslProtocols.Tls12,false);
     Write(ssl,Encoding.ASCII.GetBytes("HEAD / HTTP/1.1\r\nHost: chatgpt.com\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) SkydiveLink/2.1\r\nConnection: close\r\n\r\n"));
     string res=new StreamReader(ssl).ReadLine();
     output.WriteLine("TLS verified="+ssl.IsAuthenticated+" "+res+" (control only)");
     return ssl.IsAuthenticated&&res!=null&&res.Contains(" 200 ")&&t.primary==1?0:2;
    }
   }
  }
 }
}
