// SPDX-License-Identifier: GPL-3.0-or-later
// OpenSmash accounts: the SSBU Arena accounts service (one Supabase project for both games), with Discord as the
// identity. Sign-in in the player's browser (RFC 8252, a loopback redirect to http://127.0.0.1:<random port>):
// - default: OpenSmash's accounts site (AccountService.DefaultSignInPage, https://account.opensmashultimate.com/launcher),
//   where the player signs in with Discord or with e-mail and password; the page sends the browser back with
//   ?state=..&refresh_token=.. ("sign_in_page" in account_service.json or OPENSMASH_SIGNIN_PAGE names another page);
// - without a sign-in page ("sign_in_page": "direct", or a service of one's own set by the install's config or
//   OPENSMASH_SUPABASE_URL): Supabase's own OAuth with PKCE (provider discord). The browser comes back with ?code=...,
//   which only this launcher can turn into a session (it alone has the code verifier). Supabase must allow the redirect
//   http://127.0.0.1:*/** (Auth > URL Configuration > Redirect URLs).
// The session (the refresh token) is kept for this user only: DPAPI on Windows, a file only the user can read elsewhere.
// The lobby ticket ("<user id>|<name>|<expiry>.<HMAC>", public.lobby_ticket) lets the game into the official lobby.
// The publishable key is meant for clients: what it can do is decided by Row Level Security and the database functions.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public sealed class Profile
    {
        public string Id, Email, Username, DiscordId;
        public string Tag = NameCode.None;   // (NameCode.cs: "0007", "48K1")
        public string Display => Username + "#" + Tag;
    }

    public sealed class AccountException : Exception
    {
        public int Status; public string Body;
        public AccountException(string message, int status = 0, string body = null) : base(message) { Status = status; Body = body ?? ""; }
    }

    public sealed class AccountService
    {
        public string Url, Key, SignInPage, AccountPage;
        public bool Configured => !string.IsNullOrEmpty(Url) && !string.IsNullOrEmpty(Key);
        /// <summary>OpenSmash's accounts site: the sign-in page the launcher opens (Discord, or e-mail and password) and the
        /// player's account page. They belong to the accounts service built into the release.</summary>
        public const string DefaultSignInPage = "https://account.opensmashultimate.com/launcher";
        public const string DefaultAccountPage = "https://account.opensmashultimate.com/account";
        /// <summary>"sign_in_page": "direct" = no sign-in page: Discord straight from Supabase (PKCE)</summary>
        public const string Direct = "direct";
        bool ownService;          // the service comes from the install's config or the environment, not from the build

        /// <summary>OPENSMASH_SUPABASE_URL / _KEY, else config/account_service.json of the install, else the one built in</summary>
        public static AccountService Load(string root)
        {
            var s = new AccountService();
            try
            {
                using var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("OpenSmash.Core.account_service.json");
                if (st != null) s.Read(new StreamReader(st).ReadToEnd());
            }
            catch { }
            try
            {
                string f = root == null ? null : Path.Combine(root, "config", "account_service.json");
                if (f != null && File.Exists(f)) s.Read(File.ReadAllText(f), true);
            }
            catch { }
            string envUrl = Environment.GetEnvironmentVariable("OPENSMASH_SUPABASE_URL");
            if (!string.IsNullOrEmpty(envUrl)) { s.Url = envUrl; s.ownService = true; s.SignInPage = s.AccountPage = null; }
            s.Key = Environment.GetEnvironmentVariable("OPENSMASH_SUPABASE_KEY") ?? s.Key;
            s.SignInPage = Environment.GetEnvironmentVariable("OPENSMASH_SIGNIN_PAGE") ?? s.SignInPage;
            s.Url = s.Url?.TrimEnd('/');
            // the accounts site goes with the built-in service; a service of one's own (a test server) has no page
            // unless it names one
            s.SignInPage = Page(s.SignInPage, s.ownService ? null : DefaultSignInPage);
            s.AccountPage = Page(s.AccountPage, s.ownService ? null : DefaultAccountPage);
            return s;
        }

        /// <summary>a page as configured: "direct" = none; a real one must be https (or this PC, for tests), because the
        /// sign-in page is trusted with the player's sign-in; anything else counts as not given</summary>
        internal static string Page(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            value = value.Trim();
            if (string.Equals(value, Direct, StringComparison.OrdinalIgnoreCase)) return null;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Fragment.Length > 0) return fallback;
            bool local = u.Scheme == Uri.UriSchemeHttp && (u.Host == "127.0.0.1" || u.Host == "localhost");
            return u.Scheme == Uri.UriSchemeHttps || local ? value : fallback;
        }

        void Read(string json, bool install = false)
        {
            using var d = JsonDocument.Parse(json);
            string Get(string n) => d.RootElement.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.GetString().Length > 0 ? v.GetString() : null;
            // (the install's file naming a service: its pages are the ones it names, not the built-in service's)
            if (install && Get("url") != null) { ownService = true; SignInPage = AccountPage = null; }
            Url = Get("url") ?? Url; Key = Get("publishable_key") ?? Key;
            SignInPage = Get("sign_in_page") ?? SignInPage; AccountPage = Get("account_page") ?? AccountPage;
        }
    }

    public sealed class Account
    {
        public readonly AccountService Service;
        readonly string sessionFile;
        // (a page that redirects to itself was followed 50 times for every question)
        readonly HttpClient http = new HttpClient(new HttpClientHandler { MaxAutomaticRedirections = 8 }) { Timeout = TimeSpan.FromSeconds(20) };
        string access, refresh;
        DateTime accessUntil;
        public Profile Me { get; private set; }
        /// <summary>signed in: a session AND its profile read (between the two, Me has an id but no username yet)</summary>
        public bool SignedIn => Me != null && !string.IsNullOrEmpty(Me.Username);
        /// <summary>a session of an earlier start is kept on this PC (it may turn out to have been revoked)</summary>
        public bool HasSession => File.Exists(sessionFile);
        /// <summary>the accounts server took the session back while this program had it (signed out everywhere, the account deleted):
        /// it is not asked again, and what shows the account can say so</summary>
        public bool Ended => endedWith != null;
        string endedWith;           // (the refresh token it refused)
        int signedOut;              // (how often this program signed out: an answer that was on its way then is nobody's)
        /// <summary>the last question to the accounts server failed for this PC's date (PcDate.cs)</summary>
        public bool DateWrong { get; private set; }
        /// <summary>how the message of an AccountException begins when no answer came from the accounts server</summary>
        public const string Unreachable = "Cannot reach the accounts server: ";
        /// <summary>opens a URL in the player's browser (the launcher's own way; tests catch it)</summary>
        public Action<string> OpenBrowser = url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });

        public Account(string root, AccountService service = null)
        {
            Service = service ?? AccountService.Load(root);
            string dir = Path.Combine(root ?? Path.GetDirectoryName(Updater.ExePath), "config");
            sessionFile = Path.Combine(dir, "session.dat");
            // (#507) some hosts in front of the accounts server refuse requests without a User-Agent
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenSmash-Launcher/" + Updater.Current);
        }

        /// <summary>the last session of this PC: refreshed and its profile read. false (no exception) when there is none or
        /// it was revoked; error has the text when the server could not be reached.</summary>
        public async Task<bool> ResumeAsync(Action<string> error = null)
        {
            string rt = LoadRefresh();
            if (rt == null || !Service.Configured) return false;
            try { await TokenAsync("refresh_token", new Dictionary<string, string> { ["refresh_token"] = rt }); }
            catch (AccountException e) when (Refused(e)) { SignOutLocal(); return false; }
            catch (Exception e) { error?.Invoke(e.Message); return false; }
            // (the session is good: a profile that cannot be read just now, whatever the reason, does not end it)
            try { await LoadProfileAsync(); return true; }
            catch (Exception e) { error?.Invoke(e.Message); return false; }
        }

        /// <summary>the session is over: only the accounts server itself says so, a sign-in page or a filter of the network that
        /// answers 401 does not, in JSON or not</summary>
        static bool Refused(AccountException e) => (e.Status == 400 || e.Status == 401) && EndsSession(e.Body);

        // (Supabase's accounts server names the reason in error_code, an older one says OAuth's invalid_grant: its public sources,
        // supabase/auth internal/tokens/service.go. The gateway in front of it, a proxy, or a request it did not understand end nothing)
        static bool EndsSession(string text)
        {
            if (!IsObject(text)) return false;
            using var d = JsonDocument.Parse(text);
            string Said(string name) => d.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetRawText().Trim('"') : "";   // (raw: letters cut in half throw)
            return Said("error") == "invalid_grant" || Said("error_code") is "refresh_token_not_found" or "refresh_token_already_used" or "session_not_found" or "session_expired" or "user_not_found" or "user_banned"
                || Said("error_code") != "" && Said("msg").StartsWith("Invalid Refresh Token", StringComparison.Ordinal);
        }

        /// <summary>the session was ended (signed out everywhere, or too old) while this program ran. On any thread</summary>
        public Action SessionEnded;

        static bool IsObject(string text)
        {
            try { using var d = JsonDocument.Parse(text ?? ""); return d.RootElement.ValueKind == JsonValueKind.Object; }
            catch (JsonException) { return false; }
        }

        /// <summary>sign-in in the browser (the accounts site: Discord or e-mail; without a sign-in page, Discord straight
        /// from Supabase); throws AccountException with a message for the player</summary>
        public async Task SignInWithBrowserAsync(CancellationToken cancel)
        {
            if (!Service.Configured) throw new AccountException("Online accounts are not set up in this build of OpenSmash.");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string state = RandomHex(24), verifier = RandomUrlSafe(48);
                string redirect = "http://127.0.0.1:" + port + "/callback/" + state;
                string url = Service.SignInPage != null
                    ? Service.SignInPage + (Service.SignInPage.Contains('?') ? "&" : "?") + "port=" + port + "&state=" + state + "&provider=discord"
                    : Service.Url + "/auth/v1/authorize?provider=discord&redirect_to=" + Uri.EscapeDataString(redirect) +
                      "&code_challenge=" + Challenge(verifier) + "&code_challenge_method=s256";
                OpenBrowser(url);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                // (a browser opens connections ahead that say nothing: they are read side by side, or the first one held up the
                // answer, and the window with it, and then ended the sign-in)
                var open = new List<Task<(TcpClient From, string Line)>>();
                var next = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
                try
                {
                    while (true)
                    {
                        if (await Task.WhenAny(open.Cast<Task>().Append(next)) == next)
                        {
                            try { open.Add(FirstLine(await next, timeout.Token)); }
                            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new AccountException("The sign-in in the browser took too long: try again."); }
                            next = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
                            continue;
                        }
                        var said = open.First(t => t.IsCompleted); open.Remove(said);
                        var (c, line) = await said;
                        using (c)
                        {
                            if (line == "") continue;
                            var cb = Callback.Parse(line, state);
                            bool ours = cb.Code != null || cb.RefreshToken != null;
                            string text = ours ? "Signed in: go back to the OpenSmash launcher. You can close this tab."
                                        : cb.Error != null ? "The sign-in did not work: " + cb.Error : "This is the OpenSmash launcher's sign-in: nothing to do here.";
                            try { Reply(c.GetStream(), text); } catch (Exception e) when (e is IOException || e is InvalidOperationException) { }   // (the tab was closed: what it brought counts)
                            if (cb.Error != null) throw new AccountException(Failed + cb.Error);
                            if (!ours) continue;          // (a stray request: favicon, another page)
                            string had = refresh;
                            async Task Rest()
                            {
                                if (cb.Code != null)
                                    await TokenAsync("pkce", new Dictionary<string, string> { ["auth_code"] = cb.Code, ["code_verifier"] = verifier });
                                else
                                    await TokenAsync("refresh_token", new Dictionary<string, string> { ["refresh_token"] = cb.RefreshToken });
                                await LoadProfileAsync();
                            }
                            var rest = Rest();
                            try { await rest.WaitAsync(cancel); }
                            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                            {   // (stopped while the server takes its time: at once, and its answer is nobody's)
                                if (refresh != had) SignOutLocal(); else signedOut++;
                                _ = rest.ContinueWith(d => _ = d.Exception, TaskScheduler.Default);
                                throw;
                            }
                            return;
                        }
                    }
                }
                finally { timeout.Cancel(); foreach (var t in open) _ = t.ContinueWith(d => d.Result.From.Dispose(), TaskScheduler.Default); _ = next.ContinueWith(d => { if (d.IsCompletedSuccessfully) d.Result.Dispose(); else _ = d.Exception; }, TaskScheduler.Default); }
            }
            finally { listener.Stop(); }
        }

        /// <summary>how the message of an AccountException begins when the browser came back with an error in place of a sign-in</summary>
        public const string Failed = "The sign-in did not work: ";

        /// <summary>the first line a connection sends; "" when it ends, or nothing more is waited for, without one. Never throws</summary>
        static async Task<(TcpClient, string)> FirstLine(TcpClient c, CancellationToken cancel)
        {
            var line = new StringBuilder(); var buf = new byte[2048];
            try
            {
                var stream = c.GetStream(); int n;
                while (line.Length < 65536 && (n = await stream.ReadAsync(buf, cancel)) > 0)
                {
                    line.Append(Encoding.ASCII.GetString(buf, 0, n));
                    string so = line.ToString(); int end = so.IndexOf('\n');
                    if (end >= 0) return (c, so.Substring(0, end).TrimEnd('\r'));
                }
            }
            catch (Exception e) when (e is IOException || e is OperationCanceledException || e is SocketException || e is ObjectDisposedException || e is InvalidOperationException) { }
            return (c, "");
        }

        /// <summary>what came back to the loopback address: "GET /callback/&lt;state&gt;?code=.. HTTP/1.1" (Supabase's PKCE) or
        /// "GET /callback?state=..&amp;refresh_token=.." (a sign-in page); anything else is not ours</summary>
        public sealed class Callback
        {
            public string Code, RefreshToken, Error;
            public static Callback Parse(string requestLine, string state)
            {
                var r = new Callback();
                var parts = requestLine.Split(' ');
                if (parts.Length < 2 || parts[0] != "GET") return r;
                string target = parts[1], path = target, query = "";
                int q = target.IndexOf('?');
                if (q >= 0) { path = target.Substring(0, q); query = target.Substring(q + 1); }
                var args = new Dictionary<string, string>();
                foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int e = kv.IndexOf('=');
                    if (e > 0) args[Uri.UnescapeDataString(kv.Substring(0, e).Replace('+', ' '))] = Uri.UnescapeDataString(kv.Substring(e + 1).Replace('+', ' '));
                }
                bool pathState = path == "/callback/" + state, queryState = path == "/callback" && args.TryGetValue("state", out var s) && s == state;
                if (!pathState && !queryState) return r;
                if (args.TryGetValue("error_description", out var err) || args.TryGetValue("error", out err)) { r.Error = err.Length > 200 ? err.Substring(0, 200) : err; return r; }
                if (pathState && args.TryGetValue("code", out var code) && code.Length > 0) r.Code = code;
                if (queryState && args.TryGetValue("refresh_token", out var rt) && rt.Length > 0) r.RefreshToken = rt;
                return r;
            }
        }

        static void Reply(Stream s, string text)
        {
            string html = "<!doctype html><meta charset=utf-8><title>OpenSmash</title><body style=\"background:#10131a;color:#eef1f6;" +
                          "font:18px system-ui;display:grid;place-items:center;height:90vh\"><p>" + WebUtility.HtmlEncode(text) + "</p>";
            byte[] body = Encoding.UTF8.GetBytes(html);
            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n" +
                                                  "Connection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
            s.Write(head, 0, head.Length);
            s.Write(body, 0, body.Length);
        }

        /// <summary>this PC's session ended, here and at the accounts server; other PCs, the website and SSBU Arena stay signed in</summary>
        public async Task SignOutAsync()
        {
            // (this PC first: without a connection the request takes up to 20 s to fail, and the player stayed signed in for it)
            string was = access;
            SignOutLocal();
            // (Supabase's default scope is "global": every session of the account)
            if (was != null) try { await RequestAsync("POST", "/auth/v1/logout?scope=local", "{}", was); } catch { }
        }

        void SignOutLocal()
        {
            signedOut++; endedWith = null;
            access = refresh = null; Me = null; ticketKept = null;
            try { File.Delete(sessionFile); } catch { }
        }

        /// <summary>a fresh lobby ticket for the game (SSBU_ONLINE_TICKET_FILE). The launcher asked for one several times within
        /// a minute (at start for the standing pass and again for the GSP and mastery, then again at Play): a ticket this
        /// program got less than TicketReuse ago, for this account, still in the first half of its life, is given again
        /// instead of asking (OPENSMASH_TICKET_REUSE_S, default 600; 0 = a new one every time, as before). The game's
        /// renewal at half its life (OnlinePass.KeepFresh) always gets a new one: a ticket past half its life is never reused.</summary>
        public async Task<string> LobbyTicketAsync()
        {
            string again = ticketKept;
            if (again != null && Reusable(again, Me?.Id, ticketKeptAt, DateTime.UtcNow, TicketReuse)) return again;
            int mine = signedOut;
            await EnsureAccessAsync();
            string answer = await RequestAsync("POST", "/rest/v1/rpc/lobby_ticket", "{}", access), t = null;
            try { t = JsonSerializer.Deserialize<string>(answer); } catch (JsonException) { }
            if (OnlinePass.Expiry(t) == 0) throw new AccountException("The accounts server answered with something that is no ticket");
            if (mine != signedOut) throw new AccountException("Not signed in.");   // (signed out while it was on its way)
            ticketKept = t; ticketKeptAt = DateTime.UtcNow;
            return t;
        }

        string ticketKept;          // the last ticket the service gave this program, and when (this PC's clock)
        DateTime ticketKeptAt;

        public const string TicketReuseVariable = "OPENSMASH_TICKET_REUSE_S";

        /// <summary>how long a ticket may be given again (OPENSMASH_TICKET_REUSE_S, 0..3600; none or not a number: 10 minutes;
        /// 0: never, a new one each time as before)</summary>
        public static TimeSpan ParseTicketReuse(string value)
        {
            if (!int.TryParse((value ?? "").Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int s) || s < 0)
                s = 600;
            return TimeSpan.FromSeconds(Math.Min(s, 3600));
        }

        public static TimeSpan TicketReuse => ParseTicketReuse(Environment.GetEnvironmentVariable(TicketReuseVariable));

        /// <summary>whether a ticket got at gotUtc may be given again at nowUtc: reuse on, got less than reuse ago, this
        /// account's (its first field), and still in the first half of its life by its own issued and expiry times (a ticket
        /// that does not say when it was issued is never reused)</summary>
        public static bool Reusable(string ticket, string accountId, DateTime gotUtc, DateTime nowUtc, TimeSpan reuse)
        {
            if (reuse <= TimeSpan.Zero || string.IsNullOrEmpty(ticket) || string.IsNullOrEmpty(accountId)) return false;
            if (nowUtc < gotUtc || nowUtc - gotUtc >= reuse) return false;
            if (!ticket.StartsWith(accountId + "|", StringComparison.Ordinal)) return false;
            long exp = OnlinePass.Expiry(ticket), issued = OnlinePass.Issued(ticket);
            if (exp <= 0 || issued <= 0 || exp <= issued) return false;
            long now = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            return now - issued < (exp - issued) / 2;
        }

        /// <summary>a REST / RPC call with the player's own session (never a service key): the answer's text</summary>
        public async Task<string> RestAsync(string method, string path, string body) { await EnsureAccessAsync(); return await RequestAsync(method, path, body, access); }

        /// <summary>a public read with the publishable key only</summary>
        public Task<string> AnonAsync(string path) => RequestAsync("GET", path, null, Service.Key);

        /// <summary>a public RPC with the publishable key only (POST /rest/v1/rpc/&lt;name&gt;): the answer's text</summary>
        public Task<string> AnonRpcAsync(string name, string body) => RequestAsync("POST", "/rest/v1/rpc/" + name, body ?? "{}", Service.Key);

        public async Task<string> AccessTokenAsync() { await EnsureAccessAsync(); return access; }

        // (one renewal at a time: Play's ticket and the Profile page's boards ask side by side, and a refresh token used
        // twice can end the session)
        readonly SemaphoreSlim renewing = new(1, 1);

        async Task EnsureAccessAsync()
        {
            if (access != null && SteadyClock.UtcNow < accessUntil) return;
            await renewing.WaitAsync();
            try
            {
                if (access != null && SteadyClock.UtcNow < accessUntil) return;   // (renewed while this one waited)
                // (another program of this user may have renewed the session since: the launcher's --online-pass, which
                // Play SSBU and the web launcher start. Supabase rotates refresh tokens and can end a session whose old
                // token is used again, so a token in the file that this program did not write is the newer one)
                string onDisk = LoadRefresh(false);
                if (onDisk != null && onDisk != sessionSeen) { refresh = onDisk; sessionSeen = onDisk; }
                if (refresh == null || refresh == endedWith) throw new AccountException("Not signed in.");
                string used = refresh; int mine = signedOut;
                try { await TokenAsync("refresh_token", new Dictionary<string, string> { ["refresh_token"] = used }); }
                catch (AccountException e) when (Refused(e))
                {   // (unless another program renewed it in this moment: its token is in the file for the next time)
                    string now = LoadRefresh(false);
                    if (mine == signedOut && (now == null || now == used)) { endedWith = used; SessionEnded?.Invoke(); }
                    throw;
                }
            }
            finally { renewing.Release(); }
        }

        async Task TokenAsync(string grant, Dictionary<string, string> body)
        {
            int mine = signedOut;
            string text = await RequestAsync("POST", "/auth/v1/token?grant_type=" + grant, JsonSerializer.Serialize(body), null);
            // (all of it is read before any of it counts: half an answer left a session without its token, "Not signed in" until the next start)
            string newAccess, newRefresh, id, email, discord = null; double seconds;
            try
            {
                using var d = JsonDocument.Parse(text);
                var r = d.RootElement;
                newAccess = r.GetProperty("access_token").GetString();
                newRefresh = r.GetProperty("refresh_token").GetString();
                seconds = r.TryGetProperty("expires_in", out var ex) && ex.ValueKind == JsonValueKind.Number && ex.TryGetDouble(out double given) ? Math.Clamp(given, 0, 30 * 86400) : 3600;
                var user = r.GetProperty("user");
                id = user.GetProperty("id").GetString();
                email = user.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : "";
                if (user.TryGetProperty("identities", out var ids) && ids.ValueKind == JsonValueKind.Array)
                    foreach (var i in ids.EnumerateArray())
                        if (i.ValueKind == JsonValueKind.Object && i.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == "discord" && i.TryGetProperty("id", out var did))
                            discord = did.ValueKind == JsonValueKind.String ? did.GetString() : did.ToString();
            }
            catch (Exception e) when (NoAnswer(e)) { throw new AccountException(Unreachable + "its answer is no session (" + e.Message + ")"); }
            if (string.IsNullOrEmpty(newAccess) || string.IsNullOrEmpty(newRefresh) || string.IsNullOrEmpty(id)) throw new AccountException(Unreachable + "its answer is no session");
            if (mine != signedOut) throw new AccountException("Not signed in.");   // (signed out while it was on its way: it brought the session back)
            access = newAccess; refresh = newRefresh; endedWith = null;
            accessUntil = SteadyClock.UtcNow.AddSeconds(seconds - 60);
            // (a refresh keeps the profile already read: SSBU Arena 0.2.29, an empty name went to the game)
            if (Me != null && Me.Id == id) { Me.Email = email; Me.DiscordId = discord ?? Me.DiscordId; }
            else Me = new Profile { Id = id, Email = email, DiscordId = discord };
            SaveRefresh(refresh);
        }

        /// <summary>what reading an answer throws that is not JSON, or JSON of another shape</summary>
        static bool NoAnswer(Exception e) => e is JsonException || e is InvalidOperationException || e is KeyNotFoundException || e is FormatException;

        /// <summary>signed in always means a username: a session without a readable profile is no session</summary>
        async Task LoadProfileAsync()
        {
            try
            {
                using var d = JsonDocument.Parse(await RequestAsync("GET", "/rest/v1/profiles?select=username,tag&id=eq." + Uri.EscapeDataString(Me.Id), null, access));
                if (d.RootElement.GetArrayLength() == 0) throw new AccountException("This account has no profile yet: open the account page once.");
                var row = d.RootElement[0];
                string name = row.TryGetProperty("username", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) throw new AccountException("This account has no username yet: choose one on the account page.");
                string tag = NameCode.From(row);
                if (Me is not { } me) throw new AccountException("Not signed in.");   // (signed out meanwhile)
                (me.Username, me.Tag) = (name, tag);
            }
            catch (Exception e) when (NoAnswer(e)) { Me = null; throw new AccountException(Unreachable + "its answer is no profile (" + e.Message + ")"); }
            catch { Me = null; throw; }
        }

        async Task<string> RequestAsync(string method, string path, string body, string bearer)
        {
            using var rq = new HttpRequestMessage(new HttpMethod(method), Service.Url + path);
            rq.Headers.Add("apikey", Service.Key);
            if (bearer != null) rq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
            rq.Headers.Accept.ParseAdd("application/json");
            if (body != null) rq.Content = new StringContent(body, Encoding.UTF8, "application/json");
            HttpResponseMessage rs;
            try { rs = await http.SendAsync(rq); }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException)
            {   // (#507) the inner exception names the real cause (DNS, TLS, refused)
                DateWrong = PcDate.Wrong(e);
                throw new AccountException(Unreachable + e.Message + (e.InnerException != null ? " (" + e.InnerException.Message + ")" : ""));
            }
            DateWrong = false;
            PcDate.Answered(rs.Headers.Date, DateTimeOffset.UtcNow);
            using (rs)
            {
                string text = await rs.Content.ReadAsStringAsync();
                if (!rs.IsSuccessStatusCode) throw new AccountException("The accounts server answered " + (int)rs.StatusCode, (int)rs.StatusCode, text);
                // (a network with a sign-in page of its own answers everything with that page: read as JSON it threw where nobody expects it)
                if (rs.Content.Headers.ContentType?.MediaType == "text/html") throw new AccountException(Unreachable + "this network answered with a web page");
                return text;
            }
        }

        internal static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
        internal static string RandomUrlSafe(int bytes) => B64Url(RandomNumberGenerator.GetBytes(bytes));
        static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        /// <summary>PKCE S256 (RFC 7636)</summary>
        public static string Challenge(string verifier) => B64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        // ---- the session, for this user only -------------------------------------------------------------------------
        static readonly byte[] Entropy = Encoding.ASCII.GetBytes("opensmash session");

        string sessionSeen;   // the refresh token this program last wrote to the session file or read from it

        void SaveRefresh(string token)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sessionFile));
                byte[] data = Encoding.UTF8.GetBytes(token);
                // (beside it first, then in its place: another program that read it meanwhile, or a PC that lost its power, found half
                // a token, and the server ends a session for that)
                string tmp = sessionFile + ".tmp";
                if (OperatingSystem.IsWindows())
                    File.WriteAllBytes(tmp, ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));
                else
                {
                    using (File.Create(tmp)) { }
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    File.WriteAllBytes(tmp, data);
                }
                File.Move(tmp, sessionFile, true);
                sessionSeen = token;
            }
            catch { }
        }

        string LoadRefresh(bool seen = true)
        {
            try
            {
                if (!File.Exists(sessionFile)) return null;
                byte[] b = File.ReadAllBytes(sessionFile);
                if (OperatingSystem.IsWindows()) b = ProtectedData.Unprotect(b, Entropy, DataProtectionScope.CurrentUser);
                string t = Encoding.UTF8.GetString(b).Trim();
                if (t.Length == 0) return null;
                if (seen) sessionSeen = t;
                return t;
            }
            catch { return null; }
        }
    }
}
