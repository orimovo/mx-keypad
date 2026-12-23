using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

static class KeyAction {
    const ushort Shift=16, Control=17, Alt=18, Windows=91;
    static readonly Dictionary<string,ushort> Modifiers=new Dictionary<string,ushort>(StringComparer.OrdinalIgnoreCase) {
        {"Control",Control},{"Shift",Shift},{"Alt",Alt},{"Windows",Windows}
    };

    static ushort[] Parse(string[] args) {
        if(args.Length==1 && args[0]=="codex-dictate")return new ushort[]{Control,Shift,'D'};
        if(args.Length==1 && args[0]=="claude-dictate")return new ushort[]{Control,'D'};
        if(args.Length==1 && args[0]=="like") return new ushort[]{Alt,Shift,'B'};
        if(args.Length==1 && args[0]=="superwhisper") return new ushort[]{Control,Windows};
        if(args.Length!=2 || args[0]!="voice") return null;
        var parts=args[1].Split('+');
        var keys=new List<ushort>();
        foreach(var part in parts.Take(parts.Length-1)) {
            if(!Modifiers.TryGetValue(part,out var mod) || keys.Contains(mod)) return null;
            keys.Add(mod);
        }
        var last=parts.Last().ToUpperInvariant();
        if(last=="SPACE") keys.Add(32);
        else if(last.Length==1 && last[0]>='A' && last[0]<='Z') keys.Add(last[0]);
        else {
            var fn=Enumerable.Range(1,24).FirstOrDefault(n=>last=="F"+n);
            if(fn==0) return null;
            keys.Add((ushort)(111+fn));
        }
        return keys.ToArray();
    }

    static bool Allowed(string command,string name) {
        name=name.ToLowerInvariant();
        if(command=="codex-dictate")return name=="codex";
        if(command=="claude-dictate")return name=="claude";
        if(command=="like") return name=="spotify";
        return (command=="voice" || command=="superwhisper") &&
            (name=="codex" || name=="claude" || name=="windowsterminal");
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
    [DllImport("user32.dll")]static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);

    static Input[] Chord(ushort[] keys) {
        var down=keys.Select(k=>new Input(k,0,k==Windows?1u:0u));
        var up=keys.Reverse().Select(k=>new Input(k,0,k==Windows?3u:2u));
        return down.Concat(up).ToArray();
    }

#if TEST
    static void Main() {
        if(!Allowed("codex-dictate","Codex") || Allowed("codex-dictate","Claude") || Allowed("claude-dictate","WindowsTerminal") ||
            !Parse(new[]{"codex-dictate"}).SequenceEqual(new ushort[]{17,16,68}) ||
            !Parse(new[]{"claude-dictate"}).SequenceEqual(new ushort[]{17,68}))throw new Exception("native voice");
        if(!Allowed("like","Spotify") || Allowed("like","Codex") || Allowed("voice","Spotify") ||
            !Allowed("voice","WindowsTerminal") || !Allowed("superwhisper","claude") ||
            Allowed("superwhisper","cmd") || !Allowed("voice","Codex")) throw new Exception("focus");
        foreach(var bad in new[]{"Control+Control+D","F0","F25","F01","Shift+","D+A","Win+A","Alt+Enter",""}) {
            if(Parse(new[]{"voice",bad})!=null) throw new Exception(bad);
        }
        var keys=Parse(new[]{"voice","Control+Shift+D"});
        if(!keys.SequenceEqual(new ushort[]{17,16,68}) ||
            !Parse(new[]{"like"}).SequenceEqual(new ushort[]{18,16,66}) ||
            !Parse(new[]{"superwhisper"}).SequenceEqual(new ushort[]{17,91}) ||
            Parse(new[]{"voice","Windows+Alt+F24"}).Last()!=135 ||
            Parse(new[]{"voice","Space"}).Last()!=32 || Parse(new[]{"like","extra"})!=null ||
            !Chord(keys).Select(x=>x.keys.keyboard.code).SequenceEqual(new ushort[]{17,16,68,68,16,17}) ||
            Marshal.SizeOf(typeof(Input))!=(IntPtr.Size==8?40:28)) throw new Exception("input");
        Console.WriteLine("KeyAction tests passed");
    }
#else
    static bool Running(int session) {
        var apps=Process.GetProcessesByName("superwhisper");
        try { return apps.Any(p=>p.SessionId==session && !p.HasExited); }
        finally { foreach(var app in apps) app.Dispose(); }
    }

    static int Main(string[] args) {
        try {
            var keys=Parse(args);
            if(keys==null) return 2;
            var data=Chord(keys);
            var window=GetForegroundWindow();
            if(window==IntPtr.Zero || GetWindowThreadProcessId(window,out int pid)==0) return 3;
            using(var self=Process.GetCurrentProcess())
            using(var app=Process.GetProcessById(pid)) {
                if(app.SessionId!=self.SessionId || !Allowed(args[0],app.ProcessName)) return 3;
                if(args[0]=="superwhisper" && !Running(self.SessionId)) return 4;
                if(new[]{16,17,18,91,92}.Any(k=>GetAsyncKeyState(k)<0)) return 5;
                if(app.HasExited || GetWindowThreadProcessId(window,out int owner)==0 ||
                   owner!=pid || GetForegroundWindow()!=window) return 3;
                if(SendInput((uint)data.Length,data,Marshal.SizeOf(typeof(Input)))!=data.Length) return 6;
            }
            Console.WriteLine("ok");
            return 0;
        } catch(Exception) { return 1; }
    }
#endif
}
