namespace OpenSmash;
public sealed partial class MainWindow
{
        static string PluginRefreshWhy(List<string> waiting, string reason)
        {
            if (waiting.Count == 1)
                return waiting[0] + " has a new plugin file. Refresh rebuilds just that plugin, not the game.";
            if (waiting.Count > 1)
                return "These mods have new plugin files. Refresh rebuilds just their plugins, not the game.\n\n" +
                    string.Join("\n", waiting.Take(8));
            if (!string.IsNullOrEmpty(reason))
                return "A moveset plugin needs rebuilding. Refresh rebuilds just the plugin, not the game.";
            return "";
        }

        static string PluginUpdateWhy(List<string> waiting, string reason)
        {
            var parts = new List<string>();
            if (waiting.Count == 1)
                parts.Add(waiting[0] + " has a plugin that isn't ready. Until you update, matches use the vanilla fighter.");
            else if (waiting.Count > 1)
                parts.Add("These mods have plugins that aren't ready. Until you update, matches use the vanilla fighters.\n\n" +
                    string.Join("\n", waiting.Take(8)));
            bool sameAsWaiting = reason.Contains("isn't translated") || reason.Contains("isn't recompiled");
            if (!string.IsNullOrEmpty(reason) && !(waiting.Count > 0 && sameAsWaiting))
            {
                if (reason.Contains("copied into its callers"))
                    parts.Add("A mod hooks a function the game also copies into other functions. Update once so the hook reaches the copies too.");
                else if (reason.Contains("hooks a function"))
                    parts.Add("A mod hooks the middle of a function. Update once so the hook can run.");
                else if (reason.StartsWith("the plugin "))
                    parts.Add(reason.Substring("the plugin ".Length).Replace(" isn't in the game", "") + " was added. Update once so it can run.");
                else if (reason.Contains("isn't in the game") || reason.Contains("isn't fetched"))
                    parts.Add("A community plugin your mods need isn't in the game yet.");
                else if (reason.Contains("patches.txt"))
                    parts.Add("A mod patches the game's code. Update once to apply the patch.");
                else if (reason.Contains("newer than"))
                    parts.Add("The game changed. Update once so Play runs the new code.");
                else if (sameAsWaiting)
                    parts.Add("A moveset's plugin still needs building.");
                else if (reason.Contains("isn't built"))
                    parts.Add("The game isn't built yet.");
                else
                    parts.Add(reason);
            }
            return string.Join("\n\n", parts);
        }

}
