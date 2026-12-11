using System.Net;
using System.Net.Sockets;

namespace AcmeDeck.Services;

public sealed record Port80Result(string Host, string Address, CheckLevel Level, string Message);

/// <summary>
/// Simulates the HTTP-01 check before anything is requested: serves a random
/// token under /.well-known/acme-challenge/ the way win-acme's SelfHosting
/// validation does (http.sys, shared with IIS) and fetches it through each
/// public address of a host name. A wrong answer means port 80 of that address
/// ends up somewhere else, such as another server, a NAS or a proxy.
/// The request leaves from this server, which limits what it proves: to an
/// address of this machine it never crosses a firewall, and to the router's public
/// address it may be answered by the router itself. Only a wrong answer from a
/// foreign address is certain; the staging test remains the final word.
/// </summary>
public static class Port80Probe
{
    public sealed record FetchResult(int? Status, string? Server, string? Body, string? Error);

    public static async Task<List<Port80Result>> CheckAsync(IEnumerable<(string Host, IReadOnlyList<string> Addresses)> targets, string? serverPublicIp)
    {
        var token = "acmedeck-" + Guid.NewGuid().ToString("N");
        var results = new List<Port80Result>();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://+:80/.well-known/acme-challenge/{token}/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            results.Add(new Port80Result("", "", CheckLevel.Info, "Port 80 test not possible on this server: " + ex.Message));
            return results;
        }
        var serving = ServeAsync(listener, token);
        try
        {
            var probes = targets
                .SelectMany(t => t.Addresses.Select(a => (t.Host, Address: a)))
                .Select(async p => Interpret(p.Host, p.Address, await FetchAsync(p.Host, p.Address, 80, token), token,
                    Classify(p.Address, serverPublicIp)));
            results.AddRange(await Task.WhenAll(probes));
        }
        finally
        {
            listener.Stop();
            await serving;
        }
        return results;
    }

    private static async Task ServeAsync(HttpListener listener, string token)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch
            {
                return;
            }
            var body = System.Text.Encoding.ASCII.GetBytes(token);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "text/plain";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
    }

    /// <summary>
    /// Requests the token from one specific address, with the host name in the
    /// Host header, exactly as Let's Encrypt does after resolving the name.
    /// </summary>
    public static async Task<FetchResult> FetchAsync(string host, string address, int port, string token)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return new FetchResult(null, null, null, "not an IP address");
        }
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(ip, port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            var portPart = port == 80 ? "" : ":" + port;
            using var response = await client.GetAsync($"http://{host}{portPart}/.well-known/acme-challenge/{token}/check");
            var body = await response.Content.ReadAsStringAsync();
            var server = response.Headers.Server.ToString();
            return new FetchResult((int)response.StatusCode, string.IsNullOrEmpty(server) ? null : server,
                body.Length > 200 ? body[..200] : body, null);
        }
        catch (Exception ex)
        {
            return new FetchResult(null, null, null, (ex.InnerException ?? ex).Message);
        }
    }

    public enum AddressKind
    {
        /// <summary>Bound to a network adapter of this server.</summary>
        Local,
        /// <summary>The address this server leaves the internet by, usually a router doing NAT.</summary>
        OwnPublic,
        Foreign
    }

    public static AddressKind Classify(string address, string? serverPublicIp) =>
        OnlineChecks.IsLocalAddress(address) ? AddressKind.Local
        : address == serverPublicIp ? AddressKind.OwnPublic
        : AddressKind.Foreign;

    public static Port80Result Interpret(string host, string address, FetchResult fetch, string token, AddressKind kind)
    {
        var target = $"{host} ({address})";
        if (fetch.Status == 200 && fetch.Body?.Trim() == token)
        {
            return kind switch
            {
                AddressKind.Local => new Port80Result(host, address, CheckLevel.Ok,
                    $"{target}: this address belongs to this server and port 80 answers. Whether the internet can reach it " +
                    "(firewall, country filter) only the staging test shows."),
                AddressKind.OwnPublic => new Port80Result(host, address, CheckLevel.Ok,
                    $"{target}: port 80 is forwarded to this server."),
                _ => new Port80Result(host, address, CheckLevel.Ok, $"{target}: port 80 reaches this server."),
            };
        }
        if (fetch.Status is { } status)
        {
            var who = fetch.Server != null ? $"{fetch.Server} answered with {status}" : $"Another web server answered with {status}";
            return kind == AddressKind.Foreign
                ? new Port80Result(host, address, CheckLevel.Error,
                    $"{target}: port 80 does not reach this server. {who} instead. Let's Encrypt will most likely get the same " +
                    "answer and validation will fail. Check where this name points and where port 80 of that address goes.")
                : new Port80Result(host, address, CheckLevel.Warning,
                    $"{target}: {who} instead of this server. Port 80 is probably forwarded to another device (NAS, proxy, " +
                    "other server), or the router answers requests from inside itself. Run the staging test to be sure.");
        }
        // Behind NAT many routers do not let a server reach its own public address
        // (no NAT loopback). That is common and says nothing about the internet side.
        if (kind == AddressKind.OwnPublic)
        {
            return new Port80Result(host, address, CheckLevel.Info,
                $"{target}: port 80 cannot be tested from this server, the router does not let it connect to its own public " +
                "address. This is common and no problem for Let's Encrypt. The staging test checks the internet side.");
        }
        var isV6 = IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
        return new Port80Result(host, address, isV6 ? CheckLevel.Info : CheckLevel.Warning,
            $"{target}: no answer on port 80 when testing from this server ({fetch.Error}). " +
            (isV6
                ? "This server may have no IPv6 connectivity. "
                : "Port 80 of that address is blocked or closed, at least from here. ") +
            "Run the staging test to be sure.");
    }
}
