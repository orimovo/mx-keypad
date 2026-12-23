using System;
using System.IO;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using Loupedeck;
namespace Loupedeck.MXAgentsPlugin;

internal record Build(long Id,int Attempt,int Number,string Status,string Branch){
    public static Build Parse(string line){
        var f=line.TrimEnd('\n','\r').Split('\t');
        return f.Length==5 && long.TryParse(f[0],out var id) && id>0 && int.TryParse(f[1],out int n) && n>0 &&
            int.TryParse(f[2],out int number) && number>0 ?new Build(id,n,number,f[3],f[4]):null;
    }
    public bool Active=>Status is "queued" or "in_progress" or "pending" or "requested" or "waiting";
}
internal class Confirmation {
    long until;
    Build choice;
    internal void Clear(){choice=null;until=0;}
    internal bool Armed(Build run,long now)=>run!=null && run==choice && now<until;
    internal bool Press(Build run,Build latest,long now){
        if(run==null || run!=latest || !run.Active){Clear();return false;}
        if(Armed(run,now)){Clear();return true;}
        choice=run;until=now+5000;return false;
    }
}
public abstract class RunFolder:PluginDynamicFolder {
    readonly object gate=new();
    readonly Workflow workflow;
    readonly string key;
    readonly int slot;
    Build latest,shown;
    bool active,busy,cancelDown,loaded;
    int generation;
    string note="";
    Timer monitor,expiry;
    readonly Confirmation confirm=new();
    static long Now=>Environment.TickCount64;
    static readonly string root=Path.Combine(Local.Root,"ci");
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,byte[]> png=new();
    static byte[] Art(string name)=>png.GetOrAdd(name,k=>File.ReadAllBytes(Path.Combine(root,k+".png")));
    protected RunFolder(int index){
        slot=index;workflow=Workflow.All[index];key=workflow==null?"":workflow.Repo+"/"+workflow.File;
        DisplayName=$"CI {index+1}"+(workflow==null?"":" · "+workflow.Title);GroupName="GitHub Actions";
    }
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _)=>PluginDynamicFolderNavigation.ButtonArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _)=>Enumerable.Range(0,8).Select(i=>CreateCommandName(i.ToString()));
    public override bool Load(){
        if(workflow==null)return true;
        lock(gate){monitor?.Dispose();monitor=new Timer(_=>Refresh(),null,500+slot*900,90000);}
        return true;
    }
    public override bool Unload(){lock(gate){monitor?.Dispose();monitor=null;}return Deactivate();}
    public override bool Activate(){
        lock(gate){generation++;active=true;busy=false;shown=latest;cancelDown=false;confirm.Clear();note="";}
        Redraw();Refresh();return true;
    }
    public override bool Deactivate(){
        lock(gate){active=false;generation++;busy=false;confirm.Clear();expiry?.Dispose();expiry=null;}
        return true;
    }
    void Redraw(){for(int i=0;i<8;i++)CommandImageChanged(i.ToString());}
    void Refresh(){
        lock(gate){
            if(monitor==null || busy || (active && (confirm.Armed(shown,Now) || shown!=latest)))return;
            Fetch("latest",null,0);
        }
    }
    string RunUrl(Build b)=>"https://github.com/"+workflow.Repo+"/actions/runs/"+b.Id;
    static void Open(string url){
        Local.Open(url);
    }
    void Fetch(string op,Build target,int attempt){
        int version=generation;busy=true;
        if(active)note=op=="cancel"?"Sending":op=="logs"?"Job logs":"Checking";
        ThreadPool.QueueUserWorkItem(_=>{
            string result="";
            try{
                result=(op=="latest"?Local.Python("ci.py",null,op,key):Local.Python("ci.py",null,op,key,target.Id.ToString(),attempt.ToString())).Trim();
            }catch{result="";}
            bool changed=false,redraw=false;string link=null;
            lock(gate){
                if(version!=generation || monitor==null)return;
                busy=false;redraw=active;note="";
                if(op=="latest"){
                    var next=Build.Parse(result);
                    changed=!loaded || next!=latest;loaded=true;latest=next;shown=latest;
                    if(next==null)note="No data";
                }else if(op=="attempt"){
                    var next=Build.Parse(result);
                    if(next?.Id==target.Id && next.Attempt==attempt)shown=attempt==latest.Attempt?latest:next;
                    else note="Retry";
                }else if(op=="cancel"){
                    note=result switch{"sent"=>"Sent","changed"=>"Changed",_=>"Check run"};
                    shown=latest=null;changed=true;
                }else if(op=="logs"){
                    if(long.TryParse(result,out long job) && job>0)link=RunUrl(target)+"/job/"+job;
                    else note="No logs";
                }
            }
            try{
                if(changed && Plugin is MXAgentsPlugin plugin)plugin.FolderChanged(Name);
                if(redraw)Redraw();
                if(link!=null)Open(link);
            }catch(Exception e){Log.Error("Run view: "+e.GetType().Name);}
        });
    }
    public override bool ProcessButtonEvent2(string p,DeviceButtonEvent2 e){
        if(p!="4")return false;
        lock(gate){
            if(e.EventType==DeviceButtonEventType.Release){cancelDown=false;return true;}
            if(e.EventType!=DeviceButtonEventType.Press || cancelDown)return true;
            cancelDown=true;
            if(!active || busy || shown==null || shown!=latest || !shown.Active)return true;
            if(confirm.Press(shown,latest,Now))Fetch("cancel",shown,shown.Attempt);
            else{
                expiry?.Dispose();
                expiry=new Timer(_=>{lock(gate)if(!active)return;CommandImageChanged("4");},null,5050,Timeout.Infinite);
            }
        }
        Redraw();return true;
    }
    public override void RunCommand(string p){
        string link=null;
        lock(gate){
            if(workflow==null || !active || busy || p=="4")return;
            confirm.Clear();
            switch(p){
                case "0":link=shown==null?workflow.Link:RunUrl(shown)+(shown.Attempt==latest.Attempt?"":"/attempts/"+shown.Attempt);break;
                case "1" when shown!=null:Fetch("logs",shown,shown.Attempt);break;
                case "2":link=workflow.Link;break;
                case "3":case "6":Fetch("latest",null,0);break;
                case "5" when shown?.Attempt>1:Fetch("attempt",shown,shown.Attempt-1);break;
                case "7" when shown!=null && shown.Attempt<latest.Attempt:Fetch("attempt",shown,shown.Attempt+1);break;
            }
        }
        Redraw();if(link!=null)Open(link);
    }
    public override BitmapImage GetButtonImage(PluginImageSize size){
        using var b=new BitmapBuilder(size);
        string status;lock(gate)status=Workflow.State(loaded?latest?.Status:"loading").Item1;
        b.Clear(0xff101826u);
        string title=workflow?.Title??"Set up";
        b.DrawText($"CI {slot+1}",0,b.Height/6,b.Width,b.Height/3,BitmapColor.FromRgb(Screen.Blue),fontSize:b.Width/5);
        b.DrawText(title[..Math.Min(10,title.Length)],0,b.Height/2,b.Width,b.Height/3,BitmapColor.White,fontSize:b.Width/7);
        if(workflow!=null)b.DrawImage(Art(status),0,0,b.Width,b.Height,BitmapRotation.None);
        return b.ToImage();
    }
    public override BitmapImage GetCommandImage(string p,PluginImageSize size){
        using var b=new BitmapBuilder(size);b.Clear(0xff101826u);
        if(workflow==null){
            if(p=="3")b.DrawText("Not set",0,0,b.Width,b.Height,BitmapColor.White,fontSize:b.Width/6);
            return b.ToImage();
        }
        Build s,last;string msg;bool armed;
        lock(gate){s=shown;last=latest;armed=confirm.Armed(s,Now);msg=note;}
        var art=p switch{
            "0"=>"Summary","1" when s!=null=>"Logs","2"=>"Workflow",
            "3" when s==null && msg==""=>"Refresh",
            "4" when s!=null && s==last && s.Active=>armed?"Confirm":"Cancel",
            "5" when s?.Attempt>1=>"Previous","7" when s!=null && s.Attempt<last.Attempt=>"Next",_=>null};
        int w=b.Width,h=b.Height;
        if(art!=null)b.DrawImage(Art(art),0,0,w,h,BitmapRotation.None);
        else if(p=="3" || p=="6"){
            var (label,color)=Workflow.State(s?.Status);
            string top=p=="3"?workflow.Title[..Math.Min(10,workflow.Title.Length)]:"Attempt";
            string value=p=="3"?(s==null?"":("#"+s.Number)):(s==null?"":$"{s.Attempt}/{last.Attempt}");
            string foot=p=="3"?(msg!=""?msg:label):"Refresh";
            b.DrawText(top,0,0,w,h/3,BitmapColor.White,fontSize:top.Length>9?w/7:w/6);
            b.DrawText(value,0,h/3,w,h/3,BitmapColor.FromRgb(color),fontSize:w/5);
            b.DrawText(foot,0,h*2/3,w,h/3,BitmapColor.White,fontSize:w/6);
        }
        return b.ToImage();
    }
}
public sealed class CI1 : RunFolder {public CI1():base(0){}}
public sealed class CI2 : RunFolder {public CI2():base(1){}}
public sealed class CI3 : RunFolder {public CI3():base(2){}}
public sealed class CI4 : RunFolder {public CI4():base(3){}}
public sealed class CI5 : RunFolder {public CI5():base(4){}}
public sealed class CI6 : RunFolder {public CI6():base(5){}}
public sealed class CI7 : RunFolder {public CI7():base(6){}}
public sealed class CI8 : RunFolder {public CI8():base(7){}}
public sealed class CI9 : RunFolder {public CI9():base(8){}}
