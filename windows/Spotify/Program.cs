using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Playback = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackInfo;
using Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using Repeat = Windows.Media.MediaPlaybackAutoRepeatMode;
using Track = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;

internal static class Program
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd,int cmd);
    static bool SpotifyPid(uint id)
    {
        try {
            using var process=Process.GetProcessById((int)id);
            return process.ProcessName.Equals("Spotify",StringComparison.OrdinalIgnoreCase);
        } catch {return false;}
    }
    static bool Front(bool minimize=false)
    {
        var window=GetForegroundWindow();
        if(window==0 || GetWindowThreadProcessId(window,out var pid)==0 || !SpotifyPid(pid))return false;
        if(minimize && window==GetForegroundWindow())ShowWindowAsync(window,6);
        return true;
    }

    // Match only Spotify's own desktop session, never the user's default media session.
    static async Task<Session?> Find()
    {
        var manager=await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        return manager.GetSessions().Where(s=>Rules.IsSpotify(s.SourceAppUserModelId))
            .OrderByDescending(s=>s.GetPlaybackInfo()?.PlaybackStatus==Status.Playing).FirstOrDefault();
    }

    // Spotify may not publish repeat, shuffle or timeline controls for the current item.
    static async Task Transport(Session session,string action)
    {
        var info=session.GetPlaybackInfo();
        var controls=info.Controls;
        switch(action){
            case "toggle" when controls.IsPlayPauseToggleEnabled: await session.TryTogglePlayPauseAsync();break;
            case "toggle" when info.PlaybackStatus==Status.Playing && controls.IsPauseEnabled: await session.TryPauseAsync();break;
            case "toggle" when info.PlaybackStatus!=Status.Playing && controls.IsPlayEnabled: await session.TryPlayAsync();break;
            case "next" when controls.IsNextEnabled: await session.TrySkipNextAsync();break;
            case "previous" when controls.IsPreviousEnabled: await session.TrySkipPreviousAsync();break;
            case "shuffle" when controls.IsShuffleEnabled && info.IsShuffleActive is bool active:
                await session.TryChangeShuffleActiveAsync(!active);break;
            case "repeat" when controls.IsRepeatEnabled && info.AutoRepeatMode is Repeat current:
                await session.TryChangeAutoRepeatModeAsync(current==Repeat.None ? Repeat.List : Repeat.None);break;
            case "rewind" or "forward" when controls.IsPlaybackPositionEnabled:
                var t=session.GetTimelineProperties();
                if(t.MaxSeekTime<=t.MinSeekTime)return;
                var pos=Position(t,info)+(action=="rewind" ? -15:15);
                var target=Math.Clamp(pos,t.MinSeekTime.TotalSeconds,t.MaxSeekTime.TotalSeconds);
                await session.TryChangePlaybackPositionAsync(TimeSpan.FromSeconds(target).Ticks);
                break;
            default:return;
        }
        await Task.Delay(120);
    }
    static double Position(GlobalSystemMediaTransportControlsSessionTimelineProperties t,Playback info)
    {
        double rate=info.PlaybackStatus==Status.Playing ? info.PlaybackRate??1:0;
        double elapsed=(DateTimeOffset.UtcNow-t.LastUpdatedTime).TotalSeconds;
        return t.Position.TotalSeconds+(elapsed is >0 and <86400 ? rate*elapsed:0);
    }

    // Use the Windows mixer session for Spotify on its own output, never the endpoint volume.
    static string Volume(string action,int restore)
    {
        try {
            using var enumerator=new MMDeviceEnumerator();
            foreach(var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render,DeviceState.Active))
            using(device){
                var list=device.AudioSessionManager.Sessions;
                for(int i=0;i<list.Count;i++){
                    using var session=list[i];
                    if(!SpotifyPid(session.GetProcessID))continue;
                    var volume=session.SimpleAudioVolume;
                    int current=volume.Mute ? 0:(int)Math.Round(volume.Volume*100);
                    int target=Rules.Volume(current,action,restore);
                    if(target!=current){
                        if(target==0)volume.Mute=true;
                        else {volume.Volume=target/100f;volume.Mute=false;}
                    }
                    return target.ToString();
                }
            }
        } catch { /* no local audio session */ }
        return "-";
    }

    static async Task Artwork(Track track)
    {
        var key=Console.ReadLine();
        if(track.Thumbnail==null || key!=Rules.Key(track.Title,track.Artist,track.AlbumTitle))return;
        using var source=await track.Thumbnail.OpenReadAsync();
        if(source.Size is 0 or >4194304)return;
        var decoder=await BitmapDecoder.CreateAsync(source);
        if(decoder.PixelWidth is 0 or >4096 || decoder.PixelHeight is 0 or >4096)return;
        using var buffer=new InMemoryRandomAccessStream();
        const uint edge=432;
        var transform=new BitmapTransform { ScaledWidth=edge,ScaledHeight=edge,InterpolationMode=BitmapInterpolationMode.Fant };
        var pixels=await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,transform,
            ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
        var png=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,buffer);
        png.SetPixelData(BitmapPixelFormat.Bgra8,BitmapAlphaMode.Ignore,edge,edge,96,96,pixels.DetachPixelData());
        await png.FlushAsync();
        if(buffer.Size is 0 or >1048576)return;
        using var reader=new DataReader(buffer.GetInputStreamAt(0));
        if(await reader.LoadAsync((uint)buffer.Size)!=buffer.Size)return;
        var bytes=new byte[(int)buffer.Size];
        reader.ReadBytes(bytes);
        using var output=Console.OpenStandardOutput();
        output.Write(bytes);
    }
    static void Report(Session session,Track track,string volume)
    {
        var info=session.GetPlaybackInfo();
        var playing=info.PlaybackStatus==Status.Playing;
        string progress="-";
        try {
            var t=session.GetTimelineProperties();
            var duration=(t.EndTime-t.StartTime).TotalSeconds;
            if(playing && duration>0)
                progress=((int)Math.Clamp((Position(t,info)-t.StartTime.TotalSeconds)*1000/duration,0,1000)).ToString();
        } catch { /* missing timeline */ }
        string key=track.Thumbnail==null?"-":Rules.Key(track.Title,track.Artist,track.AlbumTitle);
        var shuffle=!info.Controls.IsShuffleEnabled ? "-" : info.IsShuffleActive switch {true=>"on",false=>"off",_=>"-"};
        var repeat=!info.Controls.IsRepeatEnabled ? "-" : info.AutoRepeatMode switch {null=>"-",Repeat.None=>"off",_=>"on"};
        Console.WriteLine(string.Join('\t',"ok",Rules.Field(track.Title),Rules.Field(track.Artist),volume,shuffle,repeat,
            key,progress,playing?"playing":"paused",Front()?"front":"background"));
    }

    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding=new UTF8Encoding(false);
        string action=args.FirstOrDefault()??"status";
        try{
            if(action=="back")Front(true);
            if(action=="open")Process.Start(new ProcessStartInfo("spotify:"){UseShellExecute=true});
            var session=await Find();
            if(session==null){
                if(action!="artwork")Console.WriteLine("closed\t-\t-\t-\t-\t-\t-");
                return 0;
            }
            if(action=="artwork"){await Artwork(await session.TryGetMediaPropertiesAsync());return 0;}
            await Transport(session,action);
            var volume=Volume(action,int.TryParse(args.ElementAtOrDefault(1),out var restore)?restore:10);
            Report(session,await session.TryGetMediaPropertiesAsync(),volume);
            return 0;
        }
        catch {
            if(action!="artwork")Console.WriteLine("failed\t-\t-\t-\t-\t-\t-");
            return 1;
        }
    }
}
