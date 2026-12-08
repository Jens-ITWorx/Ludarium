using System.Text.Json;
using Ludarium.Application;
using Npgsql;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore
{
    private static readonly IReadOnlyDictionary<string, string> NoEmulatorSettings = new Dictionary<string, string>();

    public async Task<IReadOnlyDictionary<string, EmulatorSettingValues>> ListPlatformEmulatorSettingsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT platform,version,data FROM emulator_platform_settings");
        var result = new Dictionary<string, EmulatorSettingValues>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = new(ReadSettingValues(reader.GetString(2)), reader.GetInt64(1));
        return result;
    }

    public async Task<EmulatorSettingValues> GetGameEmulatorSettingsAsync(Guid gameId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT version,data FROM emulator_game_settings WHERE game_id=$1");
        command.Parameters.AddWithValue(gameId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(ReadSettingValues(reader.GetString(1)), reader.GetInt64(0)) : new(NoEmulatorSettings, 0);
    }

    public Task<EmulatorSettingValues> SavePlatformEmulatorSettingsAsync(string platform, IReadOnlyDictionary<string, string> values,
        long expectedVersion, string actor, CancellationToken ct) =>
        SaveEmulatorSettingsAsync("emulator_platform_settings", "platform", platform, "EmulatorPlatformSettings",
            entityId: EmulatorScopeId($"platform:{platform}"), values, expectedVersion, actor, ct);

    public Task<EmulatorSettingValues> SaveGameEmulatorSettingsAsync(Guid gameId, IReadOnlyDictionary<string, string> values,
        long expectedVersion, string actor, CancellationToken ct) =>
        SaveEmulatorSettingsAsync("emulator_game_settings", "game_id", gameId, "EmulatorGameSettings",
            entityId: gameId, values, expectedVersion, actor, ct);

    /// <summary>Saves one scope with its audit event. Empty values remove the row, so the next save starts at version 1.</summary>
    private async Task<EmulatorSettingValues> SaveEmulatorSettingsAsync(string table, string key, object scope, string entityType,
        Guid entityId, IReadOnlyDictionary<string, string> values, long expectedVersion, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        long current = 0;
        IReadOnlyDictionary<string, string> before = NoEmulatorSettings;
        await using (var read = new NpgsqlCommand($"SELECT version,data FROM {table} WHERE {key}=$1 FOR UPDATE", connection, transaction))
        {
            read.Parameters.AddWithValue(scope);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { current = reader.GetInt64(0); before = ReadSettingValues(reader.GetString(1)); }
        }
        if (current != expectedVersion) throw new ConcurrencyException("These emulator settings changed after they were loaded.");

        var version = values.Count == 0 ? 0 : current + 1;
        await using (var write = values.Count == 0
            ? new NpgsqlCommand($"DELETE FROM {table} WHERE {key}=$1", connection, transaction)
            : new NpgsqlCommand($"INSERT INTO {table}({key},version,data,updated_at) VALUES($1,$2,$3,now()) ON CONFLICT({key}) DO UPDATE SET version=excluded.version,data=excluded.data,updated_at=now()", connection, transaction))
        {
            write.Parameters.AddWithValue(scope);
            if (values.Count > 0) { write.Parameters.AddWithValue(version); Add(write, Json(values)); }
            await write.ExecuteNonQueryAsync(ct);
        }
        var audit = Audit(actor, "EmulatorSettingsChanged", entityType, entityId, before, values, DateTimeOffset.UtcNow);
        await using (var record = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            Add(record, audit.Id, Json(audit), audit.CreatedAt);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new(values, version);
    }

    private static Guid EmulatorScopeId(string scope) =>
        new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(scope)).AsSpan(0, 16));

    private static Dictionary<string, string> ReadSettingValues(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
}
