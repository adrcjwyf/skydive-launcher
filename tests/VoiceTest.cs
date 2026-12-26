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
   using(var r=new Relay(0,((IPEndPoint)server.LocalEndpoint).Port,p=>p==self,t=>{}))
   using(var client=new TcpClient("127.0.0.1",r.port)){
    client.ReceiveTimeout=4500;var stream=client.GetStream();
    Send(stream,new byte[]{5,1,0});Check(Read(stream,2)[1]==0,"local channel");
    Send(stream,new byte[]{5,1,0,1}.Concat(IPAddress.Parse(ip).GetAddressBytes()).Concat(new byte[]{1,187}).ToArray());
    Check(Read(stream,10)[1]==0,"accepted destination");
    Send(stream,request);Check(Read(stream,response.Length).SequenceEqual(response),"server reply delivered");
    Check(answer.Wait(2500)&&r.primary==0&&r.voiceReplies==1&&r.voiceAttempts==1&&r.failures==0,"voice counted separately");
   }
  }finally{server.Stop();}
 }
 static int Main(string[] args){
  try{
   Try("102.37.57.54");Try("104.211.223.134");
   if(args.Contains("--live-https"))return Relay.Probe(new StreamWriter(Console.OpenStandardOutput()){AutoFlush=true});
   return 0;
  }catch(Exception e){Console.WriteLine("FAIL "+e.GetBaseException().Message);return 2;}
 }
}
