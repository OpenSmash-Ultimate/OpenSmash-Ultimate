using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenSmash.Core;

public static partial class GameLaunch
{
    // Looked for by its class. The process's "main window" can be another one: Windows puts windows of its own into a program, for
    // input languages for one, and the first in sight is taken for the main one.
    static bool HasGameWindow(int process) => GameWindow(process) != IntPtr.Zero;
    static void ToFront(int process) { if (GameWindow(process) is var window && window != IntPtr.Zero) SetForegroundWindow(window); }
    // (hidden ones too: one that hangs is hidden by Windows, which shows a pale copy in its place)
    static bool HasAnyWindow(int process) => GameWindow(process, seen: false) != IntPtr.Zero;
    static IntPtr GameWindow(int process, bool seen = true)
    {
        for (IntPtr window = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "ssbu", null); window != IntPtr.Zero; window = FindWindowEx(IntPtr.Zero, window, "ssbu", null))
            if (GetWindowThreadProcessId(window, out uint owner) != 0 && owner == process && (!seen || IsWindowVisible(window))) return window;
        return IntPtr.Zero;
    }
    static Child StartWindows(Command command, string log)
    {
        using var output = new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var input = CreateFile("NUL", 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (input.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!SetHandleInformation(output.SafeFileHandle, 1, 1) || !SetHandleInformation(input, 1, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Flags = 0x100,
            Input = input.DangerousGetHandle(), Output = output.SafeFileHandle.DangerousGetHandle(), Error = output.SafeFileHandle.DangerousGetHandle() };
        var info = command.StartInfo();
        foreach (string key in Commands.ClearedGameVariables) info.Environment.Remove(key);
        // (what this start sets itself comes after the inherited ones are cleared: Host / Join, SSBU_PRIVATE_PLAY)
        if (command.Environment != null) foreach (var entry in command.Environment) info.Environment[entry.Key] = entry.Value;
        string environment = string.Join('\0', info.Environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => e.Key + "=" + e.Value)) + "\0\0";
        IntPtr block = Marshal.StringToHGlobalUni(environment);
        try
        {
            var arguments = new StringBuilder(string.Join(" ", new[]{command.Executable}.Concat(command.Arguments).Select(QuoteWindowsArgument)));
            if (!CreateProcess(null, arguments, IntPtr.Zero, IntPtr.Zero, true, 0x08000400, block, command.WorkingDirectory, ref startup, out var process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(process.Thread);
            return new Child(new SafeProcessHandle(process.Process, true), (int)process.Id);
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    // Another process of this game than `before`, opened to be waited for and asked how it ended.
    static Child? FindWindows(string executable, int before)
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
            using (process)
            {
                if (process.Id == before) continue;
                try { if (!string.Equals(process.MainModule?.FileName, Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)) continue; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { continue; }
                var handle = OpenProcess(0x00101000, false, (uint)process.Id);   // (SYNCHRONIZE, PROCESS_QUERY_LIMITED_INFORMATION)
                if (!handle.IsInvalid) return new Child(handle, process.Id);
                handle.Dispose();
            }
        return null;
    }

    // CommandLineToArgvW / C runtime quoting; no shell expansion of %, &, quotes or spaces.
    public static string QuoteWindowsArgument(string argument)
    {
        var result = new StringBuilder("\""); int slashes = 0;
        foreach (char value in argument)
        {
            if (value == '\\') { slashes++; continue; }
            if (value == '"') result.Append('\\', slashes * 2 + 1).Append('"');
            else result.Append('\\', slashes).Append(value);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    sealed partial class Child
    {
        readonly SafeProcessHandle? _native;
        public Child(SafeProcessHandle handle, int id) { _native = handle; Id = id; }
        bool NativeExited => WaitForSingleObject(_native!, 0) != 258;
        Task NativeExit()
        {
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handle = new ProcessWait(_native!);
            var wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => ended.TrySetResult(), null, Timeout.Infinite, true);
            return ended.Task.ContinueWith(_ => { wait.Unregister(null); handle.Dispose(); }, TaskScheduler.Default);
        }
        // (the process itself as what is waited for; its handle stays the Child's)
        sealed class ProcessWait : WaitHandle { public ProcessWait(SafeProcessHandle process) => SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), false); }
        int NativeExitCode { get { if (!GetExitCodeProcess(_native!, out uint code)) throw new Win32Exception(Marshal.GetLastWin32Error()); return (int)code; } }
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size; public string? Reserved, Desktop, Title;
        public int X,Y,Width,Height,Columns,Rows,Fill,Flags; public short Show,ReservedSize;
        public IntPtr ReservedPointer,Input,Output,Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo { public IntPtr Process,Thread; public uint Id,ThreadId; }
    [DllImport("kernel32.dll",EntryPoint="CreateProcessW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateProcess(string? application,StringBuilder command,IntPtr processAttributes,IntPtr threadAttributes,bool inherit,uint flags,IntPtr environment,string directory,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetHandleInformation(SafeFileHandle handle,uint mask,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint process);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle,uint milliseconds);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetExitCodeProcess(SafeProcessHandle handle,out uint code);
    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string? title);
    [DllImport("user32.dll", ExactSpelling = true)] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(IntPtr window);
}
