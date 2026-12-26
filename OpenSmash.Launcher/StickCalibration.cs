using System;
using System.Linq;

namespace OpenSmash.Launcher
{
    // Settings > Controls > Sticks > Calibrate (StickPage.cs; Avalonia Visuals/StickArtwork.cs): one of the pad's sticks
    // is measured (each has its own CALIBRATE; the other is left as it is), first let go (how far they drift from the centre), then rolled round the edge (how far they reach), and
    // the pad's [device <GUID>] section in controllers.ini gets the dead zone and outer zone that fit (runtime/hle_pad.c
    // stick(): deadzone = the percent ignored round the centre, outer_zone = the percent that already counts as fully
    // pushed). A stick that needs neither leaves the keys out, so the pad keeps its defaults (a GameCube pad's 10 / 98).
    // Pure: the pages feed it the sticks and a clock (the tests feed made-up ones).
    sealed class StickCalibration
    {
        public enum Step { Idle, LetGo, Roll, Done }

        public const double RestSeconds = 1.5;   // (let go: long enough to see a drifting stick wander)
        public const int Sectors = 24;           // (rolled: every 15 degrees of each stick reached at least once)
        public const double SettleSeconds = 2.5; // (or no new direction for this long: a box or digital stick has only 8)
        public const int MaxDeadzone = 50;       // (runtime/hle_pad.c takes 0-50)
        public const int MinOuter = 50;          // (and an outer zone of 50-100)
        const double Full = 32767.0;

        public Step Now { get; private set; } = Step.Idle;
        public int Stick { get; private set; } = -1;          // (the stick measured: 0 left, 1 right; -1 both)
        DateTime restUntil, lastNew;
        readonly double[] drift = new double[2];             // (left, right: the farthest from the centre when let go, 0..1+)
        readonly double[][] reach = { new double[Sectors], new double[Sectors] };   // (the farthest seen in each direction)

        public void Start(DateTime now, int stick = -1)
        {
            Now = Step.LetGo;
            Stick = stick is 0 or 1 ? stick : -1;
            restUntil = now.AddSeconds(RestSeconds);
            Array.Clear(drift);
            foreach (var r in reach) Array.Clear(r);
        }

        public void Cancel() => Now = Step.Idle;

        // Whether this stick is the one (or one of those) measured.
        public bool Measures(int stick) => Stick < 0 || Stick == stick;

        // One reading of both sticks (SDL's -32768..32767 each way); a stick not measured is not looked at.
        public void Feed(DateTime now, (int X, int Y) left, (int X, int Y) right)
        {
            if (Now == Step.LetGo)
            {
                if (Measures(0)) drift[0] = Math.Max(drift[0], Length(left));
                if (Measures(1)) drift[1] = Math.Max(drift[1], Length(right));
                if (now >= restUntil) { Now = Step.Roll; lastNew = now; }
                return;
            }
            if (Now != Step.Roll) return;
            if ((Measures(0) && Reach(0, left)) | (Measures(1) && Reach(1, right))) lastNew = now;
            // Done: the stick rolled all the way round (both, when both are measured), or (a box controller, or a pad
            // with one stick) the directions have stopped changing after at least four of them on one stick.
            if ((!Measures(0) || Covered(0) >= 1) && (!Measures(1) || Covered(1) >= 1)) Now = Step.Done;
            else if (now - lastNew >= TimeSpan.FromSeconds(SettleSeconds) && Math.Max(Covered(0), Covered(1)) * Sectors >= 4) Now = Step.Done;
        }

        // Whether a stick was rolled at all (a stick that never moved keeps what it had: the pages leave it alone).
        public bool Moved(int stick) => reach[stick].Any(r => r > 0);

        // True when this reading reaches a direction not reached before.
        bool Reach(int stick, (int X, int Y) v)
        {
            double len = Length(v);
            if (len < 0.5) return false;   // (on the way out from the centre: not a direction reached)
            int at = (int)Math.Floor((Math.Atan2(-v.Y, v.X) + Math.PI) / (2 * Math.PI) * Sectors) % Sectors;
            bool first = reach[stick][at] == 0;
            reach[stick][at] = Math.Max(reach[stick][at], len);
            return first;
        }

        static double Length((int X, int Y) v) => Math.Sqrt((double)v.X * v.X + (double)v.Y * v.Y) / Full;

        // How far a stick is pushed now, in percent of the way (0 at the centre, 100 at the edge; a corner can read more).
        public static int Percent(int x, int y) => (int)Math.Round(Length((x, y)) * 100);

        // The farthest seen in each direction (0 not yet), for the page's outline of the stick's reach.
        public double[] ReachOf(int stick) => (double[])reach[stick].Clone();

        // How much of the way round a stick has been rolled (0..1).
        public double Covered(int stick) => reach[stick].Count(r => r > 0) / (double)Sectors;

        // The stick's drift and reach so far, in percent (reach: the least of the directions reached; 0 before any).
        public int DriftPercent(int stick) => (int)Math.Ceiling(drift[stick] * 100 - 0.01);
        public int ReachPercent(int stick)
        {
            var seen = reach[stick].Where(r => r > 0).ToArray();
            return seen.Length == 0 ? 0 : (int)Math.Floor(Math.Min(1, seen.Min()) * 100 + 0.01);
        }

        // What fits one stick (0 left, 1 right) once measured: null for what the pad's default already covers. A stick
        // that drifts 3% or more gets a dead zone a little past its drift; one that never reaches 97% of the way gets an
        // outer zone a little short of its reach. A GameCube pad already has 10 / 98 by default.
        public (int? Deadzone, int? OuterZone) Result(string padType, int stick)
        {
            bool gamecube = padType.Equals("gamecube", StringComparison.OrdinalIgnoreCase);
            int drifts = DriftPercent(stick);
            int? dz = drifts < 3 ? null : Math.Min(50, drifts + 3);
            if (gamecube && dz <= 10) dz = null;
            int reached = ReachPercent(stick);   // (0: a stick never moved, as a box's right one: its default)
            int? outer = reached == 0 || reached >= 97 ? null : Math.Clamp(reached - 2, 50, 100);
            if (gamecube && outer >= 98) outer = null;
            return (dz, outer);
        }

        // The dead zone the game uses for a pad whose sections set none (hle_pad.c: a GameCube pad's 10, else 0).
        public static int DefaultDeadzone(string padType) => padType.Equals("gamecube", StringComparison.OrdinalIgnoreCase) ? 10 : 0;

        // The outer zone (the page's Range slider) the game uses when none is set: a GameCube pad's 98, else 100.
        public static int DefaultOuter(string padType) => padType.Equals("gamecube", StringComparison.OrdinalIgnoreCase) ? 98 : 100;

        // The sliders' values for saved ones ("12%", or "default"), and what is written for a slider value (null: the
        // pad's default, so the key is taken out).
        public static int SliderValue(string saved, string padType) =>
            int.TryParse(saved.TrimEnd('%'), out int v) ? Math.Clamp(v, 0, MaxDeadzone) : DefaultDeadzone(padType);
        public static int? DeadzoneToWrite(int slider, string padType) => slider == DefaultDeadzone(padType) ? null : Math.Clamp(slider, 0, MaxDeadzone);
        public static int RangeValue(string saved, string padType) =>
            int.TryParse(saved.TrimEnd('%'), out int v) ? Math.Clamp(v, MinOuter, 100) : DefaultOuter(padType);
        public static int? OuterToWrite(int slider, string padType) => slider == DefaultOuter(padType) ? null : Math.Clamp(slider, MinOuter, 100);

        // The line the page shows for this step.
        public static string Prompt(Step step) => step switch
        {
            Step.LetGo => "Let go of the stick.",
            Step.Roll => "Roll the stick slowly round the edge, two or three times.",
            Step.Done => "Done. Press Save to keep it.",
            _ => "Press Calibrate and follow the steps.",
        };
    }

    // A pad's two sticks in its [device <GUID>] section of controllers.ini (runtime/hle_pad.c): deadzone / outer_zone for
    // the left stick (and the right one when it has none of its own), deadzone_right / outer_zone_right for the right.
    static class StickZones
    {
        static readonly string[] DeadzoneKey = { "deadzone", "deadzone_right" }, OuterKey = { "outer_zone", "outer_zone_right" };

        // What the game takes for each stick (index 0 left, 1 right): a key no section sets is the pad's default, the
        // right stick's the left's.
        public static (int[] Deadzone, int[] Range) Read(string ini, PadDevice pad)
        {
            int? Of(string key)
            {
                var (v, from) = PadProfile.Effective(ini, pad.Guid, pad.Name, pad.Type, key);
                return from != "" && int.TryParse(v.Trim(), out int n) ? n : null;
            }
            int dz = Math.Clamp(Of(DeadzoneKey[0]) ?? StickCalibration.DefaultDeadzone(pad.Type), 0, StickCalibration.MaxDeadzone);
            int outer = Math.Clamp(Of(OuterKey[0]) ?? StickCalibration.DefaultOuter(pad.Type), StickCalibration.MinOuter, 100);
            return (new[] { dz, Math.Clamp(Of(DeadzoneKey[1]) ?? dz, 0, StickCalibration.MaxDeadzone) },
                    new[] { outer, Math.Clamp(Of(OuterKey[1]) ?? outer, StickCalibration.MinOuter, 100) });
        }

        // The file with the pad's section set to these. Left out: the left stick's when it is the pad's default, the
        // right stick's when it is the left's.
        public static string Write(string ini, PadDevice pad, int[] deadzone, int[] range)
        {
            string section = PadProfile.SectionFor(pad.Guid), comment = pad.Name + " (" + pad.Type + ")";
            string text = PadProfile.Set(ini, section, DeadzoneKey[0], StickCalibration.DeadzoneToWrite(deadzone[0], pad.Type)?.ToString(), comment);
            text = PadProfile.Set(text, section, OuterKey[0], StickCalibration.OuterToWrite(range[0], pad.Type)?.ToString(), comment);
            text = PadProfile.Set(text, section, DeadzoneKey[1], deadzone[1] == deadzone[0] ? null : deadzone[1].ToString(), comment);
            return PadProfile.Set(text, section, OuterKey[1], range[1] == range[0] ? null : range[1].ToString(), comment);
        }

        // The section's four keys taken out (Reset sticks).
        public static string Clear(string ini, PadDevice pad)
        {
            string section = PadProfile.SectionFor(pad.Guid), text = ini;
            foreach (var key in DeadzoneKey.Concat(OuterKey)) text = PadProfile.Set(text, section, key, null, pad.Name + " (" + pad.Type + ")");
            return text;
        }
    }
}
