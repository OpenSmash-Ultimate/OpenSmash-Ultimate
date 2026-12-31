// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using OpenSmash.Core;

/// <summary>PowerShell found on a PC whose PATH lost Windows' own folders (OpenSmash.Core/WindowsPath.cs)</summary>
static class WindowsPathChecks
{
    public static void Run(Action<bool, string> check)
    {
        string[] own = { @"C:\Windows\system32", @"C:\Windows\system32\WindowsPowerShell\v1.0" };
        string whole = @"C:\WINDOWS\System32;C:\Tools;""C:\Windows\System32\WindowsPowerShell\v1.0\""";
        check(WindowsPath.With(whole, own) == whole, "PATH: Windows' folders there, in other letters, with a slash or quotes: as it was");
        check(WindowsPath.With(@"C:\Tools;", own) == @"C:\Tools;" + own[0] + ";" + own[1], "PATH: both put at the end when it lacks them");
        check(WindowsPath.With(@"%SystemRoot%\system32;C:\Tools", own) == @"%SystemRoot%\system32;C:\Tools;" + own[0] + ";" + own[1], "PATH: a folder written with %SystemRoot%, unread: put");
        check(WindowsPath.With(own[0], own) == own[0] + ";" + own[1] && WindowsPath.With(null, own) == own[0] + ";" + own[1], "PATH: one missing, and no PATH at all");
        if (!OperatingSystem.IsWindows()) return;
        string before = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", @"C:\nowhere");
            check(!Starts(), "PATH: without Windows' folders PowerShell is not found by its name");
            WindowsPath.Mend();
            check(Starts(), "PATH: mended, it is");
        }
        finally { Environment.SetEnvironmentVariable("PATH", before); }
    }

    static bool Starts()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command exit 0") { UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
