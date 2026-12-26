using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace OpenSmash;

/// <summary>Whether it is this computer that has no connection, or only the service asked that does not answer.</summary>
static class Internet
{
    // (a name that every launcher needs, looked up beside the service's own: with neither found there is no connection)
    const string Known = "github.com";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    /// <summary>no way out of this computer, or a name that cannot be looked up</summary>
    internal static bool NoWay(Exception? e)
    {
        for (; e != null; e = e.InnerException)
            if (e is SocketException s) return s.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery or SocketError.NetworkDown or SocketError.NetworkUnreachable;
        return false;
    }

    /// <summary>an answer that did not come for want of a connection</summary>
    internal static async Task<bool> Missing(Exception? why)
    {
        if (!NoWay(why)) return false;
        try { return (await Dns.GetHostAddressesAsync(Known).WaitAsync(Patience)).Length == 0; }
        catch (Exception e) when (e is SocketException or TimeoutException or ArgumentException) { return true; }
    }

    /// <summary>no answer, a server's own trouble, or another page in its place (a network that wants a sign-in): worth asking again before long. (A refusal is not, such as GitHub's hourly limit.)</summary>
    internal static bool Passing(Exception e) => e is HttpRequestException { StatusCode: var code } ? code is null or >= HttpStatusCode.InternalServerError : e is OperationCanceledException or System.Text.Json.JsonException;
}
