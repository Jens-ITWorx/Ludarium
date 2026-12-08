using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore
{
    private const long BrowserPlayAdmissionLock = 0x4C5544415249554D;
    private static readonly string[] DolphinExtensionPatterns = ["%.iso", "%.gcm", "%.rvz", "%.gcz", "%.wbfs", "%.wia"];

    public async Task<IReadOnlyList<NativeLaunchCandidate>> ListDolphinLaunchCandidatesAsync(Guid gameId,
        string platform, CancellationToken ct)
    {
        if (platform is not ("gamecube" or "wii")) return [];
        const string sql = """
            SELECT DISTINCT a.id,a.relative_path,a.size,coalesce((l.data->>'isReadOnly')::boolean,false)
            FROM game_artifact_links x
            JOIN artifacts a ON a.id=x.artifact_id
            JOIN library_roots l ON l.id=a.library_id
            WHERE x.game_id=$1 AND a.data->>'state'='0' AND a.data->>'platform'=$2
              AND lower(a.relative_path) LIKE ANY($3)
            ORDER BY a.relative_path
            LIMIT 3
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        command.Parameters.AddWithValue(platform);
        command.Parameters.AddWithValue(DolphinExtensionPatterns);
        var result = new List<NativeLaunchCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetBoolean(3)));
        return result;
    }

    public Task<IReadOnlyList<NativeLaunchCandidate>> ListSwitchLaunchCandidatesAsync(Guid gameId, CancellationToken ct) =>
        ListSwitchLaunchCandidatesAsync(gameId, "switch", ct);

    public async Task<IReadOnlyList<NativeLaunchCandidate>> ListSwitchLaunchCandidatesAsync(Guid gameId, string platform, CancellationToken ct)
    {
        if (platform is not ("switch" or "switch2")) return [];
        const string sql = """
            WITH linked AS (
              SELECT a.library_id,regexp_replace(a.relative_path,'(^|/)[^/]+$','') AS directory
              FROM game_artifact_links x JOIN artifacts a ON a.id=x.artifact_id
              WHERE x.game_id=$1 AND a.data->>'platform'=$2
            )
            SELECT DISTINCT a.id,a.relative_path,a.size,coalesce((l.data->>'isReadOnly')::boolean,false)
            FROM linked x
            JOIN artifacts a ON a.library_id=x.library_id AND regexp_replace(a.relative_path,'(^|/)[^/]+$','')=x.directory
            JOIN library_roots l ON l.id=a.library_id
            WHERE a.data->>'state'='0' AND a.data->>'platform'=$2
              AND (lower(a.relative_path) LIKE '%.xci' OR lower(a.relative_path) LIKE '%.nsp'
                OR ($2='switch2' AND lower(a.relative_path) LIKE '%.nup'))
            ORDER BY a.relative_path
            LIMIT 100
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        command.Parameters.AddWithValue(platform);
        var result = new List<NativeLaunchCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetBoolean(3)));
        return result;
    }

    /// <summary>More copies than this of one game stay unresolved rather than being compared partly.</summary>
    private const int MaximumIdenticalDiscCopies = 16;

    /// <summary>A present track file, linked to a game, on a platform whose browser player takes CUE sheets.</summary>
    private static string LinkedDiscTrackSql(string track, string pairs) => $$"""
        {{track}}.data->>'state'='0' AND lower({{track}}.relative_path) ~ '\.(bin|img)$'
        AND lower(coalesce({{track}}.data->>'platform','')) || '|.cue' = ANY({{pairs}})
        """;

    /// <summary>A present CUE sheet of the same platform in the same folder as a track.</summary>
    private static string SheetBesideTrackSql(string track, string sheet) => $$"""
        {{sheet}}.library_id={{track}}.library_id AND {{sheet}}.data->>'state'='0'
        AND {{sheet}}.data->>'platform'={{track}}.data->>'platform' AND lower({{sheet}}.relative_path) LIKE '%.cue'
        AND regexp_replace({{sheet}}.relative_path,'(^|/)[^/]+$','')=regexp_replace({{track}}.relative_path,'(^|/)[^/]+$','')
        """;

    /// <summary>Whether a game has a sheet beside one of its linked tracks.</summary>
    private static string HasSheetBesideTrackSql(string game, string pairs) => $$"""
        EXISTS (SELECT 1 FROM game_artifact_links dx
                JOIN artifacts dt ON dt.id=dx.artifact_id
                JOIN artifacts ds ON {{SheetBesideTrackSql("dt", "ds")}}
                WHERE dx.game_id={{game}} AND {{LinkedDiscTrackSql("dt", pairs)}})
        """;

    public async Task<BrowserPlayCandidate?> GetBrowserPlayCandidateAsync(Guid gameId, CancellationToken ct)
    {
        // Descriptors are included so a CUE/BIN disc or a multi-disc playlist can be played as a
        // set. Their members are linked to the same game and would otherwise make every
        // multi-track or multi-disc release look ambiguous. Preference is computed over the entire
        // linked set before the result is bounded: two M3Us/CUEs can therefore never become falsely
        // unique merely because one fell beyond an arbitrary row limit.
        //
        // A scan links one file per game folder, which is often a track rather than its sheet, so the
        // sheet beside a linked track counts as well. It only applies where the platform plays sheets.
        var sql = $$"""
            WITH candidates AS (
              SELECT g.id AS game_id,g.title,a.library_id,a.id AS artifact_id,a.relative_path,a.size,a.sha256,
                     a.data->>'platform' AS platform,
                     coalesce((l.data->>'isReadOnly')::boolean,false) AS source_read_only,
                     CASE
                       WHEN lower(a.relative_path) LIKE '%.m3u' THEN 0
                       WHEN lower(a.relative_path) LIKE '%.cue' THEN 1
                       ELSE 2
                     END AS preference
              FROM game_artifact_links x
              JOIN games g ON g.id=x.game_id
              JOIN artifacts a ON a.id=x.artifact_id
              JOIN library_roots l ON l.id=a.library_id
              WHERE x.game_id=$1 AND a.data->>'state'='0' AND
                    (a.data->>'mediaType' IN ('0','2') OR
                     (a.data->>'mediaType'='1' AND (lower(a.relative_path) LIKE '%.cue'
                                                    OR lower(a.relative_path) LIKE '%.m3u')) OR
                     (a.data->>'mediaType'='3' AND a.data->>'platform'='n64' AND lower(a.relative_path) LIKE '%.zip'))
              UNION
              SELECT g.id,g.title,s.library_id,s.id,s.relative_path,s.size,s.sha256,
                     s.data->>'platform',
                     coalesce((l.data->>'isReadOnly')::boolean,false),
                     1
              FROM game_artifact_links x
              JOIN games g ON g.id=x.game_id
              JOIN artifacts t ON t.id=x.artifact_id
              JOIN artifacts s ON {{SheetBesideTrackSql("t", "s")}}
              JOIN library_roots l ON l.id=s.library_id
              WHERE x.game_id=$1 AND {{LinkedDiscTrackSql("t", "$2")}}
            ), preferred AS (
              SELECT min(preference) AS preference FROM candidates
            )
            SELECT c.game_id,c.title,c.artifact_id,c.relative_path,c.size,c.sha256,c.platform,c.source_read_only,
                   -- Two sheets are one disc only when the sheet and every track are hashed and equal.
                   CASE WHEN lower(c.relative_path) LIKE '%.cue' AND c.sha256 IS NOT NULL THEN (
                     SELECT CASE WHEN count(*)>0 AND count(m.sha256)=count(*) THEN
                       md5(c.sha256 || string_agg(regexp_replace(m.relative_path,'^.*/','') || ':' || m.size || ':' || m.sha256,
                                                  ',' ORDER BY regexp_replace(m.relative_path,'^.*/','')))
                       END
                     FROM artifacts m
                     WHERE m.library_id=c.library_id AND m.data->>'state'='0' AND m.data->>'mediaType'='2'
                       AND regexp_replace(m.relative_path,'(^|/)[^/]+$','')=regexp_replace(c.relative_path,'(^|/)[^/]+$','')
                   ) END
            FROM candidates c
            JOIN preferred p ON p.preference=c.preference
            ORDER BY c.relative_path
            LIMIT {{MaximumIdenticalDiscCopies + 1}}
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        command.Parameters.AddWithValue(PlayableFormats.Pairs.ToArray());
        var candidates = new List<BrowserPlayCandidate>(2);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var platform = reader.IsDBNull(6) ? null : reader.GetString(6);
            if (!string.IsNullOrWhiteSpace(platform))
                candidates.Add(new(reader.GetGuid(0), reader.GetGuid(2), reader.GetString(1), platform,
                    reader.GetString(3), reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        if (candidates.Count > MaximumIdenticalDiscCopies) return null;
        return BrowserPlayPolicy.SelectCandidate(candidates);
    }

    public async Task<int> CountActiveBrowserPlaySessionsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT count(*)::int FROM browser_play_sessions WHERE state IN (0,1,2) AND expires_at>$1");
        command.Parameters.AddWithValue(now);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Atomically admits and persists one browser-play session. A transaction-scoped advisory lock
    /// serializes capacity decisions across every API process sharing this PostgreSQL database.
    /// </summary>
    public async Task<bool> TrySaveBrowserPlaySessionAsync(BrowserPlaySession session,
        int maximumConcurrentSessions, string actor, CancellationToken ct)
    {
        maximumConcurrentSessions = Math.Clamp(maximumConcurrentSessions, 1, 8);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using (var admissionLock = connection.CreateCommand())
        {
            admissionLock.Transaction = transaction;
            admissionLock.CommandText = "SELECT pg_advisory_xact_lock($1)";
            Add(admissionLock, BrowserPlayAdmissionLock);
            await admissionLock.ExecuteNonQueryAsync(ct);
        }

        await using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT count(*)::int FROM browser_play_sessions WHERE state IN (0,1,2) AND expires_at>$1";
            Add(count, session.CreatedAt);
            var active = Convert.ToInt32(await count.ExecuteScalarAsync(ct),
                System.Globalization.CultureInfo.InvariantCulture);
            if (active >= maximumConcurrentSessions)
            {
                await transaction.RollbackAsync(ct);
                return false;
            }
        }

        var audit = new AuditEvent(Guid.NewGuid(), actor, "BrowserPlayStarted", "Game", session.GameId,
            null, System.Text.Json.JsonSerializer.Serialize(new
            { session.Id, session.Platform, session.Emulator, session.Core, session.ExpiresAt }),
            Guid.NewGuid(), session.CreatedAt);
        await using (var insertSession = connection.CreateCommand())
        {
            insertSession.Transaction = transaction;
            insertSession.CommandText = "INSERT INTO browser_play_sessions(id,game_id,artifact_id,state,expires_at,data,created_at,updated_at) VALUES($1,$2,$3,$4,$5,$6,$7,$7)";
            Add(insertSession, session.Id, session.GameId, session.ArtifactId, (int)session.State,
                session.ExpiresAt, Json(session), session.CreatedAt);
            await insertSession.ExecuteNonQueryAsync(ct);
        }
        await using (var insertAudit = connection.CreateCommand())
        {
            insertAudit.Transaction = transaction;
            insertAudit.CommandText = "INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)";
            Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt);
            await insertAudit.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task SaveBrowserPlaySessionAsync(BrowserPlaySession session, string actor, CancellationToken ct)
    {
        var audit = new AuditEvent(Guid.NewGuid(), actor, "BrowserPlayStarted", "Game", session.GameId,
            null, System.Text.Json.JsonSerializer.Serialize(new { session.Id, session.Platform, session.Emulator, session.Core, session.ExpiresAt }),
            Guid.NewGuid(), session.CreatedAt);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO browser_play_sessions(id,game_id,artifact_id,state,expires_at,data,created_at,updated_at) VALUES($1,$2,$3,$4,$5,$6,$7,$7)",
                [session.Id, session.GameId, session.ArtifactId, (int)session.State, session.ExpiresAt, Json(session), session.CreatedAt]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }

    public Task<BrowserPlaySession?> GetBrowserPlaySessionAsync(Guid sessionId, CancellationToken ct) =>
        SingleJsonAsync<BrowserPlaySession>("SELECT data FROM browser_play_sessions WHERE id=$1", ct, sessionId);

    public async Task EndBrowserPlaySessionAsync(Guid sessionId, PlaySessionState state, string actor,
        string? errorCode, string? errorMessage, CancellationToken ct)
    {
        var current = await GetBrowserPlaySessionAsync(sessionId, ct);
        if (current is null) return;
        var ended = current with { State = state, EndedAt = DateTimeOffset.UtcNow, ErrorCode = errorCode, ErrorMessage = errorMessage };
        var audit = new AuditEvent(Guid.NewGuid(), actor, "BrowserPlayEnded", "Game", current.GameId,
            null, System.Text.Json.JsonSerializer.Serialize(new { sessionId, state, errorCode }), Guid.NewGuid(), ended.EndedAt.Value);
        await ExecuteTransactionAsync(ct,
            ("UPDATE browser_play_sessions SET state=$2,data=$3,updated_at=$4 WHERE id=$1", [sessionId, (int)state, Json(ended), ended.EndedAt.Value]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }
}
