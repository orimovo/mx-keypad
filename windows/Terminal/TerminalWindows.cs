using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Loupedeck.MXTerminalPlugin;

// In-process adapter for the same list/new/focus protocol as TerminalWindow on macOS.
internal static class TerminalWindows {
    const uint GW_OWNER = 4;
    const int SW_RESTORE = 9;
    delegate bool WindowCallback(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll", SetLastError=true)]
    static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // HWNDs use 32 significant bits even on 64-bit Windows. Include the owner
    // PID so a recycled handle in a different process cannot redirect a press.
    internal static long Token(int pid, IntPtr hwnd) =>
        pid > 0 && hwnd != IntPtr.Zero ? ((long)pid << 32) | unchecked((uint)hwnd.ToInt64()) : 0;

    static Dictionary<long, IntPtr> Enumerate(){
        var owners = new HashSet<uint>();
        foreach(var process in Process.GetProcessesByName("WindowsTerminal")){
            using(process) owners.Add((uint)process.Id);
        }
        var results = new Dictionary<long, IntPtr>();
        if(owners.Count == 0)return results;
        if(!EnumWindows((hwnd, _) => {
            if(IsWindowVisible(hwnd) && GetWindow(hwnd,GW_OWNER)==IntPtr.Zero &&
               GetWindowThreadProcessId(hwnd,out uint pid)!=0 && owners.Contains(pid)){
                long token=Token((int)pid,hwnd);
                if(token>0)results[token]=hwnd;
            }
            return true;
        },IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return results;
    }

    // Do not leak shell input or project names from user-controlled window
    // titles. Windows Terminal exposes no reliable per-window job status.
    internal static string Rows(IEnumerable<long> ids) =>
        string.Join("\n",ids.Where(id=>id>0).Distinct().OrderBy(id=>id)
            .Select((id,i)=>FormattableString.Invariant($"{id}\tWin {i+1}\tunknown")));

    internal static IntPtr Resolve(Dictionary<long,IntPtr> current,string input){
        if(!long.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out long id) ||
           id<=0 || !current.TryGetValue(id,out var hwnd)) throw new IOException("Terminal window closed");
        return hwnd;
    }

    static void Focus(string input,int timeout){
        var hwnd=Resolve(Enumerate(),input);
        if(IsIconic(hwnd)){
            if(!ShowWindowAsync(hwnd,SW_RESTORE))throw new IOException("Restore failed");
            var wait=Stopwatch.StartNew();
            while(IsIconic(hwnd) && wait.ElapsedMilliseconds<Math.Min(timeout,750))Thread.Sleep(15);
        }
        // The restore is asynchronous. Check ownership again before requesting focus.
        if(Resolve(Enumerate(),input)!=hwnd || IsIconic(hwnd))throw new IOException("Window changed");
        if(GetForegroundWindow()!=hwnd && !SetForegroundWindow(hwnd))
            throw new IOException("Windows declined foreground activation");
    }

    internal static ProcessStartInfo LaunchInfo(string localData){
        if(!Path.IsPathFullyQualified(localData))throw new IOException("Missing local application data");
        string alias=Path.Combine(localData,"Microsoft","WindowsApps","wt.exe");
        return new ProcessStartInfo(alias){UseShellExecute=false,ArgumentList={"-w","new"}};
    }

    internal static string Invoke(int timeout,params string[] args){
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        switch(args){
            case ["list"]:
            case ["list","--request-access"]: return Rows(Enumerate().Keys);
            case ["focus",var id]: Focus(id,timeout); return "";
            case ["new"]:
                // Start only the Windows Terminal execution alias. Never search
                // the host's working directory or pass window data to a shell.
                var info=LaunchInfo(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                using(var process=Process.Start(info)){
                    if(process==null)throw new IOException("Windows Terminal did not start");
                    if(process.WaitForExit(Math.Min(timeout,350)) && process.ExitCode!=0)
                        throw new IOException("Windows Terminal rejected launch");
                }
                return "";
            default: throw new ArgumentException("Unknown terminal action");
        }
    }
}
