// .NET Framework 4.8, called in a short-lived background process by Live.cs.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
#if !TEST
using System.Windows.Automation;
using Element = System.Windows.Automation.AutomationElement;
#endif

static class Labels {
    public static string Provider(string process) {
        switch (process.ToLowerInvariant()) {
            case "codex": return "Codex";
            case "claude": return "Claude";
            default: return null;
        }
    }
    public static string Reference(string app,string name) {
        if(String.IsNullOrWhiteSpace(name) || name.Length>208 || name.Any(Char.IsControl))return "none";
        var brand=app=="Claude"?"Claude(?: Code| Desktop)?":"Codex";
        var text=Regex.Replace(name.Trim(),"^"+brand+" [-|–—] | [-|–—] "+brand+"$","",RegexOptions.IgnoreCase).Trim();
        if(text.Length>180 || text.Contains("://") || Regex.IsMatch(text,
          @"^(?:Claude|Claude Code|ChatGPT|Claude Desktop|Codex|New (?:chat|conversation|thread|session)|Home|Code|Chats?|Settings|Projects?|Cowork|Preferences)?$|^(?:[a-z]:|[/\\~])",RegexOptions.IgnoreCase))return "none";
        return "title\t"+text;
    }
    static string Parse(string raw,string pattern){
        if(raw==null || raw.Length>80 || raw.Any(Char.IsControl))return null;
        var m=Regex.Match(raw,"^(?:"+pattern+")$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return m.Success?m.Groups["value"].Value:null;
    }
    public static bool Compact(string text){
        switch((text??"").ToLowerInvariant()){
            case "compact context":case "compact conversation":case "compact chat":
            case "compact thread":case "compact conversation history":case "compact context now":
            case "/compact":return true;
            default:return false;
        }
    }
    public static string Model(string app,string text){
        string pattern=app=="Claude"?@"(?:Claude )?(?:Opus|Haiku|Sonnet)(?: [0-9](?:\.[0-9])?)?(?: \(1M\))?":
            @"GPT[- ][0-9](?:\.[0-9])?(?:[- ](?:Astra|Codex|Pro|Mini|Max|Nano)){0,2}|o[1-9](?:-mini)?";
        return Parse(text,@"(?:Model: )?(?<value>"+pattern+@")(?: · (?:Low|Medium|High|XHigh|Extra high))?");
    }
    public static string Effort(string text,bool choice=false){
        var value=Parse(text,@"(?:(?:Thinking level|Reasoning effort|Effort): )?(?<value>Minimal|Low|Medium|High|Extra high|XHigh|Max)(?: effort)?");
        return choice || text.Length!=(value??"").Length?value:null;
    }
    public static string Approval(string app,string text){
        var pattern=app=="Claude"?"Ask before edits|Accept edits|Edit automatically|Bypass permissions|Auto mode":
            "Ask for approval|Approve for me|Full access|Default permissions|Read-only|Custom|Managed";
        return Parse(text,"(?:(?:Approval mode|Permission mode|Permissions): )?(?<value>"+pattern+"|Change permissions|Select permission mode)");
    }
    public static string Mode(string text)=>Parse(text,@"(?:Mode: )?(?<value>Default|Plan|Plan mode|Agent|Chat|Auto|Auto mode)");
    public static string Voice(string text,string app=null) {
        var name=(text??"").Trim().ToLowerInvariant();
        if(app=="Codex"){
            if(name=="dictate prompt" || name=="start dictating")return "start";
            if(name=="stop dictating")return "finish";
        }
        if(app=="Claude"){
            if(name=="dictate message" || name=="start voice input")return "start";
            if(name=="stop voice input")return "finish";
            if(name=="cancel voice input")return "cancel";
        }
        switch(name){
            case "dictate":case "dictate a message":case "start dictation":return "start";
            case "cancel dictation":case "discard dictation":return "cancel";
            case "finish dictation and submit":case "finish dictation and send":case "transcribe and send":return "send";
            case "stop dictation":case "finish dictation":return "finish";
            case "cancel transcription":return "processing";
            default:return null;
        }
    }
    public static string VoiceState(string[] names){
        if(names.Contains("processing"))return "processing";
        string tail=names.Contains("cancel")?"+cancel":"";
        if(names.Contains("send"))return "send"+tail;
        if(names.Contains("finish"))return "finish"+tail;
        if(names.Contains("cancel"))return "cancel";
        return names.Contains("start")?"ready":"";
    }
    public static bool Authorized(string reference,string expected,string command,string voice){
        if(reference!=expected || !reference.StartsWith("title\t",StringComparison.Ordinal))return false;
        return command=="start" && voice=="ready" || command=="cancel" && (voice=="cancel" || voice.EndsWith("+cancel")) ||
            (command=="send" || command=="finish") && (voice==command || voice==command+"+cancel");
    }
    public static string Next(string current,string[] choices) {
        if(current==null || choices.Length<2 || choices.Contains(null) ||
          choices.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=choices.Length)return null;
        int i=Array.FindIndex(choices,value=>String.Equals(value,current,StringComparison.OrdinalIgnoreCase));
        return i<0?null:choices[(i+1)%choices.Length];
    }
}
#if !TEST
sealed class Focus {
    [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr hwnd,out int pid);
    readonly IntPtr hwnd=GetForegroundWindow();
    readonly int pid;
    readonly string app;
    readonly Element window;
    readonly string reference;
    Focus(){
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out pid)==0)return;
        using(var process=Process.GetProcessById(pid))app=Labels.Provider(process.ProcessName);
        if(app==null)return;
        window=Element.FromHandle(hwnd);
        reference=Labels.Reference(app,window.Current.Name);
    }
    bool Valid(){
        int now;
        return hwnd==GetForegroundWindow() && GetWindowThreadProcessId(hwnd,out now)!=0 && now==pid &&
            window.Current.ProcessId==pid && reference==Labels.Reference(app,window.Current.Name);
    }
    // Inspect only structural relatives of a focused editable composer. Do not read
    // input values, clipboard text, document bodies, or arbitrary message labels.
    List<Element> Composer(){
        var focus=Element.FocusedElement;
        var none=new List<Element>();
        if(focus==null || focus.Current.ProcessId!=pid || !focus.Current.HasKeyboardFocus ||
           focus.Current.ControlType!=ControlType.Edit || focus.Current.IsPassword)return none;
        var walker=TreeWalker.ControlViewWalker;
        var node=focus;
        for(int i=0;i<6;i++){
            node=walker.GetParent(node);
            if(node==null || node.Current.ProcessId!=pid || node.Current.ControlType==ControlType.Document ||
                node.Current.ControlType==ControlType.Window)return none;
            var buttons=new List<Element>();
            var queue=new Queue<Element>();
            int count=0;
            queue.Enqueue(node);
            while(queue.Count>0){
                var parent=queue.Dequeue();
                for(var child=walker.GetFirstChild(parent);child!=null;child=walker.GetNextSibling(child)){
                    if(++count>70 || child.Current.ProcessId!=pid)return none;
                    var c=child.Current;
                    if(c.IsOffscreen)continue;
                    var role=c.ControlType;
                    if(role==ControlType.Edit && !Element.Equals(child,focus))return none;
                    if(role==ControlType.Document || role==ControlType.List || role==ControlType.DataGrid)return none;
                    if((role==ControlType.Button || role==ControlType.ComboBox) && c.IsEnabled)buttons.Add(child);
                    else if(role==ControlType.Group || role==ControlType.ToolBar || role==ControlType.Pane || role==ControlType.Custom)queue.Enqueue(child);
                }
            }
            if(buttons.Any(b=>Labels.Model(app,b.Current.Name)!=null || Labels.Approval(app,b.Current.Name)!=null))return buttons;
        }
        return none;
    }
    static string One(IEnumerable<string> values){
        var all=values.Where(x=>x!=null).ToArray();
        return all.Length==1?all[0]:"-";
    }
    string VoiceControl(Element button){
        var byName=Labels.Voice(button.Current.Name,app);
        var byHelp=Labels.Voice(button.Current.HelpText,app);
        if(byName!=null && byHelp!=null && byName!=byHelp)return null;
        return byName??byHelp;
    }
    string VoiceState(IEnumerable<Element> buttons)=>Labels.VoiceState(buttons.Select(VoiceControl).ToArray());
    string Read(){
        var buttons=Composer();
        var labels=buttons.Select(b=>b.Current.Name).ToArray();
        var line=app+"\t"+reference;
        if(reference!="none")line+="\t"+String.Join("\t",One(labels.Select(t=>Labels.Model(app,t))),One(labels.Select(Labels.Mode)),
            One(labels.Select(t=>Labels.Effort(t))),One(labels.Select(t=>Labels.Approval(app,t))));
        return line+"\tvoice="+VoiceState(buttons);
    }
    bool Press(Element target,string name,bool selector){
        if(target==null || !Valid())return false;
        var t=target.Current;
        if(!t.IsEnabled || t.IsOffscreen || t.ProcessId!=pid || t.Name!=name)return false;
        object action;
        if(selector && target.TryGetCurrentPattern(ExpandCollapsePattern.Pattern,out action)){
            var menu=(ExpandCollapsePattern)action;
            if(menu.Current.ExpandCollapseState!=ExpandCollapseState.Collapsed || !Valid())return false;
            menu.Expand();return true;
        }
        if(!target.TryGetCurrentPattern(InvokePattern.Pattern,out action) || !Valid())return false;
        ((InvokePattern)action).Invoke();return true;
    }
    Element Menu(){
        // Accept an in-window menu only. Never search the desktop for a popup.
        var match=new OrCondition(new PropertyCondition(Element.ControlTypeProperty,ControlType.Menu),
            new PropertyCondition(Element.ControlTypeProperty,ControlType.List));
        var all=window.FindAll(TreeScope.Descendants,match).Cast<Element>().Where(e=>e.Current.ProcessId==pid && !e.Current.IsOffscreen &&
            (e.Current.ControlType==ControlType.Menu || e.Current.Name=="Models" || e.Current.Name=="Reasoning effort")).ToArray();
        if(all.Length>1)throw new InvalidOperationException();
        return all.SingleOrDefault();
    }
    string Run(string[] args){
        if(!Valid())return null;
        if(args.Length==0)return Read();
        if((args.Length!=2 && args.Length!=3) || args[1]!=app || reference=="none")return null;
        string expected;
        using(var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true)))expected=input.ReadLine();
        if(expected!=reference)return null;
        var buttons=Composer();
        if(args[0]=="--voice" && args.Length==3){
            string voice=args[2];
            if(voice=="start" && buttons.Count>0 && VoiceState(buttons)=="" && Valid()){
                // The focused editor must still be in the same recognised composer.
                var verifiedButtons=Composer();
                if(verifiedButtons.Count==0 || VoiceState(verifiedButtons)!="" || !Valid())return null;
                var helper=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"KeyAction.exe");
                using(var process=Process.Start(new ProcessStartInfo(helper,"voice Windows+H"){UseShellExecute=false,CreateNoWindow=true})){
                    if(!process.WaitForExit(1500)){process.Kill();return null;}
                    return process.ExitCode==0?"ok":null;
                }
            }
            if(!Labels.Authorized(reference,expected,voice,VoiceState(buttons)))return null;
            var button=buttons.SingleOrDefault(b=>VoiceControl(b)==voice);
            if(button==null || button.Current.ControlType!=ControlType.Button)return null;
            string label=button.Current.Name;
            if(VoiceControl(button)!=voice || !Labels.Authorized(reference,expected,voice,VoiceState(Composer())))return null;
            return Press(button,label,false)?"ok":null;
        }
        if(args.Length!=2)return null;
        if(args[0]=="--compact"){
            // Never type a command. Only a unique native control in the
            // recognised focused composer can initiate compaction.
            Func<Element,bool> compact=e=>e.Current.ControlType==ControlType.Button && Labels.Compact(e.Current.Name);
            var button=buttons.SingleOrDefault(compact);
            if(button==null || !Valid() || !Element.Equals(button,Composer().SingleOrDefault(compact)))return null;
            string caption=button.Current.Name;
            return Labels.Compact(caption) && Press(button,caption,false)?"ok":null;
        }
        Func<string,string> parse;
        switch(args[0]){
            case "--model":parse=t=>Labels.Model(app,t);break;
            case "--cycle":parse=t=>Labels.Effort(t);break;
            case "--approval":parse=t=>Labels.Approval(app,t);break;
            default:return null;
        }
        var trigger=buttons.SingleOrDefault(b=>parse(b.Current.Name)!=null);
        if(trigger==null || Menu()!=null)return null;
        string name=trigger.Current.Name,current=parse(name);
        if(current==null || !Press(trigger,name,true))return null;
        if(args[0]=="--approval")return "opened";
        Thread.Sleep(180);
        var menu=Menu();
        if(menu==null || !Valid())return null;
        var options=menu.FindAll(TreeScope.Descendants,Condition.TrueCondition).Cast<Element>().Where(e=>{
            var c=e.Current;
            return c.ProcessId==pid && !c.IsOffscreen && c.IsEnabled &&
                (c.ControlType==ControlType.MenuItem || c.ControlType==ControlType.ListItem || c.ControlType==ControlType.RadioButton);
        }).ToArray();
        if(args[0]=="--cycle")parse=t=>Labels.Effort(t,true);
        var next=Labels.Next(current,options.Select(e=>parse(e.Current.Name)).ToArray());
        if(next==null)return null;
        var option=options.Single(e=>parse(e.Current.Name)==next);
        string target=option.Current.Name;
        return parse(target)==next && Press(option,target,false)?next:null;
    }
    [MTAThread]
    static int Main(string[] args){
        using(var timeout=new Timer(_=>Environment.Exit(1),null,3500,Timeout.Infinite)){
            try{
                var reader=new Focus();
                if(reader.app==null)return args.Length==0?0:1;
                string result=reader.Run(args);
                if(result==null || !reader.Valid())return 1;
                using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))output.WriteLine(result);
                return 0;
            }catch(Exception){return 1;}
        }
    }
}
#endif
