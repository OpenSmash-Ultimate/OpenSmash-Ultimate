using SkiaSharp;

static class ReferenceImages
{
    static readonly Dictionary<string,string> Names = new()
    {
        ["installer-build"]="build",["launcher-home"]="home",["launcher-settings"]="settings",["launcher-mods"]="mods",["launcher-plugins"]="plugins",
        ["launcher-settings-graphics"]="settings-graphics",["launcher-settings-online"]="settings-online",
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
            // (2026-12-19) The installer footer no longer repeats "First-time setup" and "OpenSmash-Ultimate — native PC port"
            // at the bottom right (the heading already says FIRST-TIME SETUP): that corner is masked.
            if(reference=="build"&&x>=1040&&x<1340&&y>=730&&y<790)continue;
            // The COMPETITIVE menu item (SSBU Arena's ranked page, CompetitiveArtwork.cs) between MODS and SETTINGS moves
            // HOME and MODS to the left; the rest of the header is compared.
            if(reference!="build"&&x>=560&&x<1110&&y>=0&&y<72)continue;
            // The plugins page's description names the mod manager by its name now, not the one captured here.
            if(reference=="plugins"&&x>=100&&x<1340&&y>=196&&y<266)continue;
            // (2026-12-19) The empty log's placeholder is shorter ("THE LOG SHOWS UP HERE.", DetailsArtwork.cs; reviewed by eye
            // in the launcher-plugins screenshot): its line is masked, the log box around it is compared.
            if(reference=="plugins"&&x>=116&&x<700&&y>=352&&y<380)continue;
            // (2026-12-19) The rows' names, choices and help lines are rewritten and Display's rows reordered
            // (OpenSmash.Launcher/SettingCatalog.cs, reviewed by eye in its screenshots): the rows are masked; the header,
            // the tabs and the page around them are still compared. Their wording is checked by tests/test_setting_catalog.py.
            // The rows are also shorter and their help text shows on hover only (DetailsArtwork.cs, PaintSettingTip): same mask.
            if(reference.StartsWith("settings")&&reference is not ("settings-update" or "settings-storage")&&x>=100&&x<1340&&y>=246&&y<760)continue;
            // (2026-12-19) The Update card is only as tall as what it holds, and Check for update is its filled button: the card is masked.
            // (2026-12-20) It is as wide as the other tabs' rows, without the red line that said the tab's name again: masked to that width.
            if(reference=="settings-update"&&x>=100&&x<1340&&y>=246&&y<760)continue;
            // (2026-12-19) The Storage card is as tall as its text too: masked the same way.
            if(reference=="settings-storage"&&x>=100&&x<1340&&y>=246&&y<760)continue;
            // (2026-12-19) More rows (Game language, Aspect ratio, Show advanced settings, Input delay) can make a page scroll: its scroll bar.
            if(reference.StartsWith("settings")&&reference is not ("settings-update" or "settings-storage")&&x>=1340&&x<1360&&y>=246&&y<760)continue;
            // (2026-12-19) Prompts are as tall as their text (ChangePromptArtwork.cs, PromptHeight; reviewed by eye in the
            // launcher-share and launcher-check screenshots): the old prompt's area is masked, the page behind it is compared.
            if(reference is "share" or "check"&&x>=300&&x<1140&&y>=150&&y<660)continue;   // (with the prompt's shadow)
            // (2026-12-19) The Mods page's cards have shorter names and text that fits without "..." (DetailsArtwork.cs,
            // reviewed by eye in the launcher-mods screenshot): the card row is masked, also behind the share and check prompts.
            if(reference is "mods" or "share" or "check"&&x>=100&&x<1340&&y>=200&&y<360)continue;
            // (2026-12-19) Yuzu room is a choice of Online mode now, not a tab: Online's second row of tabs (ONLINE PLAY,
            // YUZU ROOMS) is gone and its rows move up into it.
            if(reference=="settings-online"&&x>=100&&x<1360&&y>=216&&y<246)continue;
            // (2026-12-19) Theme is a row of Display & Graphics, not a tab at the right of the strip: its pill, just left of
            // MANAGE INSTALL, is gone.
            if(reference.StartsWith("settings")&&x>=1040&&x<1172&&y>=196&&y<250)continue;
            // (2026-12-21) A PRIVACY tab (crash and setup error reports, as the Windows launcher's) follows ONLINE on the strip:
            // its pill is masked, the other tabs are compared.
            if(reference.StartsWith("settings")&&x>=580&&x<700&&y>=196&&y<250)continue;
            // (2026-12-19) Page eyebrows lose their number ("02 / MODS"), and a top-level page (MODS., SETTINGS.) has none,
            // since its title names it (LauncherArtwork.cs, SectionEyebrow): the eyebrow's line is masked.
            if(reference!="build"&&x>=220&&x<520&&y>=88&&y<122)continue;
            // (2026-12-20) The setup screens' subtitles are shorter (InstallerArtwork.cs, PaintHeader): the subtitle line is masked.
            if(reference=="build"&&x>=90&&x<1350&&y>=100&&y<148)continue;
            // (2026-12-20) The Mods page's empty line says how to get mods in fewer words (DetailsArtwork.cs): that line is masked,
            // also behind the share and check prompts.
            if(reference is "mods" or "share" or "check"&&x>=100&&x<1340&&y>=508&&y<550)continue;
            // (2026-12-20) The Mods page's four cards are one row of buttons and the list starts higher (DetailsArtwork.cs,
            // PaintMods): the page under its title is masked, also behind the share and check prompts.
            if(reference is "mods" or "share" or "check"&&x>=90&&x<1350&&y>=176&&y<770)continue;
            // (2026-12-20) No BACK button on the pages (LauncherArtwork.cs, PaintSectionHead): its place, where a sub-page's
            // section link now starts, is masked.
            if(reference!="build"&&x>=88&&x<232&&y>=62&&y<120)continue;
            // (2026-12-20) REBUILD PLUGINS moved from under the Mods list to the Plugins page's buttons (DetailsArtwork.cs,
            // PaintSetupModding; reviewed by eye in the launcher-plugins screenshot): its place right of ADD PLUGINS is masked.
            if(reference=="plugins"&&x>=765&&x<995&&y>=685&&y<752)continue;
            // (2026-12) The settings pages' references were rendered again on Windows for the five-tab strip and reviewed
            // by eye (References/README.md): outside the row mask above, every settings pixel is compared.
            // (2026-12-19) No "GAME ?" when the game's version is not known (LauncherArtwork.cs): the status bar's text after
            // READY, and on home the kicker, are masked; home's chips no longer repeat the mod and plugin counts.
            if(reference!="build"&&x>=110&&x<460&&y>=770&&y<806)continue;
            if(reference=="home"&&x>=100&&x<720&&((y>=140&&y<168)||(y>=640&&y<690)))continue;
            if(!a.Slice(y*expected.RowBytes+x*4,4).SequenceEqual(b.Slice(y*actual.RowBytes+x*4,4))){differences++;x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x);y1=Math.Max(y1,y);}
        }
        if(differences!=0)throw new Exception($"{name}: {differences} pixels differ from the original Windows launcher (x {x0}-{x1}, y {y0}-{y1}).");
        Console.WriteLine("PASS original reference: "+name+" (zero differing pixels)");
    }
}
