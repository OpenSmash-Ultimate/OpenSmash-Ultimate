// SPDX-License-Identifier: GPL-3.0-or-later
// The setup's question "how hard should this PC work on the shaders?" (tools/install_opensmash.ps1's SHADER_PRIORITY?, both
// launchers' SHADER COMPILE window). It comes at the end of the setup, when the player may have left: one setup waited 35
// minutes for it. After a minute without an answer it is Low, what the setup takes when nobody can answer. The time runs
// here and not in the window, which "Stop and close?" can take the place of.
using System;

namespace OpenSmash.Core
{
    public sealed class ShaderQuestion
    {
        public const string Asked = "SHADER_PRIORITY?", Unanswered = "low";
        public const int Seconds = 60;

        readonly DateTime _until;
        public ShaderQuestion(DateTime nowUtc) { _until = nowUtc.AddSeconds(Seconds); }

        /// <summary>the seconds left to answer, 0 when it is over; never more than Seconds (a clock that was set back)</summary>
        public int Left(DateTime nowUtc) => (int)Math.Ceiling(Math.Clamp((_until - nowUtc).TotalSeconds, 0, Seconds));
        public bool Over(DateTime nowUtc) => Left(nowUtc) == 0;
    }
}
