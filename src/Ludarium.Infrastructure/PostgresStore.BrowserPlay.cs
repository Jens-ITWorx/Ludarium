using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore
{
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

    public async Task<IReadOnlyList<NativeLaunchCandidate>> ListSwitchLaunchCandidatesAsync(Guid gameId, CancellationToken ct)
    {
        const string sql = """
            WITH linked AS (
              SELECT a.library_id,regexp_replace(a.relative_path,'(^|/)[^/]+$','') AS directory
              FROM game_artifact_links x JOIN artifacts a ON a.id=x.artifact_id
              WHERE x.game_id=$1 AND a.data->>'platform'='switch'
            )
            SELECT DISTINCT a.id,a.relative_path,a.size,coalesce((l.data->>'isReadOnly')::boolean,false)
            FROM linked x
            JOIN artifacts a ON a.library_id=x.library_id AND regexp_replace(a.relative_path,'(^|/)[^/]+$','')=x.directory
            JOIN library_roots l ON l.id=a.library_id
            WHERE a.data->>'state'='0' AND a.data->>'platform'='switch'
              AND (lower(a.relative_path) LIKE '%.xci' OR lower(a.relative_path) LIKE '%.nsp')
            ORDER BY a.relative_path
            LIMIT 100
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        var result = new List<NativeLaunchCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetBoolean(3)));
        return result;
    }

    public async Task<BrowserPlayCandidate?> GetBrowserPlayCandidateAsync(Guid gameId, CancellationToken ct)
    {
        // Descriptors are included so a CUE/BIN disc or a multi-disc playlist can be played as a
        // set. Their members are linked to the same game and would otherwise make every
        // multi-track or multi-disc release look ambiguous.
        const string sql = """
            SELECT g.id,g.title,a.id,a.relative_path,a.size,a.sha256,
                   a.data->>'platform',coalesce((l.data->>'isReadOnly')::boolean,false)
            FROM game_artifact_links x
            JOIN games g ON g.id=x.game_id
            JOIN artifacts a ON a.id=x.artifact_id
            JOIN library_roots l ON l.id=a.library_id
            WHERE x.game_id=$1 AND a.data->>'state'='0' AND
                  (a.data->>'mediaType' IN ('0','2') OR
                   (a.data->>'mediaType'='1' AND (lower(a.relative_path) LIKE '%.cue'
                                                  OR lower(a.relative_path) LIKE '%.m3u')) OR
                   (a.data->>'mediaType'='3' AND a.data->>'platform'='n64' AND lower(a.relative_path) LIKE '%.zip'))
            ORDER BY a.relative_path LIMIT 64
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        var candidates = new List<BrowserPlayCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var platform = reader.IsDBNull(6) ? null : reader.GetString(6);
            if (!string.IsNullOrWhiteSpace(platform))
                candidates.Add(new(reader.GetGuid(0), reader.GetGuid(2), reader.GetString(1), platform,
                    reader.GetString(3), reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(7)));
        }
        return BrowserPlayPolicy.SelectCandidate(candidates);
    }

    public async Task<int> CountActiveBrowserPlaySessionsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT count(*)::int FROM browser_play_sessions WHERE state IN (0,1,2) AND expires_at>$1");
        command.Parameters.AddWithValue(now);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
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
