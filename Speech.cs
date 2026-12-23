using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Loupedeck;
namespace Loupedeck.MXSuperwhisperPlugin;

// Holding only starts after a fresh check. Release cannot issue a stop for
// a recording that was started by a different action.
internal sealed class SpeechGesture {
    internal bool Down,Recording,Attempted;
    internal string Press(){if(!Down){Down=true;Attempted=false;}return null;}
    internal string Hold(string status){
        if(!Down || Attempted)return null;
        Attempted=true;
        Recording=status is "input" or "off";
        return Recording?"Start":null;
    }
    internal string Release(bool cancelled=false){
        if(!Down)return null;
        Down=false;
        if(Recording){Recording=false;return "Stop";}
        return cancelled || Attempted?null:"Hint";
    }
}

public sealed class Speech:PluginDynamicCommand {
    internal const string Panel="$MXSuperwhisper___#DynamicFolder___DynamicFolder#Loupedeck.MXSuperwhisperPlugin.DictationPanel";
    readonly object gate=new();
    readonly SpeechGesture gesture=new();
    Timer poll,limit;
    long feedbackUntil;
    string feedback;
    void Notice(string label){
        feedback=label;
        feedbackUntil=Environment.TickCount64+2100;
    }
    volatile bool field;
    int checking;
    long token;
    public Speech():base("Speech","Hold to speak and release to finish.","Dictation"){}
    readonly object probeGate=new();
    Process probe;
    volatile bool loaded;
    bool? trusted;
    bool readyConfirmed;
    void Disconnect(){
        try{probe?.StandardInput.Close();}catch{}
        probe?.Dispose();probe=null;
    }
    string FocusStatus(){
        lock(probeGate){
            if(!loaded)return "unknown";
            try{
                if(probe==null || probe.HasExited){
                    Disconnect();
                    var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Library","Application Support","MXSuperwhisper");
                    probe=Process.Start(new ProcessStartInfo(Path.Combine(root,"Editable")){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,CreateNoWindow=true});
                }
                probe.StandardInput.WriteLine("check");
                probe.StandardInput.Flush();
                var line=probe.StandardOutput.ReadLineAsync();
                if(!line.Wait(850)){probe.Kill();Disconnect();return "unknown";}
                var status=line.Result;
                var allowed=status is "input" or "off" or "secure";
                if(trusted!=allowed){
                    trusted=allowed;
                    if(allowed)Log.Info("Speech accessibility available");
                    else Log.Error("Speech requires Accessibility for field detection");
                }
                if(status=="input" && !readyConfirmed){
                    readyConfirmed=true;Log.Info("Speech field detection ready");
                }
                return status;
            }catch{Disconnect();return "unknown";}
        }
    }
    protected override bool OnLoad(){
        lock(gate){loaded=true;poll?.Dispose();poll=new Timer(_=>Poll(),null,0,750);}
        return true;
    }
    void Poll(){
        if(Interlocked.Exchange(ref checking,1)!=0)return;
        try{
            var next=FocusStatus()=="input";
            lock(gate){
                if(poll==null)return;
                if(feedback!=null && Environment.TickCount64>=feedbackUntil)feedback=null;
                else if(next==field)return;
                field=next;
            }
            Redraw();
        }finally{Volatile.Write(ref checking,0);}
    }
    void Redraw(){try{if(IsInitialized)ActionImageChanged();}catch(Exception e){Log.Error(e.GetType().Name);}}
    protected override bool OnUnload(){
        lock(gate){loaded=false;poll?.Dispose();poll=null;End(true);}
        lock(probeGate)Disconnect();
        return true;
    }
    void Begin(long expected){
        if(!gesture.Down || gesture.Attempted || !loaded)return;
        var ready=FocusStatus();
        if(gesture.Hold(ready)!="Start"){
            Log.Info("Speech hold skipped: secure field or focus check unavailable");
            Notice(ready=="secure"?"Secure":"Access");
        }else try{
            Log.Info("Speech hold: requesting start");
            Whisper.Run("Start");
            limit=new Timer(_=>{lock(gate){if(token!=expected)return;End(true);}Redraw();},null,60000,Timeout.Infinite);
        }catch(Exception e){gesture.Recording=false;Log.Error("Speech start failed: "+e.GetType().Name);Notice("Error");}
    }
    void End(bool cancel){
        token++;
        limit?.Dispose();limit=null;
        var action=gesture.Release(cancel);
        if(action=="Stop"){
            try{Whisper.Run("Stop");Log.Info("Speech stop requested");}
            catch(Exception e){Log.Error("Speech stop failed: "+e.GetType().Name);Notice("Error");}
        }
        if(action=="Hint")Notice("Hint");
    }
    protected override bool ProcessButtonEvent2(string parameter,DeviceButtonEvent2 button){
        lock(gate){
            if(button.EventType!=DeviceButtonEventType.RepeatPress)Log.Info("Speech key: "+button.EventType);
            switch(button.EventType){
                case DeviceButtonEventType.Press:
                    if(!gesture.Down){
                        feedback=null;gesture.Press();
                        ++token;
                        
                    }
                    break;
                case DeviceButtonEventType.LongPress:Begin(token);break;
                case DeviceButtonEventType.Release:End(false);break;
            }
        }
        Redraw();return true;
    }
    protected override void RunCommand(string p){
        lock(gate)Notice("Hint");
        Redraw();
    }
    protected override BitmapImage GetCommandImage(string p,PluginImageSize size){
        lock(gate)return Whisper.Draw(gesture.Recording?"Stop":feedback??(field?"Hold":"Speech"),size);
    }
}
