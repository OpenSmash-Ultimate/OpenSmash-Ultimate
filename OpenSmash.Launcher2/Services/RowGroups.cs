using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Switches that belong together shown as one row of toggles (the four stick inverts; which matches ranked records),
/// so a tab is not a column of near-identical rows. Each toggle is still its own setting (its own row model, written
/// as before); only the page shows them together, where the first of them would be.
/// </summary>
internal static class RowGroups
{
    public sealed record Group(string Key, string Label, string Help, (string Key, string Short)[] Members);

    public static readonly Group[] All =
    [
        new("group:invert", "Invert sticks", "Flips a stick's direction, for every controller.",
            [("pad_invert_lx", "Left \u2194"), ("pad_invert_ly", "Left \u2195"), ("pad_invert_rx", "Right \u2194"), ("pad_invert_ry", "Right \u2195")]),
        new("group:record", "Record replays of", "The matches ranked saves as replays.",
            [("arena:record_ranked", "Online Ranked"), ("arena:record_rooms", "Online rooms"), ("arena:record_arena", "Battle Arena"),
             ("arena:record_local", "Local matches")]),
    ];

    public static Group? Of(string key) => All.FirstOrDefault(g => g.Members.Any(m => m.Key == key));

    /// <summary>The spec the group's row stands on (its first member's tab and heading).</summary>
    public static SettingSpec Spec(Group g, SettingSpec first) => new()
    {
        Key = g.Key, Tab = first.Tab, Section = first.Section, Label = g.Label, Help = g.Help, Kind = SettingKind.Check,
        Values = ["1", "0"], Labels = ["On", "Off"],
    };
}
