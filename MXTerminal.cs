using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Loupedeck;
namespace Loupedeck.MXTerminalPlugin;

public sealed class MXTerminalPlugin : Plugin {
    public override bool HasNoApplication=>true;
    public override bool UsesApplicationApiOnly=>true;
    internal void FolderChanged(string name)=>OnActionImageChanged("#DynamicFolder",name);
    public override void Load(){}
    public override void Unload(){}
}

internal record Window(long Id,string Label,string State);
internal sealed class Picker {
    // The firmware inserts Exit before the eight keys supplied by our folder.
    public static readonly int[] Slots={0,1,2,4,5,6};
    public Window[] Rows=Array.Empty<Window>();
    public int Page;
    public int Pages=>Math.Max(1,(Rows.Length+5)/6);
    public bool Replace(string output){
        var list=new List<Window>();
        foreach(string line in output.Split('\n',StringSplitOptions.RemoveEmptyEntries)){
            string[] f=line.Split('\t');
            if(f.Length!=3 || !long.TryParse(f[0],out long id) || id<0 || f[1].Length>13)continue;
            if(id==0 && f[1]!="Access" && f[1]!="Retry")continue;
            list.Add(new Window(id,f[1],f[2] is "running" or "idle"?f[2]:"unknown"));
        }
        if(Rows.SequenceEqual(list))return false;
        Rows=list.ToArray();Page=Math.Min(Page,Pages-1);return true;
    }
    public Window Tile(int i){
        if(i==3)return new Window(0,"New","new");
        if(i==7)return Pages>1?new Window(0,$"Next {Page+1}/{Pages}","page"):null;
        int n=Array.IndexOf(Slots,i);
        return n<0?null:Rows.ElementAtOrDefault(Page*6+n);
    }
}
// Keep the original folder name so existing iTerm and Windows profiles remain valid.
public sealed class WindowsPicker:PickerBase {public WindowsPicker():base(false){}}
#if !WINDOWS
public sealed class ApplePicker:PickerBase {public ApplePicker():base(true){}}
#endif
public abstract class PickerBase:PluginDynamicFolder {
    static readonly string Root=OperatingSystem.IsWindows()?Path.GetDirectoryName(typeof(MXTerminalPlugin).Assembly.Location):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","MXTerminal");
    readonly object gate=new();
    Picker current;
    Timer timer;
    bool opening;
    readonly bool apple;
    string title="";
#if !WINDOWS
    Timer titleTimer;
    int titleBusy,frame;
    long pollAt;
    string fullTitle="";
#endif
    protected PickerBase(bool apple){
        this.apple=apple;
        DisplayName=OperatingSystem.IsWindows()?"Windows Terminal":apple?"Terminal":"iTerm";
        GroupName="Windows";
    }
    public override bool Load(){
#if !WINDOWS
        lock(gate){
            titleTimer?.Dispose();
            pollAt=0;
            titleTimer=new Timer(UpdateTitle,null,apple?500:0,350);
        }
#endif
        return true;
    }
#if !WINDOWS
    internal static string Caption(string text,int tick){
        const int width=10;
        var offsets=System.Globalization.StringInfo.ParseCombiningCharacters(text);
        if(offsets.Length<=width)return text;
        int last=offsets.Length-width;
        int start=Math.Clamp(tick%(last+7)-3,0,last);
        return text[offsets[start]..(start==last?text.Length:offsets[start+width])];
    }
    void UpdateTitle(object _){
        if(Interlocked.Exchange(ref titleBusy,1)!=0)return;
        try{
            Timer owner;
            lock(gate){owner=titleTimer;if(owner==null)return;}
            if(Environment.TickCount64>=pollAt){
                string value;
                try{value=Invoke(2700,"title").Trim();}
                catch{value="";}
                if(value!=fullTitle){frame=0;fullTitle=value;}
                pollAt=Environment.TickCount64+1800;
            }
            string label=Caption(fullTitle,frame++);
            lock(gate){
                if(owner!=titleTimer || title==label)return;
                title=label;
            }
            if(Plugin is MXTerminalPlugin plugin)plugin.FolderChanged(Name);
        }catch(Exception ex){Log.Error("Terminal title: "+ex.GetType().Name);}
        finally{Volatile.Write(ref titleBusy,0);}
    }
#endif
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _)=>PluginDynamicFolderNavigation.ButtonArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _)=>Enumerable.Range(0,8).Select(i=>CreateCommandName(i.ToString()));
    public override bool Activate(){
        lock(gate){
            timer?.Dispose();current=new Picker();opening=false;
            var owner=current;
            timer=new Timer(_=>Poll(owner),null,Timeout.Infinite,Timeout.Infinite);
            timer.Change(0,Timeout.Infinite);
        }
        Redraw();return true;
    }
    public override bool Deactivate(){lock(gate){timer?.Dispose();timer=null;current=null;}return true;}
    public override bool Unload(){
#if !WINDOWS
        lock(gate){titleTimer?.Dispose();titleTimer=null;title="";}
#endif
        return Deactivate();
    }
    string Invoke(int timeout,params string[] args){
#if WINDOWS
        return TerminalWindows.Invoke(timeout,args);
#else
        var start=new ProcessStartInfo(Path.Combine(Root,"TerminalWindow")){UseShellExecute=false,RedirectStandardOutput=true,StandardOutputEncoding=System.Text.Encoding.UTF8,CreateNoWindow=true};
        if(apple)start.ArgumentList.Add("--apple");
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var p=Process.Start(start);
        var result=p.StandardOutput.ReadToEndAsync();
        if(!p.WaitForExit(timeout)){p.Kill();throw new TimeoutException();}
        if(p.ExitCode!=0)throw new IOException();
        return result.GetAwaiter().GetResult();
#endif
    }
    void Poll(Picker owner){
        lock(gate)if(current!=owner)return;
        string output;
        try{output=Invoke(5500,"list");}
        catch{output="0\tRetry\tunknown";}
        bool refresh;
        lock(gate){
            if(owner!=current)return;
            refresh=owner.Replace(output);
            timer.Change(2000,Timeout.Infinite);
        }
        if(refresh)Redraw();
    }
    void Redraw(){for(int i=0;i<8;i++)CommandImageChanged(i.ToString());}
    public override void RunCommand(string parameter){
        if(!int.TryParse(parameter,out int i) || i<0 || i>=8)return;
        Window key;Picker owner;
        lock(gate){
            owner=current;
            if(owner==null || opening)return;
            key=owner.Tile(i);if(key==null)return;
            if(key.State=="page")owner.Page=(owner.Page+1)%owner.Pages;
            else opening=true;
        }
        if(key.State=="page"){Redraw();return;}
        ThreadPool.QueueUserWorkItem(_=>{
            bool done=false;
            try{
                if(key.State=="new"){Invoke(12000,"new");done=true;}
                else if(key.Id>0){Invoke(5500,"focus",key.Id.ToString());done=true;}
                else {
                    string output=Invoke(65000,"list","--request-access");
                    lock(gate)if(current==owner)owner.Replace(output);
                }
            }catch(Exception ex){Log.Error("Terminal action: "+ex.GetType().Name);}
            lock(gate){if(owner!=current)return;opening=false;}
            if(done)Close();else Redraw();
        });
    }
    public override BitmapImage GetButtonImage(PluginImageSize size){
        using var b=new BitmapBuilder(size);
        int w=b.Width,h=b.Height;
        b.DrawImage(File.ReadAllBytes(Path.Combine(Root,"key.png")),0,0,w,h,BitmapRotation.None);
        string label;
        lock(gate)label=title;
        if(label.Length>0 || apple || OperatingSystem.IsWindows()){
            if(label.Length==0)label="Terminal";
            b.FillRectangle(0,h*68/100,w,h-h*68/100,BitmapColor.FromRgb(0x080b13));
            b.DrawText(label,0,h*68/100,w,h-h*68/100,BitmapColor.White,fontSize:label.Length>8?w/7:w/6);
        }
        return b.ToImage();
    }
    public override BitmapImage GetCommandImage(string parameter,PluginImageSize size){
        using var b=new BitmapBuilder(size);b.Clear(0xff0c1320u);
        if(!int.TryParse(parameter,out int i))return b.ToImage();
        Window key;lock(gate)key=(current??new Picker()).Tile(i);
        if(key==null)return b.ToImage();
        int w=b.Width,h=b.Height;
        bool running=key.State=="running",idle=key.State=="idle";
        var tint=BitmapColor.FromRgb(running||key.State=="new"?0x60f4bcU:idle||key.State=="page"?0x91caffU:0xffc46bU);
        if(key.State=="new")b.Clear(0xff10352eu);
        string symbol=key.State switch{"new"=>"+","page"=>"→",_=>key.Id==0?"!":">_"};
        b.DrawText(symbol,0,0,w,h*55/100,tint,fontSize:w/3);
        b.DrawText(key.Label,0,h/2,w,h*28/100,BitmapColor.White,fontSize:key.Label.Length>8?w/7:w/5);
        if(key.Id>0 && (running||idle||!OperatingSystem.IsWindows())){
            if(running)b.FillCircle(w*.82f,h*.17f,w*.064f,tint);
            b.DrawText(running?"Busy":idle?"Idle":"Unknown",0,h*76/100,w,h*23/100,tint,fontSize:w/7);
        }
        return b.ToImage();
    }
}
