using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace OpenSmash.Launcher
{
    // Setup on Windows runs before the game's SDL3.dll is there, and the build writes that file, which must not be in use then. So setup
    // reads controllers with XInput, which is part of Windows: Xbox controllers and those that act as one, not the others.
    internal sealed class XInputPadSource : IPadSource
    {
        [StructLayout(LayoutKind.Sequential)] struct State { public uint Packet; public ushort Buttons; public byte LeftTrigger, RightTrigger; public short LX, LY, RX, RY; }
        [DllImport("xinput1_4.dll", ExactSpelling = true)] static extern uint XInputGetState(uint user, out State state);
        // (wButtons' bits, as PadProfile.Sources names the controls)
        static readonly (ushort Bit, string Control)[] Bits =
        [
            (0x0001, "dpup"), (0x0002, "dpdown"), (0x0004, "dpleft"), (0x0008, "dpright"), (0x0010, "start"), (0x0020, "back"), (0x0040, "leftstick"), (0x0080, "rightstick"),
            (0x0100, "leftshoulder"), (0x0200, "rightshoulder"), (0x1000, "south"), (0x2000, "east"), (0x4000, "west"), (0x8000, "north"),
        ];
        readonly Dictionary<uint, State> _states = [];
        public string Problem { get; private set; } = "";

        static bool Read(uint user, out State state)
        {
            state = default;
            try { return XInputGetState(user, out state) == 0; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
        public IReadOnlyList<PadDevice> Pads() =>
            Enumerable.Range(0, 4).Where(user => Read((uint)user, out _)).Select(user => new PadDevice((uint)user, $"XInput Controller #{user + 1}", "xbox360", "")).ToList();
        public ISet<string> Pressed(uint id)
        {
            if (!Read(id, out var state)) { _states.Remove(id); return new HashSet<string>(); }
            _states[id] = state;
            return Controls(state.Buttons, state.LeftTrigger, state.RightTrigger);
        }
        internal static HashSet<string> Controls(ushort buttons, byte left, byte right)
        {
            var held = Bits.Where(b => (buttons & b.Bit) != 0).Select(b => b.Control).ToHashSet();
            if (left > 128) held.Add("lefttrigger");
            if (right > 128) held.Add("righttrigger");
            return held;
        }
        // (XInput: +y is up)
        public (int X, int Y) Stick(uint id, bool right) => _states.TryGetValue(id, out var s) ? right ? (s.RX, -s.RY) : (s.LX, -s.LY) : (0, 0);
        public void Dispose() { }
    }
}
