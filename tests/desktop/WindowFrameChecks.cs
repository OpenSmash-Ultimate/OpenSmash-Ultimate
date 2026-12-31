using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using SkiaSharp;

// A frame that is written down for the graphics card (Visuals/WindowFrame.cs) shows what the processor paints.
static class WindowFrameChecks
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string root)
    {
        string home = Path.Combine(root, "windowframe");
        foreach (string folder in new[] { "runtime", "tools", "mods" }) Directory.CreateDirectory(Path.Combine(home, folder));
        File.WriteAllText(Path.Combine(home, "tools", "os_mods.py"), "");
        var project = new Project(home, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic fixture");
        SKBitmap[] Pictures(bool card, bool given = false)
        {
            WindowFrame.UseCard(card); CardPictures.Pretend = given;
            var window = new MainWindow([], home, enableBackgroundActions: false); window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; double start = 100; s.FrozenTime = start; s.WipeWhenFrozen = true; var all = new List<SKBitmap>();
            void At(double t, bool still = true)
            {
                s.FrozenTime = start + t; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); window.CaptureRenderedFrame()?.Dispose();
                for (int k = 0; given && still && (k < 4 || CardPictures.Waiting > 0) && k < 4000; k++) { Thread.Sleep(CardPictures.Waiting > 0 ? 5 : 0); s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); window.CaptureRenderedFrame()?.Dispose(); }   // (until all of the page's pictures are there)
                using var frame = window.CaptureRenderedFrame(); using var png = new MemoryStream(); frame!.Save(png); all.Add(SKBitmap.Decode(png.ToArray()));
            }
            s.Navigate("play"); At(2); s.Activate("play:open:vanilla"); At(2.1, false); At(2.3, false); At(4);
            foreach (string page in new[] { "mods", "news", "settings", "profile" })
            {
                double t = s.FrozenTime!.Value - start; s.Navigate(page); At(t + .08, false); s.Navigate("play"); At(t + .16, false);   // (left again while it comes in: a frame within a frame)
                s.Navigate(page); At(t + 2);
            }
            // (a size whose top bar ends between two points: the parts of a page have to meet all the same)
            window.Width = 1433; window.Height = 871; s.HdrSupported = s.ArenaSupported = true; double end = s.FrozenTime!.Value - start; s.Navigate("play");
            foreach (string panel in new[] { "vanilla", "mods", "hdr" }) { typeof(ClassicSurface).GetField("_hover", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(s, "play:open:" + panel); At(end += 2); At(end += 2); }
            s.OpenPlayMenu("arena"); At(end += 2); At(end += 2);   // (its ground ends where the window does)
            window.Close(); return all.ToArray();
        }
        try
        {
            var mine = Pictures(false); var card = Pictures(true); var points = Pictures(true, true); int held = CardPictures.Held; CardPictures.Pretend = false;
            Check(held > 10, $"the card is given what was painted beside the window ({held} pictures)");
            for (int i = 0; i < mine.Length; i++)
            {   // (painted by the processor both times: only the edge that lies between two points may differ)
                var a = mine[i].Pixels; var b = points[i].Pixels; int far = Enumerable.Range(0, a.Length).Count(k => Math.Max(Math.Abs(a[k].Red - b[k].Red), Math.Max(Math.Abs(a[k].Green - b[k].Green), Math.Abs(a[k].Blue - b[k].Blue))) > 48);
                Check(a.Length == b.Length && far < a.Length / (i is 1 or 2 ? 200 : 500), $"and shows it where it belongs ({i + 1}: {far} points differ)");
            }
            for (int i = 0; i < mine.Length; i++)
            {
                var a = mine[i].Pixels; var b = card[i].Pixels;
                static bool Far(SKColor p, SKColor q) => Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue))) > 48;
                // (the edge of a mark may lie a point beside: there a neighbour is alike. A line that belongs to neither has none)
                int wide = mine[i].Width; bool under = i is 1 or 2;   // (on the way into the menu the large mark's edge is smoothed another way)
                var differ = Enumerable.Range(0, a.Length).Where(k => Far(a[k], b[k])).ToArray();
                int alone = differ.Count(k => !new[] { k - wide - 1, k - wide, k - wide + 1, k - 1, k + 1, k + wide - 1, k + wide, k + wide + 1 }.Any(j => j >= 0 && j < b.Length && (!Far(a[k], b[j]) || !Far(a[j], b[k])))), far = under ? alone : differ.Length;
                if (i >= 16) Check(alone < 10, $"nothing shows between the parts of Play's page ({i + 1}: {alone} points)");
                Check(a.Length == b.Length && far < a.Length / 500, $"a frame for the graphics card shows what the processor paints ({i + 1}: {far} points differ)");
            }
            // (Ranked's red ground reaches the window's right side and the bar at the bottom, whose first row is found as the first dark one from below the middle)
            var ranked = card[^1]; int wideR = ranked.Width, bar = Enumerable.Range(ranked.Height / 2, ranked.Height / 2).First(y => ranked.GetPixel(wideR / 2 + 100, y).Red < 40 && ranked.GetPixel(wideR / 2 + 100, y + 3).Red < 40 && y > ranked.Height * 9 / 10);
            static bool Alike(SKColor p, SKColor q) => Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) < 60;
            int light = Enumerable.Range(300, bar - 400).Count(y => !Alike(ranked.GetPixel(wideR - 1, y), ranked.GetPixel(wideR - 3, y))) + Enumerable.Range(wideR / 2, wideR / 3).Count(x => !Alike(ranked.GetPixel(x, bar - 1), ranked.GetPixel(x, bar - 3)));
            Check(light < 100, $"Ranked's ground reaches its ends without a lighter line ({light} points)");
            // (the kept pictures of a page are only written down for the card, and hold no points of their own)
            WindowFrame.UseCard(true); int asked = 0;
            var kept = Bitmap.ForCard(40, 30, g => { asked++; using var b = new SolidBrush(System.Drawing.Color.Red); g.FillRectangle(b, 10, 10, 20, 10); });
            Check(asked == 1 && kept.Width == 40 && kept.Height == 30 && kept.Image().Width == 40 && ReferenceEquals(kept.Image(), kept.Image()), "a kept picture for the card is written down once");
            Check(kept.Native.GetPixel(20, 15) == SKColors.Red && kept.Native.GetPixel(2, 2).Alpha == 0, "and painted by the processor when its points are asked for");
            // (one made ahead goes along with a frame of the window, and nothing of it shows: the frames above had theirs. On News, where nothing more is made ahead)
            CardPictures.Want(kept); Check(!CardPictures.Ready && CardPictures.Waiting == 0, "without a card there is nothing to send ahead");
            CardPictures.Pretend = true; CardPictures.Give(null); CardPictures.Want(kept); CardPictures.Want(kept, true);
            for (int k = 0; k < 400 && kept.OnCard == null; k++) { Thread.Sleep(5); CardPictures.Give(null); }
            var there = kept.OnCard; int with = CardPictures.Held; Check(there != null && CardPictures.Waiting == 0, "a picture made ahead goes to the card with the next frame, once");
            using (var recorder = new SKPictureRecorder())
            {   // (the page lets go of it while a frame that shows it is still being drawn)
                CardPictures.Begin(40, 30); recorder.BeginRecording(new SKRect(0, 0, 40, 30)).DrawImage(CardPictures.Shown(kept)!, 0, 0); var frame = new Shot(recorder.EndRecording(), false); CardPictures.Written(frame);
                kept.Dispose(); CardPictures.Give(null); Check(there!.Handle != 0 && CardPictures.Held == with - 1, "and stays there as long as a frame shows it");
                frame.Release(); CardPictures.Give(null); Check(there.Handle == 0, "and no longer");
            }
            // (Memory.cs: what no frame showed for a while leaves the card, comes back when it is wanted, and what is about to be needed stays)
            Bitmap Small() => Bitmap.ForCard(40, 30, g => { using var b = new SolidBrush(System.Drawing.Color.Blue); g.FillRectangle(b, 0, 0, 40, 30); });
            void There(Bitmap one) { CardPictures.Want(one); for (int k = 0; k < 400 && one.OnCard == null; k++) { Thread.Sleep(5); CardPictures.Give(null); } }
            using var seen = Small(); using var unseen = Small(); using var needed = Small(); There(seen); There(unseen); There(needed);
            Thread.Sleep(60); CardPictures.Begin(40, 30); CardPictures.Shown(seen); CardPictures.Settle(30, one => one == needed);
            Check(seen.OnCard != null && needed.OnCard != null && unseen.OnCard == null, "a picture nobody saw for a while leaves the card, one that is shown or needed next stays");
            There(unseen); Check(unseen.OnCard != null, "and it comes back when it is wanted again");
        }
        finally { WindowFrame.UseCard(false); CardPictures.Pretend = false; }
    }
}
