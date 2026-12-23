// No-argument mode emits only the CLI's provider and PID. No console output,
// command lines, process environments or clipboard contents are read.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
#if !TEST
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
#endif

static class MatchRules {
    public const string Model="/model";
    public static bool ValidAction(string[] args,string provider,int pid){
        return args.Length==3 && (args[0]=="--check" || args[0]=="--voice" || args[0]=="--model") &&
               Provider(provider) && provider==args[1] && pid>0 && args[2]==pid.ToString();
    }
    public static bool Provider(string name)=>name=="Codex" || name=="Claude";
    public static bool Token(string token)=>Regex.IsMatch(token??"",@"\A[a-f0-9]{32}\z");
    public static string Parse(string title,out string nonce){
        var m=Regex.Match(title??"",@"\A(Codex|Claude) MX-([a-f0-9]{32})\z");
        nonce=m.Groups[2].Value;
        return m.Success?m.Groups[1].Value:null;
    }
    public static bool Same(string provider,string executable,int session,int parentSession,long born,long expected){
        return Provider(provider) && String.Equals(provider,executable,StringComparison.OrdinalIgnoreCase) &&
            session==parentSession && born>0 && born==expected;
    }
    public static bool Local(string path)=>!String.IsNullOrWhiteSpace(path) &&
        Regex.IsMatch(path,@"\A[A-Za-z]:\\") && path.IndexOfAny(new[]{';','"','\r','\n'})<0;
    // Windows Terminal treats semicolons as commands even inside arguments.
    public static string Quote(string path){
        if(!Local(path))throw new ArgumentException("Expected a local path without semicolons");
        return "\""+path+(path.EndsWith("\\")?"\\":"")+"\"";
    }
    public static string Args(string provider,string token,string directory,string helper){
        if(!Provider(provider)||!Token(token))throw new ArgumentException();
        return "-w new new-tab --title \""+provider+" MX-"+token+"\" --suppressApplicationTitle -d "+
            Quote(directory)+" "+Quote(helper)+" --run "+provider+" "+token;
    }
}
#if !TEST
internal class TerminalFocus {
    [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr window,StringBuilder text,int length);
    static string Mapping(string token)=>@"Local\MXTerminal-"+token;
    static string Resolve(string provider){
        foreach(var part in (Environment.GetEnvironmentVariable("PATH")??"").Split(';')){
            var dir=part.Trim('"');
            if(!MatchRules.Local(dir))continue;
            var path=Path.Combine(dir,provider.ToLowerInvariant()+".exe");
            if(File.Exists(path))return path;
        }
        throw new FileNotFoundException("Install standalone "+provider+".exe on PATH.");
    }
    static int Launch(string provider){
        Resolve(provider);
        var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft","WindowsApps","wt.exe");
        var args=MatchRules.Args(provider,Guid.NewGuid().ToString("N"),Environment.CurrentDirectory,
            typeof(TerminalFocus).Assembly.Location);
        using(var wt=Process.Start(new ProcessStartInfo(exe,args){UseShellExecute=false})){
            return wt==null?1:0;
        }
    }
    static int Run(string provider,string token){
        if(String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WT_SESSION")))return 1;
        string exe=Resolve(provider);
        using(var link=MemoryMappedFile.CreateNew(Mapping(token),32))
        using(var view=link.CreateViewAccessor()){
            Console.CancelKeyPress+=(o,e)=>e.Cancel=true;
            using(var cli=Process.Start(new ProcessStartInfo(exe){UseShellExecute=false})){
                view.Write(8,cli.StartTime.ToUniversalTime().Ticks);
                view.Write(0,cli.Id);
                cli.WaitForExit();
                return cli.ExitCode;
            }
        }
    }
    static string Title(IntPtr hwnd){
        var text=new StringBuilder(128);
        return GetWindowText(hwnd,text,text.Capacity)>0?text.ToString():"";
    }
    static bool Pane(IntPtr hwnd,int pid){
        var focus=AutomationElement.FocusedElement;
        if(focus==null || focus.Current.ProcessId!=pid || focus.Current.ControlType!=ControlType.Document ||
           !focus.Current.HasKeyboardFocus || focus.Current.IsOffscreen || focus.Current.IsPassword)return false;
        var root=AutomationElement.FromHandle(hwnd);
        var panes=root.FindAll(TreeScope.Descendants,new AndCondition(
           new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Document),
           new PropertyCondition(AutomationElement.IsOffscreenProperty,false)));
        return panes.Count==1 && Automation.Compare(panes[0],focus);
    }
    // Match native INPUT alignment on x86 and x64, including the larger mouse union.
    [StructLayout(LayoutKind.Sequential)]struct Key {
        public ushort code,scan; public uint flags,time; public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Sequential)]struct Mouse {
        public int x,y; public uint data,flags,time; public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Explicit)]struct Union {
        [FieldOffset(0)]public Key keyboard;
        [FieldOffset(0)]public Mouse mouse;
    }
    [StructLayout(LayoutKind.Sequential)]struct Input {
        public uint kind;
        public Union keys;
        public Input(ushort code,ushort scan,uint flags){
            kind=1;
            keys=new Union{keyboard=new Key{code=code,scan=scan,flags=flags}};
        }
    }
    [DllImport("user32.dll")]static extern uint SendInput(uint count,Input[] input,int size);
    [DllImport("user32.dll")]static extern short GetAsyncKeyState(int key);
    static bool Send(string command){
        if(new[]{16,17,18,91,92}.Any(k=>GetAsyncKeyState(k)<0))return false;
        Input[] data;
        if(command=="--model"){
            data=MatchRules.Model.SelectMany(c=>new[]{new Input(0,c,4),new Input(0,c,6)}).ToArray();
        }else if(command=="--voice"){
            data=new[]{new Input(91,0,1),new Input(72,0,0),new Input(72,0,2),new Input(91,0,3)};
        }else return false;
        return SendInput((uint)data.Length,data,Marshal.SizeOf(typeof(Input)))==data.Length;
    }
    static bool Read(string[] args){
        int pid;
        var hwnd=GetForegroundWindow();
        if(hwnd==IntPtr.Zero || GetWindowThreadProcessId(hwnd,out pid)==0)return false;
        using(var terminal=Process.GetProcessById(pid)){
            if(!terminal.ProcessName.Equals("WindowsTerminal",StringComparison.OrdinalIgnoreCase))return false;
            var title=Title(hwnd);
            string nonce;
            var provider=MatchRules.Parse(title,out nonce);
            if(provider==null)return false;
            using(var link=MemoryMappedFile.OpenExisting(Mapping(nonce),MemoryMappedFileRights.Read))
            using(var view=link.CreateViewAccessor(0,16,MemoryMappedFileAccess.Read))
            using(var cli=Process.GetProcessById(view.ReadInt32(0))){
                if(!MatchRules.Same(provider,cli.ProcessName,cli.SessionId,terminal.SessionId,
                   cli.StartTime.ToUniversalTime().Ticks,view.ReadInt64(8)))return false;
                if(!Pane(hwnd,pid) || hwnd!=GetForegroundWindow() || title!=Title(hwnd) ||
                   terminal.HasExited || cli.HasExited)return false;
                if(args.Length==0){
                    Console.WriteLine(provider+"\t"+cli.Id+"\t"+title);
                    return true;
                }
                if(!MatchRules.ValidAction(args,provider,cli.Id))return false;
                if(args[0]!="--check" && (GetForegroundWindow()!=hwnd || Title(hwnd)!=title || !Send(args[0])))return false;
                Console.WriteLine("ok");
                return true;
            }
        }
    }
    [MTAThread]
    static int Main(string[] args){
        try{
            if(args.Length==0 || (args.Length==3 && args[0]!="--run")){
                using(var watchdog=new Timer(_=>Environment.Exit(1),null,2000,Timeout.Infinite)){
                    if(!Read(args) && args.Length!=0)return 1;
                }
                return 0;
            }
            if(args.Length==2 && args[0]=="--new" && MatchRules.Provider(args[1]))return Launch(args[1]);
            if(args.Length==3 && args[0]=="--run" && MatchRules.Provider(args[1]) && MatchRules.Token(args[2]))return Run(args[1],args[2]);
            return 2;
        }catch(Exception error){
            if(args.Length==0)return 0;
            if(args.Length==3 && args[0]!="--run")return 1;
            Console.Error.WriteLine("TerminalFocus: "+error.Message);
            return 1;
        }
    }
}
#endif
