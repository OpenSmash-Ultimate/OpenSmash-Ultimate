// SPDX-License-Identifier: GPL-3.0-or-later
// The friends server's client (OpenSmash.Core FriendsClient.cs, docs/FRIENDS.md) with made-up answers and a clock of its
// own: where the ticket may go, the answers read, when it asks again, refusals, signing out. The server's rules are
// tests/test_fake_friends.py's.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

static class FriendsChecks
{
    const string Answer = "{\"rev\": \"18\", \"next\": 40, \"me\": \"Player#0001\", \"friends\": [" +
        "{\"id\": \"z\", \"name\": \"Zoe#0005\", \"state\": \"offline\"}, {\"id\": \"n\", \"name\": \"New#0006\", \"state\": \"on the moon\"}," +
        "{\"id\": \"b\", \"name\": \"bo#0003\", \"state\": \"busy\", \"region\": \"eu\"}, {\"id\": \"a\", \"name\": \"Ann#0002\", \"state\": \"arena\"}," +
        "{\"name\": \"no id\"}, {\"id\": \"0123456789012345678901234567890123456789\", \"name\": \"40 characters\"}, 7]," +
        "\"requests\": [{\"id\": \"c\", \"name\": \"Cy\\n#0004\"}], \"sent\": [], \"note\": \"Ann is now your friend\", \"note_id\": 5}";

    /// <summary>the server: each request kept, the answer whatever the test set</summary>
    sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Url, string Ticket, string Body)> Asked = new List<(string, string, string)>();
        public HttpStatusCode Code = HttpStatusCode.OK;
        public string Body = Answer;
        public bool Down;
        public Action Before = () => { };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken cancel)
        {
            Asked.Add((r.RequestUri.ToString(), string.Join(",", r.Headers.GetValues(LobbyBoard.TicketHeader)), await r.Content.ReadAsStringAsync(cancel)));
            Before();
            if (Down) throw new HttpRequestException("no answer");
            return new HttpResponseMessage(Code) { Content = new StringContent(Body) };
        }
    }

    public static async Task Run(Action<bool, string> check)
    {
        // where the ticket may go
        check(FriendsClient.ParseUrl(" https://friends.example/ ") == "https://friends.example" && FriendsClient.ParseUrl("https://friends.example:8443") == "https://friends.example:8443", "friends: an https address");
        check(FriendsClient.ParseUrl("http://127.0.0.1:54322") == "http://127.0.0.1:54322" && FriendsClient.ParseUrl("http://localhost:1") != null, "friends: http to this PC");
        foreach (var bad in new[] { null, "", "friends.example", "http://friends.example", "http://127.0.0.1.friends.example", "http://127.0.0.2", "ftp://127.0.0.1", "https://a@friends.example", "https://friends.example/x", "https://friends.example/?x" })
            check(FriendsClient.ParseUrl(bad) == null, "friends: address refused: " + bad);
        check(FriendsClient.For(null, null) == null, "friends: off without an account");
        check(FriendsClient.FullName(" Ann#0002 ") && FriendsClient.FullName("A#b#0002"), "friends: a full name");
        foreach (var bad in new[] { null, "", "Ann", "#0002", "Ann#002", "Ann#00002", "Ann#abcd", new string('a', 33) + "#0002" })
            check(!FriendsClient.FullName(bad), "friends: not a full name: " + bad);

        // the answers
        var list = FriendsList.Parse(Answer);
        check(string.Join(" ", list.Friends.Select(f => f.Id)) == "a b n z" && list.Friends[1].State == "busy" && list.Friends[1].Region == "eu", "friends: online first, then by name; rows without a usable id dropped");
        check(!list.Friends[2].Online && list.Friends[2].State == "offline", "friends: an unknown state is offline");
        check(list.Requests.Single().Name == "Cy #0004" && list.Blocked.Count == 0 && list.Me == "Player#0001" && list.NoteId == 5 && list.Next == 40, "friends: the rest of the list, names on one line");
        var same = FriendsList.Parse("{\"rev\": \"18\", \"same\": true}");
        check(same.Same && same.Next == 30, "friends: nothing changed, 30 s when next is left out");
        check(FriendsList.Parse("{\"rev\": \"1\", \"same\": true, \"next\": 0}").Next == 2 && FriendsList.Parse("{\"rev\": \"1\", \"same\": true, \"next\": 1e9}").Next == 300, "friends: next kept to 2..300");
        foreach (var bad in new[] { "", "[]", "<html>", "{}", "{\"rev\": \"1\"}", "{\"rev\": 1, \"friends\": []}", "{\"rev\": \"\\ud800\", \"friends\": []}" })
            check(FriendsList.Parse(bad) == null, "friends: not an answer: " + bad);

        // when it asks
        var server = new Server();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string me = null, ticket = "t1";
        var c = new FriendsClient("https://friends.example", () => me, () => Task.FromResult(ticket), server) { Clock = () => now, Random = () => 1, Region = () => "eu" };
        check(!await c.TickAsync() && !await c.ActAsync("add", "Ann#0002") && server.Asked.Count == 0 && c.Status == FriendsStatus.SignedOut, "friends: signed out, nothing is sent");
        me = "u1";
        check(c.Status == FriendsStatus.Connecting && await c.TickAsync() && c.Status == FriendsStatus.Ready && c.List.Friends.Count == 4, "friends: signed in, asked at once");
        check(server.Asked[0] == ("https://friends.example/friends/sync", "t1", "{\"state\":\"launcher\",\"region\":\"eu\",\"rev\":\"\"}"), "friends: the sync's address, ticket and body");
        check(c.Line == "", "friends: the first list's note was shown before");
        now = now.AddSeconds(39);
        check(!await c.TickAsync(), "friends: not before the server's next");
        now = now.AddSeconds(1);
        server.Body = "{\"rev\": \"18\", \"same\": true, \"next\": 10}";
        check(await c.TickAsync() && server.Asked[1].Body.Contains("\"rev\":\"18\"") && c.List.Friends.Count == 4 && c.List.Me == "Player#0001", "friends: the same rev keeps the list");
        c.Opened();
        check(!await c.TickAsync(), "friends: page opened, but asked less than 2 s ago");
        now = now.AddSeconds(2);
        check(await c.TickAsync() && !await c.TickAsync(), "friends: page opened, asked at once, one time");
        server.Body = Answer.Replace("\"note_id\": 5", "\"note_id\": 6").Replace("\"18\"", "\"19\"");
        now = now.AddSeconds(10);
        check(await c.TickAsync() && c.Line == "Ann is now your friend" && !c.LineBad && c.List.Rev == "19", "friends: a new note is shown");
        c.ClearLine();
        now = now.AddSeconds(40);
        check(await c.TickAsync() && c.Line == "", "friends: once");

        // actions and refusals
        server.Body = Answer.Replace("\"note_id\": 5", "\"note_id\": 7").Replace("Ann is now", "Bo is now");
        var due = c.NextAt;
        now = now.AddSeconds(5);
        check(await c.ActAsync("add", " Bo#0003 ") && server.Asked[^1].Url.EndsWith("/friends/add") && server.Asked[^1].Body == "{\"to\":\"Bo#0003\"}" && c.Line == "Bo is now your friend", "friends: an action, its body and its note");
        check(c.NextAt == due, "friends: an action does not put the next sync off");
        server.Code = HttpStatusCode.Conflict; server.Body = "{\"error\": \"No player has that name\"}";
        check(!await c.ActAsync("add", "Cy#0004") && c.Line == "No player has that name" && c.LineBad && c.Status == FriendsStatus.Ready && c.List.Friends.Count == 4 && c.NextAt == due, "friends: refused, that request only");
        server.Body = "<html>";
        check(!await c.ActAsync("add", "Cy#0004") && c.Line != "" && c.LineBad, "friends: refused without a line: one of our own");

        // no answer: longer each time, at most 5 minutes, then as before
        server.Code = HttpStatusCode.OK; server.Body = "{\"rev\": \"20\", \"same\": true, \"next\": 30}";
        now = c.NextAt;
        check(await c.TickAsync(), "friends: asked again");
        var waits = new List<double>();
        async Task Fail() { now = c.NextAt; await c.TickAsync(); waits.Add((c.NextAt - now).TotalSeconds); }
        server.Code = HttpStatusCode.ServiceUnavailable; await Fail();
        check(c.Status == FriendsStatus.Unreachable && c.List.Friends.Count == 4, "friends: 503, the last list stays");
        server.Code = HttpStatusCode.TooManyRequests; await Fail();
        server.Down = true; await Fail(); server.Down = false;
        server.Code = HttpStatusCode.Redirect; await Fail();
        server.Code = HttpStatusCode.NotFound; await Fail();
        server.Code = HttpStatusCode.OK; server.Body = "<html>"; await Fail();
        server.Body = "\"" + new string('x', FriendsClient.MaxAnswer) + "\""; await Fail();
        ticket = null; int before = server.Asked.Count; await Fail(); ticket = "t2";
        check(server.Asked.Count == before, "friends: no ticket, nothing is sent");
        check(waits.SequenceEqual(new double[] { 60, 120, 240, 300, 300, 300, 300, 300 }), "friends: 503, 429, no answer, a redirect, 404, a web page, too long and no ticket: doubling to 5 minutes (" + string.Join(" ", waits) + ")");
        c.Random = () => 0; await Fail();
        check(waits[^1] == 225, "friends: a random part, so that not all come back at once");
        now = now.AddHours(-3);
        server.Body = Answer;
        check(await c.TickAsync() && c.Status == FriendsStatus.Ready && c.NextAt == now.AddSeconds(40), "friends: the clock set back, and an answer: the server's next again");

        // 401
        server.Code = HttpStatusCode.Unauthorized; server.Body = "{\"error\": \"Sign in again\"}"; now = c.NextAt;
        await c.TickAsync();
        check(c.Status == FriendsStatus.Refused && c.NextAt == now.AddSeconds(300) && server.Asked[^1].Ticket == "t2", "friends: 401, asked slowly");

        // signing out, also while an answer is on its way
        server.Code = HttpStatusCode.OK; server.Body = Answer; now = c.NextAt;
        server.Before = () => me = null;
        await c.TickAsync();
        check(c.Status == FriendsStatus.SignedOut && c.List.Friends.Count == 0 && c.List.Me == "", "friends: signed out, the list is gone");
        server.Before = () => { };
        me = "u2";
        check(c.List.Friends.Count == 0 && await c.TickAsync() && server.Asked[^1].Body.Contains("\"rev\":\"\""), "friends: another account starts anew");

        // the real connection: a redirect is not followed, so the ticket goes nowhere else
        int elsewhere = 0;
        var (other, otherUrl) = Program.Serve(path => { elsewhere++; return (200, null, Answer); });
        var (first, firstUrl) = Program.Serve(path => (307, otherUrl + path, ""));
        try
        {
            var real = new FriendsClient(firstUrl, () => "u1", () => Task.FromResult("t1"));
            check(await real.TickAsync() && real.Status == FriendsStatus.Unreachable && elsewhere == 0, "friends: a redirect is not followed");
        }
        finally { first.Stop(); other.Stop(); }
    }
}
