using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

public sealed class SchemaCompatibilityTests
{
    [Fact]
    [Trait("Category", "Container")]
    public async Task ARollbackOntoAnAdditiveNewerSchemaStaysReadyAndABreakingOneDoesNot()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;

        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test")
            .WithUsername("ludarium")
            .WithPassword("synthetic-test-password")
            .Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        var ct = CancellationToken.None;

        await store.InitializeAsync(ct);
        await store.InitializeAsync(ct);
        var current = await store.GetSchemaCompatibilityAsync(ct);
        Assert.Equal(new SchemaCompatibilityState(PostgresStore.CurrentSchemaVersion, PostgresStore.MinimumCompatibleSchemaVersion), current);
        Assert.True(current.IsReady);

        // A newer release applied an additive migration and declared this release compatible.
        var newer = PostgresStore.CurrentSchemaVersion + 1;
        await ExecuteAsync(dataSource, $"INSERT INTO schema_versions VALUES ({newer}, now())");
        await ExecuteAsync(dataSource, $"UPDATE schema_compatibility SET schema_version={newer}, minimum_compatible_version={PostgresStore.CurrentSchemaVersion}");

        // Rolling back runs this release's initialisation again; it must not lower the newer marker.
        await store.InitializeAsync(ct);
        var rolledBack = await store.GetSchemaCompatibilityAsync(ct);
        Assert.Equal(new SchemaCompatibilityState(newer, PostgresStore.CurrentSchemaVersion), rolledBack);
        Assert.True(rolledBack.IsReady);

        // A breaking newer migration declares itself incompatible with this release.
        await ExecuteAsync(dataSource, $"UPDATE schema_compatibility SET minimum_compatible_version={newer}");
        Assert.False((await store.GetSchemaCompatibilityAsync(ct)).IsReady);

        // A marker left behind by an older release says nothing about the newer schema.
        await ExecuteAsync(dataSource, $"UPDATE schema_compatibility SET schema_version={PostgresStore.CurrentSchemaVersion}, minimum_compatible_version=1");
        var stale = await store.GetSchemaCompatibilityAsync(ct);
        Assert.Null(stale.RecordedMinimumCompatibleVersion);
        Assert.False(stale.IsReady);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
