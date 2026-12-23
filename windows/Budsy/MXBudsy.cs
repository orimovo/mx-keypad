using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Loupedeck;
namespace Loupedeck.MXBudsyPlugin;

public sealed class MXBudsyPlugin:Plugin {
    public override bool HasNoApplication=>true;
    public override bool UsesApplicationApiOnly=>true;
    public override void Load(){}
    public override void Unload(){}
}

// Windows uses the installed Galaxy Buds Client's supported action interface.
// There is no macOS socket, no package installation and no direct Bluetooth access.
internal static class Client {
    const string Executable="Galaxy Buds Client.exe";
    internal static string Find(){
        if(!OperatingSystem.IsWindows())return null;
        foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32}){
            try{
                using var hklm=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,view);
                using var key=hklm.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\"+Executable);
                if(key?.GetValue("") is string value){
                    var path=value.Trim('"');
                    if(Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") &&
                       Path.GetFileName(path).Equals(Executable,StringComparison.OrdinalIgnoreCase) &&
                       File.Exists(path))return path;
                }
            }catch(Exception e) when(e is UnauthorizedAccessException or System.Security.SecurityException or IOException){}
        }
        return null;
    }
    internal static (string Label,string Target) Key(string slot,bool installed)=>slot switch{
        "0"=>("Bluetooth","ms-settings:bluetooth"),
        "1"=>("Sound","ms-settings:sound"),
        "3" when !installed=>("Mixer","ms-settings:apps-volume"),
        "2" when installed=>("Ambient","AmbientToggle"),
        "3" when installed=>("ANC","AncToggle"),
        "4" when installed=>("Voice","ToggleConversationDetect"),
        "5" when installed=>("Connect","Connect"),
        "6" when installed=>("Buds","Open"),
        "7" when installed=>("Battery","ShowBatteryPopup"),
        _=>(null,null)
    };
    internal static ProcessStartInfo Command(string slot,string path){
        var target=Key(slot,path!=null).Target;
        if(target==null)return null;
        if(target.StartsWith("ms-settings:",StringComparison.Ordinal))return new ProcessStartInfo(target){UseShellExecute=true};
        var action=new ProcessStartInfo(path){UseShellExecute=false};
        if(target!="Open"){
            action.CreateNoWindow=true;
            action.ArgumentList.Add("action");
            action.ArgumentList.Add("--execute");
            action.ArgumentList.Add(target);
        }
        return action;
    }
}

public sealed class Earbuds : PluginDynamicFolder {
    static readonly string Root=Path.Combine(Path.GetDirectoryName(typeof(Earbuds).Assembly.Location),"keys");
    string client;
    public Earbuds(){DisplayName="Galaxy Buds";GroupName="Audio";}
    public override PluginDynamicFolderNavigation GetNavigationArea(DeviceType _)=>PluginDynamicFolderNavigation.ButtonArea;
    public override IEnumerable<string> GetButtonPressActionNames(DeviceType _)=>Enumerable.Range(0,8).Select(i=>CreateCommandName(i.ToString()));
    public override bool Activate(){
        client=Client.Find();
        for(int i=0;i<8;i++)CommandImageChanged(i.ToString());
        return true;
    }
    public override void RunCommand(string parameter){
        if(!OperatingSystem.IsWindows())return;
        var start=Client.Command(parameter,client);
        if(start==null)return;
        try{using var process=Process.Start(start);}
        catch(Exception e) when(e is System.ComponentModel.Win32Exception or InvalidOperationException){
            Log.Error("Galaxy Buds launch failed: "+e.GetType().Name);
        }
    }
    static BitmapImage Draw(string label,PluginImageSize size){
        using var b=new BitmapBuilder(size);
        b.Clear(0xff080b13u);
        if(label!=null)b.DrawImage(File.ReadAllBytes(Path.Combine(Root,label+".png")),0,0,b.Width,b.Height,BitmapRotation.None);
        return b.ToImage();
    }
    public override BitmapImage GetButtonImage(PluginImageSize size)=>Draw("Buds",size);
    public override BitmapImage GetCommandImage(string p,PluginImageSize size)=>Draw(Client.Key(p,client!=null).Label,size);
}
