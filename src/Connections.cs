using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SkyLaunch{
 internal sealed class Connections{
  int tracked,blockedSamples;
  internal bool Through,Remote,Waiting;
  internal string Text="暂无会话",Label="尚未启动";
  internal void Clear(int pid){
   tracked=pid;blockedSamples=0;Through=Remote=Waiting=false;
   Text=pid==0?"暂无会话":"尚未观察到连接";Label=pid==0?"尚未启动":"等待连接";
  }
  internal void Observe(int pid,int port,IEnumerable<Sockets.Row> rows){
   if(pid!=tracked||pid<=0)Clear(pid);
   if(pid<=0)return;
   bool pending=false;
   foreach(var row in rows){
    if(row.pid!=pid)continue;
    if(row.loop&&row.dest==port&&port>0&&row.state==5)Through=true;
    if(row.loop||row.dest!=443)continue;
    if(row.state==3)pending=true;
    if(row.state==5)Remote=true;
   }
   if(pending)blockedSamples++;else if(!Waiting)blockedSamples=0;
   Waiting=blockedSamples>=3&&!Remote;
   Label=Through&&Remote?"混合连接":Through?"已连接到代理":Remote?"外部连接已建立":Waiting?"连接等待中":"等待连接";
   Text=Through&&Remote?"已连接本机代理及外部 443":Through?"已连接 Clash  ·  "+port:Remote?"曾建立外部 TCP 443 连接":Waiting?"外部 TCP 443 仍在等待":pending?"正在连接外部 TCP 443":"尚未观察到连接";
  }
  internal void Sample(int pid,int port){
   if(pid<=0){Clear(0);return;}
   try{Observe(pid,port,Sockets.Read().Concat(Sockets.Read(true)));}
   catch{Clear(pid);Label="待核对";Text="暂时无法读取连接状态";}
  }
 }
}
