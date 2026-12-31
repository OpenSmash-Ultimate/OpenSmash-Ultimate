// SPDX-License-Identifier: GPL-3.0-or-later
// build\play.log as the Windows launcher writes it: the game's output comes through two pipes of a few KB. Each line was
// written to the file (opened, written, closed) by the same code that reads the pipes. With a disk that is busy or slow
// the reading stopped, the pipe filled up, and the game's next line waited inside the game, whichever thread wrote it.
// (0.6.4) Now a line only goes into a queue in memory; one thread writes the queue to the file, in order.
//   - The queue has a limit (MaxLines, MaxChars). When it is full, new lines are left out until the thread has taken
//     what is there, and one line in the log says how many: the game never waits.
//   - A crash or a freeze of the game loses nothing it wrote: the queue is in the launcher, not in the game, and what is
//     still in the pipe is read to its end. WaitWritten: before the log is read, after the game's end.
//   - The launcher's own normal end waits for the queue as well (at most ExitWaitMs). A launcher ended by force loses
//     what the disk had not taken yet.
//   - A new start does not wait for a disk that is busy with the last game's lines: NewSession gives that log, open or
//     not, its own file (play.prev.log), where the rest of it goes. The two never mix.
// OPENSMASH_LOG_QUEUE=0 (or off): each line written as it is read, as before.
// Linux, macOS and the Avalonia launcher do not need it: there the game writes to the file itself, no launcher between.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace OpenSmash.Core
{
    public sealed class GameLog
    {
        public const string Variable = "OPENSMASH_LOG_QUEUE";
        public const int MaxLines = 100_000, MaxChars = 16 * 1024 * 1024, ExitWaitMs = 5000;
        const int OpenTries = 200, OpenPauseMs = 50;   // (another program reading the file: 10 s, then the lines are counted as left out)
        const int FailedPauseMs = 500;

        readonly object _lock = new();
        readonly Action<string> _write;
        readonly bool _queued;
        readonly int _maxLines, _maxChars;
        List<string> _lines = new();
        int _chars, _open = 2;      // (_open: the outputs not at their end)
        long _left;                 // (lines left out because the queue was full: they come after _lines)
        long _failed;               // (lines the file did not take, a full disk: they come before _lines)
        bool _writing;
        bool _ended;                // (the thread is done: what it could not write stays unwritten, nobody waits for it)
        readonly object _opening = new();
        string _path;               // (under _opening: MoveTo)
        internal Action Opened;     // (the tests': called with the file open, before the lines go into it)

        public GameLog(string path) : this(path, null, On(Environment.GetEnvironmentVariable(Variable)), MaxLines, MaxChars) { }

        /// <summary>write: instead of the file (the tests' slow disk)</summary>
        internal GameLog(string path, Action<string> write, bool queued, int maxLines, int maxChars)
        {
            _queued = queued; _maxLines = maxLines; _maxChars = maxChars; _path = path;
            _write = write ?? (queued ? Append : text => File.AppendAllText(path, text));
            if (!queued) return;
            new Thread(Run) { IsBackground = true, Name = "play.log" }.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => WaitWritten(ExitWaitMs);
        }

        /// <summary>on unless 0 or off</summary>
        public static bool On(string value) => ExitCodeReport.On(value);

        /// <summary>every line game writes, on either output (both redirected, neither read yet), into the log;
        /// seen: called with each line first</summary>
        public void Read(Process game, Action<string> seen = null)
        {
            void Take(object _, DataReceivedEventArgs e)
            {
                if (e.Data == null) { End(); return; }
                seen?.Invoke(e.Data);
                Add(e.Data);
            }
            game.OutputDataReceived += Take;
            game.ErrorDataReceived += Take;
            game.BeginOutputReadLine();
            game.BeginErrorReadLine();
        }

        internal void Add(string line)
        {
            lock (_lock)
            {
                if (!_queued) { try { _write(line + Environment.NewLine); } catch { } return; }
                // (once one is left out, all are until the queue is taken: the line that counts them stands where they were)
                if (_left > 0 || _lines.Count >= _maxLines || _chars + line.Length > _maxChars) { _left++; return; }
                _lines.Add(line);
                _chars += line.Length;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>one of the two outputs is at its end; after both the thread ends when all is written</summary>
        internal void End() { lock (_lock) { _open--; Monitor.PulseAll(_lock); } }

        bool Empty => _lines.Count == 0 && _left == 0 && _failed == 0;

        /// <summary>until every line read so far is in the file, at most ms; false: not all of them are (at once when they never
        /// will be: the game has ended and the disk took nothing)</summary>
        public bool WaitWritten(int ms)
        {
            var t = Stopwatch.StartNew();
            lock (_lock)
            {
                while (_writing || !Empty)
                {
                    long rest = ms - t.ElapsedMilliseconds;
                    if (rest <= 0 || _ended) return false;
                    Monitor.Wait(_lock, (int)rest);
                }
                return true;
            }
        }

        void Run()
        {
            while (true)
            {
                List<string> lines;
                long left, failed;
                bool last;
                lock (_lock)
                {
                    while (Empty && _open > 0) Monitor.Wait(_lock);
                    if (Empty) { _ended = true; return; }
                    lines = _lines; left = _left; failed = _failed;
                    _lines = new(); _chars = 0; _left = _failed = 0;
                    _writing = true;
                    last = _open <= 0;
                }
                var text = new StringBuilder();
                if (failed > 0) text.Append("[log] ").Append(failed).Append(" lines missing here: the log could not be written").Append(Environment.NewLine);
                foreach (string line in lines) text.Append(line).Append(Environment.NewLine);
                if (left > 0) text.Append("[log] ").Append(left).Append(" lines left out here: the disk was too slow for the log").Append(Environment.NewLine);
                bool ok = true;
                try { _write(text.ToString()); } catch { ok = false; }
                lock (_lock)
                {
                    if (!ok) _failed = failed + lines.Count + left;   // (said when the file can be written again)
                    _writing = false;
                    _ended = !ok && last;   // (the game has ended and the file still takes nothing)
                    Monitor.PulseAll(_lock);
                    if (_ended) return;
                    if (ok) continue;
                    var t = Stopwatch.StartNew();   // (then again; at once when the game ends)
                    for (long rest = FailedPauseMs; rest > 0 && _open > 0; rest = FailedPauseMs - t.ElapsedMilliseconds) Monitor.Wait(_lock, (int)rest);
                }
            }
        }

        /// <summary>Before a new game's log is begun: log, the last game's (last: its GameLog, or null), becomes prev, and log is
        /// empty. The last game's lines are waited for at most waitMs; those still to come then go into prev as well.</summary>
        public static void NewSession(GameLog last, string log, string prev, int waitMs = 2000)
        {
            last?.WaitWritten(waitMs);
            if (last == null || !last.MoveTo(prev))
                try { if (File.Exists(log) && new FileInfo(log).Length > 0) File.Copy(log, prev, true); } catch { }
            try { File.WriteAllText(log, ""); } catch { }
        }

        /// <summary>this log goes on in another file, with what it has: its open file is renamed (Open allows it), so a write the
        /// disk is still busy with goes there too. False: nothing was renamed (the log is complete, or another program holds
        /// the file; the lines still to come go to the other file in that case too).</summary>
        bool MoveTo(string path)
        {
            if (!_queued) return false;
            lock (_lock) if (_ended) return false;
            lock (_opening)
            {
                string old = _path;
                _path = path;
                try { File.Move(old, path, true); return true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
            }
        }

        // Opened and closed each time, as before: File.ReadAllText and File.Copy refuse a file somebody has open to write.
        void Append(string text)
        {
            byte[] data = new UTF8Encoding(false).GetBytes(text);
            using var f = Open();
            Opened?.Invoke();
            f.Write(data, 0, data.Length);
        }

        FileStream Open()
        {
            for (int i = 1; ; i++)
                try { lock (_opening) return new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete); }
                catch (Exception e) when (i < OpenTries && e is IOException or UnauthorizedAccessException) { Thread.Sleep(OpenPauseMs); }
        }
    }
}
