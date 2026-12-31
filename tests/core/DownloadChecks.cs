// The launcher's downloads against a local server (OpenSmash.Core Downloads.cs): one that stands still or is cut ends and is tried
// again, one that never comes ends with a sentence. Used by the launcher's tests too, for its own download.
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

static class DownloadChecks
{
    /// <summary>get: the bytes at an address, by the download that is tested</summary>
    public static async Task Run(string name, Func<string, CancellationToken, Task<byte[]>> get, Action<bool, string> check)
    {
        var body = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();
        int stall = Downloads.StallSeconds, pause = Downloads.PauseMs;
        Downloads.StallSeconds = 1; Downloads.PauseMs = 10;
        try
        {
            async Task<(byte[] Got, string Error, int Asked)> Try(params string[] ways)
            {
                var server = new TcpListener(IPAddress.Loopback, 0); server.Start();
                using var over = new CancellationTokenSource();
                int asked = 0;
                async Task Answer(TcpClient c, string way)
                {
                    try
                    {
                        using (c)
                        {
                            var s = c.GetStream();
                            await s.ReadAsync(new byte[8192], over.Token);
                            if (way == "404") { await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")); return; }
                            if (way != "mute")
                            {
                                await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n"));
                                await s.WriteAsync(body.AsMemory(0, way == "ok" ? body.Length : body.Length / 2));
                            }
                            if (way == "mute" || way == "stuck") await Task.Delay(30_000, over.Token);
                        }
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (true) { var c = await server.AcceptTcpClientAsync(over.Token); string way = ways[Math.Min(asked++, ways.Length - 1)]; _ = Answer(c, way); }
                    }
                    catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
                });
                try { return (await get("http://127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port + "/f", CancellationToken.None), "", asked); }
                catch (Exception e) { return (null, e.GetType().Name + ": " + e.Message, asked); }
                finally { over.Cancel(); server.Stop(); }
            }
            foreach (string way in new[] { "stuck", "mute", "cut" })
            {
                var r = await Try(way, "ok");
                check(r.Asked == 2 && r.Got != null && r.Got.AsSpan().SequenceEqual(body), name + ": " + way + ", then whole at the second try " + r.Error);
            }
            var never = await Try("stuck");
            check(never.Asked == Downloads.Tries && never.Error.StartsWith("IOException: Nothing came from the server for 1 seconds"), name + ": always stuck: ends after three tries with a sentence " + never.Error);
            var missing = await Try("404");
            check(missing.Asked == 1 && missing.Error.StartsWith("HttpRequestException"), name + ": not there: asked once " + missing.Error);
        }
        finally { Downloads.StallSeconds = stall; Downloads.PauseMs = pause; }
    }
}
