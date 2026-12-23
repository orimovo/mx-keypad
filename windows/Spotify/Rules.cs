using System.Security.Cryptography;
using System.Text;

internal static class Rules
{
    internal static bool IsSpotify(string id)=>
        string.Equals(id,"Spotify.exe",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id,"Spotify",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(id,"SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify",StringComparison.OrdinalIgnoreCase);
    internal static int Volume(int current,string action,int restore)=>action switch{
        "louder"=>Math.Min(current+10,100),"quieter"=>Math.Max(current-10,0),"mute"=>0,
        "unmute" when current==0 && restore is >0 and <=100=>restore,_=>current
    };
    internal static string Key(string title,string artist,string album)=>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',title,artist,album))));
    internal static string Field(string value){
        var text=string.Concat(value.Where(c=>!char.IsControl(c)).Take(256)).Trim();
        return text.Length==0?"-":text;
    }
}
