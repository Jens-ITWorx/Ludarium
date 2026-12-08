using Ludarium.Application;
using Ludarium.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Ludarium.IntegrationTests;

/// <summary>Administrator password sign-in against PostgreSQL (ADR 0093). Runs with <c>LUDARIUM_RUN_CONTAINER_TESTS=1</c>.</summary>
public sealed class AdminAuthPostgresTests
{
    private const string Password = "four quiet grey herons";
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    [Trait("Category", "Container")]
    public async Task PasswordAndSessionsSurviveARestartAndAreRevokedTogether()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("LUDARIUM_RUN_CONTAINER_TESTS"), "1", StringComparison.Ordinal))
            return;
        await using var postgres = new PostgreSqlBuilder("postgres:16.15-bookworm")
            .WithDatabase("ludarium_test").WithUsername("ludarium").WithPassword("synthetic-test-password").Build();
        await postgres.StartAsync();
        await using var dataSource = NpgsqlDataSource.Create(postgres.GetConnectionString());
        var store = new PostgresStore(dataSource);
        await store.InitializeAsync(None);

        // A fresh database has no password, so nobody signs in with one.
        var service = new AdminAuthService(store, TimeProvider.System);
        Assert.False(await service.HasPasswordAsync(None));
        Assert.Equal(AdminLoginOutcome.NotConfigured, (await service.LoginAsync(Password, true, None)).Outcome);

        Assert.Null(await service.SetPasswordAsync(Password, null, requireCurrent: false, "test", None));
        var phone = (await service.LoginAsync(Password, remember: true, None)).Token!;
        var laptop = (await service.LoginAsync(Password, remember: false, None)).Token!;

        // Only hashes reach the database.
        await using (var leak = dataSource.CreateCommand(
            "SELECT (SELECT count(*) FROM admin_credentials WHERE password_hash LIKE '%' || $1 || '%') + " +
            "(SELECT count(*) FROM admin_sessions WHERE token_hash IN ($2,$3))"))
        {
            leak.Parameters.AddWithValue(Password);
            leak.Parameters.AddWithValue(phone);
            leak.Parameters.AddWithValue(laptop);
            Assert.Equal(0L, await leak.ExecuteScalarAsync());
        }

        // A restart: a new store and service over the same database, migrations applied again.
        var restartedStore = new PostgresStore(dataSource);
        await restartedStore.InitializeAsync(None);
        var restarted = new AdminAuthService(restartedStore, TimeProvider.System);
        Assert.True(await restarted.HasPasswordAsync(None));
        Assert.NotNull(await restarted.AuthorizeSessionAsync(phone, None));
        Assert.Equal(2, (await restarted.ListSessionsAsync(None)).Count);

        await restarted.LogoutAsync(laptop, None);
        Assert.Null(await restarted.AuthorizeSessionAsync(laptop, None));
        Assert.NotNull(await restarted.AuthorizeSessionAsync(phone, None));

        // An expired session neither authorizes nor is listed, and the next sign-in sweeps it.
        await using (var expire = dataSource.CreateCommand("UPDATE admin_sessions SET expires_at = now() - interval '1 minute'"))
            await expire.ExecuteNonQueryAsync();
        Assert.Null(await new AdminAuthService(restartedStore, TimeProvider.System).AuthorizeSessionAsync(phone, None));
        Assert.Empty(await restarted.ListSessionsAsync(None));
        var tablet = (await restarted.LoginAsync(Password, true, None)).Token!;
        await using (var count = dataSource.CreateCommand("SELECT count(*) FROM admin_sessions"))
            Assert.Equal(1L, await count.ExecuteScalarAsync());

        // A new password ends every session, and only the new one signs in.
        Assert.Null(await restarted.SetPasswordAsync("a-brand-new-secret-77", Password, requireCurrent: true, "test", None));
        Assert.Null(await restarted.AuthorizeSessionAsync(tablet, None));
        Assert.Equal(AdminLoginOutcome.WrongPassword, (await restarted.LoginAsync(Password, true, None)).Outcome);
        Assert.Equal(AdminLoginOutcome.Success, (await restarted.LoginAsync("a-brand-new-secret-77", true, None)).Outcome);
        Assert.Equal(1, await restarted.RevokeAllAsync("test", None));

        // A session is stored only while the password it was verified against is still the stored one.
        var stale = new AdminSession(Guid.NewGuid(), AdminSessionToken.Hash("lds_stale"), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), false);
        Assert.False(await restartedStore.CreateAdminSessionAsync(stale, AdminPasswordHasher.Hash(Password), None));
        Assert.Null(await restartedStore.FindAdminSessionAsync(stale.TokenHash, DateTimeOffset.UtcNow, None));
        Assert.True(await restartedStore.CreateAdminSessionAsync(stale, (await restartedStore.GetAdminPasswordHashAsync(None))!, None));
        Assert.True(await restartedStore.DeleteAdminSessionAsync(stale.TokenHash, None));

        // The audit names actions and nothing else.
        await using var audit = dataSource.CreateCommand(
            "SELECT data->>'action', count(*), bool_and(data->>'beforeJson' IS NULL AND data->>'afterJson' IS NULL) " +
            "FROM audit_events WHERE data->>'targetType'='Administrator' GROUP BY 1");
        var actions = new Dictionary<string, long>();
        await using var reader = await audit.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            Assert.True(reader.GetBoolean(2));
            actions[reader.GetString(0)] = reader.GetInt64(1);
        }
        Assert.Equal(2, actions["AdminPasswordSet"]);
        Assert.Equal(4, actions["AdminLoginSucceeded"]);
        Assert.Equal(1, actions["AdminSessionsRevoked"]);
    }
}
