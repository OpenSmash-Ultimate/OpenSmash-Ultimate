using System.Text.RegularExpressions;

namespace OpenSmash.Launcher;

// The launcher's own messages that carry a number, a path or a program's words. They are made in English, as the logs and the
// error reports keep them, and are translated where they are shown.
public static partial class UiLocale
{
    // The templates, as they are in locales/, and the parts of them that are messages too. Only these are matched: anything
    // else in a message (names, paths, what another program wrote) stays as it is.
    static readonly (string Text, int[] Said)[] messageTemplates =
    [
        ("The game stopped before its window opened (exit {0}). See {1} for details.", []),
        ("The game could not start or could not be monitored. {0}", [0]),
        ("Error code {0} — this was sent to the developers. You can quote it on Discord or GitHub.", []),
        ("Error code {0} — the developers already have this error (sent in the last 24 hours).", []),
        ("Error code {0} — test mode: the report was written, not sent.", []),
        ("Error code {0} — setup error reports are off: quote this code on Discord or GitHub.", []),
        ("Error code {0} — the report could not be sent: quote this code on Discord or GitHub.", []),
        ("Error code {0} — the report could not be sent ({1}): quote this code on Discord or GitHub.", []),
        ("Error code {0} — sending it to the developers…", []),
        ("The launcher was updated to {0}, but the game was not: it is still another version's ({1}). Press Update to bring the game up to date and rebuild it.", []),
        ("This launcher ({0}) is older than the game ({1}). Press Update to get the new launcher.", []),
        ("This launcher ({0}) is older than the game ({1}) and can't replace itself where it is. Get the new one from its page.", []),
        ("The game was not rebuilt after the update: it was built from {0} and the sources are {1}. Press Update (or Rebuild in Settings) to build it again.", []),
        ("Could not check for updates: GitHub did not say which release is the latest ({0}).", []),
        ("Update step stopped (exit {0}).", []),
        ("{0} failed (exit {1}).", []),
        ("Setup stopped (exit {0}). See the log, fix the problem, then resume.", []),
        ("Preparation failed (exit {0}). Open the setup log for details.", []),
        (OpenSmash.Core.Antivirus.Advice, [0]),
        (OpenSmash.Core.SmartAppControl.FileAdvice, [0]),
        ("Could not start: {0}", [0]),
        ("Saved settings could not be read: {0}", [0]),
        ("Room connection failed: {0}", []),
        ("Room connection: {0}", []),
        ("Controllers could not be read: {0}", [0]),
        ("controllers.ini could not be written: {0}", []),
        ("The game reads controllers with {0}, which is not in the build folder yet: install or update the game first.", []),
        ("{0} is not the SDL 3 the game uses.", []),
        ("{0} is not the SDL 2 the game uses.", []),
        ("Discord refused the sign-in ({0}).", []),
        ("Missing internal setup script: {0}", []),
        ("not enough disk space for HDR: it needs about {0} GB, {1} GB is free", []),
        ("not enough disk space for HDR's update: it needs about {0} GB, {1} GB is free", []),
        ("HDR didn't download (GitHub said {0}): try again later", []),
        ("HDR didn't download ({0}): try again - it carries on from where it stopped", []),
        ("{0} is incomplete: the file ends before the game's data does (a download or an unpacking cut short, or one part of a split archive).", []),
        ("There are another game's files here ({0}), but not Super Smash Bros. Ultimate's ({1}).", []),
        ("There are the files of {0} other games here ({1}), but not Super Smash Bros. Ultimate's ({2}).", []),
        ("OpenSmash needs version {0}, and this is the game's update {1}: put the {2} update (.nsp) in this folder instead.", []),
        ("OpenSmash needs version {0}, and this is an early release of the game without its {1} update: put that update (.nsp) in this folder.", []),
        ("OpenSmash needs version {0}, and this is the game at {1} without its {2} update: put that update (.nsp) in this folder.", []),
        ("HDR's stage plugin {0} isn't among the plugins yet", []),
        ("{0} files could not be read: keys missing or too old?", []),
        ("{0} files under title keys that are not in title.keys, skipped", []),
        // (what CrashBlame says about the plugin a crash came from)
        ("The mod \"{0}\" adds characters through it.", []),
        ("The mod \"{0}\" may be the cause.", []),
        ("These mods add characters through it: {0}.", []),
        ("These mods add characters through it: {0} and {1} more.", []),
        ("The game crashed in a way seen so far only with the plugin {0} loaded (in the game's own code, as a match loads or right after one).", []),
        ("The game crashed in a way seen so far only with the plugin {0} loaded (in the game's own code, as a match loads or right after one), from the mod \"{1}\".", []),
        ("The game crashed in the plugin {0}.", []),
        ("The game crashed in the plugin {0}, from the mod \"{1}\".", []),
        ("The game crashed in the plugin {0}, one of the plugins every modded game loads.", []),
        ("The game crashed in the game's code, called from the plugin {0}.", []),
        ("The game crashed in the game's code, called from the plugin {0}, from the mod \"{1}\".", []),
        ("The game crashed in the game's code, called from the plugin {0}, one of the plugins every modded game loads.", []),
        ("about {0} h {1} min left", []),
        ("about {0} min left", []),
    ];
    // (the longest first: one can begin or end like another)
    static readonly (Regex Match, string Text, int[] Said)[] messageForms = messageTemplates.OrderByDescending(t => t.Text.Length)
        .Select(t => (new Regex("^" + Regex.Replace(Regex.Escape(t.Text), @"\\\{(\d+)}", "(?<p$1>.+?)") + "$", RegexOptions.CultureInvariant), t.Text, t.Said)).ToArray();
    internal static IEnumerable<string> MessageTemplates => messageTemplates.Select(t => t.Text);   // (tests/desktop)
    static readonly Dictionary<string, string> messagesSaid = [];
    static string messagesIn = "";

    /// <summary>A message in the launcher's language: all of it when the catalogs have it, else each of its lines.</summary>
    public static string Message(string? message)
    {
        if (string.IsNullOrEmpty(message) || Language == "en") return message ?? "";
        lock (messagesSaid)
        {   // (a box asks for its text at every frame)
            if (messagesIn != Language || messagesSaid.Count > 200) { messagesSaid.Clear(); messagesIn = Language; }
            if (messagesSaid.TryGetValue(message, out string? said)) return said;
            said = current.Messages.TryGetValue(message, out string? whole) ? whole : string.Join("\n", message.Split('\n').Select(line => MessageLine(line.TrimEnd('\r'))));
            return messagesSaid[message] = said;
        }
    }

    static string MessageLine(string line)
    {
        string text = Text(line);
        if (text != line || line.Length == 0) return text;
        // Sentence by sentence first (a template's last part would take the next sentence too): all of them or none, never half
        // of each language.
        string[] sentences = sentenceEnd.Split(line), told = sentences.Length > 1 ? sentences.Select(MessageLine).ToArray() : [];
        if (told.Length > 0 && sentences.Zip(told).All(s => s.First != s.Second)) return string.Join(Language is "ja" or "zh-CN" ? "" : " ", told);
        foreach (var (match, template, saidParts) in messageForms)
        {
            var found = match.Match(line);
            if (!found.Success || !current.Messages.ContainsKey(template)) continue;
            return Format(template, Enumerable.Range(0, found.Groups.Count - 1)
                .Select(i => found.Groups["p" + i].Value).Select((part, i) => (object)(saidParts.Contains(i) ? MessageLine(part) : part)).ToArray());
        }
        return line;
    }
    static readonly Regex sentenceEnd = new(@"(?<=[a-z0-9_)}""][.:?!]) (?=[A-Z])", RegexOptions.CultureInvariant);
}
