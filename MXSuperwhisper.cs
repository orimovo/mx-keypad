using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Loupedeck;
namespace Loupedeck.MXSuperwhisperPlugin;

public sealed class MXSuperwhisperPlugin : Plugin {
    public override bool HasNoApplication=>true;
    public override bool UsesApplicationApiOnly=>true;
    public override void Load(){}
    public override void Unload(){}
}

internal static class Whisper {
    static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library","Application Support","MXSuperwhisper","keys");
    // No input from the host is passed to a shell, URL or file path.
    internal static ProcessStartInfo Target(string key){
        string path=key switch{
            "Start"=>"record/start","Toggle"=>"record","Stop"=>"record/stop",
            "History"=>"history","Settings"=>"settings","DefaultMode"=>"mode?key=default",
            "OpenApp"=>"",_=>null
        };
        if(path==null)return null;
        var start=new ProcessStartInfo("/usr/bin/open"){UseShellExecute=false};
        if(key is "Start" or "Toggle" or "Stop" or "DefaultMode")start.ArgumentList.Add("-g");
        start.ArgumentList.Add("-b");
        start.ArgumentList.Add("com.superduper.superwhisper");
        if(path!="")start.ArgumentList.Add("superwhisper://"+path);
        return start;
    }
    internal static void Run(string key){
        var start=Target(key);
        if(start!=null){
            using var process=Process.Start(start);
            if(!process.WaitForExit(1500) || process.ExitCode!=0)throw new IOException("Superwhisper URL request failed");
            WhisperCompanion.Report(key);
        }
    }
    internal static BitmapImage Draw(string key,PluginImageSize size){
        using var b=new BitmapBuilder(size);
        b.Clear(0xff080b13u);
        if(key!=null)b.DrawImage(File.ReadAllBytes(Path.Combine(Root,key+".png")),0,0,b.Width,b.Height,BitmapRotation.None);
        if(key=="Toggle")WhisperCompanion.DrawAvailability(b);
        return b.ToImage();
    }
}
public abstract class WhisperKey : PluginDynamicCommand {
    readonly string key;
    protected WhisperKey(string id,string label):base(label,label,"Dictation"){key=id;}
    protected override void RunCommand(string p)=>Whisper.Run(key);
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size)=>Whisper.Draw(key,size);
}
public sealed class Start:WhisperKey {public Start():base("Start","Start recording"){}}
public sealed class Toggle:WhisperKey {
    System.Threading.Timer monitor;
    public Toggle():base("Toggle","Toggle dictation"){}
    protected override bool OnLoad(){monitor=WhisperCompanion.Watch(()=>ActionImageChanged());return true;}
    protected override bool OnUnload(){monitor?.Dispose();return true;}
}
public sealed class Stop:WhisperKey {public Stop():base("Stop","Finish dictation"){}}
public sealed class History:WhisperKey {public History():base("History","Open history"){}}
public sealed class Settings:WhisperKey {public Settings():base("Settings","Open settings"){}}
public sealed class DefaultMode:WhisperKey {public DefaultMode():base("DefaultMode","Select Default mode"){}}
public sealed class OpenApp:WhisperKey {public OpenApp():base("OpenApp","Open Superwhisper"){}}

public sealed class DictationPanel : PluginDynamicFolder {
    // Logitech provides the first tile for Back.
    static readonly string[] Keys={"History","Settings","Start","Toggle","Stop","DefaultMode",null,"OpenApp"};
    System.Threading.Timer monitor;
    public override bool Activate(){
        monitor?.Dispose();
        monitor=WhisperCompanion.Watch(()=>CommandImageChanged("3"));
        Log.Info("Superwhisper tools activated");
        return true;
    }
    public override bool Deactivate(){monitor?.Dispose();return true;}
    public override bool Unload()=>Deactivate();
    public DictationPanel(){DisplayName="Superwhisper";GroupName="Dictation";}
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _)=>PluginDynamicFolderNavigation.ButtonArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _)=>
        Enumerable.Range(0,Keys.Length).Select(i=>CreateCommandName(i.ToString()));
    internal static string Lookup(string p)=>int.TryParse(p,out var index) && index>=0 && index<Keys.Length?Keys[index]:null;
    public override void RunCommand(string p)=>Whisper.Run(Lookup(p));
    public override BitmapImage GetButtonImage(PluginImageSize size)=>Whisper.Draw("Cover",size);
    public override BitmapImage GetCommandImage(string p,PluginImageSize size)=>Whisper.Draw(Lookup(p),size);
}
