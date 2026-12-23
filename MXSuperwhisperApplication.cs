[assembly: System.Runtime.Versioning.TargetFramework(".NETCoreApp,Version=v10.0")]
[assembly: System.Reflection.AssemblyVersion("1.1.5.0")]

namespace Loupedeck.MXSuperwhisperPlugin
{
    using System;
    using System.IO;
    using System.Text.Json;
    using System.Threading;


    public class MXSuperwhisperApplication : ClientApplication
    {
        public MXSuperwhisperApplication()
        {
        }

        protected override String GetProcessName() => "";

        protected override String GetBundleName() => "";

        public override ClientApplicationStatus GetApplicationStatus() => ClientApplicationStatus.Unknown;
    }

    // Both builds publish only successful dispatches. These events never start
    // recording, report microphone state or carry text from the focused app.
    internal static class WhisperCompanion
    {
        static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".mx-keypad");
        static double Now=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()/1000d;

        internal static bool? Availability(string root,double now)
        {
            try {
                var file=new FileInfo(Path.Combine(root,"health.json"));
                if(!file.Exists || file.Length>8192 || file.LinkTarget!=null)return null;
                using var document=JsonDocument.Parse(File.ReadAllBytes(file.FullName));
                var health=document.RootElement;
                if(!health.GetProperty("ready").GetBoolean() ||
                   now-health.GetProperty("time").GetDouble() is <0 or >=15)return null;
                return health.GetProperty("superwhisper").GetBoolean();
            } catch(Exception) { return null; } // Companion is optional.
        }

        internal static void Report(string status)=>Publish(Root,status,Now);
        internal static bool Publish(string root,string status,double now)
        {
            if(status is not ("Start" or "Stop" or "Toggle") || Availability(root,now)==null)return false;
            try {
                var inbox=new DirectoryInfo(Path.Combine(root,"inbox"));
                if(!inbox.Exists || inbox.LinkTarget!=null || inbox.Parent.LinkTarget!=null)return false;
                var path=Path.Combine(inbox.FullName,Guid.NewGuid().ToString("N"));
                var options=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.Write};
                if(!OperatingSystem.IsWindows())options.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
                var stream=new FileStream(path+".tmp",options);
                try {
                    using(stream)JsonSerializer.Serialize(stream,new {provider="Superwhisper",id="desktop",status,time=now});
                    File.Move(path+".tmp",path+".json");
                } finally {File.Delete(path+".tmp");}
                return true;
            } catch(Exception) { return false; } // Never interrupt Stop or the hold safety timer.
        }

        // Availability only. No dot without a fresh companion heartbeat.
        internal static void DrawAvailability(BitmapBuilder b)
        {
            if(Availability(Root,Now) is bool running)
                b.FillCircle(b.Width*.86f,b.Height*.14f,b.Width*.045f,
                             BitmapColor.FromRgb(running?0x6dcaffu:0x788394u));
        }

        internal static Timer Watch(Action refresh)
        {
            bool? previous=Availability(Root,Now);
            return new Timer(_=>{
                var next=Availability(Root,Now);
                if(previous==next)return;
                previous=next;
                try {refresh();} catch(Exception) { /* Host may be unloading the action. */ }
            },null,2000,2000);
        }
    }
}
