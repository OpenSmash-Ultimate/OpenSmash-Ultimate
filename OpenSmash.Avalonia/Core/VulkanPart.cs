// SPDX-License-Identifier: GPL-3.0-or-later
namespace OpenSmash.Core;

/// <summary>(Windows) build/ssbu_glslang.dll, without which Vulkan cannot draw and the game takes Direct3D 11: slower, and its shaders take
/// most of an hour. The build goes on without it when it could neither be downloaded nor built (tools/glslang_lib.py ensure) and says so
/// in one line of its log; the launcher says it where the player looks, and asks nothing.</summary>
public sealed class VulkanPart
{
    /// <summary>in both lines the build writes about it (tests/test_glslang_prebuilt.py)</summary>
    internal const string Said = "Vulkan will have no shader translator";
    public const string Title = "The Vulkan part is missing";
    public const string Words = "OpenSmash's Vulkan part could not be downloaded or built. The game works without it, but slower, and online play may suffer. Its shaders take longer to prepare too.\n\nCheck your internet connection, then press Rebuild OpenSmash in Settings, under Update.";

    public bool Missing { get; private set; }

    /// <summary>a line of the build. True when it changed the answer (the build tries twice, and the second may bring it)</summary>
    public bool Line(Project p, string line)
    {
        if (p.Platform != DesktopPlatform.Windows || !line.Contains("glslang")) return false;
        bool was = Missing; Missing = (was || line.Contains(Said)) && !File.Exists(p.PathIn("build", "ssbu_glslang.dll"));
        return was != Missing;
    }
}
