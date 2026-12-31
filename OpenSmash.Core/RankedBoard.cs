// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena's ranked leaderboard (the launchers' COMPETITIVE page): ranked is SSBU Arena's alone (OpenSmash has mastery
// points, no ranking), read from the accounts service both games share with the publishable key (anyone may call it):
//   POST /rest/v1/rpc/ranked_board {p_region, p_search, p_fighter, p_limit, p_offset} ->
//        [{rank, username, tag, avatar, rating (numeric), games, wins, losses, placed, tier, tier_family, tier_division,
//          tier_color "#RRGGBB", region ("eu" | "na-east" | "sa"), region_rank, fighters [{fighter (a display name), games, wins}],
//          total}]
// as ssbuarena.com's leaderboard reads it (arena-website src/lib/ranked-account.ts). Aggregates only: no account ids.
//   POST /rest/v1/rpc/my_ranked()  signed in -> {..., recent [{match, at, fighter, opponent, opponent_fighter, won, rating_before,
//        rating_after, rating_delta, counted}]}, the player's last 10 ranked matches, newest first; and how the player stands this
//        season: season {name}, placement_games, ranked_fighters [{fighter, rating, games, wins, losses, placed, tier, tier_family,
//        tier_division, tier_color, region, region_rank}], one rating a fighter, the placed ones first and the highest of them first
// A failure is no answer (null): the page shows that quietly and asks again later; an empty board is an answer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class RankedFighter
    {
        public string Fighter = "";   // the board's display name ("Joker"); Fighters.Key gives the game key
        public int Games, Wins;
    }

    public sealed class RankedRow
    {
        public long Rank, RegionRank, Total;
        public string Username = "", Region = "", Tier = "", TierFamily = "";
        public string Tag = NameCode.None;   // (NameCode.cs)
        public int Games, Wins, Losses;
        public int? TierDivision;
        public string TierColor;   // "#RRGGBB" or null
        public double Rating;
        public bool Placed;
        public List<RankedFighter> Fighters = new List<RankedFighter>();
        public string Shown => Username + "#" + Tag;
    }

    /// <summary>one of the signed-in player's own ranked matches</summary>
    public sealed class RankedMatch
    {
        public string Fighter = "", Opponent = "", OpponentFighter = "";
        public DateTime? At;   // (UTC)
        public bool Won, Counted = true;   // Counted false: one too many against the same player, no points either way
        public double Rating, Delta;       // the rating after it, and what it brought
    }

    /// <summary>one of the signed-in player's fighters this season: ranked is played for each fighter apart</summary>
    public sealed class RankedOwn
    {
        public string Fighter = "", Tier = "", TierFamily = "", Region = "";
        public int Games, Wins, Losses;
        public int? TierDivision;
        public string TierColor;   // "#RRGGBB" or null
        public double Rating;
        public bool Placed;
    }

    /// <summary>how the signed-in player stands in ranked this season</summary>
    public sealed class RankedMe
    {
        public string Season = "";
        public int Placements = 5;   // (the matches with a fighter before it has a tier)
        public List<RankedOwn> Fighters = new List<RankedOwn>();
        /// <summary>the fighter to show first: the highest that has a tier, else the one furthest in its placement matches; null: none played yet</summary>
        public RankedOwn Best => Fighters.FirstOrDefault(f => f.Placed) ?? Fighters.Where(f => f.Games > 0).OrderByDescending(f => f.Games).FirstOrDefault();
    }

    public static class RankedBoard
    {
        public const string Rpc = "ranked_board";
        public const string LeaderboardPage = "https://www.ssbuarena.com/leaderboard";
        /// <summary>the region filter's choices: null = every region, then the Arena servers' own names</summary>
        public static readonly string[] Regions = { null, "eu", "na-east", "sa" };
        public static readonly string[] RegionLabels = { "ALL", "EU", "NA EAST", "SA" };

        static string Str(JsonElement o, string n, int max = 40)
        {
            if (!o.TryGetProperty(n, out var v)) return "";
            string s = v.Text().Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        static long Long(JsonElement o, string n)
        {
            if (!o.TryGetProperty(n, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)) return l;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (long)d;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.Text(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s)) return s;
            return 0;
        }

        static double Num(JsonElement o, string n)
        {
            if (!o.TryGetProperty(n, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return d;
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.Text(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) return s;
            return 0;
        }

        static int Int(JsonElement o, string n) => (int)Math.Clamp(Long(o, n), int.MinValue, int.MaxValue);

        /// <summary>a "#RRGGBB" colour, else null</summary>
        public static string Color(string v) =>
            v != null && v.Length == 7 && v[0] == '#' && v.Skip(1).All(Uri.IsHexDigit) ? v.ToUpperInvariant() : null;

        /// <summary>ranked_board's rows (unknown fields dropped, at most 3 fighters a row); null when the answer is not a list</summary>
        public static List<RankedRow> Parse(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                if (d.RootElement.ValueKind != JsonValueKind.Array) return null;
                var list = new List<RankedRow>();
                foreach (var r in d.RootElement.EnumerateArray())
                {
                    if (r.ValueKind != JsonValueKind.Object) continue;
                    string name = Mastery.Clean(Str(r, "username", 64));
                    if (name == "") continue;
                    var row = new RankedRow
                    {
                        Rank = Math.Max(0, Long(r, "rank")), Username = name, Tag = NameCode.From(r),
                        Rating = Num(r, "rating"), Games = Math.Max(0, Int(r, "games")), Wins = Math.Max(0, Int(r, "wins")), Losses = Math.Max(0, Int(r, "losses")),
                        Placed = r.TryGetProperty("placed", out var p) && p.ValueKind == JsonValueKind.True,
                        Tier = Str(r, "tier", 24), TierFamily = Str(r, "tier_family", 24), TierColor = Color(Str(r, "tier_color", 7)),
                        Region = Str(r, "region") is "eu" or "na-east" or "sa" ? Str(r, "region") : "", RegionRank = Math.Max(0, Long(r, "region_rank")),
                        Total = Math.Max(0, Long(r, "total")),
                    };
                    long div = Long(r, "tier_division");
                    row.TierDivision = div >= 1 && div <= 3 ? (int)div : (int?)null;
                    if (row.TierFamily == "") row.TierFamily = row.Tier;
                    if (r.TryGetProperty("fighters", out var fs) && fs.ValueKind == JsonValueKind.Array)
                        foreach (var f in fs.EnumerateArray())
                        {
                            if (f.ValueKind != JsonValueKind.Object || row.Fighters.Count >= 3) continue;
                            string fighter = Str(f, "fighter");
                            if (fighter != "") row.Fighters.Add(new RankedFighter { Fighter = fighter, Games = Math.Max(0, Int(f, "games")), Wins = Math.Max(0, Int(f, "wins")) });
                        }
                    list.Add(row);
                }
                if (list.Count == 0 && d.RootElement.GetArrayLength() > 0) return null;   // (rows, and not one that is a player's: not an empty board)
                return list;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>the board's first rows for a region (null: every region); null when the service did not answer with one</summary>
        public static Task<List<RankedRow>> TopAsync(Account account, string region, int limit = 10) => AskAsync(account, region, null, limit);

        /// <summary>one player's own row over every region, found by name and code; null when there is none, or no answer</summary>
        public static async Task<RankedRow> PlayerAsync(Account account, string username, string tag) =>
            string.IsNullOrEmpty(username) ? null : Player(await AskAsync(account, null, username, 50), username, tag);

        /// <summary>the same, and whether the service answered (no row in a good answer: not placed yet)</summary>
        public static async Task<(bool Answered, RankedRow Row)> OwnAsync(Account account, string username, string tag)
        {
            var rows = await AskAsync(account, null, username, 50);
            return (rows != null, Player(rows, username, tag));
        }

        public static RankedRow Player(List<RankedRow> rows, string username, string tag) =>
            rows?.FirstOrDefault(r => r.Placed && r.Tag == NameCode.Of(tag) && string.Equals(r.Username, username, StringComparison.OrdinalIgnoreCase));

        static async Task<List<RankedRow>> AskAsync(Account account, string region, string search, int limit)
        {
            if (account == null || !account.Service.Configured) return null;
            if (region != null && !Regions.Contains(region)) region = null;
            try
            {
                string body = JsonSerializer.Serialize(new Dictionary<string, object> { ["p_region"] = region, ["p_search"] = search, ["p_fighter"] = null, ["p_limit"] = Math.Clamp(limit, 1, 50), ["p_offset"] = 0 });
                return Parse(await account.AnonRpcAsync(Rpc, body))?.Take(Math.Max(0, limit)).ToList();
            }
            catch (Exception e) when (e is AccountException || e is HttpRequestException || e is TaskCanceledException || e is InvalidOperationException) { return null; }
        }

        /// <summary>my_ranked()'s last matches, at most 10; null when the answer is not one</summary>
        public static List<RankedMatch> ParseMatches(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                var o = d.RootElement;
                if (o.ValueKind == JsonValueKind.Null) return new List<RankedMatch>();   // (never played ranked)
                if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("recent", out var recent) || recent.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null)) return null;
                var list = new List<RankedMatch>();
                if (recent.ValueKind == JsonValueKind.Null) return list;
                foreach (var m in recent.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object || list.Count >= 10) continue;
                    bool Has(string n) => m.TryGetProperty(n, out var v) && v.ValueKind is JsonValueKind.Number or JsonValueKind.String;
                    double before = Num(m, Has("rating_before") ? "rating_before" : "before"), after = Has("rating_after") ? Num(m, "rating_after") : Has("after") ? Num(m, "after") : before;
                    list.Add(new RankedMatch
                    {
                        Fighter = Str(m, "fighter"), Opponent = Mastery.Clean(Str(m, "opponent", 64)), OpponentFighter = Str(m, "opponent_fighter"),
                        Won = m.TryGetProperty("won", out var w) && w.ValueKind == JsonValueKind.True, Counted = !m.TryGetProperty("counted", out var c) || c.ValueKind != JsonValueKind.False,
                        Rating = after, Delta = Has("rating_delta") ? Num(m, "rating_delta") : after - before,
                        At = DateTime.TryParse(Str(m, "at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTime?)null,
                    });
                }
                return list;
            }
            catch (JsonException) { return null; }
        }

        // (the highest tier is Grandmaster, also where an older answer calls it by its first name)
        static string TierName(string t) => t == "Elite" ? "Grandmaster" : t;

        /// <summary>my_ranked()'s season and fighters; null when the answer has none (an older service)</summary>
        public static RankedMe ParseMe(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                var o = d.RootElement;
                if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("ranked_fighters", out var fighters) || fighters.ValueKind != JsonValueKind.Array) return null;
                var me = new RankedMe();
                if (o.TryGetProperty("season", out var season) && season.ValueKind == JsonValueKind.Object) me.Season = Mastery.Clean(Str(season, "name", 40));
                if (Int(o, "placement_games") is > 0 and <= 50 and var n) me.Placements = n;
                foreach (var f in fighters.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object || Str(f, "fighter") is not { Length: > 0 } name) continue;
                    long div = Long(f, "tier_division"); string region = Str(f, "region");
                    me.Fighters.Add(new RankedOwn
                    {
                        Fighter = name, Rating = Num(f, "rating"), Games = Math.Max(0, Int(f, "games")), Wins = Math.Max(0, Int(f, "wins")), Losses = Math.Max(0, Int(f, "losses")),
                        Placed = f.TryGetProperty("placed", out var p) && p.ValueKind == JsonValueKind.True, Tier = TierName(Str(f, "tier", 24)),
                        TierFamily = TierName(Str(f, "tier_family", 24)), TierColor = Color(Str(f, "tier_color", 7)), TierDivision = div >= 1 && div <= 3 ? (int)div : (int?)null,
                        Region = Regions.Contains(region) ? region : "",
                    });
                }
                return me;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>the signed-in player's last ranked matches, and how they stand this season; both null when the service did not answer with them</summary>
        public static async Task<(List<RankedMatch> Matches, RankedMe Me)> MineAsync(Account account)
        {
            if (account == null || !account.Service.Configured) return (null, null);
            try { string json = await account.RestAsync("POST", "/rest/v1/rpc/my_ranked", "{}"); return (ParseMatches(json), ParseMe(json)); }
            catch (Exception e) when (e is AccountException || e is HttpRequestException || e is TaskCanceledException || e is InvalidOperationException) { return (null, null); }
        }

        /// <summary>the signed-in player's last ranked matches; null when the service did not answer with them</summary>
        public static async Task<List<RankedMatch>> MatchesAsync(Account account)
        {
            if (account == null || !account.Service.Configured) return null;
            try { return ParseMatches(await account.RestAsync("POST", "/rest/v1/rpc/my_ranked", "{}")); }
            catch (Exception e) when (e is AccountException || e is HttpRequestException || e is TaskCanceledException || e is InvalidOperationException) { return null; }
        }

        /// <summary>what a match brought: "+12.3", "\u22124.0"; "\u2013" when it did not count</summary>
        public static string DeltaShown(RankedMatch m)
        {
            double d = Math.Round(m.Delta, 1);
            return !m.Counted ? "\u2013" : (d > 0 ? "+" : d < 0 ? "\u2212" : "\u00B1") + Math.Abs(d).ToString("0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>the rating as shown ("1,523")</summary>
        public static string RatingShown(RankedRow r) => Math.Round(r.Rating).ToString("N0", CultureInfo.InvariantCulture);
    }
}
