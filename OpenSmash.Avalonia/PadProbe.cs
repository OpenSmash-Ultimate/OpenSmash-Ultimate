using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace OpenSmash.Launcher
{
    // A connected pad as the game sees it: SDL's name, type and GUID (runtime/hle_pad.c sdl_open), so the section the
    // remap page writes is the one the game picks for it.
    internal sealed record PadDevice(uint Id, string Name, string Type, string Guid);

    internal interface IPadSource : IDisposable
    {
        string Problem { get; }                 // why no pad can be read ("" when they can)
        IReadOnlyList<PadDevice> Pads();
        ISet<string> Pressed(uint id);          // the controls held now, as PadProfile.Sources names them
        // A stick, -32768..32767 each way (SDL: +y is down), read after Pressed's update; (0, 0) for a pad not open.
        (int X, int Y) Stick(uint id, bool right) => (0, 0);
    }

    // When a trigger is pressed: past half way, as in the game, and let go again a little further in, so that one held just there does not
    // press over and over. SDL gives a trigger that was not read yet, or that the device does not have, as 16383: that is not pressed.
    internal sealed class PadTriggers
    {
        readonly HashSet<(uint, int)> held = new();
        public bool Held(uint pad, int trigger, int at)
        {
            bool on = at > (held.Contains((pad, trigger)) ? 13000 : 16500);
            if (on) held.Add((pad, trigger)); else held.Remove((pad, trigger));
            return on;
        }
    }

    // The pad source for this platform, through the game's own SDL: Windows build\SDL3.dll; macOS the app's
    // Contents/Frameworks/SDL3.framework (tools/mac/build_mac.py copy_sdl3), else deps/SDL3's; Linux SDL2 from
    // build-linux/lib (the program's rpath $ORIGIN/lib, tools/linux/build_linux.py), else the system's.
    internal static class PadSources
    {
        public static IPadSource ForProject(string repo)
        {
            // (before a folder is chosen there is no project: what is beside the launcher itself, on Linux else the system's)
            string game = OpenSmash.Core.Project.IsProject(repo) ? OpenSmash.Core.Project.GameDirectory(repo) : repo;
            if (OperatingSystem.IsWindows()) return new SdlPadSource(OwnCopy(Path.Combine(game, "SDL3.dll")), repo);
            if (OperatingSystem.IsMacOS())
            {
                string app = Path.GetFullPath(Path.Combine(game, "..", "Frameworks", "SDL3.framework", "SDL3"));
                string deps = Path.Combine(repo, "deps", "SDL3", "SDL3.framework", "SDL3");
                return new SdlPadSource(File.Exists(app) ? app : deps, repo);
            }
            string own = Path.Combine(game, "lib", "libSDL2-2.0.so.0");
            return new Sdl2PadSource(File.Exists(own) ? own : "libSDL2-2.0.so.0", repo);
        }

        // Windows holds a library's file for as long as the launcher runs, and a build or a new runtime (tools/recomp.py,
        // tools/runtime_fetch.py) writes build\SDL3.dll: the launcher reads a copy of it, one for each version.
        internal static string OwnCopy(string library)
        {
            try
            {
                var from = new FileInfo(library); if (!from.Exists) return library;
                string folder = Path.Combine(from.DirectoryName!, "cache", "launcher"), copy = Path.Combine(folder, $"SDL3-{from.Length:x}-{from.LastWriteTimeUtc.Ticks:x}.dll");
                if (File.Exists(copy)) return copy;
                Directory.CreateDirectory(folder);
                foreach (string old in Directory.GetFiles(folder, "SDL3-*")) try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (one in use stays)
                string part = copy + "." + Environment.ProcessId; from.CopyTo(part, true); File.Move(part, copy, true);
                return copy;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return library; }
        }

        // SDL_GUIDToString's (SDL2: SDL_JoystickGetGUIDString's) text: the 16 bytes in order, two hex digits each.
        internal static string GuidText(ulong lo, ulong hi)
        {
            var b = new byte[16];
            BitConverter.TryWriteBytes(b.AsSpan(0, 8), lo);
            BitConverter.TryWriteBytes(b.AsSpan(8, 8), hi);
            return Convert.ToHexString(b).ToLowerInvariant();
        }

        // A library by path, or (a bare name) as the system's loader finds it.
        internal static bool Load(string library, out IntPtr lib)
        {
            lib = IntPtr.Zero;
            if (Path.IsPathRooted(library)) return File.Exists(library) && NativeLibrary.TryLoad(library, out lib);
            return NativeLibrary.TryLoad(library, out lib);
        }
    }

    // The game's own SDL3 (build\SDL3.dll; macOS SDL3.framework), read the way the game reads it (hle_pad.c's SDL3 path).
    internal sealed class SdlPadSource : IPadSource
    {
        const uint SDL_INIT_GAMEPAD = 0x2000;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.U1)] delegate bool InitFn(uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void QuitFn(uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.U1)] delegate bool HintFn([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr ListFn(out int count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr OpenFn(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void PtrFn(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr NameFn(IntPtr gp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate Guid16 GuidFn(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int TypeFn(IntPtr gp);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr TypeNameFn(int type);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void VoidFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.U1)] delegate bool ButtonFn(IntPtr gp, int button);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate short AxisFn(IntPtr gp, int axis);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void EnableFn([MarshalAs(UnmanagedType.U1)] bool on);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int MappingsFn([MarshalAs(UnmanagedType.LPUTF8Str)] string file);

        [StructLayout(LayoutKind.Sequential)] struct Guid16 { public ulong Lo, Hi; }

        readonly IntPtr lib;
        readonly InitFn? init; readonly QuitFn? quit; readonly ListFn? list; readonly OpenFn? open; readonly PtrFn? close, free;
        readonly NameFn? name; readonly GuidFn? guid; readonly TypeFn? type; readonly TypeNameFn? typeName; readonly VoidFn? update;
        readonly ButtonFn? button; readonly AxisFn? axis;
        readonly Dictionary<uint, IntPtr> opened = new();
        readonly PadTriggers triggers = new();
        bool started;
        public string Problem { get; } = "";

        public SdlPadSource(string library, string repo)
        {
            if (!PadSources.Load(library, out lib))
            {
                Problem = "The game reads controllers with " + Path.GetFileName(library) + ", which is not in the build folder yet: install or update the game first.";
                return;
            }
            T? F<T>(string fn) where T : Delegate => NativeLibrary.TryGetExport(lib, fn, out var p) ? Marshal.GetDelegateForFunctionPointer<T>(p) : null;
            init = F<InitFn>("SDL_Init"); quit = F<QuitFn>("SDL_QuitSubSystem"); list = F<ListFn>("SDL_GetGamepads");
            open = F<OpenFn>("SDL_OpenGamepad"); close = F<PtrFn>("SDL_CloseGamepad"); free = F<PtrFn>("SDL_free");
            name = F<NameFn>("SDL_GetGamepadName"); guid = F<GuidFn>("SDL_GetGamepadGUIDForID"); type = F<TypeFn>("SDL_GetGamepadType");
            typeName = F<TypeNameFn>("SDL_GetGamepadStringForType"); update = F<VoidFn>("SDL_UpdateGamepads");
            button = F<ButtonFn>("SDL_GetGamepadButton"); axis = F<AxisFn>("SDL_GetGamepadAxis");
            var hint = F<HintFn>("SDL_SetHint");
            var events = F<EnableFn>("SDL_SetGamepadEventsEnabled");
            var mappings = F<MappingsFn>("SDL_AddGamepadMappingsFromFile");
            if (init == null || quit == null || list == null || open == null || close == null || free == null || name == null || guid == null ||
                type == null || typeName == null || update == null || button == null || axis == null)
            {
                Problem = Path.GetFileName(library) + " is not the SDL 3 the game uses.";
                return;
            }
            hint?.Invoke("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            hint?.Invoke("SDL_NO_SIGNAL_HANDLERS", "1");
            if (!init(SDL_INIT_GAMEPAD)) { Problem = "SDL could not start its controller support."; return; }
            started = true;
            events?.Invoke(false);   // (as the game: the state is read, not the event queue)
            string db = Path.Combine(repo, "gamecontrollerdb.txt");
            if (mappings != null && File.Exists(db)) mappings(db);
        }

        // SDL_GUIDToString's text: the 16 bytes in order, two hex digits each.
        static string GuidText(Guid16 g) => PadSources.GuidText(g.Lo, g.Hi);

        public IReadOnlyList<PadDevice> Pads()
        {
            var pads = new List<PadDevice>();
            if (!started) return pads;
            update!();
            IntPtr ids = list!(out int n);
            var seen = new HashSet<uint>();
            if (ids != IntPtr.Zero)
            {
                for (int i = 0; i < n; i++)
                {
                    uint id = (uint)Marshal.ReadInt32(ids, i * 4);
                    seen.Add(id);
                    if (!opened.TryGetValue(id, out var gp))
                    {
                        gp = open!(id);
                        if (gp == IntPtr.Zero) continue;
                        opened[id] = gp;
                    }
                    string nm = Marshal.PtrToStringUTF8(name!(gp)) ?? "gamepad";
                    string ty = Marshal.PtrToStringUTF8(typeName!(type!(gp))) ?? "gamepad";
                    pads.Add(new PadDevice(id, nm, ty, GuidText(guid!(id))));
                }
                free!(ids);
            }
            foreach (var id in new List<uint>(opened.Keys))
                if (!seen.Contains(id)) { close!(opened[id]); opened.Remove(id); }
            return pads;
        }

        public ISet<string> Pressed(uint id)
        {
            var held = new HashSet<string>();
            if (!started || !opened.TryGetValue(id, out var gp)) return held;
            update!();
            for (int b = 0; b < 26; b++)
                if (button!(gp, b)) held.Add(PadProfile.Sources[b]);
            if (triggers.Held(id, 4, axis!(gp, 4))) held.Add("lefttrigger");    // (SDL_GAMEPAD_AXIS_LEFT_TRIGGER, past half way)
            if (triggers.Held(id, 5, axis!(gp, 5))) held.Add("righttrigger");
            return held;
        }

        public (int X, int Y) Stick(uint id, bool right)
        {
            if (!started || !opened.TryGetValue(id, out var gp)) return (0, 0);
            int a = right ? 2 : 0;   // (SDL_GAMEPAD_AXIS_LEFTX, LEFTY / RIGHTX, RIGHTY)
            return (axis!(gp, a), axis!(gp, a + 1));
        }

        public void Dispose()
        {
            foreach (var gp in opened.Values) close?.Invoke(gp);
            opened.Clear();
            if (started) quit?.Invoke(SDL_INIT_GAMEPAD);
            started = false;
        }
    }
}
