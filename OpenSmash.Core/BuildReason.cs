using System;
using System.Text.RegularExpressions;

namespace OpenSmash.Core;

// Why the game is built again, as tools/skyline.py says it (needs_build, game_link_reason), read back for the launchers:
// they name the file that changed instead of saying only that something did.
public static class BuildReason
{
    static readonly Regex Source = new(@"(?<file>(?:runtime|tools)/[^\s()]+) (?:changed since the game was built|changed\)|is newer than (?:the game|it))",
                                       RegexOptions.CultureInvariant);
    static readonly Regex Needs = new(@"^\s*the game needs a build: (?<why>.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>The source file a reason names ("runtime/host.c changed since the game was built"), or "".</summary>
    public static string ChangedFile(string? reason)
    {
        Match m = Source.Match(reason ?? "");
        return m.Success ? m.Groups["file"].Value : "";
    }

    /// <summary>What an update's build said (tools/install_opensmash.ps1 -BuildAfterUpdate): the reason it built the game
    /// for; "" when nothing of the game had changed and it built nothing; null when it said neither.</summary>
    public static string? OfUpdate(string? output)
    {
        output ??= "";
        Match m = Needs.Match(output);
        if (m.Success) return m.Groups["why"].Value;
        return output.Contains("nothing that goes into the game changed", StringComparison.Ordinal) ? "" : null;
    }
}
