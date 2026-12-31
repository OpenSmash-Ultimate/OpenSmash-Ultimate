using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace OpenSmash;

// Linux: the desktop's performance power profile, held once for all the games this launcher starts (runtime/linux/power_profile.c
// says why a fight needs it, and does the same for a game started without the launcher). Each game used to ask for it by itself:
// a change at every start and at every end, and Fedora's service (tuned) stopped answering after a few. The hold belongs to the
// connection to the system bus, kept open until the launcher ends, however it ends. Not asked for on battery or with the power
// saver on, as the game doesn't. No service, or one that does not answer in time: nothing is held and the game starts all the same.
[SupportedOSPlatform("linux")]
static class PowerSession
{
    const string GameAsks="SSBU_POWER_PROFILE";
    static readonly TimeSpan Limit=TimeSpan.FromSeconds(10);
    static readonly (string Name,string Path)[] Services=[("org.freedesktop.UPower.PowerProfiles","/org/freedesktop/UPower/PowerProfiles"),
        ("net.hadess.PowerProfiles","/net/hadess/PowerProfiles")];
    static DBusConnection? _held;
    static bool _ours,_asking,_gone;   // (_gone: no answer once, not asked again)

    /// <summary>A game is about to start: the profile is held from the first one on, and the game is told not to ask. Waits for nothing.</summary>
    public static void BeforeGame()
    {
        if(!_ours&&!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(GameAsks)))return;   // (said by hand: the game follows it, as before)
        _ours=true;Environment.SetEnvironmentVariable(GameAsks,"0");   // (inherited by the game)
        if(_held==null&&!_gone&&!_asking&&!OnBattery("/sys/class/power_supply"))_=Hold();
    }

    static async Task Hold()
    {
        string? address=DBusAddress.System;
        if(address==null){_gone=true;return;}
        _asking=true;var bus=new DBusConnection(address);bool keep=false;
        try
        {
            await bus.ConnectAsync().AsTask().WaitAsync(Limit);
            foreach(var (name,path) in Services)
            {
                string now;
                try{now=await bus.CallMethodAsync(Get(bus,name,path),static (Message m,object? _)=>m.GetBodyReader().ReadVariantValue().GetString(),null).WaitAsync(Limit);}
                catch(DBusErrorReplyException){continue;}   // (not there under this name)
                if(now=="power-saver")return;   // (the player's own wish; asked again at the next game)
                await bus.CallMethodAsync(HoldProfile(bus,name,path)).WaitAsync(Limit);
                _held=bus;keep=true;return;
            }
            _gone=true;
        }
        catch(Exception){_gone=true;}   // (no bus, refused, or no answer: the profile stays as it is)
        finally{_asking=false;if(!keep)bus.Dispose();}
    }

    static MessageBuffer Get(DBusConnection bus,string name,string path)
    {
        using var w=bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination:name,path:path,@interface:"org.freedesktop.DBus.Properties",member:"Get",signature:"ss");
        w.WriteString(name);w.WriteString("ActiveProfile");return w.CreateMessage();
    }
    static MessageBuffer HoldProfile(DBusConnection bus,string name,string path)
    {
        using var w=bus.GetMessageWriter();
        w.WriteMethodCallHeader(destination:name,path:path,@interface:name,member:"HoldProfile",signature:"sss");
        w.WriteString("performance");w.WriteString("Super Smash Bros. Ultimate is being played");w.WriteString("opensmash");return w.CreateMessage();
    }

    /// <summary>One battery that is giving power (a controller's or a mouse's has the scope "Device"): power_profile.c on_battery.</summary>
    internal static bool OnBattery(string supplies)
    {
        static string Read(string file){try{return File.ReadAllText(file).Trim();}catch(Exception e) when(e is IOException or UnauthorizedAccessException){return "";}}
        try{return Directory.EnumerateDirectories(supplies).Any(d=>Read(Path.Combine(d,"scope"))!="Device"&&Read(Path.Combine(d,"status"))=="Discharging");}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return false;}
    }
}
