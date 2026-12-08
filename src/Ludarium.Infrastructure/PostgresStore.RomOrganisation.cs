using System.Text.Json;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>
/// Read-only facts for the ROM organisation plan (ADR 0101 phase 1). Nothing here writes: the queries
/// count folders and page through one platform's artifacts at a time.
/// </summary>
public sealed partial class PostgresStore : IRomOrganisationStore
{
    public async Task<IReadOnlyList<RomFolderCount>> CountRomFoldersAsync(CancellationToken ct)
    {
        // A file directly in roms/ has no second slash; its "folder" is its own name.
        const string sql = """
            SELECT a.library_id, split_part(a.relative_path,'/',2) AS folder, count(*)::int,
                   bool_or(strpos(substr(a.relative_path,6),'/')=0)
            FROM artifacts a
            JOIN library_roots l ON l.id=a.library_id AND rtrim(l.path,'/')='/library/games'
            WHERE a.relative_path LIKE 'roms/%' AND a.data->>'state' IN ('0','3') AND split_part(a.relative_path,'/',2)<>''
            GROUP BY 1,2
            ORDER BY 1,2
            """;
        await using var command = dataSource.CreateCommand(sql);
        var result = new List<RomFolderCount>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetBoolean(3)));
        return result;
    }

    public async Task<IReadOnlyList<RomFact>> ListRomFactsAsync(Guid libraryId, IReadOnlyList<string> folders, string? afterPath,
        int limit, CancellationToken ct)
    {
        // Keyset paging on (library_id, relative_path) keeps every page bounded and uses ix_artifacts_search.
        // Links, bundle memberships and archive member counts are read per artifact of the page only.
        const string sql = """
            SELECT a.id, a.library_id, a.relative_path,
                   (a.data->>'state')::int, coalesce((a.data->>'mediaType')::int,7), coalesce((a.data->>'confidence')::int,0),
                   a.data->>'platform', (o.data->>'platform') IS NOT NULL,
                   coalesce((SELECT jsonb_agg(jsonb_build_object('gameId',g.id,'title',g.title) ORDER BY g.id)
                             FROM game_artifact_links x JOIN games g ON g.id=x.game_id WHERE x.artifact_id=a.id),'[]'::jsonb)::text,
                   coalesce((SELECT jsonb_agg(jsonb_build_object('bundleId',b.id,'kind',(b.data->>'kind')::int,
                                     'role',m->>'role','reference',coalesce(m->>'evidence','')) ORDER BY b.id)
                             FROM bundles b CROSS JOIN LATERAL jsonb_array_elements(b.data->'members') m
                             WHERE b.data->'members' @> jsonb_build_array(jsonb_build_object('artifactId',a.id))
                               AND m->>'artifactId'=a.id::text AND b.data->>'kind' IN ('1','2','4')),'[]'::jsonb)::text,
                   CASE WHEN a.data->>'mediaType'='3' THEN (SELECT count(*)::int FROM archive_members am
                        WHERE am.artifact_id=a.id AND NOT coalesce((am.data->>'isDirectory')::boolean,false)
                          AND lower(am.path) ~ $5) ELSE 0 END,
                   CASE WHEN a.data->>'mediaType'='3' THEN (SELECT count(*)::int FROM archive_members am
                        WHERE am.artifact_id=a.id AND NOT coalesce((am.data->>'isDirectory')::boolean,false)
                          AND lower(am.path) ~ $6) ELSE 0 END
            FROM artifacts a
            JOIN library_roots l ON l.id=a.library_id AND rtrim(l.path,'/')='/library/games'
            LEFT JOIN artifact_overrides o ON o.artifact_id=a.id
            WHERE a.library_id=$1 AND a.relative_path LIKE 'roms/%' AND split_part(a.relative_path,'/',2)=ANY($2)
              AND a.data->>'state' IN ('0','3') AND ($3::text IS NULL OR a.relative_path > $3::text)
            ORDER BY a.relative_path
            LIMIT $4
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(libraryId);
        command.Parameters.AddWithValue(folders.ToArray());
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = (object?)afterPath ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.AddWithValue(Math.Clamp(limit, 1, 5000));
        command.Parameters.AddWithValue(RomOrganisationPolicy.ArchiveDescriptorPattern);
        command.Parameters.AddWithValue(RomOrganisationPolicy.ArchiveImagePattern);
        var result = new List<RomFact>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                (ArtifactState)reader.GetInt32(3), (MediaType)reader.GetInt32(4), (Confidence)reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetBoolean(7),
                JsonSerializer.Deserialize<RomGameLink[]>(reader.GetString(8), JsonOptions) ?? [],
                JsonSerializer.Deserialize<RomBundleLink[]>(reader.GetString(9), JsonOptions) ?? [],
                reader.GetInt32(10), reader.GetInt32(11)));
        return result;
    }
}
