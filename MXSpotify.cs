using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Loupedeck;
namespace Loupedeck.MXSpotifyPlugin;

public sealed class MXSpotifyPlugin : Plugin {
    public override bool HasNoApplication=>true;
    public override bool UsesApplicationApiOnly=>true;
    internal void FolderChanged(string name)=>OnActionImageChanged("#DynamicFolder",name);
    public override void Load(){}
    public override void Unload(){}
}
internal record Player(string Result,string Title,string Artist,string Volume,string Shuffle,string Repeat) {
    public static readonly Player Empty=new("loading","-","-","-","-","-");
    internal Player AfterMode(Player next){
        if(Result!="ok" || next.Result is "closed" or "access")return next;
        if(next.Result!="ok" || next.Title=="-")return this;
        if(next.Title!=Title || next.Artist!=Artist)return next;
        return next with {Artwork=next.Artwork??Artwork,Progress=next.Progress??Progress};
    }
    internal bool CanLike(Player visible)=>Front && Result=="ok" && Title is not ("" or "-") &&
        Title==visible.Title && Artist==visible.Artist && Artwork==visible.Artwork;
    public string Uri {get;init;}
    public string Saved {get;init;}="unknown";
    internal static string LibraryAction(string status)=>status switch{
        "unsaved"=>"save","saved"=>"remove",_=>"status"
    };
    public bool Playing {get;init;}
    public bool Front {get;init;}
    public int? Progress {get;init;}
    public string Artwork {get;init;}
    public static Player Parse(string line){
        var s=line.TrimEnd('\r','\n').Split('\t');
        if(s.Length is not (6 or 7 or 8 or 10 or 11))return Empty with {Result="failed"};
        var key=s.Length>=7 && s[0]=="ok" && s[1]!="-" && s[6].Length is >=32 and <=64 &&
                s[6].All(char.IsAsciiHexDigit) ? s[6] : null;
        return new Player(s[0],s[1],s[2],s[3],s[4],s[5]){
            Uri=s.Length==11 && s[0]=="ok" && s[1]!="-" && s[10].Length==36 &&
                s[10].StartsWith("spotify:track:",StringComparison.Ordinal) && s[10][14..].All(char.IsAsciiLetterOrDigit)?s[10]:null,
            Playing=s.Length>=10?s[8]=="playing":s.Length==8,Front=s.Length>=10 && s[9]=="front",
            Artwork=key,Progress=key!=null && s.Length>=8 && int.TryParse(s[7],out int n) && n is >=0 and <=1000?n:null
        };
    }
    // Index 0 is the first action after our Back key.
    static readonly string[] Names={"Shuffle","Repeat","Previous","Spotify","Next","-15 sec","Volume","+15 sec"};
    static readonly string[] Actions={"cycle","like","previous","toggle","next","rewind","volume","forward"};
    public string Mode=>(Shuffle,Repeat) switch{
        ("on","on")=>"Both",("on",_)=>"Shuffle",(_,"on")=>"Repeat",("-","-")=>"N/A",_=>"Off"
    };
    // One native toggle per press. Resolve at dequeue time so quick taps advance correctly.
    public string Cycle=>Shuffle=="-"?(Repeat=="-"?"status":"repeat"):Repeat=="-"||Shuffle==Repeat?"shuffle":"repeat";
    public int? VolumePercent=>int.TryParse(Volume,out int level) && level is >=0 and <=100 ? level : null;
    public string Command(int i)=>i==3 && Result=="access"?"access":i==3 && Result=="closed"?"open":Actions[i];
    public string Label(int i)=>i==3 && Result=="access"?"Access":Names[i];
}
// One image shared by the entry key and playback controls. Request identity also discards late replies after switching away and back.
internal sealed class Cover {
    string key;
    long retryAfter;
    public byte[] Pixels {get;private set;}
    public int Version {get;private set;}
    readonly byte[][] visible=new byte[9][];
    int[] order;
    int step=9;
    public byte[] At(int slot)=>visible[slot];
    public int Advance(){
        if(step>=9)return -1;
        int slot=order[step++]-1;
        visible[slot]=Pixels;
        return slot;
    }
    public void Finish(){Array.Fill(visible,Pixels);step=9;}
    public bool Request(string next,long now){
        if(next!=key){
            key=next;
            Version++;
            if(next==null){Pixels=null;Finish();}
            else if(Pixels!=null)Finish();
            Pixels=null;
            retryAfter=0;
        }
        if(key==null || Pixels!=null || now<retryAfter)return false;
        retryAfter=long.MaxValue;
        return true;
    }
    public bool Complete(int version,byte[] png,long now){
        if(version!=Version || key==null)return false;
        Pixels=png;
        retryAfter=now+20000;
        if(png==null){Finish();return true;}
        if(visible[0]==null || visible[0].AsSpan().SequenceEqual(png))Finish();
        else{order=Music.ShuffleReveal(order);step=0;}
        return true;
    }
}
public sealed class Music : PluginDynamicFolder {
    static readonly string Root=OperatingSystem.IsWindows()?Path.GetDirectoryName(typeof(MXSpotifyPlugin).Assembly.Location):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","MXSpotify");
    readonly object gate=new();
    readonly Cover cover=new();
    Player state=Player.Empty;
    Timer timer,animation;
    internal static volatile Music Current;
    internal static event Action<string> Updated;
    bool appVolume;
    int frame,ticking;
    Timer swap;
    internal static int[] ShuffleReveal(int[] previous){
        var order=Enumerable.Range(1,9).ToArray();
        do{Random.Shared.Shuffle(order);}while(previous!=null && order.SequenceEqual(previous));
        return order;
    }
    bool Visible=>active&&!volumeView || state.Front&&!appVolume;
    void Swap(object _){
        int slot;
        lock(gate){
            if(timer==null)return;
            slot=cover.Advance();
            if(slot<0){swap.Change(Timeout.Infinite,Timeout.Infinite);return;}
        }
        Refresh(slot==0?"back":(slot-1).ToString());
    }
    void Animate(object _){
        if(Interlocked.Exchange(ref ticking,1)!=0)return;
        try{
            lock(gate){
                if(timer==null || !Visible || state.Title.Length<=9 && state.Artist.Length<=9)return;
                frame++;
            }
            Refresh("1");
        }finally{Volatile.Write(ref ticking,0);}
    }
    int generation;
    volatile bool active;
    bool busy,volumeView;
    int lastVolume=10;
    long preserveUntil;
    internal bool InVolume=>volumeView;
    internal static string VolumeAction(int i,Player value)=>i switch {
        2=>"quieter",4=>"louder",6=>value.VolumePercent==0?"unmute":"mute",_=>null
    };
    readonly Queue<(string Action,Player Track)> pending=new();
    public Music(){DisplayName="Spotify";GroupName="Music";
#pragma warning disable CS0618
        Navigation=GetNavigationArea(DeviceType.Loupedeck70);
#pragma warning restore CS0618
    }
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _)=>PluginDynamicFolderNavigation.EncoderArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _)=>Enumerable.Range(0,8).Select(i=>i.ToString()).Prepend("back").Select(p=>CreateCommandName(p));
    public override bool Load(){
        lock(gate){
            Current=this;
            timer?.Dispose();timer=new Timer(_=>Request("status"),null,500,1500);
            swap?.Dispose();swap=new Timer(Swap,null,Timeout.Infinite,Timeout.Infinite);
            animation?.Dispose();animation=new Timer(Animate,null,250,250);
        }
        return true;
    }
    public override bool Activate(){
        lock(gate){volumeView=false;active=true;frame=0;}
        Refresh();Request("status");return true;
    }
    public override bool Deactivate(){
        lock(gate){active=false;pending.Clear();}
        return true;
    }
    public override bool Unload(){
        lock(gate){if(Current==this)Current=null;animation?.Dispose();swap?.Dispose();generation++;timer?.Dispose();timer=null;state=Player.Empty;cover.Request(null,0);}
        return Deactivate();
    }
    void EntryChanged(){
        if(Plugin is MXSpotifyPlugin plugin)plugin.FolderChanged(Name);
    }
    public override void RunCommand(string p)=>Press(p,false);
    internal void Press(string p,bool app){
        ref bool detail=ref (app?ref appVolume:ref volumeView);
        bool exit=false;
        lock(gate){
            if(p=="back"){exit=!detail;detail=false;}
            else if(int.TryParse(p,out int i) && i>=0 && i<=7){
                if(detail){
                    if(state.VolumePercent!=null && VolumeAction(i,state) is string action)Request(action);
                    return;
                }
                if(i!=6){Request(state.Command(i));return;}
                detail=true;
                Request("status");
            }else return;
        }
        if(exit){
            if(app)Request("back");else Close();
        }else if(timer!=null)Refresh();
    }
    bool libraryBusy;
    long checkAfter;
    // Library requests run separately so a network timeout cannot stall playback controls.
    // Called under gate. Never send a second toggle or apply an old reply to a new track.
    void Library(bool tap){
        if(OperatingSystem.IsWindows() || libraryBusy || state.Uri==null || timer==null)return;
        if(!tap && (!Visible || Environment.TickCount64<checkAfter))return;
        string uri=state.Uri, op=tap?Player.LibraryAction(state.Saved):"status";
        int version=generation;
        libraryBusy=true;
        if(tap)state=state with {Saved="pending"};
        ThreadPool.QueueUserWorkItem(_=>{
            string result="error";
            try{
                if(tap)Refresh("1");
                var start=new ProcessStartInfo("/usr/bin/python3"){
                    UseShellExecute=false,RedirectStandardOutput=true,CreateNoWindow=true,
                    ArgumentList={"-IB",Path.Combine(Root,"spotify_library.py"),op,uri}
                };
                using var proc=Process.Start(start);
                if(!proc.WaitForExit(20000))proc.Kill();
                else {
                    string answer=proc.StandardOutput.ReadToEnd().Trim();
                    if(answer is "saved" or "unsaved" or "login" or "unknown")result=answer;
                }
            }catch(Exception e){Log.Error("Library lookup: "+e.GetType().Name);}
            lock(gate){
                libraryBusy=false;
                if(timer==null || generation!=version || state.Uri!=uri)return;
                state=state with {Saved=result};
                checkAfter=Environment.TickCount64+(result=="login"?10000:45000);
            }
            Refresh("1");
        });
    }
    void Request(string action,Player track=null){
        int version,restore;Player shown;
        lock(gate){
            if(timer==null)return;
            if(action=="like" && !OperatingSystem.IsWindows()){Library(true);return;}
            if(action=="like" && (state.Title=="-" || track!=null && (state.Title!=track.Title || state.Artist!=track.Artist || state.Artwork!=track.Artwork)))return;
            shown=state;
            if(busy){if(action!="status" && pending.Count<11)pending.Enqueue((action,shown));return;}
            if(action=="cycle"){
                if(state.Mode=="N/A")return;
                action=state.Cycle;
            }
            busy=true;version=generation;restore=lastVolume;
        }
        ThreadPool.QueueUserWorkItem(_=>{
            Player next;
            try{
                var start=new ProcessStartInfo(Path.Combine(Root,OperatingSystem.IsWindows()?"SpotifyControl.exe":"SpotifyControl")){UseShellExecute=false,RedirectStandardOutput=true,StandardOutputEncoding=System.Text.Encoding.UTF8,CreateNoWindow=true};
                if(action=="like"){
                    if(!shown.Front){
                        start.ArgumentList.Add("open");
                        using var launch=Process.Start(start);
                        if(!launch.WaitForExit(2500))throw new TimeoutException();
                        start.ArgumentList.Clear();
                    }
                    start.ArgumentList.Add("status");
                }
                else if(action=="access"){start.ArgumentList.Add("status");start.ArgumentList.Add("--request-access");}
                else start.ArgumentList.Add(action);
                if(action=="unmute")start.ArgumentList.Add(restore.ToString());
                using var proc=Process.Start(start);
                if(!proc.WaitForExit(action=="access"?65000:9500)){proc.Kill();throw new TimeoutException();}
                next=Player.Parse(proc.StandardOutput.ReadToEnd());
                if(action=="like" && next.CanLike(shown)){
                    bool valid;
                    lock(gate)valid=version==generation && timer!=null;
                    if(valid){
                        var file=Path.Combine(Root,OperatingSystem.IsWindows()?"KeyAction.exe":"KeyAction");
                        using var key=Process.Start(new ProcessStartInfo(file,"like"){UseShellExecute=false,CreateNoWindow=true});
                        if(!key.WaitForExit(1500))key.Kill();
                        else if(key.ExitCode!=0)Log.Error("Spotify heart requires focus and input access");
                    }
                }
            }catch{next=Player.Empty with {Result="failed"};}
            bool changed=false,entry=false;
            lock(gate){
                busy=false;
                if(version==generation){
                    if(action is "shuffle" or "repeat"){
                        preserveUntil=Environment.TickCount64+3500;
                        timer.Change(350,1500);
                    }
                    // Spotify can drop metadata for several polls while rebuilding the queue.
                    if(Environment.TickCount64<preserveUntil && action is "status" or "shuffle" or "repeat")
                        next=state.AfterMode(next);
                    else preserveUntil=0;
                    if(next.VolumePercent is int level && level>0)lastVolume=level;
                    if(next.Uri!=state.Uri)checkAfter=0;
                    else if(next.Uri!=null)next=next with {Saved=state.Saved};
                    entry=state.Progress!=next.Progress || state.Artwork!=next.Artwork;
                    changed=(state with {Progress=next.Progress})!=next;
                    if(next.Title!=state.Title || next.Artist!=state.Artist)frame=0;
                    if(action is "next" or "previous")timer.Change(350,1500);
                    if(!next.Front && next.Result=="ok")appVolume=false;
                    state=next;
                    Library(false);
                    if(cover.Request(next.Artwork,Environment.TickCount64))FetchCover(next.Artwork,cover.Version);
                }
                while(!busy && pending.Count>0){var item=pending.Dequeue();Request(item.Action,item.Track);}
                if(!busy && version!=generation)Request("status");
            }
            if(entry)EntryChanged();
            if(changed || entry)Refresh();
        });
    }
    void FetchCover(string key,int version){
        ThreadPool.QueueUserWorkItem(_=>{
            byte[] png=null;
            try{
                var start=new ProcessStartInfo(Path.Combine(Root,OperatingSystem.IsWindows()?"SpotifyControl.exe":"SpotifyControl"),"artwork"){
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
                };
                using var proc=Process.Start(start);
                proc.StandardInput.WriteLine(key);
                proc.StandardInput.Close();
                // Read concurrently so a complete PNG can exceed the pipe buffer.
                var buf=new byte[1024*1024+1];
                var read=proc.StandardOutput.BaseStream.ReadAtLeastAsync(buf,buf.Length,throwOnEndOfStream:false);
                if(!proc.WaitForExit(7000)){proc.Kill();throw new TimeoutException();}
                int count=read.AsTask().GetAwaiter().GetResult();
                if(proc.ExitCode==0 && count>0 && count<buf.Length)png=buf[..count];
            }catch{ /* Track text remains usable offline. Retry on a later poll. */ }
            bool changed;
            lock(gate){
                changed=cover.Complete(version,png,Environment.TickCount64);
                if(changed){
                    if(active || state.Front)swap.Change(0,65);
                    else cover.Finish();
                }
            }
            if(changed){EntryChanged();Refresh();}
        });
    }
    void Refresh(string only=null){
        if(active && only!=null)CommandImageChanged(only);
        else if(active){
            CommandImageChanged("back");
            for(int i=0;i<8;i++)CommandImageChanged(i.ToString());
        }
        Updated?.Invoke(only);
    }
    internal static string Marquee(string title,int tick){
        const int width=9;
        var indexes=System.Globalization.StringInfo.ParseCombiningCharacters(title);
        if(indexes.Length<=width)return title;
        int distance=indexes.Length-width;
        int start=Math.Clamp(tick%(distance+9)-4,0,distance);
        return title[indexes[start]..(start==distance?title.Length:indexes[start+width])];
    }
    static readonly string[] overlays={"Back","Shuffle","Repeat","Previous","Play","Next","Rewind","Volume","Forward"};
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,byte[]> icons=new();
    static byte[] Icon(string name)=>icons.GetOrAdd(name,n=>File.ReadAllBytes(Path.Combine(Root,"keys",n+".png")));
    // The title can scroll without moving or resampling the background.
    // Old and new covers can coexist during a swap without invalidating one another.
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[],Grid> grids=new();
    sealed class Grid {
        internal readonly Dictionary<int,byte[][]> Tiles=new();
        internal readonly bool Light;
        internal Grid(byte[] image){Light=Sample(image);}
    }
    internal static bool LightDisc(int red,int green,int blue){
        static double Linear(int channel){
            double c=channel/255d;
            return c<=.04045?c/12.92:Math.Pow((c+.055)/1.055,2.4);
        }
        return .2126*Linear(red)+.7152*Linear(green)+.0722*Linear(blue)<.18;
    }
    static bool Sample(byte[] png){
        using var sample=new BitmapBuilder(72,72);
        sample.DrawImage(png,0,0,72,72,BitmapRotation.None);
        var data=sample.ToArray(BitmapImageFormat.Rgb888);
        int red=0,green=0,blue=0,count=0;
        for(int y=29;y<=43;y++)for(int x=29;x<=43;x++){
            if((x-36)*(x-36)+(y-36)*(y-36)>49)continue;
            int k=(y*72+x)*3;
            red+=data[k];green+=data[k+1];blue+=data[k+2];count++;
        }
        return LightDisc(red/count,green/count,blue/count);
    }
    static byte[] Tile(byte[] image,int slot,int w,out bool light){
        var cached=grids.GetValue(image,png=>new Grid(png));
        light=cached.Light;
        lock(cached){
            if(!cached.Tiles.TryGetValue(w,out var cells)){
                using var grid=new BitmapBuilder(3*w,3*w);
                grid.DrawImage(image,0,0,3*w,3*w,BitmapRotation.None);
                cells=Enumerable.Range(0,9).Select(i=>grid.ToArray(BitmapImageFormat.Png,i%3*w,i/3*w,w,w)).ToArray();
                cached.Tiles[w]=cells;
            }
            return cells[slot];
        }
    }
    internal static BitmapImage Draw(int i,Player s,PluginImageSize size,byte[] artwork,int tick,bool panel=false){
        using var b=new BitmapBuilder(size);int w=b.Width,h=b.Height;
        b.Clear(0xff080b13u);
        bool light=true;
        if(artwork!=null){
            int slot=i+1;
            b.DrawImage(Tile(artwork,slot,w,out light),0,0,w,h,BitmapRotation.None);
            b.FillRectangle(0,0,w,h,BitmapColor.FromArgb(0x62030910));
        }
        if(panel && i!=3){
            string control=VolumeIcon(i,s.VolumePercent);
            if(control!=null)b.DrawImage(Icon(control),0,0,w,h,BitmapRotation.None);
            return b.ToImage();
        }
        if(i==0){
            if(s.Mode=="N/A")return b.ToImage();
            string icon=s.Mode=="Off" && s.Shuffle=="-"?"Repeat":s.Mode;
            b.DrawImage(Icon("Mode"+icon),0,0,w,h,BitmapRotation.None);
            if(s.Mode=="Off" && s.Shuffle=="-")b.FillRectangle(0,0,w,h,BitmapColor.FromArgb(0x88030910));
        }else if(i==1){
            b.FillRectangle(0,0,w,h,BitmapColor.FromArgb(0x66050b10));
            if(s.Saved is "login" or "pending" or "error"){
                string hint=s.Saved=="login"?"Sign in":s.Saved=="pending"?"…":"Retry";
                b.DrawText(hint,0,0,w,h*35/100,BitmapColor.White,fontSize:w/7);
            }else if(s.Uri!=null || OperatingSystem.IsWindows()){
                string badge=s.Saved=="saved"?"Saved":s.Saved=="unsaved"?"Add":"Heart";
                b.DrawImage(Icon("Library"+badge),0,0,w,h,BitmapRotation.None);
            }
            b.DrawText(Marquee(s.Title=="-"?"Spotify":s.Title,tick),0,h*32/100,w,h/3,BitmapColor.White,fontSize:w/7);
            b.DrawText(Marquee(s.Artist=="-"?"":s.Artist,tick),0,h*61/100,w,h/3,BitmapColor.FromRgb(0xc8ecde),fontSize:w/8);
        }else if(i==3 && !panel){
            if(s.Result=="access" || s.Result=="closed")return Key(s.Result=="access"?"Access":"Spotify",size);
            b.DrawImage(Icon((s.Playing?"OverPause":"OverPlay")+(light?"Light":"")),0,0,w,h,BitmapRotation.None);
        }else if(panel || i==6){
            int? level=s.VolumePercent;
            int y=h/2, radius=panel?w*34/100:w*23/100;
            float weight=panel?w/16f:w/29f;
            if(panel)b.FillCircle(w/2,y,w*.414f,BitmapColor.FromArgb(0x99050911));
            var on=BitmapColor.White;
            var off=BitmapColor.FromArgb(panel?0x54ffffffu:0x60ffffffu);
            for(int j=0;j<10;j++){
                var start=-88+j*36;
                var fill=Math.Clamp(level.GetValueOrDefault()-j*10,0,10);
                b.DrawArc(w/2,y,radius,start,panel?32:36,off,weight);
                if(fill>0)b.DrawArc(w/2,y,radius,start,fill*(panel?3.2f:3.6f),on,weight);
            }
            b.DrawText(level.HasValue?level+"%":"--",0,0,w,2*y,BitmapColor.White,fontSize:panel?(level==100?w/6:w/5):(level==100?w/8:w/6));

        }else{
            b.DrawImage(Icon("Over"+overlays[i+1]),0,0,w,h,BitmapRotation.None);
        }
        if(!panel && i is >=2 and <=4 && s.Progress is int progress)
            ProgressLine(b,Segment(progress,i-2));
        return b.ToImage();
    }
    internal static int Segment(int progress,int column)=>Math.Clamp(progress*3-column*1000,0,1000);
    static void ProgressLine(BitmapBuilder b,int progress){
        int height=Math.Max(3,b.Height/24),y=b.Height-height-2;
        b.FillRectangle(0,y,b.Width,height,BitmapColor.FromArgb(0xda081310));
        if(progress>0)b.FillRectangle(0,y,Math.Max(1,b.Width*progress/1000),height,BitmapColor.FromRgb(0x56ff99));
    }
    static BitmapImage Key(string name,PluginImageSize size){
        using var b=new BitmapBuilder(size);
        b.Clear(0xff080b13u);
        if(name!=null)b.DrawImage(File.ReadAllBytes(Path.Combine(Root,"keys",name+".png")),0,0,b.Width,b.Height,BitmapRotation.None);
        return b.ToImage();
    }
    public override BitmapImage GetButtonImage(PluginImageSize size){
        Player value;byte[] image;
        lock(gate){value=state;image=cover.Pixels??cover.At(4);}
        if(image==null || !value.Playing)return Key("Cover",size);
        using var b=new BitmapBuilder(size);
        b.DrawImage(image,0,0,b.Width,b.Height,BitmapRotation.None);
        if(value.Progress is int progress)ProgressLine(b,progress);
        return b.ToImage();
    }
    public override BitmapImage GetCommandImage(string p,PluginImageSize size)=>Image(p,size,false);
    internal BitmapImage Image(string p,PluginImageSize size,bool app){
        int i=-1;
        if(p!="back" && (!int.TryParse(p,out i)||i<0||i>7))return null;
        Player value;byte[] image;
        bool detail;int tick;
        lock(gate){value=state;image=cover.At(i+1);detail=app?appVolume:volumeView;tick=frame;}
        return Draw(i,value,size,image,tick,detail);
    }
    internal static string VolumeIcon(int i,int? level)=>i switch {
        -1=>"VolumeBack",
        _ when !level.HasValue=>null,
        2=>"VolumeDown",4=>"VolumeUp",6=>level==0?"VolumeUnmute":"VolumeMute",_=>null
    };
}

// Direct app-profile keys use the same playback snapshot as the Dev Desk folder.
public abstract class PlaybackKey : PluginDynamicCommand {
    readonly string slot;
    protected PlaybackKey(string id,string name):base(name,name,"Playback"){slot=id;}
    void Refresh(string only){if((only==null || slot==only) && IsInitialized)ActionImageChanged();}
    protected override bool OnLoad(){Music.Updated+=Refresh;return true;}
    protected override bool OnUnload(){Music.Updated-=Refresh;return true;}
    protected override void RunCommand(string p)=>Music.Current?.Press(slot,true);
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size)=>Music.Current?.Image(slot,size,true);
}
public sealed class AppBack : PlaybackKey {public AppBack():base("back","Back"){}}
public sealed class AppShuffle : PlaybackKey {public AppShuffle():base("0","Playback mode"){}}
public sealed class AppRepeat : PlaybackKey {public AppRepeat():base("1","Like or unlike track"){}}
public sealed class AppPrevious : PlaybackKey {public AppPrevious():base("2","Previous"){}}
public sealed class AppTrack : PlaybackKey {public AppTrack():base("3","Play or pause"){}}
public sealed class AppNext : PlaybackKey {public AppNext():base("4","Next"){}}
public sealed class AppRewind : PlaybackKey {public AppRewind():base("5","Back 15s"){}}
public sealed class AppVolume : PlaybackKey {public AppVolume():base("6","Volume"){}}
public sealed class AppForward : PlaybackKey {public AppForward():base("7","Forward 15s"){}}
