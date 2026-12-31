using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace OpenSmash.Core;

/// <summary>One setup at a time in a folder: two write over each other's files. The file is held while one runs, and the system lets it
/// go however the launcher ends. The setup's own process is written down in it: a launcher that was killed leaves it working on, unseen,
/// and it is ended before the next one starts.</summary>
public sealed class OneSetup : IDisposable
{
    readonly FileStream? _file;
    OneSetup(FileStream? file) => _file = file;

    /// <summary>null while another launcher builds here</summary>
    public static OneSetup? Begin(Project p)
    {
        FileStream file;
        try { file = new FileStream(p.PathIn("build", "logs", "setup.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) { return (error.HResult & 0xffff) is 32 or 33 or 11 or 35 ? null : new(null); }   // (Windows' sharing and lock violations; EWOULDBLOCK on Linux and macOS. Anything else is no reason not to build)
        catch (UnauthorizedAccessException) { return new(null); }
        var setup = new OneSetup(file); setup.EndLeft(); return setup;
    }

    // (a process id is given again to others: the time it started says that it is that one)
    static long Began(Process process) => new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeSeconds();
    void EndLeft()
    {
        try
        {
            string[] said = new StreamReader(_file!).ReadToEnd().Split(' '); _file!.SetLength(0);
            if (said.Length != 2 || !int.TryParse(said[0], CultureInfo.InvariantCulture, out int id) || !long.TryParse(said[1], CultureInfo.InvariantCulture, out long began)) return;
            using var left = Process.GetProcessById(id); if (Math.Abs(Began(left) - began) > 2) return;
            left.Kill(entireProcessTree: true); left.WaitForExit(4000);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or IOException or AggregateException or NotSupportedException) { }   // (it has ended long since)
    }
    public void Runs(Process process)
    {
        try { if (_file == null) return; _file.SetLength(0); _file.Write(System.Text.Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{process.Id} {Began(process)}"))); _file.Flush(); }
        catch (Exception e) when (e is IOException or InvalidOperationException or Win32Exception) { }
    }
    public void Dispose() { try { _file?.SetLength(0); } catch (IOException) { } _file?.Dispose(); }
}
