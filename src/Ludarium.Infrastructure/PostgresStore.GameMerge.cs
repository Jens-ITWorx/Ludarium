using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

/// <summary>
/// Game deduplication (ADR 0084). A merge moves every row that references a merged game onto the
/// survivor in one transaction and records the exact before and after state of all of them, so an undo
/// can restore the before state verbatim while nothing has changed since.
/// </summary>
public sealed partial class PostgresStore : IGameMergeStore
{
    /// <summary>Every table that references a game, with the condition that selects the rows of a set of games ($1).</summary>
    private static readonly (string Table, string Condition)[] GameScope =
    [
        ("games", "id = ANY($1)"),
        ("releases", "game_id = ANY($1)"),
        ("game_artifact_links", "game_id = ANY($1)"),
        ("game_library_links", "game_id = ANY($1)"),
        ("metadata_claims", "entity_type='Game' AND entity_id = ANY($1)"),
        ("game_artwork", "game_id = ANY($1)"),
        ("game_user_states", "game_id = ANY($1)"),
        ("emulator_game_settings", "game_id = ANY($1)"),
        ("wishlist_items", "game_id = ANY($1)"),
        ("game_collection_members", "game_id = ANY($1)"),
        ("game_tags", "game_id = ANY($1)"),
        ("game_relations", "game_id = ANY($1) OR related_game_id = ANY($1)"),
        ("game_media", "game_id = ANY($1)"),
        ("game_achievement_progress", "game_id = ANY($1)"),
        ("browser_play_sessions", "game_id = ANY($1)"),
        ("game_data_entries", "game_id = ANY($1)"),
    ];

    private const string OperatorArtworkSql = "(data->>'verificationStatus'='2' OR data->>'source'='Uploaded')";

    private sealed record GameMergeRecord(Guid Id, Guid SurvivorId, IReadOnlyList<Guid> MergedIds, string Title, string Actor,
        DateTimeOffset CreatedAt, IReadOnlyDictionary<string, string> Before, IReadOnlyDictionary<string, string> After);

    public async Task<IReadOnlyList<DuplicateGameGroup>> ListDuplicateGamesAsync(CancellationToken ct)
    {
        var sql = $$"""
            WITH keyed AS (SELECT g.id, g.title, g.version, g.origin, g.updated_at, {{TitleKeySql("g.title")}} AS title_key FROM games g),
            duplicated AS (SELECT title_key FROM keyed GROUP BY title_key HAVING count(*) > 1)
            SELECT k.title_key, k.id, k.title, k.origin, k.version,
                (SELECT count(*) FROM game_artifact_links l WHERE l.game_id=k.id)::int,
                coalesce((SELECT array_agg(DISTINCT r.data->>'platform') FILTER (WHERE r.data->>'platform' IS NOT NULL) FROM releases r WHERE r.game_id=k.id), '{}'),
                (SELECT count(*) FROM metadata_claims c WHERE c.entity_type='Game' AND c.entity_id=k.id AND c.manual_lock)::int,
                EXISTS (SELECT 1 FROM wishlist_items w WHERE w.game_id=k.id),
                EXISTS (SELECT 1 FROM game_user_states u WHERE u.game_id=k.id),
                (SELECT count(*) FROM game_artwork a WHERE a.game_id=k.id AND {{OperatorArtworkSql.Replace("data->>", "a.data->>", StringComparison.Ordinal)}})::int
            FROM keyed k JOIN duplicated USING (title_key)
            ORDER BY k.title_key, k.updated_at, k.id
            """;
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<(string Key, DuplicateGameCandidate Game)>();
        while (await reader.ReadAsync(ct))
            rows.Add((reader.GetString(0), new(reader.GetGuid(1), reader.GetString(2), (GameOrigin)reader.GetInt32(3), reader.GetInt64(4),
                reader.GetInt32(5), reader.GetFieldValue<string[]>(6), reader.GetInt32(7), reader.GetBoolean(8), reader.GetBoolean(9), reader.GetInt32(10))));
        // The scan resolves a title to the oldest-updated game with its key, so that one survives:
        // the next scan then keeps every folder of the title on it.
        return rows.GroupBy(row => row.Key, StringComparer.Ordinal)
            .Select(group => new DuplicateGameGroup(group.Key, group.First().Game.Title, group.First().Game.Id, group.Select(row => row.Game).ToArray()))
            .ToArray();
    }

    public async Task<GameMergePreview> PreviewGameMergeAsync(Guid survivorId, IReadOnlyList<Guid> mergedIds, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await PreviewGameMergeAsync(connection, null, survivorId, mergedIds, ct);
    }

    private static void ValidateMergeSet(Guid survivorId, IReadOnlyList<Guid> mergedIds)
    {
        if (mergedIds.Count is 0 or > 50) throw new ArgumentException("A merge combines between 1 and 50 games into the survivor.", nameof(mergedIds));
        if (mergedIds.Contains(survivorId) || mergedIds.Distinct().Count() != mergedIds.Count)
            throw new ArgumentException("The merged games must be distinct and must not include the survivor.", nameof(mergedIds));
    }

    private static async Task<GameMergePreview> PreviewGameMergeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid survivorId, IReadOnlyList<Guid> mergedIds, CancellationToken ct)
    {
        ValidateMergeSet(survivorId, mergedIds);
        var all = mergedIds.Append(survivorId).ToArray();
        var merged = mergedIds.ToArray();
        await using var command = new NpgsqlCommand($$"""
            SELECT
                (SELECT title FROM games WHERE id=$3),
                (SELECT count(*) FROM games WHERE id = ANY($1))::int,
                (SELECT count(*) FROM game_artifact_links WHERE game_id = ANY($2))::int,
                (SELECT count(*) FROM releases WHERE game_id = ANY($2))::int,
                (SELECT count(*) FROM metadata_claims WHERE entity_type='Game' AND entity_id = ANY($2))::int,
                (SELECT count(*) FROM game_artwork WHERE game_id = ANY($2))::int,
                (SELECT count(*) FROM game_data_entries WHERE game_id = ANY($2))::int,
                coalesce((SELECT array_agg(field ORDER BY field) FROM (
                    SELECT field FROM metadata_claims WHERE entity_type='Game' AND entity_id = ANY($1) AND manual_lock
                    GROUP BY field HAVING count(DISTINCT data->>'value') > 1) manual), '{}'),
                (SELECT count(*) FROM wishlist_items WHERE game_id = ANY($1))::int,
                coalesce((SELECT array_agg(platform_key ORDER BY platform_key) FROM (
                    SELECT coalesce(data->>'platform','') AS platform_key FROM game_artwork
                    WHERE game_id = ANY($1) AND selected AND {{OperatorArtworkSql}}
                    GROUP BY 1 HAVING count(*) > 1) covers), '{}'),
                (SELECT count(*) FROM game_user_states WHERE game_id = ANY($1))::int,
                (SELECT count(*) FROM game_achievement_progress WHERE game_id = ANY($1))::int
            """, connection, transaction);
        command.Parameters.AddWithValue(all);
        command.Parameters.AddWithValue(merged);
        command.Parameters.AddWithValue(survivorId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (reader.IsDBNull(0) || reader.GetInt32(1) != all.Length) throw new KeyNotFoundException("One or more of the games no longer exist.");
        var conflicts = new List<string>();
        foreach (var field in reader.GetFieldValue<string[]>(7))
            conflicts.Add($"The games carry different manual values for '{field}'. Decide on one before merging.");
        if (reader.GetInt32(8) > 1) conflicts.Add("More than one of the games is on the wishlist. Remove all but one wishlist entry first.");
        foreach (var platform in reader.GetFieldValue<string[]>(9))
            conflicts.Add($"More than one game has a cover you chose{(platform.Length == 0 ? "" : $" for {platform}")}. Keep one before merging.");
        var notes = new List<string>();
        if (reader.GetInt32(10) > 1) notes.Add("Several games have a play state; the survivor's is kept, otherwise the most recent.");
        if (reader.GetInt32(11) > 1) notes.Add("Several games have achievement progress; the survivor's is kept, otherwise the most recent.");
        return new(survivorId, merged, reader.GetString(0), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5),
            reader.GetInt32(6), conflicts, notes);
    }

    public async Task<GameMergeSummary> MergeGamesAsync(Guid survivorId, IReadOnlyList<Guid> mergedIds,
        IReadOnlyDictionary<Guid, long> expectedVersions, string actor, CancellationToken ct)
    {
        ValidateMergeSet(survivorId, mergedIds);
        var all = mergedIds.Append(survivorId).ToArray();
        var merged = mergedIds.ToArray();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var locked = new NpgsqlCommand("SELECT id, version FROM games WHERE id = ANY($1) ORDER BY id FOR UPDATE", connection, transaction))
        {
            locked.Parameters.AddWithValue(all);
            var versions = new Dictionary<Guid, long>();
            await using (var reader = await locked.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) versions[reader.GetGuid(0)] = reader.GetInt64(1);
            if (versions.Count != all.Length) throw new KeyNotFoundException("One or more of the games no longer exist.");
            if (all.Any(id => !expectedVersions.TryGetValue(id, out var expected) || expected != versions[id]))
                throw new ConcurrencyException("A game changed after the merge was previewed. Preview it again.");
        }
        var preview = await PreviewGameMergeAsync(connection, transaction, survivorId, mergedIds, ct);
        if (!preview.Allowed) throw new ResourceConflictException(string.Join(" ", preview.Conflicts));

        var before = await SnapshotGamesAsync(connection, transaction, all, ct);
        foreach (var statement in MergeStatements)
        {
            await using var step = new NpgsqlCommand(statement, connection, transaction);
            step.Parameters.AddWithValue(survivorId);
            step.Parameters.AddWithValue(merged);
            await step.ExecuteNonQueryAsync(ct);
        }
        var after = await SnapshotGamesAsync(connection, transaction, all, ct);

        var now = DateTimeOffset.UtcNow;
        var record = new GameMergeRecord(Guid.NewGuid(), survivorId, merged, preview.Title, actor, now, before, after);
        await using (var insert = new NpgsqlCommand("INSERT INTO game_merges(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            Add(insert, record.Id, Json(record), now);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var audit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            var id = Guid.NewGuid();
            Add(audit, id, Json(new AuditEvent(id, actor, "GamesMerged", "Game", survivorId,
                Json(new { mergeId = record.Id, mergedIds = merged }), Json(preview), record.Id, now)), now);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new(record.Id, survivorId, merged, preview.Title, actor, now, null);
    }

    /// <summary>$1 is the survivor, $2 the merged games. Order matters: conflicts are settled before rows move.</summary>
    private static readonly string[] MergeStatements =
    [
        // Releases. A scan release of a platform the survivor already has goes; the others are re-keyed to the
        // survivor's deterministic release id, which the next scan would produce anyway. Manual releases move.
        "DELETE FROM releases d WHERE d.game_id = ANY($2) AND d.origin=0 AND EXISTS (SELECT 1 FROM releases s WHERE s.game_id=$1 AND s.data->>'platform' IS NOT DISTINCT FROM d.data->>'platform')",
        """
        INSERT INTO releases(id,game_id,title,version,data,origin,updated_at)
        SELECT DISTINCT ON (d.data->>'platform') md5('ludarium:release:' || $1::text || ':' || (d.data->>'platform'))::uuid, $1, g.title, d.version,
            jsonb_set(jsonb_set(jsonb_set(d.data,'{id}',to_jsonb(md5('ludarium:release:' || $1::text || ':' || (d.data->>'platform'))::uuid::text)),
                '{gameId}',to_jsonb($1::text)),'{title}',to_jsonb(g.title)), 0, now()
        FROM releases d JOIN games g ON g.id=$1
        WHERE d.game_id = ANY($2) AND d.origin=0 AND d.data->>'platform' IS NOT NULL
        ORDER BY d.data->>'platform', d.id
        ON CONFLICT (id) DO NOTHING
        """,
        "DELETE FROM releases WHERE game_id = ANY($2) AND origin=0 AND data->>'platform' IS NOT NULL",
        "UPDATE releases SET game_id=$1, data=jsonb_set(data,'{gameId}',to_jsonb($1::text)), updated_at=now() WHERE game_id = ANY($2)",
        // Links.
        "INSERT INTO game_artifact_links(game_id,artifact_id,source,created_at) SELECT $1,artifact_id,source,created_at FROM game_artifact_links WHERE game_id = ANY($2) ON CONFLICT DO NOTHING",
        "DELETE FROM game_artifact_links WHERE game_id = ANY($2)",
        "INSERT INTO game_library_links(library_id,game_id) SELECT library_id,$1 FROM game_library_links WHERE game_id = ANY($2) ON CONFLICT DO NOTHING",
        "DELETE FROM game_library_links WHERE game_id = ANY($2)",
        // Claims. The scan's own title claim of a merged game is regenerated for the survivor; everything else moves.
        "DELETE FROM metadata_claims WHERE entity_type='Game' AND entity_id = ANY($2) AND NOT manual_lock AND id = md5('ludarium:claim:title:' || entity_id::text)::uuid",
        "UPDATE metadata_claims SET entity_id=$1, data=jsonb_set(data,'{entityId}',to_jsonb($1::text)) WHERE entity_type='Game' AND entity_id = ANY($2)",
        // Covers: one selection per platform. A cover the operator chose wins over an automatic one.
        $"UPDATE game_artwork s SET selected=false, data=jsonb_set(s.data,'{{selected}}','false'), updated_at=now() WHERE s.game_id=$1 AND s.selected AND NOT {OperatorArtworkSql.Replace("data->>", "s.data->>", StringComparison.Ordinal)} AND EXISTS (SELECT 1 FROM game_artwork d WHERE d.game_id = ANY($2) AND d.selected AND coalesce(d.data->>'platform','')=coalesce(s.data->>'platform','') AND {OperatorArtworkSql.Replace("data->>", "d.data->>", StringComparison.Ordinal)})",
        "UPDATE game_artwork d SET selected=false, data=jsonb_set(d.data,'{selected}','false'), updated_at=now() WHERE d.game_id = ANY($2) AND d.selected AND EXISTS (SELECT 1 FROM game_artwork s WHERE s.game_id=$1 AND s.selected AND coalesce(s.data->>'platform','')=coalesce(d.data->>'platform',''))",
        $"UPDATE game_artwork d SET selected=false, data=jsonb_set(d.data,'{{selected}}','false'), updated_at=now() WHERE d.game_id = ANY($2) AND d.selected AND d.id NOT IN (SELECT DISTINCT ON (coalesce(data->>'platform','')) id FROM game_artwork WHERE game_id = ANY($2) AND selected ORDER BY coalesce(data->>'platform',''), {OperatorArtworkSql} DESC, quality_score DESC, id)",
        "UPDATE game_artwork SET game_id=$1, data=jsonb_set(data,'{gameId}',to_jsonb($1::text)), updated_at=now() WHERE game_id = ANY($2)",
        // One play state and one achievement record per game: the survivor's, otherwise the most recent.
        "DELETE FROM game_user_states d WHERE d.game_id = ANY($2) AND (EXISTS (SELECT 1 FROM game_user_states s WHERE s.game_id=$1) OR d.game_id <> (SELECT game_id FROM game_user_states WHERE game_id = ANY($2) ORDER BY updated_at DESC, game_id LIMIT 1))",
        "UPDATE game_user_states SET game_id=$1, data=jsonb_set(data,'{gameId}',to_jsonb($1::text)) WHERE game_id = ANY($2)",
        // One set of emulator settings per game, chosen the same way.
        "DELETE FROM emulator_game_settings d WHERE d.game_id = ANY($2) AND (EXISTS (SELECT 1 FROM emulator_game_settings s WHERE s.game_id=$1) OR d.game_id <> (SELECT game_id FROM emulator_game_settings WHERE game_id = ANY($2) ORDER BY updated_at DESC, game_id LIMIT 1))",
        "UPDATE emulator_game_settings SET game_id=$1 WHERE game_id = ANY($2)",
        "DELETE FROM game_achievement_progress d WHERE d.game_id = ANY($2) AND (EXISTS (SELECT 1 FROM game_achievement_progress s WHERE s.game_id=$1) OR d.game_id <> (SELECT game_id FROM game_achievement_progress WHERE game_id = ANY($2) ORDER BY updated_at DESC, game_id LIMIT 1))",
        "UPDATE game_achievement_progress SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        // The preview allows at most one wishlist entry in the set.
        "UPDATE wishlist_items SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "INSERT INTO game_collection_members(collection_id,game_id,added_at) SELECT collection_id,$1,min(added_at) FROM game_collection_members WHERE game_id = ANY($2) GROUP BY collection_id ON CONFLICT DO NOTHING",
        "DELETE FROM game_collection_members WHERE game_id = ANY($2)",
        """
        DELETE FROM game_tags d WHERE d.game_id = ANY($2) AND EXISTS (
            SELECT 1 FROM game_tags o WHERE (o.game_id=$1 OR (o.game_id = ANY($2) AND o.id < d.id)) AND o.normalized_name=d.normalized_name
              AND coalesce(o.data->>'sourceType','')=coalesce(d.data->>'sourceType','') AND coalesce(o.data->>'sourceId','')=coalesce(d.data->>'sourceId',''))
        """,
        "UPDATE game_tags SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "UPDATE game_media d SET selected=false, data=jsonb_set(d.data,'{selected}','false'), updated_at=now() WHERE d.game_id = ANY($2) AND d.selected AND EXISTS (SELECT 1 FROM game_media s WHERE s.game_id=$1 AND s.selected AND s.kind=d.kind)",
        "UPDATE game_media d SET selected=false, data=jsonb_set(d.data,'{selected}','false'), updated_at=now() WHERE d.game_id = ANY($2) AND d.selected AND d.id NOT IN (SELECT DISTINCT ON (kind) id FROM game_media WHERE game_id = ANY($2) AND selected ORDER BY kind, updated_at DESC, id)",
        "UPDATE game_media SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "UPDATE game_relations SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "UPDATE game_relations SET related_game_id=$1, data=CASE WHEN data ? 'relatedGameId' THEN jsonb_set(data,'{relatedGameId}',to_jsonb($1::text)) ELSE data END WHERE related_game_id = ANY($2)",
        "DELETE FROM game_relations WHERE game_id=$1 AND related_game_id=$1",
        "UPDATE browser_play_sessions SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "UPDATE game_data_entries SET game_id=$1, data=CASE WHEN data ? 'gameId' THEN jsonb_set(data,'{gameId}',to_jsonb($1::text)) ELSE data END WHERE game_id = ANY($2)",
        "DELETE FROM games WHERE id = ANY($2)",
    ];

    private static async Task<Dictionary<string, string>> SnapshotGamesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] ids, CancellationToken ct)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (table, condition) in GameScope)
        {
            await using var command = new NpgsqlCommand(
                $"SELECT coalesce(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM {table} t WHERE {condition}", connection, transaction);
            command.Parameters.AddWithValue(ids);
            snapshot[table] = (string)(await command.ExecuteScalarAsync(ct))!;
        }
        return snapshot;
    }

    public async Task UndoGameMergeAsync(Guid mergeId, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        GameMergeRecord record;
        await using (var select = new NpgsqlCommand("SELECT data FROM game_merges WHERE id=$1 AND undone_at IS NULL FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue(mergeId);
            record = await select.ExecuteScalarAsync(ct) is string json ? Deserialize<GameMergeRecord>(json)
                : throw new KeyNotFoundException("The merge does not exist or was already undone.");
        }
        var all = record.MergedIds.Append(record.SurvivorId).ToArray();
        await using (var gamesLock = new NpgsqlCommand("SELECT id FROM games WHERE id = ANY($1) FOR UPDATE", connection, transaction))
        {
            gamesLock.Parameters.AddWithValue(all);
            await gamesLock.ExecuteNonQueryAsync(ct);
        }
        var current = await SnapshotGamesAsync(connection, transaction, all, ct);
        foreach (var (table, _) in GameScope)
        {
            await using var compare = new NpgsqlCommand("SELECT $1::jsonb = $2::jsonb", connection, transaction);
            compare.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb, current[table]);
            compare.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb, record.After[table]);
            if (await compare.ExecuteScalarAsync(ct) is not true)
                throw new GameMergeUndoConflictException($"The merged game changed since the merge ({table}); undoing it would discard that change.");
        }
        foreach (var (table, condition) in GameScope)
        {
            await using (var delete = new NpgsqlCommand($"DELETE FROM {table} WHERE {condition}", connection, transaction))
            {
                delete.Parameters.AddWithValue(all);
                await delete.ExecuteNonQueryAsync(ct);
            }
            await using var restore = new NpgsqlCommand($"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, $1::jsonb)", connection, transaction);
            restore.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb, record.Before[table]);
            await restore.ExecuteNonQueryAsync(ct);
        }
        var now = DateTimeOffset.UtcNow;
        await using (var mark = new NpgsqlCommand("UPDATE game_merges SET undone_at=$2 WHERE id=$1", connection, transaction))
        {
            Add(mark, mergeId, now);
            await mark.ExecuteNonQueryAsync(ct);
        }
        await using (var audit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            var id = Guid.NewGuid();
            Add(audit, id, Json(new AuditEvent(id, actor, "GamesMergeUndone", "Game", record.SurvivorId,
                Json(new { mergeId }), Json(new { restored = record.MergedIds }), mergeId, now)), now);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<GameMergeSummary>> ListGameMergesAsync(int limit, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT data, undone_at FROM game_merges ORDER BY created_at DESC LIMIT $1");
        command.Parameters.AddWithValue(Math.Clamp(limit, 1, 100));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<GameMergeSummary>();
        while (await reader.ReadAsync(ct))
        {
            var record = Deserialize<GameMergeRecord>(reader.GetString(0));
            result.Add(new(record.Id, record.SurvivorId, record.MergedIds, record.Title, record.Actor, record.CreatedAt,
                reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1)));
        }
        return result;
    }

    public async Task<int> RemoveDanglingGameLinksAsync(string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        string removed;
        await using (var delete = new NpgsqlCommand("""
            WITH gone AS (
                DELETE FROM game_artifact_links l WHERE NOT EXISTS (SELECT 1 FROM games g WHERE g.id=l.game_id) RETURNING l.*)
            SELECT coalesce(jsonb_agg(to_jsonb(gone)),'[]'::jsonb)::text FROM gone
            """, connection, transaction))
            removed = (string)(await delete.ExecuteScalarAsync(ct))!;
        var count = System.Text.Json.JsonDocument.Parse(removed).RootElement.GetArrayLength();
        if (count > 0)
        {
            await using var audit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            Add(audit, id, Json(new AuditEvent(id, actor, "DanglingGameLinksRemoved", "Game", Guid.Empty, removed, null, Guid.NewGuid(), now)), now);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return count;
    }
}
