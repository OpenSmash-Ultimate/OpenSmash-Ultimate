using System.Reflection;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using SkiaSharp;

// The Profile page with a full board and a player who has played: what is there to press stays in the window and clear of the
// rest at every size, and the page is drawn in each state (made-up players; no service is asked).
static class ProfileChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static readonly (string Name,int Tag,double Rating,int Wins,int Losses,string Tier,string Color,string[] Fighters)[] Players=
    [
        ("Vex",7,2586,91,22,"Grandmaster","#FF5A6A",["Joker","Pyra / Mythra"]),("Harbor",412,2511,140,61,"Grandmaster","#FF5A6A",["Fox","Wolf","Falco"]),("Nine Lives",9,2478,88,40,"Master","#B98CFF",["Steve"]),
        ("okaeri",2210,2440,64,31,"Master","#B98CFF",["Snake","Samus"]),("Player",7,2402,53,28,"Master","#B98CFF",["Mr. Game & Watch","Sora"]),("Juniper",18,2377,71,49,"Master","#B98CFF",["Peach","Daisy"]),
        ("A very long player name",1234,2350,31,12,"Diamond","#6FD3FF",["Kirby"]),("Tycho",88,2318,45,30,"Diamond","#6FD3FF",["Roy","Chrom"]),("mossy",5021,2296,39,33,"Diamond","#6FD3FF",["Yoshi"]),("Quill",640,2274,27,19,"Diamond","#6FD3FF",["Link","Zelda"]),
    ];
    // A home-made head in place of a fighter's stock icon: the real ones come with a release and are never in the repository.
    static readonly Dictionary<string,byte[]> Heads=[];
    internal static byte[] StandIn(string fighter)
    {
        string key=Fighters.IconFolder(fighter)??"";
        if(Heads.TryGetValue(key,out var made))return made;
        int n=key.Aggregate(7,(a,ch)=>(a*31+ch)&0xFFFF);
        using var image=new SKBitmap(64,64);using var g=new SKCanvas(image);g.Clear(SKColors.Transparent);
        using var fill=new SKPaint{IsAntialias=true,Color=SKColor.FromHsv(n%360,62,92)};using var line=new SKPaint{IsAntialias=true,Style=SKPaintStyle.Stroke,StrokeWidth=5,Color=SKColors.Black};
        using var head=new SKPath();float ear=6+n/360%3*8;head.MoveTo(8,40);head.LineTo(10,ear);head.LineTo(26,16);head.LineTo(38,16);head.LineTo(54,ear);head.LineTo(56,40);head.QuadTo(54,60,32,60);head.QuadTo(10,60,8,40);head.Close();
        g.DrawPath(head,fill);g.DrawPath(head,line);line.Style=SKPaintStyle.Fill;g.DrawOval(23,36,4,7,line);g.DrawOval(41,36,4,7,line);
        using var png=image.Encode(SKEncodedImageFormat.Png,100);return Heads[key]=png.ToArray();
    }
    public static void Run(string root,string? screenshotDir)
    {
        var window=new MainWindow([],root,enableBackgroundActions:false);window.Show();
        var surface=window.Surface;surface.FrozenTime=10;var c=surface.Community;c.Enabled=true;c.AccountMode=true;c.AccountPage=true;
        var hits=(List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        c.RankedRows=RankedBoard.Parse("["+string.Join(",",Players.Select((p,i)=>$"{{\"rank\":{i+1},\"username\":\"{p.Name}\",\"tag\":{p.Tag},\"rating\":{p.Rating},\"wins\":{p.Wins},\"losses\":{p.Losses},\"placed\":true,\"tier\":\"{p.Tier}\",\"tier_color\":\"{p.Color}\",\"fighters\":[{string.Join(",",p.Fighters.Select(f=>$"{{\"fighter\":\"{f}\",\"games\":9}}"))}]}}"))+"]");
        c.RankedAsked=true;c.TopMasteryAsked=true;c.MasteryAsked=true;
        string[] keys=["jack","fox","pickel","snake","gamewatch","peach","kirby","roy","yoshi","link"];
        c.TopMastery=Players.Select((p,i)=>new MasteryRow{Id="p"+i,Name=p.Name,Points=new[]{48200,40730,32410,26050,21860,18300,14220,10980,7740,5150}[i],Veteran=1000,Pos=i+1,MainFighter=keys[i]}).ToList();
        Check(Mastery.FighterKeys.All(k=>Fighters.IconFolder(k)!=null),"Profile: every fighter of the list has a stock icon to ask for");
        var asked=new HashSet<string>();c.IconBytes=k=>{asked.Add(Fighters.IconFolder(k)!);return StandIn(k);};
        void Frame(string? name)
        {
            // (the first draw picks what is selected; a second later its flash and the slide are over)
            surface.FrozenTime+=5;surface.InvalidateVisual();window.CaptureRenderedFrame()?.Dispose();
            surface.FrozenTime+=1;surface.InvalidateVisual();using var frame=window.CaptureRenderedFrame();
            if(screenshotDir!=null&&name!=null)frame!.Save(Path.Combine(screenshotDir,name+".png"));
        }
        void Clear(string what,int w,int h)
        {
            var there=hits.Where(x=>x.Id.StartsWith("comp:")||x.Id.StartsWith("community:")).ToList();
            Check(there.Count>3&&there.All(a=>a.R.Left>=0&&a.R.Right<=w&&a.R.Bottom<=h&&there.All(b=>a.Id==b.Id||!a.R.IntersectsWith(b.R))),$"Profile, {what}: everything to press is in the window and clear of the rest at {w}x{h}");
        }
        var type=typeof(OpenSmash.Visuals.ClassicSurface);
        string Selected()=>(string)type.GetField("_profSel",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        // everything to press can be selected with the arrows alone, from where the page starts
        void Reach(string what,int w,int h)
        {
            var move=type.GetMethod("ProfileMove",BindingFlags.Instance|BindingFlags.NonPublic)!;var select=type.GetMethod("SelectProfile",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var want=hits.Select(x=>x.Id).Where(id=>id.StartsWith("comp:")||id.StartsWith("community:")).ToHashSet();
            string tab=(string)type.GetField("_profTab",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!,start=Selected();
            var seen=new HashSet<string>{start};var next=new Queue<string>(seen);
            while(next.TryDequeue(out var from))foreach(var key in new[]{Avalonia.Input.Key.Left,Avalonia.Input.Key.Right,Avalonia.Input.Key.Up,Avalonia.Input.Key.Down})
            {
                if(from.StartsWith("comp:tab:")&&from!="comp:tab:"+tab)continue;   // (it opened: another page's things are there)
                select.Invoke(surface,[from]);move.Invoke(surface,[key]);if(seen.Add(Selected()))next.Enqueue(Selected());
                if(Selected().StartsWith("comp:tab:")){surface.Activate("comp:tab:"+tab);surface.InvalidateVisual();window.CaptureRenderedFrame()?.Dispose();}
            }
            // (the tabs: Right opens one after the other)
            var tabs=want.Where(id=>id.StartsWith("comp:tab:")).ToList();
            if(tabs.Count>0){surface.Activate(tabs[0]);for(int i=0;i<tabs.Count;i++){surface.InvalidateVisual();window.CaptureRenderedFrame()?.Dispose();seen.Add(Selected());move.Invoke(surface,[Avalonia.Input.Key.Right]);}surface.Activate("comp:tab:"+tab);}
            if(tab!="me")MoveChecks.Walk(window,Selected,$"Profile, {what} at {w}x{h}",60);surface.Activate("comp:tab:"+tab);
            select.Invoke(surface,[start]);surface.InvalidateVisual();window.CaptureRenderedFrame()?.Dispose();want.ExceptWith(seen);
            Check(want.Count==0,$"Profile, {what}: the arrows reach everything at {w}x{h}{(want.Count>0?" but "+string.Join(", ",want):"")}");
        }
        foreach(var (w,h) in new[]{(1440,810),(1280,720),(960,540),(960,1040),(800,1000)})
        {
            window.Width=w;window.Height=h;c.Me=null;c.Mastery=null;
            surface.Navigate("profile");surface.Activate("comp:tab:me");Frame($"profile-new-out-{w}x{h}");Clear("signed out",w,h);Check(Selected()=="community:signin","Profile: signing in is selected first");Reach("signed out",w,h);
            // the session kept from last time: on its way, then out of reach
            c.Resuming=true;Frame($"profile-new-resume-{w}x{h}");Check(!hits.Any(x=>x.Id=="community:signin"),"Profile: nobody is asked to sign in while the last session is taken up");
            c.Resuming=false;c.Unreachable=true;Frame($"profile-new-lost-{w}x{h}");Clear("no answer about the account",w,h);Reach("no answer about the account",w,h);
            Check(hits.Any(x=>x.Id=="community:retry:account")&&!hits.Any(x=>x.Id=="community:signin"),$"Profile: an account out of reach can be tried again at {w}x{h}");c.Unreachable=false;
            c.Me=new Profile{Username="Player",Tag="0007"};
            c.Mastery=Mastery.ParseServiceMe("[{\"fighter\":\"gamewatch\",\"points\":8300,\"veteran\":1000,\"total\":12400,\"games\":131,\"wins\":80},{\"fighter\":\"trail\",\"points\":6000,\"veteran\":1000,\"total\":7150,\"games\":84,\"wins\":45},{\"fighter\":\"kirby\",\"points\":2100,\"veteran\":0,\"total\":2100,\"games\":37,\"wins\":15},{\"fighter\":\"snake\",\"points\":900,\"veteran\":0,\"total\":900,\"games\":12,\"wins\":7},{\"fighter\":\"yoshi\",\"points\":310,\"veteran\":0,\"total\":310,\"games\":6,\"wins\":2}]")!;
            c.Mastery.Rank=Mastery.ParseServiceRank("[{\"pos\":5,\"id\":\"p4\",\"total\":22860,\"total_count\":340,\"main_fighter\":\"gamewatch\"}]");
            surface.Activate("comp:tab:me");Frame($"profile-new-me-{w}x{h}");Clear("the account",w,h);Reach("the account",w,h);
            // a fighter on the card leads to its best players
            {
                string sent="";void Sent(string id)=>sent+=id;surface.ActionRequested+=Sent;
                surface.Activate("comp:mine:gamewatch");Check(c.BoardFighter=="gamewatch"&&!c.FighterAsked&&sent=="community:fighter",$"Profile: a fighter on the card opens its leaderboard at {w}x{h}");
                Frame(null);Check((string)type.GetField("_profTab",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)! == "mastery","Profile: that is the mastery tab");
                surface.ActionRequested-=Sent;surface.Activate("comp:pick:");
            }
            surface.Activate("comp:tab:ranked");Frame($"profile-new-ranked-{w}x{h}");Clear("ranked",w,h);Reach("ranked",w,h);
            // the player's own last ranked matches: a tab of their own while signed in
            {
                c.MatchesAsked=false;c.Matches=null;surface.Activate("comp:tab:matches");Frame($"profile-new-matches-wait-{w}x{h}");
                c.MatchesAsked=true;Frame($"profile-new-matches-failed-{w}x{h}");Check(hits.Any(x=>x.Id=="community:retry:matches"),"Profile: matches that did not come can be asked for again");
                c.Matches=[];Frame($"profile-new-matches-none-{w}x{h}");Check(!hits.Any(x=>x.Id=="community:retry:matches"),"Profile: no ranked match yet is an answer");
                c.Matches=Enumerable.Range(0,10).Select(i=>new RankedMatch{Fighter=i%3==0?"Mr. Game & Watch":"Joker",Opponent=Players[i].Name,OpponentFighter=Players[i].Fighters[0],Won=i%2==0,Counted=i!=7,Rating=1500-i*11.3,Delta=i%2==0?12.3:-9.8,At=DateTime.UtcNow.AddHours(-9*i)}).ToList();
                Frame($"profile-new-matches-{w}x{h}");Clear("matches",w,h);Reach("matches",w,h);
            }
            surface.Activate("comp:tab:mastery");Frame($"profile-new-mastery-{w}x{h}");Clear("mastery",w,h);Reach("mastery",w,h);
            surface.Activate("comp:fighter");Frame($"profile-new-fighters-{w}x{h}");
            Check(Mastery.FighterKeys.Take(5).All(k=>asked.Contains(Fighters.IconFolder(k)!)),"Profile: the fighter list shows stock icons");
            Check(hits.Any(x=>x.Id.StartsWith("comp:pick:"))&&hits.All(x=>x.R.Right<=w+1&&x.R.Bottom<=h+1),$"Profile: the fighter list stays in the window at {w}x{h}");
            {   // (what is selected stays in sight, with keys and with the wheel)
                int Number(string field)=>(int)type.GetField(field,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
                bool Seen()=>Number("_fighterSel")>=Number("_fighterFirst")&&Number("_fighterSel")<Number("_fighterFirst")+Number("_fighterShown");
                for(int i=0;i<25;i++)type.GetMethod("FighterPickKey",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,[Avalonia.Input.Key.Down]);
                bool held=Seen()&&Number("_fighterSel")==25;
                for(int i=0;i<8;i++)type.GetMethod("FighterWheel",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,[-1.0]);
                Check(held&&Seen()&&Number("_fighterSel")>25,$"Profile: the selected fighter stays in sight at {w}x{h}");
            }
            {   // (the list's bar is dragged: down to its end, sideways off it, and let go)
                int First()=>(int)type.GetField("_fighterFirst",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
                bool Open()=>(bool)type.GetField("_fighterPickOpen",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
                Frame(null);var bars=hits.Where(x=>x.Id.StartsWith("comp:bar:")).ToList();var from=bars[0].R;var end=bars[^1].R;double z=window.RenderScaling;
                window.MouseMove(new((from.X+from.Width/2)/z,(from.Y+1)/z));window.MouseDown(new((from.X+from.Width/2)/z,(from.Y+1)/z),Avalonia.Input.MouseButton.Left);Frame(null);int top=First();
                window.MouseMove(new((end.X-60)/z,(end.Bottom+30)/z));Frame(null);int low=First();
                window.MouseUp(new((end.X-60)/z,(end.Bottom+30)/z),Avalonia.Input.MouseButton.Left);Frame(null);
                Check(top==0&&low==bars.Count-1&&Open(),$"Profile: the fighter list's bar can be dragged at {w}x{h}");
            }
            surface.Activate("comp:fighter");
            // the player further down than the ten: a row of their own under them, on the boards they are on
            {
                var ten=c.RankedRows!;var mine=RankedBoard.Player(ten,"Player","0007")!;long was=mine.Rank;var place=c.Mastery.Rank;
                bool Below(string tab)=>(bool)type.GetMethod("MeBelow",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,[tab])!;
                Check(!Below("ranked")&&!Below("mastery"),"Profile: the player's row is not shown twice");
                c.RankedRows=ten.Where(r=>r!=mine).ToList();c.RankedMine=mine;(mine.Rank,mine.Region,mine.RegionRank)=(1204,"eu",318);
                surface.Activate("comp:tab:ranked");Frame($"profile-new-below-{w}x{h}");Clear("the player's own row",w,h);
                Check(Below("ranked"),$"Profile: the player's place under the ten at {w}x{h}");
                c.RankedRegion=2;Check(!Below("ranked"),"Profile: no place on a region's board the player is not on");c.RankedRegion=1;Check(Below("ranked"),"Profile: the player's place in their region");c.RankedRegion=0;
                c.Mastery.Rank=new MasteryRank{Pos=57,Id="me",Total=2860,MainFighter="kirby"};Check(Below("mastery"),"Profile: the player's mastery place under the ten");
                c.Mastery.Rank=place;c.RankedRows=ten;c.RankedMine=null;(mine.Rank,mine.Region,mine.RegionRank)=(was,"",0);
                // signing out is asked about first
                string sent="";void Sent(string id)=>sent+=id;surface.ActionRequested+=Sent;
                surface.Activate("community:signout");Frame($"profile-new-signout-{w}x{h}");Check(sent==""&&hits.Any(x=>x.Id=="modal:yes"),"Profile: signing out is asked about first");
                surface.Activate("modal:no");Check(sent=="","Profile: Cancel stays signed in");surface.ActionRequested-=Sent;
            }
            // no board: on its way, none yet, and not to be had
            surface.Activate("comp:tab:ranked");var rows=c.RankedRows;c.RankedRows=null;c.RankedAsked=false;Frame($"profile-new-wait-{w}x{h}");
            surface.FrozenTime+=8;Frame(null);if(screenshotDir!=null){surface.FrozenTime+=6;surface.InvalidateVisual();using var late=window.CaptureRenderedFrame();late!.Save(Path.Combine(screenshotDir,$"profile-new-late-{w}x{h}.png"));}
            c.RankedAsked=true;c.RankedRows=[];Frame($"profile-new-none-{w}x{h}");Clear("no players",w,h);
            c.RankedFailed=true;Frame($"profile-new-failed-{w}x{h}");Clear("no answer",w,h);Reach("no answer",w,h);
            Check(hits.Any(x=>x.Id=="community:retry:ranked"),$"Profile: a leaderboard that did not come can be asked for again at {w}x{h}");
            c.RankedFailed=false;c.RankedRows=rows;
        }
        window.Close();
    }
}
