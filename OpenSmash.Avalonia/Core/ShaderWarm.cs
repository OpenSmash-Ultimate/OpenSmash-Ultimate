namespace OpenSmash.Core;

/// <summary>Linux: whether Prepare Shaders' warm pass still has work (tools/shader_aot.py warm_state).</summary>
public static class ShaderWarm
{
    /// <summary>state: warm.state's text, null when there is none (an install from before it); done: warm.done is there.</summary>
    public static bool Pending(string? state,bool done)=>state==null?!done:state.StartsWith("pending",StringComparison.Ordinal);

    /// <summary>The game draws with DXVK here, so its shaders are the ones that count (tools/shader_aot.py dxvk_draws): display.ini
    /// says so, or Vulkan could not start (vulkan_failed.txt) or stopped the game twice (vulkan_auto_trial2.txt; runtime/gpu_vk.c).</summary>
    public static bool Dxvk(string? renderer,string cache)
    {
        if(renderer is "direct3d11" or "direct3d" or "dx11"||File.Exists(Path.Combine(cache,"vulkan_failed.txt")))return true;
        try
        {
            string trial=Path.Combine(cache,"vulkan_auto_trial2.txt");if(!File.Exists(trial))return false;
            var m=System.Text.RegularExpressions.Regex.Match(File.ReadAllText(trial),@"^strikes (\d+)");
            return !m.Success||!int.TryParse(m.Groups[1].Value,out int strikes)||strikes>=2;
        }
        catch(IOException){return false;}
    }
}
