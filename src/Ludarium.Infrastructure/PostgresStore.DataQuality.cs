using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Ludarium.Infrastructure;

/// <summary>
/// Reconciliation of the review questions and health findings a scan derives about unknown content,
/// so that neither outlives the condition that raised it.
/// </summary>
public sealed partial class PostgresStore
{
    /// <summary>Rows settled per transaction; keeps every statement bounded on a large catalog.</summary>
    internal const int SettlementBatchSize = 500;

    /// <summary>
    /// The open or all unknown-content reviews with the artifact id their payload carries. Reviews
    /// raised before review identities were deterministic only carry it there, so the payload is the
    /// one reliable link. A regular expression that only accepts the UUID shape reads it without parsing
    /// the payload, which a malformed row would fail; the result is materialised once so the join to
    /// artifacts uses the primary key instead of evaluating the expression per pair.
    /// </summary>
    private const string UnknownReviewsSql = """
        SELECT r.id,r.state,substring(r.data->>'payloadJson' from
            '"[Ii]d"\s*:\s*"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})"')::uuid AS artifact_id
        FROM review_items r WHERE r.data->>'reason'='Unknown content'
        """;

    public async Task<int> ResolveSettledUnknownContentReviewsAsync(Guid libraryId, CancellationToken ct)
    {
        var resolved = 0;
        var after = Guid.Empty;
        while (true)
        {
            var ignored = new List<Guid>();
            var recognised = new List<Guid>();
            var read = 0;
            // Only open questions are settled: deferred and resolved reviews are operator decisions.
            await using (var command = dataSource.CreateCommand($"""
                WITH reviews AS MATERIALIZED ({UnknownReviewsSql} AND r.state='Open' AND r.id>$2)
                SELECT r.id,a.data->>'state'='3'
                FROM reviews r
                JOIN artifacts a ON a.id=r.artifact_id
                WHERE a.library_id=$1
                  AND (a.data->>'state'='3' OR (a.data->>'state'='0' AND a.data->>'mediaType'<>'{(int)MediaType.Unknown}'))
                ORDER BY r.id LIMIT $3
                """))
            {
                Add(command, libraryId, after, SettlementBatchSize);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    read++;
                    after = reader.GetGuid(0);
                    (reader.GetBoolean(1) ? ignored : recognised).Add(after);
                }
            }
            if (read == 0) break;
            await using (var connection = await dataSource.OpenConnectionAsync(ct))
            await using (var transaction = await connection.BeginTransactionAsync(ct))
            {
                if (ignored.Count > 0)
                    resolved += await ResolveSystemReviewsAsync(connection, transaction, [.. ignored], ReviewIdentity.SystemIgnored, "Unknown content", ct);
                if (recognised.Count > 0)
                    resolved += await ResolveSystemReviewsAsync(connection, transaction, [.. recognised], ReviewIdentity.SystemReclassified, "Unknown content", ct);
                await transaction.CommitAsync(ct);
            }
            if (read < SettlementBatchSize) break;
        }
        return resolved + await ResolveSupersededUnknownContentReviewsAsync(libraryId, ct);
    }

    /// <summary>
    /// Reviews raised before review identities were deterministic duplicate the question the scan now
    /// asks under the artifact's deterministic identity. Once that review exists, in any state, the
    /// older open copies are resolved as superseded, so one file is asked about once.
    /// </summary>
    private async Task<int> ResolveSupersededUnknownContentReviewsAsync(Guid libraryId, CancellationToken ct)
    {
        var byArtifact = new Dictionary<Guid, List<(Guid Review, bool Open)>>();
        await using (var command = dataSource.CreateCommand($"""
            WITH reviews AS MATERIALIZED ({UnknownReviewsSql})
            SELECT r.id,a.id,r.state='Open'
            FROM reviews r
            JOIN artifacts a ON a.id=r.artifact_id
            WHERE a.library_id=$1
              AND a.data->>'state'='{(int)ArtifactState.Present}' AND a.data->>'mediaType'='{(int)MediaType.Unknown}'
            """))
        {
            Add(command, libraryId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var artifactId = reader.GetGuid(1);
                if (!byArtifact.TryGetValue(artifactId, out var reviews)) byArtifact[artifactId] = reviews = [];
                reviews.Add((reader.GetGuid(0), reader.GetBoolean(2)));
            }
        }
        var superseded = byArtifact
            .Where(item => item.Value.Count > 1 && item.Value.Any(review => review.Review == ReviewIdentity.UnknownContent(item.Key)))
            .SelectMany(item => item.Value.Where(review => review.Open && review.Review != ReviewIdentity.UnknownContent(item.Key)))
            .Select(review => review.Review).ToArray();
        var resolved = 0;
        foreach (var batch in superseded.Chunk(SettlementBatchSize))
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            resolved += await ResolveSystemReviewsAsync(connection, transaction, batch, ReviewIdentity.SystemSuperseded, "Unknown content", ct);
            await transaction.CommitAsync(ct);
        }
        return resolved;
    }

    public async Task<int> RetireSettledUnknownContentFindingsAsync(Guid libraryId, CancellationToken ct)
    {
        var retired = 0;
        while (true)
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var removed = new List<string>();
            // Stale: the artifact is gone, or belongs to this library and is no longer present and
            // unknown. A second finding for the same artifact (only the deterministic one is ever
            // raised again) is a duplicate and is retired as well.
            await using (var delete = new NpgsqlCommand($"""
                WITH candidates AS (
                    SELECT f.id,f.data->>'artifactId' AS artifact_id,f.created_at,a.id AS present_id,a.library_id,
                        a.data->>'state' AS state,a.data->>'mediaType' AS media_type
                    FROM findings f LEFT JOIN artifacts a ON a.id::text=f.data->>'artifactId'
                    WHERE f.data->>'category'=$2 AND f.data->>'artifactId' IS NOT NULL
                      AND (a.id IS NULL OR a.library_id=$1)),
                ranked AS (
                    SELECT *,row_number() OVER (PARTITION BY artifact_id ORDER BY (id=ANY($4)) DESC,created_at,id) AS position
                    FROM candidates),
                stale AS (
                    SELECT id FROM ranked
                    WHERE present_id IS NULL OR state<>'{(int)ArtifactState.Present}' OR media_type<>'{(int)MediaType.Unknown}' OR position>1
                    ORDER BY id LIMIT $3)
                DELETE FROM findings f USING stale s WHERE f.id=s.id RETURNING f.data::text
                """, connection, transaction))
            {
                delete.Parameters.AddWithValue(libraryId);
                delete.Parameters.Add(new NpgsqlParameter { Value = HealthRules.UnknownContentCategory, NpgsqlDbType = NpgsqlDbType.Text });
                delete.Parameters.AddWithValue(SettlementBatchSize);
                delete.Parameters.AddWithValue(await DeterministicUnknownFindingIdsAsync(connection, transaction, libraryId, ct));
                await using var reader = await delete.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) removed.Add(reader.GetString(0));
            }
            if (removed.Count > 0)
            {
                // Findings are derived conditions with no lifecycle of their own; the audit event is the
                // provenance of their removal and carries every removed record.
                var audit = new AuditEvent(Guid.NewGuid(), ReviewIdentity.SystemActor, "FindingsRetiredBySystem", "LibraryRoot", libraryId,
                    $"[{string.Join(',', removed)}]", null, Guid.NewGuid(), DateTimeOffset.UtcNow);
                await using var insert = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
                Add(insert, audit.Id, Json(audit), audit.CreatedAt);
                await insert.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
            retired += removed.Count;
            if (removed.Count < SettlementBatchSize) break;
        }
        return retired;
    }

    /// <summary>
    /// The deterministic finding id of every artifact with a duplicated unknown-content finding, so
    /// the duplicate pass keeps the record a scan would raise again rather than the oldest one.
    /// </summary>
    private static async Task<Guid[]> DeterministicUnknownFindingIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid libraryId, CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var command = new NpgsqlCommand("""
            SELECT f.data->>'artifactId' FROM findings f JOIN artifacts a ON a.id::text=f.data->>'artifactId'
            WHERE f.data->>'category'=$2 AND a.library_id=$1
            GROUP BY f.data->>'artifactId' HAVING count(*)>1
            """, connection, transaction);
        command.Parameters.AddWithValue(libraryId);
        command.Parameters.Add(new NpgsqlParameter { Value = HealthRules.UnknownContentCategory, NpgsqlDbType = NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (Guid.TryParse(reader.GetString(0), out var artifactId)) ids.Add(ReviewIdentity.UnknownContentFinding(artifactId));
        return [.. ids];
    }
}
