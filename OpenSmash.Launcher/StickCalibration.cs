using System;
using System.Linq;

namespace OpenSmash.Launcher
{
    // Settings > Controls > Sticks > Calibrate (StickPage.cs; Avalonia Visuals/StickArtwork.cs): the pad's sticks are
    // measured, first let go (how far they drift from the centre), then rolled round the edge (how far they reach), and
    // the pad's [device <GUID>] section in controllers.ini gets the dead zone and outer zone that fit (runtime/hle_pad.c
    // stick(): deadzone = the percent ignored round the centre, outer_zone = the percent that already counts as fully
    // pushed). A stick that needs neither leaves the keys out, so the pad keeps its defaults (a GameCube pad's 10 / 98).
    // Pure: the pages feed it the sticks and a clock (the tests feed made-up ones).
    sealed class StickCalibration
    {
        public enum Step { Idle, LetGo, Roll, Done }

        public const double RestSeconds = 1.5;   // (let go: long enough to see a drifting stick wander)
        public const int Sectors = 24;           // (rolled: every 15 degrees of each stick reached at least once)
        const double Full = 32767.0;

        public Step Now { get; private set; } = Step.Idle;
        DateTime restUntil;
        readonly double[] drift = new double[2];             // (left, right: the farthest from the centre when let go, 0..1+)
        readonly double[][] reach = { new double[Sectors], new double[Sectors] };   // (the farthest seen in each direction)

        public void Start(DateTime now)
        {
            Now = Step.LetGo;
            restUntil = now.AddSeconds(RestSeconds);
            Array.Clear(drift);
            foreach (var r in reach) Array.Clear(r);
        }

        public void Cancel() => Now = Step.Idle;

        // One reading of both sticks (SDL's -32768..32767 each way).
        public void Feed(DateTime now, (int X, int Y) left, (int X, int Y) right)
        {
            if (Now == Step.LetGo)
            {
                drift[0] = Math.Max(drift[0], Length(left));
                drift[1] = Math.Max(drift[1], Length(right));
                if (now >= restUntil) Now = Step.Roll;
                return;
            }
            if (Now != Step.Roll) return;
            Reach(0, left);
            Reach(1, right);
            if (Covered(0) >= 1 && Covered(1) >= 1) Now = Step.Done;
        }

        void Reach(int stick, (int X, int Y) v)
        {
            double len = Length(v);
            if (len < 0.5) return;   // (on the way out from the centre: not a direction reached)
            int at = (int)Math.Floor((Math.Atan2(-v.Y, v.X) + Math.PI) / (2 * Math.PI) * Sectors) % Sectors;
            reach[stick][at] = Math.Max(reach[stick][at], len);
        }

        static double Length((int X, int Y) v) => Math.Sqrt((double)v.X * v.X + (double)v.Y * v.Y) / Full;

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

        // What to write once measured: null for a key the pad does not need (it is taken out of its section).
        // A stick that drifts 3% or more gets a dead zone a little past its drift; one that never reaches 97% of the
        // way gets an outer zone a little short of its reach. A GameCube pad already has 10 / 98 by default.
        public (int? Deadzone, int? OuterZone) Result(string padType)
        {
            bool gamecube = padType.Equals("gamecube", StringComparison.OrdinalIgnoreCase);
            int drifts = Math.Max(DriftPercent(0), DriftPercent(1));
            int? dz = drifts < 3 ? null : Math.Min(50, drifts + 3);
            if (gamecube && dz <= 10) dz = null;
            int reached = Math.Min(ReachPercent(0), ReachPercent(1));
            int? outer = reached >= 97 ? null : Math.Clamp(reached - 2, 50, 100);
            if (gamecube && outer >= 98) outer = null;
            return (dz, outer);
        }

        // The line the page shows for this step.
        public static string Prompt(Step step) => step switch
        {
            Step.LetGo => "Let go of both sticks.",
            Step.Roll => "Roll both sticks slowly round the edge, two or three times.",
            Step.Done => "Done. Press Save to keep it.",
            _ => "Press Calibrate and follow the steps.",
        };

        // What Save wrote, as one line.
        public static string Saved(int? deadzone, int? outer) =>
            deadzone == null && outer == null ? "Saved. Your sticks need no changes."
            : UiLocale.Format("Saved. Dead zone {0}, outer zone {1}.", deadzone == null ? "default" : deadzone + "%", outer == null ? "default" : outer + "%");
    }
}
