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
namespace SkyLaunch{
 internal static class Sockets{
  [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table,ref int len,bool sort,int af,int kind,uint reserved);
  internal struct Row{internal int pid,port,dest,state;internal bool loop,v6;}
  static int Port(int x){return (x&255)*256+((x>>8)&255);}
  internal static List<Row> Read(bool ipv6=false){
   var list=new List<Row>();int size=0;
   int family=ipv6?23:2,bytes=ipv6?56:24;
   GetExtendedTcpTable(IntPtr.Zero,ref size,false,family,5,0);
   if(size<4||size>64000000)return list;
   size+=8192;IntPtr p=Marshal.AllocHGlobal(size);
   try{
    if(GetExtendedTcpTable(p,ref size,false,family,5,0)!=0)return list;
    int n=Marshal.ReadInt32(p);
    for(int i=0;i<n&&4+(i+1)*bytes<=size;i++){
     int off=4+i*bytes;
     if(ipv6){
      var addr=new byte[16];Marshal.Copy(IntPtr.Add(p,off+24),addr,0,16);
      var ip=new IPAddress(addr);
      list.Add(new Row{v6=true,state=Marshal.ReadInt32(p,off+48),port=Port(Marshal.ReadInt32(p,off+20)),loop=IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6?ip.MapToIPv4():ip),dest=Port(Marshal.ReadInt32(p,off+44)),pid=Marshal.ReadInt32(p,off+52)});
      continue;
     }
     list.Add(new Row{state=Marshal.ReadInt32(p,off),port=Port(Marshal.ReadInt32(p,off+8)),loop=Marshal.ReadByte(p,off+12)==127,dest=Port(Marshal.ReadInt32(p,off+16)),pid=Marshal.ReadInt32(p,off+20)});
    }
   }finally{Marshal.FreeHGlobal(p);}
   return list;
  }
  internal static int Client(int src,int dst){return Read().Where(x=>x.port==src&&x.dest==dst&&x.loop&&x.state==5).Select(x=>x.pid).FirstOrDefault();}
  internal static Row External(int pid){
   var row=Read().FirstOrDefault(x=>x.pid==pid&&!x.loop&&x.dest==443&&(x.state==3||x.state==5));
   return row.pid!=0?row:Read(true).FirstOrDefault(x=>x.pid==pid&&!x.loop&&x.dest==443&&(x.state==3||x.state==5));
  }
 }
 internal static class Support {
  [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr OpenProcess(uint access,bool inherit,int pid);
  [DllImport("kernel32.dll",SetLastError=true)]static extern bool CloseHandle(IntPtr obj);
  [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]static extern bool QueryFullProcessImageName(IntPtr handle,int flags,StringBuilder sb,ref int size);
  internal static string Image(int pid){
   var h=OpenProcess(4096,false,pid);if(h==IntPtr.Zero)return "";
   try{int size=3072;var sb=new StringBuilder(size);return QueryFullProcessImageName(h,0,sb,ref size)?sb.ToString():"";}
   finally{CloseHandle(h);}
  }
  internal static bool OtherRoute(string name){
   return Process.GetProcessesByName(name).Any(x=>x.SessionId==Bridge.Session);
  }
  internal static int Target(){
   if(!Object.Equals(Registry.GetValue(Bridge.Settings,"ProxyEnable",0),1))throw new IOException("系统代理未开启。请先检查 Clash。");
   string value=Registry.GetValue(Bridge.Settings,"ProxyServer","") as string;
   if(value==null)throw new IOException("无法读取本机代理。");
   foreach(var item in value.Split(';')){
    var part=item.Trim();
    if(part.StartsWith("https=",StringComparison.OrdinalIgnoreCase))part=part.Substring(6);
    if(part.Contains("="))continue;
    Uri u;
    if(!Uri.TryCreate(part.Contains("://")?part:"http://"+part,UriKind.Absolute,out u)||u.Scheme!="http"||!(u.Host=="localhost"||u.Host=="127.0.0.1")||u.Port<1||u.UserInfo!="")continue;
    if(u.Port==Route.Port || u.Port==34010 || u.Port==34011)throw new IOException("上游与转发端口冲突。");
    var socket=Sockets.Read().FirstOrDefault(x=>x.state==2&&x.port==u.Port);
    if(socket.pid==0||!String.Equals(Process.GetProcessById(socket.pid).ProcessName,"verge-mihomo",StringComparison.OrdinalIgnoreCase))throw new IOException("未检测到 Clash Verge 本机监听。");
    return u.Port;
   }
   throw new IOException("仅支持本机 HTTP 或混合代理端口。");
  }
 }
}
