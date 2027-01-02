using System.Text.RegularExpressions;
using OpenSmash.Core;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    internal readonly LauncherProgress ProgressJobs = new();
    internal event Action<int>? CancelTrackedJobRequested;
    internal Func<string, Task<bool>>? CopyTextRequested;
    internal int? ActiveShaderProgressId;

    bool _shaderUi,_pluginBuildUi;
    /// <summary>their preparation runs. It ends for an update's build and goes on after it: meanwhile the bar, and what a screen reader says, is the build's</summary>
    public Func<bool> ShadersAtWork {get;set;}=()=>true;
    bool ShaderStrip=>_shaderUi&&(!OperationRunning||ShadersAtWork());
    float _shaderFrac,_pluginFrac=-1;
    string _shaderDetail="",_shaderEta="",_pluginDetail="",_pluginEta="";
    public void PluginBuildActivity(bool active,string line="")
    {
        if(active&&!_pluginBuildUi){_pluginFrac=-1;_pluginDetail="Starting the plugin build";_pluginEta="";}
        _pluginBuildUi=active;if(line.Length>0)NotePluginBuild(line);InvalidateVisual();
    }
        void NotePluginBuild(string text)
        {
            var step = Regex.Match(text, @"^(.*?)(\d+)\s*%\s*,?\s*(.*)$");
            if (step.Success && int.TryParse(step.Groups[2].Value, out int pct))
            {
                string detail = Regex.Replace(step.Groups[1].Value, @"[^A-Za-z0-9.)\]]+$", "").Trim();
                _pluginDetail = detail.Length > 0 ? detail : text;
                _pluginFrac = Math.Clamp(pct / 100f, 0f, 1f);
                _pluginEta = step.Groups[3].Value.Trim().TrimStart(',', ' ');
            }
            else if (!text.Contains("recomp.py") && text.Length < 240)
                _pluginDetail = text;
            if (ProgressJobs.FindActiveId("plugins") is int id)
                ProgressJobs.Step(id, _pluginDetail, _pluginFrac >= 0 ? _pluginFrac : null, _pluginEta);
            InvalidateVisual();
        }
}
