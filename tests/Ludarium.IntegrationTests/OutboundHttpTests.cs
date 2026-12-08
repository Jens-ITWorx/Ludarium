using System.Net;
using System.Net.Sockets;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;

namespace Ludarium.IntegrationTests;

/// <summary>
/// Server-side fetches of provider-selected URLs must never reach the host, its network or cloud
/// metadata endpoints. Every test runs offline: fake handlers, fake resolvers and a local listener.
/// </summary>
public sealed class OutboundHttpTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.8.9.10")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.77.42")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("::127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:a9fe:a9fe::1")]
    public void NonPublicAddressesAreRefused(string address) =>
        Assert.False(OutboundHttp.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("93.184.215.14")]
    [InlineData("172.32.0.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:1.1.1.1")]
    public void PublicAddressesAreAllowed(string address) =>
        Assert.True(OutboundHttp.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public async Task AHostResolvingToAnyNonPublicAddressIsRefusedBeforeConnecting()
    {
        var resolved = 0;
        Task<IPAddress[]> Resolve(string host, CancellationToken token)
        {
            resolved++;
            return Task.FromResult(new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("192.168.77.42") });
        }

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await OutboundHttp.ConnectPublicAsync(new DnsEndPoint("rebind.example", 443), Resolve, CancellationToken.None));
        Assert.Equal(1, resolved);
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await OutboundHttp.ConnectPublicAsync(new DnsEndPoint("169.254.169.254", 80),
                (_, _) => throw new InvalidOperationException("An IP literal is never resolved."), CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await OutboundHttp.ConnectPublicAsync(new DnsEndPoint("nothing.example", 443),
                (_, _) => Task.FromResult(Array.Empty<IPAddress>()), CancellationToken.None));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task TheGuardedClientNeverConnectsToALoopbackListener(string host)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = OutboundHttp.CreateClient(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://{host}:{port}/latest/meta-data/"));
        Assert.False(listener.Pending());
    }

    [Fact]
    public void TheGuardedHandlerDoesNotRedirectOrUseAProxy()
    {
        using var handler = OutboundHttp.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task RedirectsAreFollowedOnlyToAllowedHostsAndOnlyAFewTimes()
    {
        static bool Allowed(Uri uri) => OutboundHttp.IsHttpsHost(uri, ["thumbnails.libretro.com", ".nintendo-europe.com"]);

        var internalRedirect = new FakeHandler(request => Redirect("http://169.254.169.254/latest/meta-data/"));
        using (var client = new HttpClient(internalRedirect))
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                OutboundHttp.SendAsync(client, new Uri("https://thumbnails.libretro.com/a.png"), Allowed, CancellationToken.None));
        Assert.Equal(["https://thumbnails.libretro.com/a.png"], internalRedirect.Requested);

        var allowedRedirect = new FakeHandler(request => request.RequestUri!.Host == "thumbnails.libretro.com"
            ? Redirect("https://fs-prod-cdn.nintendo-europe.com/b.png")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        using (var client = new HttpClient(allowedRedirect))
        using (var response = await OutboundHttp.SendAsync(client, new Uri("https://thumbnails.libretro.com/a.png"), Allowed, CancellationToken.None))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(["https://thumbnails.libretro.com/a.png", "https://fs-prod-cdn.nintendo-europe.com/b.png"], allowedRedirect.Requested);
        }

        var loop = new FakeHandler(request => Redirect("/again"));
        using (var client = new HttpClient(loop))
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                OutboundHttp.SendAsync(client, new Uri("https://thumbnails.libretro.com/a.png"), Allowed, CancellationToken.None));
        Assert.Equal(OutboundHttp.MaximumRedirects + 1, loop.Requested.Count);

        var never = new FakeHandler(_ => throw new InvalidOperationException("A refused URL must not be requested."));
        using (var client = new HttpClient(never))
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                OutboundHttp.SendAsync(client, new Uri("https://127.0.0.1/"), Allowed, CancellationToken.None));
    }

    [Theory]
    [InlineData("https://thumbnails.libretro.com/Nintendo/Named_Boxarts/a.png", true)]
    [InlineData("https://fs-prod-cdn.nintendo-europe.com/media/images/cover.jpg", true)]
    [InlineData("//fs-prod-cdn.nintendo-europe.com/media/images/cover.jpg", true)]
    [InlineData("https://gamesdb-images.launchbox.gg/box.png", true)]
    [InlineData("http://thumbnails.libretro.com/a.png", false)]
    [InlineData("https://169.254.169.254/latest/meta-data/", false)]
    [InlineData("https://localhost/a.png", false)]
    [InlineData("https://nintendo-europe.com.attacker.example/a.png", false)]
    [InlineData("https://attacker.example/fs-prod-cdn.nintendo-europe.com/a.png", false)]
    [InlineData("https://user@thumbnails.libretro.com/a.png", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("", false)]
    public void ArtworkIsOnlyFetchedFromAllowlistedHttpsHosts(string url, bool allowed) =>
        Assert.Equal(allowed, GameArtworkEnricher.AllowedArtworkUri(url) is not null);

    [Fact]
    public async Task AProviderSuppliedImageUrlOffTheAllowlistIsNeverRequested()
    {
        var handler = new FakeHandler(_ => throw new InvalidOperationException("A refused URL must not be requested."));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<ArtworkValidationException>(() =>
            GameArtworkEnricher.DownloadAsync(client, "https://169.254.169.254/latest/meta-data/iam", CancellationToken.None));
        await Assert.ThrowsAsync<ArtworkValidationException>(() =>
            GameArtworkEnricher.DownloadAsync(client, "http://192.168.77.42:8080/admin", CancellationToken.None));
        Assert.Empty(handler.Requested);

        var redirecting = new FakeHandler(_ => Redirect("http://127.0.0.1:5432/"));
        using var redirectClient = new HttpClient(redirecting);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            GameArtworkEnricher.DownloadAsync(redirectClient, "https://thumbnails.libretro.com/a.png", CancellationToken.None));
        Assert.Single(redirecting.Requested);
    }

    [Theory]
    [InlineData("https://images.igdb.com/igdb/image/upload/t_cover_big/a.jpg", "IGDB", true)]
    [InlineData("https://cdn.mobygames.com/covers/a.jpg", "MobyGames", true)]
    [InlineData("https://169.254.169.254/latest/meta-data/", "IGDB", false)]
    [InlineData("https://user@images.igdb.com/a.jpg", "IGDB", false)]
    [InlineData("http://images.igdb.com/a.jpg", "IGDB", false)]
    [InlineData("https://images.igdb.com/a.jpg", "Unknown", false)]
    public void ProviderHubArtworkStaysOnTheProvidersOwnHosts(string url, string provider, bool allowed) =>
        Assert.Equal(allowed, GameProviderHub.AllowedArtworkUri(
            new ProviderArtworkCandidate(url, "box-front", provider, "1", Confidence.High), out _));

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }
}
