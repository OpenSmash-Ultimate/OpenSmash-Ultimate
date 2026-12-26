using System.ComponentModel;
using System.Diagnostics;

namespace OpenSmash.Core;

public static partial class GameLaunch
{
    // The child writes directly to files, never to pipes owned by the launcher.
    // Disposing its process handles after readiness therefore leaves the game alive.
    public static Task<int> StartAndWait(Command command, DesktopPlatform platform, string logPath,
        string? nativeLog = null, CancellationToken cancellation = default) =>
        Launch(command, logPath, nativeLog, null, null, cancellation);

    public static Task<int> Monitor(Command command, string logPath, Action ready,
        string? nativeLog = null, CancellationToken cancellation = default, Unseen? unseen = null) =>
        Launch(command, logPath, nativeLog, ready, unseen, cancellation);

    static async Task<int> Launch(Command command, string logPath, string? nativeLog,
        Action? ready, Unseen? unseen, CancellationToken cancellation)
    {
        // (off the window's thread: a complete save is read and written, and creating the process takes a moment)
        var child = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            // (0.6.0) the save completed while the game is still closed (CompleteSave.cs; config/complete_save.txt, SSBU_COMPLETE_SAVE)
            // (not when it plays on a copy: ReplayGame.cs)
            if (command.WorkingDirectory is { Length: > 0 } root && command.Environment?.ContainsKey("SSBU_DATA_ROOT") != true) CompleteSave.Apply(root);
            if (nativeLog != null) { Directory.CreateDirectory(Path.GetDirectoryName(nativeLog)!); File.WriteAllText(nativeLog, ""); }
            // (emptied here, not only by the shell a moment later: the last game's "window ready" would be read as this one's)
            if (!OperatingSystem.IsWindows()) File.WriteAllText(logPath, "");
            return OperatingSystem.IsWindows() ? StartWindows(command, logPath) : StartUnix(command, logPath);
        }, cancellation);
        try
        {
            LogWatch log = new(logPath), native = new(nativeLog);
            bool opened = false;
            while (true)
            {
                while (!child.HasExited)
                {
                    if (!opened && cancellation.IsCancellationRequested) { child.Kill(); await Task.WhenAny(child.Exited(), Task.Delay(3000, CancellationToken.None)); cancellation.ThrowIfCancellationRequested(); }   // (stopped by the player while it starts; an open game is never ended here)
                    log.Read(); native.Read();
                    if (!opened && (child.HasWindow || log.Ready || native.Ready))
                    {
                        if (ready == null) return child.Id;
                        opened = true;
                        // (it comes long after its start, when this launcher is in front: only the program in front may give that away)
                        if (OperatingSystem.IsWindows() && command.Environment?.ContainsKey("SSBU_REPLAY_HIDE") == true) ToFront(child.Id);
                        ready();
                    }
                    // (an open game is only waited for: ten looks a second at the process and its log woke the processor for as long as it ran)
                    if (opened) await (unseen == null ? child.Exited() : WatchUnseen(child, log, unseen)); else await Task.Delay(100, CancellationToken.None);
                }
                log.Read(); native.Read();
                if (!opened && ready != null && (log.Ready || native.Ready)) { opened = true; ready(); }   // (open and over between two looks)
                if (ready == null) throw new InvalidOperationException($"The game stopped before its window opened (exit {child.ExitCode}). See {logPath} for details.");
                int exit = child.ExitCode;
                // (Windows: a game that starts itself again from its settings is a new process, runtime/hle_settings.c settings_restart;
                // elsewhere it takes this one's place)
                if (exit != 0 || !log.Restarted || await Successor(command.Executable, child.Id) is not { } next) return exit;
                log.Restarted = false;
                child.Dispose(); child = next;
            }
        }
        finally { child.Dispose(); }
    }

    /// <summary>the game a game started in its own place: its process, once it is there; null when none came</summary>
    static async Task<Child?> Successor(string executable, int before)
    {
        if (!OperatingSystem.IsWindows()) return null;
        for (int i = 0; i < 30; i++)
        {
            if (FindWindows(executable, before) is { } found) return found;
            await Task.Delay(100);
        }
        return null;
    }

    // What a log says as it grows: only what is new is read, so nothing passes unseen between two looks.
    sealed class LogWatch(string? path)
    {
        long _at; string _rest = "";
        public bool Ready, Restarted;
        public void Read()
        {
            if (path == null) return;
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (input.Length < _at) (_at, _rest) = (0, "");   // (started again empty)
                if (input.Length == _at) return;
                input.Seek(_at, SeekOrigin.Begin);
                // (to where it ends now: after the game that is all it wrote while it ran)
                long end = input.Length; var part = new byte[Math.Min(end - _at, 1 << 18)];
                while (_at < end && input.Read(part, 0, (int)Math.Min(end - _at, part.Length)) is > 0 and int n)
                {
                    _at += n; string text = _rest + System.Text.Encoding.Latin1.GetString(part, 0, n);
                    Ready |= text.Contains("[gfx] window ready", StringComparison.Ordinal);
                    Restarted |= text.Contains("[settings] starting the game again", StringComparison.Ordinal);
                    _rest = text[Math.Max(0, text.Length - 40)..];
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static Child StartUnix(Command command, string log)
    {
        var original = command.StartInfo();
        string? setsid = OperatingSystem.IsLinux() ? new[]{"/usr/bin/setsid","/bin/setsid"}.FirstOrDefault(File.Exists) : null;
        var info = new ProcessStartInfo(setsid ?? "/bin/bash") { WorkingDirectory = command.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true };
        if (setsid != null) info.ArgumentList.Add("/bin/bash");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("exec \"$@\" > \"$OPENSMASH_GAME_LOG\" 2>&1 < /dev/null");
        info.ArgumentList.Add("OpenSmash game");
        info.ArgumentList.Add(command.Executable);
        foreach (string arg in command.Arguments) info.ArgumentList.Add(arg);
        foreach (var entry in original.Environment) info.Environment[entry.Key] = entry.Value;
        foreach (string key in Commands.ClearedGameVariables) info.Environment.Remove(key);
        // (what this start sets itself comes after the inherited ones are cleared: Host / Join, SSBU_PRIVATE_PLAY)
        if (command.Environment != null) foreach (var entry in command.Environment) info.Environment[entry.Key] = entry.Value;
        info.Environment["OPENSMASH_GAME_LOG"] = log;
        return new Child(Process.Start(info) ?? throw new IOException("The game process could not start."));
    }

    sealed partial class Child : IDisposable
    {
        readonly Process? _process;
        public Child(Process process) { _process = process; Id = process.Id; }
        public int Id { get; }
        public bool HasWindow => OperatingSystem.IsWindows() && HasGameWindow(Id);
        public bool HasExited => _process?.HasExited ?? NativeExited;
        /// <summary>done when it has ended; nothing runs until then</summary>
        public Task Exited() => _process?.WaitForExitAsync() ?? NativeExit();
        public int ExitCode => _process?.ExitCode ?? NativeExitCode;
        /// <summary>the game and what started it (a script, its log's writer) ended</summary>
        public void Kill()
        {
            try { using var process = Process.GetProcessById(Id); process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or AggregateException or NotSupportedException) { }
        }
        public void Dispose() { _process?.Dispose(); _native?.Dispose(); }
    }
}
