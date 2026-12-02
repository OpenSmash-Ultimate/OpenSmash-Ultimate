# The LEADERBOARD page

The top-menu LEADERBOARD page (between MODS and SETTINGS) shows a ranked top 10. It draws rows and knows nothing about
where they come from. The source is one interface, so a new ranking (OpenSmash's own competitive ladder) needs a new
data source and no page code.

## Plug in a source

1. Implement `OpenSmash.Core.ILeaderboardSource` (`OpenSmash.Core/LeaderboardSource.cs`).
2. Set `Leaderboard.Current = new YourSource();` at launcher start. Today it is `ArenaLeaderboardSource`, which reads SSBU
   Arena's accounts service through `RankedBoard.TopAsync`.

| Member | Meaning |
|---|---|
| `Badge` | small text above the page title |
| `Regions` / `RegionLabels` | filter buttons; both arrays must have the same length, the source is set once at start; `null` = every region; the first is the default. One entry hides nothing; the filter row still draws |
| `FullPage` | web page opened by FULL LEADERBOARD; `null` hides the button |
| `TopAsync(account, region, limit)` | should not throw (return `null` on failure). rows, best first. `null` = no answer (page says "NOT AVAILABLE NOW", asks again); empty list = empty board |

## The row: `OpenSmash.Core.RankedRow`

Rank (`Rank`, 0 = use list position), `Username`, `Tag` (0-9999, shown as `#0042`), `Rating` (double, shown rounded),
`Wins` / `Losses` / `Games`, `Placed`, up to 3 `Fighters` (display names such as "Joker"; icons come from `Fighters`),
and the tier: `Tier` (name shown upper-case), `TierFamily`, `TierDivision` (1-3 or null), `TierColor` (`#RRGGBB`, or null for
grey). Tier names and colours are the source's: the page draws whatever the row says, so OpenSmash's own tiers need only
different `Tier` / `TierColor` values.

## Behaviour

- Asked when the page opens, again every minute while it is shown, and when a region is picked.
- Empty and error states are in `LauncherForm.Competitive.cs` (`PaintCompetitive`); change the wording there (and the
  locales).
- The Avalonia launcher still has the old COMPETITIVE page (`OpenSmash.Avalonia/Visuals/CompetitiveArtwork.cs`) and
  reads `RankedBoard` directly; port it to the interface when the WinForms page is settled.
