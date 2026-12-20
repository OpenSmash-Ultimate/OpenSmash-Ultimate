// SPDX-License-Identifier: GPL-3.0-or-later
// Which of Prepare Shaders' parts this PC needs (tools/shader_aot.py dxbc_skip, 0.6.4): the Vulkan renderer's SPIR-V
// always; Direct3D 11's DXBC (about 50 minutes of fxc and 1.7 GB) only when the game draws with Direct3D 11 here. With
// renderer = auto that is when the last game fell back to it ("[gfx] Direct3D 11 ready" at the start of build\play.log,
// else play.prev.log) or auto gave Vulkan up (dump\shadercache\vulkan_auto_trial.txt, 2 strikes: runtime/gpu_vk.c).
// The launcher then finds the shaders not prepared for it and runs Prepare Shaders again, which makes the DXBC; until
// then the game makes each Direct3D 11 shader at its first use (runtime/gpu_d3d11.c).
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class ShaderParts
    {
        const int PlayLogHead = 256 * 1024;
        const int TrialStrikes = 2;

        /// <summary>the game draws, or drew, with Direct3D 11 on this PC (see above)</summary>
        public static bool Direct3D11Drawn(string root)
        {
            foreach (string name in new[] { "play.log", "play.prev.log" })
            {
                string path = Path.Combine(root, "build", name);
                if (!File.Exists(path)) continue;
                try
                {
                    using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var buf = new byte[Math.Min(PlayLogHead, f.Length)];
                    int got = 0;
                    while (got < buf.Length) { int n = f.Read(buf, got, buf.Length - got); if (n <= 0) break; got += n; }
                    if (Encoding.ASCII.GetString(buf, 0, got).Contains("[gfx] Direct3D 11 ready")) return true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                break;   // (the newest log there says it, as tools/shader_aot.py drew_with_d3d11)
            }
            try
            {
                string trial = Path.Combine(root, "dump", "shadercache", "vulkan_auto_trial.txt");
                if (File.Exists(trial))
                {
                    var m = Regex.Match(File.ReadAllText(trial), @"^strikes (\d+)");
                    if (!m.Success || int.Parse(m.Groups[1].Value) >= TrialStrikes) return true;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (OverflowException) { return true; }
            return false;
        }

        /// <summary>SSBU_SHADER_DXBC=1 (always made, as 0.6.3) in the launcher's environment</summary>
        public static bool DxbcAlways() => (Environment.GetEnvironmentVariable("SSBU_SHADER_DXBC") ?? "").Trim() is "1" or "on" or "yes";
    }
}
