using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Loupedeck;
namespace Loupedeck.MXSuperwhisperPlugin;

public sealed class MXSuperwhisperPlugin:Plugin {
    public override bool HasNoApplication=>true;
    public override bool UsesApplicationApiOnly=>false;
    public override void Load(){}
    public override void Unload(){}
}

// The Windows app documents a configurable toggle shortcut. Do not assume
// the seven Mac URL handlers exist or turn a Stop into a second Start.
public sealed class Toggle:PluginDynamicCommand {
    public Toggle():base("Toggle dictation","Set Ctrl+Win as Toggle Recording in Superwhisper first.","Dictation"){}
    System.Threading.Timer monitor;
    protected override bool OnLoad(){monitor=WhisperCompanion.Watch(()=>ActionImageChanged());return true;}
    protected override bool OnUnload(){monitor?.Dispose();return true;}
    protected override void RunCommand(string p){
        if(!OperatingSystem.IsWindows())return;
        var instances=Process.GetProcessesByName("superwhisper");
        try{
            using var current=Process.GetCurrentProcess();
            if(instances.Any(app=>app.SessionId==current.SessionId && !app.HasExited)){
                Plugin.KeyboardApi.SendShortcut(VirtualKeyCode.WindowsLeft,ModifierKey.Control);
                WhisperCompanion.Report("Toggle");
            }
        }catch(InvalidOperationException){}
        finally{foreach(var app in instances)app.Dispose();}
    }
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size){
        using var b=new BitmapBuilder(size);
        b.DrawImage(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(typeof(Toggle).Assembly.Location),"keys","Toggle.png")),0,0,b.Width,b.Height,BitmapRotation.None);
        WhisperCompanion.DrawAvailability(b);
        return b.ToImage();
    }
}
