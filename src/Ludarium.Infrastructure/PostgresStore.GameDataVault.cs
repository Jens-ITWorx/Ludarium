using System.Globalization;
using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore
{
    public async Task<IReadOnlyList<GameDataItem>> ListGameDataAsync(Guid gameId, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct);
        await using var command = dataSource.CreateCommand("""
            SELECT e.data,r.data
            FROM game_data_entries e
            JOIN game_data_revisions r ON r.id=e.current_revision_id
            WHERE e.game_id=$1
            ORDER BY e.kind,lower(e.data->>'name'),e.updated_at DESC,e.id
            """);
        Add(command, gameId);
        var result = new List<GameDataItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(Deserialize<GameDataEntry>(reader.GetString(0)),
                Deserialize<GameDataRevision>(reader.GetString(1))));
        return result;
    }

    public async Task<GameDataItem?> GetGameDataAsync(Guid entryId, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT e.data,r.data
            FROM game_data_entries e
            JOIN game_data_revisions r ON r.id=e.current_revision_id
            WHERE e.id=$1
            """);
        Add(command, entryId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(Deserialize<GameDataEntry>(reader.GetString(0)), Deserialize<GameDataRevision>(reader.GetString(1)))
            : null;
    }

    public async Task<Page<GameDataRevision>> ListGameDataRevisionsAsync(Guid entryId, int page,
        int pageSize, CancellationToken ct)
    {
        if (await GetGameDataAsync(entryId, ct) is null) throw new KeyNotFoundException("Game-data entry not found.");
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM game_data_revisions WHERE entry_id=$1");
        Add(count, entryId);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using var command = dataSource.CreateCommand($"""
            SELECT data FROM game_data_revisions
            WHERE entry_id=$1
            ORDER BY sequence DESC,id
            LIMIT {pageSize} OFFSET {(page - 1) * pageSize}
            """);
        Add(command, entryId);
        return new(await ReadAsync<GameDataRevision>(command, ct), page, pageSize, total);
    }

    public Task<GameDataRevision?> GetGameDataRevisionAsync(Guid revisionId, CancellationToken ct) =>
        SingleJsonAsync<GameDataRevision>("SELECT data FROM game_data_revisions WHERE id=$1", revisionId, ct);

    public async Task<GameDataItem> SaveGameDataRevisionAsync(Guid gameId, Guid entryId,
        GameDataEntryInput input, long expectedVersion, GameDataRevision revision, string actor,
        CancellationToken ct)
    {
        input = GameDataVaultPolicy.Normalize(input);
        await RequireGameAsync(gameId, ct);
        ValidateRevision(gameId, entryId, revision);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var entryLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction))
        {
            Add(entryLock, BitConverter.ToInt64(entryId.ToByteArray(), 0));
            await entryLock.ExecuteNonQueryAsync(ct);
        }

        var existingRevision = await ReadRevisionAsync(connection, transaction, revision.Id, ct);
        if (existingRevision is not null)
        {
            if (existingRevision.EntryId != entryId || !existingRevision.Sha256.Equals(revision.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ResourceConflictException("The revision id is already used by different content.");
            await transaction.CommitAsync(ct);
            return await GetGameDataAsync(entryId, ct) ?? throw new KeyNotFoundException("Game-data entry not found.");
        }

        var before = await ReadEntryForUpdateAsync(connection, transaction, entryId, ct);
        if (before is null)
        {
            if (expectedVersion != 0) throw new ConcurrencyException("The game-data entry no longer matches the requested version.");
            var storedRevision = revision with { Sequence = 1 };
            var now = storedRevision.CreatedAt;
            var created = new GameDataEntry(entryId, gameId, input.Kind, input.Name, input.Emulator,
                input.Device, input.Notes, storedRevision.Id, 1, now, now);
            await using (var insertEntry = new NpgsqlCommand("""
                INSERT INTO game_data_entries(id,game_id,kind,current_revision_id,version,data,created_at,updated_at)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                """, connection, transaction))
            {
                Add(insertEntry, created.Id, created.GameId, (int)created.Kind, created.CurrentRevisionId,
                    created.Version, Json(created), created.CreatedAt, created.UpdatedAt);
                await insertEntry.ExecuteNonQueryAsync(ct);
            }
            await InsertRevisionAsync(connection, transaction, storedRevision, ct);
            await InsertGameDataAuditAsync(connection, transaction, actor, "GameDataCreated", created.Id,
                null, new { Entry = created, Revision = AuditRevision(storedRevision) }, now, ct);
            await transaction.CommitAsync(ct);
            return new(created, storedRevision);
        }

        if (before.GameId != gameId) throw new KeyNotFoundException("Game-data entry not found for this game.");
        if (before.Kind != input.Kind) throw new ResourceConflictException("Save and savestate entries cannot change kind.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The game-data entry changed after it was loaded.");
        var current = await ReadRevisionAsync(connection, transaction, before.CurrentRevisionId, ct)
            ?? throw new InvalidDataException("The current game-data revision is missing.");
        if (current.Length == revision.Length &&
            current.Sha256.Equals(revision.Sha256, StringComparison.OrdinalIgnoreCase) &&
            current.SourceType.Equals(revision.SourceType, StringComparison.Ordinal) &&
            current.SourceId.Equals(revision.SourceId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(ct);
            return new(before, current);
        }

        var nextRevision = revision with { Sequence = before.RevisionCount + 1 };
        var after = before with
        {
            Name = input.Name,
            Emulator = input.Emulator,
            Device = input.Device,
            Notes = input.Notes,
            CurrentRevisionId = nextRevision.Id,
            RevisionCount = before.RevisionCount + 1,
            UpdatedAt = nextRevision.CreatedAt,
            Version = before.Version + 1
        };
        await InsertRevisionAsync(connection, transaction, nextRevision, ct);
        await using (var update = new NpgsqlCommand("""
            UPDATE game_data_entries SET current_revision_id=$2,version=$3,data=$4,updated_at=$5
            WHERE id=$1 AND version=$6
            """, connection, transaction))
        {
            Add(update, entryId, after.CurrentRevisionId, after.Version, Json(after), after.UpdatedAt, expectedVersion);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("The game-data entry changed while the revision was being saved.");
        }
        await InsertGameDataAuditAsync(connection, transaction, actor, "GameDataRevisionAdded", entryId,
            before, new { Entry = after, Revision = AuditRevision(nextRevision) }, after.UpdatedAt, ct);
        await transaction.CommitAsync(ct);
        return new(after, nextRevision);
    }

    public async Task<GameDataItem> UpdateGameDataAsync(Guid gameId, Guid entryId,
        GameDataMetadataInput input, long expectedVersion, string actor, CancellationToken ct)
    {
        input = GameDataVaultPolicy.Normalize(input);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var before = await ReadEntryForUpdateAsync(connection, transaction, entryId, ct)
            ?? throw new KeyNotFoundException("Game-data entry not found.");
        if (before.GameId != gameId) throw new KeyNotFoundException("Game-data entry not found for this game.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The game-data entry changed after it was loaded.");
        var after = before with
        {
            Name = input.Name,
            Emulator = input.Emulator,
            Device = input.Device,
            Notes = input.Notes,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = before.Version + 1
        };
        await using (var update = new NpgsqlCommand("""
            UPDATE game_data_entries SET version=$2,data=$3,updated_at=$4 WHERE id=$1 AND version=$5
            """, connection, transaction))
        {
            Add(update, entryId, after.Version, Json(after), after.UpdatedAt, expectedVersion);
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("The game-data entry changed while it was being saved.");
        }
        await InsertGameDataAuditAsync(connection, transaction, actor, "GameDataMetadataUpdated", entryId,
            before, after, after.UpdatedAt, ct);
        var current = await ReadRevisionAsync(connection, transaction, after.CurrentRevisionId, ct)
            ?? throw new InvalidDataException("The current game-data revision is missing.");
        await transaction.CommitAsync(ct);
        return new(after, current);
    }

    public async Task<IReadOnlyList<GameDataRevision>> DeleteGameDataAsync(Guid gameId, Guid entryId,
        long expectedVersion, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var before = await ReadEntryForUpdateAsync(connection, transaction, entryId, ct)
            ?? throw new KeyNotFoundException("Game-data entry not found.");
        if (before.GameId != gameId) throw new KeyNotFoundException("Game-data entry not found for this game.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The game-data entry changed after it was loaded.");
        var revisions = await ReadRevisionsAsync(connection, transaction, entryId, ct);
        await using (var delete = new NpgsqlCommand("DELETE FROM game_data_entries WHERE id=$1 AND version=$2", connection, transaction))
        {
            Add(delete, entryId, expectedVersion);
            if (await delete.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("The game-data entry changed while it was being deleted.");
        }
        await InsertGameDataAuditAsync(connection, transaction, actor, "GameDataDeleted", entryId,
            before, new { Revisions = revisions.Select(AuditRevision).ToArray() }, DateTimeOffset.UtcNow, ct);
        await transaction.CommitAsync(ct);
        return revisions;
    }

    public async Task<GameDataSummary> GetGameDataSummaryAsync(Guid? gameId, CancellationToken ct)
    {
        var sql = """
            SELECT count(DISTINCT e.id) FILTER (WHERE e.kind=0),count(DISTINCT e.id) FILTER (WHERE e.kind=1),
                count(r.id),coalesce(sum(r.length),0)
            FROM game_data_entries e
            LEFT JOIN game_data_revisions r ON r.entry_id=e.id
            """ + (gameId is null ? string.Empty : " WHERE e.game_id=$1");
        await using var command = dataSource.CreateCommand(sql);
        if (gameId is not null) Add(command, gameId.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    public async Task<IReadOnlyList<string>> ListGameDataRevisionLocationsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT data->>'location' FROM game_data_revisions WHERE data ? 'location' ORDER BY data->>'location'");
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(0));
        return result;
    }

    private static async Task<GameDataEntry?> ReadEntryForUpdateAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid entryId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM game_data_entries WHERE id=$1 FOR UPDATE", connection, transaction);
        Add(command, entryId);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Deserialize<GameDataEntry>((string)value);
    }

    private static async Task<GameDataRevision?> ReadRevisionAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid revisionId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM game_data_revisions WHERE id=$1", connection, transaction);
        Add(command, revisionId);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Deserialize<GameDataRevision>((string)value);
    }

    private static async Task<IReadOnlyList<GameDataRevision>> ReadRevisionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid entryId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT data FROM game_data_revisions WHERE entry_id=$1 ORDER BY sequence", connection, transaction);
        Add(command, entryId);
        return await ReadAsync<GameDataRevision>(command, ct);
    }

    private static async Task InsertRevisionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        GameDataRevision revision, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO game_data_revisions(id,entry_id,sequence,sha256,length,data,created_at)
            VALUES($1,$2,$3,$4,$5,$6,$7)
            """, connection, transaction);
        Add(command, revision.Id, revision.EntryId, revision.Sequence, revision.Sha256, revision.Length,
            Json(revision), revision.CreatedAt);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertGameDataAuditAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string actor, string action, Guid entryId, object? before,
        object? after, DateTimeOffset at, CancellationToken ct)
    {
        var audit = Audit(actor, action, "GameDataEntry", entryId, before, after, at);
        await using var command = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(command, audit.Id, Json(audit), audit.CreatedAt);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static object AuditRevision(GameDataRevision revision) => new
    {
        revision.Id,
        revision.EntryId,
        revision.Sequence,
        revision.FileName,
        revision.Length,
        revision.Sha256,
        revision.SourceType,
        revision.SourceId,
        revision.CreatedAt
    };

    private static void ValidateRevision(Guid gameId, Guid entryId, GameDataRevision revision)
    {
        if (revision.Id == Guid.Empty || revision.EntryId != entryId || revision.Length <= 0 ||
            revision.Sha256.Length != 64 || revision.Sha256.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Game-data revision evidence is invalid.", nameof(revision));
        var requiredPrefix = $"{gameId:N}/{entryId:N}/";
        if (!revision.Location.StartsWith(requiredPrefix, StringComparison.Ordinal) ||
            revision.Location.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Game-data revision location is outside its app-owned entry.", nameof(revision));
    }
}
