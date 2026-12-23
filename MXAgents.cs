using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Loupedeck;

namespace Loupedeck.MXAgentsPlugin;

public sealed class MXAgentsPlugin : Plugin {
    public override bool HasNoApplication => true;
    public override bool UsesApplicationApiOnly => true;
    internal void FolderChanged(string name)=>OnActionImageChanged("#DynamicFolder",name);
    public override void Load() {}
    public override void Unload() {}
}

internal record Session(string App, string Id, string Status, string Label, string Folder, string Route, string Scope="Other", string Parent="-",long Started=0,int Context=-1,string Model="-",string Mode="-",string Effort="-",string Permission="-") {
    public string Short => Id.Length>=8 ? Id.Substring(Id.Length-4,4).ToUpperInvariant() : "";
    public static Session[] Read()=>Parse(Local.Python("sessions.py",null));
    public static Session[] Parse(string data)=>data.Split('\n',StringSplitOptions.RemoveEmptyEntries)
        .Select(line=>line.Split('\t')).Where(v=>v.Length is 13 or 14)
        .Select(v=>new Session(v[0],v[1],v[2],v[3],v[4],v[5],v[6],v[7],
            long.TryParse(v[8],out long started)?started:0,int.TryParse(v[9],out int used)?used:-1,v[10],v[11],v[12],v.Length==14?v[13]:"-")).ToArray();
}
internal static class Companion {
    internal record Event(string provider,string id,string status,double time,string parent=null);
    internal record Snapshot(double time,Event[] events);
    static readonly string file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".mx-keypad","live.json");
    internal static Session[] Read(Session[] source)=>Read(source,out _);
    internal static Session[] Read(Session[] source,out bool connected){
        connected=false;
        try{
            var info=new FileInfo(file);
            if(!info.Exists || info.Length>196608 || info.LinkTarget!=null)return source;
            using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            var snapshot=System.Text.Json.JsonSerializer.Deserialize<Snapshot>(stream);
            double now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/1000d;
            connected=snapshot?.events!=null && snapshot.events.Length<=256 && now-snapshot.time is >= -5 and <=15;
            return Merge(source,snapshot,now);
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){return source;}
    }
    internal static Session[] Merge(Session[] source,Snapshot snapshot,double now){
        if(snapshot?.events==null || snapshot.events.Length>256 || now-snapshot.time is < -5 or > 15)return source;
        var rows=source.ToDictionary(s=>s.Id);
        // Match by provider and ID only. A signal cannot supply paths, launch URLs or workspace ownership.
        foreach(var item in snapshot.events.OrderBy(e=>e?.parent!=null)){
            if(item==null || item.provider is not ("Codex" or "Claude" or "ChatGPT") ||
               item.status is not ("Running" or "Idle" or "Input") || item.id==null ||
               now-item.time is < -5 or > 900)continue;
            bool desktop=item.id=="desktop";
            bool providerId=item.provider=="Codex" && (item.id.StartsWith("thr_",StringComparison.Ordinal) || item.parent!=null)
                && item.id.Length is >=1 and <=84 && item.id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            if(!desktop && ((!Guid.TryParseExact(item.id,"D",out _) && !providerId) || item.provider=="ChatGPT"))continue;
            if(!desktop && rows.TryGetValue(item.id,out var known)){
                if(known.App==item.provider && (item.status!="Idle" || now-item.time<8))
                    rows[item.id]=known with {Status=item.status};
                continue;
            }
            if(item.status=="Idle")continue;
            string id="mx-"+item.provider+"-"+item.id;
            var scope="Other";
            string parent="-";
            if(item.parent!=null){
                if(!rows.TryGetValue(item.parent,out var owner) && !rows.TryGetValue("mx-"+item.provider+"-"+item.parent,out owner))continue;
                if(owner.App!=item.provider)continue;
                parent=owner.Id;scope=owner.Scope;
            }
            rows.TryAdd(id,new Session(item.provider,id,item.status,desktop?item.provider:item.provider+" "+item.id[Math.Max(0,item.id.Length-4)..],
                "","",scope,parent));
        }
        return rows.Values.OrderByDescending(s=>s.Status=="Input").ToArray();
    }
}

internal record Key(string Top, string Main, string Bottom, uint Color, string Ring="");
internal class Screen {
    public Session[] Items=Array.Empty<Session>();
    public int Page;
    internal int Polling;
    public string Selected;
    public bool Loaded;
    public string Scope="All";
    public bool FromMenu;
    public static readonly string[] Scopes={"All","Workspace1","Workspace2"};
    Session[] raw=Array.Empty<Session>();
    Session[] library=Array.Empty<Session>();
    Session pinned;
    // null = live agents, empty = provider picker, otherwise the provider's list.
    public string Provider {get;private set;}
    public bool Archived {get;private set;}
    public int Version {get;private set;}
    public bool HasParent=>Selected!=null || Page>0 || Provider!=null;
    public bool Changing {get;private set;}
    bool loading,loadFailed;
    string note="",armedId;
    long armedUntil;
    public bool Armed(long now)=>armedId!=null && armedId==Selected && now<armedUntil;
    void ClearAction(){armedId=null;note="";Changing=false;}
    Dictionary<string,Session> visible=new();
    ILookup<string,Session> byParent=Array.Empty<Session>().ToLookup(s=>s.Parent);
    readonly Stack<(string id,int offset)> history=new();
    Session[] children=Array.Empty<Session>();
    int childPage;
    int Reserved=>Provider==null?(FromMenu?1:2):0;
    public int Pages => Math.Max(1,(Items.Length+5+Reserved)/6);
    public int ChildPages => Math.Max(1,(children.Length+1)/2);
    public Session Detail => Selected!=null && visible.TryGetValue(Selected,out var s) ? s :
        Selected!=null && pinned?.Id==Selected ? pinned with {Status=pinned.Status=="Archived"?"Archived":"Idle"} : null;
    public Session At(int i) {
        if(Provider=="" || i<0 || i>=6)return null;
        if(Page==0 && Reserved>0 && i>=4){
            if(i==4 || !FromMenu)return null;
            return Items.ElementAtOrDefault(4);
        }
        return Items.ElementAtOrDefault(6*Page+i-(Page>0?Reserved:0));
    }
    public Session Shown(int i) {
        if(Selected==null)return i>=0 && i<6 ? At(i) : null;
        if(i<2 || i>3 || Detail==null)return null;
        return children.Length==0 ? (i==3?Detail:null) : children.ElementAtOrDefault(2*childPage+i-2);
    }
    internal const uint Mint=0x55ebbe, Blue=0x75bcff, Lilac=0xc6a0ff, Orange=0xffc26b, Dim=0x8a9cb5;
    public void Choose(string scope) {
        Scope=scope;Page=0;Selected=null;history.Clear();childPage=0;
        Provider=null;pinned=null;Version++;ClearAction();
        Rebuild();
    }
    void List(string app,bool archived=false){
        Provider=app;Archived=archived;Version++;Page=0;Selected=null;
        library=Array.Empty<Session>();loading=!string.IsNullOrEmpty(app);
        loadFailed=false;pinned=null;ClearAction();Rebuild();
    }
    public void Listed(int version,Session[] data){
        if(version!=Version || !loading)return;
        loading=false;loadFailed=data==null;
        library=(data??Array.Empty<Session>()).Where(s=>s.App==Provider && s.Parent=="-" &&
            (s.Status=="Archived")==Archived).ToArray();
        Rebuild();
    }
    public bool Current(Session[] data)=>Loaded && raw.SequenceEqual(data);
    public void Replace(Session[] data) {
        raw=data;Loaded=true;Rebuild();
    }
    void Rebuild(){
        bool Allowed(Session s)=>Scope=="All" || s.Scope==Scope || s.Status=="Offline";
        var live=raw.Where(Allowed).ToDictionary(s=>s.Id);
        visible=Provider==null?live:new Dictionary<string,Session>();
        if(Provider!=null){
            foreach(var entry in library.Where(Allowed)){
                visible[entry.Id]=!Archived && live.TryGetValue(entry.Id,out var active) && active.App==Provider?active:entry;
            }
            if(!Archived && Provider!="")
                foreach(var child in live.Values.Where(s=>s.App==Provider && s.Parent!="-"))
                    visible.TryAdd(child.Id,child);
        }
        // Bubble attention up to the parent without duplicating child keys.
        foreach(var s in visible.Values.Where(s=>s.Status=="Input").ToArray()){
            string key=s.Parent;
            while(visible.TryGetValue(key,out var p) && p.Status!="Input"){
                visible[key]=p with {Status="Input"};key=p.Parent;
            }
        }
        byParent=visible.Values.OrderByDescending(s=>Provider==null && s.Status=="Input").ToLookup(s=>s.Parent);
        Items=byParent["-"].ToArray();Page=Math.Min(Page,Pages-1);
        UpdateChildren();
    }
    void UpdateChildren(){
        children=Detail==null?Array.Empty<Session>():byParent[Selected].ToArray();
        childPage=Math.Min(childPage,ChildPages-1);
    }
    static string Ring(IEnumerable<Session> agents)=>new string(agents.Select(a=>a.Status switch{"Input"=>'!',"Running"=>'+',_=>'.'}).ToArray());
    Key Tile(Session s){
        var peers=Selected==null?Items:children;
        var label=peers.Count(x=>x.Label==s.Label)>1?s.Label+" "+s.Short:s.Label;
        return new Key(s.App+" "+s.Short,label,s.Status,
            s.Status switch {"Input"=>Orange,"Running"=>Mint,"Offline"=>0xff847b,"Stale"=>0xff847b,_=>Dim},Ring(byParent[s.Id]));
    }
    internal static string Elapsed(long started,long now){
        if(started<=0 || started>now)return "—";
        var d=TimeSpan.FromSeconds(now-started);
        return d.Days>0?$"{d.Days}d {d.Hours}h":d.Hours>0?$"{d.Hours}h {d.Minutes}m":d.Minutes>0?$"{d.Minutes}m":$"{d.Seconds}s";
    }
    public Key KeyAt(int i) {
        if(Provider=="")return i is 0 or 1 or 3 or 4
            ?new Key("Library",i<3?"Codex":"Claude",i%3==0?"Recent":"Archived",Blue):null;
        var shown=Shown(i);
        if(shown!=null)return Tile(shown);
        if(Selected!=null){
            var selected=Detail;
            if(selected==null)return i==3?new Key("","Ended","",Dim):null;
            if(i==4 && CanArchive){
                if(note!="")return new Key("Metric",note,selected.App,note is "Archived" or "Restored"?Mint:Orange);
                return new Key("Art",Armed(Environment.TickCount64)?"Confirm":selected.Status=="Archived"?"Unarchive":"Archive","",Orange);
            }
            if(i==5)return new Key("Metric",Elapsed(selected.Started,DateTimeOffset.UtcNow.ToUnixTimeSeconds()),"Elapsed",Blue);
            if(i==6)return new Key("Count",children.Length.ToString(),ChildPages>1?$"Next {childPage+1}/{ChildPages}":"Agents",Mint,Ring(children));
            if(i==7)return new Key("Metric",selected.Context<0?"Pending":selected.Context+"%","Context",Lilac);
            if(i==0 && CanOpen)return new Key(selected.Parent=="-"?"Session":"Parent","Open chat",selected.App,selected.Status=="Input"?Orange:Mint);
            if(i==1 && Local.Project(selected.Folder))return new Key("Project","Folder",OperatingSystem.IsWindows()?"Explorer":"Finder",Blue);
            
            return null;
        }
        if(Provider==null && Page==0 && i==4)return new Key("Art","Chats","",Blue);
        if(Provider==null && !FromMenu && Page==0 && i is 5 or 6)return new Key("Open",i==5?"Codex":"Claude","App",Lilac);
        if(i==6 && Page>0)return new Key("","Prev","",Blue);
        if(i==7 && Page+1<Pages)return new Key("Pages","Next",$"{Page+1}/{Pages}",Blue);
        if(i==3 && Items.Length==0)return new Key("",Provider==null?(Loaded?"No agents":"Loading"):
            loading?"Loading":loadFailed?"Unavailable":"No chats","",Dim);
        return null;
    }
    public bool CanArchive=>Detail?.Id.StartsWith("mx-")==false && (!OperatingSystem.IsWindows() || Detail?.App=="Codex") && Detail is {Parent:"-",App:"Codex" or "Claude"};
    // Opening archived chats can itself resume work. Require explicit restore first.
    bool CanOpen=>Detail!=null && Detail.Status!="Archived" && note!="Archived" &&
        (Detail.Route.StartsWith("codex://threads/")||Detail.Route.StartsWith("claude://code/continue?session=local_"));
    public (string op,string id) ArchivePress(long now){
        if(!CanArchive || Changing || note is "Archived" or "Restored")return ("","");
        note="";
        if(!Armed(now)){
            armedId=Selected;armedUntil=now+5000;
            return ("","");
        }
        armedId=null;Changing=true;note="Working";Version++;
        return (Detail.Status=="Archived"?"unarchive":"archive",Selected);
    }
    public void Receipt(string id,string op,string result){
        if(!Changing || Selected!=id)return;
        Changing=false;
        note=result switch{"ok"=>op=="archive"?"Archived":"Restored","busy"=>"Busy",
            "changed"=>"Changed","check" or "requested"=>"Check app",_=>"Failed"};
        if(result=="ok"){
            library=library.Where(s=>s.Id!=id).ToArray();
            raw=raw.Where(s=>s.Id!=id).ToArray();
            // Keep the receipt on the selected tile until the user goes Back.
            if(pinned!=null)pinned=pinned with{Status=op=="archive"?"Archived":"Idle"};
            Rebuild();
        }
    }
    public void Up(){
        armedId=null;
        if(childPage>0){childPage--;return;}
        ClearAction();
        if(Selected==null){
            if(Page>0){Page--;return;}
            if(Provider!=null)List(Provider==""?null:"");
            return;
        }
        (Selected,childPage)=history.Count==0?(null,0):history.Pop();
        if(Selected==null)pinned=null;
        Rebuild();
    }
    public (string,string) Press(int i) {
        if(Changing)return ("","");
        armedId=null;
        if(Provider==""){
            if(i is 0 or 1 or 3 or 4){
                List(i<3?"Codex":"Claude",i%3==1);
                return ("list",Provider);
            }
            return ("","");
        }
        if(Selected==null){
            if(Provider==null && Page==0 && i==4){List("");return ("","");}
            if(Provider==null && !FromMenu && Page==0 && i is 5 or 6)return ("app",OperatingSystem.IsWindows()?(i==5?"codex://":"claude://"):(i==5?"/Applications/ChatGPT.app":"/Applications/Claude.app"));
            if(i==6)Page=Math.Max(0,Page-1);
            else if(i==7)Page=Math.Min(Pages-1,Page+1);
            else if(Shown(i) is Session root && root.Status!="Offline"){
                if(root.Id.StartsWith("mx-") && root.Id.EndsWith("-desktop"))
                    return ("app",OperatingSystem.IsWindows()?(root.App=="Claude"?"claude://":root.App=="ChatGPT"?"chatgpt://":"codex://"):
                        root.App=="Claude"?"/Applications/Claude.app":"/Applications/ChatGPT.app");
                pinned=root;Selected=root.Id;childPage=0;UpdateChildren();
            }
        }else{
            var session=Detail;
            if(session!=null) {
                if(i==6)childPage=(childPage+1)%ChildPages;
                if(i>=2 && i<=3 && children.Length!=0 && Shown(i) is Session child){
                    history.Push((Selected,childPage));Selected=child.Id;childPage=0;UpdateChildren();
                }
                if(i==0 && CanOpen)return ("show",session.Route);
                if(i==1 && Local.Project(session.Folder))return ("folder",session.Folder);
                
            }
        }
        return ("","");
    }
}
public sealed class Agents : WorkspaceFolder {public Agents():base(null){}}
public sealed class Workspace1 : WorkspaceFolder {public Workspace1():base("Workspace1"){}}
public sealed class Workspace2 : WorkspaceFolder {public Workspace2():base("Workspace2"){}}

internal sealed class Menu {
    internal readonly string[][] Buttons=Enumerable.Range(0,16).Select(_=>new[]{"","",""}).ToArray();
    internal readonly string Title;
    internal readonly byte[] Icon;

    internal Menu(string scope){
        int slot=scope=="Workspace1"?1:2;
        Title=$"Workspace {slot}";
        var row=Settings.Read("owners.txt",2)[slot-1].Split('\t');
        string owner=row[0];
        if(!System.Text.RegularExpressions.Regex.IsMatch(owner,@"\A"+Settings.OwnerPattern+@"\z"))return;
        Title=row.Length>1 && row[1].Length is >0 and <=32 && !row[1].Any(char.IsControl)?row[1]:owner;
        Icon=ReadIcon(Path.Combine(Settings.Root,$"workspace{slot}.png"));
        Buttons[0]=new[]{"","Agents","agents"};
        string pulls="https://github.com/pulls?q=is%3Aopen+is%3Apr+org%3A"+owner;
        Buttons[1]=new[]{"","My PRs",pulls+"+author%3A%40me"};
        Buttons[2]=new[]{"","Reviews",pulls+"+review-requested%3A%40me"};
        int index=3;
        foreach(var wf in Workflow.All){
            if(wf==null || !wf.Repo.StartsWith(owner+"/",StringComparison.OrdinalIgnoreCase))continue;
            Buttons[index++]=new[]{"CI",wf.Title,wf.Link};
        }
    }
    static byte[] ReadIcon(string path){
        try{
            if(new FileInfo(path).Length is <33 or >1048576)return null;
            var data=File.ReadAllBytes(path);
            if(!data.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82}))return null;
            for(int i=16;i<=20;i+=4)
                if(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i,4)) is <1 or >1024)return null;
            return data;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }
}

public abstract class WorkspaceFolder : PluginDynamicFolder {
    readonly object gate=new object();
    readonly string scope;
    static readonly string Root=Local.Root;

    Screen view=new Screen();
    Menu menu;
    int panel;
    Timer timer, animation, expiry;
    Session[] baseline=Array.Empty<Session>();
    long nextSample;
    int frame, animating;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,byte[]> sprites=new();
    static byte[] Sprite(string name)=>sprites.GetOrAdd(name,n=>File.ReadAllBytes(Path.Combine(Root,"faces",n+".png")));
    void Animate(object owner){
        if(Interlocked.Exchange(ref animating,1)!=0)return;
        try{
            int mask=0;
            lock(gate){
                if(owner!=view || animation==null || panel>=0)return;
                frame=(frame+1)&0x3fffffff;
                for(int i=0;i<6;i++)if(view.Shown(i) is Session s && (s.Status is "Running" or "Idle" || view.KeyAt(i).Main.Length>9))mask|=1<<i;
                if(view.Detail!=null && frame%4==0)mask|=1<<5;
            }
            for(int i=0;i<6;i++)if((mask&(1<<i))!=0)CommandImageChanged(i.ToString());
        }catch(Exception e){Log.Error("Animation: "+e.GetType().Name);}
        finally{Interlocked.Exchange(ref animating,0);}
    }
    void StopPolling(){timer?.Dispose();timer=null;animation?.Dispose();animation=null;expiry?.Dispose();expiry=null;}
    

    protected WorkspaceFolder(string workspace){
        // Match legacy hosts which consult Navigation before the device-specific method.
#pragma warning disable CS0618
        Navigation=GetNavigationArea(DeviceType.Loupedeck70);
#pragma warning restore CS0618
        scope=workspace;menu=workspace==null?null:new Menu(workspace);DisplayName=menu?.Title??"Agents"; GroupName="Sessions";
        panel=scope==null?-1:0;
    }
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _) => PluginDynamicFolderNavigation.EncoderArea;
    internal static IEnumerable<string> ButtonParameters() =>
        Enumerable.Range(0,8).Select(i=>i.ToString()).Prepend(UpKey);
    internal string[] Parameters(){
        lock(gate)return panel<0?ButtonParameters().ToArray():
            Enumerable.Range(0,menu.Buttons.Skip(8).Any(b=>b[2]!="")?2:1).SelectMany(page=>new[]{UpKey+page}.Concat(Enumerable.Range(0,8).Select(i=>"m"+(8*page+i)))).ToArray();
    }
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _) =>Parameters().Select(p=>CreateCommandName(p));
    internal virtual void LayoutChanged()=>ButtonActionNamesChanged();
    static bool Back(string p)=>p is UpKey or "up0" or "up1";
    static bool Slot(string p,out int index){
        index=-1;
        bool menu=p?.StartsWith("m")==true;
        return int.TryParse(menu?p.Substring(1):p,out index) && index>=0 && index<(menu?16:8);
    }
    internal const string UpKey="up";
    void ResetView(){
        StopPolling();
        view=new Screen{FromMenu=scope!=null};
        view.Choose(scope??"All");
        panel=scope==null?-1:0;
        frame=0;
    }
    public override bool Activate() {
        lock(gate){
            upHeld=false;actionHeld=false;
            ResetView();
            if(scope==null)StartPolling();
        }
        if(scope!=null)LayoutChanged();
        // The host can reuse images from the previous visit for the same nine keys.
        Redraw();
        return true;
    }
    internal virtual void StartPolling(){StopPolling();baseline=Array.Empty<Session>();nextSample=0;timer=new Timer(Refresh,view,0,500);animation=new Timer(Animate,view,250,250);}
    public override bool Deactivate(){
        lock(gate){ResetView();}
        return true;
    }
    internal virtual void ExitFolder()=>Close();
    internal void ReturnHome(){
        lock(gate){ResetView();}
        try{Redraw();}finally{ExitFolder();}
    }
    internal Screen CurrentScreen=>view;
    internal int CurrentPanel=>panel;
    public override bool Unload()=>Deactivate();
    void Refresh(object instance) {
        var screen=(Screen)instance;
        if(Interlocked.Exchange(ref screen.Polling,1)!=0)return;
        try{
            Session[] sample;
            bool due;
            lock(gate){
                if(timer==null || view!=instance)return;
                due=Environment.TickCount64>=nextSample;
                sample=baseline;
            }
            if(due){
                try{sample=Session.Read();}
                catch{sample=new[]{new Session("Reader","error","Offline","Reader","","")};}
                lock(gate){
                    if(timer==null || view!=instance)return;
                    baseline=sample;
                    nextSample=Environment.TickCount64+3000;
                }
            }
            var data=Companion.Read(sample);
            lock(gate) {
                if(timer==null || view!=instance || view.Current(data))return;
                view.Replace(data);
            }
            Redraw();
        }catch(Exception e){Log.Error("Agent display update: "+e.GetType().Name);}
        finally{Interlocked.Exchange(ref screen.Polling,0);}
    }
    internal virtual void Redraw(){
        foreach(string name in Parameters())CommandImageChanged(name);
    }
    // The host Back action
    // closes the entire folder, so the plugin owns the top-left slot.
    bool upHeld,actionHeld;
    internal void GoUp(){
        bool close=false,layout=false;
        lock(gate){
            if(panel>=0)close=true;
            else if(view.HasParent)view.Up();
            else if(scope!=null){
                StopPolling();panel=0;layout=true;
                view.Choose(scope);
            }else close=true;
        }
        if(layout)LayoutChanged();
        if(close)ReturnHome();else Redraw();
    }
    internal virtual void LibraryRequest(Screen screen,string command,string app,string id){
        int version=screen.Version;
        string grouping=screen.Scope;
        bool list=command is "recent" or "archived";
        ThreadPool.QueueUserWorkItem(_=>{
            string result="failed";
            try{
                result=list?Local.Python("library.py",null,command,app,grouping):
                    Local.Python("library.py",null,command,app,id,grouping);
            }catch{}
            try{
                lock(gate){
                    if(screen!=view || panel>=0 || version!=view.Version)return;
                    if(list)view.Listed(version,result.Trim()=="failed"?null:Session.Parse(result));
                    else view.Receipt(id,command,result.Trim());
                }
                Redraw();
            }catch(Exception e){Log.Error("Chat library: "+e.GetType().Name);}
        });
    }
    public override bool ProcessButtonEvent2(string parameter,DeviceButtonEvent2 button) {
        if(parameter=="4"){
            bool detail;
            lock(gate){
                if(button.EventType==DeviceButtonEventType.Release){actionHeld=false;return true;}
                if(button.EventType!=DeviceButtonEventType.Press || actionHeld)return true;
                actionHeld=true;
                if(panel>=0)return true;
                detail=view.Selected!=null;
                if(detail){
                    if(!view.CanArchive || view.Changing)return true;
                    var command=view.ArchivePress(Environment.TickCount64);
                    expiry?.Dispose();
                    if(command.op!="")LibraryRequest(view,command.op,view.Detail.App,command.id);
                    else expiry=new Timer(owner=>{
                        lock(gate){if(owner!=view || panel>=0)return;}
                        try{CommandImageChanged("4");}catch(ObjectDisposedException){}
                    },view,5050,Timeout.Infinite);
                }
            }
            if(detail)Redraw();else RunCommand(parameter);
            return true;
        }
        if(!Back(parameter))return false;
        lock(gate){
            if(button.EventType==DeviceButtonEventType.Release){upHeld=false;return true;}
            if(button.EventType!=DeviceButtonEventType.Press || upHeld)return true;
            upHeld=true;
        }
        GoUp();
        return true;
    }
    public override void RunCommand(string parameter) {
        if(Back(parameter)){GoUp();return;}
        if(!Slot(parameter,out var i))return;
        bool layout=false;
        (string op,string value) result=("","");
        lock(gate){
            if(parameter.StartsWith("m")!=(panel>=0))return;
            if(panel>=0) {
                string route=menu.Buttons[i][2];
                switch(route) {
                    case "agents": layout=true;panel=-1;view.Choose(scope);StartPolling();break;
                    case "more": return;
                    case "back": return;
                    
                    default: if(route.StartsWith("https://github.com/",StringComparison.Ordinal))result=("url",route);break;
                }
            } else {
                // Only distinct physical presses may arm and confirm an archive.
                if(i==4 && view.Selected!=null)return;
                result=view.Press(i);
                if(result.op=="list"){
                    LibraryRequest(view,view.Archived?"archived":"recent",result.value,"");
                    result=("","");
                }
            }
        }
        if(layout)LayoutChanged();
        if(result.op==""){Redraw();return;}
        
        if(result.op=="folder" && !Directory.Exists(result.value))return;
        Local.Open(result.value);
        ReturnHome();
    }
    static BitmapImage Art(string name,PluginImageSize size) {
        using var b=new BitmapBuilder(size);
        b.DrawImage(File.ReadAllBytes(Path.Combine(Root,"keys",name+".png")),0,0,b.Width,b.Height,BitmapRotation.None);
        return b.ToImage();
    }
    public override BitmapImage GetButtonImage(PluginImageSize size){
        if(menu==null)return Art("Agents",size);
        if(menu.Icon!=null){
            try{
                using var b=new BitmapBuilder(size);
                b.Clear(0xff101826u);
                int side=Math.Min(b.Width,b.Height)*2/3;
                b.DrawImage(menu.Icon,(b.Width-side)/2,b.Height/20,side,side,BitmapRotation.None);
                b.DrawText(Marquee(menu.Title,0,11),0,b.Height*73/100,b.Width,b.Height*27/100,BitmapColor.White,fontSize:menu.Title.Length>8?b.Width/8:b.Width/6);
                return b.ToImage();
            }catch(Exception ex){Log.Error("Workspace icon: "+ex.GetType().Name);}
        }
        return Draw(new Key("",Marquee(menu.Title,0,11),"",Screen.Blue),size,0);
    }
    public override BitmapImage GetCommandImage(string parameter, PluginImageSize size) {
        if(Back(parameter))return Art("Back",size);
        if(!Slot(parameter,out var i))return Draw(null,size,0);
        Key key;
        lock(gate){
            if(parameter.StartsWith("m")!=(panel>=0))return Draw(null,size,0);
            if(panel>=0){
                var item=menu.Buttons[i];
                if(item[2]=="")return Draw(null,size,0);
                if(item[0]=="CI")return Draw(new Key("",Marquee(item[1],0),"",Screen.Blue),size,0);
                string image=item[1];
                return Art(image,size);
            }
            key=view.KeyAt(i);
        }
        if(key?.Top=="Art")return Art(key.Main,size);
        return Draw(key,size,Volatile.Read(ref frame),i);
    }
    internal static string Picture(Key k,int frame) {
        if(k==null)return null;
        if(k.Top=="Library")return k.Main;
        if(k.Bottom=="Archived")return "Idle0";
        if(k.Bottom is "Running" or "Idle")return k.Bottom+frame;
        if(k.Bottom is "Input" or "Offline" or "Unknown" or "Stale")return k.Bottom+"0";
        return k.Main switch {
            "No agents" or "No chats"=>"Empty",
            "Open chat"=>"Show",
            "Next" or "Prev" or "Folder"
                or "Codex" or "Claude" or "Loading" or "Ended"=>k.Main,
            _=>"Other"
        };
    }
    internal static string Marquee(string text,int tick,int length=9){
        var pos=StringInfo.ParseCombiningCharacters(text);

        if(pos.Length<=length)return text;
        int travel=pos.Length-length;
        int index=Math.Clamp(tick%(travel+9)-4,0,travel);
        return text.Substring(pos[index],(index==travel?text.Length:pos[index+length])-pos[index]);
    }
    static void CountRing(BitmapBuilder b,string ring,bool small){
        float w=b.Width,x=w*(small?.858f:.5f),y=w*(small?.608f:.355f),r=w*(small?.117f:.25f);
        b.FillCircle(x,y,r+2,BitmapColor.FromRgb(0x101826));
        var count=Math.Max(1,ring.Length);
        for(int j=0;j<96;j++){
            int slot=j*count/96;
            if(count>1 && count<24 && j*count%96<count)continue;
            var col=ring.Length==0?0x354158U:ring[slot]=='!'?Screen.Orange:ring[slot]=='+'?Screen.Mint:Screen.Lilac;
            var a=(float)((j-24)*Math.PI/48);
            b.FillCircle(x+r*MathF.Cos(a),y+r*MathF.Sin(a),Math.Max(1f,w*(small?.014f:.024f)),BitmapColor.FromRgb(col));
        }
        // Centre the cropped ink, independent of the host font's baseline and side bearings.
        var digits=ring.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Select(c=>sprites.GetOrAdd("digit"+c,_=>File.ReadAllBytes(Path.Combine(Root,"keys","Digit"+c+".png")))).ToArray();
        static int Dimension(byte[] png,int offset)=>System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset,4));
        var ratios=digits.Select(png=>(float)Dimension(png,16)/Dimension(png,20)).ToArray();
        int gap=Math.Max(1,(int)MathF.Round(r*.1f));
        int height=Math.Max(1,(int)MathF.Round(MathF.Min(r*1.18f,(r*1.55f-gap*(digits.Length-1))/ratios.Sum())));
        var widths=ratios.Select(v=>Math.Max(1,(int)MathF.Round(v*height))).ToArray();
        int left=(int)MathF.Round(x-(widths.Sum()+gap*(digits.Length-1))*.5f);
        int top=(int)MathF.Round(y-height*.5f);
        for(int i=0;i<digits.Length;i++){
            b.DrawImage(digits[i],left,top,widths[i],height,BitmapRotation.None);
            left+=widths[i]+gap;
        }
    }
    static BitmapImage Draw(Key k,PluginImageSize size,int phase,int index=0) {
        using var b=new BitmapBuilder(size);
        int w=b.Width,h=b.Height;
        b.Clear(0xff101826u);
        if(k==null)return b.ToImage();
        if(k.Top=="Library"){
            b.DrawImage(Sprite(k.Main),w/4,h/10,w/2,h/2,BitmapRotation.None);
            b.DrawText(k.Bottom,0,h*69/100,w,h*29/100,BitmapColor.White,fontSize:w/6);
            return b.ToImage();
        }
        if(k.Top is "Metric" or "Count"){
            if(k.Top=="Count")CountRing(b,k.Ring,false);
            else b.DrawText(k.Main,0,0,w,h*70/100,BitmapColor.FromRgb(k.Color),fontSize:k.Main.Length>7?w/7:k.Main.Length>4?w/5:w/4);
            b.DrawText(k.Bottom,0,h*71/100,w,h*28/100,BitmapColor.White,fontSize:w/6);
            return b.ToImage();
        }
        string sprite=Picture(k,(phase+index)%8);
        bool session=k.Bottom is "Running" or "Input" or "Idle" or "Offline" or "Unknown" or "Stale" or "Archived";
        if(session){
            b.DrawImage(Sprite(sprite),0,0,w,h,BitmapRotation.None);
            string app=k.Top.Split(' ')[0];
            if(app is "Codex" or "Claude" or "ChatGPT")b.DrawImage(Sprite(app=="ChatGPT"?"Codex":app),w/24,h/24,w/5,h/5,BitmapRotation.None);
            if(k.Ring.Length>0)CountRing(b,k.Ring,true);
        }else if(k.Main=="Open chat"){
            b.DrawImage(Sprite(sprite),w/8,h/32,w*3/4,h*7/10,BitmapRotation.None);
        }else{
            b.DrawImage(Sprite(sprite),w/4,h/9,w/2,h/2,BitmapRotation.None);
        }

        bool counter=k.Top=="Children" || k.Top=="Pages";
        int font=counter?w/6:k.Main.Length>10?w/8:k.Main.Length>8?w/7:k.Main.Length>6?w/6:w/5;
        b.DrawText(session?Marquee(k.Main,phase):counter?"Next "+k.Bottom:k.Main,0,h*73/100,w,h*27/100,BitmapColor.White,fontSize:font);
        return b.ToImage();
    }
}
