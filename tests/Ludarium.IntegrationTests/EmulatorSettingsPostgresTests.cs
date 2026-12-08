using Ludarium.Application;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>Emulator settings against PostgreSQL. Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.</summary>
public sealed class EmulatorSettingsPostgresTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static Dictionary<string, string> Values(params (string Key, string Value)[] items) =>
        items.ToDictionary(item => item.Key, item => item.Value);

    [Fact]
    [Trait("Category", "Container")]
    public async Task SettingsAreVersionedAuditedAndFollowTheGame()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);

        // A platform: saved, refused with a stale version, read back, cleared.
        var saved = await store.SavePlatformEmulatorSettingsAsync("snes", Values(("rewindEnabled", "disabled")), 0, "test", None);
        Assert.Equal(1, saved.Version);
        await Assert.ThrowsAsync<ConcurrencyException>(() =>
            store.SavePlatformEmulatorSettingsAsync("snes", Values(("rewindEnabled", "enabled")), 0, "test", None));
        Assert.Equal("disabled", (await store.ListPlatformEmulatorSettingsAsync(None))["snes"].Values["rewindEnabled"]);
        Assert.Equal(0, (await store.SavePlatformEmulatorSettingsAsync("snes", Values(), 1, "test", None)).Version);
        Assert.Empty(await store.ListPlatformEmulatorSettingsAsync(None));

        // Each change leaves an audit event.
        await using (var audit = dataSource.CreateCommand("SELECT count(*) FROM audit_events WHERE data->>'action'='EmulatorSettingsChanged'"))
            Assert.Equal(2L, await audit.ExecuteScalarAsync());

        // A game: an unsaved game reads as version 0, and its settings survive a merge into another game.
        var survivor = await store.CreateGameAsync("Settings Twin", "test", None);
        var merged = await store.CreateGameAsync("Settings Twin", "test", None);
        Assert.Equal(0, (await store.GetGameEmulatorSettingsAsync(merged.Id, None)).Version);
        await store.SaveGameEmulatorSettingsAsync(merged.Id, Values(("shader", "crt-zfast")), 0, "test", None);

        await store.MergeGamesAsync(survivor.Id, [merged.Id], new Dictionary<Guid, long> { [survivor.Id] = survivor.Version, [merged.Id] = merged.Version }, "test", None);
        Assert.Equal("crt-zfast", (await store.GetGameEmulatorSettingsAsync(survivor.Id, None)).Values["shader"]);
        Assert.Equal(0, (await store.GetGameEmulatorSettingsAsync(merged.Id, None)).Version);

        // Deleting the game removes them.
        var current = Assert.Single(await store.ListGamesAsync(None), game => game.Id == survivor.Id);
        await store.DeleteGameAsync(survivor.Id, current.Version, "test", None);
        Assert.Equal(0, (await store.GetGameEmulatorSettingsAsync(survivor.Id, None)).Version);
    }
}
