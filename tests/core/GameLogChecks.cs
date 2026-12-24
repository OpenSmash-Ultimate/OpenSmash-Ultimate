// play.log through OpenSmash.Core GameLog.cs, with a disk that stands still: whoever writes a line never waits for it, the
// lines keep their order, a full queue leaves lines out and says how many, and a game that dies loses nothing it wrote.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using OpenSmash.Core;

static class GameLogChecks
{
    const string FakeArg = "--game-log-fake";
    const int GameLines = 20000, HoldMs = 3000;

    /// <summary>a disk that takes nothing until it is let go</summary>
    sealed class SlowDisk
    {
        public readonly ManualResetEventSlim Go = new(false);
        public readonly ManualResetEventSlim Asked = new(false);
        readonly StringBuilder _text = new();
        public int Fail;   // (so many writes fail)
        public void Write(string s)
        {
            Asked.Set();
            Go.Wait();
            if (Fail > 0) { Fail--; throw new IOException("disk full (made up)"); }
            lock (_text) _text.Append(s);
        }
        public string[] Lines { get { lock (_text) return _text.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries); } }
    }

    static string Line(int i) => "[game] line " + i + " " + new string('x', 80);

    /// <summary>the made-up game: GameLines lines, the time they took it in a file, then dead without a word</summary>
    public static int? Fake(string[] args)
    {
        if (args.Length != 2 || args[0] != FakeArg) return null;
        using var err = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false), 256) { AutoFlush = true };
        var t = Stopwatch.StartNew();
        for (int i = 0; i < GameLines; i++) err.WriteLine(Line(i));
        File.WriteAllText(args[1], t.ElapsedMilliseconds.ToString());
        Process.GetCurrentProcess().Kill();
        return 0;
    }

    public static void Run(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "os-game-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            check(GameLog.On(null) && GameLog.On("1") && !GameLog.On("0") && !GameLog.On(" off "), "log: the switch");
            Order(check);
            Full(check);
            Failed(check);
            FileInUse(check, Path.Combine(dir, "held.log"));
            // a game that writes and dies while the disk stands still for HoldMs
            var (ms, lines) = Game(dir, true);
            check(ms < HoldMs / 2, "log: the game did not wait for the disk: " + ms + " ms for " + GameLines + " lines");
            check(lines.SequenceEqual(Enumerable.Range(0, GameLines).Select(Line)), "log: a game that died lost nothing: " + lines.Length + " lines");
            (ms, lines) = Game(dir, false);
            check(ms > HoldMs / 2, "log: the old way (OPENSMASH_LOG_QUEUE=0) did hold it up, so the check sees it: " + ms + " ms");
            check(lines.Length == GameLines, "log: the old way: " + lines.Length + " lines");
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    static void Order(Action<bool, string> check)
    {
        var disk = new SlowDisk();
        var log = new GameLog("", disk.Write, true, GameLog.MaxLines, GameLog.MaxChars);
        for (int i = 0; i < 50000; i++) log.Add(Line(i));   // (would stand still here if a line waited for the disk)
        check(disk.Asked.Wait(5000) && disk.Lines.Length == 0 && !log.WaitWritten(50), "log: 50000 lines taken, none written yet");
        log.End(); log.End();
        disk.Go.Set();
        check(log.WaitWritten(10000) && disk.Lines.SequenceEqual(Enumerable.Range(0, 50000).Select(Line)), "log: all of them in order at the end");
    }

    static void Full(Action<bool, string> check)
    {
        var disk = new SlowDisk();
        var log = new GameLog("", disk.Write, true, 100, GameLog.MaxChars);
        log.Add("first");
        check(disk.Asked.Wait(5000), "log: the first line at the disk");
        for (int i = 0; i < 1000; i++) log.Add(Line(i));
        disk.Go.Set();
        check(log.WaitWritten(5000), "log: written after a full queue");
        log.Add("later");
        check(log.WaitWritten(5000), "log: written after that");
        var want = new List<string> { "first" };
        want.AddRange(Enumerable.Range(0, 100).Select(Line));
        want.Add("[log] 900 lines left out here: the disk was too slow for the log");
        want.Add("later");
        check(disk.Lines.SequenceEqual(want), "log: a full queue leaves lines out and says how many, where they were");
        log.End(); log.End();
    }

    static void Failed(Action<bool, string> check)
    {
        var disk = new SlowDisk { Fail = 1 };
        var log = new GameLog("", disk.Write, true, 100, GameLog.MaxChars);
        log.Add("a");
        check(disk.Asked.Wait(5000), "log: a line at a full disk");
        log.Add("b");
        disk.Go.Set();
        check(log.WaitWritten(5000) && disk.Lines.SequenceEqual(new[] { "[log] 1 lines missing here: the log could not be written", "b" }), "log: a write that failed is said: " + string.Join(" | ", disk.Lines));
        disk.Fail = int.MaxValue;
        log.Add("c");
        log.End(); log.End();
        var t = Stopwatch.StartNew();
        bool all = log.WaitWritten(10000);
        check(!all && t.ElapsedMilliseconds < 1000, "log: a disk that takes nothing more: the wait ends at once: " + t.ElapsedMilliseconds + " ms");
        t.Restart();
        check(!log.WaitWritten(10000) && t.ElapsedMilliseconds < 1000, "log: and every wait after it: " + t.ElapsedMilliseconds + " ms");
    }

    static void FileInUse(Action<bool, string> check, string path)
    {
        var log = new GameLog(path, null, true, GameLog.MaxLines, GameLog.MaxChars);
        log.Add("one");
        check(log.WaitWritten(5000) && File.ReadAllText(path) == "one" + Environment.NewLine, "log: a line is in the file at once, and the file can be read");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            log.Add("two");
            log.WaitWritten(200);
        }
        log.End(); log.End();
        check(log.WaitWritten(5000) && File.ReadAllText(path) == "one" + Environment.NewLine + "two" + Environment.NewLine, "log: a line that came while the file was being read is not lost");
    }

    static (long, string[]) Game(string dir, bool queued)
    {
        string took = Path.Combine(dir, "took" + queued);
        var disk = new SlowDisk();
        var log = new GameLog("", disk.Write, queued, GameLog.MaxLines, GameLog.MaxChars);
        var psi = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(FakeArg);
        psi.ArgumentList.Add(took);
        using var game = Process.Start(psi);
        log.Read(game);
        disk.Asked.Wait(20000);      // (the game's first line)
        Thread.Sleep(HoldMs);
        disk.Go.Set();
        game.WaitForExit();
        log.WaitWritten(10000);
        return (long.Parse(File.ReadAllText(took)), disk.Lines);
    }
}
