using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace OpenSmash.Launcher
{
    // Controllers read on a thread of their own. Starting SDL and opening a pad takes a quarter of a second on Windows, in which the
    // window could neither draw nor answer. SDL is started, read and ended on this one thread, as its Windows parts expect. The
    // window asks and waits a moment for the answer, which comes at once unless a pad is being opened: then it goes on with what it had.
    internal sealed class PadThread : IPadSource
    {
        static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(5);
        readonly BlockingCollection<Action> asked = new();
        readonly ManualResetEventSlim opened = new();
        readonly Thread thread;
        ManualResetEventSlim? answer;
        // (written by the thread, read by the window: each under the lock)
        IPadSource? pads;
        IReadOnlyList<PadDevice> list = [];
        readonly Dictionary<uint, (ISet<string> Held, (int, int) Left, (int, int) Right)> read = new();
        string problem = "";

        public PadThread(Func<IPadSource> open)
        {
            thread = new Thread(() => Run(open)) { IsBackground = true, Name = "controllers" };
            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);   // (as the window's own)
            thread.Start();
        }

        public bool Opening => !opened.IsSet;
        // (waits until they are open: a page that says why there is no pad has to know it)
        public string Problem { get { opened.Wait(); return problem; } }

        void Run(Func<IPadSource> open)
        {
            try { pads = open(); problem = pads.Problem; list = pads.Pads(); }
            // (whatever it is, such as a project folder that went away meanwhile: on this thread it would end the launcher)
            catch (Exception e) { problem = "Controllers could not be read: " + e.Message; }
            opened.Set();
            foreach (var ask in asked.GetConsumingEnumerable()) { Messages(); ask(); }
            pads?.Dispose();
        }

        void Ask(Action what)
        {
            if (Opening || asked.IsAddingCompleted || answer is { IsSet: false }) return;   // (still busy with the last one)
            var done = answer = new ManualResetEventSlim();
            // (an error on this thread would end the launcher: the window goes on with what it had, and asks again)
            asked.Add(() => { try { what(); } catch (Exception e) { Trace.WriteLine("controllers: " + e.Message); } finally { done.Set(); } });
            done.Wait(Moment);
        }

        public IReadOnlyList<PadDevice> Pads()
        {
            Ask(() => { var now = pads?.Pads() ?? []; lock (read) list = now; });
            if (Opening) return [];
            lock (read) return list;
        }

        public ISet<string> Pressed(uint id)
        {
            Ask(() =>
            {
                if (pads == null) return;
                var held = pads.Pressed(id); var left = pads.Stick(id, false); var right = pads.Stick(id, true);
                lock (read) read[id] = (held, left, right);
            });
            lock (read) return read.TryGetValue(id, out var r) ? r.Held : new HashSet<string>();
        }

        public (int X, int Y) Stick(uint id, bool right)   // (read along with Pressed)
        {
            lock (read) return read.TryGetValue(id, out var r) ? right ? r.Right : r.Left : (0, 0);
        }

        // Waits for the end: a game that starts next finds the pads free.
        public void Dispose()
        {
            if (asked.IsAddingCompleted) return;
            asked.CompleteAdding();
            thread.Join(TimeSpan.FromSeconds(3));
        }

        // What Windows sends to the hidden windows SDL may make on this thread, such as a device coming or going.
        [StructLayout(LayoutKind.Sequential)] struct Message { public IntPtr Window; public uint What; public IntPtr W, L; public uint Time; public int X, Y; public uint Private; }
        [DllImport("user32.dll", ExactSpelling = true)] static extern bool PeekMessageW(out Message message, IntPtr window, uint from, uint to, uint remove);
        [DllImport("user32.dll", ExactSpelling = true)] static extern IntPtr DispatchMessageW(in Message message);
        static void Messages()
        {
            if (!OperatingSystem.IsWindows()) return;
            while (PeekMessageW(out var message, IntPtr.Zero, 0, 0, 1)) DispatchMessageW(message);
        }
    }
}
