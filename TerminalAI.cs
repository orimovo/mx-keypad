using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Loupedeck;

namespace Loupedeck.MXAgentsPlugin;

internal static class VoiceConfig {
    internal static (VirtualKeyCode,ModifierKey) Shortcut(string spec){
        var parts=spec.Split('+',StringSplitOptions.TrimEntries);
        var key=parts[^1].ToUpperInvariant();
        if(key.Length==1 && char.IsAsciiLetter(key[0]))key="Key"+key;
        else if(key!="SPACE" && !(key.StartsWith("F") && int.TryParse(key[1..],out int n) && n>=1 && n<=24))throw new FormatException();
        ModifierKey mods=0;
        foreach(var item in parts[..^1]){
            if(item is not ("Control" or "Shift" or "Alt" or "Command" or "Windows"))throw new FormatException();
            mods|=Enum.Parse<ModifierKey>(item);
        }
        if(mods==0 && !key.StartsWith("F"))throw new FormatException();
        return (Enum.Parse<VirtualKeyCode>(key,true),mods);
    }
    internal static bool Override(Plugin plugin,Func<bool> focused){
        var file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".mx-keypad","voice.json");
        if(!File.Exists(file))return false;
        try{
            using var doc=JsonDocument.Parse(File.ReadAllText(file));
            var config=doc.RootElement;
            var mode=config.GetProperty("provider").GetString();
            if(mode=="native")return false;
            if(!focused())return true;
            string helper=Path.Combine(Local.Root,OperatingSystem.IsWindows()?"KeyAction.exe":"KeyAction");
            if(mode=="shortcut"){
                string spec=config.GetProperty("shortcut").GetString();
                Shortcut(spec);
                Local.Run(helper,null,new[]{"voice",spec});
            }else if(mode=="superwhisper"){
                if(OperatingSystem.IsWindows())Local.Run(helper,null,new[]{"superwhisper"});
                else Local.Run("/usr/bin/open",null,new[]{"-g","-b","com.superduper.superwhisper","superwhisper://record"});
            }else throw new FormatException();
        }catch(Exception e){PluginLog(e);}
        return true;
    }
    static void PluginLog(Exception e)=>System.Diagnostics.Trace.WriteLine("Voice shortcut: "+e.GetType().Name);
}

internal record TerminalState(string App="",string Pid="",string Title="",string Data="",Gauge Short=null,Gauge Week=null){
    internal bool AI=>App is "Codex" or "Claude";
    internal static TerminalState Parse(string line){
        var parts=line.TrimEnd('\r','\n').Split('\t');
        if(parts.Length!=3 || !int.TryParse(parts[1],out int pid))return new();
        var state=new TerminalState(parts[0],parts[1],parts[2]);
        return state.AI && pid>0 || state.App=="Shell" && pid==0?state:new();
    }
    internal Gauge Tile(int index){
        string[] row=Data.TrimEnd('\r','\n').Split('\t');
        string Field(int i,string fallback="Unknown")=>row.Length==5 && row[i] is not ("" or "-")?row[i]:fallback;
        return index switch {
            0=>new("Model",Dashboard.ModelLabel(Field(0,"/model")),"",Screen.Blue),
            1=>new("Mode",Field(3),"",Screen.Mint),
            2=>new("Thinking",Field(1),"",Screen.Blue),
            3=>Short??new("Plan","Usage","Open",Screen.Mint),
            5=>new("","Dictate","",Screen.Mint),
            6=>new("CLI",App,"",Screen.Mint),
            7=>Week??new("Weekly","Usage","Open",Screen.Blue),
            8 when int.TryParse(Field(2),out int pct) && pct is >=0 and <=100=>new("Context",pct+"%","Used",Screen.Blue,pct),
            8=>new("Context","Unknown","",Screen.Dim),
            _=>null
        };
    }
}
internal static class TerminalMonitor {
    internal static readonly string[] Labels={"Copy path","Diff","Ports","Status","","History","Runs","Failed","Checks"};
    internal static volatile TerminalState Current=new();
    static readonly object gate=new();
    static Timer timer;
    static Action changed;
    static string usage="",quotaApp="";
    static long next;
    static int busy;
    internal static string Call(params string[] args)=>Local.Run(Path.Combine(Local.Root,OperatingSystem.IsWindows()?"TerminalFocus.exe":"TerminalFocus"),null,args).TrimEnd('\r','\n');
    internal static void Subscribe(Action a,bool add){
        lock(gate){
            if(add){changed+=a;timer??=new Timer(Poll,null,0,1200);}
            else {changed-=a;if(changed==null){timer?.Dispose();timer=null;}}
        }
    }
    static void Poll(object ignored){
        if(Interlocked.Exchange(ref busy,1)!=0)return;
        try{
            TerminalState state=new();
            try{state=TerminalState.Parse(Call());}catch{}
            if(state.AI){
                try{state=state with {Data=Local.Python("cli.py",null,"--read",state.App,state.Pid)};}catch{}
                if(quotaApp!=state.App || Environment.TickCount64>=next){
                    try{usage=Local.Python("usage.py",null,state.App);}catch{usage="";}
                    quotaApp=state.App;next=Environment.TickCount64+30000;
                }
                var limits=usage.Split('\n').Select(l=>Dashboard.Quota(l,DateTimeOffset.UtcNow.ToUnixTimeSeconds())).Where(x=>x!=null);
                state=state with {Short=limits.FirstOrDefault(x=>!x.Label.Contains("d ")),Week=limits.FirstOrDefault(x=>x.Label.Contains("d "))};
            }
            if(Current!=state){Current=state;changed?.Invoke();}
        }catch(Exception e){Trace.WriteLine(e.GetType().Name);}
        finally{Volatile.Write(ref busy,0);}
    }
}
public abstract class TerminalKey:PluginDynamicCommand {
    readonly int index;
    protected TerminalKey(int i):base(TerminalMonitor.Labels[i]+" / "+new TerminalState().Tile(i).Label+(i==5?"Dictate":""),"Shell or focused AI command","Terminal AI"){index=i;}
    void Refresh()=>ActionImageChanged();
    protected override bool OnLoad(){TerminalMonitor.Subscribe(Refresh,true);return true;}
    protected override bool OnUnload(){TerminalMonitor.Subscribe(Refresh,false);return true;}
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size){
        var state=TerminalMonitor.Current;
        if(state.AI)return ChatStats.Render(state.Tile(index),size);
        using var b=new BitmapBuilder(size);
        if(!OperatingSystem.IsWindows())b.DrawImage(File.ReadAllBytes(Path.Combine(Local.Root,"keys",TerminalMonitor.Labels[index]+".png")),0,0,b.Width,b.Height,BitmapRotation.None);
        else b.Clear(0xff101826u);
        return b.ToImage();
    }
    protected override void RunCommand(string p){
        var s=TerminalMonitor.Current;
        try{
            if(s.App=="Shell" && !OperatingSystem.IsWindows()){
                if(!s.Title.Contains(' '))ThreadPool.QueueUserWorkItem(_=>{
                    try{TerminalMonitor.Call("--request-access");}catch(Exception e){Log.Error("Terminal permission: "+e.GetType().Name);}
                });
                else TerminalMonitor.Call("--shell",TerminalMonitor.Labels[index]);
            }
            if(!s.AI)return;
            bool Check()=>TerminalMonitor.Call("--check",s.App,s.Pid)=="ok";
            if(index==0)TerminalMonitor.Call("--model",s.App,s.Pid);
            if(index==5 && !VoiceConfig.Override(Plugin,Check))TerminalMonitor.Call("--voice",s.App,s.Pid);
            if(index is 3 or 7 && Check())Local.Open(s.App=="Codex"?"https://chatgpt.com/codex/settings/usage":"https://claude.ai/settings/usage");
        }catch(Exception e){Log.Error("Terminal action: "+e.GetType().Name);}
    }
}
public sealed class Shell0:TerminalKey {public Shell0():base(0){}}
public sealed class Shell1:TerminalKey {public Shell1():base(1){}}
public sealed class Shell2:TerminalKey {public Shell2():base(2){}}
public sealed class Shell3:TerminalKey {public Shell3():base(3){}}
public sealed class Shell5:TerminalKey {public Shell5():base(5){}}
public sealed class Shell6:TerminalKey {public Shell6():base(6){}}
public sealed class Shell7:TerminalKey {public Shell7():base(7){}}
public sealed class Shell8:TerminalKey {public Shell8():base(8){}}
