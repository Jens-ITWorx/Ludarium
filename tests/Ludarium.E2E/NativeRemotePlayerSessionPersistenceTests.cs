using Ludarium.Api;
using Ludarium.Application;

namespace Ludarium.E2E;

public sealed class NativeRemotePlayerSessionPersistenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(),
        $"ludarium-native-session-{Guid.NewGuid():N}");

    [Fact]
    public void SessionHashesPersistAcrossStoreRestartWithoutPersistingPlaintextToken()
    {
        var now = new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(now);
        var firstStore = new NativeRemotePlayerSessionStore(NativeRemotePlayerRegistry.Switch, time, root);
        var ticket = firstStore.Create(Guid.NewGuid(), "https://player.example/switch-player/", null, "switch");

        var statePath = Path.Combine(root, "switch.json");
        Assert.True(firstStore.PersistenceEnabled);
        Assert.True(File.Exists(statePath));
        Assert.DoesNotContain(ticket.Token, File.ReadAllText(statePath), StringComparison.Ordinal);

        var restartedStore = new NativeRemotePlayerSessionStore(NativeRemotePlayerRegistry.Switch, time, root);
        Assert.True(restartedStore.Authorizes(ticket.Token));
        Assert.Equal(ticket.Session.Id, restartedStore.Get(ticket.Session.Id)?.Id);
        Assert.True(restartedStore.End(ticket.Session.Id));

        var afterRevocation = new NativeRemotePlayerSessionStore(NativeRemotePlayerRegistry.Switch, time, root);
        Assert.False(afterRevocation.Authorizes(ticket.Token));
        Assert.False(afterRevocation.HasActiveSession);
    }

    [Fact]
    public void RestoredSwitch2SessionGetsTimeToReconnectBeforeItCanBeReplaced()
    {
        var time = new MutableTimeProvider(DateTimeOffset.UnixEpoch);
        var player = NativeRemotePlayerRegistry.Switch2;
        var store = new NativeRemotePlayerSessionStore(player, time, root);
        const string url = "https://player.example/switch2-player/";
        var ticket = store.Create(Guid.NewGuid(), url, null);
        Assert.Equal(ticket.Session.Id, store.OpenConnection(ticket.Token));
        time.Advance(TimeSpan.FromHours(1));

        var restarted = new NativeRemotePlayerSessionStore(player, time, root);
        Assert.Throws<NativeRemotePlayerCapacityException>(() =>
            restarted.Create(Guid.NewGuid(), url, null, reclaimDisconnected: true));
        Assert.Equal(ticket.Session.Id, restarted.OpenConnection(ticket.Token));
        time.Advance(NativeRemotePlayerSessionStore.ReconnectGracePeriod);
        Assert.Throws<NativeRemotePlayerCapacityException>(() =>
            restarted.Create(Guid.NewGuid(), url, null, reclaimDisconnected: true));
    }

    [Fact]
    public void ExpiredPersistedSessionIsDiscardedOnRestart()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero));
        var store = new NativeRemotePlayerSessionStore(NativeRemotePlayerRegistry.Switch, time, root);
        var ticket = store.Create(Guid.NewGuid(), "https://player.example/switch-player/", null, "switch");
        time.Advance(NativeRemotePlayerSessionStore.SessionLifetime.Add(TimeSpan.FromSeconds(1)));

        var restarted = new NativeRemotePlayerSessionStore(NativeRemotePlayerRegistry.Switch, time, root);

        Assert.False(restarted.Authorizes(ticket.Token));
        Assert.False(restarted.HasActiveSession);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        GC.SuppressFinalize(this);
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now = now.Add(amount);
    }
}
