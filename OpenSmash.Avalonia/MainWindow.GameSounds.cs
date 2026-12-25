using OpenSmash.Core;
using OpenSmash.Visuals;

namespace OpenSmash;

// The menus' sounds from the player's own game (Core/GameSounds.cs). Those kept from an earlier start are there at once; the
// first time they are taken out of the installed game in the background, and until then the launcher's own are heard.
public sealed partial class MainWindow
{
    bool _soundsAsked;

    async Task GameSoundsStart()
    {
        if (!_backgroundActions || _soundsAsked) return;
        _soundsAsked = true;
        var project = _project is { IsBuilt: true } p ? p : null;
        await Task.Run(async () =>
        {
            var tracks = MenuSounds.GameTracks.Values.Distinct().ToArray(); var kept = GameSounds.Kept(tracks);
            MenuSounds.UseGame(kept);
            if (kept.Count < tracks.Length && project != null && await GameSounds.Extract(project, tracks.Where(t => !kept.ContainsKey(t)).ToArray(), CancellationToken.None))
                MenuSounds.UseGame(GameSounds.Kept(tracks));
        });
        if (project == null) _soundsAsked = false;   // (asked again once a game is installed)
    }
}
