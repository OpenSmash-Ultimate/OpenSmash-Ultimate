// SPDX-License-Identifier: GPL-3.0-or-later
// Where the launcher's LEADERBOARD page gets its rows. The page (OpenSmash.Launcher/LauncherForm.Competitive.cs) only draws
// RankedRow lists; it knows nothing about the service behind them. To feed it from another ranking (OpenSmash's own
// competitive ladder), implement ILeaderboardSource and set Leaderboard.Current - see docs/LEADERBOARD.md.
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public interface ILeaderboardSource
    {
        /// <summary>the small badge above the page title ("SSBU ARENA  ·  RANKED 1V1")</summary>
        string Badge { get; }
        /// <summary>the region filter's values (null = every region); the first is the page's default</summary>
        string[] Regions { get; }
        /// <summary>what the filter buttons say, one per region</summary>
        string[] RegionLabels { get; }
        /// <summary>a web page with the full board, opened by the FULL LEADERBOARD button; null hides the button</summary>
        string FullPage { get; }
        /// <summary>the board's first rows for a region; null = no answer (shown quietly, asked again later), an empty list = an empty board</summary>
        Task<List<RankedRow>> TopAsync(Account account, string region, int limit);
    }

    /// <summary>the board of SSBU Arena's accounts service (RankedBoard.cs): today's source</summary>
    public sealed class ArenaLeaderboardSource : ILeaderboardSource
    {
        public string Badge => "SSBU ARENA  ·  RANKED 1V1";
        public string[] Regions => RankedBoard.Regions;
        public string[] RegionLabels => RankedBoard.RegionLabels;
        public string FullPage => RankedBoard.LeaderboardPage;
        public Task<List<RankedRow>> TopAsync(Account account, string region, int limit) => RankedBoard.TopAsync(account, region, limit);
    }

    public static class Leaderboard
    {
        /// <summary>the source the page reads; replace it to change the data</summary>
        public static ILeaderboardSource Current = new ArenaLeaderboardSource();
    }
}
