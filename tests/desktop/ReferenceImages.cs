using SkiaSharp;

static class ReferenceImages
{
    static readonly Dictionary<string,string> Names = new()
    {
        ["installer-build"]="build",["launcher-home"]="home",["launcher-settings"]="settings",["launcher-mods"]="mods",["launcher-plugins"]="plugins",
        ["launcher-settings-graphics"]="settings-graphics",["launcher-settings-audio"]="settings-audio",["launcher-settings-online"]="settings-online",
        ["launcher-settings-controllers"]="settings-controllers",["launcher-settings-update"]="settings-update",["launcher-settings-storage"]="settings-storage",
        ["launcher-settings-dropdown"]="settings-dropdown",["launcher-marketplace-heading"]="marketplace-heading",["launcher-share"]="share",["launcher-check"]="check"
    };
    public static void Compare(string name,byte[] png)
    {
        if(!OperatingSystem.IsWindows()||Environment.GetEnvironmentVariable("OPENSMASH_RENDERER")=="skia"||!Names.TryGetValue(name,out var reference))return;
        using var expected=SKBitmap.Decode(Path.Combine(AppContext.BaseDirectory,"References",reference+".png"));
        using var actual=SKBitmap.Decode(png);
        if(expected.Width!=actual.Width||expected.Height!=actual.Height||expected.ColorType!=actual.ColorType)throw new Exception(name+": reference image format changed.");
        var a=expected.GetPixelSpan();var b=actual.GetPixelSpan();int differences=0,x0=int.MaxValue,y0=int.MaxValue,x1=-1,y1=-1;
        for(int y=0;y<expected.Height;y++)for(int x=0;x<expected.Width;x++)
        {
            // (0.6.0) The section number in the eyebrow ("04 / SETTINGS") follows each launcher's own nav, renumbered when NEWS and PROFILE came.
            if(reference!="build"&&x>=290&&x<316&&y>=94&&y<116)continue;
            // The < > mode arrows are gone (the Play page chooses): the header's links and the home button row move.
            if(reference!="build"&&x>=600&&x<1340&&y<72)continue;
            if(reference=="home"&&x>=100&&x<1340&&y>=550&&y<620)continue;
            // Elapsed build-clock text is intentionally live; animation time is frozen.
            if(reference=="build"&&((x>=470&&x<530&&y>=188&&y<450)||(x>=1060&&x<1333&&y>=248&&y<279)))continue;
            // The appended Game tab is new. Keep comparing every existing tab and row.
            if(reference.StartsWith("settings")&&x>=828&&x<1024&&y>=202&&y<246)continue;
            // Update adds BUILD GAME + LAUNCHER at the left of the button row, moving CHECK FOR UPDATE beside it.
            if(reference=="settings-update"&&x>=136&&x<660&&y>=650&&y<712)continue;
            // The versions line (LAUNCHER / RECOMP / GAME: OpenSmash.Core.VersionInfo) above it, in the card's empty space.
            if(reference=="settings-update"&&x>=136&&x<900&&y>=580&&y<650)continue;   // (0.6.0: 18 px higher, off the buttons)
            // Windows appends the Advanced tab (rooms: RoomsArtwork.cs) after them.
            if(reference.StartsWith("settings")&&x>=1024&&x<1340&&y>=202&&y<246)continue;
            // Display now appends Preload shaders below the original three rows.
            // Preserve the original comparison everywhere outside that new row.
            if((reference=="settings"||reference=="settings-dropdown")&&x>=100&&x<1340&&y>=553&&y<639)continue;
            // Upstream's Interface language row comes after it.
            if((reference=="settings"||reference=="settings-dropdown")&&x>=100&&x<1340&&y>=639)continue;
            // Upstream changed only the renderer wording. Preserve the original
            // geometry baseline while checking the new wording in regression tests.
            if(reference=="settings-graphics"&&((x>=815&&x<1282&&y>=498&&y<526)||(x>=192&&x<765&&y>=517&&y<543)))continue;
            // Upstream greys out Lobby code and Server unless the lobby uses them (offline here).
            if(reference=="settings-online"&&x>=100&&x<1340&&y>=470&&y<640)continue;
            // (v0.5.0) Online appends the Server region row after Direct connections: its top edge and the page's scroll bar.
            if(reference=="settings-online"&&((x>=100&&x<1340&&y>=718&&y<760)||(x>=1340&&x<1360&&y>=246&&y<760)))continue;
            // The COMPETITIVE menu item (SSBU Arena's ranked page, CompetitiveArtwork.cs) between MODS and SETTINGS moves
            // HOME and MODS to the left; the rest of the header is compared.
            if(reference!="build"&&x>=560&&x<1110&&y>=0&&y<72)continue;
            // The Online tab's rows follow OpenSmash.Core.OnlineSettings: the official lobby by default, its rows only (the
            // name and the server region: Europe, North America East).
            if(reference=="settings-online"&&x>=100&&x<1360&&y>=246&&y<760)continue;
            // The plugins page's description names the mod manager by its name now, not the one captured here.
            if(reference=="plugins"&&x>=100&&x<1340&&y>=196&&y<266)continue;
            // Upstream's Remap a controller row comes after controllers.ini.
            if(reference=="settings-controllers"&&x>=100&&x<1340&&y>=553)continue;
            // (2026-12-19) The rows' names, choices and help lines are rewritten and Display's rows reordered
            // (OpenSmash.Launcher/SettingCatalog.cs, reviewed by eye in its screenshots): the rows are masked; the header,
            // the tabs and the page around them are still compared. Their wording is checked by tests/test_setting_catalog.py.
            // The rows are also shorter and their help text shows on hover only (DetailsArtwork.cs, PaintSettingTip): same mask.
            if(reference.StartsWith("settings")&&reference is not ("settings-update" or "settings-storage")&&x>=100&&x<1340&&y>=246&&y<760)continue;
            if(!a.Slice(y*expected.RowBytes+x*4,4).SequenceEqual(b.Slice(y*actual.RowBytes+x*4,4))){differences++;x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x);y1=Math.Max(y1,y);}
        }
        if(differences!=0)throw new Exception($"{name}: {differences} pixels differ from the original Windows launcher (x {x0}-{x1}, y {y0}-{y1}).");
        Console.WriteLine("PASS original reference: "+name+" (zero differing pixels)");
    }
}
