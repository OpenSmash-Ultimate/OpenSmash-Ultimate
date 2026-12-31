using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    /// <summary>(0.6.4) A download that stands still ends and is tried again: HttpClient's own time-out does not count while
    /// the file itself is read, so a connection that brought nothing any more was waited for without an end.</summary>
    public static class Downloads
    {
        public static int StallSeconds = 60, Tries = 3, PauseMs = 3000;   // (tests: shorter)

        /// <summary>one wait for data (the answer's head, the next piece): an IOException when nothing came for StallSeconds</summary>
        public static async Task<T> Within<T>(Func<CancellationToken, Task<T>> wait, CancellationToken cancel)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(StallSeconds));
            try { return await wait(limit.Token); }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                throw new IOException("Nothing came from the server for " + StallSeconds + " seconds. Check the internet connection, then try again.");
            }
        }

        /// <summary>a whole download, from its start again (Tries times in all) when the connection was what failed</summary>
        public static async Task Tried(Func<Task> whole, CancellationToken cancel)
        {
            for (int i = 1; ; i++)
            {
                try { await whole(); return; }
                catch (Exception e) when (i < Tries && !cancel.IsCancellationRequested && Passing(e)) { }
                await Task.Delay(PauseMs, cancel);
            }
        }

        static bool Passing(Exception e) =>
            e is HttpRequestException h ? h.StatusCode is not { } c || (int)c >= 500 || (int)c == 408 || (int)c == 429 : e is IOException;
    }
}
