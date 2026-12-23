using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Loupedeck;
namespace Loupedeck.MXAgentsPlugin;

internal static class Local {
    internal static readonly string Root=OperatingSystem.IsWindows()?Path.GetDirectoryName(typeof(Local).Assembly.Location):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","MXAgents");
    internal static bool Project(string path)=>OperatingSystem.IsWindows()
        ? !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && char.IsAsciiLetter(path[0]) && path[1]==':' && !path.Contains('"')
        : path.StartsWith("/");
    internal static void Open(string target){
        try{
            if(OperatingSystem.IsWindows()){
                if(Project(target)){
                    if(!Directory.Exists(target))return;
                    using var explorer=Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe")){UseShellExecute=false,ArgumentList={target}});
                }else if(Uri.TryCreate(target,UriKind.Absolute,out var uri) && (target=="chatgpt://" || uri.Scheme is "codex" or "claude" ||
                        uri.Scheme=="https" && uri.Host is "github.com" or "chatgpt.com" or "claude.ai")){
                    using var launch=Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});
                }
                return;
            }
            using var proc=Process.Start(new ProcessStartInfo("/usr/bin/open"){UseShellExecute=false,ArgumentList={target}});
        }catch(System.ComponentModel.Win32Exception){}
    }
    static string PythonPath(){
        foreach(string item in (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator)){
            var dir=item.Trim('"');
            if(!Project(dir))continue;
            var python=Path.Combine(dir,"python.exe");
            if(File.Exists(python))return python;
        }
        throw new FileNotFoundException("Python 3 is missing from PATH");
    }
    internal static string Python(string file,string input,params string[] args)=>
        OperatingSystem.IsWindows()
            ? Run(PythonPath(),input,new[]{"-IB","-X","utf8",Path.Combine(Root,file)}.Concat(args).ToArray())
            : Run("/usr/bin/python3",input,new[]{"-IB",Path.Combine(Root,file)}.Concat(args).ToArray());
    internal static string Focus(string input=null,params string[] args)=>Run(Path.Combine(Root,OperatingSystem.IsWindows()?"Focus.exe":"Focus"),input,args);
    internal static string Run(string file,string input,string[] args){
        var start=new ProcessStartInfo(file){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardInput=input!=null};
        start.CreateNoWindow=true;
        start.StandardOutputEncoding=System.Text.Encoding.UTF8;
        if(input!=null)start.StandardInputEncoding=new System.Text.UTF8Encoding(false);
        foreach(string arg in args)start.ArgumentList.Add(arg);
        using var proc=Process.Start(start);
        var task=proc.StandardOutput.ReadToEndAsync();
        if(input!=null){proc.StandardInput.Write(input);proc.StandardInput.Close();}
        if(!proc.WaitForExit(args.Contains("--request-access")?65000:args.Any(a=>Path.GetFileName(a)=="library.py")?18000:args.Any(a=>Path.GetFileName(a)=="ci.py")?16000:4500)){proc.Kill();throw new TimeoutException();}
        if(proc.ExitCode!=0)throw new IOException();
        return task.GetAwaiter().GetResult().Replace("\r\n","\n");
    }
}
internal record Gauge(string Label,string Value,string Foot,uint Color,int Percent=-1);
internal record Dashboard(string App="",string Reference="",Session Chat=null,Gauge Short=null,Gauge Weekly=null,string Warning="",string Approval="",bool Limited=false,string Voice="",bool Connected=false,string AppSignal=""){
    public string VoiceAction(string field){
        if(Limited)return null;
        if(field=="Context" && (Voice.EndsWith("+cancel") || Voice=="cancel"))return "cancel";
        if(field!="Dictate")return null;
        return Voice switch{
            "send" or "send+cancel" or "finish" or "finish+cancel" or "cancel" or "dictating"=>"stop",
            "processing" or "pending"=>null,
            _=>"start"
        };
    }
    internal static readonly string[] Fields={"Model","Mode","Thinking","Approval","Weekly","Context","Dictate"};
    internal static Gauge Quota(string line,long now){
        string[] v=line.Split('\t');
        if(v.Length!=4 || !int.TryParse(v[1],out int pct) || pct<0 || pct>100 || !long.TryParse(v[2],out long reset)
           || !long.TryParse(v[3],out long observed) || (reset>0 && reset<=now))return null;
        long age=now-observed;
        string time=reset<=0?"No reset":reset-now>=86400?$"{(reset-now+86399)/86400}d left":reset-now>=3600?$"{(reset-now+3599)/3600}h left":$"{(reset-now+59)/60}m left";
        if(age>=3600)time=(age>=86400?$"{age/86400}d":$"{age/3600}h")+" old"+(reset>0?" "+time:"");
        return new Gauge(v[0]+" left",pct+"%",time,age>=3600?Screen.Dim:pct<=15?Screen.Orange:Screen.Mint,pct);
    }
    static string Pick(string[] v,int i,string fallback)=>v.Length>i && v[i]!="-"?v[i]:fallback;
    internal static Session Match(string[] v,string rows){
        var matches=Session.Parse(rows);
        if(matches.Length!=1 || matches[0].App!=v[0] || matches[0].Parent!="-")return null;
        var s=matches[0];
        return s with{Model=Pick(v,3,s.Model),Mode=Pick(v,4,s.Mode),Effort=Pick(v,5,s.Effort)};
    }
    internal static int Level(string value)=>value.ToLowerInvariant() switch {
        "off" or "none" or "minimal"=>0,"low"=>25,"medium" or "normal"=>50,"high"=>75,
        "xhigh" or "extra high" or "very high" or "max"=>100,_=>-1
    };
    internal static string ModelLabel(string raw){
        var label=System.Text.RegularExpressions.Regex.Replace(raw.Trim(),@"(?i)^(?:claude|gpt)[ -]+","")
            .Split(" · ")[0].Trim();
        label=System.Text.RegularExpressions.Regex.Replace(label,@"(?i)[ -]+(?:minimal|low|medium|high|xhigh|max)(?: effort)?$","");
        var match=System.Text.RegularExpressions.Regex.Match(label,@"^(\d+(?:\.\d+)?)[ -]+([A-Za-z][A-Za-z -]*)$");
        if(match.Success)label=match.Groups[2].Value+" "+match.Groups[1].Value;
        label=System.Text.RegularExpressions.Regex.Replace(label,@"(?i)^(opus|sonnet|haiku)[ -]+(\d+)[.-](\d+)(?:-\d{8})?(?:\[1m\])?$","$1 $2.$3");
        return string.IsNullOrEmpty(label)?raw:char.ToUpperInvariant(label[0])+label.Substring(1);
    }
    static Gauge Text(string label,string value,uint color,int progress=-1){
        if(string.IsNullOrWhiteSpace(value)||value=="-")return null;
        value=label=="Model"?ModelLabel(value):value.Replace("claude-","").Replace("gpt-","GPT ").Replace("xhigh","XHigh");
        return new Gauge(label,char.ToUpperInvariant(value[0])+value.Substring(1),"",color,progress);
    }
    public Gauge At(string field){
        if(field=="Weekly"){
            var usage=Weekly??Short??new Gauge(App,"Usage","Open",Screen.Mint);
            return AppSignal is "Input" or "Running" ? usage with {Foot="App "+AppSignal,Color=AppSignal=="Input"?Screen.Orange:Screen.Mint} : usage;
        }
        if(field=="Context" && VoiceAction(field)=="cancel")return new Gauge("","Cancel","",Screen.Orange);
        if(field=="Dictate"){
            if(Limited)return new Gauge("Mic","Access","Needed",Screen.Orange);
            if(Warning==field)return new Gauge("Focus","Chat box","Tap mic",Screen.Orange);
            return VoiceAction(field) switch{
                "stop"=>new Gauge("","Dictating","",Screen.Orange),
                "start"=>new Gauge("","Dictate","",Screen.Mint),
                _=>new Gauge("",Voice=="cancel"?"Listening":"Wait","",Screen.Dim)
            };
        }
        if(Warning==field)return field=="Context"?new Gauge("Compact","Unavailable","",Screen.Orange):new Gauge(field,"Use app","",Screen.Orange);

        if(field=="Context" && Limited)return new Gauge("Chat","Access","Needed",Screen.Orange);
        if(Chat==null)return field=="Model" && App=="Codex" && Connected
            ?new Gauge("ChatGPT","Select","Chat",Screen.Dim):null;
        if(field=="Model" && App is "Codex" or "Claude"){
            var model=Text("Model",Chat.Model,Screen.Blue)??new Gauge(App=="Codex"?"ChatGPT":"Claude","Chat","",Screen.Blue);
            return model with {Foot=Chat.Status,Color=Chat.Status=="Input"?Screen.Orange:Chat.Status=="Running"?Screen.Mint:Screen.Blue};
        }
        return field switch {
            "Model"=>Text(field,Chat.Model,Screen.Blue),
            "Mode"=>Text(field,Chat.Mode,Screen.Mint),
            "Approval"=>new Gauge(field,Approval is "" or "-" or "Change permissions" or "Select permission mode" ? Chat.Permission:Approval,"",Screen.Orange),
            "Thinking"=>Text(field,Chat.Effort,Screen.Lilac,Level(Chat.Effort)),
            "Context" when Chat.Context>=0=>new Gauge(field,Chat.Context+"%","Used",Screen.Blue,Chat.Context),
            _=>null
        };
    }
}
internal sealed class ChatStats {
    readonly string[] apps={"Codex","Claude"};
    volatile Dashboard current=new();
    Timer timer;
    int busy,queued;
    long nextRead;
    string quota="",failedRef="",failedKey="";
    long failureEnds;
    string micApp="",micRef="";
    long micSince;
    internal static string MicState(string observed,long elapsed){
        if(observed=="processing" || elapsed<0 || elapsed>300000)return observed;
        if(observed=="" || (elapsed<1600 && observed is "ready" or "draft"))return "dictating";
        return observed;
    }
    void VoicePress(Dashboard saved,string field,string command){
        if(Interlocked.Exchange(ref queued,1)!=0)return;
        ThreadPool.QueueUserWorkItem(_=>{
            try{
                if(!SpinWait.SpinUntil(()=>Interlocked.CompareExchange(ref busy,1,0)==0,2500))return;
                try{
                    if(timer==null || current.App!=saved.App || current.Reference!=saved.Reference || current.VoiceAction(field)!=command)return;
                    var value=command is "start" or "stop"
                        ?Local.Run(Path.Combine(Local.Root,OperatingSystem.IsWindows()?"KeyAction.exe":"KeyAction"),null,new[]{saved.App=="Codex"?"codex-dictate":"claude-dictate"}).Trim()
                        :Local.Focus(saved.Reference==""?"none\n":saved.Reference,"--voice",saved.App,command).Trim();
                    if(value!="ok")throw new IOException();
                    failedKey="";
                    micApp=command=="start"?saved.App:"";
                    micRef=saved.Reference;micSince=Environment.TickCount64;
                    Publish(current with {Voice=command=="start"?"dictating":"pending",Warning=""});
                }catch{
                    failedRef=saved.Reference;failedKey=field;failureEnds=Environment.TickCount64+2000;
                    Publish(current with {Warning=field});
                }finally{Interlocked.Exchange(ref busy,0);}
            }finally{
                Interlocked.Exchange(ref queued,0);
                try{timer?.Change(160,1100);}catch(ObjectDisposedException){}
            }
        });
    }
    public Action<string> Changed;
    public void Start(){timer=new Timer(Update,null,500,2000);}
    public void Stop(){timer?.Dispose();timer=null;}
    public void Press(string p,Plugin plugin=null){
        var saved=current;
        if(p.EndsWith("Weekly")){
            string usage=p=="CodexWeekly"?"https://chatgpt.com/codex/settings/usage":"https://claude.ai/settings/usage";
            Local.Open(usage);
            return;
        }
        if(saved.App=="" || !p.StartsWith(saved.App,StringComparison.Ordinal))return;
        var field=p.Substring(saved.App.Length);
        if(field=="Dictate" && (saved.Limited || saved.VoiceAction(field)=="start") &&
            VoiceConfig.Override(plugin,()=>Local.Focus().StartsWith(saved.App+"\t"+saved.Reference.TrimEnd('\n'),StringComparison.Ordinal)))return;
        if(saved.VoiceAction(field) is string command){VoicePress(saved,field,command);return;}
        string op=field switch{"Mode"=>"--mode","Model"=>"--model","Thinking"=>"--cycle","Approval"=>"--approval","Context" when saved.Chat?.Context>=0 && saved.Voice is "" or "ready"=>"--compact",_=>null};
        if(op!=null && saved.At(field)!=null && saved.Chat!=null && !(field=="Model" && saved.Chat.Model=="-")){
            if(Interlocked.Exchange(ref queued,1)!=0)return;
            ThreadPool.QueueUserWorkItem(_=>{
                try{
                    if(!SpinWait.SpinUntil(()=>Interlocked.CompareExchange(ref busy,1,0)==0,2200))return;
                    try{
                        if(timer==null || current.App!=saved.App || current.Chat?.Id!=saved.Chat?.Id || current.Reference!=saved.Reference)return;
                        if(saved.Chat!=null){
                            var match=Dashboard.Match(new[]{saved.App},Local.Python("sessions.py",saved.Reference,"--focused",saved.App));
                            if(match?.Id!=saved.Chat.Id)return;
                        }
                        var value=Local.Focus(saved.Reference==""?"none\n":saved.Reference,op,saved.App).Trim();
                        if(value.Length==0 || (field=="Context" && value!="ok"))throw new IOException();
                        failedKey="";
                        if(field=="Thinking")Publish(saved with {Chat=saved.Chat with {Effort=value},Warning=""});
                        if(field=="Mode")Publish(saved with {Chat=saved.Chat with {Mode=value},Warning=""});
                        if(field=="Model")Publish(saved with {Chat=saved.Chat with {Model=value},Warning=""});
                    }catch{failedRef=saved.Reference;failedKey=field;failureEnds=Environment.TickCount64+3500;Publish(saved with {Warning=field});}
                    finally{Interlocked.Exchange(ref busy,0);}
                }finally{Interlocked.Exchange(ref queued,0);}
            });
        }else{Interlocked.Exchange(ref nextRead,0);ThreadPool.QueueUserWorkItem(Update);}
    }
    void Publish(Dashboard next){
        var prior=current;
        current=next;
        if(timer==null)return;
        if(prior==next)return;
        foreach(string app in apps)foreach(string field in Dashboard.Fields)
            if((prior.App==app?prior.At(field):null)!=(next.App==app?next.At(field):null))Changed?.Invoke(app+field);
    }
    void Update(object _){
        if(timer==null || Volatile.Read(ref queued)!=0 || Interlocked.CompareExchange(ref busy,1,0)!=0)return;
        try{
            var f=Local.Focus().TrimEnd('\r','\n').Split('\t');
            if(f.Length<2 || !apps.Contains(f[0])){Publish(new());return;}
            var app=f[0];
            string voice="";
            if(f[^1].StartsWith("voice=",StringComparison.Ordinal)){
                voice=f[^1].Substring(6);
                f=f[..^1];
            }
            string reference=f.Length>=3 && f[1] is "title" or "id"?f[1]+"\t"+f[2]+"\n":"";
            if(current.App!=app || current.Reference!=reference){
                Publish(new(app,reference,Voice:voice));
            }
            if(micApp==app && micRef==reference){
                voice=MicState(voice,Environment.TickCount64-micSince);
                if(voice is "draft" or "ready" or "processing")micApp="";
            }
            if(current.Voice!=voice)Publish(current with {Voice=voice});
            if(Environment.TickCount64>=Interlocked.Read(ref nextRead) || quotaApp!=app){
                quota=Local.Python("usage.py",null,app);quotaApp=app;
                Interlocked.Exchange(ref nextRead,Environment.TickCount64+30000);
            }
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var limits=quota.Split('\n').Select(l=>Dashboard.Quota(l,now)).Where(x=>x!=null).ToArray();
            Session s=null;
            if(reference!="")s=Dashboard.Match(f,Local.Python("sessions.py",reference,"--focused",app));
            // Never use an app-level signal to pick a thread or enable actions.
            var feed=Companion.Read(s==null?Array.Empty<Session>():new[]{s},out bool connected);
            if(s!=null)s=feed.First(x=>x.Id==s.Id && x.App==app);
            var appSignal=feed.FirstOrDefault(x=>x.Id=="mx-"+app+"-desktop" ||
                (app=="Codex" && x.Id=="mx-ChatGPT-desktop"))?.Status??"";
            var shortLimit=limits.FirstOrDefault(x=>!x.Label.Contains("d "));
            var weekly=limits.FirstOrDefault(x=>x.Label.Contains("d "));
            if(weekly!=null && shortLimit!=null && now/6%2==1)weekly=shortLimit;
            var next=new Dashboard(app,reference,s,shortLimit,weekly,
                reference==failedRef && failureEnds>Environment.TickCount64?failedKey:"",f.Length>6?f[6]:"",f[1]=="unavailable",voice,connected,appSignal);
            Publish(next);
        }catch{Publish(new());}
        finally{Interlocked.Exchange(ref busy,0);}
    }
    string quotaApp="";
    public BitmapImage Image(string p,PluginImageSize size){
        var state=current;
        return Render(state.App!="" && p!=null && p.StartsWith(state.App,StringComparison.Ordinal)?state.At(p.Substring(state.App.Length)):null,size);
    }
    internal static BitmapImage Render(Gauge g,PluginImageSize size,bool folder=false){
        using var b=new BitmapBuilder(size);
        int w=b.Width,h=b.Height;
        b.Clear(0xff101826u);
        if(g==null)return b.ToImage();
        if(g.Label=="Approval" && g.Value!="Use app"){
            var label=string.IsNullOrWhiteSpace(g.Value) || g.Value=="-"?"Approval":g.Value;
            var iconBytes=File.ReadAllBytes(Path.Combine(Local.Root,"keys","Approval.png"));
            var inkLabel=label.ToLowerInvariant() is "full access" or "bypass permissions"?BitmapColor.FromRgb(Screen.Orange):BitmapColor.White;
            var split=Enumerable.Range(1,label.Length-1).Where(i=>label[i]==' ').OrderBy(i=>Math.Abs(label.Length-2*i)).FirstOrDefault();
            if(label.Length>11 && split>0){
                b.DrawImage(iconBytes,w/10,0,w*8/10,h*8/10,BitmapRotation.None);
                int fontSize=Math.Min(w/6,(int)(w*1.56/Math.Max(split,label.Length-split-1)));
                b.DrawText(label[..split],0,h*53/100,w,h*22/100,inkLabel,fontSize:fontSize);
                b.DrawText(label[(split+1)..],0,h*74/100,w,h*22/100,inkLabel,fontSize:fontSize);
            }else{
                b.DrawImage(iconBytes,0,0,w,h,BitmapRotation.None);
                b.DrawText(label,0,h*66/100,w,h*32/100,inkLabel,fontSize:Math.Min(w/5,(int)(w*1.53/label.Length)));
            }
            return b.ToImage();
        }
        string icon=g.Label switch {
            "" when g.Value is "Dictate" or "Dictating" or "Cancel" or "Send" or "Finish"=>g.Value,
            "Mode"=>g.Value.ToLowerInvariant() switch {
                "plan" or "plan mode"=>"ModePlan",
                "default" or "default mode"=>"ModeDefault",
                "normal"=>"ModeNormal",
                "ask" or "ask before edits"=>"ModeAsk",
                "acceptedits" or "accept edits"=>"ModeEdits",
                "code"=>"ModeCode",
                "agent"=>"ModeAgent",
                "auto" or "auto mode"=>"ModeAuto",
                "chat"=>"ModeChat",
                _=>null
            },
            _=>null
        };
        if(icon!=null){
            b.DrawImage(File.ReadAllBytes(Path.Combine(Local.Root,"keys",icon+".png")),0,0,w,h,BitmapRotation.None);
            return b.ToImage();
        }
        var ink=BitmapColor.FromRgb(g.Color);
        bool ring=g.Percent>=0;
        float radius=folder?.21f:.235f;
        if(ring)for(int i=0;i<144;i++){
            float a=(float)((i-36)*Math.PI/72);
            b.FillCircle(w*(.5f+radius*MathF.Cos(a)),h*((folder?.54f:.503f)+radius*MathF.Sin(a)),w*.022f,
                i*100<144*g.Percent?ink:BitmapColor.FromRgb(0x30415a));
        }
        b.DrawText(g.Label,0,folder?h/10:0,w,h*22/100,ink,fontSize:folder?w/8:w/7);
        int chars=ring?7:10;
        string value=g.Value;
        if(!ring && value.Length>chars && g.Foot.Length==0){
            int cut=value.LastIndexOfAny(new[]{' ','-'},Math.Min(10,value.Length-1));
            if(cut<3)cut=10;
            string first=value.Substring(0,cut),rest=value.Substring(cut).TrimStart(' ','-');
            b.DrawText(first,0,h/4,w,h/4,BitmapColor.White,fontSize:w/7);
            b.DrawText(rest,0,h/2,w,h/4,BitmapColor.White,fontSize:rest.Length>9?w/9:w/7);
            return b.ToImage();
        }
        int font=Math.Min(ring?w/5:w/4,(int)(w*(ring?(value.Length>5?.57:.65):1.36)/Math.Max(value.Length,1)));
        b.DrawText(value,0,h*(folder?31:27)/100,w,h*46/100,BitmapColor.White,fontSize:font);
        b.DrawText(g.Foot,0,h*80/100,w,h/5,BitmapColor.White,fontSize:g.Foot.Length>10?w/10:g.Foot.Length>6?w/8:w/7);
        return b.ToImage();
    }
}

internal static class Settings {
    internal static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".mx-keypad");
    internal const string OwnerPattern=@"[A-Za-z0-9][A-Za-z0-9-]{0,38}";
    internal static string[] Read(string name,int count){
        var lines=new string[count];
        Array.Fill(lines,"");
        try{
            var path=Path.Combine(Root,name);
            if(new FileInfo(path).Length<=16384){
                int index=0;
                foreach(var line in File.ReadLines(path).Take(count))lines[index++]=line.Trim();
            }
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){}
        return lines;
    }
}
internal record Workflow(string Title,string Repo,string File){
    public string Path=>Repo+"/actions/workflows/"+File;
    public string Link=>"https://github.com/"+Path;
    public static readonly Workflow[] All=Settings.Read("workflows.txt",9).Select(Parse).ToArray();
    internal static Workflow Parse(string line){
        var fields=line.Split('/');
        if(fields.Length!=3 || !System.Text.RegularExpressions.Regex.IsMatch(line,
            @"\A"+Settings.OwnerPattern+@"/[a-zA-Z0-9_-][a-zA-Z0-9._-]{0,99}/[a-zA-Z0-9_-][a-zA-Z0-9._-]{0,99}\.ya?ml\z"))return null;
        return new(fields[1],fields[0]+"/"+fields[1],fields[2]);
    }
    internal static (string,uint) State(string code)=>code switch{
        "success"=>("Passed",Screen.Mint),"in_progress"=>("Running",Screen.Blue),
        "failure" or "timed_out" or "startup_failure"=>("Failed",0xff807b),
        "queued" or "pending" or "requested"=>("Queued",Screen.Lilac),
        "waiting" or "action_required"=>("Waiting",Screen.Orange),
        "cancelled"=>("Cancelled",Screen.Dim),"skipped"=>("Skipped",Screen.Dim),
        "loading"=>("Checking",Screen.Blue),"empty"=>("No runs",Screen.Dim),_=>("Unknown",Screen.Dim)
    };
}
// Standalone commands keep their identity when Options+ serializes a profile.
// One shared reader per data source, independent of the number of buttons.
public abstract class LiveButton : PluginDynamicCommand {
    readonly string key;

    static readonly ChatStats chat=new();

    static readonly object gate=new();
    static int chatUsers;
    protected LiveButton(string id,string label):base(label,label,"Chat"){
        key=id;
    }
    void Refresh(string changed){
        if(changed==key)try{ActionImageChanged();}catch(Exception e){Log.Error("Key refresh: "+e.GetType().Name);}
    }
    protected override bool OnLoad(){
        lock(gate){
            {chat.Changed+=Refresh;if(++chatUsers==1)chat.Start();}
        }
        return true;
    }
    protected override bool OnUnload(){
        lock(gate){
            {chat.Changed-=Refresh;if(--chatUsers==0)chat.Stop();}
        }
        return true;
    }
    protected override void RunCommand(string p){chat.Press(key,Plugin);}
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size)=>chat.Image(key,size);
}
public sealed class ClaudeModel : LiveButton {public ClaudeModel():base("ClaudeModel","Claude Model"){}}
public sealed class ClaudeMode : LiveButton {public ClaudeMode():base("ClaudeMode","Claude Mode"){}}
public sealed class ClaudeThinking : LiveButton {public ClaudeThinking():base("ClaudeThinking","Claude Thinking"){}}
public sealed class ClaudeContext : LiveButton {public ClaudeContext():base("ClaudeContext","Claude Context"){}}
public sealed class ClaudeApproval : LiveButton {public ClaudeApproval():base("ClaudeApproval","Claude Approval"){}}
public sealed class ClaudeWeekly : LiveButton {public ClaudeWeekly():base("ClaudeWeekly","Claude Weekly"){}}
public sealed class CodexModel : LiveButton {public CodexModel():base("CodexModel","Codex Model"){}}
public sealed class CodexMode : LiveButton {public CodexMode():base("CodexMode","Codex Mode"){}}
public sealed class CodexThinking : LiveButton {public CodexThinking():base("CodexThinking","Codex Thinking"){}}
public sealed class CodexContext : LiveButton {public CodexContext():base("CodexContext","Codex Context"){}}
public sealed class CodexApproval : LiveButton {public CodexApproval():base("CodexApproval","Codex Approval"){}}
public sealed class CodexWeekly : LiveButton {public CodexWeekly():base("CodexWeekly","Codex Weekly"){}}
public sealed class CodexDictate : LiveButton {public CodexDictate():base("CodexDictate","Codex Dictate"){}}
public sealed class ClaudeDictate : LiveButton {public ClaudeDictate():base("ClaudeDictate","Claude Dictate"){}}
