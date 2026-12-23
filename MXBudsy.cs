using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Loupedeck;
namespace Loupedeck.MXBudsyPlugin;

public sealed class MXBudsyPlugin : Plugin {
    public override bool HasNoApplication=>true;
    // Budsy MX only. The helper sends a fixed command over a same-user Unix socket.
    public override bool UsesApplicationApiOnly=>true;
    public override void Load(){}
    public override void Unload(){}
}
internal record Buds(string Result,string Connection,string Mode,string Strength,string Auto,string Battery) {
    public static readonly Buds Empty=new("ok","closed","-","-","-","-");
    public static Buds Parse(string line) {
        var s=line.Trim().Split('\t');
        return s.Length==6?new Buds(s[0],s[1],s[2],s[3],s[4],s[5]):Empty with {Result="failed"};
    }
    public string Command(int i) => i switch {
        0=>"off",1=>"auto",2=>"ambient",3=>"adaptive",4=>"anc",5=>"cycle",
        6=>Connection=="disconnected"?"connect":"status",7=>"status",_=>""
    };
    public string Label(int i) => i switch {
        0=>"Off",1=>"Auto",2=>"Ambient",3=>"Adaptive",4=>"ANC",5=>"Strength",
        6=>Connection=="disconnected"?"Connect":Result=="failed"||Result=="missing"?"Retry":"Budsy",7=>"Battery",_=>""
    };
    // Budsy's socket uses one-based positions. The hardware steps are 0..4
    // on Buds3/4 Pro and 0..1 on the other adjustable models.
    public (int Step,int Max)? Level {
        get {
            var parts=Strength.Split('/');
            if(Connection!="connected" || parts.Length!=2 || !int.TryParse(parts[0],out int position)
               || !int.TryParse(parts[1],out int count) || count is not (2 or 5)
               || position<1 || position>count)return null;
            return (position-1,count-1);
        }
    }
    public static Buds Cycle(Func<string,Buds> send){
        // Re-read on every queued press. Never infer a write from a cached
        // level, a reconnect, an inactive mode or a missing response.
        var current=send("status");
        if(current.Result!="ok" || current.Mode!="anc" || current.Level is not { } level)return current;
        if(level.Step<level.Max)return send("up");
        // The installed app only exposes relative controls. Stop as soon as a
        // response no longer confirms the expected decrement.
        for(int next=level.Max-1;next>=0;next--){
            current=send("down");
            if(current.Result!="ok" || current.Mode!="anc" || current.Level!=(next,level.Max))break;
        }
        return current;
    }
}
public sealed class Earbuds : PluginDynamicFolder {
    static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","MXBudsy");
    readonly object gate=new object();
    Buds state=Buds.Empty;
    int generation;
    bool active,working;
    readonly Queue<string> pending=new();
    Timer timer;
    public Earbuds(){DisplayName="Budsy";GroupName="Audio";}
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _) => PluginDynamicFolderNavigation.ButtonArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _) => Enumerable.Range(0,8).Select(i=>CreateCommandName(i.ToString()));
    public override bool Activate(){
        lock(gate){active=true;pending.Clear();state=Buds.Empty;generation++;timer?.Dispose();timer=new Timer(_=>Request("status"),null,3200,4000);}
        Redraw();Request("status");return true;
    }
    public override bool Deactivate(){
        lock(gate){active=false;pending.Clear();generation++;timer?.Dispose();timer=null;}return true;
    }
    public override bool Unload()=>Deactivate();
    public override void RunCommand(string parameter){
        if(!int.TryParse(parameter,out var i)||i<0||i>7)return;
        lock(gate){
            if(i==5 && state.Connection!="connected"){Request("status");return;}
            Request(state.Command(i));
        }
    }
    static Buds Send(string action){
        var start=new ProcessStartInfo(Path.Combine(Root,"BudsyControl"),action){UseShellExecute=false,RedirectStandardOutput=true};
        using var proc=Process.Start(start);
        if(!proc.WaitForExit(4500)){proc.Kill();throw new TimeoutException();}
        return Buds.Parse(proc.StandardOutput.ReadToEnd());
    }
    void Request(string action){
        int version;
        lock(gate){
            if(!active)return;
            if(working){if(action!="status" && pending.Count<24)pending.Enqueue(action);return;}
            working=true;version=generation;
        }
        ThreadPool.QueueUserWorkItem(_=>{
            try{
                var next=action=="cycle"?Buds.Cycle(Send):Send(action);
                lock(gate){
                    if(!active || generation!=version)return;
                    if(next.Connection!="connected" && pending.Contains("cycle"))pending.Clear();
                    if(next==state)return;
                    state=next;
                }
                Redraw();
            }catch(Exception ex){
                Log.Error("Budsy control: "+ex.GetType().Name);
                lock(gate){if(generation!=version)return;pending.Clear();state=Buds.Empty with {Result="failed"};}
                Redraw();
            }finally{
                lock(gate){
                    working=false;
                    if(active && pending.Count>0)Request(pending.Dequeue());
                    else if(active && version!=generation)Request("status");
                }
            }
        });
    }
    void Redraw(){for(int i=0;i<8;i++)CommandImageChanged(i.ToString());}
    static void Meter(BitmapBuilder b,Buds s,bool battery){
        int w=b.Width,h=b.Height;
        bool enabled=battery || (s.Mode=="anc" && s.Level!=null);
        var tint=BitmapColor.FromRgb(enabled?0x51f4c1u:0x80919au);
        b.Clear(0xff102322u);
        if(battery){
            b.DrawText(s.Battery,0,h/16,w,h/2,tint,fontSize:w/4);
            b.FillRectangle(w/5,h*54/100,w*3/5,Math.Max(2,h/21),BitmapColor.FromRgb(0x305551));
            if(int.TryParse(s.Battery.TrimEnd('%'),out int percent) && percent is >0 and <=100)
                b.FillRectangle(w/5,h*54/100,Math.Max(1,w*3*percent/500),Math.Max(2,h/21),tint);
        }else{
            var level=s.Level;
            float fraction=level is { } v?(float)v.Step/v.Max:0f;
            float r=Math.Min(w,h)*.231f,x=w*.5f,y=h*.354f;
            var track=BitmapColor.FromRgb(0x305551);
            for(int j=0;j<128;j++){
                float a=(j-32)*MathF.PI/64;
                b.FillCircle(x+r*MathF.Cos(a),y+r*MathF.Sin(a),Math.Max(1f,w*.026f),j<128*fraction?tint:track);
            }
            b.DrawText(level?.Step.ToString()??"-",0,0,w,h*71/100,enabled?BitmapColor.White:tint,fontSize:w/3);
        }
        b.DrawText(battery?"Battery":"Strength",0,h*69/100,w,h*28/100,BitmapColor.White,fontSize:w/5);
    }
    static BitmapImage Draw(int i,Buds s,PluginImageSize size) {
        var label=i<0?"Cover":s.Label(i);
        using var b=new BitmapBuilder(size);
        int w=b.Width,h=b.Height;
        if(i is 5 or 7){Meter(b,s,i==7);return b.ToImage();}
        b.DrawImage(File.ReadAllBytes(Path.Combine(Root,"keys",label+".png")),0,0,w,h,BitmapRotation.None);
        bool selected=i>=0 && (s.Command(i)==s.Mode || (i==1 && s.Auto=="on"));
        if(selected)b.FillRectangle(w/4,h-h/24,w/2,Math.Max(2,h/24),BitmapColor.FromRgb(0x51f4c1));
        return b.ToImage();
    }
    public override BitmapImage GetButtonImage(PluginImageSize size)=>Draw(-1,Buds.Empty,size);
    public override BitmapImage GetCommandImage(string p,PluginImageSize size) {
        if(!int.TryParse(p,out var i)||i<0||i>7)return null;
        Buds current;lock(gate)current=state;
        return Draw(i,current,size);
    }
}
