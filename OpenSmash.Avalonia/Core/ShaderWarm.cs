namespace OpenSmash.Core;

/// <summary>Linux: whether Prepare Shaders' warm pass still has work (tools/shader_aot.py warm_state).</summary>
public static class ShaderWarm
{
    /// <summary>state: warm.state's text, null when there is none (an install from before it); done: warm.done is there.</summary>
    public static bool Pending(string? state,bool done)=>state==null?!done:state.StartsWith("pending",StringComparison.Ordinal);
}
