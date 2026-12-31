// The marks of Settings: one for each page and one for each row, solid outlines in the same 48 x 48 box as Play's
// (PlayScenes.cs Mark). Drawn here; none of them is the game's own.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // The mark of a page, by its name in the list of tabs.
    static string PageMark(string page) => page switch
    {
        "Game" => "opt:game", "Display & Graphics" => "opt:display", "Controls" => "pad", "Online" => "opt:online", "Privacy" => "opt:privacy",
        ManageInstallGroup or "Update" => "opt:manage", "DLC" => "opt:more", "Storage" => "opt:drive", _ => "arena",
    };

    // The mark of a row, by its key.
    static string RowMark(string key) => key switch
    {
        "game_files" => "opt:card", "ui_language" => "opt:letter", "language" => "opt:speech", "volume" => "opt:sound",
        "window" => "opt:window", "window_size" => "opt:resize", "aspect" => "opt:aspect", "render_scale" => "opt:scale", "pacing" => "opt:watch",
        "renderer" => "opt:cube", "gpu" => "opt:chip", "preload_shaders" => "opt:spark", "overlay" => "opt:meter", "hide_cursor" => "opt:pointer",
        "lobby" => "opt:online", "region" => "opt:pin", "code" or "room_password" => "opt:key", "server" or "room_server" => "opt:server", "direct" or "rooms_relay" => "opt:link",
        "name" or "room_nickname" => "person", "net_ping" or "max_ping" => "opt:bars", "online_delay" => "opt:watch", "room_format" => "opt:cube",
        "reports" => "opt:warn", "setup_reports" => "opt:wrench", "telemetry" => "board",
        "keyboard_player" => "opt:keys", "menu_sounds" => "opt:note", "remap" => "pad", "pads" => "opt:page", "save_disk" => "opt:drive", "complete_save" => "check", "unlock_fighters" => "person",
        "arena_about" => "arena", "arena_progress" or "arena_update" => "get", "arena_logs" => "folder", "arena_remove" => "bin", "arena_cancel" => "cancel",
        "arena:record_ranked" => "arena", "arena:record_rooms" => "opt:online", "arena:record_local" => "opt:drive", "arena:stage_bg" => "opt:display", "arena:shader_load" or "arena:shader_wait" => "opt:spark",
        "arena:complete_save" => "opt:key", "arena:trigger_threshold" => "opt:meter", "arena:rumble" => "opt:sound",
        "arena:gc_switch" => "pad", "arena:repair_files" => "opt:wrench", "arena:delete_shaders" => "opt:spark",
        _ => "note",
    };

    static (float X, float Y)[][][]? SettingsMark(string kind)
    {
        if (!kind.StartsWith("opt:")) return null;
        (float X, float Y)[] P(params (float X, float Y)[] at) => at;
        (float X, float Y)[] Box(float l, float t, float w, float h) => [(l, t), (l + w, t), (l + w, t + h), (l, t + h)];
        (float X, float Y)[] Dot(float x, float y, float r) => ArcLine(x, y, r, 0, 352);
        (float X, float Y)[] Round(float l, float t, float w, float h, float r) =>
            [.. ArcLine(l + r, t + r, r, 180, 90, 8), .. ArcLine(l + w - r, t + r, r, 270, 90, 8), .. ArcLine(l + w - r, t + h - r, r, 0, 90, 8), .. ArcLine(l + r, t + h - r, r, 90, 90, 8)];
        (float X, float Y)[] Oval(float x, float y, float rx, float ry, float from = 0, float sweep = 352) => ArcLine(0, 0, 1, from, sweep).Select(p => (x + rx * p.X, y + ry * p.Y)).ToArray();
        (float X, float Y)[] Turned(float cx, float cy, float a, params (float X, float Y)[] at) { float c = MathF.Cos(a), s = MathF.Sin(a); return at.Select(p => (cx + p.X * c - p.Y * s, cy + p.X * s + p.Y * c)).ToArray(); }
        (float X, float Y)[][] LetterA(float x, float y, float k) => [P((x - 9 * k, y + 11 * k), (x - 3 * k, y - 11 * k), (x + 3 * k, y - 11 * k), (x + 9 * k, y + 11 * k), (x + 4.6f * k, y + 11 * k), (x + 3.3f * k, y + 6 * k), (x - 3.3f * k, y + 6 * k), (x - 4.6f * k, y + 11 * k)),
            P((x - 2.2f * k, y + 2 * k), (x + 2.2f * k, y + 2 * k), (x, y - 6.5f * k))];
        // a cap of the globe: the slices between its lines, cut off at the ground
        (float X, float Y)[][] Globe()
        {
            var parts = new List<(float X, float Y)[]>();
            float cx = 26, cy = 42, r = 20;
            foreach (var (a, b) in new[] { (-1f, -.52f), (-.4f, -.05f), (.05f, .4f), (.52f, 1f) })
                foreach (var (low, high) in new[] { (0f, 10f), (12.5f, 20f) })
                {
                    float Wide(float y) => MathF.Sqrt(MathF.Max(0, r * r - y * y));
                    var left = Enumerable.Range(0, 9).Select(i => low + (high - low) * i / 8).Select(y => (cx + a * Wide(y), cy - y));
                    var right = Enumerable.Range(0, 9).Select(i => high - (high - low) * i / 8).Select(y => (cx + b * Wide(y), cy - y));
                    parts.Add([.. left, .. right]);
                }
            return parts.ToArray();
        }
        return kind switch
        {
            // the pages
            "opt:game" => [[[(7, 2), (33, 2), (41, 10), (41, 46), (7, 46)], Round(12, 8, 24, 20, 2), Box(14, 34, 20, 5)], [P((20, 12), (31, 18), (20, 24))]],
            "opt:display" => [[Round(1, 5, 46, 31, 2), Box(5.5f, 9.5f, 37, 22)], [P((18, 38), (30, 38), (31, 41), (37, 41), (37, 45), (11, 45), (11, 41), (17, 41))]],
            "opt:online" => [Globe(), [[.. ArcBand(26, 42, 25, 3.4f, 180, 112)], Dot(37.5f, 17.5f, 4.6f)]],
            "opt:privacy" => [[[(24, 1), (43, 8), (43, 24), .. ArcLine(24, 24, 19, 8, 60, 8).Select(p => (p.X, p.Y * 1.12f - 2.5f)), (24, 47), .. ArcLine(24, 24, 19, 112, 60, 8).Select(p => (p.X, p.Y * 1.12f - 2.5f)), (5, 24), (5, 8)], [.. ArcLine(24, 19.5f, 5.2f, 140, 260, 20), (28, 33), (20, 33)]]],
            "opt:manage" => [[[.. Round(4, 9, 40, 35, 3)], P((20, 15), (28, 15), (28, 26), (36, 26), (24, 38), (12, 26), (20, 26))], [Box(8, 3, 32, 3.6f)]],
            "opt:drive" => [[Round(3, 6, 42, 15, 3), Dot(37, 13.5f, 2.6f), Box(9, 11.7f, 16, 3.6f)], [Round(3, 26, 42, 15, 3), Dot(37, 33.5f, 2.6f), Box(9, 31.7f, 16, 3.6f)]],
            "opt:more" => [[Round(4, 4, 40, 40, 5), P((20.5f, 12), (27.5f, 12), (27.5f, 20.5f), (36, 20.5f), (36, 27.5f), (27.5f, 27.5f), (27.5f, 36), (20.5f, 36), (20.5f, 27.5f), (12, 27.5f), (12, 20.5f), (20.5f, 20.5f))]],
            // the rows
            "opt:card" => [[[(8, 2), (34, 2), (41, 9), (41, 46), (8, 46)], Box(14, 8, 4, 9), Box(21, 8, 4, 9), Box(28, 8, 4, 9), Box(14, 25, 21, 15)]],
            "opt:letter" => [[Round(2, 2, 35, 35, 5), .. LetterA(19.5f, 19.5f, 1.1f)], [[(41, 10), .. ArcLine(41, 15, 5, -90, 90, 8), .. ArcLine(41, 41, 5, 0, 90, 8), .. ArcLine(15, 41, 5, 90, 90, 8), (10, 40.5f), (37, 40.5f), .. ArcLine(36, 36, 5, 80, -80, 8)]]],
            "opt:speech" => [[[.. Round(2, 4, 44, 32, 6)[..18], (40, 36), (24, 36), (12, 46), (13, 36), .. ArcLine(8, 30, 6, 90, 90, 8)], .. LetterA(24, 20, .95f)]],
            "opt:sound" => [[P((2, 16), (11, 16), (23, 5), (23, 43), (11, 32), (2, 32))], [[.. ArcBand(23, 24, 10, 4, -48, 96)]], [[.. ArcBand(23, 24, 19, 4, -48, 96)]]],
            "opt:window" => [[Round(2, 5, 44, 38, 3), Box(6.5f, 15, 35, 23.5f), Dot(38, 10, 2)]],
            "opt:resize" => [[P((3, 3), (20, 3), (14.5f, 8.5f), (22, 16), (16, 22), (8.5f, 14.5f), (3, 20)), P((45, 45), (28, 45), (33.5f, 39.5f), (26, 32), (32, 26), (39.5f, 33.5f), (45, 28))], [P((28, 3), (45, 3), (45, 20), (40.5f, 20), (40.5f, 7.5f), (28, 7.5f)), P((20, 45), (3, 45), (3, 28), (7.5f, 28), (7.5f, 40.5f), (20, 40.5f))]],
            "opt:aspect" => [[Box(1, 10, 46, 28), Box(5, 14, 38, 20)], [P((9, 24), (16, 18), (16, 30)), P((39, 24), (32, 18), (32, 30)), Box(16, 22.2f, 16, 3.6f)]],
            "opt:scale" => [[Box(3, 25, 20, 20), Box(7, 29, 12, 12)], [P((3, 3), (45, 3), (45, 45), (27, 45), (27, 40.5f), (40.5f, 40.5f), (40.5f, 7.5f), (7.5f, 7.5f), (7.5f, 21), (3, 21))], [P((22, 13), (35, 13), (35, 26), (31, 22), (26, 27), (21, 22), (26, 17))]],
            "opt:watch" => [[Dot(24, 28, 18), Dot(24, 28, 13)], [Box(20, 1, 8, 4), Box(22, 5, 4, 5), Turned(39, 12, .78f, (-3.4f, -2.4f), (3.4f, -2.4f), (3.4f, 2.4f), (-3.4f, 2.4f))], [P((22.4f, 18), (25.6f, 18), (25.6f, 27), (32, 31), (30, 34), (22.4f, 29.5f))]],
            "opt:cube" => [[P((24, 1), (43.5f, 11.5f), (24, 22), (4.5f, 11.5f))], [P((3, 15), (22.3f, 25.5f), (22.3f, 47), (3, 36.5f))], [P((45, 15), (25.7f, 25.5f), (25.7f, 47), (45, 36.5f))]],
            "opt:chip" => [[Round(9, 9, 30, 30, 2), Box(15, 15, 18, 18)], [.. new[] { 13f, 22, 31 }.SelectMany(v => new[] { Box(v, 1.5f, 4, 5.5f), Box(v, 41, 4, 5.5f), Box(1.5f, v, 5.5f, 4), Box(41, v, 5.5f, 4) })]],
            "opt:spark" => [[P((19, 3), (24, 20), (41, 25), (24, 30), (19, 47), (14, 30), (0, 25), (14, 20))], [P((38, 1), (40.4f, 8.6f), (48, 11), (40.4f, 13.4f), (38, 21), (35.6f, 13.4f), (28, 11), (35.6f, 8.6f))]],
            "opt:meter" => [[[.. ArcBand(24, 31, 19.5f, 7, 170, 200)]], [P((21.4f, 33.4f), (21, 29.6f), (36, 16), (26.6f, 34)), Dot(24, 32.5f, 4.4f)]],
            "opt:pointer" => [[P((9, 1), (40, 29), (26.5f, 30.5f), (34, 44), (26.5f, 47.5f), (19.5f, 33.5f), (9, 42))]],
            "opt:pin" => [[[.. ArcLine(24, 18, 16.5f, 152, 236, 30), (24, 47)], Dot(24, 18, 6.6f)]],
            "opt:key" => [[Dot(13.5f, 24, 11.5f), Dot(13.5f, 24, 5)], [P((26.5f, 21), (46, 21), (46, 34), (40, 34), (40, 27), (36, 27), (36, 32), (30.5f, 32), (30.5f, 27), (26.5f, 27))]],
            "opt:server" => [[Round(4, 3, 40, 12, 2), Dot(36, 9, 2.2f)], [Round(4, 18, 40, 12, 2), Dot(36, 24, 2.2f)], [Round(4, 33, 40, 12, 2), Dot(36, 39, 2.2f)]],
            "opt:link" => [[P((2, 15.5f), (16, 4), (16, 11.5f), (46, 11.5f), (46, 19.5f), (16, 19.5f), (16, 27))], [P((46, 32.5f), (32, 21), (32, 28.5f), (2, 28.5f), (2, 36.5f), (32, 36.5f), (32, 44))]],
            "opt:bars" => [[Box(3, 32, 8, 12), Box(14.3f, 23, 8, 21), Box(25.6f, 14, 8, 30), Box(37, 4, 8, 40)]],
            "opt:warn" => [[P((24, 2), (47, 44), (1, 44)), P((21, 16), (27, 16), (26, 31), (22, 31)), Dot(24, 37, 3)]],
            "opt:wrench" => [[[.. ArcLine(33.5f, 14.5f, 12.5f, -20, 130, 20), .. new[] { (12f, 45.5f), (2.5f, 36f) }, .. ArcLine(33.5f, 14.5f, 12.5f, 160, 125, 20), (30, 11), (32, 17), (38, 19)], Dot(9.5f, 38.8f, 2.4f)]],
            "opt:keys" => [[[.. Round(1, 9, 46, 30, 3)], .. Enumerable.Range(0, 5).Select(i => Box(6 + i * 7.6f, 14, 5, 5)), .. Enumerable.Range(0, 5).Select(i => Box(6 + i * 7.6f, 21.5f, 5, 5)), Box(12, 29.5f, 24, 5)]],
            "opt:stick" => [[Oval(24, 11.5f, 14, 9.5f)], [P((20, 23), (28, 23), (28.6f, 31), (19.4f, 31))], [[.. ArcLine(0, 0, 1, 180, 180).Select(p => (24 + 20 * p.X, 41 + 11 * p.Y)), (44, 46), (4, 46)], P((15.6f, 34.5f), (32.4f, 34.5f), (32, 37.5f), (16, 37.5f))]],
            "opt:cross" => [[P((17, 3), (31, 3), (31, 17), (45, 17), (45, 31), (31, 31), (31, 45), (17, 45), (17, 31), (3, 31), (3, 17), (17, 17)), P((24, 7), (28, 12.5f), (20, 12.5f)), P((24, 41), (20, 35.5f), (28, 35.5f)), P((7, 24), (12.5f, 20), (12.5f, 28)), P((41, 24), (35.5f, 28), (35.5f, 20))]],
            "opt:note" => [[P((16, 7), (43, 2), (43, 13), (16, 18))], [Box(16, 10, 5, 29)], [Box(38, 6, 5, 28)], [Oval(12.5f, 39, 9, 6.5f)], [Oval(34.5f, 34, 9, 6.5f)]],
            "opt:pause" => [[Box(9, 5, 11, 38)], [Box(28, 5, 11, 38)]],
            "opt:page" => [[P((7, 1), (29, 1), (29, 13), (41, 13), (41, 47), (7, 47)), Box(13, 20, 22, 4), Box(13, 28, 22, 4), Box(13, 36, 14, 4)], [P((32, 1), (41, 10), (32, 10))]],
            _ => null,
        };
    }
}
