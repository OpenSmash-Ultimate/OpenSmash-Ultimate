using System.Reflection;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Launcher;

// The Discord account, the lobby feed and Rich Presence (ported from main's launcher). The vectors are
// tools/nex/board.py's (player_id, account_hash, signature) and RFC 7636's PKCE example.
static class CommunityChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    public static void Run(string temporary)
    {
        string root=Path.Combine(temporary,"community "+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var token=new DiscordToken{Access="acc",Refresh="ref",Scope="identify openid",UserId="123456789012345678",Username="user",DisplayName="Shown Name",Avatar="abc",ExpiresAt=1900000000};
        DiscordAccount.Save(root,token);
        Check(File.Exists(Path.Combine(root,"config","discord_token.txt")),"the Discord token goes to config/discord_token.txt (shared with the game)");
        var back=DiscordAccount.Load(root);
        Check(back!=null&&back.Access=="acc"&&back.Refresh=="ref"&&back.Scope=="identify openid"&&back.UserId==token.UserId&&back.Shown=="Shown Name"&&back.Avatar=="abc"&&back.ExpiresAt==1900000000,"the Discord token file round-trips every field");
        DiscordAccount.SignOut(root);
        Check(DiscordAccount.Load(root)==null,"signing out deletes the token");
        Check(DiscordAccount.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")=="E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM","PKCE S256 challenge matches RFC 7636");
        string nsa="0123456789abcdef",player=DiscordAccount.PlayerId(nsa);
        Check(player=="c482daf7b5ec44a2","player id matches tools/nex/board.py");
        Check(DiscordAccount.AccountHash("123456789012345678")=="f747edf36c519329","account hash matches tools/nex/board.py");
        Check(DiscordAccount.Sign(nsa,"me",player,1700000000,"")=="d84f8e4fe1b9ee8aa98f1288165d248f704d5a6ac6aadc9ba400c055b89ff884","GET /gsp/me signature matches tools/nex/board.py");
        Check(DiscordAccount.Sign(nsa,"link",player,1700000000,"tok\n1")=="a0b324b5f829e92476cfa7fd1e5907bba90f47e529239ced95c38c6a58822a63","POST /gsp/link signature matches tools/nex/board.py");
        Check(DiscordAccount.FighterName(29)=="Mr. Game & Watch"&&DiscordAccount.FighterName(85)=="Sora","GSP fighter names follow the records' save numbers (#394)");

        var status=CommunityFeed.ParseStatus("{\"online\":12,\"rooms\":4,\"open_rooms\":3,\"arenas\":1,\"playing\":8,\"ranked\":40}");
        Check(status!=null&&status.Online==12&&status.OpenRooms==3&&status.Rooms==4,"status.json gives players online and open rooms");
        Check(CommunityFeed.ParseStatus("<html>")==null&&CommunityFeed.ParseStatus("{}")==null,"a page that is not status.json is refused");
        var rows=string.Join(",",Enumerable.Range(1,12).Select(i=>$"{{\"rank\":{13-i},\"id\":\"id{13-i}\",\"gsp\":{1000000-i},\"fighter\":29{(i==12?",\"name\":\"Me\\u0007 \"":"")}}}"));
        string board="{\"ranked\":120,\"players\":["+rows+"]}";
        var parsed=CommunityFeed.ParseBoard(board);
        Check(parsed is {Ranked:120} p&&p.Top.Count==10&&p.Top[0].Rank==1&&p.Top[0].Name=="Me"&&p.Top[9].Rank==10,"leaderboard.json gives the top 10, best first, names cleaned");
        Check(CommunityFeed.Who(parsed!.Value.Top[1])=="Mr. Game & Watch player","an unnamed row shows its main fighter");
        var view=new OpenSmash.Visuals.CommunityView();
        Check(!view.Asked,"before the first answer the lobby is being asked");
        view.Apply(status,board,"id2");
        Check(view.Asked&&view.Up&&view.Top.Count==10&&view.Mine?.Rank==2&&view.Ranked==120,"a lobby that answers shows online numbers, the top 10 and the player's row");
        view.Apply(null,null,"id2");
        Check(view.Asked&&!view.Up&&view.Lobby?.Online==12&&view.Top.Count==10,"a lobby that does not answer counts as offline, the last numbers kept");

        string build=Path.Combine(root,"build");Directory.CreateDirectory(build);
        string? before=Environment.GetEnvironmentVariable("SSBU_DISCORD");
        try
        {
            Environment.SetEnvironmentVariable("SSBU_DISCORD",null);
            Check(DiscordPresence.SdkPath(build)==null&&DiscordPresence.Start(build,"123456789012345678")==null,"Rich Presence is off without the SDK library");
            File.WriteAllText(Path.Combine(build,"discord_partner_sdk.dll"),"not a library");
            Check((DiscordPresence.SdkPath(build)!=null)==OperatingSystem.IsWindows(),"the SDK library is looked for on Windows only (the only system it is fetched for)");
            Check(DiscordPresence.Start(build,"")==null,"Rich Presence is off without discord.txt's application id");
            Check(DiscordPresence.Start(build,"123456789012345678")==null,"a library that does not load leaves Rich Presence off");
            Environment.SetEnvironmentVariable("SSBU_DISCORD","0");
            Check(DiscordPresence.SdkPath(build)==null&&DiscordPresence.Start(build,"123456789012345678")==null,"SSBU_DISCORD=0 turns Rich Presence off");
        }
        finally{Environment.SetEnvironmentVariable("SSBU_DISCORD",before);}
    }

    // A pre-release says TEST VERSION and its version at the lower left of the header and in the window's title; a version
    // without suffix draws not one pixel more. Down to the smallest window.
    public static void TestLabel(string root,string? screenshotDir)
    {
        // (a folder without a built game too: setup's pages have a header of their own)
        string fresh=Directory.CreateTempSubdirectory("opensmash-label-").FullName;
        Directory.CreateDirectory(Path.Combine(fresh,"runtime"));Directory.CreateDirectory(Path.Combine(fresh,"tools"));File.WriteAllText(Path.Combine(fresh,"tools","os_mods.py"),"");
        try{LabelIn(root,screenshotDir);LabelIn(fresh,null);}finally{Directory.Delete(fresh,true);}
    }
    static void LabelIn(string root,string? screenshotDir)
    {
        try
        {
            foreach(var (w,h) in new[]{(1440,810),(640,360)})
            {
                var shots=new List<SkiaSharp.SKBitmap>();
                foreach(string v in new[]{"0.6.4","0.0.0-dev","0.6.4-rc.12"})
                {
                    OpenSmash.Core.Updater.TestCurrent=OpenSmash.Core.SemVer.Parse(v);
                    var window=new MainWindow([],root,enableBackgroundActions:false);window.Show();
                    Check(window.Title=="OpenSmash"+(v.Contains("rc")?" - TEST VERSION "+v:""),v+": the window's title is "+window.Title);
                    window.Surface.FrozenTime=10;window.Width=w;window.Height=h;window.Surface.InvalidateVisual();
                    using var frame=window.CaptureRenderedFrame();using var png=new MemoryStream();frame!.Save(png);shots.Add(SkiaSharp.SKBitmap.Decode(png.ToArray()));
                    if(screenshotDir!=null)File.WriteAllBytes(Path.Combine(screenshotDir,$"label-{w}-{v}.png"),png.ToArray());
                    window.Close();
                }
                float s=h/720f;int fw=shots[0].Width,fh=shots[0].Height;
                System.Drawing.Rectangle Changed(SkiaSharp.SKBitmap a,SkiaSharp.SKBitmap b)
                {
                    int x0=fw,y0=fh,x1=-1,y1=-1;
                    for(int y=0;y<fh;y++)for(int x=0;x<fw;x++)if(a.GetPixel(x,y)!=b.GetPixel(x,y)){x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x);y1=Math.Max(y1,y);}
                    return x1<0?System.Drawing.Rectangle.Empty:System.Drawing.Rectangle.FromLTRB(x0,y0,x1+1,y1+1);
                }
                Check(Changed(shots[0],shots[1]).IsEmpty,$"{w}x{h}: no label for a version without suffix, nor for a local build");
                var box=Changed(shots[0],shots[2]);
                Check(box.Width>60*s&&box.Bottom<=80*s,$"{w}x{h}: the label is in the header and nothing else of the page moved ({box})");
                foreach(var b in shots)b.Dispose();
            }
        }
        finally{OpenSmash.Core.Updater.TestCurrent=null;}
    }

    // The Play page's line of who is online, and the Profile page: the account and the leaderboards.
    public static void Render(string root,string? screenshotDir)
    {
        var window=new MainWindow([],root,enableBackgroundActions:false);window.Show();
        var surface=window.Surface;surface.FrozenTime=10;var c=surface.Community;
        c.Enabled=true;c.HasApp=true;
        c.Apply(CommunityFeed.ParseStatus("{\"online\":7,\"open_rooms\":2}"),"{\"ranked\":3,\"players\":[{\"rank\":1,\"id\":\"a\",\"gsp\":9876543,\"fighter\":29,\"name\":\"A very long player name for testing\"},{\"rank\":2,\"id\":\"b\",\"gsp\":123456,\"fighter\":0}]}","");
        var hits=(List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        void Frame(string? name)
        {
            surface.InvalidateVisual();using var frame=window.CaptureRenderedFrame();
            if(name!=null&&screenshotDir!=null)frame!.Save(Path.Combine(screenshotDir,name+".png"));
        }
        System.Drawing.RectangleF Hit(string id)=>hits.LastOrDefault(x=>x.Id==id).R;
        c.RankedRows=OpenSmash.Core.RankedBoard.Parse("[{\"rank\":1,\"username\":\"Vex\",\"tag\":7,\"rating\":2586.2,\"wins\":9,\"losses\":2,\"tier\":\"Grandmaster\",\"tier_color\":\"#FF5A6A\",\"fighters\":[{\"fighter\":\"Joker\",\"games\":9},{\"fighter\":\"Pyra / Mythra\",\"games\":2}]},{\"rank\":2,\"username\":\"A very long player name\",\"tag\":1234,\"rating\":2411.8,\"wins\":31,\"losses\":12,\"tier\":\"Master\",\"tier_color\":\"#B98CFF\",\"fighters\":[{\"fighter\":\"Fox\",\"games\":40}]}]");
        c.RankedAsked=true;
        c.TopMastery=[new OpenSmash.Core.MasteryRow{Id="x",Name="Xia",Points=1200,Veteran=1000}];c.TopMasteryAsked=true;
        foreach(var (w,h) in new[]{(1440,810),(1280,720),(960,540),(960,1040),(800,1000)})
        {
            window.Width=w;window.Height=h;
            surface.Navigate("play");surface.FrozenTime+=5;Frame($"play-online-{w}x{h}");
            void Apart(string what,params string[] ids)
            {
                var there=hits.Where(x=>x.Id.StartsWith("play:")).ToList();
                Check(ids.All(id=>there.Any(x=>x.Id==id))&&there.All(a=>a.R.Left>=0&&a.R.Right<=w&&a.R.Bottom<=h&&there.All(b=>a.Id==b.Id||b.Id=="play:back"||a.Id=="play:back"||!a.R.IntersectsWith(b.R))),$"{what}: everything to press is there, in the window and clear of each other at {w}x{h}");
            }
            Apart("the Play page's panels","play:open:vanilla","play:open:mods");
            surface.OpenPlayMenu("mods");surface.FrozenTime+=5;Frame($"play-menu-{w}x{h}");Apart("Modded's menu","play:back","play:mods","play:mods:room");
            surface.Navigate("profile");surface.FrozenTime+=5;Frame($"profile-out-{w}x{h}");
            var signin=Hit("community:signin");
            if(hits.Any(x=>x.Id=="comp:tab:me")){Check(signin.Width>0&&signin.Right<=w,$"a narrow window's Account tab offers sign-in at {w}x{h}");surface.Activate("comp:tab:ranked");Frame($"profile-ranked-{w}x{h}");signin=default;}
            var board=Hit("community:arena-board");
            Check(board.Width>0&&signin.Right<board.Left&&board.Bottom<=h&&hits.All(x=>x.R.Right<=w+1),$"signed out, the Profile page shows the leaderboard, clear of the sign-in, at {w}x{h}");
            surface.Activate("comp:tab:me");
            surface.SetNews([new OpenSmash.Core.Notice{Id="size-one",Title="Ranked season two starts today",Text="A made-up post with enough words in it to need more than one line in a narrow window.",Button="Open Play",Page="ranked",Url="https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate"},new OpenSmash.Core.Notice{Id="size-two",Title="Version 0.6.0 is out",Text="Second."}]);
            surface.Navigate("news");surface.FrozenTime+=5;Frame($"news-{w}x{h}");
            Check(Hit("news:1").Width>0&&hits.All(x=>x.R.Right<=w+1&&x.R.Bottom<=h+1),$"News stays in the window at {w}x{h}");
            surface.Activate("news:0");surface.FrozenTime+=5;Frame($"news-post-{w}x{h}");
            Check(Hit("news:open").Width>0&&Hit("nav:back").Width>0&&hits.All(x=>x.R.Right<=w+1&&x.R.Bottom<=h+1),$"an opened post stays in the window at {w}x{h}");surface.SetNews([]);
            surface.Navigate("mods_home");surface.FrozenTime+=5;Frame($"mods-menu-{w}x{h}");surface.Navigate("mods");surface.FrozenTime+=5;Frame($"mods-{w}x{h}");
            Check(hits.Where(x=>!x.Id.StartsWith("modscroll")).All(x=>x.R.Right<=w+1),$"the Mods page stays in the window at {w}x{h}");
        }
        window.Width=1440;window.Height=810;surface.Navigate("profile");surface.FrozenTime+=5;Frame(null);
        Check(hits.Count(x=>x.Id.StartsWith("community:region:"))==4&&hits.Any(x=>x.Id=="comp:tab:mastery"),"the Profile page: the ranked board's region filter and the mastery tab");
        surface.Activate("comp:tab:mastery");Frame("profile-mastery");
        Check(hits.Any(x=>x.Id=="community:board")&&!hits.Any(x=>x.Id.StartsWith("community:region:")),"the top mastery and its full leaderboard");
        surface.Activate("comp:tab:ranked");
        c.RankedRows=new();Frame(null);
        Check(hits.Any(x=>x.Id=="community:arena-board"),"an empty ranked board: the page still links the full leaderboard");
        // OPENSMASH_MASTERY_UI=0: the GSP leaderboard in place of the mastery
        string? mastery=Environment.GetEnvironmentVariable("OPENSMASH_MASTERY_UI");
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_MASTERY_UI","0");
            c.Account=new DiscordToken{Access="x",UserId="1",DisplayName="Player"};c.Records=[new FighterGsp{Fighter=29,Gsp=500000}];
            surface.Activate("comp:tab:gsp");Frame("profile-gsp");
            Check(hits.Any(x=>x.Id=="community:board")&&hits.Any(x=>x.Id=="community:signout")&&hits.Any(x=>x.Id=="community:shown"),"OPENSMASH_MASTERY_UI=0 brings the GSP leaderboard back; the account offers the leaderboard choice and sign out");
        }
        finally{Environment.SetEnvironmentVariable("OPENSMASH_MASTERY_UI",mastery);}
        // an account: its mastery points, the mastery board of one fighter
        c.Account=null;c.AccountMode=true;c.Me=new OpenSmash.Core.Profile{Username="Vex",Tag="0007"};c.MasteryAsked=true;
        c.RankedRows=OpenSmash.Core.RankedBoard.Parse("[{\"rank\":1,\"username\":\"Vex\",\"tag\":7,\"rating\":2586.2,\"wins\":9,\"losses\":2,\"tier\":\"Grandmaster\",\"tier_color\":\"#FF5A6A\",\"fighters\":[{\"fighter\":\"Joker\",\"games\":9}]}]");
        c.Mastery=OpenSmash.Core.Mastery.Merge([OpenSmash.Core.Mastery.ParseMe("{\"fighters\":[{\"fighter\":\"pzenigame\",\"points\":500,\"veteran\":1000,\"games\":12,\"wins\":7}]}")]);
        surface.Activate("comp:tab:ranked");Frame("profile-account");
        Check(hits.Any(x=>x.Id=="community:signout")&&hits.Any(x=>x.Id=="community:shown")&&c.Mastery.Total==1500,"the account with mastery keeps the name choice and sign out");
        c.Mastery=OpenSmash.Core.Mastery.ParseServiceMe("[{\"fighter\":\"gamewatch\",\"points\":800,\"veteran\":1000,\"total\":1900,\"games\":9,\"wins\":4}]")!;
        c.Mastery.Rank=OpenSmash.Core.Mastery.ParseServiceRank("[{\"pos\":12,\"id\":\"me\",\"total\":1900,\"total_count\":340,\"main_fighter\":\"gamewatch\"}]");
        Frame("profile-account-service");
        Check(hits.Any(x=>x.Id=="community:signout")&&c.Mastery.FromService&&c.Mastery.Total==1900&&OpenSmash.Core.Mastery.Place(c.Mastery.Rank)=="#12","the account with the service's mastery and place");
        surface.Activate("comp:tab:mastery");surface.Activate("comp:fighter");Frame("profile-fighters");
        Check(hits.Any(x=>x.Id=="comp:pick:"),"the mastery board's fighter list opens with All fighters first");
        string? asked=null;void Asked(string id)=>asked=id;surface.ActionRequested+=Asked;
        string key=OpenSmash.Core.Mastery.FighterKeys[0];surface.Activate("comp:pick:"+key);surface.ActionRequested-=Asked;
        Check(asked=="community:fighter"&&c.BoardFighter==key&&c.FighterRows==null,"a picked fighter's mastery board is asked for");
        window.Close();
        foreach(string f in new[]{OpenSmash.Core.Notices.ReadFile,OpenSmash.Core.Notices.SeenFile})File.Delete(Path.Combine(root,"config",f));   // (NewsChecks starts with nothing read)
    }
}
