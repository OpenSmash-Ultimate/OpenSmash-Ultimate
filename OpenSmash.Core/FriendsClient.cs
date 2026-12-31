// SPDX-License-Identifier: GPL-3.0-or-later
// The friends list of the signed-in account (docs/FRIENDS.md): the launchers' client of the friends server, no UI. Off,
// and nothing sent, unless SSBU_FRIENDS_URL names the server. POST /friends/sync says the launcher is open and gets the
// list, POST /friends/<action> changes it; the proof is the lobby ticket (LobbyBoard.TicketHeader). It is a credential:
// https only (http to this PC, for tools/dev/fake_friends.py) and no redirect is followed.
// A launcher calls TickAsync every second or so from its UI thread; when to ask is decided here, from the server's "next".
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class Friend
    {
        public string Id = "", Name = "", Region = "";   // (name: with its number, "Ann#0002")
        public string State = FriendsList.Offline;
        public bool Online => State != FriendsList.Offline;
    }

    public sealed class FriendsList
    {
        public const string Offline = "offline";
        static readonly string[] States = { "launcher", "menus", "arena", "match", "busy" };

        public string Rev = "", Me = "", Note = "";
        public long NoteId;
        public bool Same;           // nothing changed since the rev asked with: only Rev and Next are there
        public int Next = 30;       // seconds until the next sync
        public List<Friend> Friends = new List<Friend>();   // online first, then by name
        public List<Friend> Requests = new List<Friend>(), Sent = new List<Friend>(), Blocked = new List<Friend>();

        /// <summary>an answer of the friends server; null when it is not one</summary>
        public static FriendsList Parse(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                var r = d.RootElement;
                if (r.ValueKind != JsonValueKind.Object || Str(r, "rev", 64) == "") return null;
                var list = new FriendsList { Rev = Str(r, "rev", 64), Same = r.TryGetProperty("same", out var same) && same.ValueKind == JsonValueKind.True };
                if (r.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.Number) list.Next = (int)Math.Clamp(n.GetDouble(), 2, 300);
                if (list.Same) return list;
                if (!r.TryGetProperty("friends", out var fs) || fs.ValueKind != JsonValueKind.Array) return null;
                list.Me = Str(r, "me", 64);
                list.Note = Str(r, "note", 200);
                if (r.TryGetProperty("note_id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long note)) list.NoteId = note;
                list.Friends = People(r, "friends").OrderByDescending(f => f.Online).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
                list.Requests = People(r, "requests");
                list.Sent = People(r, "sent");
                list.Blocked = People(r, "blocked");
                return list;
            }
            catch (Exception e) when (e is JsonException || e is InvalidOperationException) { return null; }   // (the second: a string that is not text)
        }

        static List<Friend> People(JsonElement o, string name)
        {
            var list = new List<Friend>();
            if (!o.TryGetProperty(name, out var rows) || rows.ValueKind != JsonValueKind.Array) return list;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var f = new Friend { Id = Str(row, "id", 40), Name = Str(row, "name", 64), Region = Str(row, "region", 60) };
                string state = Str(row, "state", 20);
                if (Array.IndexOf(States, state) >= 0) f.State = state;   // (one this launcher does not know: offline)
                if (f.Id != "" && f.Id.Length < 40 && f.Name != "") list.Add(f);
            }
            return list;
        }

        /// <summary>a string of the answer, on one line and at most max characters</summary>
        internal static string Str(JsonElement o, string name, int max)
        {
            if (!o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return "";
            string s = new string((v.GetString() ?? "").Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c).ToArray()).Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }
    }

    public enum FriendsStatus { SignedOut, Connecting, Ready, Refused, Unreachable }   // (Refused: the server did not take the ticket, a 401)

    public sealed class FriendsClient
    {
        public const string UrlVariable = "SSBU_FRIENDS_URL";
        public const int MaxAnswer = 1 << 20;   // bytes
        const int SlowSeconds = 300, AtOnceSeconds = 2;

        readonly string url;
        readonly Func<string> who;                  // the signed-in account's id, null while signed out
        readonly Func<Task<string>> ticket;
        readonly HttpClient http;
        readonly SemaphoreSlim one = new SemaphoreSlim(1, 1);   // (one request at a time: an older answer never replaces a newer one)
        string owner;                               // whose list this is
        FriendsList list = new FriendsList();
        FriendsStatus status = FriendsStatus.Connecting;
        DateTime next = DateTime.MinValue, asked = DateTime.MinValue;
        int nextSeconds = 30, failed;
        long noteSeen = -1;

        /// <summary>the clock and the random part (0..1) of the back-off, for tests</summary>
        public Func<DateTime> Clock = () => DateTime.UtcNow;
        public Func<double> Random = System.Random.Shared.NextDouble;
        /// <summary>the lobby region the player is on ("" none)</summary>
        public Func<string> Region = () => "";

        /// <summary>the last line for the player, a refusal or the server's note, and whether it is a refusal</summary>
        public string Line { get; private set; } = "";
        public bool LineBad { get; private set; }
        public bool Acting { get; private set; }

        public FriendsStatus Status { get { Owner(); return owner == null ? FriendsStatus.SignedOut : status; } }
        public FriendsList List { get { Owner(); return list; } }
        /// <summary>when the next sync is due</summary>
        public DateTime NextAt => next;

        public FriendsClient(string url, Func<string> who, Func<Task<string>> ticket, HttpMessageHandler handler = null)
        {
            this.url = ParseUrl(url) ?? throw new ArgumentException("not a friends server's address", nameof(url));
            this.who = who; this.ticket = ticket;
            http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = MaxAnswer };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenSmash-Launcher/" + Updater.Current);   // (as Account's: some hosts refuse requests without one)
        }

        /// <summary>the launchers' client; null when friends are off (SSBU_FRIENDS_URL not set, or no accounts service)</summary>
        public static FriendsClient For(Account account, string root)
        {
            string set = Environment.GetEnvironmentVariable(UrlVariable);
            if (string.IsNullOrWhiteSpace(set) || account == null || !account.Service.Configured) return null;
            if (ParseUrl(set) == null) { Updater.Log(root, "friends: " + UrlVariable + " is not an https address, friends are off"); return null; }
            return new FriendsClient(set, () => account.SignedIn ? account.Me.Id : null, async () =>
            {
                try { return await account.LobbyTicketAsync(); }
                catch (Exception e) { Updater.Log(root, "friends: no lobby ticket now: " + e.Message); return LobbyBoard.StoredTicket(root); }
            }) { Region = () => ServerRegion.Current(root)?.Id ?? "" };
        }

        /// <summary>"https://host[:port]" without a slash at the end; null when the ticket must not go there</summary>
        public static string ParseUrl(string value)
        {
            if (!Uri.TryCreate((value ?? "").Trim(), UriKind.Absolute, out var u) || u.AbsolutePath != "/" || u.Query != "" || u.Fragment != "" || u.UserInfo != "") return null;
            bool local = u.Scheme == Uri.UriSchemeHttp && (u.Host == "127.0.0.1" || u.Host == "localhost");
            return u.Scheme == Uri.UriSchemeHttps || local ? u.GetLeftPart(UriPartial.Authority) : null;
        }

        /// <summary>a name with its number, as "add" takes it</summary>
        public static bool FullName(string name)
        {
            name = (name ?? "").Trim();
            int at = name.LastIndexOf('#');
            return at > 0 && at <= 32 && name.Length - at == 5 && name.Skip(at + 1).All(char.IsAsciiDigit);
        }

        // Signed out, or another account since: nothing of the last one's list stays.
        void Owner()
        {
            string now = who();
            if (now == owner) return;
            owner = now;
            list = new FriendsList(); status = FriendsStatus.Connecting; next = DateTime.MinValue; failed = 0; noteSeen = -1; nextSeconds = 30;
            Say("", false);
        }

        void Say(string line, bool bad) { Line = line; LineBad = bad; }
        public void ClearLine() => Say("", false);

        /// <summary>the friends page was opened: asked at once, at most once in two seconds</summary>
        public void Opened()
        {
            var soon = asked == DateTime.MinValue ? Clock() : asked.AddSeconds(AtOnceSeconds);
            if (soon < next) next = soon;
        }

        // (a time further away than any wait: this PC's clock was set back)
        bool Due(DateTime now) => now >= next || next > now.AddSeconds(SlowSeconds + 1);

        /// <summary>a sync when one is due; false when nothing was asked</summary>
        public async Task<bool> TickAsync()
        {
            Owner();
            if (owner == null || !Due(Clock()) || !one.Wait(0)) return false;
            try
            {
                await PostAsync("sync", new Dictionary<string, string> { ["state"] = "launcher", ["region"] = Region() ?? "", ["rev"] = list.Rev });
                return true;
            }
            finally { one.Release(); }
        }

        /// <summary>add (to: a full name), accept, decline, remove, block or unblock (to: an id). True when the server did it;
        /// else Line says why not.</summary>
        public async Task<bool> ActAsync(string action, string to)
        {
            Owner();
            if (owner == null || Acting) return false;
            string mine = owner;
            Acting = true;
            await one.WaitAsync();
            try { return who() == mine && await PostAsync(action, new Dictionary<string, string> { ["to"] = (to ?? "").Trim() }); }
            finally { Acting = false; one.Release(); }
        }

        async Task<bool> PostAsync(string what, Dictionary<string, string> body)
        {
            string mine = owner, text = null;
            int code = 0;
            asked = Clock();
            try
            {
                string t = await ticket();
                if (who() != mine) return false;
                if (!string.IsNullOrEmpty(t))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, url + "/friends/" + what)
                    { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
                    req.Headers.TryAddWithoutValidation(LobbyBoard.TicketHeader, t);
                    using var r = await http.SendAsync(req);   // (the whole answer, at most MaxAnswer)
                    code = (int)r.StatusCode;
                    text = await r.Content.ReadAsStringAsync();
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is InvalidOperationException) { code = 0; }
            Owner();
            if (owner != mine) return false;   // (signed out while it was asked)

            bool sync = what == "sync";
            var got = code == 200 ? FriendsList.Parse(text) : null;
            if (got != null && !(got.Same && list.Rev == ""))   // ("same" as a list this client never had: not an answer)
            {
                failed = 0;
                nextSeconds = got.Next;
                var later = Clock().AddSeconds(nextSeconds);
                if (sync || later < next) next = later;   // (an action does not say where the player is: the sync's time stays)
                status = FriendsStatus.Ready;
                if (got.Same) { list.Rev = got.Rev; return true; }
                list = got;
                if (!sync) Say("", false);
                // (the first list of a run brings the last note again: it was shown then)
                if (noteSeen >= 0 && got.NoteId != noteSeen && got.Note != "") Say(got.Note, false);
                noteSeen = got.NoteId;
                return true;
            }
            if (code == 401)
            {
                status = FriendsStatus.Refused;
                next = Clock().AddSeconds(SlowSeconds);
                return false;
            }
            if (!sync && code >= 400 && code < 500 && code != 429)
            {
                Say(Error(text), true);   // (that request only: the list stays, and the next sync's time)
                return false;
            }
            // no answer, 429, 5xx, or something that is not the friends server's: longer each time, with a random part
            status = FriendsStatus.Unreachable;
            failed = Math.Min(failed + 1, 10);
            next = Clock().AddSeconds(Math.Min(SlowSeconds, nextSeconds * Math.Pow(2, failed)) * (0.75 + 0.25 * Random()));
            if (!sync) Say("The friends server is not answering. Try again later.", true);
            return false;
        }

        static string Error(string json)
        {
            string line = "";
            try { using var d = JsonDocument.Parse(json ?? ""); if (d.RootElement.ValueKind == JsonValueKind.Object) line = FriendsList.Str(d.RootElement, "error", 200); }
            catch (Exception e) when (e is JsonException || e is InvalidOperationException) { }
            return line != "" ? line : "That did not work.";
        }
    }
}
