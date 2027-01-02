// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public enum ProgressStatus { Queued, Running, Done, Failed, Stopped }

    public sealed record ProgressSnapshot(
        int Id,
        string Kind,
        string Name,
        ProgressStatus Status,
        string Step,
        float Fraction,
        string Eta,
        int Attempts,
        string RestartReason,
        string Error,
        string? LogPath,
        bool CanCancel,
        bool Cancelling,
        double ElapsedSeconds,
        int LogRevision,
        IReadOnlyList<string> Lines,
        int DroppedLines = 0);

    /// <summary>Session tracker for background launcher tasks (updates, game builds, plugin builds, shader prep,
    /// HDR installs, storage moves, mod installs): keeps active state, restarts/loops, failures, and live output.</summary>
    public sealed class LauncherProgress
    {
        public const int MaxLogLines = 800, MaxHistory = 32, MaxLineChars = 4096;
        static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
        static readonly Regex Ansi = new(@"(?:\x1B\[[0-9;?]*[ -/]*[@-~]|\x9B[0-9;?]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)?|\x1B[_PX^][^\x1B]*(?:\x1B\\)?|\x1B[@-Z\\-_])", RegexOptions.CultureInvariant, RegexTimeout);
        static readonly Regex UnsafeChars = new(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F-\x9F\u200E\u200F\u202A-\u202E\u2066-\u2069]", RegexOptions.CultureInvariant, RegexTimeout);
        public static readonly Regex ConsoleBar = new(@"^\s*\[[#-]{8,}\]\s*\d+%\s*", RegexOptions.CultureInvariant, RegexTimeout);
        static readonly Regex WarmFail = new(@"(?:not warmed.*?\(([^)]+)\)|warm.*?(?:stopped|failed|exit(?:ed)?(?: with)? code \d+)|ERROR:\s*(.+)|FAILED:\s*(.+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        static readonly Regex PluginMention = new(@"([A-Za-z0-9._-]+\.(?:nro|dll|so))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        static readonly Regex PluginFail = new(@"\b(?:crash(?:ed|ing)?|fault(?:ed)?|fail(?:ed|ing)?|error|stop(?:ped|ping)?|abort(?:ed)?|panic(?:ked)?|exit(?:ed)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        sealed class Entry
        {
            public int Id;
            public string Kind = "";
            public string Name = "";
            public ProgressStatus Status;
            public string Step = "";
            public float Fraction = -1;
            public string Eta = "";
            public int Attempts = 1;
            public string RestartReason = "";
            public string LastHint = "";
            public string Error = "";
            public string? LogPath;
            public bool CanCancel;
            public bool Cancelling;
            public long StartTicks;
            public long? EndTicks;
            public int LogRevision;
            public int DroppedLines;
            public float MaxFraction = -1;
            public int WarmStarts;
            public readonly List<string> Lines = new();

            public ProgressSnapshot Snapshot(long nowTicks, bool includeLines = true) => new(
                Id, Kind, Name, Status, Step, Fraction, Eta, Attempts, RestartReason, Error, LogPath, CanCancel, Cancelling,
                Math.Max(0, ((EndTicks ?? nowTicks) - StartTicks) / (double)Stopwatch.Frequency), LogRevision,
                includeLines ? Lines.ToArray() : Array.Empty<string>(), DroppedLines);
        }

        readonly object _gate = new();
        readonly Func<long> _clock;
        readonly List<Entry> _active = new();
        readonly List<Entry> _queued = new();
        readonly List<Entry> _history = new();
        int _nextId;
        int? _unseenFailureId;

        public LauncherProgress() : this(Stopwatch.GetTimestamp) { }
        internal LauncherProgress(Func<long> clock) => _clock = clock;

        public event Action? Changed;

        public int? UnseenFailureId { get { lock (_gate) return _unseenFailureId; } }
        public void ClearUnseenFailure(string? onlyKind = null)
        {
            bool notify = false;
            lock (_gate)
            {
                if (_unseenFailureId is int id && (onlyKind == null || _history.Any(h => h.Id == id && h.Kind == onlyKind)))
                {
                    _unseenFailureId = null;
                    notify = true;
                }
            }
            if (notify) Changed?.Invoke();
        }

        public int Begin(string kind, string name, string? logPath = null, bool canCancel = false, string step = "", float fraction = -1, bool suppressUnseenClear = false)
        {
            int id;
            lock (_gate)
            {
                var entry = new Entry
                {
                    Id = ++_nextId,
                    Kind = kind,
                    Name = CleanField(name),
                    Status = ProgressStatus.Running,
                    Step = CleanField(step),
                    Fraction = fraction,
                    MaxFraction = fraction,
                    LogPath = logPath,
                    CanCancel = canCancel,
                    StartTicks = _clock(),
                };
                _active.Add(entry);
                if (!suppressUnseenClear && _unseenFailureId is int seen && _history.Any(h => h.Id == seen && h.Kind == kind))
                    _unseenFailureId = null;
                id = entry.Id;
            }
            Changed?.Invoke();
            return id;
        }

        /// <summary>Continues an earlier job of the same kind (such as an automatic shader restart loop) instead of filling history
        /// with duplicate rows, bumping Attempts and recording why the prior try stopped.</summary>
        public int ResumeOrBegin(int? existingId, string kind, string name, string reason = "", string? logPath = null, bool canCancel = false)
        {
            if (existingId is int id)
            {
                bool resumed = false;
                lock (_gate)
                {
                    if (_history.FirstOrDefault(e => e.Id == id) is { } prev && prev.Kind == kind)
                    {
                        _history.Remove(prev);
                        _active.Add(prev);
                        prev.Status = ProgressStatus.Running;
                        prev.EndTicks = null;
                        prev.CanCancel = canCancel;
                        prev.Cancelling = false;
                        prev.Fraction = -1;
                        prev.MaxFraction = -1;
                        prev.Eta = "";
                        if (_unseenFailureId == prev.Id) _unseenFailureId = null;
                        if (!string.IsNullOrEmpty(logPath)) prev.LogPath = logPath;
                        BumpRestartLocked(prev, string.IsNullOrEmpty(reason) ? prev.Error : reason);
                        prev.Error = "";
                        resumed = true;
                    }
                    else if (_active.FirstOrDefault(e => e.Id == id) is { } live && live.Kind == kind)
                    {
                        live.CanCancel = canCancel;
                        live.Fraction = -1;
                        live.MaxFraction = -1;
                        live.Eta = "";
                        if (!string.IsNullOrEmpty(logPath)) live.LogPath = logPath;
                        BumpRestartLocked(live, reason);
                        resumed = true;
                    }
                }
                if (resumed) { Changed?.Invoke(); return id; }
            }
            return Begin(kind, name, logPath, canCancel);
        }

        public int Enqueue(string kind, string name, string step = "Waiting")
        {
            int id;
            lock (_gate)
            {
                var entry = new Entry { Id = ++_nextId, Kind = kind, Name = CleanField(name), Status = ProgressStatus.Queued, Step = CleanField(step), StartTicks = _clock() };
                _queued.Add(entry);
                id = entry.Id;
            }
            Changed?.Invoke();
            return id;
        }

        public bool RemoveQueued(int id)
        {
            bool removed;
            lock (_gate) removed = _queued.RemoveAll(e => e.Id == id) > 0;
            if (removed) Changed?.Invoke();
            return removed;
        }

        public void SetLogPath(int id, string? logPath)
        {
            if (string.IsNullOrEmpty(logPath)) return;
            bool changed = false;
            lock (_gate)
            {
                if (FindLocked(id) is { } e && e.LogPath != logPath) { e.LogPath = logPath; changed = true; }
            }
            if (changed) Changed?.Invoke();
        }

        public void Step(int id, string? step = null, float? fraction = null, string? eta = null, bool? canCancel = null)
        {
            bool changed = false;
            lock (_gate)
            {
                if (FindLocked(id) is not { } e) return;
                if (step != null && CleanField(step) is var cs && cs != e.Step) { e.Step = cs; changed = true; }
                if (eta != null && CleanField(eta) is var ce && ce != e.Eta) { e.Eta = ce; changed = true; }
                if (canCancel is bool c && c != e.CanCancel) { e.CanCancel = c; changed = true; }
                if (fraction is float f)
                {
                    float norm = f < 0 ? -1 : Math.Clamp(f, 0f, 1f);
                    if (norm >= 0 && e.MaxFraction >= 0.15f && e.MaxFraction - norm >= 0.08f)
                    {
                        BumpRestartLocked(e, e.LastHint.Length > 0 ? e.LastHint : $"progress reset from {(int)Math.Round(e.MaxFraction * 100)}%");
                        e.MaxFraction = norm;
                        changed = true;
                    }
                    else if (norm > e.MaxFraction) e.MaxFraction = norm;
                    if (Math.Abs(norm - e.Fraction) >= 0.001f) { e.Fraction = norm; changed = true; }
                }
            }
            if (changed) Changed?.Invoke();
        }

        public void NoteRestart(int id, string reason = "")
        {
            bool changed = false;
            lock (_gate)
            {
                if (FindLocked(id) is { } e)
                {
                    BumpRestartLocked(e, reason);
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }

        public void Line(int id, string raw)
        {
            string clean = CleanLine(raw);
            if (clean.Length == 0) return;
            lock (_gate)
            {
                if (FindLocked(id) is not { } e) return;
                bool prevBar = false;
                if (e.Lines.Count > 0)
                {
                    try { prevBar = ConsoleBar.IsMatch(clean) && ConsoleBar.IsMatch(e.Lines[^1]); }
                    catch (RegexMatchTimeoutException) { }
                }
                if (prevBar) e.Lines[^1] = clean;
                else AppendLineLocked(e, clean);
                e.LogRevision++;

                try
                {
                    if (PluginMention.Match(clean) is { Success: true } pm && (WarmFail.IsMatch(clean) || PluginFail.IsMatch(clean)))
                        e.LastHint = pm.Groups[1].Value;
                    else if (WarmFail.Match(clean) is { Success: true } wf)
                    {
                        string cause = (wf.Groups[1].Success ? wf.Groups[1].Value : wf.Groups[2].Success ? wf.Groups[2].Value : wf.Groups[3].Value).Trim();
                        if (cause.Length > 0) e.LastHint = cause;
                    }
                }
                catch (RegexMatchTimeoutException) { }

                if (e.Kind == "shaders" && clean.StartsWith("warm: drawing the cache once through", StringComparison.OrdinalIgnoreCase))
                {
                    e.WarmStarts++;
                    if (e.WarmStarts > 1) BumpRestartLocked(e, e.LastHint);
                }
            }
            Changed?.Invoke();
        }

        public void MarkCancelling(int id)
        {
            bool changed = false;
            lock (_gate)
            {
                if (FindLocked(id) is { Status: ProgressStatus.Running } e && !e.Cancelling)
                {
                    e.Cancelling = true;
                    changed = true;
                }
            }
            if (changed) Changed?.Invoke();
        }

        public void Finish(int id, ProgressStatus status, string error = "", bool recordUnseen = true)
        {
            if (status is ProgressStatus.Queued or ProgressStatus.Running) status = ProgressStatus.Done;
            bool finished = false;
            lock (_gate)
            {
                var e = _active.FirstOrDefault(x => x.Id == id);
                int from = 0;
                if (e == null) { e = _queued.FirstOrDefault(x => x.Id == id); from = 1; }
                if (e == null) return;
                if (from == 0) _active.Remove(e); else _queued.Remove(e);

                e.Status = status;
                e.EndTicks = _clock();
                e.CanCancel = false;
                e.Cancelling = false;
                e.Error = CleanField(error);
                if (status == ProgressStatus.Done && e.Fraction >= 0) e.Fraction = 1f;
                if (status == ProgressStatus.Failed && e.Error.Length == 0 && e.LastHint.Length > 0)
                    e.Error = e.LastHint;

                _history.Insert(0, e);
                if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
                if (status == ProgressStatus.Failed && recordUnseen) _unseenFailureId = e.Id;
                else if (_unseenFailureId == e.Id) _unseenFailureId = null;
                finished = true;
            }
            if (finished) Changed?.Invoke();
        }

        public (int ActiveCount, ProgressSnapshot? PrimaryActive) ActiveSummary()
        {
            lock (_gate)
            {
                if (_active.Count == 0) return (0, null);
                return (_active.Count, _active[0].Snapshot(_clock(), includeLines: false));
            }
        }

        public int? FindActiveId(string kind)
        {
            lock (_gate) return _active.FirstOrDefault(e => e.Kind == kind)?.Id;
        }

        public (IReadOnlyList<ProgressSnapshot> Active, IReadOnlyList<ProgressSnapshot> Queued, IReadOnlyList<ProgressSnapshot> History) Snapshots(bool includeLines = true)
        {
            lock (_gate)
            {
                long now = _clock();
                return (
                    _active.Select(e => e.Snapshot(now, includeLines)).ToArray(),
                    _queued.Select(e => e.Snapshot(now, includeLines)).ToArray(),
                    _history.Select(e => e.Snapshot(now, includeLines)).ToArray());
            }
        }

        public ProgressSnapshot? Get(int id, bool includeLines = true)
        {
            lock (_gate)
            {
                long now = _clock();
                return (FindLocked(id) ?? _history.FirstOrDefault(e => e.Id == id))?.Snapshot(now, includeLines);
            }
        }

        public ProgressSnapshot? UnseenFailure()
        {
            lock (_gate)
            {
                if (_unseenFailureId is not int id) return null;
                return _history.FirstOrDefault(e => e.Id == id && e.Status == ProgressStatus.Failed)?.Snapshot(_clock(), includeLines: false);
            }
        }

        Entry? FindLocked(int id) => _active.FirstOrDefault(e => e.Id == id) ?? _queued.FirstOrDefault(e => e.Id == id);

        static void AppendLineLocked(Entry e, string clean)
        {
            e.Lines.Add(clean);
            if (e.Lines.Count > MaxLogLines)
            {
                int drop = e.Lines.Count - MaxLogLines;
                e.Lines.RemoveRange(0, drop);
                e.DroppedLines += drop;
            }
        }

        static void BumpRestartLocked(Entry e, string reason)
        {
            e.Attempts++;
            string clean = CleanField(reason);
            if (clean.Length > 0) e.LastHint = clean;
            string detail = e.LastHint.Length > 0 ? e.LastHint : "";
            e.RestartReason = detail;
            AppendLineLocked(e, $"=== Attempt {e.Attempts}" + (detail.Length > 0 ? $" ({detail})" : "") + " ===");
            e.LogRevision++;
        }

        static string CleanField(string? raw) => CleanText(raw, 280);

        public static string CleanLine(string? raw) => CleanText(raw, MaxLineChars);

        static string CleanText(string? raw, int maxChars)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s;
            try
            {
                s = Ansi.Replace(raw, "").Replace("\r\n", "\n").TrimEnd('\r', '\n');
                if (s.IndexOf('\r') >= 0)
                {
                    var parts = s.Split('\r', StringSplitOptions.RemoveEmptyEntries);
                    s = parts.Length > 0 ? parts[^1] : "";
                }
                s = UnsafeChars.Replace(s, "").TrimEnd();
            }
            catch (RegexMatchTimeoutException)
            {
                s = raw.Length > maxChars ? raw[..maxChars] : raw;
                s = s.TrimEnd();
            }
            return s.Length > maxChars ? s[..maxChars] + "..." : s;
        }
    }
}
