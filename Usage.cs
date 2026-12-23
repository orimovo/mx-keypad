using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Loupedeck;

namespace Loupedeck.MXAgentsPlugin;

// The two rows come from a single provider snapshot. Do not guess an absent quota or reset.
internal sealed record UsageWindow(string Label, int Left, long Reset, long Observed) {
    internal static UsageWindow Parse(string line,long now) {
        var f=line.Split('\t');
        if (f.Length!=4 || f[0].Length<2 || f[0].Length>7 || !"mhd".Contains(f[0][^1])
            || !int.TryParse(f[0][..^1],NumberStyles.None,CultureInfo.InvariantCulture,out var duration) || duration<=0
            || !int.TryParse(f[1],out var left) || left<0 || left>100
            || !long.TryParse(f[2],out var reset) || reset<0 || reset>now+366L*86400 || (reset>0 && reset<=now)
            || !long.TryParse(f[3],out var seen) || seen<=0 || seen>now+60) return null;
        return new(f[0],left,reset,seen);
    }
    internal static string Duration(long seconds) => seconds switch {
        <60 => "<1m", <3600 => $"{seconds/60}m", <86400 => $"{seconds/3600}h {seconds%3600/60}m",
        _ => $"{seconds/86400}d {seconds%86400/3600}h"
    };
    internal static Gauge[] Tiles(string app,string rows,long now) {
        var data=rows.Split('\n').Select(line=>Parse(line,now)).Where(x=>x!=null).ToArray();
        var shortTerm=data.FirstOrDefault(w=>!w.Label.EndsWith("d"));
        var weekly=data.FirstOrDefault(w=>w.Label.EndsWith("d"));
        var tiles=new Gauge[9];
        tiles[1]=new("Updated",data.Length==0?"No data":Duration(now-data.Max(w=>w.Observed))+" ago","Refresh",Screen.Blue);
        tiles[2]=new(app,"Usage","Open web",Screen.Lilac);
        void Row(int index,string label,UsageWindow w) {
            if(w==null){
                tiles[index]=new(label,"No data","Left",Screen.Dim);
                tiles[index+1]=new(label,"No data","Used",Screen.Dim);
                tiles[index+2]=new(label,"Unknown","Reset",Screen.Dim);
                return;
            }
            var stale=now-w.Observed>=3600;
            tiles[index]=new(w.Label+" left",w.Left+"%",stale?"Cached":"Available",stale?Screen.Dim:w.Left<=15?Screen.Orange:Screen.Mint,w.Left);
            tiles[index+1]=new(w.Label+" used",(100-w.Left)+"%",stale?"Cached":"Consumed",stale?Screen.Dim:Screen.Blue,100-w.Left);
            tiles[index+2]=w.Reset==0?new(w.Label+" reset","Unknown","",Screen.Dim)
                :new(w.Label+" reset",Duration(w.Reset-now),DateTimeOffset.FromUnixTimeSeconds(w.Reset).ToLocalTime().ToString("ddd HH:mm",CultureInfo.InvariantCulture),Screen.Lilac);
        }
        Row(3,"5h",shortTerm);
        Row(6,"7d",weekly);
        return tiles;
    }
}

public abstract class UsageFolder:PluginDynamicFolder {
    readonly string app;
    readonly object gate=new();
    Timer timer;
    bool active;
    int busy;
    volatile Gauge[] tiles;
    volatile Gauge cover;
    protected UsageFolder(string provider){
        app=provider;
        DisplayName=app+" Usage";
        GroupName="Chat";
        tiles=UsageWindow.Tiles(app,"",0);
#pragma warning disable CS0618
        Navigation=PluginDynamicFolderNavigation.EncoderArea;
#pragma warning restore CS0618
    }
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType device)=>PluginDynamicFolderNavigation.EncoderArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType device)=>
        Enumerable.Range(0,9).Select(i=>CreateCommandName(i.ToString()));
    public override bool Load(){
        lock(gate){
            timer?.Dispose();
            timer=new Timer(Refresh,null,500,30000);
        }
        return true;
    }
    public override bool Unload(){
        lock(gate){active=false;timer?.Dispose();timer=null;}
        return true;
    }
    public override bool Activate(){
        lock(gate){active=true;timer?.Change(0,15000);}
        Redraw();
        return true;
    }
    public override bool Deactivate(){
        lock(gate){active=false;timer?.Change(30000,30000);}
        return true;
    }
    void Redraw(){for(int i=0;i<9;i++)CommandImageChanged(i.ToString());}
    void Refresh(object _) {
        if(Interlocked.Exchange(ref busy,1)!=0)return;
        try{
            string rows;
            try {rows=Local.Python("usage.py",null,app);}
            catch(Exception){rows="";}
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var next=UsageWindow.Tiles(app,rows,now);
            var limits=rows.Split('\n').Select(l=>Dashboard.Quota(l,now)).Where(g=>g!=null);
            var gauge=limits.FirstOrDefault(g=>g.Label.Contains("d "))??limits.FirstOrDefault();
            var signal=Companion.Read(Array.Empty<Session>()).FirstOrDefault(x=>x.Id=="mx-"+app+"-desktop" ||
                (app=="Codex" && x.Id=="mx-ChatGPT-desktop"));
            if(signal!=null)gauge=new Dashboard(app,Weekly:gauge,AppSignal:signal.Status).At("Weekly");
            bool redraw,changed;
            lock(gate){
                if(timer==null)return;
                redraw=active&&!tiles.SequenceEqual(next);
                changed=cover!=gauge;
                tiles=next;cover=gauge;
            }
            if(changed && Plugin is MXAgentsPlugin plugin)plugin.FolderChanged(Name);
            if(redraw)Redraw();
        }catch(Exception e){Log.Error("Usage redraw: "+e.GetType().Name);}
        finally{Interlocked.Exchange(ref busy,0);}
    }
    public override void RunCommand(string p){
        lock(gate){
            if(!active)return;
            if(p=="1"){timer?.Change(0,15000);return;}
        }
        if(p=="0")Close();
        if(p=="2")Local.Open(app=="Codex"?"https://chatgpt.com/codex/settings/usage":"https://claude.ai/settings/usage");
    }
    public override BitmapImage GetButtonImage(PluginImageSize size)=>
        ChatStats.Render(cover??new Gauge(app,"Usage","Details",Screen.Mint),size,folder:true);
    public override BitmapImage GetCommandImage(string p,PluginImageSize size){
        if(p=="0"){
            using var b=new BitmapBuilder(size);
            b.DrawImage(File.ReadAllBytes(Path.Combine(Local.Root,"keys","Back.png")),0,0,b.Width,b.Height,BitmapRotation.None);
            return b.ToImage();
        }
        return ChatStats.Render(int.TryParse(p,out int i)&&i>0&&i<9?tiles[i]:null,size);
    }
}
public sealed class CodexUsage:UsageFolder {public CodexUsage():base("Codex"){}}
public sealed class ClaudeUsage:UsageFolder {public ClaudeUsage():base("Claude"){}}
