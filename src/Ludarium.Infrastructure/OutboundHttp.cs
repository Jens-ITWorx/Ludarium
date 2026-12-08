using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

/// <summary>
/// Server-side HTTP for metadata, artwork and catalog fetches. Provider responses can name URLs the
/// server then fetches, so every client built here refuses to connect to loopback, private,
/// link-local, unique-local and other non-public addresses, never follows redirects on its own and
/// never routes through an ambient proxy (which would hide the real destination from the guard).
/// </summary>
public static class OutboundHttp
{
    /// <summary>Redirect hops <see cref="SendAsync"/> follows, each one re-validated.</summary>
    public const int MaximumRedirects = 3;

    /// <summary>A client whose connections are restricted to public addresses and which never auto-redirects.</summary>
    public static HttpClient CreateClient(TimeSpan timeout, bool decompress = false)
    {
        var client = new HttpClient(CreateHandler(decompress)) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(ReleaseIdentity.UserAgent);
        return client;
    }

    public static SocketsHttpHandler CreateHandler(bool decompress = false) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
        ConnectCallback = (context, cancellationToken) =>
            ConnectPublicAsync(context.DnsEndPoint, ResolveAsync, cancellationToken)
    };

    private static Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(host, cancellationToken);

    /// <summary>
    /// Resolves the host once, refuses every non-public address and connects to the address that was
    /// checked, so a DNS answer that changes between check and connect (rebinding) cannot slip through.
    /// </summary>
    internal static async ValueTask<Stream> ConnectPublicAsync(DnsEndPoint endpoint,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await resolve(endpoint.Host, cancellationToken);
        if (addresses.Length == 0)
            throw new HttpRequestException($"Outbound request refused: {endpoint.Host} did not resolve.");
        var allowed = addresses.Where(IsPublicAddress).ToArray();
        // Any non-public answer refuses the host outright rather than trying the remaining addresses.
        if (allowed.Length != addresses.Length)
            throw new HttpRequestException($"Outbound request refused: {endpoint.Host} resolves to a non-public address.");
        Exception? last = null;
        foreach (var address in allowed)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception exception) when (exception is SocketException or IOException)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException($"Outbound request to {endpoint.Host} could not connect.", last);
    }

    /// <summary>True only for globally routable unicast addresses.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 ||                                   // 0.0.0.0/8 "this network"
                b[0] == 10 ||                                       // 10.0.0.0/8 private
                b[0] == 127 ||                                      // 127.0.0.0/8 loopback
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||       // 100.64.0.0/10 carrier-grade NAT
                (b[0] == 169 && b[1] == 254) ||                     // 169.254.0.0/16 link-local, cloud metadata
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||        // 172.16.0.0/12 private
                (b[0] == 192 && b[1] == 0 && b[2] == 0) ||          // 192.0.0.0/24 IETF protocol assignments
                (b[0] == 192 && b[1] == 168) ||                     // 192.168.0.0/16 private
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||      // 198.18.0.0/15 benchmarking
                b[0] >= 224);                                       // multicast, reserved, broadcast
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Loopback.Equals(address) || IPAddress.IPv6Any.Equals(address) ||
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
                return false;
            var b = address.GetAddressBytes();
            // IPv4-compatible (::a.b.c.d), NAT64 (64:ff9b::/96), 6to4 (2002::/16) and Teredo (2001::/32)
            // embed IPv4 destinations the checks above cannot see; none is needed for public providers.
            if (b.Take(12).All(value => value == 0)) return false;
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false;
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false;
            return true;
        }
        return false;
    }

    /// <summary>
    /// GET <paramref name="uri"/> and follow at most <see cref="MaximumRedirects"/> redirects, checking
    /// the first URL and every redirect target with <paramref name="allowed"/>. A redirect to a URL
    /// that is not allowed fails the request instead of being fetched.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri uri, Func<Uri, bool> allowed,
        CancellationToken cancellationToken, Action<HttpRequestHeaders>? headers = null)
    {
        for (var hop = 0; ; hop++)
        {
            if (!allowed(uri))
                throw new HttpRequestException($"Outbound request refused: {uri.Host} is not an allowed source.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            headers?.Invoke(request.Headers);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!IsRedirect(response.StatusCode)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new HttpRequestException("Outbound request refused: redirect without a location.");
            if (hop >= MaximumRedirects) throw new HttpRequestException("Outbound request refused: too many redirects.");
            uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
        }
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>An https URL whose host is <paramref name="hosts"/>' exact entry or a subdomain of a <c>.</c>-prefixed entry.</summary>
    public static bool IsHttpsHost(Uri uri, IEnumerable<string> hosts) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) &&
        hosts.Any(host => host.StartsWith('.')
            ? uri.Host.EndsWith(host, StringComparison.OrdinalIgnoreCase) || uri.Host.Equals(host[1..], StringComparison.OrdinalIgnoreCase)
            : uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
}
