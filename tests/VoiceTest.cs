using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Text;
using SkyLaunch;
class VoiceTest{
 static void Check(bool x,string name){if(!x)throw new Exception(name);Console.WriteLine("OK "+name);}
 static byte[] Read(NetworkStream s,int n){
  var b=new byte[n];int p=0;while(p<n){var got=s.Read(b,p,n-p);if(got<1)throw new IOException();p+=got;}
  return b;
 }
 static void Send(Stream s,byte[] b){s.Write(b,0,b.Length);}
 static void Try(string ip){
  var server=new TcpListener(IPAddress.Loopback,0);server.Start();
  var request=new byte[]{0,11,67,100,0,65,88,9,11,3,27,15,241};var response=new byte[]{2,3,4,5,6,7};
  var answer=Task.Run(()=>{
   using(var c=server.AcceptTcpClient()){
    c.ReceiveTimeout=4000;var stream=c.GetStream();string header="";
    while(header.Length<250&&!header.EndsWith("\r\n\r\n"))header+=(char)stream.ReadByte();
    Check(header.StartsWith("CONNECT "+ip+":443 HTTP/1.1\r\n"),"voice destination preserved "+ip);
    Send(stream,Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));
    Check(Read(stream,request.Length).SequenceEqual(request),"non-HTTP bytes unchanged");
    Send(stream,response);Thread.Sleep(75);
   }
  });
  int self=Process.GetCurrentProcess().Id;
  try{
   using(var r=new Relay(0,((IPEndPoint)server.LocalEndpoint).Port,p=>p==self?self:0,t=>{}))
   using(var client=new TcpClient("127.0.0.1",r.port)){
    client.ReceiveTimeout=4500;var stream=client.GetStream();
    Send(stream,new byte[]{5,1,0});Check(Read(stream,2)[1]==0,"local channel");
    Send(stream,new byte[]{5,1,0,1}.Concat(IPAddress.Parse(ip).GetAddressBytes()).Concat(new byte[]{1,187}).ToArray());
    Check(Read(stream,10)[1]==0,"accepted destination");
    Send(stream,request);Check(Read(stream,response.Length).SequenceEqual(response),"server reply delivered");
    Check(answer.Wait(2500)&&r.primary==0&&r.voiceReplies==1&&r.voiceAttempts==1&&r.failures==0,"voice counted separately");
    Check(SpinWait.SpinUntil(()=>r.active==0,2000),"completed stream leaves the relay");
    Check(r.ReadVoice(self).seconds<0&&r.ReadVoice(self).Count==0,"a closed stream must not appear as a live voice reply");
   }
  }finally{server.Stop();}
 }
 static Task EchoOne(TcpListener server){
  return Task.Run(async ()=>{
   using(var peer=await server.AcceptTcpClientAsync()){
    peer.ReceiveTimeout=6000;
    var data=peer.GetStream();string head="";
    while(!head.EndsWith("\r\n\r\n")&&head.Length<256){
     int value=data.ReadByte();if(value<0)throw new EndOfStreamException();head+=(char)value;
    }
    if(!head.StartsWith("CONNECT 102.37.57.54:443 "))throw new IOException("unexpected destination");
    Send(data,Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"));
    var buf=new byte[128];int n;
    try{while((n=await data.ReadAsync(buf,0,buf.Length))>0){
     // Ignore the first test byte even if the next write arrived with it.
     int start=buf[0]==99?1:0;
     if(n>start)await data.WriteAsync(buf,start,n-start);
    }}
    catch(IOException){}
   }
  });
 }
 static TcpClient StartLocalClient(Relay r){
  var c=new TcpClient("127.0.0.1",r.port);c.ReceiveTimeout=5000;
  var stream=c.GetStream();Send(stream,new byte[]{5,1,0});Read(stream,2);
  Send(stream,new byte[]{5,1,0,1,102,37,57,54,1,187});
  if(Read(stream,10)[1]!=0)throw new IOException("local proxy refused");
  return c;
 }
 static bool Echo(TcpClient c,byte value){
  var s=c.GetStream();s.WriteByte(value);return s.ReadByte()==value;
 }
 static void CheckVoiceReset(){
  int self=Process.GetCurrentProcess().Id;
  var server=new TcpListener(IPAddress.Loopback,0);server.Start();
  try{
   var one=EchoOne(server);var two=EchoOne(server);var three=EchoOne(server);
   using(var r=new Relay(0,((IPEndPoint)server.LocalEndpoint).Port,id=>id==self?self:0,t=>{}))
   using(var a=StartLocalClient(r)){
    Check(SpinWait.SpinUntil(()=>r.ReadVoice(self).Count==1,2200)&&r.ReadVoice(self).seconds<0,"open voice tunnel without a reply is still waiting");
    Check(r.ReadVoice(self).sentSeconds<0,"SOCKS handshake is not counted as sent voice data");
    a.GetStream().WriteByte(99);
    Check(SpinWait.SpinUntil(()=>r.ReadVoice(self).sentSeconds>=0,1800)&&r.ReadVoice(self).seconds<0,"outgoing voice data alone is not a reply");
    Check(Echo(a,33)&&SpinWait.SpinUntil(()=>r.ReadVoice(self).seconds>=0,1200),"live voice return tracked");
    using(var b=StartLocalClient(r)){
     Check(Echo(b,31)&&r.ReadVoice(self).Count==2,"pair of simultaneous voice tunnels established");
     var requested=r.ReadVoice(self);
     Check(r.ReadVoice(self+1).Count==0&&r.DisconnectVoice(requested,self+1)==0&&Echo(a,34),"wrong session cannot close a voice tunnel");
     using(var newer=StartLocalClient(r)){
      Check(Echo(newer,35)&&r.ReadVoice(self).Count==3,"third voice tunnel connected during confirmation");
      Check(r.DisconnectVoice(requested,self)==2,"disconnect only the pair of confirmed voice tunnels");
      Check(Ended(a)&&Ended(b)&&r.DisconnectVoice(requested,self)==0,"both old voice channels released exactly once");
      Check(Echo(newer,36)&&r.ReadVoice(self).Count==1,"newer voice connection retained");
     }
    }
    Check(SpinWait.SpinUntil(()=>r.ReadVoice(self).Count==0,2400),"the last disconnect clears live timing data");
    Check(r.ReadVoice(self).sentSeconds<0&&r.ReadVoice(self).seconds<0,"old traffic cannot carry into a new session");
   }
   Check(Task.WaitAll(new[]{one,two,three},4500),"all loopback channels released");
  }finally{server.Stop();}
 }
 static bool Ended(TcpClient c){
  try{return c.GetStream().ReadByte()==-1;}
  catch(IOException e){return !(e.InnerException is SocketException)||((SocketException)e.InnerException).SocketErrorCode!=SocketError.TimedOut;}
 }
 static void CheckAbandonedVoice(){
  int self=Process.GetCurrentProcess().Id;
  var server=new TcpListener(IPAddress.Loopback,0);server.Start();
  try{
   var one=EchoOne(server);var two=EchoOne(server);
   using(var r=new Relay(0,((IPEndPoint)server.LocalEndpoint).Port,id=>id==self?self:0,t=>{}))
   using(var a=StartLocalClient(r)){
    Check(Echo(a,20),"first voice channel responds before process exit");
    var selected=r.ReadVoice(self);
    var previous=new Bridge.Snapshot();previous.RecordSky(self,true,true,259,101);
    var closed=new Bridge.Snapshot();closed.RecordSky(self,true,true,1,101);
    var changed=new Bridge.Snapshot();changed.RecordSky(self,true,true,1,202);
    var unknown=new Bridge.Snapshot{Known=false};
    var old=new ExitWatch(previous,self);
    Check(!old.Matches(previous)&&!old.Matches(unknown)&&!old.Matches(changed),"never clean a live, uncertain or recycled voice owner");
    Check(r.ReleaseExited(selected,old,previous)==0&&r.ReleaseExited(selected,old,changed)==0&&Echo(a,21),"invalid exit cannot interrupt live voice");
    using(var b=StartLocalClient(r)){
     Check(Echo(b,22),"new voice channel can arrive after exit snapshot");
     Check(r.ReleaseExited(selected,old,closed)==1&&Ended(a),"verified exit closes its obsolete relay channel");
     Check(r.ReleaseExited(selected,old,closed)==0&&Echo(b,23),"exit cleanup is idempotent and preserves later connections");
    }
    var owners=new RecordingOwners{complete=true};
    owners.Note(self+1,1,true);
    Check(!old.Warn(closed,owners),"another microphone user cannot trigger a stale warning");
    owners.Note(self,1,true);
    Check(old.Warn(closed,owners)&&!old.Warn(changed,owners),"only confirmed leftover input gets a tray warning");
   }
   Check(Task.WaitAll(new[]{one,two},4500),"release fake sessions after exit checks");
  }finally{server.Stop();}
 }
 static void CheckWhileQuitting(){
  int self=Process.GetCurrentProcess().Id;
  int summaries=0;
  var server=new TcpListener(IPAddress.Loopback,0);server.Start();
  try{
   var echo=EchoOne(server);
   using(var r=new Relay(0,((IPEndPoint)server.LocalEndpoint).Port,id=>id==self?self:0,t=>{
    if(t.StartsWith("voice TCP at route shutdown count=1 last send/receive seconds="))Interlocked.Increment(ref summaries);
   }))
   using(var a=StartLocalClient(r)){
    Check(Echo(a,37),"voice still connected before route shutdown");
    var requested=r.ReadVoice(self);
    r.Dispose();
    Check(Ended(a)&&r.ReadVoice(self).Count==0&&r.DisconnectVoice(requested,self)==0,"shutdown invalidates all pending voice confirmations");
    Check(echo.Wait(2200),"shutdown releases the other end of a busy tunnel");
   }
   Check(summaries==1,"record only one age summary if the launcher quits during voice");
  }finally{server.Stop();}
 }
 static int Main(string[] args){
  try{
   Try("102.37.57.54");Try("104.211.223.134");
   CheckVoiceReset();
   CheckWhileQuitting();
   CheckAbandonedVoice();
   if(args.Contains("--live-https"))return Relay.Probe(new StreamWriter(Console.OpenStandardOutput()){AutoFlush=true});
   return 0;
  }catch(Exception e){Console.WriteLine("FAIL "+e.GetBaseException().Message);return 2;}
 }
}
