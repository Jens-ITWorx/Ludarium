using Ludarium.Api;
using Microsoft.AspNetCore.Http;

namespace Ludarium.E2E;

public sealed class ApiPollingAndCachingTests
{
    [Fact]
    public void AnIdleWorkerBacksOffGraduallyToFiveSecondsAndResetsWhenWorkArrives()
    {
        var backoff = new IdleBackoff();
        var delays = Enumerable.Range(0, 10).Select(_ => backoff.NextIdleDelay()).ToArray();

        Assert.Equal(TimeSpan.FromMilliseconds(500), delays[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(750), delays[1]);
        Assert.All(delays.Zip(delays.Skip(1)), pair => Assert.True(pair.Second >= pair.First));
        Assert.Equal(TimeSpan.FromSeconds(5), delays[^1]);
        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5)));

        backoff.Reset();
        Assert.Equal(TimeSpan.FromMilliseconds(500), backoff.NextIdleDelay());
    }

    [Fact]
    public async Task ConcurrentPollsWithinTheLifetimeShareOneComputation()
    {
        var time = new ManualTime();
        using var cache = new ShortLivedCache<string>(TimeSpan.FromSeconds(2), time);
        var computations = 0;
        var release = new TaskCompletionSource();
        async Task<string> Compute(CancellationToken _)
        {
            var value = $"summary {Interlocked.Increment(ref computations)}";
            await release.Task;
            return value;
        }

        var polls = Enumerable.Range(0, 8).Select(_ => cache.GetAsync(Compute, CancellationToken.None)).ToArray();
        release.SetResult();
        Assert.All(await Task.WhenAll(polls), value => Assert.Equal("summary 1", value));
        Assert.Equal(1, computations);

        time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal("summary 1", await cache.GetAsync(Compute, CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("summary 2", await cache.GetAsync(Compute, CancellationToken.None));
        Assert.Equal(2, computations);
    }

    [Fact]
    public async Task AFailedComputationIsNotCached()
    {
        using var cache = new ShortLivedCache<string>(TimeSpan.FromSeconds(2), new ManualTime());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cache.GetAsync(_ => throw new InvalidOperationException("database unavailable"), CancellationToken.None));
        Assert.Equal("recovered", await cache.GetAsync(_ => Task.FromResult("recovered"), CancellationToken.None));
    }

    [Theory]
    [InlineData("/assets/index-3f9c2a1b.js", "index-3f9c2a1b.js", StaticAssetCaching.Immutable)]
    [InlineData("/assets/index-77aa01ce.css", "index-77aa01ce.css", StaticAssetCaching.Immutable)]
    [InlineData("/", "index.html", StaticAssetCaching.Revalidate)]
    [InlineData("/index.html", "index.html", StaticAssetCaching.Revalidate)]
    [InlineData("/games/42", "index.html", StaticAssetCaching.Revalidate)]
    [InlineData("/assets/stale-route", "index.html", StaticAssetCaching.Revalidate)]
    [InlineData("/player.html", "player.html", null)]
    [InlineData("/emulatorjs/data/loader.js", "loader.js", null)]
    [InlineData("/playjs/Play.wasm", "Play.wasm", null)]
    [InlineData("/favicon.svg", "favicon.svg", null)]
    public void OnlyHashedBuildAssetsAreImmutableAndTheClientShellIsAlwaysRevalidated(string path, string file, string? expected)
    {
        Assert.Equal(expected, StaticAssetCaching.CacheControlFor(new PathString(path), file));
    }

    [Theory]
    [InlineData("/assets/index-3f9c2a1b.js", true)]
    [InlineData("/api/v1/system/status", false)]
    [InlineData("/api/v1/play-sessions/x/content", false)]
    [InlineData("/assetsfoo/x.js", false)]
    [InlineData("/index.html", false)]
    public void CompressionIsLimitedToTheHashedBuildAssets(string path, bool compressed)
    {
        Assert.Equal(compressed, StaticAssetCaching.IsHashedBuildAsset(new PathString(path)));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref timestamp);
        public void Advance(TimeSpan by) => Interlocked.Add(ref timestamp, by.Ticks);
    }
}
