namespace OpenSmash.Core;

/// <summary>Linux: whether Prepare Shaders' warm pass still has work (tools/shader_aot.py warm_state).</summary>
public static class ShaderWarm
{
    /// <summary>state: warm.state's text, null when there is none (an install from before it); done: warm.done is there.</summary>
    public static bool Pending(string? state,bool done)=>state==null?!done:state.StartsWith("pending",StringComparison.Ordinal);

    /// <summary>complete.txt (marker) names SPIR-V a game built with this runtime/gpu_shader_cache.h (header) reads: "spirv g<version>.",
    /// the version alone or with what an AMD card (SHADER_CACHE_SPV_EXACT_F16) or NVIDIA's own driver (SHADER_CACHE_SPV_VERTEX_INPUT)
    /// adds to it; tools/shader_aot.py makes the ones for the cards that are here. A header without a SPIR-V version: any.</summary>
    public static bool Spirv(string header,string marker)
    {
        static System.Text.RegularExpressions.Match Find(string text,string pattern)=>System.Text.RegularExpressions.Regex.Match(text,pattern);
        var version=Find(header,@"#define SHADER_CACHE_VERSION (\d+)");
        var spv=Find(header,@"#define SHADER_CACHE_SPV_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
        if(!version.Success||!spv.Success)return marker.Contains("\nspirv ");
        int plain=int.Parse(version.Groups[1].Value)*100+int.Parse(spv.Groups[1].Value);
        int Extra(string name){var m=Find(header,@"#define "+name+@" (\d+)");return m.Success?int.Parse(m.Groups[1].Value):0;}
        int exact=Extra("SHADER_CACHE_SPV_EXACT_F16"),vertices=Extra("SHADER_CACHE_SPV_VERTEX_INPUT");
        return new[]{plain,plain+exact,plain+vertices,plain+exact+vertices}.Any(v=>marker.Contains("\nspirv g"+v+"."));
    }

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
