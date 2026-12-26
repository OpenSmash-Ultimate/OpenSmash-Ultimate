namespace OpenSmash;
public sealed partial class MainWindow
{
        static bool GameChanged(string reason) => !reason.Contains("patches.txt") && (OpenSmash.Core.BuildReason.ChangedFile(reason).Length > 0 || reason.Contains("newer than"));

        static string PluginRefreshWhy(List<string> waiting, string reason)
        {
            if (waiting.Count == 1)
                return OpenSmash.Launcher.UiLocale.Format("{0} has a new plugin file. Refresh rebuilds just that plugin, not the game.", waiting[0]);
            if (waiting.Count > 1)
                return OpenSmash.Launcher.UiLocale.Text("These mods have new plugin files. Refresh rebuilds just their plugins, not the game.\n\n") +
                    string.Join("\n", waiting.Take(8));
            if (!string.IsNullOrEmpty(reason))
                return OpenSmash.Launcher.UiLocale.Text("A moveset plugin needs rebuilding. Refresh rebuilds just the plugin, not the game.");
            return "";
        }

        static string PluginUpdateWhy(List<string> waiting, string reason)
        {
            var parts = new List<string>();
            if (waiting.Count == 1)
                parts.Add(OpenSmash.Launcher.UiLocale.Format("{0} has a plugin that isn't ready. Until you update, matches use the vanilla fighter.", waiting[0]));
            else if (waiting.Count > 1)
                parts.Add(OpenSmash.Launcher.UiLocale.Text("These mods have plugins that aren't ready. Until you update, matches use the vanilla fighters.\n\n") +
                    string.Join("\n", waiting.Take(8)));
            bool sameAsWaiting = reason.Contains("isn't translated") || reason.Contains("isn't recompiled");
            if (!string.IsNullOrEmpty(reason) && !(waiting.Count > 0 && sameAsWaiting))
            {
                if (reason.Contains("copied into its callers"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A mod hooks a function the game also copies into other functions. Update once so the hook reaches the copies too."));
                else if (reason.Contains("hook reaches every call"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A mod hooks a function of the game. This build does not say whether the hook reaches every place that uses it. Update once."));
                else if (reason.Contains("hooks a function"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A mod hooks the middle of a function. Update once so the hook can run."));
                else if (reason.StartsWith("the plugin "))
                    parts.Add(OpenSmash.Launcher.UiLocale.Format("{0} was added. Update once so it can run.", reason.Substring("the plugin ".Length).Replace(" isn't in the game", "")));
                else if (reason.Contains("isn't in the game") || reason.Contains("isn't fetched"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A community plugin your mods need isn't in the game yet."));
                else if (reason.Contains("patches.txt"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A mod patches the game's code. Update once to apply the patch."));
                else if (OpenSmash.Core.BuildReason.ChangedFile(reason) is { Length: > 0 } file)
                    parts.Add(OpenSmash.Launcher.UiLocale.Interpolate($"The game's own code changed ({file}). Update once so Play runs the new code."));
                else if (reason.Contains("newer than"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("The game changed. Update once so Play runs the new code."));
                else if (sameAsWaiting)
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("A moveset's plugin still needs building."));
                else if (reason.Contains("isn't built"))
                    parts.Add(OpenSmash.Launcher.UiLocale.Text("The game isn't built yet."));
                else
                    parts.Add(reason);
            }
            return string.Join("\n\n", parts);
        }

}
